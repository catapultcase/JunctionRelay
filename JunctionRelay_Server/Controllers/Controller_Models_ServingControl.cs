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
using JunctionRelayServer.Services;
using Microsoft.AspNetCore.Mvc;

namespace JunctionRelayServer.Controllers
{
    // Models module (MODELS) — the Serving page as a CONTROL: model servers ("targets" in the
    // routes), the jobs that swap them, the profiles that say which servers run together, and the
    // integrations a change is pushed to. The page calls these; the MCP tools call the same
    // services, so the tab and an agent are one implementation.
    [ApiController]
    [Route("api/models/serving-control")]
    public class Controller_Models_ServingControl : ControllerBase
    {
        private readonly Service_Database_Manager_Models_ServingTargets _targets;
        private readonly Service_Database_Manager_Models_ServingJobs _jobs;
        private readonly Service_Database_Manager_Models_ServingIntegrations _integrations;
        private readonly Service_Database_Manager_Lab_Machines _machines;
        private readonly Service_Models_Serving_Runner _runner;
        private readonly Service_Models_Serving_Catalog _catalog;
        private readonly Service_Models_Serving_Poke _poke;
        private readonly Service_Models_Serving_Contract _contracts;
        private readonly Service_Models_Serving_Profiles _profiles;
        private readonly Service_Database_Manager_Models_ServingProfiles _profileDb;
        private readonly Service_Models_Serving_Activator _activator;
        private readonly Service_Models_ServerKeys? _serverKeys;

        public Controller_Models_ServingControl(
            Service_Database_Manager_Models_ServingTargets targets,
            Service_Database_Manager_Models_ServingJobs jobs,
            Service_Database_Manager_Models_ServingIntegrations integrations,
            Service_Database_Manager_Lab_Machines machines,
            Service_Models_Serving_Runner runner,
            Service_Models_Serving_Catalog catalog,
            Service_Models_Serving_Poke poke,
            Service_Models_Serving_Contract contracts,
            Service_Models_Serving_Profiles profiles,
            Service_Database_Manager_Models_ServingProfiles profileDb,
            Service_Models_Serving_Activator activator,
            Service_Models_ServerKeys? serverKeys = null)
        {
            _serverKeys = serverKeys;
            _targets = targets;
            _jobs = jobs;
            _integrations = integrations;
            _machines = machines;
            _runner = runner;
            _catalog = catalog;
            _poke = poke;
            _contracts = contracts;
            _profiles = profiles;
            _profileDb = profileDb;
            _activator = activator;
        }

        public class ServeRequest
        {
            public string Target { get; set; } = "";
            public string? Preset { get; set; }
            // The preset's old field name. Deployed callers still send it; `preset` wins.
            public string? Profile { get; set; }
            // serve (swap), stage (weights only), rollback (the box's last_good), restart or stop.
            public string? Action { get; set; }
            public string? RequestedBy { get; set; }
        }

        public class PokeRequest
        {
            public int? IntegrationId { get; set; }
            public string? Target { get; set; }
            public bool All { get; set; }
        }

        // A model server as the page reads it: the row, plus where it stands in the active profile.
        public class TargetView : Model_Models_ServingTarget
        {
            public bool InActiveProfile { get; set; }
            // An agent server: whether its key is stored. The key itself is never read back.
            public bool KeySet { get; set; }
            // Every alias that reaches it in the active profile; empty when it is not in it.
            public List<string> Aliases { get; set; } = new();

            public static TargetView Of(Model_Models_ServingTarget t, Dictionary<int, List<string>> activeAliases)
            {
                var inProfile = activeAliases.TryGetValue(t.Id, out var aliases);
                return new TargetView
                {
                    Id = t.Id, MachineId = t.MachineId, WorkerMachineIdsJson = t.WorkerMachineIdsJson, Alias = t.Alias,
                    DisplayName = t.DisplayName, Kind = t.Kind, ControlJson = t.ControlJson, Enabled = t.Enabled,
                    ContractVersion = t.ContractVersion, ContractPokedAt = t.ContractPokedAt,
                    CreatedAt = t.CreatedAt, UpdatedAt = t.UpdatedAt,
                    InActiveProfile = inProfile, Aliases = aliases ?? new List<string>()
                };
            }
        }

