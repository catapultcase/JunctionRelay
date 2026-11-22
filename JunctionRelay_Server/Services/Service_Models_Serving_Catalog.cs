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

using System.Text.Json;
using JunctionRelayServer.Models;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — the SERVING PICKER: one model server's presets joined to the
    // catalog, with a presence badge for each.
    //
    //   served   the row carrying this server's alias (the box answers with it), or the preset
    //            whose container is running
    //   staged   the weights are in the box's own checkpoint cache (swap.sh held)
    //   archive  in a storage location, not on the box - a stage has to transfer first
    //   absent   neither
    //
    // The MCP tool and the page's REST endpoint both call this, so an agent and the page see
    // one answer. The box is the truth: presets and the cache are read from it, never guessed.
    public class Service_Models_Serving_Catalog
    {
        private readonly Service_Database_Manager_Models_ServingTargets _targets;
        private readonly Service_Database_Manager_Models_Catalog _catalog;
        private readonly Service_Database_Manager_Models_Serving _serving;
        private readonly Service_Database_Manager_Models_Storage _storage;
        private readonly Service_Models_Serving_Runner _runner;

        public Service_Models_Serving_Catalog(
            Service_Database_Manager_Models_ServingTargets targets,
            Service_Database_Manager_Models_Catalog catalog,
            Service_Database_Manager_Models_Serving serving,
            Service_Database_Manager_Models_Storage storage,
            Service_Models_Serving_Runner runner)
        {
            _targets = targets;
            _catalog = catalog;
            _serving = serving;
            _storage = storage;
            _runner = runner;
        }

        public sealed class PresetRow
        {
            public string Name { get; set; } = "";
            public string? Catalog { get; set; }
            public string? Quant { get; set; }
            public string? Container { get; set; }
            public bool Running { get; set; }
            public bool Stageable { get; set; }
            public int? ModelId { get; set; }
            public string? ModelName { get; set; }
            public double? SizeGb { get; set; }
            public string Badge { get; set; } = "absent";
        }

        public sealed class CatalogRow
        {
            public int ModelId { get; set; }
            public string Name { get; set; } = "";
            public string? Quant { get; set; }
            public double? SizeGb { get; set; }
            public string Badge { get; set; } = "absent";
            public string? Location { get; set; }
        }

        public sealed class HeldRow
        {
            public string Repo { get; set; } = "";
            public string Rev { get; set; } = "";
            public string Size { get; set; } = "";
            public string? ModelName { get; set; }
            public string? Quant { get; set; }
            // The presets that can load this checkpoint (a checkpoint may have none).
            public List<string> Presets { get; set; } = new();
        }

        public sealed class Result
        {
            public Model_Models_ServingTarget Target { get; set; } = new();
            public int HeldCount { get; set; }
            public string? HeldError { get; set; }
            public List<HeldRow> Held { get; set; } = new();
            public List<PresetRow> Presets { get; set; } = new();
            public List<CatalogRow> Entries { get; set; } = new();
        }

        // A preset's size is its QUANT's size, not the catalog entry's total across quants.
        private static double? QuantSize(string? quantsJson, string? quant)
        {
            if (string.IsNullOrWhiteSpace(quantsJson) || string.IsNullOrWhiteSpace(quant)) return null;
            try
            {
                using var doc = JsonDocument.Parse(quantsJson);
                foreach (var q in doc.RootElement.EnumerateArray())
                {
                    var name = q.TryGetProperty("quant", out var n) ? n.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (name.Equals(quant, StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith(quant, StringComparison.OrdinalIgnoreCase) ||
                        quant.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                        return q.TryGetProperty("sizeGb", out var s) && s.ValueKind == JsonValueKind.Number
                            ? s.GetDouble() : null;
                }
            }
            catch (JsonException) { }
            return null;
        }

        // The repo name carries the quant ('…-EXL3-4bpw-TensorFold'); the preset's quant may add a
        // publisher ('EXL3-4bpw-Mia'), so try the full name and then its stem.
        private static bool QuantInRepo(string? quant, string repo)
        {
            if (string.IsNullOrWhiteSpace(quant)) return true;
            var r = repo.ToLowerInvariant();
            var q = quant.ToLowerInvariant();
            if (r.Contains(q)) return true;
            var dash = q.LastIndexOf('-');
            return dash > 0 && r.Contains(q[..dash]);
        }

        public async Task<Result?> ForTargetAsync(int targetId, string? search = null)
        {
            var target = await _targets.GetByIdAsync(targetId);
            if (target == null) return null;

            // What the box holds, from its own cache. A llama-swap or static box has no
            // checkpoint cache to ask about, so the badges fall back to served / archive.
            var held = new List<(string Repo, string Rev, string Size)>();
            string? heldError = null;
            var presets = new List<PresetRow>();
            if (Model_Models_ServingTarget.IsBoxDriven(target.Kind))
            {
                (held, heldError) = await _runner.HeldAsync(targetId);
                var (boxPresets, presetError) = await _runner.PresetsAsync(targetId);
                presets = boxPresets.Select(p => new PresetRow
                {
                    Name = p.Name,
                    Catalog = p.Catalog,
                    Quant = p.Quant,
                    Container = p.Container,
                    Running = p.Running,
                    Stageable = p.Stageable
                }).ToList();
                if (presetError != null && heldError == null) heldError = presetError;
            }
            var heldRepos = new HashSet<string>(held.Select(h => h.Repo), StringComparer.OrdinalIgnoreCase);

            var entries = (await _catalog.GetAllAsync()).Where(e => e.Status == "active").ToList();
            var byHfId = entries
                .Where(e => !string.IsNullOrWhiteSpace(e.HfId))
                .GroupBy(e => e.HfId!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var folders = (await _storage.GetFoldersAsync()).ToList();
            var locations = (await _storage.GetLocationsAsync()).ToList();
            var locationOrder = locations.Select((l, i) => (l.Id, i)).ToDictionary(x => x.Id, x => x.i);
            var locationNames = locations.ToDictionary(l => l.Id, l => l.Name);
            var locationByModel = folders
                .Where(f => f.ModelId.HasValue && locationNames.ContainsKey(f.LocationId))
                .GroupBy(f => f.ModelId!.Value)
                .ToDictionary(g => g.Key, g => string.Join(" · ", g
                    .GroupBy(f => f.LocationId)
                    .OrderBy(l => locationOrder[l.Key])
                    .Select(l => $"{locationNames[l.Key]} {l.Sum(f => f.SizeBytes) / 1e9:0.#} GB")));
            // A catalog entry is a CHECKPOINT; the box's cache holds QUANT repos (nvidia/..., Mia-AiLab/...).
            // The folder's sourceRepo is what the held list can be matched against, so an entry counts as
            // staged when the box holds any of its folders' repos - not only its own HfId.
            var reposByModel = folders
                .Where(f => f.ModelId.HasValue && !string.IsNullOrWhiteSpace(f.SourceRepo))
                .GroupBy(f => f.ModelId!.Value)
                .ToDictionary(g => g.Key, g => g.Select(f => f.SourceRepo!).ToHashSet(StringComparer.OrdinalIgnoreCase));

            // A derived repo can carry a suffix the folder never recorded (the ablit build: its
            // private weights repo is not a catalog folder). When a held repo starts with the
            // entry's HF id + "-", it is that model's build, so the badge can see it.
            foreach (var e in entries)
            {
                if (string.IsNullOrWhiteSpace(e.HfId)) continue;
                var prefix = e.HfId + "-";
                foreach (var h in held)
                {
                    if (!h.Repo.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    heldRepos.Add(h.Repo);
                    if (!reposByModel.TryGetValue(e.Id, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        reposByModel[e.Id] = set;
                    }
                    set.Add(h.Repo);
                }
            }

            // ⛔ "served" is the row carrying THIS server's alias, not any active row: a machine
            // holds retired rows too, and marking those served would name a model the box is not
            // answering with.
            var servedIds = (await _serving.GetAllAsync())
                .Where(r => r.MachineId == target.MachineId && r.Status == "active" &&
                            string.Equals(r.Alias, target.Alias, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.ModelId).ToHashSet();

            string BadgeOf(Model_Models_CatalogEntry? entry)
            {
                if (entry == null) return "absent";
                if (servedIds.Contains(entry.Id)) return "served";
                if (!string.IsNullOrWhiteSpace(entry.HfId) && heldRepos.Contains(entry.HfId!)) return "staged";
                if (reposByModel.TryGetValue(entry.Id, out var repos) && repos.Overlaps(heldRepos)) return "staged";
                if (locationByModel.ContainsKey(entry.Id)) return "archive";
                return "absent";
            }

            foreach (var p in presets)
            {
                Model_Models_CatalogEntry? entry = null;
                if (!string.IsNullOrWhiteSpace(p.Catalog)) byHfId.TryGetValue(p.Catalog!, out entry);
                p.ModelId = entry?.Id;
                p.ModelName = entry?.Name ?? p.Catalog;
                p.SizeGb = entry?.SizeGb;
                // A preset is one quant: show that quant's size, not the entry's total across quants.
                var quantSize = QuantSize(entry?.QuantsJson, p.Quant);
                if (quantSize.HasValue) p.SizeGb = quantSize.Value;
                // The box's own container is the strongest statement: this is what is loaded.
                p.Badge = p.Running ? "served" : BadgeOf(entry);
            }

            // The SSD list: every checkpoint the box holds, with the presets that can load it.
            // A checkpoint can have none (a drafter, base weights, a voice model), and one preset
            // can match through the entry's HfId or any of its folders' source repos.
            var heldRows = held.Select(h => new HeldRow { Repo = h.Repo, Rev = h.Rev, Size = h.Size }).ToList();
            foreach (var p in presets)
            {
                if (p.ModelId == null) continue;
                var repos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var entry = entries.FirstOrDefault(e => e.Id == p.ModelId.Value);
                if (entry != null && !string.IsNullOrWhiteSpace(entry.HfId)) repos.Add(entry.HfId!);
                if (reposByModel.TryGetValue(p.ModelId.Value, out var extra)) repos.UnionWith(extra);
                foreach (var hr in heldRows)
                {
                    if (!repos.Contains(hr.Repo)) continue;
                    // One entry can hold several quants on the box; only the preset's own quant is
                    // its checkpoint (DeepSeek's base FP8 and its EXL3 build are two held repos).
                    if (!QuantInRepo(p.Quant, hr.Repo)) continue;
                    if (hr.Presets.Count == 0)
                    {
                        hr.ModelName = p.ModelName;
                        hr.Quant = p.Quant;
                        if (p.SizeGb.HasValue) hr.Size = $"{p.SizeGb.Value:0.#} GB";
                    }
                    hr.Presets.Add(p.Name);
                }
            }

            var rows = entries.Select(e => new CatalogRow
            {
                ModelId = e.Id,
                Name = e.Name,
                Quant = e.Quant,
                SizeGb = e.SizeGb,
                Badge = BadgeOf(e),
                Location = locationByModel.TryGetValue(e.Id, out var where) ? where : null
            }).ToList();

            if (!string.IsNullOrWhiteSpace(search))
            {
                var s = search!.Trim();
                bool Hit(string? v) => v != null && v.Contains(s, StringComparison.OrdinalIgnoreCase);
                presets = presets.Where(p => Hit(p.Name) || Hit(p.ModelName) || Hit(p.Catalog) || Hit(p.Quant)).ToList();
                rows = rows.Where(r => Hit(r.Name) || Hit(r.Quant)).ToList();
            }

            return new Result
            {
                Target = target,
                HeldCount = held.Count,
                HeldError = heldError,
                Held = heldRows,
                Presets = presets,
                Entries = rows
            };
        }
    }
}
