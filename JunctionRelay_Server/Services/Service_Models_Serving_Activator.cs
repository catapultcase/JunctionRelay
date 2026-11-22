/*
 * This file is part of JunctionRelay.
 *
 * Copyright (C) 2024–present Jonathan Mills, CatapultCase
 *
 * JunctionRelay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * JunctionRelay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with JunctionRelay. If not, see <https://www.gnu.org/licenses/>.
 */

using JunctionRelayServer.Models;
using JunctionRelayServer.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — ACTIVATING A PROFILE, as one job:
    //   1. stop every server that is leaving and serves something (the box's `stop`);
    //   2. mark the profile active - from here every alias resolves through it;
    //   3. LOAD each arriving server's last-good preset (none = left idle, and said so);
    //   4. poke every integration.
    // A server that will not stop ends the job BEFORE the switch: the old profile stays active.
    // A server that will not load does not undo the switch: the profile is active and the job
    // says which server failed.
    //
    // Each stop and load is an ordinary serving job on the runner, so the box still does the work
    // and a card shows it as usual; this service only orders them and waits.
    public class Service_Models_Serving_Activator : IHostedService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<Service_Models_Serving_Activator> _log;
        private readonly Service_Models_Serving_Runner _runner;
        private readonly Service_Models_Serving_Poke _poke;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly CancellationTokenSource _shutdown = new();

        // How often a waiting activation re-reads the serving job it started.
        public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

        public Service_Models_Serving_Activator(IServiceScopeFactory scopeFactory,
                                                ILogger<Service_Models_Serving_Activator> log,
                                                Service_Models_Serving_Runner runner,
                                                Service_Models_Serving_Poke poke)
        {
            _scopeFactory = scopeFactory;
            _log = log;
            _runner = runner;
            _poke = poke;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _ = Task.Run(ReconcileAsync, CancellationToken.None);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _shutdown.Cancel();
            return Task.CompletedTask;
        }

        public enum Refusal { None, NotFound, Invalid, Busy }

        // Start the activation. Returns at once with the job; the work runs behind it.
        public async Task<(Model_Models_ServingProfileJob? Job, string? Error, Refusal Refusal)> ActivateAsync(int profileId, string? requestedBy)
        {
            await _gate.WaitAsync(_shutdown.Token);
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var profiles = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>();
                var db = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingProfiles>();
                var targets = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();

                var profile = await db.GetByIdAsync(profileId);
                if (profile == null) return (null, $"no profile with id {profileId}.", Refusal.NotFound);
                if (profile.IsActive) return (null, $"'{profile.Name}' is already the active profile.", Refusal.Invalid);

                var running = await db.RunningJobAsync();
                if (running != null)
                    return (null, $"profile activation #{running.Id} is still {running.Phase} - wait for it to end.", Refusal.Busy);

                var plan = await profiles.PlanAsync(profileId);
                if (plan == null) return (null, $"no profile with id {profileId}.", Refusal.NotFound);
                if (plan.Blocked != null) return (null, plan.Blocked, Refusal.Invalid);
                if (plan.Busy != null) return (null, plan.Busy, Refusal.Busy);

                var steps = new List<Model_Models_ServingProfileJob.Step>();
                foreach (var s in plan.Stopping)
                    steps.Add(new() { TargetId = s.TargetId, Alias = s.Alias, Action = "stop", Note = s.Serving });
                foreach (var s in plan.Starting)
                {
                    var target = await targets.GetByIdAsync(s.TargetId);
                    var idle = target == null || !target.Enabled ? "disabled: left idle"
                             : target.Kind == "static" ? "static: nothing to load"
                             : s.Preset == null ? "no last-good preset: left idle" : null;
                    steps.Add(new()
                    {
                        TargetId = s.TargetId, Alias = s.Alias, Preset = idle == null ? s.Preset : null,
                        Action = idle == null ? "start" : "idle", Note = idle ?? s.Preset
                    });
                }

                var job = new Model_Models_ServingProfileJob
                {
                    ProfileId = profileId, Phase = "queued", Steps = steps, RequestedBy = requestedBy ?? "server",
                    Note = $"activating '{profile.Name}'"
                };
                job.Id = await db.CreateJobAsync(job);

                _ = Task.Run(() => RunAsync(job.Id, profile.Name), CancellationToken.None);
                return (job, null, Refusal.None);
            }
            finally { _gate.Release(); }
        }

        private async Task RunAsync(int jobId, string profileName)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingProfiles>();
                var job = await db.GetJobAsync(jobId);
                if (job == null) return;
                var steps = job.Steps;
                var by = $"profile '{profileName}'";

                async Task SaveAsync(string phase, string? note = null, bool finished = false)
                {
                    job.Phase = phase;
                    if (note != null) job.Note = note;
                    job.Steps = steps;
                    if (finished) job.FinishedAt = DateTime.UtcNow;
                    await db.UpdateJobAsync(job);
                }

                // 1. Stop what leaves, one server at a time. The old profile is still active.
                await SaveAsync("stopping", $"stopping the servers that leave for '{profileName}'");
                foreach (var step in steps.Where(s => s.Action == "stop"))
                {
                    step.Phase = "running";
                    await SaveAsync("stopping");
                    var (stop, error) = await _runner.StartAsync(step.TargetId, "", by, "stop");
                    var ended = stop == null ? null : await WaitAsync(stop.Id);
                    if (ended?.Phase == "stopped")
                    {
                        step.Phase = "done";
                        step.Note = string.IsNullOrWhiteSpace(ended.Note) ? "stopped" : ended.Note;
                        continue;
                    }
                    step.Phase = "failed";
                    step.Note = error ?? ended?.Note ?? "the stop did not finish";
                    foreach (var rest in steps.Where(s => s.Phase == "queued")) rest.Phase = "skipped";
                    await SaveAsync("failed", $"{step.Alias} did not stop ({step.Note}); the profile was NOT switched.", true);
                    return;
                }

                // 2. The switch: every alias resolves through the new profile from here.
                await db.SetActiveAsync(job.ProfileId);

                // 3. Load what arrives. Its servers share no machine, so they load side by side.
                await SaveAsync("starting", $"'{profileName}' is active; loading its servers");
                var loads = new List<(Model_Models_ServingProfileJob.Step Step, int JobId)>();
                foreach (var step in steps.Where(s => s.Action != "stop"))
                {
                    if (step.Action == "idle") { step.Phase = "skipped"; continue; }
                    var (load, error) = await _runner.StartAsync(step.TargetId, step.Preset ?? "", by, "serve");
                    if (load == null) { step.Phase = "failed"; step.Note = error ?? "the load was refused"; continue; }
                    step.Phase = "running";
                    step.Note = $"{step.Preset} (job #{load.Id})";
                    loads.Add((step, load.Id));
                }
                await SaveAsync("starting");
                foreach (var (step, loadId) in loads)
                {
                    var ended = await WaitAsync(loadId);
                    step.Phase = ended?.Phase == "ready" ? "done" : "failed";
                    if (step.Phase == "failed")
                        step.Note = $"{step.Preset}: {(string.IsNullOrWhiteSpace(ended?.Note) ? ended?.Phase ?? "the load did not finish" : ended!.Note)}";
                    await SaveAsync("starting");
                }

                // 4. Every integration re-reads its contract.
                await SaveAsync("poking", "poking the integrations");
                var poked = await _poke.PokeAllForProfileAsync();

                var failed = steps.Where(s => s.Phase == "failed").Select(s => s.Alias).ToList();
                var idle = steps.Where(s => s.Action == "idle").Select(s => s.Alias).ToList();
                var summary = $"'{profileName}' is active; {poked.Count} integration(s) poked" +
                              (idle.Count > 0 ? $"; left idle: {string.Join(", ", idle)}" : "");
                if (failed.Count > 0)
                    await SaveAsync("failed", $"{summary}; did not load: {string.Join(", ", failed)}.", true);
                else
                    await SaveAsync("ready", summary + ".", true);
            }
            catch (OperationCanceledException) { /* shutdown: startup closes the job */ }
            catch (Exception ex)
            {
                _log.LogError(ex, "[Serving] profile activation {Job} failed", jobId);
                await CloseAsync(jobId, $"the activation stopped on an error: {ex.Message}");
            }
        }

        // The serving job, once it has ended. The runner bounds every job with its own timeout.
        private async Task<Model_Models_ServingJob?> WaitAsync(int servingJobId)
        {
            while (true)
            {
                using (var scope = _scopeFactory.CreateScope())
                {
                    var job = await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>().GetByIdAsync(servingJobId);
                    if (job == null) return null;
                    if (job.Phase is "ready" or "failed" or "cancelled" or "stopped" or "staged") return job;
                }
                await Task.Delay(PollInterval, _shutdown.Token);
            }
        }

        private async Task CloseAsync(int jobId, string note)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingProfiles>();
                var job = await db.GetJobAsync(jobId);
                if (job == null || job.Phase is "ready" or "failed") return;
                job.Phase = "failed";
                job.Note = note;
                job.FinishedAt = DateTime.UtcNow;
                await db.UpdateJobAsync(job);
            }
            catch (Exception ex) { _log.LogWarning(ex, "[Serving] could not close profile activation {Job}", jobId); }
        }

        // An activation has no runner after a restart. Its serving jobs reattach on their own
        // (the box does that work); the activation itself is closed with what is known.
        private async Task ReconcileAsync()
        {
            try
            {
                int? open;
                using (var scope = _scopeFactory.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<StartupSignals>().DatabaseInitialized.Task.WaitAsync(_shutdown.Token);
                    var db = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingProfiles>();
                    // Bounded: a job that cannot be closed must not spin here.
                    for (var i = 0; i < 20 && (open = (await db.RunningJobAsync())?.Id) != null; i++)
                        await CloseAsync(open.Value, "the server restarted mid-activation - check which profile is active and activate again if needed.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "[Serving] profile activation reconcile failed");
            }
        }
    }
}