        private IActionResult Failed(Exception ex, string what)
        {
            Console.WriteLine($"[MODELS_SERVING_CONTROL] {Request.Method} {Request.Path} failed: {ex.Message}");
            return StatusCode(500, $"Error {what}: {ex.Message}");
        }

        private async Task<Model_Models_ServingTarget?> FindTargetAsync(string? target) =>
            int.TryParse(target, out var id) ? await _targets.GetByIdAsync(id) : await _targets.GetByAliasAsync(target ?? "");

        // ---- model servers

        [HttpGet("targets")]
        public async Task<IActionResult> GetTargets()
        {
            try
            {
                var active = await _profiles.ActiveAliasesByTargetAsync();
                var result = new List<object>();
                foreach (var t in await _targets.GetAllAsync())
                {
                    var view = TargetView.Of(t, active);
                    view.KeySet = _serverKeys != null && await _serverKeys.IsSetAsync(t.Id);
                    result.Add(new { target = view, job = await _jobs.LatestForTargetAsync(t.Id) });
                }
                return Ok(result);
            }
            catch (Exception ex) { return Failed(ex, "fetching the model servers"); }
        }

        [HttpPost("targets")]
        public async Task<IActionResult> SaveTarget([FromBody] Model_Models_ServingTarget target)
        {
            try
            {
                target.Kind = Model_Models_ServingTarget.NormalizeKind(target.Kind);
                var problem = await _targets.AliasProblemAsync(target) ?? Service_Database_Manager_Models_ServingTargets.WorkersProblem(target);
                if (problem != null) return BadRequest(problem);

                // ⛔ The same rule as models_set_serving_target: known hosts only, no script /
                // command / key, POST targets on the allow-list. This endpoint replaces the whole
                // row, so a block sent back exactly as stored is not a new write of those fields.
                var known = Service_Models_Serving_Guard.KnownHosts(await _targets.GetAllAsync(), await _machines.GetAllMachinesAsync());
                var policy = ServingPolicy.FromEnvironment();
                var stored = target.Id > 0 ? await _targets.GetByIdAsync(target.Id) : null;
                if (target.Id > 0 && stored == null) return NotFound($"no model server with id {target.Id}.");
                var refused = Service_Models_Serving_Guard.ControlProblem(target.ControlJson, target.Kind, known, policy,
                    storedUnchanged: stored != null && string.Equals(stored.ControlJson, target.ControlJson, StringComparison.Ordinal));
                if (refused != null) return BadRequest(refused);

                if (stored != null)
                {
                    var breaks = await _profiles.TargetChangeProblemAsync(target);
                    if (breaks != null) return BadRequest(breaks);
                    // What the page does not send back stays as stored.
                    target.ContractVersion = stored.ContractVersion;
                    target.ContractPokedAt = stored.ContractPokedAt;
                    await _targets.UpdateAsync(target);
                }
                else
                {
                    target.Id = await _targets.CreateAsync(target);
                    await _profiles.TargetCreatedAsync(target);
                }
                _ = _poke.PokeForTargetIfChangedAsync(target.Id, "server");
                var saved = TargetView.Of(target, await _profiles.ActiveAliasesByTargetAsync());
                saved.KeySet = _serverKeys != null && await _serverKeys.IsSetAsync(target.Id);
                return Ok(saved);
            }
            catch (Exception ex) { return Failed(ex, "saving the model server"); }
        }

        [HttpDelete("targets/{id}")]
        public async Task<IActionResult> DeleteTarget(int id)
        {
            try
            {
                if (!await _targets.DeleteAsync(id)) return NotFound($"no model server with id {id}.");
                await _profiles.TargetDeletedAsync(id);
                // Its agent key goes with it: a key with no server is a key nobody can revoke.
                if (_serverKeys != null) await _serverKeys.RevokeAsync(id);
                return Ok(new { deleted = id });
            }
            catch (Exception ex) { return Failed(ex, "deleting the model server"); }
        }

        // ---- a model server's agent key: generate (shown once), set (one made on the box), revoke.
        // ⛔ No route reads a stored key back: the generate answer is the only time it is shown.

        public class ServerKeyRequest
        {
            // A key made on the box. Empty = generate one here.
            public string? Key { get; set; }
        }

