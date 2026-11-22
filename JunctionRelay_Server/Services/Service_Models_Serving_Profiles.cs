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

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — PROFILES: which model servers run together and which alias reaches
    // which server. Exactly one profile is active, and every alias anyone asks for (the contract,
    // an applied report, a poke, an integration's status) resolves through it - here, in one place.
    //
    // The rules a profile keeps, checked on every save:
    //   - within one profile an alias reaches exactly one server;
    //   - a machine (head or worker) is in at most one of its servers.
    // A server always answers to its own alias; extra aliases may be the own alias of a server
    // that is NOT in the profile (in "Cluster of four", box-ab and box-cd both reach box-abcd).
    public class Service_Models_Serving_Profiles
    {
        private readonly Service_Database_Manager_Models_ServingProfiles _profiles;
        private readonly Service_Database_Manager_Models_ServingTargets _targets;
        private readonly Service_Database_Manager_Models_Serving _serving;
        private readonly Service_Database_Manager_Models_Catalog _catalog;
        private readonly Service_Database_Manager_Models_ServingJobs _jobs;
        private readonly Service_Database_Manager_Models_ServingIntegrations _integrations;
        private readonly Service_Database_Manager_Lab_Machines _machines;

        public Service_Models_Serving_Profiles(
            Service_Database_Manager_Models_ServingProfiles profiles,
            Service_Database_Manager_Models_ServingTargets targets,
            Service_Database_Manager_Models_Serving serving,
            Service_Database_Manager_Models_Catalog catalog,
            Service_Database_Manager_Models_ServingJobs jobs,
            Service_Database_Manager_Models_ServingIntegrations integrations,
            Service_Database_Manager_Lab_Machines machines)
        {
            _profiles = profiles;
            _targets = targets;
            _serving = serving;
            _catalog = catalog;
            _jobs = jobs;
            _integrations = integrations;
            _machines = machines;
        }

        // ---------------------------------------------------------------- resolution

        // An alias, resolved: the server it reaches, the alias as the profile spells it, the
        // profile, and every alias that reaches the same server (the asked one included).
        public sealed record Resolved(Model_Models_ServingTarget Target, string Alias,
                                      Model_Models_ServingProfile Profile, List<string> Aliases);

        // A member's aliases as they resolve: its server's own alias first, then the extras.
        public static List<string> AliasesOf(Model_Models_ServingProfile.Member member, Model_Models_ServingTarget target)
        {
            var list = new List<string> { target.Alias };
            foreach (var a in member.Aliases ?? new List<string>())
            {
                var alias = (a ?? "").Trim();
                if (alias.Length > 0 && !list.Contains(alias, StringComparer.OrdinalIgnoreCase)) list.Add(alias);
            }
            return list;
        }

        // An alias (or a server id) through one profile. Null + the plain reason when it is not mapped.
        public static (Resolved? Resolved, string? Error) Resolve(Model_Models_ServingProfile? profile,
            IReadOnlyCollection<Model_Models_ServingTarget> targets, string aliasOrId)
        {
            var asked = (aliasOrId ?? "").Trim();
            if (profile == null) return (null, "there is no active serving profile.");

            var byId = targets.ToDictionary(t => t.Id);
            if (int.TryParse(asked, out var id))
            {
                if (!byId.TryGetValue(id, out var byIdTarget)) return (null, $"no model server with id {id}.");
                var member = profile.Members.FirstOrDefault(m => m.TargetId == id);
                if (member == null)
                    return (null, $"model server '{byIdTarget.Alias}' is not in the active profile '{profile.Name}'.");
                return (new Resolved(byIdTarget, byIdTarget.Alias, profile, AliasesOf(member, byIdTarget)), null);
            }

            foreach (var member in profile.Members)
            {
                if (!byId.TryGetValue(member.TargetId, out var target)) continue;
                var aliases = AliasesOf(member, target);
                var hit = aliases.FirstOrDefault(a => a.Equals(asked, StringComparison.OrdinalIgnoreCase));
                if (hit != null) return (new Resolved(target, hit, profile, aliases), null);
            }
            return (null, $"alias '{asked}' is not in the active profile '{profile.Name}'.");
        }

        public async Task<(Resolved? Resolved, string? Error)> ResolveAsync(string aliasOrId) =>
            Resolve(await _profiles.GetActiveAsync(), (await _targets.GetAllAsync()).ToList(), aliasOrId);

        // Every alias of the active profile, resolved. One entry per alias.
        public async Task<List<Resolved>> ActiveAliasesAsync()
        {
            var profile = await _profiles.GetActiveAsync();
            var result = new List<Resolved>();
            if (profile == null) return result;
            var byId = (await _targets.GetAllAsync()).ToDictionary(t => t.Id);
            foreach (var member in profile.Members)
            {
                if (!byId.TryGetValue(member.TargetId, out var target)) continue;
                var aliases = AliasesOf(member, target);
                result.AddRange(aliases.Select(a => new Resolved(target, a, profile, aliases)));
            }
            return result;
        }

        // The aliases reaching each server in the active profile; a server that is not in it has no entry.
        public async Task<Dictionary<int, List<string>>> ActiveAliasesByTargetAsync() =>
            (await ActiveAliasesAsync()).GroupBy(r => r.Target.Id).ToDictionary(g => g.Key, g => g.First().Aliases);

        // A server must be in the active profile to be loaded or staged. Null = it is.
        public async Task<string?> NotInActiveProfileAsync(Model_Models_ServingTarget target)
        {
            var profile = await _profiles.GetActiveAsync();
            if (profile == null) return "there is no active serving profile.";
            return profile.Members.Any(m => m.TargetId == target.Id)
                ? null
                : $"model server '{target.Alias}' is not in the active profile '{profile.Name}' - activate a profile that holds it first.";
        }

        // Every alias a saved thing may name: each server's own alias, and each alias any profile maps.
        public async Task<HashSet<string>> KnownAliasesAsync()
        {
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targets = (await _targets.GetAllAsync()).ToList();
            foreach (var t in targets) known.Add(t.Alias);
            foreach (var p in await _profiles.GetAllAsync())
                foreach (var m in p.Members)
                    foreach (var a in m.Aliases ?? new List<string>())
                        if (!string.IsNullOrWhiteSpace(a)) known.Add(a.Trim());
            return known;
        }

        // ---------------------------------------------------------------- the rules

        // What a profile must keep. Null = fine; otherwise the plain reason. machineNames only
        // makes the reason readable; a machine it does not name is shown by id.
        public static string? Problem(Model_Models_ServingProfile profile,
            IReadOnlyCollection<Model_Models_ServingProfile> all,
            IReadOnlyCollection<Model_Models_ServingTarget> targets,
            IReadOnlyDictionary<int, string>? machineNames = null)
        {
            if (string.IsNullOrWhiteSpace(profile.Name)) return "name is required.";
            if (all.Any(p => p.Id != profile.Id && p.Name.Equals(profile.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
                return $"a profile named '{profile.Name.Trim()}' already exists.";

            var byId = targets.ToDictionary(t => t.Id);
            var members = profile.Members;
            var inProfile = new HashSet<int>();
            foreach (var m in members)
            {
                if (!byId.ContainsKey(m.TargetId)) return $"no model server with id {m.TargetId}.";
                if (!inProfile.Add(m.TargetId)) return $"model server '{byId[m.TargetId].Alias}' is listed twice.";
            }

            // An alias reaches exactly one server.
            var reaches = new Dictionary<string, Model_Models_ServingTarget>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in members)
            {
                var target = byId[m.TargetId];
                foreach (var alias in AliasesOf(m, target))
                {
                    if (alias.Any(char.IsWhiteSpace)) return $"alias '{alias}' cannot contain spaces: it appears in a CLI and in URLs.";
                    if (int.TryParse(alias, out _)) return $"alias '{alias}' cannot be a number: a number is read as a server id.";
                    if (reaches.TryGetValue(alias, out var other) && other.Id != target.Id)
                        return $"alias '{alias}' would reach both '{other.Alias}' and '{target.Alias}' - within a profile an alias reaches one model server.";
                    reaches[alias] = target;
                }
            }

            // A machine is in at most one server.
            var holds = new Dictionary<int, Model_Models_ServingTarget>();
            foreach (var m in members)
            {
                var target = byId[m.TargetId];
                foreach (var machineId in target.AllMachineIds())
                {
                    if (holds.TryGetValue(machineId, out var other) && other.Id != target.Id)
                    {
                        var name = machineNames != null && machineNames.TryGetValue(machineId, out var n) ? n : $"machine #{machineId}";
                        return $"{name} is in both '{other.Alias}' and '{target.Alias}' - a machine serves in one model server at a time.";
                    }
                    holds[machineId] = target;
                }
            }
            return null;
        }

        // The members as they are stored: one per server, the own alias first, no blanks or repeats.
        public static List<Model_Models_ServingProfile.Member> Normalized(Model_Models_ServingProfile profile,
            IReadOnlyCollection<Model_Models_ServingTarget> targets)
        {
            var byId = targets.ToDictionary(t => t.Id);
            return profile.Members
                .Select(m => new Model_Models_ServingProfile.Member
                {
                    TargetId = m.TargetId,
                    Aliases = byId.TryGetValue(m.TargetId, out var t) ? AliasesOf(m, t) : (m.Aliases ?? new List<string>())
                })
                .ToList();
        }

        private async Task<Dictionary<int, string>> MachineNamesAsync() =>
            (await _machines.GetAllMachinesAsync()).ToDictionary(m => m.Id, m => m.Name);

        // ---------------------------------------------------------------- CRUD

        public async Task<List<Model_Models_ServingProfile>> GetAllAsync()
        {
            var targets = (await _targets.GetAllAsync()).ToList();
            var all = await _profiles.GetAllAsync();
            foreach (var p in all) p.Members = Normalized(p, targets);
            return all;
        }

        public async Task<Model_Models_ServingProfile?> GetAsync(int id) =>
            (await GetAllAsync()).FirstOrDefault(p => p.Id == id);

        // Create (id 0) or update. Returns the saved profile, or the reason it was refused.
        public async Task<(Model_Models_ServingProfile? Saved, string? Error, bool NotFound)> SaveAsync(Model_Models_ServingProfile incoming)
        {
            var targets = (await _targets.GetAllAsync()).ToList();
            var all = await _profiles.GetAllAsync();

            Model_Models_ServingProfile profile;
            if (incoming.Id > 0)
            {
                var existing = all.FirstOrDefault(p => p.Id == incoming.Id);
                if (existing == null) return (null, $"no profile with id {incoming.Id}.", true);
                profile = existing;
            }
            else profile = new Model_Models_ServingProfile();

            profile.Name = (incoming.Name ?? "").Trim();
            profile.Description = string.IsNullOrWhiteSpace(incoming.Description) ? null : incoming.Description!.Trim();
            profile.Members = incoming.Members;

            var problem = Problem(profile, all, targets, await MachineNamesAsync());
            if (problem != null) return (null, problem, false);

            // ⛔ The ACTIVE profile cannot drop a server that is serving: only an activation (or a
            // stop) brings a server down, and a server outside the profile cannot be reached.
            if (profile.IsActive)
            {
                var stored = (await _profiles.GetByIdAsync(profile.Id))?.Members ?? new List<Model_Models_ServingProfile.Member>();
                var kept = profile.Members.Select(m => m.TargetId).ToHashSet();
                var rows = (await _serving.GetAllAsync(activeOnly: true)).ToList();
                foreach (var gone in stored.Where(m => !kept.Contains(m.TargetId)))
                {
                    var t = targets.FirstOrDefault(x => x.Id == gone.TargetId);
                    if (t != null && rows.Any(r => r.MachineId == t.MachineId && string.Equals(r.Alias, t.Alias, StringComparison.OrdinalIgnoreCase)))
                        return (null, $"'{t.Alias}' is serving in the active profile - stop it first, or save this as another profile and activate that.", false);
                }
            }
            profile.Members = Normalized(profile, targets);

            if (profile.Id > 0) await _profiles.UpdateAsync(profile);
            else
            {
                // The first profile of an install is the active one: there is always exactly one.
                profile.IsActive = all.Count == 0;
                profile.Id = await _profiles.CreateAsync(profile);
            }
            return (profile, null, false);
        }

        public async Task<(bool Ok, string? Error, bool NotFound)> DeleteAsync(int id)
        {
            var profile = await _profiles.GetByIdAsync(id);
            if (profile == null) return (false, $"no profile with id {id}.", true);
            if (profile.IsActive) return (false, $"'{profile.Name}' is the active profile - activate another one first.", false);
            await _profiles.DeleteAsync(id);
            return (true, null, false);
        }

        // ---------------------------------------------------------------- servers changing under profiles

        // A server about to be saved: would the change break a profile that holds it? Null = no.
        public async Task<string?> TargetChangeProblemAsync(Model_Models_ServingTarget target)
        {
            if (target.Id == 0) return null;
            var targets = (await _targets.GetAllAsync()).Select(t => t.Id == target.Id ? target : t).ToList();
            var all = await _profiles.GetAllAsync();
            var names = await MachineNamesAsync();
            foreach (var p in all.Where(p => p.Members.Any(m => m.TargetId == target.Id)))
            {
                var problem = Problem(p, all, targets, names);
                if (problem != null) return $"profile '{p.Name}': {problem}";
            }
            return null;
        }

        // A NEW server joins the active profile under its own alias when the rules allow, so an
        // install with one profile never has to open Profiles. Returns what it did, for the reply.
        public async Task<string> TargetCreatedAsync(Model_Models_ServingTarget target)
        {
            var targets = (await _targets.GetAllAsync()).ToList();
            var all = await _profiles.GetAllAsync();
            var active = all.FirstOrDefault(p => p.IsActive);
            if (active == null) return "there is no active profile; add it to one on the Serving page.";
            if (active.Members.Any(m => m.TargetId == target.Id)) return $"it is in the active profile '{active.Name}'.";

            var members = active.Members;
            members.Add(new Model_Models_ServingProfile.Member { TargetId = target.Id, Aliases = new List<string> { target.Alias } });
            active.Members = members;
            var problem = Problem(active, all, targets, await MachineNamesAsync());
            if (problem != null)
                return $"it was NOT added to the active profile '{active.Name}' ({problem}) - put it in a profile to use it.";
            active.Members = Normalized(active, targets);
            await _profiles.UpdateAsync(active);
            return $"it was added to the active profile '{active.Name}'.";
        }

        // A deleted server leaves every profile.
        public async Task TargetDeletedAsync(int targetId)
        {
            foreach (var p in await _profiles.GetAllAsync())
            {
                var members = p.Members;
                if (members.RemoveAll(m => m.TargetId == targetId) == 0) continue;
                p.Members = members;
                await _profiles.UpdateAsync(p);
            }
        }

        // ---------------------------------------------------------------- the plan

        public sealed class PlanStop
        {
            public int TargetId { get; set; }
            public string Alias { get; set; } = "";
            public string? DisplayName { get; set; }
            // "<model · quant>" it serves now, from its serving row.
            public string? Serving { get; set; }
            public string? Preset { get; set; }
        }

        public sealed class PlanStart
        {
            public int TargetId { get; set; }
            public string Alias { get; set; } = "";
            public string? DisplayName { get; set; }
            // Its last-good preset: what the activation loads. Null = it is left idle.
            public string? Preset { get; set; }
        }

        public sealed class PlanSame
        {
            public int TargetId { get; set; }
            public string Alias { get; set; } = "";
        }

        public sealed class Plan
        {
            public int ProfileId { get; set; }
            public string ProfileName { get; set; } = "";
            public List<PlanStop> Stopping { get; set; } = new();
            public List<PlanStart> Starting { get; set; } = new();
            public List<PlanSame> Unchanged { get; set; } = new();
            public List<string> Machines { get; set; } = new();
            public List<string> Warnings { get; set; } = new();
            // Set when the activation cannot run at all (a rule broken since the profile was saved).
            [System.Text.Json.Serialization.JsonIgnore]
            public string? Blocked { get; set; }
            // A server in the plan has a job running: the activation is refused until it ends.
            [System.Text.Json.Serialization.JsonIgnore]
            public string? Busy { get; set; }
        }

        // The dry run of an activation: which servers stop and what each serves now, which start
        // and with which preset, which machines are touched. Changes nothing.
        public async Task<Plan?> PlanAsync(int profileId)
        {
            var targets = (await _targets.GetAllAsync()).ToList();
            var all = await _profiles.GetAllAsync();
            var next = all.FirstOrDefault(p => p.Id == profileId);
            if (next == null) return null;
            var current = all.FirstOrDefault(p => p.IsActive);
            var byId = targets.ToDictionary(t => t.Id);
            var names = await MachineNamesAsync();

            var plan = new Plan { ProfileId = next.Id, ProfileName = next.Name };
            plan.Blocked = Problem(next, all, targets, names);
            if (plan.Blocked != null) plan.Warnings.Add($"This profile cannot be activated: {plan.Blocked}");

            var nextIds = next.Members.Select(m => m.TargetId).Where(byId.ContainsKey).ToList();
            var currentIds = (current?.Members.Select(m => m.TargetId) ?? Enumerable.Empty<int>()).Where(byId.ContainsKey).ToHashSet();
            if (current != null && current.Id == next.Id)
            {
                plan.Unchanged = nextIds.Select(id => new PlanSame { TargetId = id, Alias = byId[id].Alias }).ToList();
                return plan;
            }

            var rows = (await _serving.GetAllAsync(activeOnly: true)).ToList();
            var touched = new List<int>();

            // Leaving: in the active profile, not in this one, and serving something.
            foreach (var id in currentIds.Where(id => !nextIds.Contains(id)).OrderBy(id => byId[id].Alias, StringComparer.OrdinalIgnoreCase))
            {
                var t = byId[id];
                var row = rows.FirstOrDefault(r => r.MachineId == t.MachineId &&
                                                   string.Equals(r.Alias, t.Alias, StringComparison.OrdinalIgnoreCase));
                if (row == null) continue;
                var entry = await _catalog.GetByIdAsync(row.ModelId);
                var what = entry?.Name ?? $"model #{row.ModelId}";
                plan.Stopping.Add(new PlanStop
                {
                    TargetId = t.Id,
                    Alias = t.Alias,
                    DisplayName = t.DisplayName,
                    Serving = string.IsNullOrWhiteSpace(row.Quant) ? what : $"{what} · {row.Quant}",
                    Preset = await _jobs.LastGoodPresetAsync(t.Id)
                });
                touched.AddRange(t.AllMachineIds());
                if (!t.Enabled) plan.Warnings.Add($"{t.DisplayName ?? t.Alias} is disabled, so it cannot be stopped from here.");
            }

            foreach (var id in nextIds)
            {
                var t = byId[id];
                if (currentIds.Contains(id))
                {
                    plan.Unchanged.Add(new PlanSame { TargetId = t.Id, Alias = t.Alias });
                    continue;
                }
                var preset = t.Kind == "static" ? null : await _jobs.LastGoodPresetAsync(t.Id);
                plan.Starting.Add(new PlanStart { TargetId = t.Id, Alias = t.Alias, DisplayName = t.DisplayName, Preset = preset });
                touched.AddRange(t.AllMachineIds());
                if (!t.Enabled) plan.Warnings.Add($"{t.DisplayName ?? t.Alias} is disabled: it is left idle.");
                else if (preset == null && t.Kind != "static")
                    plan.Warnings.Add($"{t.DisplayName ?? t.Alias} has no last-good preset: it is left idle - LOAD one after the switch.");
            }

            plan.Machines = touched.Distinct().Select(id => names.TryGetValue(id, out var n) ? n : $"machine #{id}").ToList();

            if (plan.Stopping.Count > 0)
                plan.Warnings.Insert(0, $"Stopping ends every request on {string.Join(", ", plan.Stopping.Select(s => s.DisplayName ?? s.Alias))}, including a live session.");

            // An integration bound to an alias this profile does not map stops resolving.
            var mapped = next.Members.Where(m => byId.ContainsKey(m.TargetId))
                .SelectMany(m => AliasesOf(m, byId[m.TargetId])).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var integration in (await _integrations.GetAllAsync()).Where(i => i.Enabled))
            {
                var lost = Service_Database_Manager_Models_ServingIntegrations.AliasesOf(integration)
                    .Where(a => !mapped.Contains(a)).ToList();
                if (lost.Count > 0)
                    plan.Warnings.Add($"{integration.Name} binds {string.Join(", ", lost)}, which this profile does not map.");
            }

            foreach (var id in plan.Stopping.Select(s => s.TargetId).Concat(plan.Starting.Select(s => s.TargetId)))
            {
                var job = await _jobs.ActiveForTargetAsync(id);
                if (job == null) continue;
                plan.Busy = $"{byId[id].Alias} has job #{job.Id} in phase {job.Phase} - wait for it or cancel it first.";
                plan.Warnings.Add(plan.Busy);
                break;
            }
            return plan;
        }
    }
}
