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

using System.ComponentModel;
using System.Text;
using System.Text.Json;
using JunctionRelayServer.Models;
using ModelContextProtocol.Server;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — MCP tool surface. Self-contained alongside the rest of
    // the module: removing this file plus its DI registration removes the tools. Shares
    // the /mcp endpoint and key with the Lab tools — same box, same trust boundary.
    //
    // This is the true-state replacement for the prose model docs: what is archived,
    // what holds which slot, and what was measured.
    //
    // ⚠️ Do not add regex validation attributes to tool parameters. Tool schemas are
    // converted to a constrained grammar by llama.cpp-backed runtimes, which reject any
    // unanchored `pattern` and fail the whole request — not just the offending tool.
    [McpServerToolType]
    public sealed class Service_Models_MCP_Tools
    {
        private readonly IServiceScopeFactory _scopeFactory;
        // sourceRepo -> the model's Hugging Face id, so a 35-row run asks Hugging Face once per repo.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> ResolvedRepos = new(StringComparer.OrdinalIgnoreCase);

        public Service_Models_MCP_Tools(IServiceScopeFactory scopeFactory)
        {
            _scopeFactory = scopeFactory;
        }

        // ------------------------------------------------------------------
        // Rendering helpers — one line per row, adaptive detail like lab_query:
        // a single match renders every field, a list renders one line each.
        // ------------------------------------------------------------------

        private static string RenderEntryLine(Model_Models_CatalogEntry e,
                                              Dictionary<int, string> nameById,
                                              Dictionary<int, string> machineNames,
                                              Dictionary<int, string> locationByModel)
        {
            var parts = new List<string> { $"[{e.Id}] {e.Name}" };
            if (e.ParamsB.HasValue) parts.Add($"{e.ParamsB:0.#}B");
            if (!string.IsNullOrWhiteSpace(e.Architecture))
                parts.Add(e.ActiveParamsB.HasValue ? $"{e.Architecture} {e.ActiveParamsB:0.#}B active" : e.Architecture);
            if (!string.IsNullOrWhiteSpace(e.ReleaseDate)) parts.Add($"released {e.ReleaseDate}");
            if (!string.IsNullOrWhiteSpace(e.Quant)) parts.Add(e.Quant!);
            if (e.ContextLength.HasValue) parts.Add($"{e.ContextLength / 1024}K ctx");
            if (!string.IsNullOrWhiteSpace(e.KvCachePrecision)) parts.Add($"kv {e.KvCachePrecision}");
            if (e.SizeGb.HasValue) parts.Add($"{e.SizeGb:0.##}GB");
            parts.Add(e.Status);
            var runsOn = RunsOnText(e.RunsOnJson, machineNames);
            if (runsOn != "") parts.Add($"runs on {runsOn}");
            if (locationByModel.TryGetValue(e.Id, out var loc)) parts.Add($"in {loc}");
            else if (locationByModel.Count > 0) parts.Add("NOT FOUND ON DISK");
            if (e.SupersededById.HasValue)
                parts.Add($"superseded by {(nameById.TryGetValue(e.SupersededById.Value, out var n) ? n : $"#{e.SupersededById}")}");
            return string.Join(" | ", parts);
        }

        private static string RenderEntryFull(Model_Models_CatalogEntry e,
                                              Dictionary<int, string> nameById,
                                              Dictionary<int, string> machineNames,
                                              Dictionary<int, string> locationByModel)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"[{e.Id}] {e.Name} ({e.Status})");
            sb.AppendLine($"  hf id: {e.HfId ?? "none - set one with models_update_model hfId"}");
            if (!string.IsNullOrWhiteSpace(e.Family)) sb.AppendLine($"  family: {e.Family}");
            if (e.ParamsB.HasValue) sb.AppendLine($"  params: {e.ParamsB:0.#}B");
            if (!string.IsNullOrWhiteSpace(e.Architecture))
                sb.AppendLine($"  architecture: {e.Architecture}" + (e.ActiveParamsB.HasValue ? $" - {e.ActiveParamsB:0.#}B active per token" : ""));
            if (!string.IsNullOrWhiteSpace(e.ReleaseDate)) sb.AppendLine($"  released: {e.ReleaseDate}");
            if (!string.IsNullOrWhiteSpace(e.Quant)) sb.AppendLine($"  quant: {e.Quant}");
            var quantRows = RenderQuants(e.QuantsJson);
            if (!string.IsNullOrWhiteSpace(quantRows))
            {
                sb.AppendLine("  quants held (⚠️ the size below is their TOTAL, not any one of them):");
                sb.Append(quantRows);
            }
            if (e.ContextLength.HasValue) sb.AppendLine($"  context: {e.ContextLength} tokens");
            if (!string.IsNullOrWhiteSpace(e.KvCachePrecision)) sb.AppendLine($"  kv cache: {e.KvCachePrecision}");
            if (e.SizeGb.HasValue) sb.AppendLine($"  size: {e.SizeGb:0.##} GB (measured)");
            if (!string.IsNullOrWhiteSpace(e.TraitsJson)) sb.AppendLine($"  traits: {e.TraitsJson}");
            var runsOn = RunsOnText(e.RunsOnJson, machineNames);
            if (runsOn != "") sb.AppendLine($"  runs on: {runsOn}");
            if (locationByModel.TryGetValue(e.Id, out var loc)) sb.AppendLine($"  location: {loc} (measured on disk)");
            else if (locationByModel.Count > 0) sb.AppendLine("  location: NOT FOUND ON DISK in any storage location");
            if (e.SupersededById.HasValue)
                sb.AppendLine($"  superseded by: {(nameById.TryGetValue(e.SupersededById.Value, out var n) ? n : $"#{e.SupersededById}")}");
            if (!string.IsNullOrWhiteSpace(e.Notes)) sb.AppendLine($"  notes: {e.Notes}");
            return sb.ToString().TrimEnd();
        }

        // ⚠️ Accept a boolean written either way. An MCP client caches the tool
        // schema it connected with, so a client older than a new bool parameter
        // has no type for it and sends the STRING "true" - which a bool?
        // parameter rejects with an unhandled JsonException (hit
        // adding mtp/vision here). The value is unambiguous either way, and
        // refusing it only punishes a client for being older than the server.
        private static bool? AsBool(System.Text.Json.JsonElement? e)
        {
            if (e == null) return null;
            var v = e.Value;
            switch (v.ValueKind)
            {
                case System.Text.Json.JsonValueKind.True: return true;
                case System.Text.Json.JsonValueKind.False: return false;
                case System.Text.Json.JsonValueKind.String:
                    return bool.TryParse(v.GetString(), out var b) ? b : (bool?)null;
                case System.Text.Json.JsonValueKind.Number:
                    return v.TryGetInt32(out var i) ? i != 0 : (bool?)null;
                default: return null;
            }
        }

        // The quants held, each with its own size and capability. ⛔ WITHOUT THIS the
        // catalog can only say "we own six quants of this" and "131 GB in total" - so
        // "how big is the Q4_K_XL?" and "does this quant have MTP?" were unanswerable,
        // including for the mtp flag the matrix now depends on.
        private static string RenderQuants(string? quantsJson)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(quantsJson ?? "[]");
                if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return "";
                var sb = new StringBuilder();
                foreach (var q in doc.RootElement.EnumerateArray())
                {
                    var name = q.TryGetProperty("quant", out var n) ? n.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var bits = new List<string>();
                    if (q.TryGetProperty("sizeGb", out var g) && g.TryGetDouble(out var gb))
                        bits.Add($"{gb:0.##} GB");
                    // Absent means UNCHECKED, and that is not the same as false.
                    if (q.TryGetProperty("mtp", out var m))
                        bits.Add(m.ValueKind == System.Text.Json.JsonValueKind.True
                            ? "MTP in the weights" : "no MTP in the weights");
                    sb.AppendLine($"    - {name}{(bits.Count > 0 ? " · " + string.Join(" · ", bits) : "")}");
                }
                return sb.ToString();
            }
            catch { return ""; }
        }

        private static string Short(string? s, int n) =>
            string.IsNullOrWhiteSpace(s) ? "" : (s!.Length <= n ? s : s[..(n - 1)] + "…");

        // The SETUP a row was measured under, as one readable line. Everything
        // here decides the number, so an agent reading it can explain a result
        // without being shown the page.
        private static string SetupOf(Model_Models_Benchmark b)
        {
            var p = new List<string>();
            if (!string.IsNullOrWhiteSpace(b.Quant)) p.Add(b.Quant!);
            if (b.ContextTokens.HasValue) p.Add($"{b.ContextTokens / 1024}K ctx");
            p.Add(b.Slots.HasValue ? $"{b.Slots} slots" : "4 slots");
            p.Add($"kv {(string.IsNullOrWhiteSpace(b.KvPrecision) ? "f16 (default)" : b.KvPrecision)}");
            if (b.Mtp == true) p.Add("MTP");
            if (b.Vision == true) p.Add("vision");
            if (b.Vision == false) p.Add("no vision");
            if (b.WeightsGb.HasValue) p.Add($"{b.WeightsGb:0.#} GB weights");
            // Placement - the part that explains an order-of-magnitude gap.
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(b.ConfigJson ?? "{}");
                var r = doc.RootElement;
                if (r.TryGetProperty("n_cpu_moe", out var moe)) p.Add($"experts→RAM ({moe})");
                if (r.TryGetProperty("load_mode", out var lm))
                {
                    var v = lm.GetString();
                    p.Add(v == "none" ? "resident (no mmap)" : $"mmap ({v})");
                }
                if (r.TryGetProperty("tensor_split", out var ts)) p.Add($"split {ts.GetString()}");
                if (r.TryGetProperty("ubatch", out var ub)) p.Add($"ub {ub}");
                if (r.TryGetProperty("tensor_overrides", out var ov) && ov.ValueKind == System.Text.Json.JsonValueKind.Array)
                    p.Add("-ot " + string.Join(",", ov.EnumerateArray().Select(x => x.GetString())));
            }
            catch { /* extras are optional */ }
            if (!string.IsNullOrWhiteSpace(b.Engine)) p.Add($"engine {b.Engine}");
            if (!string.IsNullOrWhiteSpace(b.Thinking)) p.Add($"thinking {b.Thinking}");
            return string.Join(" · ", p);
        }

        // Same, from a stored configJson alone (fit verdicts have no row).
        private static string SetupOf(string? configJson)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(configJson ?? "{}");
                var r = doc.RootElement;
                var p = new List<string>();
                foreach (var name in new[] { "quant", "ctx", "cache_k", "parallel", "spec_type",
                                             "n_cpu_moe", "load_mode", "tensor_split", "ubatch" })
                    if (r.TryGetProperty(name, out var v))
                        p.Add($"{name}={v}");
                return p.Count > 0 ? string.Join(" · ", p) : "(no config recorded)";
            }
            catch { return "(no config recorded)"; }
        }

        // Group a model's rows into (machine × setup) cells and render the
        // headline figures with the setup that earned them.
        private static string RenderSetups(List<Model_Models_Benchmark> rows,
                                           Dictionary<int, string> machineNames)
        {
            if (rows.Count == 0) return "";
            var sb = new StringBuilder();
            var groups = rows
                .Where(b => b.MachineId.HasValue)
                .GroupBy(b => (mach: b.MachineId!.Value, setup: SetupOf(b)))
                .OrderBy(g => machineNames.TryGetValue(g.Key.mach, out var n) ? n : "")
                .ToList();
            if (groups.Count == 0) return "";
            sb.AppendLine("  measured (latest per setup):");
            foreach (var g in groups)
            {
                var box = machineNames.TryGetValue(g.Key.mach, out var n) ? n : $"#{g.Key.mach}";
                double? Latest(string metric, string? scen = null) => g
                    .Where(b => b.Metric == metric && (scen == null || b.Scenario == scen))
                    .OrderByDescending(b => b.CapturedAt).Select(b => (double?)b.Value).FirstOrDefault();

                // Contract v3: scenarios are prompt depths. The three matrix rungs.
                var (each, tot, nStreams, xDepthK, xSuspect) = Streams(g);
                var w = Latest("gpu_watts_avg", "32k") ?? Latest("gpu_watts_avg", "4k");
                var vram = Latest("vram_gb");
                var disk = Latest("disk_read_mbs");

                var bits = new List<string>();
                foreach (var rung in LadderRungs)
                {
                    var rp = Latest("prompt_tok_s", rung); var rg = Latest("gen_tok_s", rung);
                    if (rp.HasValue || rg.HasValue) bits.Add($"{rung} {rp:0} / {rg:0.#}");
                    else if (Latest("rung_failed", rung).HasValue) bits.Add($"{rung} FAILED");
                }
                if (each.HasValue || tot.HasValue) bits.Add(StreamsText(each, tot, nStreams, xDepthK, xSuspect, false));
                if (w.HasValue) bits.Add($"{w:0} W");
                if (vram.HasValue) bits.Add($"{vram:0.#} GB VRAM");
                // The paging tell: RAM-resident reads ~0, an SSD-paged run reads
                // hundreds of MB/s and runs an order of magnitude slower.
                if (disk.HasValue) bits.Add(disk >= 50 ? $"⚠ PAGING FROM DISK {disk:0} MB/s" : $"disk {disk:0.#} MB/s");
                var when = g.Max(b => b.CapturedAt);

                sb.AppendLine($"    {box}: {string.Join(" · ", bits)}  ({when:yyyy-MM-dd})");
                sb.AppendLine($"      setup: {g.Key.setup}");
            }
            return sb.ToString();
        }

        private static async Task<Dictionary<int, string>> MachineNamesAsync(IServiceScope scope)
        {
            var machines = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Lab_Machines>();
            return (await machines.GetAllMachinesAsync()).ToDictionary(m => m.Id, m => m.Name);
        }

        // Location per model, from the last storage refresh: "Hot 113.2 GB · Replaceable 612 GB".
        private static async Task<Dictionary<int, string>> LocationTextAsync(IServiceScope scope)
        {
            var storage = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Storage>();
            var locations = (await storage.GetLocationsAsync()).ToList();
            var order = locations.Select((l, i) => (l.Id, i)).ToDictionary(x => x.Id, x => x.i);
            var names = locations.ToDictionary(l => l.Id, l => l.Name);
            return (await storage.GetFoldersAsync())
                .Where(f => f.ModelId.HasValue && names.ContainsKey(f.LocationId))
                .GroupBy(f => f.ModelId!.Value)
                .ToDictionary(g => g.Key, g => string.Join(" · ", g
                    .GroupBy(f => f.LocationId)
                    .OrderBy(l => order[l.Key])
                    .Select(l => $"{names[l.Key]} {Gb(l.Sum(f => f.SizeBytes)):0.#} GB")));
        }

        private static double Gb(long bytes) => bytes / 1e9;

        // Runs on: an ENTERED list of Lab machine ids on the catalog entry. A bad or
        // absent value reads as "not stated", never as a guess from the ledger.
        private static List<int> RunsOnIds(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<int>();
            try { return System.Text.Json.JsonSerializer.Deserialize<List<int>>(json) ?? new List<int>(); }
            catch (System.Text.Json.JsonException) { return new List<int>(); }
        }

        private static string RunsOnText(string? json, Dictionary<int, string> machineNames) =>
            string.Join(" · ", RunsOnIds(json)
                .Select(id => machineNames.TryGetValue(id, out var n) ? n : $"#{id}")
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));

        // Comma-separated machine names -> the JSON id array. Each name is matched
        // against the Lab inventory like a model server's machine (an exact name
        // wins over a partial one); '' clears the list.
        private static (string? Json, string? Error) ResolveRunsOn(string runsOn, Dictionary<int, string> machineNames)
        {
            var ids = new SortedSet<int>();
            foreach (var name in runsOn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var hits = machineNames.Where(kv => kv.Value.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count == 0)
                    hits = machineNames.Where(kv => kv.Value.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count == 0) return (null, $"No Lab machine matching '{name}'. Add it to the Lab inventory first.");
                if (hits.Count > 1) return (null, $"'{name}' matches several machines: {string.Join(", ", hits.Select(h => h.Value))}. Be more specific.");
                ids.Add(hits[0].Key);
            }
            return (ids.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(ids), null);
        }

        // ------------------------------------------------------------------
        // Tools
        // ------------------------------------------------------------------

        [McpServerTool(Name = "models_query")]
        [Description("The model catalog, serving map and measurements. No arguments = " +
                     "every model with its serving assignments. 'search' narrows by " +
                     "name/family/quant/notes; exactly one match returns the full record, " +
                     "its serving slots and recent benchmarks. status filters the catalog " +
                     "(active, superseded). Use this instead of recalling model " +
                     "facts from prose docs - this is the true state.")]
        public async Task<string> ModelsQueryAsync(
            [Description("Free text matched against name, family, quant, traits and notes.")]
            string? search = null,
            [Description("Catalog status filter: active or superseded.")]
            string? status = null,
            [Description("Machine name, full or partial. Returns what that box serves or runs.")]
            string? machine = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Catalog>();
            var serving = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Serving>();
            var benchmarks = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Benchmarks>();

            var entries = (await catalog.GetAllAsync()).ToList();
            var nameById = entries.ToDictionary(e => e.Id, e => e.Name);
            var machineNames = await MachineNamesAsync(scope);
            var locationByModel = await LocationTextAsync(scope);
            var assignments = (await serving.GetAllAsync()).ToList();

            // A BOX is a model server: it names its head machine and, on a cluster, its workers.
            // A cluster serves from its head and the rest work for it, so the serving row names
            // only the head. Without the target, Spark B answered "serves nothing" and the pair
            // read as one machine.
            var labMachines = (await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Lab_Machines>().GetAllMachinesAsync()).ToList();
            var targets = (await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>().GetAllAsync()).ToList();

            List<int> MembersOf(Model_Models_ServingTarget t) => t.AllMachineIds().ToList();

            // The machine as a serving line names it: alone, or its box's machines that are
            // here (an incoming one does not serve yet), the serving machine first.
            string BoxText(int? machineId)
            {
                if (!machineId.HasValue || !machineNames.TryGetValue(machineId.Value, out var name)) return "untracked box";
                var target = targets.FirstOrDefault(t => MembersOf(t).Contains(machineId.Value));
                if (target == null) return name;
                var here = MembersOf(target)
                    .Select(id => labMachines.FirstOrDefault(m => m.Id == id))
                    .Where(m => m != null && (m!.Id == machineId.Value || m.Status is "active" or "retiring"))
                    .OrderBy(m => m!.Id == machineId.Value ? 0 : 1).Select(m => m!.Name).ToList();
                return here.Count < 2 ? name : $"{string.Join(" + ", here)} ({target.DisplayName ?? target.Alias})";
            }

            if (!string.IsNullOrWhiteSpace(status))
                entries = entries.Where(e => e.Status.Equals(status, StringComparison.OrdinalIgnoreCase)).ToList();

            if (!string.IsNullOrWhiteSpace(machine))
            {
                var machineIds = machineNames
                    .Where(kv => kv.Value.Contains(machine, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Key).ToHashSet();
                if (machineIds.Count == 0) return $"No machine matching '{machine}'.";
                // Every machine in the same box answers for it: asking for Spark B returns the pair.
                foreach (var t in targets.Where(t => MembersOf(t).Any(machineIds.Contains)).ToList())
                    machineIds.UnionWith(MembersOf(t));
                // Active rows only: a retired row is history, and matching it listed
                // models the box no longer serves (DeepSeek under the Acer after its
                // planned row was retired).
                var modelIds = assignments.Where(a => a.Status == "active" && a.MachineId.HasValue && machineIds.Contains(a.MachineId.Value))
                                          .Select(a => a.ModelId).ToHashSet();
                entries = entries.Where(e => modelIds.Contains(e.Id)
                                             || RunsOnIds(e.RunsOnJson).Any(machineIds.Contains)).ToList();
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                bool Hit(string? s) => s != null && s.Contains(search, StringComparison.OrdinalIgnoreCase);
                entries = entries.Where(e => Hit(e.Name) || Hit(e.Family) || Hit(e.Quant) ||
                                             Hit(e.Architecture) || Hit(e.TraitsJson) || Hit(e.Notes)).ToList();
            }

            if (entries.Count == 0) return "No models match. The catalog fills from storage: add a location (models_set_storage_location), run models_refresh_storage, then make new folders models with models_assign_storage_folder newModel=true.";

            string ServingLine(Model_Models_ServingAssignment a, int notesMax)
            {
                var box = BoxText(a.MachineId);
                // The assignment id leads the line: models_delete_serving removes a row by it,
                // and a LOAD writes the row that carries the machine's alias.
                var bits = new List<string> { $"#{a.Id}", box };
                if (a.EndpointPort.HasValue) bits.Add($":{a.EndpointPort}");
                bits.Add(a.Mode);
                // ⛔ WHAT THE SLOT SERVES. The cloud mirror rendered this and the local
                // server - which owns the data - did not, so an agent on the box could
                // see WHICH alias a machine runs but not at what quant or window.
                // Never read these off the catalog: it is a CHECKPOINT and
                // lists every quant owned of it.
                var setup = new List<string>();
                if (!string.IsNullOrWhiteSpace(a.Quant)) setup.Add(a.Quant!);
                if (a.ContextTokens.HasValue) setup.Add($"{a.ContextTokens / 1024}K");
                if (!string.IsNullOrWhiteSpace(a.KvPrecision)) setup.Add($"kv {a.KvPrecision}");
                if (a.Slots.HasValue) setup.Add($"{a.Slots} slots");
                if (a.Mtp == true) setup.Add("MTP");
                if (!string.IsNullOrWhiteSpace(a.Thinking)) setup.Add($"thinking {a.Thinking}");
                if (a.Vision == true) setup.Add("vision");
                if (a.WeightsGb.HasValue) setup.Add($"{a.WeightsGb:0.#} GB");
                if (!string.IsNullOrWhiteSpace(a.Engine)) setup.Add(a.Engine!);
                if (a.SharedKv == true) setup.Add("each stream the whole window, shared pool" + (a.PoolTokens.HasValue ? $" {a.PoolTokens / 1024}K" : ""));
                if (setup.Count > 0) bits.Add("[" + string.Join(" · ", setup) + "]");
                if (a.SharesWith.HasValue) bits.Add($"preset of #{a.SharesWith} (same process, no extra load)");
                if (a.OnCard) bits.Add(string.IsNullOrWhiteSpace(a.CardLabel) ? $"on card #{a.CardOrder}" : $"on card as '{a.CardLabel}' #{a.CardOrder}");
                if (!string.IsNullOrWhiteSpace(a.Alias)) bits.Add($"as '{a.Alias}'");
                if (a.IsDefault) bits.Add("default");
                if (a.Status != "active") bits.Add(a.Status);
                // ⚠️ The notes say whether a row is live, planned or a fallback. Without
                // them a pair's planned bake-off rows read as one machine running all
                // three models.
                if (!string.IsNullOrWhiteSpace(a.Notes)) bits.Add($"- {Short(a.Notes, notesMax)}");
                return string.Join(" ", bits);
            }

            // One match: full record + serving + recent measurements.
            if (entries.Count == 1)
            {
                var e = entries[0];
                var sb = new StringBuilder();
                sb.AppendLine(RenderEntryFull(e, nameById, machineNames, locationByModel));

                var slots = assignments.Where(a => a.ModelId == e.Id).ToList();
                if (slots.Count > 0)
                {
                    sb.AppendLine("  serving:");
                    foreach (var a in slots) sb.AppendLine($"    - {ServingLine(a, int.MaxValue)}");
                }

                // ⚠️ Rolled up per (machine × SETUP), not a flat list of numbers.
                // A bare list cannot say which run a figure came from, that two
                // KV variants of the same quant exist, or why one is slower -
                // so an agent had to be shown a screenshot to hold a
                // conversation about results.
                var rows = (await benchmarks.GetForModelAsync(e.Id)).ToList();
                sb.Append(RenderSetups(rows, machineNames));

                var verdicts = (await scope.ServiceProvider
                        .GetRequiredService<Service_Database_Manager_Models_FitVerdicts>()
                        .GetAllAsync())
                    .Where(v => v.ModelId == e.Id).ToList();
                if (verdicts.Count > 0)
                {
                    sb.AppendLine("  will NOT load:");
                    foreach (var v in verdicts)
                    {
                        var box = machineNames.TryGetValue(v.MachineId, out var vn) ? vn : $"#{v.MachineId}";
                        sb.AppendLine($"    {box}: {Short(v.Reason, 120)}");
                        sb.AppendLine($"      attempted: {SetupOf(v.ConfigJson)}");
                    }
                }

                var scores = (await scope.ServiceProvider
                        .GetRequiredService<Service_Database_Manager_Models_ReferenceScores>()
                        .GetAllAsync())
                    .Where(r => r.ModelId == e.Id).OrderBy(r => r.Benchmark).ToList();
                if (scores.Count > 0)
                {
                    sb.AppendLine("  published scores (the checkpoint, NOT the quant served):");
                    foreach (var r in scores)
                    {
                        // ⚠️ Provenance first: it decides how much the number is worth.
                        var cond = new List<string>();
                        if (!string.IsNullOrWhiteSpace(r.Provenance)) cond.Add(r.Provenance!);
                        else cond.Add("provenance unestablished");
                        if (!string.IsNullOrWhiteSpace(r.EvaluatedPrecision)) cond.Add(r.EvaluatedPrecision!);
                        if (!string.IsNullOrWhiteSpace(r.Scaffold)) cond.Add(r.Scaffold!);
                        if (r.EvaluatedContextTokens.HasValue) cond.Add($"{r.EvaluatedContextTokens / 1024}K ctx");
                        sb.AppendLine($"    {r.Benchmark} {r.Score:0.##} [{string.Join(" · ", cond)}] - {r.Source}"
                                      + (string.IsNullOrWhiteSpace(r.Notes) ? "" : $" ({Short(r.Notes, 80)})"));
                    }
                }
                return sb.ToString().TrimEnd();
            }

            // Many: one line each, with serving boxes appended.
            var outSb = new StringBuilder();
            outSb.AppendLine($"{entries.Count} model(s):");
            foreach (var e in entries)
            {
                var slots = assignments.Where(a => a.ModelId == e.Id && a.Status == "active").ToList();
                var line = RenderEntryLine(e, nameById, machineNames, locationByModel);
                if (slots.Count > 0)
                    line += " | serves: " + string.Join(", ", slots.Select(a => ServingLine(a, 160)));
                outSb.AppendLine(line);
            }
            return outSb.ToString().TrimEnd();
        }


        // ⛔ THE CATALOG IS MODELS, NEVER CONFIGURATIONS. This is the guard for the
        // mistake that keeps recurring: naming a catalog entry after a serving id, so
        // one downloaded model sprouts an entry per quant/window/flag. Returns the
        // reason a name is config-shaped, or null if the name names a model.
        internal static string? ConfigShapedName(string name)
        {
            var n = name.Trim().ToLowerInvariant();
            if (System.Text.RegularExpressions.Regex.IsMatch(n, @"-\d+k(-|$)"))
                return "it carries a context window";
            if (n.EndsWith("-mtp") || n.Contains("-mtp-"))
                return "it carries an MTP flag";
            if (System.Text.RegularExpressions.Regex.IsMatch(n, @"-(iq\d|q\d)(_[a-z0-9]+)*(-[a-z]+)?$"))
                return "it carries a quant tier";
            if (System.Text.RegularExpressions.Regex.IsMatch(n, @"-(f16|bf16|fp8|nvfp4)$"))
                return "it carries a precision";
            return null;
        }

        // The identity of a SETUP, for asking whether a cell has been measured.
        // Same fields the matrix keys its rows on - a different quant, window,
        // KV precision, slot count, MTP or vision setting is a different cell,
        // not a newer number for the same one.
        // The metrics the SPEED matrix owns. Anything else is a scored result from
        // some other suite and belongs in its own section - matched explicitly so
        // a new metric never silently lands in a throughput column.
        private static readonly HashSet<string> SpeedMetrics = new(StringComparer.OrdinalIgnoreCase)
        {
            "gen_tok_s", "prompt_tok_s", "gen_tok_s_aggregate",
            "gpu_watts_avg", "vram_gb", "cold_load_s", "disk_read_mbs", "engram_read_mbs",
            "vram_shared_gb",   // the Windows paging tell
            "ttft_s", "draft_accept",   // contract v3: per depth rung
            "llb_pp512", "llb_tg128",   // v3.1: llama-bench's own numbers at the rung's depth
            "rung_failed",   // a rung attempted and dead: value 1, the engine's cause in notes
        };
        // Every rung of the v3 ladder. The digest printed three (4k/32k/128k) and a
        // measured 256k rung was invisible to every MCP reader.
        private static readonly string[] LadderRungs = { "4k", "16k", "32k", "64k", "128k", "256k" };
        private static readonly System.Text.RegularExpressions.Regex StreamsScenario = new(@"^(\d+)k_x(\d+)$");
        // The newest `<depth>_xN` run: each, total, N and the run's own depth. The suite runs as
        // many streams as it was told - a 1-slot entry runs one - so N is read, never assumed to
        // be 4 (a 4k_x1 run would print an empty "each" and a total under an "x4" label). v5 runs
        // the stage at the deepest rung the window fits, so the depth is read from the scenario,
        // never assumed to be 4K.
        // ⛔ `suspect` = each above total, which cannot describe simultaneous streams: the engine
        // serialized the run, each reads near-solo speed and the TOTAL is the honest figure for
        // concurrent use (2026-10-24, the coding pair's v4 "67 each / 30 total").
        private static (double? each, double? tot, int? n, int? depthK, bool suspect) Streams(IEnumerable<Model_Models_Benchmark> rows)
        {
            var run = rows.Where(b => b.Scenario != null && StreamsScenario.IsMatch(b.Scenario)
                                      && (b.Metric == "gen_tok_s" || b.Metric == "gen_tok_s_aggregate"))
                          .OrderByDescending(b => b.CapturedAt).ToList();
            if (run.Count == 0) return (null, null, null, null, false);
            var scen = run[0].Scenario!;
            var m = StreamsScenario.Match(scen);
            var n = int.Parse(m.Groups[2].Value);
            var depthK = int.Parse(m.Groups[1].Value);
            double? Of(string metric) => run.Where(b => b.Scenario == scen && b.Metric == metric)
                                            .Select(b => (double?)b.Value).FirstOrDefault();
            var each = Of("gen_tok_s");
            var tot = Of("gen_tok_s_aggregate");
            var suspect = each.HasValue && tot.HasValue && n > 1 && each.Value > tot.Value;
            return (each, tot, n, depthK, suspect);
        }
        // One stream is the 4k rung again and its total counts the prefill: not a concurrency figure.
        private static string StreamsText(double? each, double? tot, int? n, int? depthK, bool suspect, bool words) =>
            n == 1 ? "x1 n/a (1 slot)"
            : words ? $"x{n} at {depthK}k {each:0.#} each / {tot:0.#} total"
                      + (suspect ? " (⚠ each > total: the streams barely overlapped - total is the honest figure)" : "")
            : $"{depthK}k_x{n} {each:0.#}/{tot:0.#}" + (suspect ? " ⚠" : "");
        private static bool IsSpeedMetric(string? m) => m != null && SpeedMetrics.Contains(m);

        // A suite names itself in configJson.suite; the metric suffix is the column.
        private static string SuiteOf(Model_Models_Benchmark b)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(b.ConfigJson ?? "{}");
                if (doc.RootElement.TryGetProperty("suite", out var su))
                {
                    var v = su.GetString();
                    if (!string.IsNullOrWhiteSpace(v)) return v!;
                }
            }
            catch { }
            var i = (b.Metric ?? "").IndexOf('_');
            return i > 0 ? b.Metric![..i] : (b.Metric ?? "unknown");
        }

        // The suite's own name for itself (configJson.suite_name on its newest row), else its key.
        private static string SuiteNameOf(IEnumerable<Model_Models_Benchmark> rows, string key)
        {
            var newest = rows.OrderByDescending(b => b.CapturedAt).FirstOrDefault();
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(newest?.ConfigJson ?? "{}");
                if (doc.RootElement.TryGetProperty("suite_name", out var n)
                    && n.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString()))
                    return n.GetString()!.Trim();
            }
            catch { }
            return key;
        }

        private static string ColumnOf(string metric)
        {
            var i = metric.IndexOf('_');
            return i > 0 ? metric[(i + 1)..] : metric;
        }

        // What actually FAILED, when the suite said so. A bare "75%" tells the
        // reader a quarter went wrong and gives them no way to find out what,
        // short of opening a transcript on the box that ran it. Absent is
        // normal - not every bench knows its cases by name.
        private static List<string> FailuresOf(string? configJson)
        {{
            var outp = new List<string>();
            if (string.IsNullOrWhiteSpace(configJson)) return outp;
            try
            {{
                using var doc = System.Text.Json.JsonDocument.Parse(configJson);
                if (!doc.RootElement.TryGetProperty("failures", out var f)
                    || f.ValueKind != System.Text.Json.JsonValueKind.Array) return outp;
                foreach (var el in f.EnumerateArray())
                {{
                    var id = el.TryGetProperty("case", out var c) ? c.GetString() : null;
                    var why = el.TryGetProperty("why", out var w) ? w.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(id))
                        outp.Add(string.IsNullOrWhiteSpace(why) ? id! : $"{id} — {why}");
                }}
            }}
            catch {{ /* spillover bag: malformed is not fatal */ }}
            return outp;
        }}

        private static List<string> DeclaredColumns(string? configJson)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(configJson ?? "{}");
                if (doc.RootElement.TryGetProperty("suite_columns", out var c)
                    && c.ValueKind == System.Text.Json.JsonValueKind.Array)
                    // A column is "key" or {key, label, description} (the suite describes itself).
                    return c.EnumerateArray().Select(x =>
                            x.ValueKind == System.Text.Json.JsonValueKind.String ? x.GetString() ?? ""
                            : x.ValueKind == System.Text.Json.JsonValueKind.Object && x.TryGetProperty("key", out var k)
                              && k.ValueKind == System.Text.Json.JsonValueKind.String ? k.GetString() ?? "" : "")
                        .Where(x => x != "").ToList();
            }
            catch { }
            return new List<string>();
        }

        // A column's own unit (suite_columns entry {key, unit}), else the suite's (configJson.unit), else "%".
        private static Dictionary<string, string> ColumnUnits(string? configJson)
        {
            var outp = new Dictionary<string, string>();
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(configJson ?? "{}");
                var r = doc.RootElement;
                var suiteUnit = r.TryGetProperty("unit", out var u) && u.ValueKind == System.Text.Json.JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(u.GetString()) ? u.GetString()!.Trim() : "%";
                outp[""] = suiteUnit;
                if (r.TryGetProperty("suite_columns", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var x in c.EnumerateArray())
                        if (x.ValueKind == System.Text.Json.JsonValueKind.Object
                            && x.TryGetProperty("key", out var k) && k.ValueKind == System.Text.Json.JsonValueKind.String
                            && x.TryGetProperty("unit", out var cu) && cu.ValueKind == System.Text.Json.JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(cu.GetString()))
                            outp[k.GetString()!] = cu.GetString()!.Trim();
            }
            catch { }
            if (!outp.ContainsKey("")) outp[""] = "%";
            return outp;
        }

        private static int? CasesOf(string? configJson)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(configJson ?? "{}");
                if (doc.RootElement.TryGetProperty("cases", out var c) && c.TryGetInt32(out var n)) return n;
            }
            catch { }
            return null;
        }

        // Tuning facts from configJson that move the number without changing the
        // setup's name: the GPU split and the ubatch (so split variants of one
        // entry never land in one cell). Absent = "".
        private static string TuningOf(Model_Models_Benchmark b)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(b.ConfigJson ?? "{}");
                var r = doc.RootElement;
                var split = r.TryGetProperty("tensor_split", out var s) ? s.ToString() : "";
                var ub = r.TryGetProperty("ubatch", out var u) ? u.ToString() : "";
                // The placement (expert layers in RAM) is identity too: three REAP
                // placements at one window collapsed into one cell.
                var moe = r.TryGetProperty("n_cpu_moe", out var m) ? m.ToString() : "";
                return split + "|" + ub + "|" + moe;
            }
            catch { return "|"; }
        }

        private static string CellKey(Model_Models_Benchmark b) => string.Join("|",
            b.ModelName ?? "", b.Quant ?? "", b.ContextTokens?.ToString() ?? "",
            b.KvPrecision ?? "", b.Slots?.ToString() ?? "", b.Mtp?.ToString() ?? "",
            b.Vision?.ToString() ?? "",
            // ⛔ ENGINE IS PART OF THE CELL. Without it two builds of the same
            // config collapse and the newest wins - which hid a deliberate A/B
            // the day this shipped: Flash-Next measured 29.5 tok/s on b10662 and
            // 26.1 on b10639, and the matrix showed only the 26.1, silently
            // discarding the 12% difference that decided which engine to keep.
            b.Engine ?? "",
            TuningOf(b));

        // Does this refusal actually describe THIS setup? A verdict records the
        // config it was taken under; quant and context window are what decide
        // whether it fits, so those are what must agree. When the verdict cannot
        // be parsed we fall back to covering the model on that box - the old
        // behaviour - because claiming a cell is untested when a refusal may
        // apply is the worse error.
        private static bool VerdictCovers(string? configJson, Model_Models_Benchmark row)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(configJson ?? "{}");
                var r = doc.RootElement;
                if (r.TryGetProperty("quant", out var q) && row.Quant != null)
                {
                    var vq = q.GetString() ?? "";
                    // NVFP4 verdicts record the family, rows record the tier.
                    if (!row.Quant.StartsWith(vq, StringComparison.OrdinalIgnoreCase)
                        && !vq.StartsWith(row.Quant, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                if (r.TryGetProperty("ctx", out var c) && row.ContextTokens.HasValue
                    && c.TryGetInt32(out var ctx) && ctx != row.ContextTokens.Value)
                    return false;
                return true;
            }
            catch { return true; }
        }

        // The part of a setup that MOVES BETWEEN BOXES - no engine build, no offload
        // dial. Used for gaps only; a measurement still keys on the full setup,
        // because two engines really are two different results.
        private static string GapKey(Model_Models_Benchmark b) => string.Join("|",
            b.ModelName ?? "", b.Quant ?? "", b.ContextTokens?.ToString() ?? "",
            b.KvPrecision ?? "", b.Slots?.ToString() ?? "", b.Mtp?.ToString() ?? "",
            b.Vision?.ToString() ?? "");

        // The same thing, readable - what to ask the other box for.
        private static string PortableSetupOf(Model_Models_Benchmark b)
        {
            var p = new List<string>();
            if (!string.IsNullOrWhiteSpace(b.Quant)) p.Add(b.Quant!);
            if (b.ContextTokens.HasValue) p.Add($"{b.ContextTokens / 1024}K ctx");
            p.Add(b.Slots.HasValue ? $"{b.Slots} slots" : "4 slots");
            p.Add($"kv {(string.IsNullOrWhiteSpace(b.KvPrecision) ? "f16 (default)" : b.KvPrecision)}");
            if (b.Mtp == true) p.Add("MTP");
            if (b.Vision == true) p.Add("vision");
            if (b.Vision == false) p.Add("no vision");
            return string.Join(" · ", p);
        }

        // Where the weights actually sat. An order of magnitude lives here, so        // Where the weights actually sat. An order of magnitude lives here, so
        // setups from different regimes must never be read as comparable.
        private static string RegimeOf(IEnumerable<Model_Models_Benchmark> cell)
        {
            var disk = cell.Where(b => b.Metric == "disk_read_mbs")
                           .Select(b => (double?)b.Value).FirstOrDefault();
            if (disk >= 50) return "paged from SSD";
            // The Windows tell: the driver spilled part of llama-server into system
            // RAM - no error, no disk read, and a cliff (measured on a
            // 5090: 0.65 GB shared ran at full speed, 1.1 GB cost 35% of generation
            // and 50% of prefill, 4.9 GB cost 93% / 98%).
            var any = cell.FirstOrDefault();
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(any?.ConfigJson ?? "{}");
                // A chosen offload's pinned host buffers ALSO count as "shared" on Windows
                // (12 expert layers in RAM read 9.6 GB shared and ran at 97 tok/s), so the
                // paging test only applies to setups that place nothing in RAM on purpose.
                if (doc.RootElement.TryGetProperty("n_cpu_moe", out _)) return "MoE experts in system RAM";
            }
            catch { }
            var shared = cell.Where(b => b.Metric == "vram_shared_gb")
                             .OrderByDescending(b => b.CapturedAt)
                             .Select(b => (double?)b.Value).FirstOrDefault();
            if (shared >= 0.8) return "paged to system RAM (Windows)";
            return "all in VRAM";
        }

        [McpServerTool(Name = "models_benchmarks")]
        [Description("The fleet's measured performance as the MATRIX, in one call - what the " +
                     "Benchmarks page shows, without reassembling it model by model. Every " +
                     "measured cell (model x setup x machine) with the deep-context tok/s (the " +
                     "honest working figure), prefill, the concurrency pair (per stream / " +
                     "total, flagged when the streams did not overlap), watts and VRAM, plus " +
                     "the setup that earned it. Grouped by context window and by PLACEMENT " +
                     "REGIME - all-in-VRAM, experts in system RAM, and paged from SSD are an " +
                     "order of magnitude apart and are never comparable across groups. Ends " +
                     "with the refusals (proven not to load, with the engine's own reason) and " +
                     "the gaps (measured on one box, never attempted on another) so 'what is " +
                     "left to bench' is answerable without reading the page.")]
        public async Task<string> ModelsBenchmarksAsync(
            [Description("Machine name filter, full or partial. Optional.")]
            string? machine = null,
            [Description("Model name filter, full or partial. Optional.")]
            string? model = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var benchmarks = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Benchmarks>();
            var machineNames = await MachineNamesAsync(scope);

            var everything = (await benchmarks.GetAllAsync()).ToList();
            // ⛔ A SCORE IS NOT A SPEED. Intelligence rows share this table and are
            // separated by metric, exactly as the contract says - averaging a pass
            // rate into a tok/s column would be meaningless. They also keep rows
            // with NO machine, which a hosted model posts.
            var scored = everything.Where(b => !IsSpeedMetric(b.Metric)).ToList();
            var all = everything.Where(b => b.MachineId.HasValue && IsSpeedMetric(b.Metric)).ToList();
            var verdicts = (await scope.ServiceProvider
                .GetRequiredService<Service_Database_Manager_Models_FitVerdicts>().GetAllAsync()).ToList();
            // A verdict keys on the CATALOG id; a benchmark row keys on its own
            // model name and need not be catalogued at all. Resolve one to the
            // other so both can be read side by side.
            var catalogEntries = (await scope.ServiceProvider
                .GetRequiredService<Service_Database_Manager_Models_Catalog>().GetAllAsync()).ToList();
            var nameById = catalogEntries.ToDictionary(e => e.Id, e => e.Name);
            // GB when the run did not measure it: the catalog's size for that quant (derived from the
            // archive folders at each storage refresh), shown, never written into the row.
            string CatalogGb(Model_Models_Benchmark b)
            {
                if (b.WeightsGb.HasValue || b.ModelId == null || string.IsNullOrWhiteSpace(b.Quant)) return "";
                var e = catalogEntries.FirstOrDefault(c => c.Id == b.ModelId);
                try
                {
                    foreach (var q in System.Text.Json.JsonDocument.Parse(e?.QuantsJson ?? "[]").RootElement.EnumerateArray())
                        if (string.Equals(q.GetProperty("quant").GetString(), b.Quant, StringComparison.OrdinalIgnoreCase)
                            && q.TryGetProperty("sizeGb", out var g))
                            return $" · {g.GetDouble():0.#} GB weights (catalog)";
                }
                catch (System.Text.Json.JsonException) { }
                return "";
            }
            string VName(int id) => nameById.TryGetValue(id, out var n) ? n : $"#{id}";

            string Box(int id) => machineNames.TryGetValue(id, out var n) ? n : $"#{id}";

            if (!string.IsNullOrWhiteSpace(model))
            {
                all = all.Where(b => (b.ModelName ?? "").Contains(model, StringComparison.OrdinalIgnoreCase)).ToList();
                verdicts = verdicts.Where(v => VName(v.ModelId).Contains(model, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            if (!string.IsNullOrWhiteSpace(machine))
            {
                all = all.Where(b => Box(b.MachineId!.Value).Contains(machine, StringComparison.OrdinalIgnoreCase)).ToList();
                verdicts = verdicts.Where(v => Box(v.MachineId).Contains(machine, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            // SCORED ROWS COUNT AS MEASUREMENTS. Filtered the same way, and
            // counted before declaring nothing matches: a model measured only
            // for reasoning - every hosted model is - reported "nothing has
            // been benchmarked" while its rows sat in the table.
            if (!string.IsNullOrWhiteSpace(model))
                scored = scored.Where(b => (b.ModelName ?? "").Contains(model, StringComparison.OrdinalIgnoreCase)).ToList();
            if (!string.IsNullOrWhiteSpace(machine))
                scored = scored.Where(b => b.MachineId.HasValue
                    && Box(b.MachineId.Value).Contains(machine, StringComparison.OrdinalIgnoreCase)).ToList();

            if (all.Count == 0 && verdicts.Count == 0 && scored.Count == 0)
                return "No measurements match. Nothing has been benchmarked under those filters.";

            var sb = new StringBuilder();
            sb.AppendLine("Fleet matrix - latest run per cell (model x setup x machine).");
            using (var bandScope = _scopeFactory.CreateScope())
                sb.AppendLine(Service_Models_Bands.Describe(await Service_Models_Bands.LoadAsync(
                    bandScope.ServiceProvider.GetRequiredService<IService_Settings>())));
            sb.AppendLine("Scenarios are prompt depths (contract v5): '4k 1,560 / 64' = at a 4K-token prompt, prefill 1,560 tok/s, then 64 tok/s generating (tg128). Every rung the window allows is shown; '256k FAILED' = attempted and died (the cause is on the web matrix). '<depth>_xN' = N concurrent streams at that scenario's own depth, per stream / total; v5 drives it at tg1024 and at the deepest rung the window fits, so the streams overlap. '⚠' after a pair = each > total: the streams barely overlapped, each reads near-solo and the total is the honest figure for concurrent use. 'x1 n/a' = a 1-slot setup, no concurrency to measure.");
            sb.AppendLine();

            // cell = one (machine x setup) measurement of one model name.
            var cells = all.GroupBy(b => (b.MachineId!.Value, key: CellKey(b))).ToList();

            foreach (var ctxGroup in cells
                .GroupBy(c => c.First().ContextTokens ?? 0)
                .OrderBy(g => g.Key))
            {
                foreach (var regimeGroup in ctxGroup
                    .GroupBy(c => RegimeOf(c))
                    .OrderBy(g => g.Key == "all in VRAM" ? 0 : g.Key == "MoE experts in system RAM" ? 1 : 2))
                {
                    var ctxLabel = ctxGroup.Key > 0 ? $"{ctxGroup.Key / 1024}K context" : "context not recorded";
                    sb.AppendLine($"== {ctxLabel} - {regimeGroup.Key}");
                    foreach (var cell in regimeGroup.OrderBy(c => c.First().ModelName).ThenBy(c => Box(c.Key.Item1)))
                    {
                        double? Latest(string metric, string? scen = null) => cell
                            .Where(b => b.Metric == metric && (scen == null || b.Scenario == scen))
                            .OrderByDescending(b => b.CapturedAt).Select(b => (double?)b.Value).FirstOrDefault();

                        var bits = new List<string>();
                        foreach (var rung in LadderRungs)
                        {
                            var rp = Latest("prompt_tok_s", rung); var rg = Latest("gen_tok_s", rung);
                            if (rp.HasValue || rg.HasValue) bits.Add($"{rung} {rp:0} / {rg:0.#}");
                            else if (Latest("rung_failed", rung).HasValue) bits.Add($"{rung} FAILED");
                        }
                        var (each, tot, nStreams, xDepthK, xSuspect) = Streams(cell);
                        var w = Latest("gpu_watts_avg", "32k") ?? Latest("gpu_watts_avg", "4k");
                        var vram = Latest("vram_gb");
                        if (each.HasValue || tot.HasValue) bits.Add(StreamsText(each, tot, nStreams, xDepthK, xSuspect, true));
                        if (w.HasValue) bits.Add($"{w:0} W");
                        if (vram.HasValue) bits.Add($"{vram:0.#} GB VRAM");
                        var sharedGb = Latest("vram_shared_gb");
                        if (sharedGb.HasValue) bits.Add(RegimeOf(cell).StartsWith("paged to system RAM") ? $"⚠ {sharedGb:0.0} GB PAGED TO SYSTEM RAM" : $"{sharedGb:0.0} GB shared");

                        var first = cell.First();
                        // The tin, when the rows name one: a role-named machine (Node A) has
                        // been three different boxes; the latest row's Hardware says which.
                        var hw = cell.Where(b => !string.IsNullOrWhiteSpace(b.Hardware))
                            .OrderByDescending(b => b.CapturedAt).Select(b => b.Hardware).FirstOrDefault();
                        sb.AppendLine($"  {first.ModelName} on {Box(cell.Key.Item1)}{(hw != null ? $" ({hw})" : "")}:");
                        sb.AppendLine($"    {string.Join(" · ", bits)}");
                        sb.AppendLine($"    {SetupOf(first)}{CatalogGb(first)}");
                    }
                    sb.AppendLine();
                }
            }

            // ⛔ A refusal is a RESULT. Without it an agent cannot tell a cell
            // proven not to load from one nobody has tried, and will happily
            // recommend a config the box has already rejected.
            if (verdicts.Count > 0)
            {
                sb.AppendLine("== will NOT load (measured refusals, the engine's own reason)");
                foreach (var v in verdicts.OrderBy(v => VName(v.ModelId)).ThenBy(v => Box(v.MachineId)))
                {
                    sb.AppendLine($"  {VName(v.ModelId)} on {Box(v.MachineId)}: {Short(v.Reason, 140)}");
                    sb.AppendLine($"    attempted: {SetupOf(v.ConfigJson)}");
                }
                sb.AppendLine();
            }

            // The gaps. A setup measured on one box and never attempted on
            // another is the matrix's empty cell - the thing worth benching next.
            var boxes = all.Select(b => b.MachineId!.Value).Distinct().ToList();
            var gaps = new List<string>();
            // ⛔ A GAP IS KEYED ON THE PORTABLE PART OF A SETUP. Engine build and the
            // --n-cpu-moe dial are per-BOX facts: the engine may not be installed on
            // the other machine, and the offload dial is tuned against that machine's
            // own memory, so "the server has not run the desktop's 29-layer split on b10662" is
            // not a cell anyone should fill. Keyed on the full CellKey the list
            // suggested exactly that, three times over for one model.
            foreach (var setup in all.GroupBy(GapKey))
            {
                var first = setup.First();
                var measured = setup.Select(b => b.MachineId!.Value).Distinct().ToHashSet();
                foreach (var m in boxes.Where(m => !measured.Contains(m)))
                {
                    // ⚠️ Match the refusal to the SETUP, not just the model. A
                    // model-level test let one refusal on a box hide every
                    // untested setup for that model there - so a cell nobody had
                    // tried read the same as one proven not to fit.
                    var refused = verdicts.Any(v => v.MachineId == m
                        && VName(v.ModelId) == (first.ModelName ?? "")
                        && VerdictCovers(v.ConfigJson, first));
                    if (!refused) gaps.Add($"  {first.ModelName} on {Box(m)}: {PortableSetupOf(first)}");
                }
            }
            // ── Scored suites ───────────────────────────────────────────────────
            // Everything that is not a throughput metric, grouped by the suite that
            // posted it. ⛔ Keyed on the MODEL and its setup, never the machine: a
            // reasoning score is a property of the weights - the same quant answers
            // the same on either box - and a hosted model has no machine at all.
            foreach (var suiteGroup in scored.GroupBy(SuiteOf).OrderBy(g => g.Key))
            {
                // Columns the suite DECLARES, so a tier that errored out entirely
                // reads as untested instead of vanishing from the table.
                // Declared order first (the newest row's), then anything undeclared.
                var declared = DeclaredColumns(suiteGroup.OrderByDescending(b => b.CapturedAt).First().ConfigJson);
                var columns = declared
                    .Concat(suiteGroup.SelectMany(b => DeclaredColumns(b.ConfigJson))
                        .Concat(suiteGroup.Select(b => ColumnOf(b.Metric))).Distinct().OrderBy(c => c))
                    .Distinct().ToList();

                var suiteName = SuiteNameOf(suiteGroup, suiteGroup.Key);
                sb.AppendLine();
                sb.AppendLine(suiteName == suiteGroup.Key
                    ? $"== {suiteGroup.Key} - scored results (not speed; overall = the % columns)"
                    : $"== {suiteName} ({suiteGroup.Key}) - scored results (not speed; overall = the % columns)");
                foreach (var row in suiteGroup
                    .GroupBy(b => (b.ModelName, b.Quant, b.ContextTokens))
                    .OrderBy(g => g.Key.ModelName))
                {
                    var latest = row.GroupBy(b => ColumnOf(b.Metric))
                        .ToDictionary(g => g.Key, g => g.OrderByDescending(b => b.CapturedAt).First());
                    // ⚠️ Case-weighted, never a mean of rates: a five-case tier and a
                    // twenty-case tier do not deserve equal say.
                    var units = ColumnUnits(suiteGroup.OrderByDescending(b => b.CapturedAt).First().ConfigJson);
                    string UnitOf(string col) => units.TryGetValue(col, out var cu) ? cu : units[""];
                    // Overall is a pass rate: only "%" columns count; seconds and counts are not scores.
                    double weighted = 0, cases = 0;
                    foreach (var kv in latest.Where(kv => UnitOf(kv.Key) == "%"))
                    {
                        var n = CasesOf(kv.Value.ConfigJson) ?? 1;
                        weighted += kv.Value.Value * n; cases += n;
                    }
                    var overall = cases > 0 ? (double?)(weighted / cases) : null;
                    var ran = latest.Count;
                    var first = row.First();
                    var box = first.MachineId.HasValue ? Box(first.MachineId.Value) : "hosted";
                    var setup = string.Join(" · ", new[] { row.Key.Quant,
                        row.Key.ContextTokens.HasValue ? $"{row.Key.ContextTokens / 1024}K" : null, box }
                        .Where(x => !string.IsNullOrWhiteSpace(x)));
                    sb.AppendLine($"  {row.Key.ModelName} [{setup}]"
                        + (overall.HasValue ? $" - overall {overall:0.#}%" : "")
                        + (ran < columns.Count
                            ? $"  ⚠ PARTIAL: {ran}/{columns.Count} columns ran, NOT comparable with a full run"
                            : ""));
                    foreach (var c in columns)
                        sb.AppendLine(latest.TryGetValue(c, out var hit)
                            ? $"      {c}: {hit.Value:0.#}{(UnitOf(c) == "%" ? "%" : " " + UnitOf(c))}  ({CasesOf(hit.ConfigJson)?.ToString() ?? "?"} cases)"
                            : $"      {c}: — untested");
                    // The failures under the column they belong to.
                    foreach (var c in columns)
                        if (latest.TryGetValue(c, out var fh))
                            foreach (var f in FailuresOf(fh.ConfigJson))
                                sb.AppendLine($"          ✗ {c}/{f}");
                }
            }

            if (gaps.Count > 0)
            {
                sb.AppendLine("== untested (measured elsewhere, never attempted here - the cells left to fill)");
                foreach (var g in gaps.OrderBy(g => g)) sb.AppendLine(g);
            }

            return sb.ToString();
        }

        // ------------------------------------------------------------------
        // Reports: one setup's numbers OVER TIME, the Reports page as text.
        // The matrix answers "what is true now"; this answers "did the box get
        // faster" - across engine builds, KV changes and hardware swaps. Runs are
        // the suite's own batches (rows posted within ten minutes of each other),
        // oldest first, with the engine named on every run and a marker where it
        // changed, so a jump is never read as a hardware gain when it was a build.
        // ------------------------------------------------------------------
        private static List<List<Model_Models_Benchmark>> RunsOf(IEnumerable<Model_Models_Benchmark> rows)
        {
            var runs = new List<List<Model_Models_Benchmark>>();
            List<Model_Models_Benchmark>? cur = null;
            foreach (var b in rows.OrderBy(b => b.CapturedAt))
            {
                if (cur == null || (b.CapturedAt - cur[^1].CapturedAt).TotalMinutes > 10)
                    runs.Add(cur = new List<Model_Models_Benchmark>());
                cur.Add(b);
            }
            return runs;
        }

        private static string ReportSetupKey(Model_Models_Benchmark b) => string.Join("|",
            b.ModelName ?? "", b.Quant ?? "", b.ContextTokens?.ToString() ?? "",
            b.KvPrecision ?? "", b.Slots?.ToString() ?? "", b.Mtp?.ToString() ?? "",
            b.Vision?.ToString() ?? "");

        private static string ReportSetupLabel(Model_Models_Benchmark b)
        {
            var p = new List<string>();
            if (!string.IsNullOrWhiteSpace(b.Quant)) p.Add(b.Quant!);
            if (b.ContextTokens.HasValue) p.Add($"{b.ContextTokens / 1024}K ctx");
            p.Add(b.Slots.HasValue ? $"{b.Slots} slots" : "4 slots");
            p.Add($"kv {(string.IsNullOrWhiteSpace(b.KvPrecision) ? "f16" : b.KvPrecision)}");
            if (b.Mtp == true) p.Add("MTP");
            if (b.Vision == false) p.Add("no vision");
            return string.Join(" · ", p);
        }

        private static string RenderReport(List<Model_Models_Benchmark> speedRows, Func<int, string> box,
                                           string? machine, string model, string? setup)
        {
            var rows = speedRows
                .Where(b => b.MachineId.HasValue
                            && (b.ModelName ?? "").Contains(model, StringComparison.OrdinalIgnoreCase)
                            && (machine == null || box(b.MachineId.Value).Contains(machine, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (!string.IsNullOrWhiteSpace(setup))
            {
                var words = setup.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                rows = rows.Where(b => { var l = ReportSetupLabel(b); return words.All(w => l.Contains(w, StringComparison.OrdinalIgnoreCase)); }).ToList();
            }
            if (rows.Count == 0) return "No measured runs match. Nothing has been benchmarked under those filters.";

            var sb = new StringBuilder();
            sb.AppendLine("Report - every run of a setup on a box, oldest first (the Reports page as text).");
            sb.AppendLine("Columns: date · engine · deep prefill / tok/s · review prefill / tok/s · xN total (N streams). A jump on an engine change is the build, not the hardware.");
            sb.AppendLine();
            foreach (var series in rows
                .GroupBy(b => (mach: b.MachineId!.Value, key: ReportSetupKey(b)))
                .OrderBy(g => box(g.Key.mach)).ThenBy(g => g.Key.key))
            {
                var first = series.First();
                sb.AppendLine($"== {first.ModelName} on {box(series.Key.mach)} · {ReportSetupLabel(first)}");
                string? lastEngine = null;
                double? firstGen = null, firstPre = null, lastGen = null, lastPre = null;
                foreach (var run in RunsOf(series))
                {
                    double? Of(string metric, string? scen) => run
                        .Where(b => b.Metric == metric && (scen == null || b.Scenario == scen))
                        .Select(b => (double?)b.Value).FirstOrDefault();
                    var gen = Of("gen_tok_s", "4k"); var pre = Of("prompt_tok_s", "4k");
                    var rgen = Of("gen_tok_s", "128k"); var rpre = Of("prompt_tok_s", "128k");
                    var (_, tot, nStreams, xDepthK, xSuspect) = Streams(run);
                    if (!gen.HasValue && !pre.HasValue) continue;
                    var engine = run.Select(b => b.Engine).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e)) ?? "engine not recorded";
                    if (lastEngine != null && engine != lastEngine)
                        sb.AppendLine($"  -- engine changed: {lastEngine} -> {engine}");
                    lastEngine = engine;
                    var bits = new List<string> { run[0].CapturedAt.ToString("yyyy-MM-dd HH:mm"), engine };
                    bits.Add($"4k {(pre.HasValue ? pre.Value.ToString("0") : "-")} / {(gen.HasValue ? gen.Value.ToString("0.#") : "-")}");
                    if (rgen.HasValue || rpre.HasValue)
                        bits.Add($"128k {(rpre.HasValue ? rpre.Value.ToString("0") : "-")} / {(rgen.HasValue ? rgen.Value.ToString("0.#") : "-")}");
                    if (tot.HasValue) bits.Add(nStreams == 1 ? "x1 n/a (1 slot)" : $"{xDepthK}k_x{nStreams} {tot:0.#}" + (xSuspect ? " ⚠ each>total" : ""));
                    sb.AppendLine("  " + string.Join(" · ", bits));
                    firstGen ??= gen; firstPre ??= pre; lastGen = gen ?? lastGen; lastPre = pre ?? lastPre;
                }
                if (firstGen.HasValue && lastGen.HasValue && firstGen != lastGen)
                    sb.AppendLine($"  first -> latest: 4k tok/s {firstGen:0.#} -> {lastGen:0.#} ({(lastGen / firstGen - 1) * 100:+0;-0}%)"
                        + (firstPre.HasValue && lastPre.HasValue ? $", prefill {firstPre:0} -> {lastPre:0} ({(lastPre / firstPre - 1) * 100:+0;-0}%)" : ""));
                sb.AppendLine();
            }
            return sb.ToString().TrimEnd();
        }

        [McpServerTool(Name = "models_reports")]
        [Description("One setup's speed OVER TIME on a box - the Reports page as text. Every suite " +
                     "run of that model x setup x machine, oldest first, with the engine build on " +
                     "each run and a marker where it changed, then first-to-latest deltas. Answers " +
                     "'did the box get faster after the hardware / KV / engine change' without " +
                     "reading the matrix twice.")]
        public async Task<string> ModelsReportsAsync(
            [Description("Model name, full or partial. Required.")]
            string model,
            [Description("Machine name filter, full or partial. Optional.")]
            string? machine = null,
            [Description("Setup filter: every word must appear in 'quant · NNK ctx · N slots · kv X · MTP', e.g. 'Q5_K_XL 128K' or 'kv f16'. Optional.")]
            string? setup = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var benchmarks = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Benchmarks>();
            var machineNames = await MachineNamesAsync(scope);
            var rows = (await benchmarks.GetAllAsync()).Where(b => IsSpeedMetric(b.Metric)).ToList();
            return RenderReport(rows, id => machineNames.TryGetValue(id, out var n) ? n : $"#{id}", machine, model, setup);
        }

        [McpServerTool(Name = "models_update_model")]
        [Description("Update a catalog entry. Only the fields you pass change. To mark " +
                     "a model superseded, pass status='superseded' and supersededById " +
                     "of its replacement - the chain answers 'what replaced what'.")]
        public async Task<string> ModelsUpdateModelAsync(
            [Description("Catalog id, from models_query.")]
            int modelId,
            [Description("The model's name, if renamed. No configuration in it: 'qwen3.8-27b', " +
                         "not 'qwen3.8-27b-128k-q4-mtp'.")]
            string? name = null,
            [Description("active or superseded. A model whose weights are gone is deleted (models_delete_model), not given a status.")]
            string? status = null,
            [Description("Catalog id of the model that replaced this one.")]
            int? supersededById = null,
            [Description("Family/architecture.")]
            string? family = null,
            [Description("Parameter count in billions.")]
            double? paramsB = null,
            [Description("'Dense', 'MoE' or 'Hybrid'.")]
            string? architecture = null,
            [Description("For a MoE: active parameters per token in billions (35B-A3B -> 3).")]
            double? activeParamsB = null,
            [Description("Public release date, 'YYYY-MM-DD' or 'YYYY-MM'; '' clears it.")]
            string? releaseDate = null,
            [Description("Served context length in tokens.")]
            int? contextLength = null,
            [Description("KV cache precision.")]
            string? kvCachePrecision = null,
            [Description("JSON array of deciding traits. ⚠️ These describe the CHECKPOINT. " +
                         "A quant is not its checkpoint - Flash-Next's checkpoint has MTP and " +
                         "its UD-IQ4_XS quant does not - so per-quant capability is the catalog's quant list, " +
                         "which models_refresh_storage DERIVES from the folders (quant, size, MTP read from the files).")]
            string? traitsJson = null,
            [Description("Workload class: 'Agentic Coding', 'General AI', 'Vision', 'Utility'...")]
            string? category = null,
            [Description("Replaces the notes field entirely when passed.")]
            string? notes = null,
            [Description("The Lab machines this model runs on, comma-separated names, full or " +
                         "partial: 'Node A, Desktop'. REPLACES the whole list; '' clears it. " +
                         "Only what the user states - never inferred from benchmarks.")]
            string? runsOn = null,
            [Description("The model's Hugging Face id, 'owner/repo' of the MODEL (not a quant repo): " +
                         "'Qwen/Qwen3.8-27B'. The identity every benchmark, serving row, score and verdict " +
                         "re-links by. Normally set by a storage refresh; set it by hand for an entry made " +
                         "before HF ids so its history survives a rebuild.")]
            string? hfId = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Catalog>();

            var entry = await catalog.GetByIdAsync(modelId);
            if (entry == null) return $"No catalog entry with id {modelId}.";

            if (status != null)
            {
                var valid = new[] { "active", "superseded" };
                if (!valid.Contains(status)) return $"Status must be one of: {string.Join(", ", valid)}.";
                entry.Status = status;
            }
            if (supersededById.HasValue)
            {
                if (supersededById.Value == modelId) return "An entry cannot supersede itself.";
                if (await catalog.GetByIdAsync(supersededById.Value) == null)
                    return $"No catalog entry with id {supersededById.Value} to supersede this one.";
                entry.SupersededById = supersededById;
            }
            if (name != null) entry.Name = name.Trim();
            if (family != null) entry.Family = family;
            if (paramsB.HasValue) entry.ParamsB = paramsB;
            if (architecture != null) entry.Architecture = architecture;
            if (activeParamsB.HasValue) entry.ActiveParamsB = activeParamsB;
            if (releaseDate != null) entry.ReleaseDate = releaseDate.Trim() == "" ? null : releaseDate.Trim();
            if (contextLength.HasValue) entry.ContextLength = contextLength;
            if (kvCachePrecision != null) entry.KvCachePrecision = kvCachePrecision;
            if (traitsJson != null) entry.TraitsJson = traitsJson;
            if (category != null) entry.Category = category;
            if (notes != null) entry.Notes = notes;
            if (runsOn != null)
            {
                var (json, error) = ResolveRunsOn(runsOn, await MachineNamesAsync(scope));
                if (error != null) return error;
                entry.RunsOnJson = json;
            }
            if (hfId != null)
            {
                var normalized = Service_Models_HfResolver.NormalizeRepo(hfId);
                if (normalized == null) return "hfId must be owner/repo, e.g. 'Qwen/Qwen3.8-27B'.";
                var taken = (await catalog.GetAllAsync()).FirstOrDefault(e => e.Id != entry.Id && string.Equals(e.HfId, normalized, StringComparison.OrdinalIgnoreCase));
                if (taken != null) return $"'{taken.Name}' (id {taken.Id}) already has HF id {normalized}.";
                entry.HfId = normalized;
            }

            await catalog.UpdateAsync(entry);
            await catalog.RelinkAsync();
            return $"Updated '{entry.Name}' (id {entry.Id}, {entry.Status}" +
                   (entry.SupersededById.HasValue ? $", superseded by #{entry.SupersededById}" : "") + ").";
        }



        // ⛔ JSON, NOT PROSE: the one tool a program reads. The desk HUD kept its own tables of
        // weight sizes, quants and active params beside JR (a model missing from them lost its hero
        // row, 2026-10-07); it now reads them here. Field names are a contract with that reader -
        // add fields, never rename or drop one.
        [McpServerTool(Name = "models_serving_facts")]
        [Description("Machine-readable serving map: a JSON array, one object per ACTIVE serving row, with " +
                     "the box's Lab machine name, the alias integrations ask for, what the slot loads (quant, " +
                     "weightsGb, context, slots, kv, mtp, vision, engine, thinking) and the checkpoint's " +
                     "params, activeParamsB, architecture and censored. For programs (the desk HUD); " +
                     "people read models_query.")]
        public async Task<string> ModelsServingFactsAsync()
        {
            using var scope = _scopeFactory.CreateScope();
            var catalog = (await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Catalog>().GetAllAsync())
                .ToDictionary(e => e.Id);
            var machineNames = await MachineNamesAsync(scope);
            var rows = (await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Serving>().GetAllAsync(true))
                .Select(a =>
                {
                    catalog.TryGetValue(a.ModelId, out var e);
                    var traits = new List<string>();
                    try { traits = System.Text.Json.JsonSerializer.Deserialize<List<string>>(e?.TraitsJson ?? "[]") ?? new(); }
                    catch (System.Text.Json.JsonException) { }
                    return new
                    {
                        id = a.Id,
                        machine = a.MachineId.HasValue && machineNames.TryGetValue(a.MachineId.Value, out var n) ? n : null,
                        alias = a.Alias,
                        model = e?.Name,
                        hfId = a.HfId ?? e?.HfId,
                        mode = a.Mode,
                        quant = a.Quant,
                        weightsGb = a.WeightsGb,
                        contextTokens = a.ContextTokens,
                        slots = a.Slots,
                        kv = a.KvPrecision,
                        mtp = a.Mtp,
                        vision = a.Vision,
                        engine = a.Engine,
                        engineName = a.EngineName,
                        engineVersion = a.EngineVersion,
                        sharedKv = a.SharedKv,
                        thinking = a.Thinking,
                        sharesWith = a.SharesWith,
                        paramsB = e?.ParamsB,
                        activeParamsB = e?.ActiveParamsB ?? (e?.Architecture == "Dense" ? e?.ParamsB : null),
                        architecture = e?.Architecture,
                        // read from the traits, same rule as the Catalog tab's Censored column
                        censored = e == null ? (bool?)null
                            : !traits.Any(t => t.Equals("uncensored", StringComparison.OrdinalIgnoreCase)
                                               || t.Equals("abliterated", StringComparison.OrdinalIgnoreCase)),
                    };
                });
            return System.Text.Json.JsonSerializer.Serialize(rows);
        }


        // retiring kept every dead
        // assignment on each model's record forever; only the web API could delete one.
        [McpServerTool(Name = "models_delete_serving")]
        [Description("DELETE a serving assignment outright - for a slot that no longer exists and whose " +
                     "record is not wanted as history. A LOAD retires a machine's other rows (they stay " +
                     "visible as history); this removes one. Benchmarks are NOT touched - " +
                     "the ledger keys on machine, model and setup, never on the assignment. ⛔ Irreversible: " +
                     "read the assignment with models_query first and name what you delete in your reply.")]
        public async Task<string> ModelsDeleteServingAsync(
            [Description("The assignment id - the '#n' on a serves: line of models_query.")]
            int servingId)
        {
            using var scope = _scopeFactory.CreateScope();
            var serving = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Serving>();
            var existing = await serving.GetByIdAsync(servingId);
            if (existing == null) return $"No serving assignment with id {servingId}. Nothing was deleted.";
            await serving.DeleteAsync(servingId);
            return $"Deleted serving assignment #{servingId} (model {existing.ModelId}, machine " +
                   $"{existing.MachineId?.ToString() ?? "none"}, {existing.Status}). Benchmarks untouched.";
        }

        [McpServerTool(Name = "models_set_bands")]
        [Description("Set the speed bands the Models pages colour by (red / amber / green): a green floor and an amber " +
                     "floor for decode tok/s and for prefill tok/s. Only the values you pass change; green must stay above " +
                     "amber. No argument reads the current bands. The page's pencil writes the same settings.")]
        public async Task<string> ModelsSetBandsAsync(
            [Description("Decode tok/s at or above this is green (default 50).")] double? decodeGreen = null,
            [Description("Decode tok/s at or above this is amber, below it red (default 30).")] double? decodeAmber = null,
            [Description("Prefill tok/s at or above this is green (default 2000).")] double? prefillGreen = null,
            [Description("Prefill tok/s at or above this is amber, below it red (default 1000).")] double? prefillAmber = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<IService_Settings>();
            var cur = await Service_Models_Bands.LoadAsync(settings);
            if (decodeGreen == null && decodeAmber == null && prefillGreen == null && prefillAmber == null)
                return Service_Models_Bands.Describe(cur);
            var next = new Model_Models_Bands(decodeGreen ?? cur.GenGreen, decodeAmber ?? cur.GenAmber,
                                              prefillGreen ?? cur.PrefillGreen, prefillAmber ?? cur.PrefillAmber);
            var why = Service_Models_Bands.Validate(next);
            if (why != null) return $"Refused: {why}. {Service_Models_Bands.Describe(cur)}";
            await Service_Models_Bands.SaveAsync(settings, next);
            return "Saved. " + Service_Models_Bands.Describe(next);
        }

        [McpServerTool(Name = "models_record_benchmark")]
        [Description("Record a MEASURED number for a model - gen_tok_s, prompt_tok_s, " +
                     "cold_load_s, vram_gb or any metric worth a series. Appends a dated " +
                     "observation, never overwrites - the series answers what a driver, " +
                     "quant or KV change actually cost. ⚠️ MEASURED ONLY: a figure read " +
                     "from /api/metrics/activity (drop rows with output_tokens < 2 - the " +
                     "one-token probes report absurd tok/s) or a timed run. Never an " +
                     "estimate, never a spec sheet.")]
        public async Task<string> ModelsRecordBenchmarkAsync(
            [Description("The MODEL that was measured, e.g. 'qwen3.8-27b'. NOT a serving id: " +
                         "no quant, context or '-mtp' suffix - those are their own fields " +
                         "below. It does NOT have to be in the catalog: benchmarking a model " +
                         "you have not catalogued is normal and the row stands on its own. " +
                         "If the name matches a catalog entry the row is linked automatically; " +
                         "if not, it is flagged in the UI and models_link_benchmarks can " +
                         "attach it later.")]
            string modelName,
            [Description("What was measured: gen_tok_s, prompt_tok_s, cold_load_s, vram_gb...")]
            string metric,
            [Description("The measured value.")]
            double value,
            [Description("Machine name from the Lab inventory the number was measured ON.")]
            string? machine = null,
            [Description("THE SETUP, CAPTURED AT RUN TIME - the quant tier of the file that was " +
                         "actually loaded, spelled as the filename spells it: 'UD-Q4_K_XL', " +
                         "'Q8_0', 'f16'. ⛔ Read it from the running server (llama-server's " +
                         "/props gives model_path), never from a catalog entry: the catalog " +
                         "holds MODELS and can only say which quants you own, not which one " +
                         "this run loaded.")]
            string? quant = null,
            [Description("Context the server was serving with, in TOKENS (e.g. 131072).")]
            int? contextTokens = null,
            [Description("Concurrent slots (--parallel / total_slots).")]
            int? slots = null,
            [Description("KV cache precision: 'f16', 'q8_0', 'q4_0'.")]
            string? kvPrecision = null,
            [Description("true if ANY speculative decoding was on: an MTP head or a separate draft model (DFlash, EAGLE). " +
                         "Must equal the serving row's mtp, or the serving card finds no figures (lab_guide).")]
            bool? mtp = null,
            [Description("Vision was loaded for this run (an mmproj was in play).")]
            bool? vision = null,
            [Description("The full engine build the number came off, e.g. 'b10639-2a36554fc'. A speed " +
                         "without its engine is not comparable across an upgrade.")]
            string? engine = null,
            [Description("The runtime's name, e.g. 'TensorFold', 'vLLM', 'llama.cpp'. The pages show engineName + engineVersion " +
                         "and never parse engine; without them engine is shown verbatim.")]
            string? engineName = null,
            [Description("The runtime's version as its project spells it, e.g. '0.6.1', '0.1.dev20073', 'b11030'.")]
            string? engineVersion = null,
            [Description("Size in GB of the weights ACTUALLY LOADED. ⛔ Not the catalog's size, " +
                         "which totals every quant held.")]
            double? weightsGb = null,
            [Description("Where the figure came from: 'llama-swap activity', 'manual run', 'hud'.")]
            string? source = null,
            [Description("Caveats worth keeping with the number: context depth, batch, driver.")]
            string? notes = null,
            [Description("When it was measured, ISO date, if not right now. Backdatable so " +
                         "old notes keep their real date.")]
            string? capturedAt = null,
            [Description("Anything else your tool wants to keep, as a JSON object - sampler " +
                         "settings, --n-cpu-moe, whatever is specific to it. The fields above " +
                         "are the contract; this is the spillover bag.")]
            string? configJson = null,
            [Description("The BENCHMARK CONTRACT's scenario (v3): a prompt depth - 4k, 16k, " +
                         "32k, 64k, 128k or 256k, one cold request of that many tokens - or " +
                         "<depth>_xN for N simultaneous streams (4k_x4). Depths are never " +
                         "averaged together.")]
            string? scenario = null,
            [Description("THE TIN, when the machine's name is a role that moves between boxes: " +
                         "'Acer Veriton GN100' for a run on 'Spark A' while that box holds the role; a pair run names " +
                         "every tin joined by ' + ' and posts on the head machine. " +
                         "A speed belongs to the hardware; the Lab inventory only says what is " +
                         "in the machine today. Optional; shown beside the machine in the matrix.")]
            string? hardware = null,
            [Description("The thinking setting the run was served under: 'on', 'off', or the effort " +
                         "level ('max', 'none'). Optional; a column in the matrix.")]
            string? thinking = null,
            [Description("The Hugging Face repo of the weights ACTUALLY LOADED, read from the running server " +
                         "(an HF cache path models--owner--repo, or the folder's .hf-repo file): 'unsloth/Qwen3.8-27B-GGUF', " +
                         "'Mia-AiLab/GLM-5.3-Flash-EXL3-4bpw-TensorFold'. A quant repo is fine: JR resolves it to the MODEL " +
                         "the same way a storage refresh does, stamps that Hugging Face id on the row and links by it - the " +
                         "durable key. modelName stays the fallback when this is absent or cannot be resolved.")]
            string? sourceRepo = null)
        {
            if (string.IsNullOrWhiteSpace(metric)) return "Metric is required.";
            if (metric.Trim().Equals("wont_fit", StringComparison.OrdinalIgnoreCase))
                return "Refusing: a refusal is not a measurement. Record it with models_record_wont_fit " +
                       "(its own table), never as a benchmark metric.";
            if (metric.Trim() is "swe_bench_verified" or "swe_bench_pro" or "aider_polyglot")
                return "Refusing: a published eval figure is a citation, not a fleet measurement. " +
                       "Record it with models_record_reference_score (its own table).";
            // ⛔ A MACHINE IS REQUIRED FOR A SPEED NUMBER, NOT FOR A SCORE.
            // tok/s, watts and VRAM are properties of the
            // weights AND the hardware - without the box the number means
            // nothing and must be refused. A pass rate is a property of the
            // WEIGHTS: the same quant answers the same on either machine, and a
            // hosted model has no box in this house at all. Requiring one there
            // forced the only honest options to be inventing a machine or
            // filing our own measurement as someone else's published score.
            // This is the same distinction the Benchmarks page draws between a
            // matrix (machine is an axis) and a table (machine is provenance).
            if (string.IsNullOrWhiteSpace(machine) && IsSpeedMetric(metric.Trim()))
                return "Machine is required for a speed metric: tok/s, watts and VRAM are " +
                       "measured ON a box and mean nothing without it. A scored metric " +
                       "(a pass rate) may omit it - that is how a hosted model is recorded.";

            if (string.IsNullOrWhiteSpace(modelName))
                return "modelName is required: the row's own identity, so a measurement " +
                       "survives the catalog being reorganised.";

            var name = modelName.Trim();
            var shaped = ConfigShapedName(name);
            if (shaped != null)
                return $"Refusing '{name}': {shaped}. A benchmark names the MODEL; the quant, " +
                       "context and MTP are their own fields on this call.";

            using var scope = _scopeFactory.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Catalog>();
            var benchmarks = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Benchmarks>();

            // A catalog entry is OPTIONAL - see Model_Models_Benchmark.ModelId. The Hugging Face id is the
            // durable key: a sourceRepo resolves to the model's id and links by it; the name is the fallback.
            var all = await catalog.GetAllAsync();
            string? hfId = null, resolveNote = null;
            var repo = Service_Models_HfResolver.NormalizeRepo(sourceRepo);
            if (repo != null)
            {
                if (!ResolvedRepos.TryGetValue(repo, out hfId))
                {
                    var res = await scope.ServiceProvider.GetRequiredService<Service_Models_HfResolver>().ResolveAsync(repo);
                    hfId = res.HfId;
                    if (hfId != null) ResolvedRepos[repo] = hfId; else resolveNote = res.Error;
                }
            }
            var entry = (hfId != null ? all.FirstOrDefault(e => string.Equals(e.HfId, hfId, StringComparison.OrdinalIgnoreCase)) : null)
                ?? all.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            hfId ??= entry?.HfId;

            // THE ROW'S QUANT IS THE FOLDER'S (Service_Models_QuantDetect): the archive folder that sourceRepo
            // names says what it holds. One quant -> that one; several (GGUF tiers) -> the tier the suite
            // read off the loaded file, confirmed against the folder. No folder -> the suite's own label.
            if (repo != null)
            {
                var held = (await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Storage>().GetFoldersAsync())
                    .Where(f => string.Equals(f.SourceRepo, repo, StringComparison.OrdinalIgnoreCase) && f.QuantsJson != null)
                    .SelectMany(f => System.Text.Json.JsonDocument.Parse(f.QuantsJson!).RootElement.EnumerateArray()
                        .Select(q => q.GetProperty("quant").GetString()!))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (held.Count == 1) quant = held[0];
                else if (held.Count > 1 && quant != null)
                    quant = held.FirstOrDefault(h => h.Equals(quant.Trim(), StringComparison.OrdinalIgnoreCase)
                                                     || h.StartsWith(quant.Trim() + "-", StringComparison.OrdinalIgnoreCase)) ?? quant;
            }

            int? machineId = null;
            if (!string.IsNullOrWhiteSpace(machine))
            {
                var machines = await MachineNamesAsync(scope);
                var hits = machines.Where(kv => kv.Value.Contains(machine, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count == 0) return $"No Lab machine matching '{machine}'.";
                if (hits.Count > 1) return $"'{machine}' matches several machines: {string.Join(", ", hits.Select(h => h.Value))}. Be more specific.";
                machineId = hits[0].Key;
            }

            DateTime captured = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(capturedAt))
            {
                if (!DateTime.TryParse(capturedAt, null,
                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                        out captured))
                    return $"Could not parse capturedAt '{capturedAt}'. Use an ISO date like 2026-08-21.";
            }

            var id = await benchmarks.RecordAsync(new Model_Models_Benchmark
            {
                ModelName = name,
                ModelId = entry?.Id,
                HfId = hfId,
                MachineId = machineId,
                Metric = metric.Trim(),
                Value = value,
                Quant = string.IsNullOrWhiteSpace(quant) ? null : quant.Trim(),
                ContextTokens = contextTokens,
                Slots = slots,
                KvPrecision = string.IsNullOrWhiteSpace(kvPrecision) ? null : kvPrecision.Trim(),
                Mtp = mtp,
                Vision = vision,
                Engine = string.IsNullOrWhiteSpace(engine) ? null : engine.Trim(),
                EngineName = string.IsNullOrWhiteSpace(engineName) ? null : engineName.Trim(),
                EngineVersion = string.IsNullOrWhiteSpace(engineVersion) ? null : engineVersion.Trim(),
                WeightsGb = weightsGb,
                CapturedAt = captured,
                Source = source,
                Notes = notes,
                ConfigJson = configJson,
                Scenario = string.IsNullOrWhiteSpace(scenario) ? null : scenario.Trim(),
                Hardware = string.IsNullOrWhiteSpace(hardware) ? null : hardware.Trim(),
                Thinking = string.IsNullOrWhiteSpace(thinking) ? null : thinking.Trim()
            });

            var msg = $"Recorded {metric.Trim()} {value:0.##} for '{name}'" +
                      (quant != null ? $" ({quant.Trim()})" : "") + $" (observation {id}).";

            // Say plainly what was NOT captured. A silently-null column reads as
            // "not applicable" in the UI, and the submitter is the only one who
            // could still have gone and measured it.
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(quant)) missing.Add("quant");
            if (contextTokens == null) missing.Add("contextTokens");
            if (slots == null) missing.Add("slots");
            if (engine == null) missing.Add("engine");
            if (missing.Count > 0)
                msg += $" ⚠️ Not captured: {string.Join(", ", missing)} - these show as '—' and " +
                       "cannot be filled in later from the catalog. Read them from the running " +
                       "server (llama-server: /props?model=<id>) and re-record if you can.";

            if (repo != null)
                msg += hfId != null ? $" Linked by Hugging Face id {hfId} (from {repo})."
                                    : $" ⚠️ sourceRepo {repo} did not resolve ({resolveNote ?? "no model id"}); linked by name instead.";
            if (entry == null)
                msg += $" ⚠️ '{name}' is not in the catalog, so this row is UNLINKED (valid, and " +
                       "flagged in the UI). It enters the catalog from its folder (models_assign_storage_folder newModel=true); then attach these rows " +
                       "with models_link_benchmarks once it exists.";

            return msg;
        }

        [McpServerTool(Name = "models_link_benchmarks")]
        [Description("Attach benchmark rows to a catalog entry after the fact. Benchmark " +
                     "rows carry a model NAME and only optionally a catalog link, so a model " +
                     "can be measured before - or without ever - being catalogued. This is " +
                     "how those rows get connected once the entry exists. " +
                     "Call with no arguments to LIST what is unlinked. Call with " +
                     "modelName + catalogName to attach, apply=true to write. " +
                     "⛔ It only ever fills an EMPTY link: a row already attached is never " +
                     "re-pointed, so history cannot be silently moved between models.")]
        public async Task<string> ModelsLinkBenchmarksAsync(
            [Description("The benchmark rows' model name, exactly as recorded. Omit to list " +
                         "every unlinked name with its row count.")]
            string? modelName = null,
            [Description("The catalog entry to attach them to. Defaults to modelName when " +
                         "omitted, which is the usual case - you catalogued it under the " +
                         "same name the benchmarks already use.")]
            string? catalogName = null,
            [Description("false (default) REPORTS what would be linked and writes nothing. " +
                         "true performs the link.")]
            bool apply = false)
        {
            using var scope = _scopeFactory.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Catalog>();
            var benchmarks = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Benchmarks>();

            var unlinked = (await benchmarks.GetUnlinkedNamesAsync()).ToList();
            var entries = (await catalog.GetAllAsync()).ToList();

            if (string.IsNullOrWhiteSpace(modelName))
            {
                if (unlinked.Count == 0) return "Every benchmark row is linked to a catalog entry.";
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"{unlinked.Count} model name(s) with unlinked benchmark rows:");
                foreach (var u in unlinked)
                {
                    var match = entries.FirstOrDefault(e => e.Name.Equals(u.ModelName, StringComparison.OrdinalIgnoreCase));
                    sb.AppendLine($"  {u.ModelName} - {u.Rows} row(s)" +
                                  (match != null
                                      ? $" → catalog entry [{match.Id}] '{match.Name}' matches by name; "
                                        + "call again with apply=true to attach"
                                      : " → NO catalog entry of that name (it enters from its storage folder, "
                                        + "or pass catalogName to attach to a differently-named entry)"));
                }
                return sb.ToString().TrimEnd();
            }

            var target = catalogName?.Trim() ?? modelName.Trim();
            var dest = entries.FirstOrDefault(e => e.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
            if (dest == null)
                return $"No catalog entry named '{target}'. It enters the catalog from its storage folder first " +
                       "(the benchmark rows are valid meanwhile - they just stay flagged).";

            var rows = unlinked.FirstOrDefault(u => u.ModelName.Equals(modelName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (rows.Rows == 0)
                return $"No UNLINKED benchmark rows named '{modelName.Trim()}'. " +
                       "Rows already attached are never re-pointed by this tool.";

            if (!apply)
                return $"Would attach {rows.Rows} row(s) named '{rows.ModelName}' to catalog entry " +
                       $"[{dest.Id}] '{dest.Name}'. Nothing written - call again with apply=true.";

            var n = await benchmarks.LinkByNameAsync(modelName.Trim(), dest.Id);
            return $"Attached {n} benchmark row(s) named '{modelName.Trim()}' to [{dest.Id}] '{dest.Name}'.";
        }

        [McpServerTool(Name = "models_delete_benchmarks")]
        [Description("Delete benchmark rows whose MEASUREMENT was invalid - runs " +
                     "contaminated by parallel load, or rows whose captured config was " +
                     "wrong at entry. Never for numbers that merely went stale: the " +
                     "series is the point. At least one filter is required and they " +
                     "combine with AND; state in your workflow WHY the era was invalid " +
                     "before calling. Returns the count removed. For a dataset spoiled by " +
                     "cross-box contamination or a config-capture bug.")]
        public async Task<string> ModelsDeleteBenchmarksAsync(
            [Description("Only rows for this catalog id, from models_query.")]
            int? modelId = null,
            [Description("Only rows measured on this machine (Lab name, full or partial).")]
            string? machine = null,
            [Description("Only rows captured BEFORE this ISO timestamp (UTC), e.g. " +
                         "2026-08-26T21:00:00.")]
            string? capturedBefore = null,
            [Description("Only rows captured AT OR AFTER this ISO timestamp (UTC). With capturedBefore it is a window: " +
                         "one run between two good runs on the same box is removed alone.")]
            string? capturedAfter = null,
            [Description("Only rows of this metric, e.g. gen_tok_s. Combine with modelId/machine " +
                         "to target precisely - a bare modelId deletes that model's rows EVERYWHERE " +
                         "(one such call can destroy many valid measurements).")]
            string? metric = null,
            [Description("Only rows whose ModelName is exactly this - the row's own identity, " +
                         "which need not be a catalog entry.")]
            string? modelName = null,
            [Description("Only rows measured at exactly this quant, e.g. NVFP4-HIGH. Use this " +
                         "when a capture bug labelled one setup wrongly: it removes that setup and " +
                         "leaves every other quant of the same model on the same box untouched.")]
            string? quant = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var benchmarks = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Benchmarks>();

            int? machineId = null;
            if (!string.IsNullOrWhiteSpace(machine))
            {
                var machines = await MachineNamesAsync(scope);
                var hits = machines.Where(kv => kv.Value.Contains(machine, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count == 0) return $"No Lab machine matching '{machine}'.";
                if (hits.Count > 1) return $"'{machine}' matches several machines: {string.Join(", ", hits.Select(h => h.Value))}. Be more specific.";
                machineId = hits[0].Key;
            }

            DateTime? before = null;
            if (!string.IsNullOrWhiteSpace(capturedBefore))
            {
                if (!DateTime.TryParse(capturedBefore, null,
                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                        out var parsed))
                    return $"Could not parse capturedBefore '{capturedBefore}'. Use ISO like 2026-08-26T21:00:00.";
                before = parsed;
            }
            DateTime? after = null;
            if (!string.IsNullOrWhiteSpace(capturedAfter))
            {
                if (!DateTime.TryParse(capturedAfter, null,
                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                        out var parsedAfter))
                    return $"Could not parse capturedAfter '{capturedAfter}'. Use ISO like 2026-08-26T21:00:00.";
                after = parsedAfter;
            }

            if (modelId == null && machineId == null && before == null && after == null && metric == null
                && string.IsNullOrWhiteSpace(modelName) && string.IsNullOrWhiteSpace(quant))
                return "Refusing: at least one filter (modelId, machine, capturedBefore, metric, modelName, quant) is required - there is no delete-everything.";

            var removed = await benchmarks.DeleteRangeAsync(modelId, machineId, before, metric,
                string.IsNullOrWhiteSpace(modelName) ? null : modelName.Trim(),
                string.IsNullOrWhiteSpace(quant) ? null : quant.Trim(), after);
            return removed == 0
                ? "No rows matched those filters."
                : $"Deleted {removed} benchmark row(s). The series they belonged to start clean from here.";
        }

        [McpServerTool(Name = "models_record_reference_score")]
        [Description("Record a PUBLISHED benchmark score for a model - SWE-bench Verified/Pro, " +
                     "Aider polyglot… - cited from an online source. Catalog-domain: a fact about " +
                     "the checkpoint itself, never a fleet measurement. Source URL is mandatory; " +
                     "note the evaluated variant (published figures describe the full-precision " +
                     "checkpoint, not the quant a box serves).")]
        public async Task<string> ModelsRecordReferenceScoreAsync(
            [Description("Catalog id, from models_query.")]
            int modelId,
            [Description("The benchmark: aa_intelligence_index (Artificial Analysis Intelligence Index - the Benchmarks page's DEFAULT score; cite artificialanalysis.ai), swe_bench_verified, swe_bench_pro, aider_polyglot…")]
            string benchmark,
            [Description("The published score.")]
            double score,
            [Description("The URL the figure came from. Mandatory - an uncited score is a rumor.")]
            string source,
            [Description("independent or vendor_reported. ⚠️ A vendor's own claim and an " +
                         "independently-run figure are not the same evidence - Aider Polyglot's " +
                         "leaderboard once read 0 verified / 22 self-reported. Omit when " +
                         "nobody has established which; unknown is not 'independent'.")]
            string? provenance = null,
            [Description("The precision actually evaluated - BF16, FP8, or a quant name. Published " +
                         "figures almost always describe the full-precision checkpoint, never the " +
                         "quant a box serves.")]
            string? evaluatedPrecision = null,
            [Description("The harness: 'SWE-Agent', 'Claude Code', 'mini-swe-agent'. Scaffold moves " +
                         "a SWE-bench number by more than most model differences do.")]
            string? scaffold = null,
            [Description("Context window the evaluation ran at, in tokens.")]
            int? evaluatedContextTokens = null,
            [Description("Anything the fields above cannot hold. ⛔ Stays on the box - free text " +
                         "never syncs, so a fact worth discussing remotely belongs in a field.")]
            string? notes = null,
            [Description("Publication date, ISO, if known.")]
            string? capturedAt = null)
        {
            if (string.IsNullOrWhiteSpace(benchmark)) return "Benchmark is required.";
            if (string.IsNullOrWhiteSpace(source)) return "Source URL is required - an uncited published score is a rumor.";
            if (provenance != null && provenance != "independent" && provenance != "vendor_reported")
                return "Provenance must be 'independent' or 'vendor_reported' - or omitted when nobody has established which.";

            using var scope = _scopeFactory.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Catalog>();
            var scores = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ReferenceScores>();

            var entry = await catalog.GetByIdAsync(modelId);
            if (entry == null) return $"No catalog entry with id {modelId}.";

            DateTime captured = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(capturedAt) &&
                !DateTime.TryParse(capturedAt, null,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                    out captured))
                return $"Could not parse capturedAt '{capturedAt}'.";

            var id = await scores.CreateAsync(new Model_Models_ReferenceScore
            {
                ModelId = modelId,
                Benchmark = benchmark.Trim(),
                Score = score,
                Source = source.Trim(),
                Provenance = provenance,
                EvaluatedPrecision = evaluatedPrecision,
                Scaffold = scaffold,
                EvaluatedContextTokens = evaluatedContextTokens,
                Notes = notes,
                CapturedAt = captured
            });
            return $"Recorded {benchmark.Trim()} {score:0.##} for '{entry.Name}' (reference score {id}).";
        }

        [McpServerTool(Name = "models_delete_reference_score")]
        [Description("Delete ONE reference score by its id (from the reference-scores listing) - " +
                     "for a figure that was mis-entered or has been corrected upstream.")]
        public async Task<string> ModelsDeleteReferenceScoreAsync(
            [Description("The reference score id.")]
            int scoreId)
        {
            using var scope = _scopeFactory.CreateScope();
            var scores = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ReferenceScores>();
            var existing = await scores.GetByIdAsync(scoreId);
            if (existing == null) return $"No reference score with id {scoreId}.";
            await scores.DeleteAsync(scoreId);
            return $"Deleted reference score {scoreId} ({existing.Benchmark} {existing.Score:0.##} for model #{existing.ModelId}).";
        }

        [McpServerTool(Name = "models_record_wont_fit")]
        [Description("Record a FIT VERDICT: a real load was ATTEMPTED and this exact setup " +
                     "cannot serve on this machine. ⛔ TESTED DATA ONLY - NO MANUAL VERDICTS " +
                     ": the reason must be the load error verbatim from " +
                     "the box's own logs. A policy, an estimate, or an untried arithmetic " +
                     "argument is NOT a verdict - leave the cell untested. A transient failure " +
                     "is not a verdict either: an HTTP 500 with no load error in the logs is " +
                     "INCONCLUSIVE, record nothing. configJson is the exact setup attempted - " +
                     "the same model may fit the same box under a different config.")]
        public async Task<string> ModelsRecordWontFitAsync(
            [Description("Catalog id, from models_query.")]
            int modelId,
            [Description("Machine name from the Lab inventory.")]
            string machine,
            [Description("The EXACT setup attempted, as a JSON object: ctx, KV precision, slots, MTP, offload.")]
            string configJson,
            [Description("The load error verbatim from the box's own logs - measured evidence only.")]
            string reason,
            [Description("The suite that attempted the load.")]
            string? source = null,
            [Description("When it was established, ISO, if not right now.")]
            string? capturedAt = null)
        {
            if (string.IsNullOrWhiteSpace(configJson)) return "ConfigJson is required - a verdict is about an exact setup.";
            if (string.IsNullOrWhiteSpace(reason)) return "Reason is required - a verdict without evidence is a guess.";

            using var scope = _scopeFactory.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Catalog>();
            var verdicts = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_FitVerdicts>();

            var entry = await catalog.GetByIdAsync(modelId);
            if (entry == null) return $"No catalog entry with id {modelId}.";

            var machines = await MachineNamesAsync(scope);
            var hits = machines.Where(kv => kv.Value.Contains(machine, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0) return $"No Lab machine matching '{machine}'.";
            if (hits.Count > 1) return $"'{machine}' matches several machines: {string.Join(", ", hits.Select(h => h.Value))}. Be more specific.";

            DateTime captured = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(capturedAt) &&
                !DateTime.TryParse(capturedAt, null,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                    out captured))
                return $"Could not parse capturedAt '{capturedAt}'.";

            var id = await verdicts.CreateAsync(new Model_Models_FitVerdict
            {
                ModelId = modelId,
                MachineId = hits[0].Key,
                ConfigJson = configJson,
                Reason = reason,
                Source = source,
                CapturedAt = captured
            });
            return $"Recorded fit verdict {id}: '{entry.Name}' cannot serve on {hits[0].Value} under that config.";
        }

        [McpServerTool(Name = "models_withdraw_wont_fit")]
        [Description("Withdraw ONE fit verdict by its id - because the setup loaded after all " +
                     "(driver/engine change, freed VRAM) or the verdict was wrong. A disproven " +
                     "verdict must vanish, not linger as history.")]
        public async Task<string> ModelsWithdrawWontFitAsync(
            [Description("The verdict id, from the fit-verdicts listing.")]
            int verdictId)
        {
            using var scope = _scopeFactory.CreateScope();
            var verdicts = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_FitVerdicts>();
            var existing = await verdicts.GetByIdAsync(verdictId);
            if (existing == null) return $"No fit verdict with id {verdictId}.";
            await verdicts.DeleteAsync(verdictId);
            return $"Withdrew fit verdict {verdictId} (model #{existing.ModelId} on machine #{existing.MachineId}).";
        }

        // ------------------------------------------------------------------
        // Storage locations - where the weights live, MEASURED by a refresh
        // ------------------------------------------------------------------

        [McpServerTool(Name = "models_delete_model")]
        [Description("DELETE a catalog entry - for a model whose weights are gone. apply=false (default) only " +
                     "REPORTS what goes with it. Benchmarks are kept: they lose the link but keep the model name " +
                     "and HF id, and re-attach if a model with that HF id comes back. Its serving rows, reference " +
                     "scores and fit verdicts are deleted with it. ⛔ Refused while an ACTIVE serving row points at " +
                     "it - retire or delete that row first. A full models_refresh_storage deletes an entry with no " +
                     "folder left on its own; this is for doing it now.")]
        public async Task<string> ModelsDeleteModelAsync(
            [Description("Catalog id, from models_query.")]
            int modelId,
            [Description("true deletes. Default false reports only.")]
            bool apply = false)
        {
            using var scope = _scopeFactory.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Catalog>();
            var entry = await catalog.GetByIdAsync(modelId);
            if (entry == null) return $"No catalog entry with id {modelId}. Nothing was deleted.";
            var serving = (await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Serving>().GetAllAsync())
                .Where(r => r.ModelId == modelId).ToList();
            var active = serving.Where(r => r.Status == "active").ToList();
            var folders = (await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Storage>().GetFoldersAsync())
                .Count(f => f.ModelId == modelId);
            var what = $"'{entry.Name}' (#{entry.Id}, HF id {entry.HfId ?? "none"}): {serving.Count} serving row(s), " +
                       $"{folders} folder(s) on disk. Benchmarks are kept and re-attach by HF id.";
            if (active.Count > 0)
                return $"REFUSED: {what} Active serving row(s) {string.Join(", ", active.Select(r => $"#{r.Id}"))} point at it - " +
                       "delete (models_delete_serving) them first.";
            if (!apply)
                return $"REPORT ONLY - nothing changed. {what}" +
                       (folders > 0 ? " ⚠️ Its folders are still on disk: the next refresh re-creates it unless they are deleted." : "") +
                       " Re-run with apply=true.";
            await catalog.DeleteAsync(modelId);
            return $"DELETED {what}";
        }

        [McpServerTool(Name = "models_storage")]
        [Description("Where the weights live: each storage location (a named path), its measured " +
                     "total, when it was last refreshed and why a refresh failed, plus folders no " +
                     "catalog entry claims. Pass location to list the models in it with their GB " +
                     "and the total - 'what is in Hot and how much is it'. Sizes are what the last " +
                     "refresh measured; run models_refresh_storage first if they may be stale.")]
        public async Task<string> ModelsStorageAsync(
            [Description("Location name, full or partial ('Hot'). Omit for the overview.")]
            string? location = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var storage = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Storage>();
            var catalog = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Catalog>();
            var locations = (await storage.GetLocationsAsync()).ToList();
            if (locations.Count == 0)
                return "No storage locations yet. Add one with models_set_storage_location (name + the path " +
                       "as this server sees it), then models_refresh_storage.";
            var folders = (await storage.GetFoldersAsync()).ToList();
            var names = (await catalog.GetAllAsync()).ToDictionary(e => e.Id, e => e.Name);
            string Model(int? id) => id.HasValue ? (names.TryGetValue(id.Value, out var n) ? n : $"#{id}") : "-";
            var sb = new StringBuilder();

            if (!string.IsNullOrWhiteSpace(location))
            {
                var hits = locations.Where(l => l.Name.Contains(location, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count == 0) return $"No storage location matching '{location}'. Locations: {string.Join(", ", locations.Select(l => l.Name))}.";
                foreach (var l in hits)
                {
                    var mine = folders.Where(f => f.LocationId == l.Id).ToList();
                    sb.AppendLine($"[{l.Id}] {l.Name} - {l.Path} - {Gb(mine.Sum(f => f.SizeBytes)):0.#} GB in {mine.Count} folder(s)" +
                                  (l.LastScannedAt.HasValue ? $", refreshed {l.LastScannedAt:yyyy-MM-dd HH:mm} UTC" : ", never refreshed"));
                    if (l.LastScanError != null) sb.AppendLine($"  ⚠️ last refresh failed: {l.LastScanError}");
                    foreach (var m in mine.Where(f => f.ModelId.HasValue).GroupBy(f => f.ModelId!.Value)
                                          .OrderByDescending(g => g.Sum(f => f.SizeBytes)))
                        sb.AppendLine($"  {Model(m.Key)}: {Gb(m.Sum(f => f.SizeBytes)):0.#} GB ({string.Join(", ", m.Select(f => $"#{f.Id} {f.Folder} <- {f.SourceRepo ?? "no source"}" +
                            (f.UpstreamRemoved ? " ⚠️ UPSTREAM REMOVED (last copy?)" : "") +
                            (f.SupersededBy != null ? $" [superseded by {f.SupersededBy}]" : "")))})");
                    foreach (var f in mine.Where(f => !f.ModelId.HasValue))
                        sb.AppendLine($"  folder #{f.Id} {f.Folder}: {Gb(f.SizeBytes):0.#} GB - {(f.Assigned ? "not a model" : "UNMATCHED")}" +
                                      $" - source {f.SourceRepo ?? "none"}{(f.HfError != null ? $" ⚠️ {f.HfError}" : "")}");
                }
                return sb.ToString().TrimEnd();
            }

            foreach (var l in locations)
            {
                var mine = folders.Where(f => f.LocationId == l.Id).ToList();
                sb.AppendLine($"[{l.Id}] {l.Name} - {l.Path} - {Gb(mine.Sum(f => f.SizeBytes)):0.#} GB, " +
                              $"{mine.Where(f => f.ModelId.HasValue).Select(f => f.ModelId).Distinct().Count()} model(s)" +
                              (l.LastScannedAt.HasValue ? $", refreshed {l.LastScannedAt:yyyy-MM-dd HH:mm} UTC" : ", never refreshed"));
                if (l.LastScanError != null) sb.AppendLine($"  ⚠️ last refresh failed: {l.LastScanError}");
            }
            var locNames = locations.ToDictionary(l => l.Id, l => l.Name);
            var noSource = folders.Where(f => f.SourceRepo == null && !f.Assigned).ToList();
            if (noSource.Count > 0)
            {
                sb.AppendLine("Folders with no Hugging Face source (set with models_set_folder_sources, or mark not a model):");
                foreach (var f in noSource)
                    sb.AppendLine($"  folder #{f.Id} {locNames.GetValueOrDefault(f.LocationId, "?")}/{f.Folder}: {Gb(f.SizeBytes):0.#} GB" +
                                  (f.ModelId.HasValue ? $" (name-matched to {Model(f.ModelId)})" : " - UNMATCHED"));
            }
            var failed = folders.Where(f => f.HfError != null).ToList();
            if (failed.Count > 0)
            {
                sb.AppendLine("Sources Hugging Face could not resolve:");
                foreach (var f in failed)
                    sb.AppendLine($"  folder #{f.Id} {locNames.GetValueOrDefault(f.LocationId, "?")}/{f.Folder}: {f.HfError}");
            }
            var all = (await catalog.GetAllAsync()).ToList();
            var catalogNoHf = all.Where(e => e.HfId == null).ToList();
            if (catalogNoHf.Count > 0)
                sb.AppendLine($"Catalog entries with no HF id ({catalogNoHf.Count}): {string.Join(", ", catalogNoHf.Select(e => $"[{e.Id}] {e.Name}"))}");
            // A refresh fills what Hugging Face states; the rest (family, active params, an LLM's
            // category) is typed with models_update_model. Listed so a gap is seen, not inherited.
            var blanks = all.Select(e => (e, missing: new[]
                {
                    e.Family == null ? "family" : null,
                    e.ParamsB == null ? "params" : null,
                    e.Architecture == null ? "architecture" : null,
                    e.Architecture == "MoE" && e.ActiveParamsB == null ? "active params" : null,
                    e.Category == null ? "category" : null,
                    e.ReleaseDate == null ? "release date" : null,
                }.Where(m => m != null).ToList()))
                .Where(x => x.missing.Count > 0).ToList();
            if (blanks.Count > 0)
            {
                sb.AppendLine($"Catalog entries with blank fields ({blanks.Count}) - fill with models_update_model:");
                foreach (var (e, missing) in blanks)
                    sb.AppendLine($"  [{e.Id}] {e.Name}: {string.Join(", ", missing)}");
            }
            return sb.ToString().TrimEnd();
        }

        [McpServerTool(Name = "models_set_storage_location")]
        [Description("Add, change or delete a storage location: a short name ('Hot', 'Cold') and the " +
                     "path of its model folders AS THIS SERVER SEES IT (a container path in Docker - the " +
                     "share must be mounted there; read-only is enough). Each top-level folder under the " +
                     "path is one model folder. Pass locationId to change or delete one; omit it to add. " +
                     "Run models_refresh_storage afterwards to measure it.")]
        public async Task<string> ModelsSetStorageLocationAsync(
            [Description("Existing location id, from models_storage. Omit to add.")]
            int? locationId = null,
            [Description("Short name, e.g. 'Hot'.")]
            string? name = null,
            [Description("Path of the model folders on this server, e.g. /storage/hot/Models.")]
            string? path = null,
            [Description("Order in lists and in the Location column, lowest first.")]
            int? sortOrder = null,
            [Description("Anything worth keeping with the location. '' clears it.")]
            string? notes = null,
            [Description("true deletes the location and its measured folders.")]
            System.Text.Json.JsonElement? delete = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var storage = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Storage>();

            if (locationId == null)
            {
                if (AsBool(delete) == true) return "Pass locationId to delete a location.";
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path))
                    return "name and path are required to add a location.";
                var id = await storage.CreateLocationAsync(new Model_Models_StorageLocation
                {
                    Name = name.Trim(), Path = path.Trim(), SortOrder = sortOrder ?? 0,
                    Notes = string.IsNullOrWhiteSpace(notes) ? null : notes
                });
                return $"Added location '{name.Trim()}' (id {id}) at {path.Trim()}" +
                       (Directory.Exists(path.Trim()) ? ". Run models_refresh_storage to measure it."
                                                      : ". ⚠️ This server cannot see that path yet - mount it, then refresh.");
            }

            var loc = await storage.GetLocationAsync(locationId.Value);
            if (loc == null) return $"No storage location with id {locationId}.";
            if (AsBool(delete) == true)
            {
                await storage.DeleteLocationAsync(loc.Id);
                return $"Deleted location '{loc.Name}' and its measured folders.";
            }
            if (!string.IsNullOrWhiteSpace(name)) loc.Name = name.Trim();
            if (!string.IsNullOrWhiteSpace(path)) loc.Path = path.Trim();
            if (sortOrder.HasValue) loc.SortOrder = sortOrder.Value;
            if (notes != null) loc.Notes = notes == "" ? null : notes;
            await storage.UpdateLocationAsync(loc);
            return $"Updated location '{loc.Name}' (id {loc.Id}) at {loc.Path}.";
        }

        [McpServerTool(Name = "models_set_folder_sources")]
        [Description("Say which Hugging Face repo each storage folder came from - the key the catalog " +
                     "is built on. The refresh resolves each repo to the MODEL it holds (a quant's " +
                     "'quantized' link leads up to its model; a fine-tune is its own) and files the folder " +
                     "under it, creating the catalog entry if needed. Folders that say so themselves need " +
                     "nothing: a one-line .hf-repo file, a clone of huggingface.co, or an HF cache folder " +
                     "(models--owner--repo). Use this for the rest - e.g. read the repo URLs from the script " +
                     "that downloaded them. Run models_refresh_storage afterwards.")]
        public async Task<string> ModelsSetFolderSourcesAsync(
            [Description("JSON array: [{\"location\":\"Hot\",\"folder\":\"Qwen3.8-27B\",\"sourceRepo\":\"unsloth/Qwen3.8-27B-GGUF\"}]. " +
                         "folderId may replace location+folder. sourceRepo '' clears it.")]
            string sourcesJson)
        {
            List<Dictionary<string, System.Text.Json.JsonElement>>? items;
            try { items = System.Text.Json.JsonSerializer.Deserialize<List<Dictionary<string, System.Text.Json.JsonElement>>>(sourcesJson); }
            catch (Exception ex) { return $"Could not parse sourcesJson: {ex.Message}"; }
            if (items == null || items.Count == 0) return "sourcesJson held no entries.";

            using var scope = _scopeFactory.CreateScope();
            var storage = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Storage>();
            var locations = (await storage.GetLocationsAsync()).ToList();
            var folders = (await storage.GetFoldersAsync()).ToList();
            var sb = new StringBuilder();
            var set = 0;
            string? Str(Dictionary<string, System.Text.Json.JsonElement> d, string k) =>
                d.TryGetValue(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;

            foreach (var it in items)
            {
                Model_Models_StorageFolder? f = null;
                if (it.TryGetValue("folderId", out var fid) && fid.TryGetInt32(out var id)) f = folders.FirstOrDefault(x => x.Id == id);
                else
                {
                    var loc = locations.FirstOrDefault(l => l.Name.Equals(Str(it, "location") ?? "", StringComparison.OrdinalIgnoreCase));
                    f = loc == null ? null : folders.FirstOrDefault(x => x.LocationId == loc.Id && x.Folder.Equals(Str(it, "folder") ?? "", StringComparison.Ordinal));
                }
                var raw = Str(it, "sourceRepo");
                if (f == null) { sb.AppendLine($"NOT FOUND: {Str(it, "location")}/{Str(it, "folder")} - refresh the location first"); continue; }
                var repo = Service_Models_HfResolver.NormalizeRepo(raw);
                if (!string.IsNullOrWhiteSpace(raw) && repo == null) { sb.AppendLine($"BAD REPO: {f.Folder} '{raw}' - use owner/repo"); continue; }
                await storage.SetFolderSourceAsync(f.Id, repo);
                set++;
            }
            return $"Set {set} folder source(s). Run models_refresh_storage to resolve them." +
                   (sb.Length > 0 ? "\n" + sb.ToString().TrimEnd() : "");
        }

        [McpServerTool(Name = "models_set_folder_superseded")]
        [Description("Record that a storage folder's build was superseded/replaced by another build (usually " +
                     "another folder: 'GLM-5.3-Flash-EXL3-4bpw-TensorFold'). Shown on the folder's row in the " +
                     "Catalog; kept across refreshes. A superseded build is not deleted by this - the archive " +
                     "decides that. Pair it with the 'Upstream removed' flag models_storage shows: a superseded " +
                     "build whose upstream is gone is a last copy of something replaced.")]
        public async Task<string> ModelsSetFolderSupersededAsync(
            [Description("Folder id, the '#n' in models_storage.")]
            int folderId,
            [Description("What replaced it; '' clears it.")]
            string supersededBy)
        {
            using var scope = _scopeFactory.CreateScope();
            var storage = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Storage>();
            var f = await storage.GetFolderAsync(folderId);
            if (f == null) return $"No storage folder with id {folderId}.";
            await storage.SetFolderSupersededAsync(folderId, supersededBy);
            return string.IsNullOrWhiteSpace(supersededBy)
                ? $"'{f.Folder}' is no longer marked superseded."
                : $"'{f.Folder}' marked superseded by '{supersededBy.Trim()}'.";
        }

        [McpServerTool(Name = "models_rebuild_catalog")]
        [Description("Start the catalog over from storage: delete every entry and let a refresh re-create " +
                     "them from the folders by HF id, re-linking benchmarks. ⛔ Refused while any serving row, " +
                     "reference score or fit verdict exists - a delete takes those with its entry. apply=false " +
                     "(default) only REPORTS each entry, its HF id and how many rows point at it. Hand-entered " +
                     "details on entries are lost.")]
        public async Task<string> ModelsRebuildCatalogAsync(
            [Description("true performs it. Default false reports only.")]
            bool apply = false)
        {
            using var scope = _scopeFactory.CreateScope();
            var scan = scope.ServiceProvider.GetRequiredService<Service_Models_StorageScan>();
            var r = await scan.RebuildCatalogAsync(apply);
            var sb = new StringBuilder();
            sb.AppendLine(r.Applied ? $"REBUILT: {r.Deleted} entries deleted, {r.Created} created from storage."
                                    : "REPORT ONLY - nothing changed. Re-run with apply=true.");
            foreach (var n in r.Notes) sb.AppendLine($"⚠️ {n}");
            foreach (var e in r.Entries)
                sb.AppendLine($"  [{e.Id}] {e.Name} - {e.HfId ?? "NO HF ID"} - {e.References} row(s)");
            return sb.ToString().TrimEnd();
        }

        [McpServerTool(Name = "models_refresh_storage")]
        [Description("Re-measure the storage locations: list each path's top-level folders, measure " +
                     "their size on disk, and match each to a catalog entry by name (the longest catalog " +
                     "name the folder starts with, case and punctuation ignored). Folders assigned by " +
                     "hand keep their assignment. A path the server cannot see is reported and its " +
                     "previous folders kept. It also DETECTS each folder's quants from its files (GGUF tiers, " +
                     "safetensors quantization config, MTP from the tensor names, sizes measured) and DERIVES every " +
                     "catalog entry's quant list, summary and size from them - nothing about quants is typed. " +
                     "Blank params, release date, architecture, context and category are filled from Hugging Face " +
                     "(a field with a value is never overwritten). A full refresh (no locationId) that read every " +
                     "location DELETES each entry with no folder left - its weights are gone; benchmarks are kept " +
                     "and re-attach by HF id; an entry an active serving row points at is kept and reported. " +
                     "Can take a minute on large network shares.")]
        public async Task<string> ModelsRefreshStorageAsync(
            [Description("Location id to refresh just that one. Omit for all.")]
            int? locationId = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var scan = scope.ServiceProvider.GetRequiredService<Service_Models_StorageScan>();
            var results = await scan.RefreshAsync(locationId);
            if (results.Count == 0) return locationId.HasValue ? $"No storage location with id {locationId}." : "No storage locations to refresh.";
            var pruneNote = locationId.HasValue ? "\nOne location only: entries whose weights are gone are deleted by a full refresh."
                : results.Any(r => r.Error != null) ? "\nA location could not be read: nothing was deleted from the catalog."
                : scan.Pruned.Count > 0 ? "\n" + string.Join("\n", scan.Pruned) : "";
            return string.Join("\n", results.Select(r => r.Error != null
                ? $"{r.Name}: FAILED - {r.Error}"
                : $"{r.Name}: {r.Folders} folder(s), {Gb(r.SizeBytes):0.#} GB" +
                  (r.Created > 0 ? $", {r.Created} model(s) created" : "") +
                  (r.NoSource > 0 ? $", {r.NoSource} without a source" : "") +
                  (r.Unmatched > 0 ? $", {r.Unmatched} unmatched" : ""))) + pruneNote;
        }

        [McpServerTool(Name = "models_assign_storage_folder")]
        [Description("Say which catalog entry a measured folder holds, when name matching got it wrong " +
                     "or found nothing (folder ids from models_storage). The choice survives refreshes. " +
                     "modelId=0 marks the folder as not a model (tooling, image-gen); auto=true hands it " +
                     "back to name matching. newModel=true is THE ONLY WAY a model enters the catalog: " +
                     "the folder becomes a new entry (name defaults to the folder's, lower-cased) - use it " +
                     "for a genuinely different model, never a quant or variant of one already there.")]
        public async Task<string> ModelsAssignStorageFolderAsync(
            [Description("Folder id, the '#n' in models_storage.")]
            int folderId,
            [Description("Catalog id this folder holds, or 0 for 'not a model'.")]
            int? modelId = null,
            [Description("true clears a manual assignment; the next refresh matches by name again.")]
            System.Text.Json.JsonElement? auto = null,
            [Description("true creates a NEW catalog entry from this folder and assigns it.")]
            System.Text.Json.JsonElement? newModel = null,
            [Description("With newModel: the model's name, e.g. 'deepseek-v4.1-flash'. No quant, window " +
                         "or MTP in it. Defaults to the folder name, lower-cased.")]
            string? name = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var storage = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Storage>();
            var catalog = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Catalog>();
            var folder = await storage.GetFolderAsync(folderId);
            if (folder == null) return $"No storage folder with id {folderId}.";

            if (AsBool(newModel) == true)
            {
                var scan = scope.ServiceProvider.GetRequiredService<Service_Models_StorageScan>();
                var (created, error) = await scan.CreateModelFromFolderAsync(folderId, name);
                return error ?? $"Added '{created!.Name}' (id {created.Id}) to the catalog from '{folder.Folder}'. " +
                                "Fill in family, params, architecture with models_update_model.";
            }

            if (AsBool(auto) == true)
            {
                var match = Service_Models_StorageScan.Match(folder.Folder, await catalog.GetAllAsync());
                await storage.AssignFolderAsync(folderId, match, false);
                return $"'{folder.Folder}' is back on name matching" +
                       (match.HasValue ? $" (matches #{match})." : " (no catalog name matches it).");
            }
            if (modelId == null) return "Pass modelId (0 = not a model), auto=true or newModel=true.";
            if (modelId == 0)
            {
                await storage.AssignFolderAsync(folderId, null, true);
                return $"'{folder.Folder}' marked as not a model.";
            }
            var entry = await catalog.GetByIdAsync(modelId.Value);
            if (entry == null) return $"No catalog entry with id {modelId}.";
            await storage.AssignFolderAsync(folderId, entry.Id, true);
            return $"'{folder.Folder}' now holds '{entry.Name}'.";
        }

        // ------------------------------------------------------------------
        // Summary - the dashboard's findings document
        // ------------------------------------------------------------------

        [McpServerTool(Name = "models_summary")]
        [Description("The MODELS dashboard's findings: one Markdown document saying what the best " +
                     "model to run is per layout (e.g. 2 x 1, 2 x 2, 4 Sparks) and why. Read it before " +
                     "recommending a model - it is the user's settled conclusion so far.")]
        public async Task<string> ModelsSummaryAsync()
        {
            using var scope = _scopeFactory.CreateScope();
            var summary = await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Summary>().GetAsync();
            if (string.IsNullOrWhiteSpace(summary.Body)) return "The summary is empty. Write it with models_set_summary.";
            return $"(saved {summary.UpdatedAt:yyyy-MM-dd HH:mm} UTC via {summary.UpdatedBy ?? "?"})\n\n{summary.Body}";
        }

        [McpServerTool(Name = "models_set_summary")]
        [Description("Write the MODELS dashboard's findings document (Markdown: headings, lists, " +
                     "**bold**, `code`, pipe tables). It is shown as the Models Dashboard tab. " +
                     "mode='replace' (default) overwrites it - read models_summary first and keep what " +
                     "still holds; mode='append' adds a section at the end. State where numbers came from " +
                     "(ours vs a recipe author's).")]
        public async Task<string> ModelsSetSummaryAsync(
            [Description("The Markdown to write.")]
            string markdown,
            [Description("'replace' (default) or 'append'.")]
            string? mode = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var manager = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_Summary>();
            var append = string.Equals(mode, "append", StringComparison.OrdinalIgnoreCase);
            if (!append && mode != null && !string.Equals(mode, "replace", StringComparison.OrdinalIgnoreCase))
                return "mode must be 'replace' or 'append'.";
            var body = markdown ?? string.Empty;
            if (append)
            {
                var current = (await manager.GetAsync()).Body;
                body = string.IsNullOrWhiteSpace(current) ? body : current.TrimEnd() + "\n\n" + body;
            }
            await manager.SaveAsync(body, "mcp");
            return $"Summary {(append ? "appended" : "replaced")} ({body.Length} chars). It shows on the Models Dashboard tab.";
        }

        // ------------------------------------------------------------------
        // Serving as a CONTROL: the model servers the page can drive, the jobs that swap them,
        // and the profiles that say which servers run together. A server is a row (how to reach
        // a box, which driver); a job is one request, whose phase the runner writes as the box
        // reports it. The tool names still say "target"; the thing is a model server.
        // ------------------------------------------------------------------

        // A model server by its id, its own alias, or an alias of the active profile.
        private static async Task<Model_Models_ServingTarget?> FindServerAsync(IServiceScope scope, string? server)
        {
            var targets = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();
            if (int.TryParse(server, out var id)) return await targets.GetByIdAsync(id);
            var own = await targets.GetByAliasAsync(server ?? "");
            if (own != null) return own;
            var (resolved, _) = await scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>().ResolveAsync(server ?? "");
            return resolved?.Target;
        }

        // ⛔ The tray parses these lines: "[id] alias (display) | machines | kind | job ...". Add
        // to the END of a line, never in the middle.
        [McpServerTool(Name = "models_serving_targets")]
        [Description("The MODEL SERVERS the Serving page can drive, with the latest swap job on each. " +
                     "A model server is anything that serves one endpoint: one machine, or a head plus " +
                     "N workers. The row says HOW to reach it and which driver speaks to it; what it " +
                     "serves is its serving row. Each line ends with the aliases that reach it in the " +
                     "active profile, or says it is not in it (models_serving_profiles). Add or change " +
                     "one with models_set_serving_target.")]
        public async Task<string> ModelsServingTargetsAsync()
        {
            using var scope = _scopeFactory.CreateScope();
            var targets = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();
            var jobs = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>();

            var list = (await targets.GetAllAsync()).ToList();
            if (list.Count == 0)
                return "No model servers yet. Add one with models_set_serving_target (alias, kind, and a control block).";

            var machineNames = await MachineNamesAsync(scope);
            var active = await scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>().ActiveAliasesByTargetAsync();
            var keys = scope.ServiceProvider.GetService<Service_Models_ServerKeys>();
            var sb = new StringBuilder();
            foreach (var t in list)
            {
                var job = await jobs.LatestForTargetAsync(t.Id);
                var jobText = job == null ? "no job yet" : $"job #{job.Id} {job.Phase}{(string.IsNullOrWhiteSpace(job.Note) ? "" : $" - {job.Note}")}";
                var names = t.AllMachineIds().Select(id => machineNames.TryGetValue(id, out var n) ? n : $"machine #{id}").ToList();
                var box = names.Count == 0 ? "untracked" : string.Join(" + ", names);
                var reach = active.TryGetValue(t.Id, out var aliases) ? $"aliases {string.Join(", ", aliases)}" : "not in the active profile";
                // An agent server says whether its key is stored (never the key); a tp-cluster says it is deprecated.
                var driver = t.Kind == Model_Models_ServingTarget.AgentKind
                    ? (keys != null && await keys.IsSetAsync(t.Id) ? " | agent key set" : " | NO agent key - generate one in the page (Model servers -> Edit)")
                    : t.Kind == Model_Models_ServingTarget.ClusterKind ? " | tp-cluster is deprecated (SSH): switch it to an agent" : "";
                sb.AppendLine($"[{t.Id}] {t.Alias} ({t.DisplayName ?? t.Alias}) | {box} | {t.Kind}{(t.Enabled ? "" : " | disabled")} | {jobText}{driver} | {reach}");
            }
            return sb.ToString().TrimEnd();
        }

        [McpServerTool(Name = "models_set_serving_target")]
        [Description("Add or change a MODEL SERVER - anything that serves one endpoint: one machine, or a " +
                     "head plus N workers. Omit id to create. alias is the server's own alias: unique among " +
                     "servers, the id its engine answers with, no spaces. kind is 'agent' (driven through the " +
                     "model server agent on its head, over HTTP with its own key - ModelServerAgent/ in the repo), " +
                     "'llama-swap' (a box that swaps itself), 'static' (nothing to swap), or 'tp-cluster' " +
                     "(DEPRECATED: a head driven by a script over SSH; switch it to 'agent'). machine is the head " +
                     "(the one answering the API); workerMachines lists the cluster's other machines. controlJson " +
                     "is the driver's own block: agent {\"url\":\"http://host:8790\",\"timeoutS\":2400} (optional " +
                     "'port' or 'baseUrl': the model API the contract publishes, default the agent's host on 8888), " +
                     "llama-swap {\"baseUrl\":\"http://host:8080/v1\"}, tp-cluster {\"head\":\"user@host\",\"workers\":[\"user@host\"]}. " +
                     "An agent url's host must be a Lab machine on record or on the server's allow-list, and so must a " +
                     "head or worker; a llama-swap baseUrl must be on the allow-list. An agent's KEY is never part of " +
                     "the block: generate it in the page (Models -> Serving -> Model servers -> Edit), shown once, and " +
                     "put it on the agent. A block that sets 'key', 'token', 'script', 'command' or 'keyPath' is refused. " +
                     "A new server joins the active profile under its own alias when the profile's rules " +
                     "allow (models_serving_profiles); a server serves only while it is in the active profile.")]
        public async Task<string> ModelsSetServingTargetAsync(
            [Description("Existing model server id to change. Omit to create.")]
            int? id = null,
            [Description("The server's own alias, e.g. 'box-ab'. No spaces.")]
            string? alias = null,
            [Description("What every picker shows, e.g. 'Sparks A+B'.")]
            string? displayName = null,
            [Description("agent | llama-swap | static | tp-cluster (deprecated).")]
            string? kind = null,
            [Description("Head machine name from the Lab inventory, full or partial.")]
            string? machine = null,
            [Description("The cluster's worker machines from the Lab inventory, comma-separated ('Spark B, Spark C'). " +
                         "Replaces the list; an empty string clears it. Omit for a box that is alone.")]
            string? workerMachines = null,
            [Description("The driver's control block as JSON. See the tool description for the shapes.")]
            string? controlJson = null,
            [Description("false hides the server without deleting it.")]
            System.Text.Json.JsonElement? enabled = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var manager = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();
            var machines = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Lab_Machines>();
            var profiles = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>();

            Model_Models_ServingTarget target;
            if (id.HasValue)
            {
                var existing = await manager.GetByIdAsync(id.Value);
                if (existing == null) return $"no model server with id {id}.";
                target = existing;
            }
            else
            {
                target = new Model_Models_ServingTarget();
                if (string.IsNullOrWhiteSpace(alias)) return "alias is required to create a model server - it is the id integrations bind to.";
                target.Alias = alias!;
            }

            if (!string.IsNullOrWhiteSpace(alias)) target.Alias = alias!;
            if (displayName != null) target.DisplayName = displayName;
            if (!string.IsNullOrWhiteSpace(kind)) target.Kind = Model_Models_ServingTarget.NormalizeKind(kind);
            if (controlJson != null) target.ControlJson = controlJson;
            if (enabled.HasValue) target.Enabled = enabled.Value.ValueKind == System.Text.Json.JsonValueKind.True;

            var labMachines = (await machines.GetAllMachinesAsync()).ToList();
            if (!string.IsNullOrWhiteSpace(machine))
            {
                var match = labMachines.FirstOrDefault(m => m.Name.Contains(machine!, StringComparison.OrdinalIgnoreCase));
                if (match == null) return $"no Lab machine matches '{machine}'.";
                target.MachineId = match.Id;
            }

            if (workerMachines != null)
            {
                var workers = new List<int>();
                foreach (var name in workerMachines.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var match = labMachines.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                             ?? labMachines.FirstOrDefault(m => m.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
                    if (match == null) return $"no Lab machine matches '{name}'.";
                    workers.Add(match.Id);
                }
                target.WorkerMachineIds = workers;
            }
            var workersProblem = Service_Database_Manager_Models_ServingTargets.WorkersProblem(target);
            if (workersProblem != null) return workersProblem;

            // ⛔ The block says which KNOWN box to reach, never what runs there or where a POST goes.
            if (controlJson != null || !string.IsNullOrWhiteSpace(kind))
            {
                var known = await Service_Models_Serving_Guard.KnownHostsAsync(scope.ServiceProvider);
                var policy = ServingPolicy.FromEnvironment();
                var refused = Service_Models_Serving_Guard.ControlProblem(target.ControlJson, target.Kind, known, policy,
                                                                          storedUnchanged: controlJson == null);
                if (refused != null) return refused;
            }

            var problem = await manager.AliasProblemAsync(target) ?? await profiles.TargetChangeProblemAsync(target);
            if (problem != null) return problem;

            var poke = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Poke>();
            if (id.HasValue)
            {
                if (!await manager.UpdateAsync(target)) return $"model server #{id} was not updated.";
                _ = poke.PokeForTargetIfChangedAsync(target.Id, "server");
                return $"Updated model server #{target.Id}: {target.Alias} ({target.Kind}).";
            }
            target.Id = await manager.CreateAsync(target);
            var joined = await profiles.TargetCreatedAsync(target);
            _ = poke.PokeForTargetIfChangedAsync(target.Id, "server");
            return $"Created model server #{target.Id}: {target.Alias} ({target.Kind}); {joined} LOAD what it serves with models_serve.";
        }

        [McpServerTool(Name = "models_serve")]
        [Description("Change what a model server serves. action='serve' (default) LOADs a preset - a model " +
                     "setup the server can load: the box swaps to it and the serving row is written. " +
                     "action='stage' transfers the preset's weights only, leaving the serving model untouched " +
                     "(the next LOAD is fast). action='rollback' returns the box to its last good preset; no " +
                     "preset is needed. action='restart' stops and starts the preset it already runs (same " +
                     "weights, loaded again) - serving a running preset is otherwise a no-op. action='stop' " +
                     "stops the server and retires its serving row; no preset is needed. " +
                     "Returns at once with a job id - the box does the work, and models_job reports its " +
                     "phase. A serve, rollback, restart or stop on a cluster ends every request on it, " +
                     "including a live session. Refuses if the server already has a job running, or (all " +
                     "but stop) if it is not in the active profile.")]
        public async Task<string> ModelsServeAsync(
            [Description("Model server alias (e.g. 'box-ab') or id.")]
            string target,
            [Description("The preset to load, e.g. 'deepseek-1017'. Omit for action='rollback' or 'stop'. " +
                         "The box owns its preset list - models_catalog shows it.")]
            string? preset = null,
            [Description("serve | stage | rollback | restart | stop. Default serve.")]
            string? action = null,
            [Description("Who asked: 'mcp', 'page', 'tray', a person's name. Free text.")]
            string? requestedBy = null)
        {
            using var scope = _scopeFactory.CreateScope();

            var t = await FindServerAsync(scope, target);
            if (t == null) return $"no model server '{target}'. See models_serving_targets.";

            var verb = string.IsNullOrWhiteSpace(action) ? "serve" : action!.Trim().ToLowerInvariant();
            var runner = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Runner>();
            var (job, error) = await runner.StartAsync(t.Id, preset ?? "", requestedBy ?? "mcp", verb);
            if (job == null) return error ?? "the swap was refused.";

            return verb switch
            {
                "stage" => $"Job #{job.Id}: {t.Alias} staging {preset}. The serving model is untouched; " +
                           $"ask models_job id={job.Id} for the phase.",
                "rollback" => $"Job #{job.Id}: {t.Alias} rolling back to its last good preset. " +
                              $"A cluster takes minutes and ends every request on it; ask models_job id={job.Id}.",
                "stop" => $"Job #{job.Id}: {t.Alias} stopping. It ends every request on it; ask models_job id={job.Id}.",
                _ => $"Job #{job.Id}: {t.Alias} -> {preset}. The box is loading it; ask models_job id={job.Id} " +
                     $"for the phase. A cluster takes 5-15 minutes and ends every request on it."
            };
        }

        // ⛔ The tray reads "phase <word>" out of the one-job line.
        [McpServerTool(Name = "models_job")]
        [Description("One swap job's state: phase, step, note and when it started. Omit id for the " +
                     "newest jobs on every model server. activation= reads a profile activation instead " +
                     "(from models_activate_serving_profile): its phase and each server's step.")]
        public async Task<string> ModelsJobAsync(
            [Description("Job id, from models_serve.")]
            int? id = null,
            [Description("Profile activation id, from models_activate_serving_profile.")]
            int? activation = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var jobs = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>();
            var targets = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();

            if (activation.HasValue)
            {
                var profileDb = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingProfiles>();
                var run = await profileDb.GetJobAsync(activation.Value);
                if (run == null) return $"no profile activation #{activation}.";
                var profile = await profileDb.GetByIdAsync(run.ProfileId);
                var text = new StringBuilder();
                text.AppendLine($"Activation #{run.Id} | profile {profile?.Name ?? $"#{run.ProfileId}"} | phase {run.Phase}" +
                                (string.IsNullOrWhiteSpace(run.Note) ? "" : $" | {run.Note}") +
                                $" | started {run.StartedAt:u}" + (run.FinishedAt.HasValue ? $" | ended {run.FinishedAt:u}" : ""));
                foreach (var step in run.Steps)
                    text.AppendLine($"  {step.Action,-5} {step.Alias} | {step.Phase}" + (string.IsNullOrWhiteSpace(step.Note) ? "" : $" | {step.Note}"));
                return text.ToString().TrimEnd();
            }

            if (id.HasValue)
            {
                var job = await jobs.GetByIdAsync(id.Value);
                if (job == null) return $"no job #{id}.";
                var target = await targets.GetByIdAsync(job.TargetId);
                var what = job.Preset ?? job.Action;
                return $"Job #{job.Id} | {target?.Alias ?? $"server {job.TargetId}"} {job.Action} -> {what} | " +
                       $"phase {job.Phase} | {job.Step}" +
                       (string.IsNullOrWhiteSpace(job.Note) ? "" : $" | {job.Note}") +
                       $" | started {job.StartedAt:u}" +
                       (job.FinishedAt.HasValue ? $" | ended {job.FinishedAt:u}" : "");
            }

            var recent = (await jobs.RecentAsync(10)).ToList();
            if (recent.Count == 0) return "No swap jobs yet.";
            var sb = new StringBuilder();
            foreach (var job in recent)
            {
                var target = await targets.GetByIdAsync(job.TargetId);
                var what = job.Preset ?? (job.Action == "rollback" ? "last_good" : job.Action);
                sb.AppendLine($"#{job.Id} {target?.Alias ?? $"server {job.TargetId}"} {job.Action} -> {what} | {job.Phase}" +
                              (string.IsNullOrWhiteSpace(job.Note) ? "" : $" | {job.Note}"));
            }
            return sb.ToString().TrimEnd();
        }

        [McpServerTool(Name = "models_catalog")]
        [Description("The picker for ONE model server: the presets that box can load, joined to the " +
                     "catalog, then the catalog itself with a presence badge - served (loaded and answering " +
                     "now), staged (the weights are on that box's disk), archive (in a storage location, not " +
                     "on the box), absent (neither). A staged preset loads in minutes; an archive one has " +
                     "to transfer first (models_serve action='stage'). This is the list to pick a LOAD from.")]
        public async Task<string> ModelsCatalogAsync(
            [Description("Model server alias (e.g. 'box-cd') or id.")]
            string machine,
            [Description("Only entries whose name contains this text.")]
            string? search = null)
        {
            using var scope = _scopeFactory.CreateScope();

            var target = await FindServerAsync(scope, machine);
            if (target == null) return $"no model server '{machine}'. See models_serving_targets.";

            var picker = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Catalog>();
            var result = await picker.ForTargetAsync(target.Id, search);
            if (result == null) return $"no model server '{machine}'.";

            var sb = new StringBuilder();
            sb.AppendLine($"{target.Alias} ({target.DisplayName ?? target.Alias}) - {target.Kind}");
            sb.AppendLine(result.HeldError != null
                ? $"⚠️ the box's cache could not be read: {result.HeldError}"
                : $"the box can load {result.Presets.Count} preset(s) and holds {result.HeldCount} checkpoint(s)");

            if (result.Presets.Count > 0)
            {
                sb.AppendLine("PRESETS (what this model server can LOAD):");
                foreach (var p in result.Presets)
                {
                    var entry = p.ModelId.HasValue ? $" [{p.ModelId}] {p.ModelName}" : $" {p.ModelName}";
                    var size = p.SizeGb.HasValue ? $" | {p.SizeGb:0.#}GB" : "";
                    sb.AppendLine($"  {p.Name,-22} {p.Badge,-8}{entry} | {p.Quant ?? "?"}{size}" +
                                  (p.Running ? " | running" : "") +
                                  (p.Stageable ? "" : " | no loader (its serve script stages)"));
                }
            }

            sb.AppendLine("CATALOG:");
            foreach (var e in result.Entries)
            {
                var size = e.SizeGb.HasValue ? $" | {e.SizeGb:0.#}GB" : "";
                var loc = e.Location != null ? $" | {e.Location}" : "";
                sb.AppendLine($"  [{e.ModelId}] {e.Badge,-8} {e.Name} | {e.Quant ?? "?"}{size}{loc}");
            }
            return sb.ToString().TrimEnd();
        }

        [McpServerTool(Name = "models_cancel")]
        [Description("Cancel a swap job. The box may still be finishing its own load - the note says so; " +
                     "models_serve action='stop' ends it.")]
        public async Task<string> ModelsCancelAsync(
            [Description("Job id, from models_serve.")]
            int id)
        {
            using var scope = _scopeFactory.CreateScope();
            var runner = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Runner>();
            var (ok, message) = await runner.CancelAsync(id);
            return ok ? message : $"not cancelled: {message}";
        }

        // ------------------------------------------------------------------
        // PROFILES: a saved choice of model servers that run together, and which alias reaches
        // which server. Exactly one is active. (Not a preset - that is a model setup.)
        // ------------------------------------------------------------------

        private static async Task<Model_Models_ServingProfile?> FindProfileAsync(IServiceScope scope, string? profile)
        {
            var all = await scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>().GetAllAsync();
            var asked = (profile ?? "").Trim();
            return int.TryParse(asked, out var id)
                ? all.FirstOrDefault(p => p.Id == id)
                : all.FirstOrDefault(p => p.Name.Equals(asked, StringComparison.OrdinalIgnoreCase));
        }

        [McpServerTool(Name = "models_serving_profiles")]
        [Description("The serving PROFILES: each is a saved choice of model servers that run together, plus " +
                     "which alias reaches which server. Exactly one is active, and every alias (the contract, " +
                     "an applied report, a poke) resolves through it. A server always answers to its own " +
                     "alias; an extra alias may be the own alias of a server that is not in the profile " +
                     "(in a four-machine profile, box-ab and box-cd can both reach box-abcd). " +
                     "Change one with models_set_serving_profile; switch with models_activate_serving_profile.")]
        public async Task<string> ModelsServingProfilesAsync()
        {
            using var scope = _scopeFactory.CreateScope();
            var profiles = await scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>().GetAllAsync();
            if (profiles.Count == 0) return "No profiles yet. One named 'Default' is made when the server starts.";
            var byId = (await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>().GetAllAsync())
                .ToDictionary(t => t.Id);

            var sb = new StringBuilder();
            foreach (var p in profiles)
            {
                sb.AppendLine($"[{p.Id}] {p.Name}{(p.IsActive ? " (ACTIVE)" : "")}" +
                              (string.IsNullOrWhiteSpace(p.Description) ? "" : $" - {p.Description}"));
                if (p.Members.Count == 0) sb.AppendLine("  (no model servers)");
                foreach (var m in p.Members)
                {
                    if (!byId.TryGetValue(m.TargetId, out var t)) continue;
                    var extra = m.Aliases.Where(a => !a.Equals(t.Alias, StringComparison.OrdinalIgnoreCase)).ToList();
                    sb.AppendLine($"  {t.Alias} ({t.DisplayName ?? t.Alias})" + (extra.Count > 0 ? $" | also reached as {string.Join(", ", extra)}" : ""));
                }
            }
            return sb.ToString().TrimEnd();
        }

        [McpServerTool(Name = "models_set_serving_profile")]
        [Description("Add or change a serving profile. Omit id to create. membersJson REPLACES the member " +
                     "list: [{\"server\":\"box-abcd\",\"aliases\":[\"box-ab\",\"box-cd\"]},{\"server\":\"spark-e\"}] - " +
                     "server is a model server's alias or id; aliases are EXTRA aliases that reach it (its own " +
                     "alias always does). Refused when, within the profile, an alias would reach two servers or " +
                     "a machine (head or worker) would be in two servers. Saving does not load or stop " +
                     "anything: models_activate_serving_profile switches. The active profile cannot drop a " +
                     "server that is serving.")]
        public async Task<string> ModelsSetServingProfileAsync(
            [Description("Existing profile id to change. Omit to create.")]
            int? id = null,
            [Description("The profile's name, e.g. 'Two pairs' or 'Cluster of four'.")]
            string? name = null,
            [Description("One line on what it is for.")]
            string? description = null,
            [Description("The members as JSON; replaces the list. See the tool description.")]
            string? membersJson = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var profiles = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>();

            Model_Models_ServingProfile profile;
            if (id.HasValue)
            {
                var existing = await profiles.GetAsync(id.Value);
                if (existing == null) return $"no profile with id {id}.";
                profile = existing;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(name)) return "name is required to create a profile.";
                profile = new Model_Models_ServingProfile();
            }
            if (!string.IsNullOrWhiteSpace(name)) profile.Name = name!;
            if (description != null) profile.Description = description;

            if (membersJson != null)
            {
                var members = new List<Model_Models_ServingProfile.Member>();
                try
                {
                    using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(membersJson) ? "[]" : membersJson);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) return "membersJson must be a JSON array.";
                    foreach (var m in doc.RootElement.EnumerateArray())
                    {
                        var server = m.ValueKind == JsonValueKind.String ? m.GetString()
                            : m.ValueKind == JsonValueKind.Object && m.TryGetProperty("server", out var s)
                                ? (s.ValueKind == JsonValueKind.Number ? s.GetRawText() : s.GetString())
                            : null;
                        var targets = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();
                        var target = int.TryParse(server, out var tid) ? await targets.GetByIdAsync(tid) : await targets.GetByAliasAsync(server ?? "");
                        if (target == null) return $"no model server '{server}'. See models_serving_targets.";
                        var aliases = new List<string>();
                        if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("aliases", out var a) && a.ValueKind == JsonValueKind.Array)
                            aliases = a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
                        members.Add(new Model_Models_ServingProfile.Member { TargetId = target.Id, Aliases = aliases });
                    }
                }
                catch (JsonException) { return "membersJson is not valid JSON."; }
                profile.Members = members;
            }

            var (saved, error, _) = await profiles.SaveAsync(profile);
            if (saved == null) return error ?? "the profile was not saved.";
            if (saved.IsActive)
            {
                var poke = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Poke>();
                foreach (var m in saved.Members) _ = poke.PokeForTargetIfChangedAsync(m.TargetId, "profile");
            }
            return $"{(id.HasValue ? "Updated" : "Created")} profile #{saved.Id}: {saved.Name} ({saved.Members.Count} model server(s))" +
                   (saved.IsActive ? ", the active one." : ". Switch to it with models_activate_serving_profile.");
        }

        [McpServerTool(Name = "models_activate_serving_profile")]
        [Description("Switch the active serving profile. A DRY RUN by default: it prints the plan - which " +
                     "model servers stop and what each serves now, which start and with which preset (each " +
                     "arriving server's last good one; none = left idle), which machines are touched - and " +
                     "changes nothing. apply=true does it as one job: stop what leaves, mark the profile " +
                     "active, load what arrives, poke every integration. ⚠️ Stopping a server ends every " +
                     "request on it, including a live session: show the plan and get a yes to what it ends " +
                     "before apply=true. Follow it with models_job activation=<id>.")]
        public async Task<string> ModelsActivateServingProfileAsync(
            [Description("Profile name or id, from models_serving_profiles.")]
            string profile,
            [Description("true = do it. Default false: print the plan only.")]
            JsonElement? apply = null,
            [Description("Who asked. Free text.")]
            string? requestedBy = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var found = await FindProfileAsync(scope, profile);
            if (found == null) return $"no profile '{profile}'. See models_serving_profiles.";

            var plan = await scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>().PlanAsync(found.Id);
            if (plan == null) return $"no profile '{profile}'.";

            var sb = new StringBuilder();
            sb.AppendLine($"Plan for '{plan.ProfileName}'{(found.IsActive ? " (already active - nothing to do)" : "")}:");
            foreach (var s in plan.Stopping)
                sb.AppendLine($"  STOP   {s.Alias} ({s.DisplayName ?? s.Alias}) - serving {s.Serving ?? "?"}" + (s.Preset != null ? $" (preset {s.Preset})" : ""));
            foreach (var s in plan.Starting)
                sb.AppendLine($"  START  {s.Alias} ({s.DisplayName ?? s.Alias}) - " + (s.Preset != null ? $"preset {s.Preset}" : "left idle"));
            foreach (var s in plan.Unchanged)
                sb.AppendLine($"  KEEP   {s.Alias}");
            if (plan.Machines.Count > 0) sb.AppendLine($"  machines touched: {string.Join(", ", plan.Machines)}");
            foreach (var w in plan.Warnings) sb.AppendLine($"  ⚠️ {w}");

            if (!(AsBool(apply) ?? false))
            {
                if (!found.IsActive) sb.AppendLine("Dry run - nothing changed. apply=true to do it.");
                return sb.ToString().TrimEnd();
            }

            var activator = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Activator>();
            var (job, error, _) = await activator.ActivateAsync(found.Id, requestedBy ?? "mcp");
            if (job == null) return $"not activated: {error}";
            sb.AppendLine($"Activation #{job.Id} started. Ask models_job activation={job.Id} for its phase.");
            return sb.ToString().TrimEnd();
        }

        [McpServerTool(Name = "models_delete_serving_profile")]
        [Description("Delete a serving profile. The active one cannot be deleted - activate another first. " +
                     "It removes only the saved choice; no model server is stopped or deleted.")]
        public async Task<string> ModelsDeleteServingProfileAsync(
            [Description("Profile name or id, from models_serving_profiles.")]
            string profile)
        {
            using var scope = _scopeFactory.CreateScope();
            var found = await FindProfileAsync(scope, profile);
            if (found == null) return $"no profile '{profile}'. See models_serving_profiles.";
            var (ok, error, _) = await scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>().DeleteAsync(found.Id);
            return ok ? $"Deleted profile #{found.Id}: {found.Name}." : error ?? "the profile was not deleted.";
        }

        // ------------------------------------------------------------------
        // The TRUE-UP PUSH: the contract an integration reads, the integrations that can be
        // poked, and the poke itself. The server never edits an app's files.
        // ------------------------------------------------------------------

        [McpServerTool(Name = "models_contract")]
        [Description("The serving contract for one alias: the JSON an integration's true-up reads - " +
                     "alias (the one asked for), server (the model server's own alias), servedId (the id " +
                     "the engine answers with), sharedWith (the other aliases reaching the same server: " +
                     "their slots are one pool), profile (the active profile), baseUrl, model, quant, " +
                     "contextTokens, maxTokens, slots, vision, reasoning, censored, phase, and a " +
                     "contractVersion fingerprint of the capability block. An alias the active profile " +
                     "does not map has no contract. GET api/serving/<alias> returns the same object to the " +
                     "Integration key (the read-only key integrations hold) or the local key.")]
        public async Task<string> ModelsContractAsync(
            [Description("An alias of the active profile (e.g. 'box-ab'), or a model server id.")]
            string machine)
        {
            using var scope = _scopeFactory.CreateScope();
            var (contract, error) = await scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Contract>().ForAliasAsync(machine);
            if (contract == null) return $"{error} See models_serving_profiles.";
            return JsonSerializer.Serialize(contract, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
        }

        [McpServerTool(Name = "models_integrations")]
        [Description("The INTEGRATIONS - apps that bind to serving aliases and are poked when the contract " +
                     "changes: name, type, the machine each runs on, the aliases it binds to, how it is " +
                     "poked (webhook / pull-only), its last result, when it was last seen, and per " +
                     "alias whether it is trued up, pending, unknown (never reported) or not in profile " +
                     "(the active profile does not map that alias). types=true lists the app types with " +
                     "what to install for each. Add or change one with models_set_integration; poke with models_poke.")]
        public async Task<string> ModelsIntegrationsAsync(
            [Description("true = list the integration types (id, category, default delivery, setup) instead.")]
            JsonElement? types = null)
        {
            if (AsBool(types) ?? false)
            {
                var catalog = new StringBuilder();
                foreach (var t in Service_Models_Serving_IntegrationTypes.All)
                {
                    catalog.AppendLine($"{t.Id} - {t.Name} ({t.Category}) | default delivery {t.DefaultPoke}" +
                                       (t.Uses.Count > 0 ? $" | applies {string.Join(", ", t.Uses)}" : ""));
                    if (!string.IsNullOrWhiteSpace(t.Setup)) catalog.AppendLine($"  {t.Setup}");
                }
                return catalog.ToString().TrimEnd();
            }

            using var scope = _scopeFactory.CreateScope();
            var integrations = (await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingIntegrations>().GetAllAsync()).ToList();
            if (integrations.Count == 0)
                return "No integrations registered. Add one with models_set_integration; a pull-only one (poke type 'none') is listed but never poked.";

            // The live contract version per alias of the active profile, so an app's own report
            // reads as trued up / pending. One that never reported is unknown - not guessed.
            var versions = await scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Contract>().VersionsAsync();
            var machineNames = await MachineNamesAsync(scope);

            var sb = new StringBuilder();
            foreach (var c in integrations)
            {
                var aliases = Service_Database_Manager_Models_ServingIntegrations.AliasesOf(c);
                var aliasText = aliases.Count == 0 ? "all aliases" : string.Join(", ", aliases);
                var applied = Service_Database_Manager_Models_ServingIntegrations.AppliedOf(c);
                var states = new List<string>();
                foreach (var alias in aliases.Count > 0 ? aliases : versions.Keys.ToList())
                {
                    var info = applied.FirstOrDefault(kv => kv.Key.Equals(alias, StringComparison.OrdinalIgnoreCase)).Value;
                    var state = !versions.TryGetValue(alias, out var v) ? "not in profile"
                              : string.IsNullOrEmpty(info?.Version) ? "unknown"
                              : v == info!.Version ? "trued up" : "pending";
                    states.Add($"{alias} {state}" + (info?.At != null ? $" @ {info!.At:u}" : ""));
                }
                var on = c.MachineId.HasValue && machineNames.TryGetValue(c.MachineId.Value, out var mn) ? $" on {mn}" : "";
                sb.AppendLine($"[{c.Id}] {c.Name} ({c.AppType}{on}) | {aliasText} | poke {PokeTypeOf(c.PokeJson)}" +
                              (c.Enabled ? "" : " | disabled") +
                              $" | {c.LastResult ?? "never poked"}" +
                              (c.LastPokedAt.HasValue ? $" @ {c.LastPokedAt:u}" : "") +
                              (c.LastSeenAt.HasValue ? $" | seen {c.LastSeenAt:u}" : "") +
                              (states.Count > 0 ? $" | {string.Join(", ", states)}" : ""));
            }
            return sb.ToString().TrimEnd();
        }

        [McpServerTool(Name = "models_set_integration")]
        [Description("Add or change an integration - an app that binds to serving aliases and is poked when " +
                     "the contract changes. Omit id to create. appType is an id from the type catalog " +
                     "(models_integrations types=true): opencode, openclaw, open-webui, clankershift-clanker " +
                     "or custom. machine is the Lab machine it runs on. aliases is a comma-separated list " +
                     "of the aliases it binds to (empty = every alias of the active profile). " +
                     "pokeJson is how to poke it: {\"type\":\"webhook\",\"url\":\"http://host:port/true-up\"} " +
                     "(the host must be on the server's allow-list; the push carries 'Authorization: Bearer <the " +
                     "Integration key>' so the app can check it), or {\"type\":\"none\"} for pull-only (it reads " +
                     "the contract itself on a timer; the push skips it). There is no ssh delivery. A pokeJson that " +
                     "sets 'command', 'script' or 'keyPath' is refused. The name is what the app reports itself as to /applied.")]
        public async Task<string> ModelsSetIntegrationAsync(
            [Description("Existing integration id to change. Omit to create.")]
            int? id = null,
            [Description("Its name, e.g. 'Laptop - OpenCode'. The app reports under this name.")]
            string? name = null,
            [Description("opencode | openclaw | open-webui | clankershift-clanker | custom.")]
            string? appType = null,
            [Description("The Lab machine it runs on, name full or partial. An empty string clears it.")]
            string? machine = null,
            [Description("Comma-separated aliases it binds to; empty = every alias of the active profile.")]
            string? aliases = null,
            [Description("How to poke it, as JSON. See the tool description.")]
            string? pokeJson = null,
            [Description("false lists it but never pokes it.")]
            JsonElement? enabled = null)
        {
            using var scope = _scopeFactory.CreateScope();
            var mgr = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingIntegrations>();

            Model_Models_ServingIntegration integration;
            if (id.HasValue)
            {
                var existing = await mgr.GetByIdAsync(id.Value);
                if (existing == null) return $"no integration with id {id}.";
                integration = existing;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(name)) return "name is required to create an integration.";
                integration = new Model_Models_ServingIntegration { Name = name! };
            }

            if (!string.IsNullOrWhiteSpace(name)) integration.Name = name!;
            if (enabled.HasValue) integration.Enabled = enabled.Value.ValueKind == JsonValueKind.True;

            if (!string.IsNullOrWhiteSpace(appType))
            {
                var type = Service_Models_Serving_IntegrationTypes.Find(appType);
                if (type == null)
                    return $"appType must be one of: {string.Join(", ", Service_Models_Serving_IntegrationTypes.All.Select(t => t.Id))}.";
                integration.AppType = type.Id;
            }

            if (machine != null)
            {
                if (machine.Trim().Length == 0) integration.MachineId = null;
                else
                {
                    var match = (await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Lab_Machines>().GetAllMachinesAsync())
                        .FirstOrDefault(m => m.Name.Contains(machine, StringComparison.OrdinalIgnoreCase));
                    if (match == null) return $"no Lab machine matches '{machine}'.";
                    integration.MachineId = match.Id;
                }
            }

            if (aliases != null)
            {
                var wanted = aliases.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                if (wanted.Count > 0)
                {
                    var known = await scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>().KnownAliasesAsync();
                    var unknown = wanted.Where(a => !known.Contains(a)).ToList();
                    if (unknown.Count > 0) return $"no model server or profile alias named: {string.Join(", ", unknown)}. See models_serving_profiles.";
                }
                integration.AliasesJson = wanted.Count == 0 ? null : JsonSerializer.Serialize(wanted);
            }

            if (pokeJson != null)
            {
                var problem = Service_Models_Serving_Guard.PokeProblem(pokeJson, ServingPolicy.FromEnvironment());
                if (problem != null) return problem;
                integration.PokeJson = pokeJson;
            }

            if (id.HasValue)
            {
                if (!await mgr.UpdateAsync(integration)) return $"integration #{id} was not updated.";
                return $"Updated integration #{integration.Id}: {integration.Name}.";
            }
            integration.Id = await mgr.CreateAsync(integration);
            return $"Created integration #{integration.Id}: {integration.Name} ({integration.AppType}).";
        }

        [McpServerTool(Name = "models_delete_integration")]
        [Description("Delete an integration from the true-up push registry. It only removes the registry " +
                     "row; the app's own config is untouched.")]
        public async Task<string> ModelsDeleteIntegrationAsync([Description("Integration id.")] int id)
        {
            using var scope = _scopeFactory.CreateScope();
            var mgr = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingIntegrations>();
            return await mgr.DeleteAsync(id) ? $"Deleted integration #{id}." : $"No integration #{id}.";
        }

        [McpServerTool(Name = "models_poke")]
        [Description("Poke registered integrations to run their own true-up now. Pass integration= for one, " +
                     "target= for those bound to an alias or model server, or all=true for every enabled one. " +
                     "Best-effort: one that is off is skipped, a failed push is reported once and " +
                     "never retried in a loop; pull-only integrations are skipped.")]
        public async Task<string> ModelsPokeAsync(
            [Description("Integration id, from models_integrations.")]
            int? integration = null,
            [Description("An alias (e.g. 'box-ab') or a model server id.")]
            string? target = null,
            [Description("true = every enabled integration.")]
            JsonElement? all = null)
        {
            using var scope = _scopeFactory.CreateScope();
            int? targetId = null;
            if (!string.IsNullOrWhiteSpace(target))
            {
                var t = await FindServerAsync(scope, target);
                if (t == null) return $"no model server or alias '{target}'. See models_serving_targets.";
                targetId = t.Id;
            }
            var everyone = AsBool(all) ?? false;
            if (integration == null && targetId == null && !everyone) return "Pass integration=, target= or all=true.";

            var poke = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Poke>();
            var results = await poke.PokeAsync(targetId, integration, everyone);
            if (results.Count == 0) return "No enabled integrations matched; nothing was poked.";
            var sb = new StringBuilder();
            foreach (var r in results)
                sb.AppendLine($"{r.Name}: {r.Message}{(r.Ok ? "" : " ⚠️")}");
            return sb.ToString().TrimEnd();
        }

        private static string PokeTypeOf(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return "none";
            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("type", out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString() ?? "none" : "none";
            }
            catch (JsonException) { return "none"; }
        }

    }
}