        [HttpGet("targets/{id}/key")]
        public async Task<IActionResult> GetServerKey(int id)
        {
            try
            {
                if (await _targets.GetByIdAsync(id) == null) return NotFound($"no model server with id {id}.");
                return Ok(new { configured = _serverKeys != null && await _serverKeys.IsSetAsync(id) });
            }
            catch (Exception ex) { return Failed(ex, "reading the model server key status"); }
        }

        [HttpPost("targets/{id}/key")]
        public async Task<IActionResult> SetServerKey(int id, [FromBody] ServerKeyRequest? request)
        {
            try
            {
                if (_serverKeys == null) return StatusCode(500, "model server keys are not available on this server.");
                var target = await _targets.GetByIdAsync(id);
                if (target == null) return NotFound($"no model server with id {id}.");
                if (!string.IsNullOrWhiteSpace(request?.Key))
                {
                    try { await _serverKeys.SetAsync(id, request!.Key!); }
                    catch (ArgumentException ex) { return BadRequest(ex.Message); }
                    Console.WriteLine($"[MODELS_SERVING_CONTROL] model server {target.Alias}: agent key set");
                    return Ok(new { configured = true });
                }
                var key = await _serverKeys.GenerateAsync(id);
                Console.WriteLine($"[MODELS_SERVING_CONTROL] model server {target.Alias}: agent key generated");
                // Shown once: the page displays it for copying onto the agent and never asks again.
                return Ok(new { configured = true, key });
            }
            catch (Exception ex) { return Failed(ex, "saving the model server key"); }
        }

        [HttpDelete("targets/{id}/key")]
        public async Task<IActionResult> RevokeServerKey(int id)
        {
            try
            {
                if (_serverKeys == null) return StatusCode(500, "model server keys are not available on this server.");
                var target = await _targets.GetByIdAsync(id);
                if (target == null) return NotFound($"no model server with id {id}.");
                await _serverKeys.RevokeAsync(id);
                Console.WriteLine($"[MODELS_SERVING_CONTROL] model server {target.Alias}: agent key revoked");
                return Ok(new { configured = false });
            }
            catch (Exception ex) { return Failed(ex, "revoking the model server key"); }
        }

        // The picker: this server's presets joined to the catalog, with a presence badge
        // (served / staged / archive / absent). The MCP models_catalog tool calls the same service.
        [HttpGet("catalog")]
        public async Task<IActionResult> GetCatalog([FromQuery] string target, [FromQuery] string? search = null)
        {
            try
            {
                var t = await FindTargetAsync(target);
                if (t == null) return NotFound($"no model server '{target}'.");

                var result = await _catalog.ForTargetAsync(t.Id, search);
                return result == null ? NotFound($"no model server '{target}'.") : Ok(result);
            }
            catch (Exception ex) { return Failed(ex, $"reading the catalog for '{target}'"); }
        }

        [HttpPost("serve")]
        public async Task<IActionResult> Serve([FromBody] ServeRequest request)
        {
            try
            {
                var target = await FindTargetAsync(request.Target);
                if (target == null) return NotFound($"no model server '{request.Target}'.");

                var action = string.IsNullOrWhiteSpace(request.Action) ? "serve" : request.Action!;
                var preset = string.IsNullOrWhiteSpace(request.Preset) ? request.Profile : request.Preset;
                var (job, error) = await _runner.StartAsync(target.Id, preset ?? "", request.RequestedBy ?? "page", action);
                if (job == null) return Conflict(error ?? "the swap was refused.");
                return Ok(job);
            }
            catch (Exception ex) { return Failed(ex, "starting the swap"); }
        }

        [HttpGet("jobs/{id}")]
        public async Task<IActionResult> GetJob(int id)
        {
            try
            {
                var job = await _jobs.GetByIdAsync(id);
                return job == null ? NotFound($"no job #{id}.") : Ok(job);
            }
            catch (Exception ex) { return Failed(ex, "fetching the job"); }
        }

        [HttpPost("cancel/{id}")]
        public async Task<IActionResult> Cancel(int id)
        {
            try
            {
                var (ok, message) = await _runner.CancelAsync(id);
                return ok ? Ok(new { cancelled = id, message }) : BadRequest(message);
            }
            catch (Exception ex) { return Failed(ex, "cancelling the job"); }
        }

        // ---- profiles: which servers run together, and which alias reaches which.

        [HttpGet("profiles")]
        public async Task<IActionResult> GetProfiles()
        {
            try { return Ok(await _profiles.GetAllAsync()); }
            catch (Exception ex) { return Failed(ex, "fetching the profiles"); }
        }

