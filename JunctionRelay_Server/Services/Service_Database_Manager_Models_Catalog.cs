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

using Dapper;
using JunctionRelayServer.Models;
using System.Data;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — the weights catalog.
    public class Service_Database_Manager_Models_Catalog
    {
        private readonly IDbConnection _db;

        public Service_Database_Manager_Models_Catalog(IDbConnection db)
        {
            _db = db;
        }

        public async Task<IEnumerable<Model_Models_CatalogEntry>> GetAllAsync(bool includeRetired = true)
        {
            var sql = includeRetired
                ? "SELECT * FROM Models_Catalog ORDER BY Status ASC, Name COLLATE NOCASE ASC"
                : "SELECT * FROM Models_Catalog WHERE Status = 'active' ORDER BY Name COLLATE NOCASE ASC";
            return await _db.QueryAsync<Model_Models_CatalogEntry>(sql);
        }

        public async Task<Model_Models_CatalogEntry?> GetByIdAsync(int id)
        {
            const string sql = "SELECT * FROM Models_Catalog WHERE Id = @Id";
            return await _db.QuerySingleOrDefaultAsync<Model_Models_CatalogEntry>(sql, new { Id = id });
        }

        public async Task<int> CreateAsync(Model_Models_CatalogEntry entry)
        {
            const string sql = @"
                INSERT INTO Models_Catalog (
                    Name, HfId, Family, ParamsB, Architecture, ActiveParamsB, ReleaseDate, Quant, QuantsJson, ContextLength, KvCachePrecision, SizeGb,
                    TraitsJson, RunsOnJson, Category, Status, SupersededById, Notes, CreatedAt, UpdatedAt
                ) VALUES (
                    @Name, @HfId, @Family, @ParamsB, @Architecture, @ActiveParamsB, @ReleaseDate, @Quant, @QuantsJson, @ContextLength, @KvCachePrecision, @SizeGb,
                    @TraitsJson, @RunsOnJson, @Category, @Status, @SupersededById, @Notes, @CreatedAt, @UpdatedAt
                );
                SELECT last_insert_rowid();";

            entry.CreatedAt = DateTime.UtcNow;
            entry.UpdatedAt = DateTime.UtcNow;
            if (string.IsNullOrWhiteSpace(entry.Status)) entry.Status = "active";

            return await _db.ExecuteScalarAsync<int>(sql, entry);
        }

        public async Task<bool> UpdateAsync(Model_Models_CatalogEntry entry)
        {
            const string sql = @"
                UPDATE Models_Catalog SET
                    Name = @Name, HfId = @HfId, Family = @Family, ParamsB = @ParamsB, Architecture = @Architecture,
                    ActiveParamsB = @ActiveParamsB, ReleaseDate = @ReleaseDate, Quant = @Quant, QuantsJson = @QuantsJson,
                    ContextLength = @ContextLength, KvCachePrecision = @KvCachePrecision,
                    SizeGb = @SizeGb, TraitsJson = @TraitsJson, RunsOnJson = @RunsOnJson,
                    Category = @Category, Status = @Status, SupersededById = @SupersededById, Notes = @Notes,
                    UpdatedAt = @UpdatedAt
                WHERE Id = @Id";

            entry.UpdatedAt = DateTime.UtcNow;
            return await _db.ExecuteAsync(sql, entry) > 0;
        }

        // Every row that names a model carries its HF id; ModelId is only a cached pointer.
        // The tables whose rows point at a catalog entry.
        private static readonly string[] ReferenceTables =
            { "Models_Benchmarks", "Models_Serving", "Models_Reference_Scores", "Models_Fit_Verdicts" };
        // ⛔ NOT Models_Storage_Folders: a folder's HfId is what HF resolved, never stamped, and
        // its ModelId is filed only by a refresh. Re-pointing folders here un-did hand
        // assignments (a delete relinked a pinned folder to the entry being deleted, which
        // then released the pin).

        // Keep the links honest, in two passes:
        //  1. STAMP - a row pointing at a live entry that has an HF id takes that id.
        //  2. RELINK - a row whose HF id matches an entry points at that entry, whatever its
        //     ModelId said (a deleted-and-recreated model gets its history back).
        // Rows whose HF id no entry has keep their stale ModelId (ids are never reused) and
        // read as "not in the catalog" until one does. Returns rows re-pointed.
        public async Task<int> RelinkAsync()
        {
            var changed = 0;
            foreach (var t in ReferenceTables)
            {
                // Also re-stamps a row whose HF id no entry has any more because its entry's
                // id changed (a refresh re-keyed it) - the row follows its entry.
                await _db.ExecuteAsync($@"
                    UPDATE {t} SET HfId = (SELECT c.HfId FROM Models_Catalog c WHERE c.Id = {t}.ModelId)
                    WHERE ModelId IN (SELECT Id FROM Models_Catalog WHERE HfId IS NOT NULL)
                      AND (HfId IS NULL OR NOT EXISTS (SELECT 1 FROM Models_Catalog c2 WHERE c2.HfId = {t}.HfId))");
                changed += await _db.ExecuteAsync($@"
                    UPDATE {t} SET ModelId = (SELECT MIN(c.Id) FROM Models_Catalog c WHERE c.HfId = {t}.HfId)
                    WHERE HfId IS NOT NULL
                      AND EXISTS (SELECT 1 FROM Models_Catalog c WHERE c.HfId = {t}.HfId)
                      AND (ModelId IS NULL OR ModelId <> (SELECT MIN(c.Id) FROM Models_Catalog c WHERE c.HfId = {t}.HfId))");
            }
            return changed;
        }

        // Rows a delete takes with it (serving, reference scores, fit verdicts), across the catalog.
        public async Task<int> ServingScoreVerdictCountAsync() =>
            await _db.ExecuteScalarAsync<int>(@"
                SELECT (SELECT COUNT(*) FROM Models_Serving) + (SELECT COUNT(*) FROM Models_Reference_Scores)
                     + (SELECT COUNT(*) FROM Models_Fit_Verdicts)");

        // How many benchmark, serving, score and verdict rows point at each entry.
        public async Task<Dictionary<int, int>> ReferenceCountsAsync()
        {
            var rows = await _db.QueryAsync<(long ModelId, long N)>(@"
                SELECT ModelId, COUNT(*) FROM (
                    SELECT ModelId FROM Models_Benchmarks WHERE ModelId IS NOT NULL
                    UNION ALL SELECT ModelId FROM Models_Serving
                    UNION ALL SELECT ModelId FROM Models_Reference_Scores
                    UNION ALL SELECT ModelId FROM Models_Fit_Verdicts)
                GROUP BY ModelId");
            return rows.ToDictionary(r => (int)r.ModelId, r => (int)r.N);
        }

        // Deleting a catalog entry: its HF id is stamped onto its benchmarks first, so they
        // re-attach when a model with that id is back (RelinkAsync).
        //
        // ⚠️ Foreign keys ARE enforced on the app's connection (the sqlite CLI defaults them
        // off - do not test this there). A serving row, reference score or fit verdict can
        // not point at a deleted entry (NOT NULL ModelId), so they go WITH it - they describe
        // a model that is no longer in the catalog. Benchmarks are measured history: they
        // lose the ModelId, keep ModelName and HfId, and re-attach by HfId.
        public async Task<bool> DeleteAsync(int id)
        {
            await RelinkAsync();
            using var tx = _db.BeginTransaction();
            try
            {
                await _db.ExecuteAsync("UPDATE Models_Benchmarks SET ModelId = NULL WHERE ModelId = @Id", new { Id = id }, tx);
                await _db.ExecuteAsync("DELETE FROM Models_Serving WHERE ModelId = @Id", new { Id = id }, tx);
                await _db.ExecuteAsync("DELETE FROM Models_Reference_Scores WHERE ModelId = @Id", new { Id = id }, tx);
                await _db.ExecuteAsync("DELETE FROM Models_Fit_Verdicts WHERE ModelId = @Id", new { Id = id }, tx);
                // Folders are scan output: they go back to unmatched, a hand assignment included.
                await _db.ExecuteAsync("UPDATE Models_Storage_Folders SET ModelId = NULL, Assigned = 0 WHERE ModelId = @Id", new { Id = id }, tx);
                await _db.ExecuteAsync("UPDATE Models_Catalog SET SupersededById = NULL WHERE SupersededById = @Id", new { Id = id }, tx);
                var deleted = await _db.ExecuteAsync("DELETE FROM Models_Catalog WHERE Id = @Id", new { Id = id }, tx) > 0;
                tx.Commit();
                return deleted;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }
}
