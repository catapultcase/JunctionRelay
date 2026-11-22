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
    // Models module (MODELS) — the storage refresh, and with it the ONLY way the catalog fills.
    //
    // For each location's top-level folders:
    //   1. MEASURE the folder (sum of its files, symlinks skipped).
    //   2. SOURCE: which Hugging Face repo it came from - typed in JR (kept), else detected:
    //      a one-line .hf-repo file, a clone's origin in .git/config, or an HF cache folder
    //      name (models--owner--repo).
    //   3. MODEL: the HF API resolves the source to the model it holds (Service_Models_HfResolver):
    //      a quant leads up to its model, a fine-tune is its own. Cached until the source changes.
    //   4. CATALOG: the entry with that HF id holds the folder; none -> one is CREATED (name
    //      from the HF id, params and release date from HF). A folder with no source falls
    //      back to name matching against existing entries, and a hand assignment always wins.
    //   5. FILL: a blank params, release, architecture, context or category field is
    //      filled from Hugging Face; a field with a value is never overwritten.
    // Then every benchmark, serving row, score and verdict is re-linked by HF id.
    //   6. PRUNE: after a full refresh that read every location, an entry with no folder left
    //      anywhere is deleted - its weights are gone. Benchmarks survive (they keep the HF id
    //      and re-attach if the model comes back). An entry an active serving row points at is
    //      kept and reported instead: deleting it would take the row off the serving map.
    // The web UI's Refresh and models_refresh_storage both run this.
    public class Service_Models_StorageScan
    {
        private readonly Service_Database_Manager_Models_Storage _storage;
        private readonly Service_Database_Manager_Models_Catalog _catalog;
        private readonly Service_Models_HfResolver _hf;
        private readonly Service_Database_Manager_Models_Serving _serving;

        public Service_Models_StorageScan(Service_Database_Manager_Models_Storage storage,
                                          Service_Database_Manager_Models_Catalog catalog,
                                          Service_Models_HfResolver hf,
                                          Service_Database_Manager_Models_Serving serving)
        {
            _storage = storage;
            _catalog = catalog;
            _hf = hf;
            _serving = serving;
        }

        // Below this a folder holds notes, not a model (the smallest real model here is ~0.3 GB).
        private const long MinModelBytes = 10L * 1024 * 1024;

        public record LocationResult(int LocationId, string Name, int Folders, long SizeBytes, int Unmatched,
                                     int NoSource, int Created, string? Error);

        // What the last RefreshAsync on this (scoped) instance pruned or kept, one line each.
        public List<string> Pruned { get; } = new();

        // Refresh every location, or one.
        public async Task<List<LocationResult>> RefreshAsync(int? locationId = null)
        {
            var locations = (await _storage.GetLocationsAsync())
                .Where(l => locationId == null || l.Id == locationId).ToList();
            var previous = (await _storage.GetFoldersAsync()).ToList();
            var resolved = new Dictionary<string, Service_Models_HfResolver.Resolution>(StringComparer.OrdinalIgnoreCase);
            var results = new List<LocationResult>();

            foreach (var loc in locations)
            {
                var now = DateTime.UtcNow;
                // ⚠️ A path that is not there is reported, never read as empty: an
                // unmounted share would otherwise wipe every folder it holds.
                if (!Directory.Exists(loc.Path))
                {
                    var error = $"Path not found: {loc.Path}. Mount it into the server (read-only is enough).";
                    await _storage.MarkScanFailedAsync(loc.Id, error, now);
                    results.Add(new LocationResult(loc.Id, loc.Name, 0, 0, 0, 0, 0, error));
                    continue;
                }

                var prior = previous.Where(p => p.LocationId == loc.Id)
                                    .GroupBy(p => p.Folder, StringComparer.Ordinal)
                                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                List<Model_Models_StorageFolder> folders;
                try
                {
                    folders = await Task.Run(() => new DirectoryInfo(loc.Path)
                        .EnumerateDirectories()
                        .Where(d => !d.Name.StartsWith('.'))
                        .Select(d =>
                        {
                            prior.TryGetValue(d.Name, out var p);
                            var f = new Model_Models_StorageFolder
                            {
                                Folder = d.Name,
                                SizeBytes = SizeOf(d),
                                SourceRepo = p?.SourceRepo ?? DetectSource(d),
                                SupersededBy = p?.SupersededBy,
                                Assigned = p?.Assigned ?? false,
                                ModelId = p?.Assigned == true ? p.ModelId : null,
                            };
                            // The last good resolution, kept in case Hugging Face cannot be
                            // reached this time; every refresh asks again.
                            if (p != null && p.SourceRepo != null && f.SourceRepo == p.SourceRepo && p.HfId != null)
                            {
                                f.HfId = p.HfId;
                                f.HfResolvedAt = p.HfResolvedAt;
                            }
                            return f;
                        })
                        // ⚠️ A folder with no weights in it is not a copy of anything: moving a
                        // model to another tier can leave its README behind, and counting that
                        // stub put the model in two tiers at 0 GB.
                        .Where(f => f.SizeBytes >= MinModelBytes)
                        .ToList());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var error = $"Could not read {loc.Path}: {ex.Message}";
                    await _storage.MarkScanFailedAsync(loc.Id, error, now);
                    results.Add(new LocationResult(loc.Id, loc.Name, 0, 0, 0, 0, 0, error));
                    continue;
                }

                // Every folder with a source is looked up - a pinned one too: its pin decides the
                // model, but the lookup is how a source taken down upstream (404) is noticed and
                // flagged "Upstream removed" (this copy may be the last).
                foreach (var f in folders.Where(f => f.SourceRepo != null))
                {
                    if (!resolved.TryGetValue(f.SourceRepo!, out var r))
                        resolved[f.SourceRepo!] = r = await _hf.ResolveAsync(f.SourceRepo!);
                    f.HfError = r.Error;
                    if (r.HfId != null)
                    {
                        f.HfId = r.HfId;
                        f.HfResolvedAt = now;
                    }
                }

                // QUANTS: detected from each folder's own files, after resolution - the publisher rule
                // needs the model's Hugging Face id (Service_Models_QuantDetect).
                await Task.Run(() =>
                {
                    foreach (var f in folders)
                    {
                        var quants = Service_Models_QuantDetect.Detect(new DirectoryInfo(Path.Combine(loc.Path, f.Folder)), f.SourceRepo, f.HfId);
                        f.QuantsJson = quants.Count > 0
                            ? JsonSerializer.Serialize(quants.Select(q => new { quant = q.Quant, sizeGb = q.SizeGb, mtp = q.Mtp }))
                            : null;
                    }
                });

                // RE-KEY: the resolution rules can move a folder to a new id (a derivative keyed
                // by its clean name instead of its GGUF repo). The entry that held it under the
                // old id takes the new one - its history follows (RelinkAsync re-stamps its
                // rows) - unless another entry already has it.
                var entries = (await _catalog.GetAllAsync()).ToList();
                foreach (var f in folders.Where(f => f.HfId != null && !f.Assigned))
                {
                    if (!prior.TryGetValue(f.Folder, out var was) || was.HfId == null || was.ModelId == null
                        || string.Equals(was.HfId, f.HfId, StringComparison.OrdinalIgnoreCase)) continue;
                    var holder = entries.FirstOrDefault(e => e.Id == was.ModelId && string.Equals(e.HfId, was.HfId, StringComparison.OrdinalIgnoreCase));
                    if (holder == null || entries.Any(e => string.Equals(e.HfId, f.HfId, StringComparison.OrdinalIgnoreCase))) continue;
                    holder.HfId = f.HfId;
                    await _catalog.UpdateAsync(holder);
                }

                var created = await MatchAsync(folders, resolved);
                await _storage.ReplaceFoldersAsync(loc.Id, folders, now);
                results.Add(new LocationResult(loc.Id, loc.Name, folders.Count, folders.Sum(f => f.SizeBytes),
                                               folders.Count(f => f.ModelId == null && !f.Assigned),
                                               folders.Count(f => f.SourceRepo == null), created, null));
            }

            await DeriveQuantsAsync();
            await _catalog.RelinkAsync();
            // ⛔ Only a full refresh that read every location: an unmounted Cold share would
            // otherwise delete every model it holds.
            if (locationId == null && results.Count > 0 && results.All(r => r.Error == null))
                await PruneAsync();
            return results;
        }

        private async Task PruneAsync()
        {
            Pruned.Clear();
            var held = (await _storage.GetFoldersAsync()).Where(f => f.ModelId != null).Select(f => f.ModelId!.Value).ToHashSet();
            var serving = (await _serving.GetAllAsync(activeOnly: true)).Select(s => s.ModelId).ToHashSet();
            foreach (var e in (await _catalog.GetAllAsync()).Where(e => !held.Contains(e.Id)))
            {
                if (serving.Contains(e.Id))
                {
                    Pruned.Add($"KEPT {e.Name} (#{e.Id}): no folder on disk, but an active serving row points at it - retire or delete the row, or restore the weights");
                    continue;
                }
                await _catalog.DeleteAsync(e.Id);
                Pruned.Add($"DELETED {e.Name} (#{e.Id}): no folder on disk");
            }
        }

        // A blank field is filled from Hugging Face; one with a value is never touched.
        private async Task FillBlanksAsync(Model_Models_CatalogEntry e, Service_Models_HfResolver.Resolution? r)
        {
            if (r == null) return;
            var changed = false;
            if (e.ParamsB == null && r.ParamsB != null) { e.ParamsB = r.ParamsB; changed = true; }
            if (e.ReleaseDate == null && r.ReleaseDate != null) { e.ReleaseDate = r.ReleaseDate; changed = true; }
            if (e.Architecture == null && r.Architecture != null) { e.Architecture = r.Architecture; changed = true; }
            if (e.ContextLength == null && r.ContextLength != null) { e.ContextLength = r.ContextLength; changed = true; }
            if (e.Category == null && r.Category != null) { e.Category = r.Category; changed = true; }
            if (changed) await _catalog.UpdateAsync(e);
        }

        // THE CATALOG'S QUANT LIST IS DERIVED, NEVER TYPED: each entry's quants are the union of what its
        // folders hold, every fact detected from the files (Service_Models_QuantDetect) - quant, size, MTP.
        // A copy in another tier counts once (the larger size wins; MTP if any copy has it). An entry with
        // no folder on disk is left as it was.
        private async Task DeriveQuantsAsync()
        {
            var folders = (await _storage.GetFoldersAsync()).Where(f => f.ModelId != null && f.QuantsJson != null).ToList();
            foreach (var entry in await _catalog.GetAllAsync())
            {
                var mine = folders.Where(f => f.ModelId == entry.Id).ToList();
                if (mine.Count == 0) continue;
                var held = mine.SelectMany(f => JsonDocument.Parse(f.QuantsJson!).RootElement.EnumerateArray()
                                   .Select(q => (quant: q.GetProperty("quant").GetString()!,
                                                 size: q.GetProperty("sizeGb").GetDouble(),
                                                 mtp: q.TryGetProperty("mtp", out var m) && m.ValueKind is JsonValueKind.True or JsonValueKind.False
                                                     ? m.GetBoolean() : (bool?)null)))
                               .GroupBy(q => q.quant, StringComparer.OrdinalIgnoreCase)
                               .OrderBy(g => g.Key)
                               .Select(g => new
                               {
                                   quant = g.Key,
                                   sizeGb = g.Max(q => q.size),
                                   mtp = g.Any(q => q.mtp == true) ? true : g.All(q => q.mtp == false) ? false : (bool?)null,
                               });
                var list = held.ToList();
                var json = JsonSerializer.Serialize(list, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
                // The summary and the total are the list's, never typed either.
                var summary = string.Join(" · ", list.Select(q => q.quant));
                var total = Math.Round(list.Sum(q => q.sizeGb), 2);
                if (json == entry.QuantsJson && summary == entry.Quant && total == entry.SizeGb) continue;
                entry.QuantsJson = json;
                entry.Quant = summary;
                entry.SizeGb = total;
                await _catalog.UpdateAsync(entry);
            }
        }

        // Which entry holds each folder. Returns how many entries were created.
        private async Task<int> MatchAsync(List<Model_Models_StorageFolder> folders,
                                           Dictionary<string, Service_Models_HfResolver.Resolution> resolved)
        {
            var catalog = (await _catalog.GetAllAsync()).ToList();
            var created = 0;
            Dictionary<int, int>? refs = null;

            // ADOPT: an entry made before HF ids (no HfId) takes the HF id of a folder its name
            // matches (longest name first, so '...-Uncensored' finds its own entry, not the
            // base's) when the model's name, format words stripped, IS or STARTS WITH the
            // entry's name - an exact one first ('qwen3.8-flash-next-reap256' takes
            // '...REAP-256-duo'). Its history is then carried by HF id instead of a duplicate
            // being created. Anything less certain is left for a person (models_storage lists
            // entries still without an HF id).
            foreach (var e in catalog.Where(e => e.HfId == null).ToList())
            {
                var key = Normalize(e.Name);
                var pick = folders.Where(f => f.HfId != null && Match(f.Folder, catalog.Where(c => c.HfId == null)) == e.Id)
                                  .Select(f => f.HfId!)
                                  .Where(id => Service_Models_HfResolver.ModelKey(id).StartsWith(key, StringComparison.Ordinal))
                                  .OrderBy(id => Service_Models_HfResolver.ModelKey(id) == key ? 0 : 1)
                                  .FirstOrDefault();
                if (pick == null) continue;
                // An entry a refresh created for this id before the old one adopted it is a
                // duplicate: with nothing pointing at it, it gives way to the entry with history.
                var taken = catalog.FirstOrDefault(c => string.Equals(c.HfId, pick, StringComparison.OrdinalIgnoreCase));
                if (taken != null)
                {
                    refs ??= await _catalog.ReferenceCountsAsync();
                    if (refs.GetValueOrDefault(taken.Id) > 0 || taken.CreatedAt < e.CreatedAt) continue;
                    await _catalog.DeleteAsync(taken.Id);
                    catalog.Remove(taken);
                }
                e.HfId = pick;
                await _catalog.UpdateAsync(e);
            }

            foreach (var f in folders.Where(f => !f.Assigned))
            {
                if (f.HfId == null)
                {
                    // No source: name matching, as before HF ids.
                    f.ModelId = Match(f.Folder, catalog);
                    continue;
                }
                var entry = catalog.FirstOrDefault(c => string.Equals(c.HfId, f.HfId, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                {
                    var repoName = Service_Models_HfResolver.StripFormat(f.HfId.Split('/').Last()).ToLowerInvariant();
                    var name = catalog.Any(c => c.Name.Equals(repoName, StringComparison.OrdinalIgnoreCase))
                        ? f.HfId.Replace('/', '-').ToLowerInvariant() : repoName;
                    entry = new Model_Models_CatalogEntry { Name = name, HfId = f.HfId, Status = "active" };
                    entry.Id = await _catalog.CreateAsync(entry);
                    catalog.Add(entry);
                    created++;
                }
                // Only the folder's own resolution: it is what resolved to this entry's HF id.
                await FillBlanksAsync(entry, f.SourceRepo != null && resolved.TryGetValue(f.SourceRepo, out var r) ? r : null);
                f.ModelId = entry.Id;
            }
            return created;
        }

        public record RebuildEntry(int Id, string Name, string? HfId, int References);
        public record RebuildReport(bool Applied, List<RebuildEntry> Entries, int Deleted, int Created, List<string> Notes);

        // Start the catalog over from storage. Each entry's HF id is stamped onto every row
        // that points at it, all entries are deleted, and a refresh re-creates them from the
        // folders and re-links the rows by HF id. An entry WITHOUT an HF id leaves its rows
        // pointing at nothing (a benchmark keeps its ModelName) - the report lists those
        // first so they can be given an id (or accepted) before apply.
        public async Task<RebuildReport> RebuildCatalogAsync(bool apply)
        {
            await _catalog.RelinkAsync();
            var refs = await _catalog.ReferenceCountsAsync();
            var entries = (await _catalog.GetAllAsync())
                .Select(e => new RebuildEntry(e.Id, e.Name, e.HfId, refs.GetValueOrDefault(e.Id)))
                .OrderBy(e => e.HfId != null).ThenByDescending(e => e.References).ToList();
            var notes = new List<string>();
            var orphaned = entries.Where(e => e.HfId == null && e.References > 0).ToList();
            if (orphaned.Count > 0)
                notes.Add($"{orphaned.Count} entr{(orphaned.Count == 1 ? "y has" : "ies have")} references but no HF id - " +
                          $"their {orphaned.Sum(e => e.References)} rows would point at nothing: " +
                          string.Join(", ", orphaned.Select(e => $"{e.Name} ({e.References})")));
            // ⛔ A delete takes an entry's serving rows, scores and verdicts with it (foreign keys
            // are enforced), so a rebuild would wipe the live serving map. Refused while any exist.
            var live = await _catalog.ServingScoreVerdictCountAsync();
            if (live > 0)
                notes.Add($"REFUSED: {live} serving row(s), reference score(s) or fit verdict(s) would be deleted with their entries. " +
                          "Delete individual entries instead.");
            if (!apply || live > 0) return new RebuildReport(false, entries, 0, 0, notes);

            foreach (var e in entries) await _catalog.DeleteAsync(e.Id);
            var results = await RefreshAsync();
            notes.AddRange(results.Where(r => r.Error != null).Select(r => $"{r.Name}: {r.Error}"));
            return new RebuildReport(true, entries, entries.Count, results.Sum(r => r.Created), notes);
        }

        // Where a folder came from, when it says so itself.
        public static string? DetectSource(DirectoryInfo dir)
        {
            try
            {
                var marker = Path.Combine(dir.FullName, ".hf-repo");
                if (File.Exists(marker))
                {
                    var line = File.ReadLines(marker).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
                    var repo = Service_Models_HfResolver.NormalizeRepo(line);
                    if (repo != null) return repo;
                }
                var cfg = Path.Combine(dir.FullName, ".git", "config");
                if (File.Exists(cfg))
                {
                    var url = File.ReadLines(cfg).Select(l => l.Trim())
                        .FirstOrDefault(l => l.StartsWith("url", StringComparison.Ordinal) && l.Contains("huggingface.co/", StringComparison.OrdinalIgnoreCase));
                    var repo = Service_Models_HfResolver.NormalizeRepo(url?[(url.IndexOf('=') + 1)..]);
                    if (repo != null) return repo;
                }
                // HF cache: models--owner--repo
                if (dir.Name.StartsWith("models--", StringComparison.Ordinal))
                {
                    var parts = dir.Name["models--".Length..].Split("--", 2);
                    if (parts.Length == 2) return $"{parts[0]}/{parts[1]}";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return null;
        }

        // ⛔ THE ONLY WAY A MODEL ENTERS THE CATALOG BY HAND: a measured folder becomes an
        // entry (a folder with no Hugging Face source - set its source instead when it has
        // one). The name defaults to the folder's, lower-cased; it must name a MODEL, not a
        // configuration, and must be new. The folder is assigned to it.
        public async Task<(Model_Models_CatalogEntry? Entry, string? Error)> CreateModelFromFolderAsync(int folderId, string? name)
        {
            var folder = await _storage.GetFolderAsync(folderId);
            if (folder == null) return (null, $"No storage folder with id {folderId}.");
            var n = string.IsNullOrWhiteSpace(name) ? folder.Folder.ToLowerInvariant() : name.Trim();
            var bad = Service_Models_MCP_Tools.ConfigShapedName(n);
            if (bad != null)
                return (null, $"'{n}' {bad} - name the model, not a configuration (assign this folder to that model instead).");
            var existing = (await _catalog.GetAllAsync()).FirstOrDefault(e => e.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
                return (null, $"'{existing.Name}' already exists (id {existing.Id}) - assign the folder to it instead.");

            var id = await _catalog.CreateAsync(new Model_Models_CatalogEntry { Name = n, HfId = folder.HfId, Status = "active" });
            await _storage.AssignFolderAsync(folderId, id, true);
            await _catalog.RelinkAsync();
            return (await _catalog.GetByIdAsync(id), null);
        }

        // Every file under the folder, symlinks skipped so a link to another tier is not
        // counted twice.
        private static long SizeOf(DirectoryInfo dir) =>
            dir.EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Sum(f => f.Length);

        // 'Qwen3.8-Flash-Next-FP8' holds qwen3.8-flash-next: the LONGEST catalog name the
        // folder starts with, comparing letters and digits only - so
        // 'Qwen3.8-Flash-Next-REAP-256' finds qwen3.8-flash-next-reap256, not its parent.
        // Only for folders with no Hugging Face source. No match = null.
        public static int? Match(string folder, IEnumerable<Model_Models_CatalogEntry> catalog)
        {
            var key = Normalize(folder);
            return catalog
                .Select(e => (e.Id, Key: Normalize(e.Name)))
                .Where(e => e.Key.Length > 0 && key.StartsWith(e.Key, StringComparison.Ordinal))
                .OrderByDescending(e => e.Key.Length)
                .Select(e => (int?)e.Id)
                .FirstOrDefault();
        }

        private static string Normalize(string s) =>
            new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }
}