        [HttpPost("profiles")]
        public async Task<IActionResult> SaveProfile([FromBody] Model_Models_ServingProfile profile)
        {
            try
            {
                var (saved, error, notFound) = await _profiles.SaveAsync(profile);
                if (saved == null) return notFound ? NotFound(error) : BadRequest(error);
                // The active profile's aliases moved: its servers' contracts may have.
                if (saved.IsActive)
                    foreach (var m in saved.Members)
                        _ = _poke.PokeForTargetIfChangedAsync(m.TargetId, "profile");
                return Ok(saved);
            }
            catch (Exception ex) { return Failed(ex, "saving the profile"); }
        }

        [HttpDelete("profiles/{id}")]
        public async Task<IActionResult> DeleteProfile(int id)
        {
            try
            {
                var (ok, error, notFound) = await _profiles.DeleteAsync(id);
                if (ok) return Ok(new { deleted = id });
                return notFound ? NotFound(error) : BadRequest(error);
            }
            catch (Exception ex) { return Failed(ex, "deleting the profile"); }
        }

        // The dry run of an activation: what stops (and what it serves now), what starts (and
        // with which preset), which machines are touched. Changes nothing.
        [HttpGet("profiles/{id}/plan")]
        public async Task<IActionResult> GetProfilePlan(int id)
        {
            try
            {
                var plan = await _profiles.PlanAsync(id);
                return plan == null ? NotFound($"no profile with id {id}.") : Ok(plan);
            }
            catch (Exception ex) { return Failed(ex, "planning the activation"); }
        }

        [HttpPost("profiles/{id}/activate")]
        public async Task<IActionResult> ActivateProfile(int id, [FromQuery] string? requestedBy = null)
        {
            try
            {
                var (job, error, refusal) = await _activator.ActivateAsync(id, requestedBy ?? "page");
                return refusal switch
                {
                    Service_Models_Serving_Activator.Refusal.None => Ok(new { jobId = job!.Id }),
                    Service_Models_Serving_Activator.Refusal.NotFound => NotFound(error),
                    Service_Models_Serving_Activator.Refusal.Busy => Conflict(error),
                    _ => BadRequest(error)
                };
            }
            catch (Exception ex) { return Failed(ex, "activating the profile"); }
        }

        [HttpGet("profile-jobs/{id}")]
        public async Task<IActionResult> GetProfileJob(int id)
        {
            try
            {
                var job = await _profileDb.GetJobAsync(id);
                return job == null ? NotFound($"no profile activation #{id}.") : Ok(job);
            }
            catch (Exception ex) { return Failed(ex, "fetching the profile activation"); }
        }

        // ---- integrations: the apps a change is pushed to, and the push itself.

        [HttpGet("integration-types")]
        public IActionResult GetIntegrationTypes() => Ok(Service_Models_Serving_IntegrationTypes.All);

        [HttpGet("integrations")]
        public async Task<IActionResult> GetIntegrations()
        {
            try { return Ok(await _integrations.GetAllAsync()); }
            catch (Exception ex) { return Failed(ex, "fetching the integrations"); }
        }

        // One alias of one integration, against the active profile's live contract version:
        //   trued up       - it applied the version the alias carries now;
        //   pending        - the contract moved and it has not run its true-up yet;
        //   unknown        - it has never reported (a walled box, or nothing installed);
        //   not in profile - the active profile does not map the alias.
        // The truth is the app's own report; nothing here is guessed from a poke time.
        public static object AliasState(string alias, IReadOnlyDictionary<string, string> versions,
            IReadOnlyDictionary<string, Service_Database_Manager_Models_ServingIntegrations.AppliedInfo> applied)
        {
            var info = applied.FirstOrDefault(kv => kv.Key.Equals(alias, StringComparison.OrdinalIgnoreCase)).Value;
            var state = !versions.TryGetValue(alias, out var live) ? "not in profile"
                      : string.IsNullOrEmpty(info?.Version) ? "unknown"
                      : live == info!.Version ? "trued up" : "pending";
            return new { state, version = info?.Version, at = info?.At };
        }

