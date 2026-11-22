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

using System.Collections.Concurrent;
using System.Text.Json;
using JunctionRelayServer.Models;
using JunctionRelayServer.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — the swap runner. Accepts a request, issues the driver's command,
    // then polls the box and writes the job's phase.
    //
    // ⛔ THE BOX IS THE TRUTH. The command is detached on the box (swap.sh re-execs itself under
    // setsid), so the load survives this process restarting. We only poll and record: the job row
    // is the record, the box's own state is what it believes. On startup ReconcileAsync closes
    // any job left "loading" that the box no longer agrees with.
    //
    // ⛔ THE RISKY WORK RUNS ON THE BOX. This service never copies weights, never starts a
    // container and never waits inside a request thread: a pair load is 5-15 minutes, and the
    // MCP/HTTP request that asked for it returns at once with the job id.
    //
    // Drivers: 'agent' speaks to the model server's agent over HTTP with that server's own key
    // (ModelServerAgent/CONTRACT.md); 'llama-swap' and 'static' are one box's own API; 'tp-cluster'
    // (DEPRECATED) runs the swap script over SSH and goes with JR_SERVING_SSH_KEY.
    public class Service_Models_Serving_Runner : IHostedService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<Service_Models_Serving_Runner> _log;
        private readonly Service_Models_Serving_Poke _poke;
        private readonly ConcurrentDictionary<int, CancellationTokenSource> _running = new();
        // The swap script, the SSH key and the allow-list are server config (ServingPolicy).
        private readonly ServingPolicy _policy;

        // How often an agent job is polled (the contract asks about every 10 seconds).
        public TimeSpan AgentPollInterval { get; set; } = TimeSpan.FromSeconds(10);
        private readonly SemaphoreSlim _startGate = new(1, 1);
        private readonly CancellationTokenSource _shutdown = new();

        // The control block, as stored in Models_Serving_Targets.ControlJson. Every field is
        // optional: a driver uses what its Kind needs. The block's 'workers' are not read here:
        // the box's own script reaches them.
        private sealed record Control(
            string? Head, string? Script, string? BootConf,
            int TimeoutS, string? BaseUrl, int Port, string? KeyPath, string? User, string? Url = null);

        public Service_Models_Serving_Runner(IServiceScopeFactory scopeFactory,
                                             ILogger<Service_Models_Serving_Runner> log,
                                             Service_Models_Serving_Poke poke)
        {
            _scopeFactory = scopeFactory;
            _log = log;
            _poke = poke;
            _policy = ServingPolicy.FromEnvironment();
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _ = Task.Run(ReconcileAsync, CancellationToken.None);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _shutdown.Cancel();
            foreach (var cts in _running.Values) cts.Cancel();
            return Task.CompletedTask;
        }

        // ---------------------------------------------------------------- requests

        public async Task<(Model_Models_ServingJob? job, string? error)> StartAsync(
            int targetId, string preset, string? requestedBy, string action = "serve")
        {
            await _startGate.WaitAsync(_shutdown.Token);
            try
            {
            action = (action ?? "serve").Trim().ToLowerInvariant();
            if (action is not ("serve" or "stage" or "rollback" or "restart" or "stop"))
                return (null, "action must be 'serve', 'stage', 'rollback', 'restart' or 'stop'.");

            using var scope = _scopeFactory.CreateScope();
            var targets = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();
            var jobs = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>();

            var target = await targets.GetByIdAsync(targetId);
            if (target == null) return (null, $"no model server with id {targetId}.");
            if (!target.Enabled) return (null, $"model server {target.Alias} is disabled.");

            // Only the active profile's servers load or stage. A stop is always allowed: it is
            // how a server that left the profile is brought down.
            if (action != "stop")
            {
                var outside = await scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>()
                    .NotInActiveProfileAsync(target);
                if (outside != null) return (null, outside);
            }

            var active = await jobs.ActiveForTargetAsync(targetId);
            if (active != null) return (null, $"model server {target.Alias} already has job #{active.Id} in phase {active.Phase}.");

            var control = ControlOf(target.ControlJson);
            var problem = Validate(target, control, preset, action);
            if (problem != null) return (null, problem);
            // An agent that cannot be reached safely (no key, a host not on record) is refused here,
            // before a job exists, so the caller hears why at once.
            if (target.Kind == Model_Models_ServingTarget.AgentKind)
            {
                var (_, agentProblem) = await AgentForAsync(scope.ServiceProvider, target, control);
                if (agentProblem != null) return (null, agentProblem);
            }

            var job = new Model_Models_ServingJob
            {
                TargetId = targetId,
                Action = action,
                // A rollback or a stop names no preset: the box knows its own last_good.
                Preset = action is "rollback" or "stop" ? null : preset,
                Phase = "queued",
                Step = action switch
                {
                    "stage" => $"queued to stage on {target.Alias}",
                    "rollback" => $"queued to roll back {target.Alias}",
                    "restart" => $"queued to restart {preset} on {target.Alias}",
                    "stop" => $"queued to stop {target.Alias}",
                    _ => $"queued on {target.Alias}"
                },
                RequestedBy = requestedBy ?? "server"
            };
            job.Id = await jobs.CreateAsync(job);

            var cts = new CancellationTokenSource();
            _running[job.Id] = cts;
            _ = Task.Run(() => RunAsync(job.Id, target, control, preset, action, cts.Token), CancellationToken.None);
            return (job, null);
            }
            finally { _startGate.Release(); }
        }

        public async Task<(bool ok, string message)> CancelAsync(int jobId)
        {
            if (_running.TryGetValue(jobId, out var cts)) cts.Cancel();

            using var scope = _scopeFactory.CreateScope();
            var jobs = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>();
            var job = await jobs.GetByIdAsync(jobId);
            if (job == null) return (false, $"no job #{jobId}.");
            if (job.Phase is "ready" or "failed" or "cancelled" or "stopped" or "staged")
                return (false, $"job #{jobId} already ended in phase {job.Phase}.");

            job.Phase = "cancelled";
            job.Note = "cancelled by request; the box may still be finishing its own load - run stop to end it";
            job.FinishedAt = DateTime.UtcNow;
            await jobs.UpdateAsync(job);

            // An agent job holds the agent's one slot: free it (best effort - the box's work goes on).
            var agentJob = AgentJobOf(job.LogTail);
            var target = agentJob == null ? null : await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>().GetByIdAsync(job.TargetId);
            if (target?.Kind == Model_Models_ServingTarget.AgentKind)
            {
                try
                {
                    var (agent, _) = await AgentForAsync(scope.ServiceProvider, target, ControlOf(target.ControlJson));
                    if (agent != null) await agent.CancelAsync(agentJob!, CancellationToken.None);
                }
                catch (Exception ex) { _log.LogInformation("[Serving] job {Job}: the agent did not take the cancel: {Why}", jobId, ex.Message); }
            }
            return (true, $"job #{jobId} cancelled.");
        }

        // ---------------------------------------------------------------- the run

        private async Task RunAsync(int jobId, Model_Models_ServingTarget target, Control control,
                                    string preset, string action, CancellationToken ct, bool resume = false)
        {
            const string cluster = Model_Models_ServingTarget.ClusterKind;
            const string agent = Model_Models_ServingTarget.AgentKind;
            try
            {
                switch (target.Kind)
                {
                    case agent:
                        await RunAgentAsync(jobId, target, control, preset, action, ct, resume);
                        break;
                    case cluster when action == "stop":
                        await RunStopAsync(jobId, control);
                        break;
                    case "llama-swap" when action == "stop":
                        await RunLlamaSwapStopAsync(jobId, control, ct);
                        break;
                    case "static" when action == "stop":
                        await SetPhaseAsync(jobId, "stopped", "static: nothing to stop", true);
                        break;
                    case cluster when action == "stage":
                        await RunStageAsync(jobId, control, preset, ct);
                        break;
                    case cluster when action == "rollback":
                        await RunClusterAsync(jobId, control, preset, ct, "rollback", resume);
                        break;
                    case cluster when action == "restart":
                        // The same weights, loaded again: the box stops the running recipe and
                        // starts it. Serving the preset it already runs is a no-op on the box,
                        // which is why a restart needs its own verb.
                        await RunClusterAsync(jobId, control, preset, ct, $"restart {ShellQuote(preset)}", resume);
                        break;
                    case cluster:
                        await RunClusterAsync(jobId, control, preset, ct, ShellQuote(preset), resume);
                        break;
                    case "llama-swap":
                        await RunLlamaSwapAsync(jobId, control, preset, ct);
                        break;
                    case "static":
                        await SetPhaseAsync(jobId, "failed", "this model server is static - it has nothing to swap", true);
                        break;
                    default:
                        await SetPhaseAsync(jobId, "failed", $"unknown driver kind '{target.Kind}'", true);
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown leaves detached work unfinished so startup can reattach.
                if (!_shutdown.IsCancellationRequested)
                    await SetPhaseAsync(jobId, "cancelled", "cancelled", true);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "[Serving] job {Job} failed", jobId);
                await SetPhaseAsync(jobId, "failed", ex.Message, true);
            }
            finally
            {
                if (_running.TryRemove(jobId, out var finished)) finished.Dispose();
            }
        }

        // A cluster (a head and its workers): the script is on the head and reaches the workers
        // itself. It detaches, so the start call returns at once; the phase comes from the box's
        // own status. `verb` is the preset for a swap, or 'rollback' - the box's last_good, which
        // only it knows.
        private async Task RunClusterAsync(int jobId, Control control, string? preset, CancellationToken ct, string verb, bool resume = false)
        {
            if (string.IsNullOrWhiteSpace(control.Head) || string.IsNullOrWhiteSpace(control.Script))
                throw new InvalidOperationException("the model server needs 'head' in its control block and a swap script (JR_SERVING_SCRIPT on the server).");

            if (!resume)
            {
                await SetPhaseAsync(jobId, "queued", $"issuing '{verb}' on {control.Head}", false);
                var start = await SshAsync(control, control.Head!,
                    $"{ScriptRef(control.Script!)} {verb}", 60_000);
                if (start.code != 0)
                    throw new InvalidOperationException($"the box refused the swap: {Trim(start.output)}");
            }

            var deadline = DateTime.UtcNow.AddSeconds(control.TimeoutS <= 0 ? 2400 : control.TimeoutS);
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                await Task.Delay(10_000, ct);
                var st = await SshAsync(control, control.Head!, $"{ScriptRef(control.Script!)} status", 30_000);
                if (st.code != 0) continue;

                var box = ParseStatus(st.output);
                if (box == null) continue;

                var phase = box.Phase switch
                {
                    "queued" => "queued",
                    "staging" => "staging",
                    "loading" => "loading",
                    "ready" => "ready",
                    "failed" => "failed",
                    "stopped" => "stopped",
                    _ => "loading"
                };

                var note = box.Note ?? "";
                if (phase == "ready" && verb != "rollback" &&
                    !string.Equals(box.Loaded, preset, StringComparison.Ordinal))
                {
                    phase = "failed";
                    note = "the box reports a different loaded preset; serving map unchanged";
                }
                if (phase is "ready" or "failed" or "stopped")
                {
                    if (phase == "ready") await RecordServingAsync(jobId, control, preset, box);
                    await SetPhaseAsync(jobId, phase, note, true);
                    return;
                }
                await SetPhaseAsync(jobId, phase, note, false);
            }

            ct.ThrowIfCancellationRequested();
            await SetPhaseAsync(jobId, "failed", $"timed out after {control.TimeoutS}s waiting for the box", true);
        }

        // Stage only: transfer the weights, leave the serving model alone. The box's own stage
        // command is synchronous (a transfer can take 20+ minutes), so this job waits on it.
        private async Task RunStageAsync(int jobId, Control control, string preset, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(control.Head) || string.IsNullOrWhiteSpace(control.Script))
                throw new InvalidOperationException("the model server needs 'head' in its control block and a swap script (JR_SERVING_SCRIPT on the server).");

            await SetPhaseAsync(jobId, "staging",
                $"staging {preset} on {control.Head} - the serving model is untouched", false);

            var timeoutMs = (control.TimeoutS <= 0 ? 2400 : control.TimeoutS) * 1000;
            var st = await SshAsync(control, control.Head!,
                $"{ScriptRef(control.Script!)} stage {ShellQuote(preset)}", timeoutMs);
            if (st.code != 0)
                throw new InvalidOperationException($"the box refused the stage: {Trim(st.output)}");

            await SetPhaseAsync(jobId, "staged", Trim(st.output), true);
        }

        // ---------------------------------------------------------------- the agent driver

        // The agent for a model server, or why it cannot be called: its URL must be a Lab machine on
        // record or allow-listed (checked again before every call: the row may predate the rule), and
        // a key must be stored. The key is read here and handed to the client only.
        private async Task<(Service_Models_Serving_Agent? Agent, string? Problem)> AgentForAsync(
            IServiceProvider services, Model_Models_ServingTarget target, Control control)
        {
            var known = await Service_Models_Serving_Guard.KnownHostsAsync(services);
            var urlProblem = Service_Models_Serving_Guard.AgentUrlProblem("url", control.Url, known, _policy);
            if (urlProblem != null) return (null, urlProblem);
            var key = await services.GetRequiredService<Service_Models_ServerKeys>().ResolveAsync(target.Id);
            if (string.IsNullOrEmpty(key))
                return (null, $"model server {target.Alias} has no key for its agent: generate one in the Model servers dialog and put it on the agent.");
            return (new Service_Models_Serving_Agent(control.Url!, key), null);
        }

        private async Task<(Service_Models_Serving_Agent? Agent, string? Problem)> AgentForAsync(Model_Models_ServingTarget target, Control control)
        {
            using var scope = _scopeFactory.CreateScope();
            return await AgentForAsync(scope.ServiceProvider, target, control);
        }

        // "agent job <id>" on the first line of a job's LogTail: how a restarted JR finds the agent's job.
        private static string? AgentJobOf(string? logTail)
        {
            if (string.IsNullOrWhiteSpace(logTail) || !logTail.StartsWith("agent job ", StringComparison.Ordinal)) return null;
            var id = logTail["agent job ".Length..].Split('\n')[0].Trim();
            return id.Length == 0 ? null : id;
        }

        // An agent model server: start the operation (202 + a job), then poll the agent's job until it
        // ends. The agent follows the box's own status; on 'ready' its job carries the status to record.
        // A job the agent forgot (it restarted) is closed from the box's status, never issued again.
        private async Task RunAgentAsync(int jobId, Model_Models_ServingTarget target, Control control,
                                         string preset, string action, CancellationToken ct, bool resume)
        {
            var (agent, problem) = await AgentForAsync(target, control);
            if (agent == null) throw new InvalidOperationException(problem);
            var timeoutS = control.TimeoutS <= 0 ? 2400 : control.TimeoutS;
            var asked = action is "rollback" or "stop" ? action : $"{action} {preset}";

            string? agentJob;
            if (!resume)
            {
                await SetPhaseAsync(jobId, action == "stage" ? "staging" : "queued", $"asking the agent at {agent.Url} to {asked}", false);
                await agent.CheckAsync(ct);
                var started = await agent.StartAsync(action, preset, timeoutS, ct);
                agentJob = Service_Models_Serving_Agent.Str(started, "id");
                await SetLogTailAsync(jobId, $"agent job {agentJob}");
            }
            else
            {
                agentJob = AgentJobOf((await JobAsync(jobId))?.LogTail);
            }

            var deadline = DateTime.UtcNow.AddSeconds(timeoutS + 120);
            while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                try
                {
                    if (agentJob != null)
                    {
                        var job = await agent.JobAsync(agentJob, ct);
                        if (job == null)
                        {
                            _log.LogInformation("[Serving] job {Job}: the agent no longer knows its job {AgentJob} (it restarted) - following the box's status", jobId, agentJob);
                            agentJob = null;
                            continue;
                        }
                        var phase = Service_Models_Serving_Agent.Str(job, "phase") ?? "loading";
                        var note = Service_Models_Serving_Agent.Str(job, "note") ?? "";
                        var done = job.Value.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True;
                        if (!done)
                        {
                            await SetPhaseAsync(jobId, phase is "queued" or "staging" or "loading" ? phase : "loading", note, false);
                        }
                        else
                        {
                            var output = Service_Models_Serving_Agent.Str(job, "output");
                            if (!string.IsNullOrWhiteSpace(output)) await SetLogTailAsync(jobId, $"agent job {agentJob}\n{Trim(output)}");
                            BoxStatus? box = job.Value.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Object
                                ? ParseStatus(st.GetRawText()) : null;
                            await FinishAgentJobAsync(jobId, control, preset, action, phase, note, output, box);
                            return;
                        }
                    }
                    else
                    {
                        // The agent forgot the job. A stage or stop cannot be read off the box's phase.
                        if (action is "stage" or "stop")
                        {
                            await SetPhaseAsync(jobId, "failed", action == "stop"
                                ? "the agent restarted mid-stop; the box may have stopped - run stop again"
                                : "the agent restarted mid-stage; the transfer may have finished - run stage again", true);
                            return;
                        }
                        var box = ParseStatus((await agent.StatusAsync(ct)).GetRawText());
                        if (box != null)
                        {
                            var phase = box.Phase switch
                            {
                                "queued" or "staging" or "loading" or "ready" or "failed" or "stopped" => box.Phase,
                                _ => "loading"
                            };
                            if (phase is "ready" or "failed" or "stopped")
                            {
                                await FinishAgentJobAsync(jobId, control, preset, action, phase, box.Note ?? "", null, box);
                                return;
                            }
                            await SetPhaseAsync(jobId, phase, box.Note ?? "", false);
                        }
                    }
                }
                // A moment without an answer is not the end of a load: the box keeps working. A
                // refusal (wrong key, unknown job) is.
                catch (Service_Models_Serving_Agent.AgentException ex) when (ex.Status == 0 || ex.Status >= 500)
                {
                    _log.LogInformation("[Serving] job {Job}: {Why} - polling again", jobId, ex.Message);
                }
                await Task.Delay(AgentPollInterval, ct);
            }

            ct.ThrowIfCancellationRequested();
            await SetPhaseAsync(jobId, "failed", $"timed out after {timeoutS}s waiting for the agent", true);
        }

        private async Task FinishAgentJobAsync(int jobId, Control control, string? preset, string action,
                                               string phase, string note, string? output, BoxStatus? box)
        {
            switch (phase)
            {
                case "ready":
                    if (action != "rollback" && box != null && !string.IsNullOrWhiteSpace(box.Loaded) &&
                        !string.Equals(box.Loaded, preset, StringComparison.Ordinal))
                    {
                        await SetPhaseAsync(jobId, "failed", "the box reports a different loaded preset; serving map unchanged", true);
                        return;
                    }
                    if (box != null) await RecordServingAsync(jobId, control, preset, box);
                    await SetPhaseAsync(jobId, "ready", note, true);
                    return;
                case "staged":
                    await SetPhaseAsync(jobId, "staged", string.IsNullOrWhiteSpace(note) ? LastLine(output) : note, true);
                    return;
                case "stopped":
                    if (action == "stop") await RetireServingAsync(jobId);
                    await SetPhaseAsync(jobId, "stopped", string.IsNullOrWhiteSpace(note) ? LastLine(output) : note, true);
                    return;
                case "cancelled":
                    await SetPhaseAsync(jobId, "cancelled", string.IsNullOrWhiteSpace(note) ? "the agent cancelled the job" : note, true);
                    return;
                default:
                    await SetPhaseAsync(jobId, "failed", string.IsNullOrWhiteSpace(note) ? Trim(output ?? "the agent's job failed") : note, true);
                    return;
            }
        }

        private static string LastLine(string? output) =>
            Trim((output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "");

        private async Task<Model_Models_ServingJob?> JobAsync(int jobId)
        {
            using var scope = _scopeFactory.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>().GetByIdAsync(jobId);
        }

        private async Task SetLogTailAsync(int jobId, string logTail)
        {
            using var scope = _scopeFactory.CreateScope();
            var jobs = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>();
            var job = await jobs.GetByIdAsync(jobId);
            if (job == null) return;
            job.LogTail = logTail.Length > 2100 ? logTail[..2100] : logTail;
            await jobs.UpdateAsync(job);
        }

        // Stop a cluster: the box's own `stop` verb, which waits for its recipe to come down. The
        // serving row goes with it - a stopped server serves nothing.
        private async Task RunStopAsync(int jobId, Control control)
        {
            if (string.IsNullOrWhiteSpace(control.Head) || string.IsNullOrWhiteSpace(control.Script))
                throw new InvalidOperationException("the model server needs 'head' in its control block and a swap script (JR_SERVING_SCRIPT on the server).");

            await SetPhaseAsync(jobId, "queued", $"issuing 'stop' on {control.Head}", false);
            var st = await SshAsync(control, control.Head!, $"{ScriptRef(control.Script!)} stop", 600_000);
            if (st.code != 0)
                throw new InvalidOperationException($"the box refused the stop: {Trim(st.output)}");

            await RetireServingAsync(jobId);
            await SetPhaseAsync(jobId, "stopped", Trim(st.output), true);
        }

        // Stop a llama-swap box: its own /unload drops every loaded model.
        private async Task RunLlamaSwapStopAsync(int jobId, Control control, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(control.BaseUrl))
                throw new InvalidOperationException("the model server's control block needs 'baseUrl'.");
            var urlProblem = Service_Models_Serving_Guard.UrlProblem("baseUrl", control.BaseUrl, _policy);
            if (urlProblem != null) throw new InvalidOperationException(urlProblem);

            var root = control.BaseUrl!.TrimEnd('/');
            if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root = root[..^3];
            await SetPhaseAsync(jobId, "queued", $"unloading on {root}", false);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var res = await http.GetAsync($"{root}/unload", ct);
            if (!res.IsSuccessStatusCode)
                throw new InvalidOperationException($"the box answered {(int)res.StatusCode} to /unload.");

            await RetireServingAsync(jobId);
            await SetPhaseAsync(jobId, "stopped", "", true);
        }

        private async Task RetireServingAsync(int jobId)
        {
            using var scope = _scopeFactory.CreateScope();
            var job = await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>().GetByIdAsync(jobId);
            if (job == null) return;
            var target = await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>().GetByIdAsync(job.TargetId);
            if (target == null) return;
            await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Serving>()
                .RetireForAliasAsync(target.MachineId, target.Alias);
        }

        // A llama-swap box: unload, then a warm-up request so the model is loaded before an app
        // asks. Its own /running is the truth; the request is bounded by the driver's timeout.
        private async Task RunLlamaSwapAsync(int jobId, Control control, string preset, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(control.BaseUrl))
                throw new InvalidOperationException("the model server's control block needs 'baseUrl'.");

            // ⛔ Before any request: the warm-up is a POST, so its host must be on the allow-list.
            var urlProblem = Service_Models_Serving_Guard.UrlProblem("baseUrl", control.BaseUrl, _policy);
            if (urlProblem != null) throw new InvalidOperationException(urlProblem);

            await SetPhaseAsync(jobId, "loading", $"warming up {preset} on {control.BaseUrl}", false);

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(control.TimeoutS <= 0 ? 600 : control.TimeoutS) };
            var warm = new StringContent(
                JsonSerializer.Serialize(new
                {
                    model = preset,
                    messages = new[] { new { role = "user", content = "hi" } },
                    max_tokens = 1,
                    stream = false
                }),
                System.Text.Encoding.UTF8, "application/json");

            var res = await http.PostAsync($"{control.BaseUrl!.TrimEnd('/')}/chat/completions", warm, ct);
            if (!res.IsSuccessStatusCode)
                throw new InvalidOperationException($"the box answered {(int)res.StatusCode} to the warm-up.");

            await SetPhaseAsync(jobId, "ready", "", true);
        }

        // ---------------------------------------------------------------- state

        private async Task SetPhaseAsync(int jobId, string phase, string note, bool finished)
        {
            using var scope = _scopeFactory.CreateScope();
            var jobs = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>();
            var job = await jobs.GetByIdAsync(jobId);
            if (job == null) return;

            job.Phase = phase;
            job.Note = note;
            job.Step = phase switch
            {
                "queued" => "waiting for the box",
                "staging" => "copying weights",
                "loading" => "loading the model",
                "ready" => "serving",
                "staged" => "staged - not loaded",
                "failed" => "failed",
                "stopped" => "stopped",
                _ => job.Step
            };
            if (finished) job.FinishedAt = DateTime.UtcNow;
            await jobs.UpdateAsync(job);
        }

        // The row the page reads. The box reports the id it serves; the catalog is matched by that
        // id (or the preset's catalog repo), never guessed from a name.
        private async Task RecordServingAsync(int jobId, Control control, string? preset, BoxStatus box)
        {
            using var scope = _scopeFactory.CreateScope();
            var jobs = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>();
            var serving = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Serving>();
            var catalog = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Catalog>();
            var targets = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();

            var job = await jobs.GetByIdAsync(jobId);
            if (job == null) return;
            var target = await targets.GetByIdAsync(job.TargetId);
            if (target == null) return;

            var servedId = box.Served;
            if (string.IsNullOrWhiteSpace(servedId)) return;

            var all = (await catalog.GetAllAsync()).ToList();
            // ⛔ Match on a NON-EMPTY key only: comparing two nulls matches the first catalog entry
            // that has no HfId (kokoro did exactly that, 2026-10-24). The box's HfId is the durable
            // link; the served id is the fallback.
            var entry = all.FirstOrDefault(e => !string.IsNullOrWhiteSpace(box.Catalog) &&
                                                string.Equals(e.HfId, box.Catalog, StringComparison.OrdinalIgnoreCase))
                        ?? all.FirstOrDefault(e => string.Equals(e.Name, servedId, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                _log.LogInformation("[Serving] job {Job}: no catalog entry matches '{Served}' - the serving row was not changed", jobId, servedId);
                return;
            }

            // The machine's rows, active and retired. A retired row is history for a checkpoint the
            // box may load again, so a switch back REACTIVATES it instead of adding a duplicate.
            var every = (await serving.GetAllAsync()).ToList();
            var mine = every.Where(r => r.MachineId == target.MachineId).ToList();
            var active = mine.Where(r => r.Status == "active").ToList();

            // ⛔ The catalog entry is a CHECKPOINT, so a box can hold several rows of it at different
            // quants (Qwen NVFP4 and FP8). Match the setup, not just the checkpoint: a wrong row is
            // worse than no write. The box reports catalog + quant in swap.sh status.
            var row = active.FirstOrDefault(r => r.ModelId == entry.Id &&
                                                 !string.IsNullOrWhiteSpace(box.Quant) &&
                                                 string.Equals(r.Quant, box.Quant, StringComparison.OrdinalIgnoreCase))
                   ?? mine.FirstOrDefault(r => r.ModelId == entry.Id &&
                                               !string.IsNullOrWhiteSpace(box.Quant) &&
                                               string.Equals(r.Quant, box.Quant, StringComparison.OrdinalIgnoreCase));
            if (row == null && !string.IsNullOrWhiteSpace(box.Quant))
            {
                // ⛔ A box's FIRST load of a checkpoint at this quant (Sparks A+B -> Flash Next, 2026-10-30) had no row
                // to reactivate, and leaving the map alone left the old model on the contract, the HUD and the tray
                // after a load that worked. The box said what it runs (catalog + quant), so record it: a new row,
                // its setup copied from the newest row of the same checkpoint and quant on any machine; the box's
                // own figures (image) still win below. ActivateForMachineAsync retires the machine's old row.
                var like = every.Where(r => r.ModelId == entry.Id &&
                                            string.Equals(r.Quant, box.Quant, StringComparison.OrdinalIgnoreCase))
                                .OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
                row = new Model_Models_ServingAssignment
                {
                    ModelId = entry.Id,
                    HfId = entry.HfId,
                    MachineId = target.MachineId,
                    Alias = target.Alias,
                    Mode = "resident",
                    Status = "active",
                    Quant = box.Quant,
                    EndpointPort = like?.EndpointPort,
                    ContextTokens = like?.ContextTokens,
                    Slots = like?.Slots,
                    KvPrecision = like?.KvPrecision,
                    Mtp = like?.Mtp,
                    Vision = like?.Vision,
                    WeightsGb = like?.WeightsGb,
                    Engine = like?.Engine,
                    EngineName = like?.EngineName,
                    EngineVersion = like?.EngineVersion,
                    SharedKv = like?.SharedKv,
                    PoolTokens = like?.PoolTokens,
                    Thinking = like?.Thinking,
                    Notes = like == null
                        ? $"Recorded by LOAD job #{jobId}: the box reported {servedId} at {box.Quant}; no setup known yet."
                        : $"Recorded by LOAD job #{jobId}: the box's first load of this quant; setup copied from row #{like.Id}.",
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                _log.LogInformation("[Serving] job {Job}: first load of '{Served}' at '{Quant}' on this machine - new row from #{Like}",
                                    jobId, servedId, box.Quant, like?.Id);
            }
            if (row == null) row = active.FirstOrDefault(r => r.ModelId == entry.Id)
                               ?? mine.FirstOrDefault(r => r.ModelId == entry.Id);
            if (row == null)
            {
                row = new Model_Models_ServingAssignment
                {
                    ModelId = entry.Id,
                    HfId = entry.HfId,
                    MachineId = target.MachineId,
                    Alias = target.Alias,
                    Mode = "resident",
                    Status = "active"
                };
            }
            else
            {
                row.ModelId = entry.Id;
                row.HfId = entry.HfId;
                row.Alias = target.Alias;
                row.Status = "active";
                row.UpdatedAt = DateTime.UtcNow;
            }

            // The image the box's container runs now. A restart can rebuild it from the recipe under a new
            // tag (A+B, 2026-10-28: 625d420e24a4 in the row, 8e32557ada53 running), and a reader that
            // trusts the row only for the running image (the desk HUD) then blanks the pair's setup.
            (row.Engine, row.EngineVersion) = WithImage(row.Engine, row.EngineVersion, box.Image);

            // ⛔ What the box runs beats what the row remembers: a new recipe of the same checkpoint and quant
            // (GLM 1104, 2026-11-04) reused the old recipe's row and kept saying 4 slots and TensorFold 0.6.0
            // on the contract, the HUD and every client. A figure the box does not report keeps the row's.
            ApplyBoxSetup(row, box);

            // ⛔ ONE ROW PER MACHINE: the row that is serving carries the alias, and every other
            // active row on the machine is retired. A LOAD is the control's write, so the map is
            // what the box runs now - not the eight rows the old map left (presets, on-demand
            // extras, a previous switch's row). History stays: retired rows are readable.
            await serving.ActivateForMachineAsync(row);

            // Step 9 of a switch: poke the integrations bound to this server's aliases, only if the
            // capability block moved. A same-window swap is a no-op for every app (the alias design).
            await _poke.PokeForTargetIfChangedAsync(target.Id, "load");
        }

        // What a box holds in its checkpoint cache, for the catalog's presence badges.
        // The box answers from its own cache; the server never guesses from a storage scan.
        public async Task<(List<(string Repo, string Rev, string Size)> Items, string? Error)> HeldAsync(int targetId)
        {
            using var scope = _scopeFactory.CreateScope();
            var targets = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();
            var target = await targets.GetByIdAsync(targetId);
            if (target == null) return (new(), $"no model server with id {targetId}.");

            var control = ControlOf(target.ControlJson);
            if (target.Kind == Model_Models_ServingTarget.AgentKind)
            {
                var (agent, problem) = await AgentForAsync(scope.ServiceProvider, target, control);
                if (agent == null) return (new(), problem);
                try
                {
                    var list = new List<(string, string, string)>();
                    foreach (var h in (await agent.HeldAsync(_shutdown.Token)).EnumerateArray())
                    {
                        var repo = Service_Models_Serving_Agent.Str(h, "repo");
                        if (!string.IsNullOrWhiteSpace(repo))
                            list.Add((repo!, Service_Models_Serving_Agent.Str(h, "revision") ?? "", Service_Models_Serving_Agent.Str(h, "size") ?? ""));
                    }
                    return (list, null);
                }
                catch (Service_Models_Serving_Agent.AgentException ex) { return (new(), ex.Message); }
            }
            if (string.IsNullOrWhiteSpace(control.Head) || string.IsNullOrWhiteSpace(control.Script))
                return (new(), "the model server needs 'head' in its control block and a swap script (JR_SERVING_SCRIPT on the server).");

            var st = await SshAsync(control, control.Head!, $"{ScriptRef(control.Script!)} held", 60_000);
            if (st.code != 0) return (new(), $"the box answered {st.code}: {Trim(st.output)}");

            var items = new List<(string, string, string)>();
            foreach (var line in st.output.Split('\n'))
            {
                var parts = line.Trim().Split('|');
                if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[0]))
                    items.Add((parts[0], parts[1], parts[2]));
            }
            return (items, null);
        }

        // What a box can load: its PRESETS, as swap.sh prints them. The box's own files and its
        // `profiles` verb keep that word; here and upward they are presets. The server never
        // holds a copy - a new line on the box appears here without a release.
        public sealed class BoxPreset
        {
            public string Name { get; set; } = "";
            public string? Catalog { get; set; }
            public string? Quant { get; set; }
            public string? Container { get; set; }
            public bool Running { get; set; }
            // false = the preset has no loader; its serve script stages its own weights, so
            // there is nothing for a stage-only job to do.
            public bool Stageable { get; set; }
        }

        public async Task<(List<BoxPreset> Presets, string? Error)> PresetsAsync(int targetId)
        {
            using var scope = _scopeFactory.CreateScope();
            var targets = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();
            var target = await targets.GetByIdAsync(targetId);
            if (target == null) return (new(), $"no model server with id {targetId}.");

            var control = ControlOf(target.ControlJson);
            if (target.Kind == Model_Models_ServingTarget.AgentKind)
            {
                var (agent, problem) = await AgentForAsync(scope.ServiceProvider, target, control);
                if (agent == null) return (new(), problem);
                try { return (ReadPresets(await agent.PresetsAsync(_shutdown.Token)), null); }
                catch (Service_Models_Serving_Agent.AgentException ex) { return (new(), ex.Message); }
            }
            if (string.IsNullOrWhiteSpace(control.Head) || string.IsNullOrWhiteSpace(control.Script))
                return (new(), "the model server needs 'head' in its control block and a swap script (JR_SERVING_SCRIPT on the server).");

            var st = await SshAsync(control, control.Head!, $"{ScriptRef(control.Script!)} profiles", 30_000);
            if (st.code != 0) return (new(), $"the box answered {st.code}: {Trim(st.output)}");

            try
            {
                using var doc = JsonDocument.Parse(st.output);
                return doc.RootElement.TryGetProperty("profiles", out var arr) && arr.ValueKind == JsonValueKind.Array
                    ? (ReadPresets(arr), null) : (new List<BoxPreset>(), null);
            }
            catch (JsonException)
            {
                return (new(), $"the box's presets were not JSON: {Trim(st.output)}");
            }
        }

        // The box's preset list - swap.sh's `profiles` array and the agent's `presets` are one shape.
        private static List<BoxPreset> ReadPresets(JsonElement arr)
        {
            var list = new List<BoxPreset>();
            foreach (var p in arr.EnumerateArray())
            {
                string? S(string name) =>
                    p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                list.Add(new BoxPreset
                {
                    Name = S("name") ?? "",
                    Catalog = S("catalog"),
                    Quant = S("quant"),
                    Container = S("container"),
                    Running = p.TryGetProperty("running", out var r) && r.ValueKind == JsonValueKind.True,
                    Stageable = p.TryGetProperty("stageable", out var stageable) && stageable.ValueKind == JsonValueKind.True
                });
            }
            return list;
        }

        // ---------------------------------------------------------------- reconcile

        // A job left "loading" by a server restart: the load ran on the box, so ask the box.
        private async Task ReconcileAsync()
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var signals = scope.ServiceProvider.GetRequiredService<StartupSignals>();
                await signals.DatabaseInitialized.Task.WaitAsync(_shutdown.Token);
                var jobs = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>();
                var targets = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();

                foreach (var job in await jobs.UnfinishedAsync())
                {
                    // A stage leaves the box serving what it already served, so the box's phase
                    // cannot say whether the transfer finished. Close it honestly.
                    if (job.Action is "stage" or "stop" && AgentJobOf(job.LogTail) == null)
                    {
                        job.Phase = "failed";
                        job.Note = job.Action == "stop"
                            ? "the server restarted mid-stop; the box may have stopped - run stop again"
                            : "the server restarted mid-stage; the transfer may have finished - run stage again";
                        job.FinishedAt = DateTime.UtcNow;
                        await jobs.UpdateAsync(job);
                        _log.LogInformation("[Serving] reconciled {Action} job {Job} to failed", job.Action, job.Id);
                        continue;
                    }

                    var target = await targets.GetByIdAsync(job.TargetId);
                    if (target == null || !Model_Models_ServingTarget.IsBoxDriven(target.Kind)) continue;
                    var control = ControlOf(target.ControlJson);
                    if (target.Kind == Model_Models_ServingTarget.ClusterKind &&
                        (string.IsNullOrWhiteSpace(control.Head) || string.IsNullOrWhiteSpace(control.Script))) continue;

                    // Reattach to the detached command; never issue another swap on recovery.
                    var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                    _running[job.Id] = cts;
                    _ = Task.Run(() => RunAsync(job.Id, target, control, job.Preset ?? "",
                                               job.Action, cts.Token, resume: true), CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[Serving] reconcile failed");
            }
        }

        // ---------------------------------------------------------------- ssh / parse

        private async Task<(int code, string output)> SshAsync(Control control, string hostSpec, string command, int timeoutMs)
        {
            return await Task.Run(() =>
            {
                var user = control.User;
                var host = hostSpec;
                var at = hostSpec.IndexOf('@');
                if (at > 0) { user = hostSpec[..at]; host = hostSpec[(at + 1)..]; }
                if (string.IsNullOrWhiteSpace(user)) user = "root";

                var key = control.KeyPath;
                if (string.IsNullOrWhiteSpace(key) || !File.Exists(key))
                    throw new InvalidOperationException(
                        $"no SSH key for the serving boxes: set {ServingPolicy.KeyVar} on the server.");

                using var client = new SshClient(host, 22, user!, new PrivateKeyFile(key));
                client.ConnectionInfo.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
                client.Connect();
                var cmd = client.CreateCommand(command);
                cmd.CommandTimeout = TimeSpan.FromMilliseconds(timeoutMs);
                var output = cmd.Execute() ?? "";
                var code = cmd.ExitStatus ?? -1;
                // ⛔ stderr is where swap.sh says WHY it refused ("no loader for this profile",
                // "the archive is not mounted"). Renci keeps it out of Execute(), so a failed
                // command's note was empty until it was added here - on failure only, so a
                // status call's JSON is never polluted by a warning.
                var err = cmd.Error;
                if (code != 0 && !string.IsNullOrWhiteSpace(err)) output = (output + "\n" + err).Trim();
                return (code, output);
            });
        }

        // The stored block with the server-owned fields filled from config. A row saved before
        // 'script' and 'keyPath' were refused keeps its own only where the server sets none.
        private Control ControlOf(string? json)
        {
            var c = ParseControl(json);
            return c with { Script = _policy.Script ?? c.Script, KeyPath = _policy.KeyPath ?? c.KeyPath };
        }

        private static Control ParseControl(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new Control(null, null, null, 2400, null, 0, null, null);
            try
            {
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                string? S(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                int I(string name, int fallback) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : fallback;
                return new Control(S("head"), S("script"), S("bootConf"), I("timeoutS", 2400),
                                   S("baseUrl"), I("port", 8080), S("keyPath"), S("user"), S("url"));
            }
            catch (JsonException) { return new Control(null, null, null, 2400, null, 0, null, null); }
        }

        private sealed class BoxStatus
        {
            public string? Phase { get; set; }
            public string? Note { get; set; }
            public string? Loaded { get; set; }
            public string? Served { get; set; }
            public string? Catalog { get; set; }
            public string? Quant { get; set; }
            public string? Image { get; set; }
            public int? Slots { get; set; }
            public int? ContextTokens { get; set; }
            public int? PoolTokens { get; set; }
            public string? KvPrecision { get; set; }
            public string? EngineVersion { get; set; }
        }

        private static void ApplyBoxSetup(Model_Models_ServingAssignment row, BoxStatus box)
        {
            if (box.Slots > 0) row.Slots = box.Slots;
            if (box.ContextTokens > 0) row.ContextTokens = box.ContextTokens;
            if (!string.IsNullOrWhiteSpace(box.KvPrecision)) row.KvPrecision = box.KvPrecision;
            if (box.PoolTokens > 0) { row.PoolTokens = box.PoolTokens; row.SharedKv = true; }
            if (!string.IsNullOrWhiteSpace(box.EngineVersion))
            {
                row.EngineName = "TensorFold";   // swap.sh reads the version from tensorfold-native
                row.EngineVersion = box.EngineVersion;
                row.Engine = string.IsNullOrWhiteSpace(box.Image) ? $"TensorFold {box.EngineVersion}" : $"TensorFold {box.EngineVersion} ({box.Image})";
            }
        }

        private static BoxStatus? ParseStatus(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                string? S(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                int? N(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
                return new BoxStatus { Phase = S("phase") == "ready" && r.TryGetProperty("up", out var up) && up.ValueKind == JsonValueKind.False
                                           ? "failed" : S("phase"), Note = S("note"), Loaded = S("loaded"), Served = S("served"),
                                       Catalog = S("catalog"), Quant = S("quant"), Image = S("image"),
                                       Slots = N("slots"), ContextTokens = N("context_tokens"), PoolTokens = N("pool_tokens"),
                                       KvPrecision = S("kv"), EngineVersion = S("engine_version") };
            }
            catch (JsonException) { return null; }
        }

        // Puts the running image into the engine text: the same image repo under a new tag replaces the
        // old reference in place (the rest of the text is the human's), a text naming no image gets it
        // appended. The version follows only when it was the old tag. No image reported = no change.
        private static (string? engine, string? version) WithImage(string? engine, string? version, string? image)
        {
            if (string.IsNullOrWhiteSpace(image) || image.Contains('@')) return (engine, version);
            var colon = image.LastIndexOf(':');
            if (colon <= image.LastIndexOf('/')) return (engine, version);
            var repo = image[..colon];
            var tag = image[(colon + 1)..];
            var text = engine ?? "";
            var m = System.Text.RegularExpressions.Regex.Match(text, System.Text.RegularExpressions.Regex.Escape(repo) + @":[\w.\-]+");
            if (m.Success)
            {
                var oldTag = m.Value[(repo.Length + 1)..];
                text = text[..m.Index] + image + text[(m.Index + m.Length)..];
                return (text, string.IsNullOrEmpty(version) || version == oldTag ? tag : version);
            }
            return (text.Length == 0 ? image : $"{text} ({image})", string.IsNullOrEmpty(version) ? tag : version);
        }

        private static string ShellQuote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

        // A script path written "~/spark/swap.sh" must not go through ShellQuote: its single
        // quotes keep the box's shell from expanding the tilde, and the box answers 127
        // ("~/spark/swap.sh: No such file or directory") though the file exists. A leading ~/
        // is sent as the box shell's own $HOME instead - resolved by the user the control
        // block connects as. Absolute paths are quoted as before.
        private static string ScriptRef(string path) =>
            path.StartsWith("~/") ? "\"$HOME/" + path[2..] + "\"" : ShellQuote(path);

        private static string Trim(string s) =>
            string.IsNullOrWhiteSpace(s) ? "" : (s.Length > 300 ? s[..300] + "…" : s).Trim();

        private static string? Validate(Model_Models_ServingTarget target, Control control, string preset, string action)
        {
            const string cluster = Model_Models_ServingTarget.ClusterKind;
            const string agent = Model_Models_ServingTarget.AgentKind;
            if ((action is "serve" or "stage" or "restart") && string.IsNullOrWhiteSpace(preset)) return "preset is required.";
            if ((action is "stage" or "rollback") && !Model_Models_ServingTarget.IsBoxDriven(target.Kind))
                return $"a {action} needs an {agent} model server - a {target.Kind} box has nothing to {action}.";
            if (action == "stop" && target.Kind == "static") return null;
            return target.Kind switch
            {
                agent when string.IsNullOrWhiteSpace(control.Url) => "the model server's control block needs 'url' (its agent, http://host:port).",
                cluster when string.IsNullOrWhiteSpace(control.Head) => "the model server's control block needs 'head'.",
                cluster when string.IsNullOrWhiteSpace(control.Script) => $"no swap script: set {ServingPolicy.ScriptVar} on the server.",
                "llama-swap" when string.IsNullOrWhiteSpace(control.BaseUrl) => "the model server's control block needs 'baseUrl'.",
                _ => null
            };
        }
    }
}