        [HttpGet("integrations/status")]
        public async Task<IActionResult> GetIntegrationStatus()
        {
            try
            {
                var versions = await _contracts.VersionsAsync();
                var result = new List<object>();
                foreach (var integration in await _integrations.GetAllAsync())
                {
                    var bound = Service_Database_Manager_Models_ServingIntegrations.AliasesOf(integration);
                    var applied = Service_Database_Manager_Models_ServingIntegrations.AppliedOf(integration);
                    var status = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    foreach (var alias in bound.Count > 0 ? bound : versions.Keys.ToList())
                        status[alias] = AliasState(alias, versions, applied);
                    result.Add(new { id = integration.Id, name = integration.Name, status });
                }
                return Ok(new { versions, integrations = result });
            }
            catch (Exception ex) { return Failed(ex, "fetching the integration status"); }
        }

        [HttpPost("integrations")]
        public async Task<IActionResult> SaveIntegration([FromBody] Model_Models_ServingIntegration integration)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(integration.Name)) return BadRequest("name is required.");

                if (string.IsNullOrWhiteSpace(integration.AppType)) integration.AppType = Service_Models_Serving_IntegrationTypes.Custom;
                var type = Service_Models_Serving_IntegrationTypes.Find(integration.AppType);
                if (type == null)
                    return BadRequest($"appType must be one of: {string.Join(", ", Service_Models_Serving_IntegrationTypes.All.Select(t => t.Id))}.");
                integration.AppType = type.Id;

                if (integration.MachineId.HasValue && await _machines.GetMachineByIdAsync(integration.MachineId.Value) == null)
                    return BadRequest($"no Lab machine with id {integration.MachineId}.");

                if (!string.IsNullOrWhiteSpace(integration.AliasesJson))
                {
                    List<string>? aliases;
                    try { aliases = System.Text.Json.JsonSerializer.Deserialize<List<string>>(integration.AliasesJson!); }
                    catch (System.Text.Json.JsonException) { return BadRequest("aliasesJson is not a JSON array."); }
                    var known = await _profiles.KnownAliasesAsync();
                    var unknown = (aliases ?? new List<string>()).Where(a => !known.Contains(a)).ToList();
                    if (unknown.Count > 0) return BadRequest($"no model server or profile alias named: {string.Join(", ", unknown)}.");
                }

                // ⛔ The same rule as models_set_integration: webhook or none (no ssh), a webhook
                // host on the allow-list, and never a command or key from the caller.
                var stored = integration.Id > 0 ? await _integrations.GetByIdAsync(integration.Id) : null;
                var pokeProblem = Service_Models_Serving_Guard.PokeProblem(integration.PokeJson, ServingPolicy.FromEnvironment(),
                    storedUnchanged: stored != null && string.Equals(stored.PokeJson, integration.PokeJson, StringComparison.Ordinal));
                if (pokeProblem != null) return BadRequest(pokeProblem);

                if (integration.Id > 0)
                {
                    if (!await _integrations.UpdateAsync(integration)) return NotFound($"no integration with id {integration.Id}.");
                    return Ok(await _integrations.GetByIdAsync(integration.Id));
                }
                integration.Id = await _integrations.CreateAsync(integration);
                return Ok(integration);
            }
            catch (Exception ex) { return Failed(ex, "saving the integration"); }
        }

        [HttpDelete("integrations/{id}")]
        public async Task<IActionResult> DeleteIntegration(int id)
        {
            try { return await _integrations.DeleteAsync(id) ? Ok(new { deleted = id }) : NotFound($"no integration with id {id}."); }
            catch (Exception ex) { return Failed(ex, "deleting the integration"); }
        }

        [HttpPost("poke")]
        public async Task<IActionResult> Poke([FromBody] PokeRequest request)
        {
            try
            {
                int? targetId = null;
                if (!string.IsNullOrWhiteSpace(request.Target))
                {
                    // An alias goes through the active profile; a server's id or own alias names it directly.
                    var (resolved, _) = await _profiles.ResolveAsync(request.Target!);
                    var t = resolved?.Target ?? await FindTargetAsync(request.Target);
                    if (t == null) return NotFound($"no model server or alias '{request.Target}'.");
                    targetId = t.Id;
                }
                if (request.IntegrationId == null && targetId == null && !request.All)
                    return BadRequest("pass integrationId, target or all=true.");

                return Ok(await _poke.PokeAsync(targetId, request.IntegrationId, request.All));
            }
            catch (Exception ex) { return Failed(ex, "poking the integrations"); }
        }
    }
}
