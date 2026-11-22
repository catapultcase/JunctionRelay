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
    // Models module (MODELS) — storage locations and the folders a refresh measured in them.
    public class Service_Database_Manager_Models_Storage
    {
        private readonly IDbConnection _db;
        public Service_Database_Manager_Models_Storage(IDbConnection db) { _db = db; }

        public async Task<IEnumerable<Model_Models_StorageLocation>> GetLocationsAsync() =>
            await _db.QueryAsync<Model_Models_StorageLocation>(
                "SELECT * FROM Models_Storage_Locations ORDER BY SortOrder ASC, Name COLLATE NOCASE ASC");

        public async Task<Model_Models_StorageLocation?> GetLocationAsync(int id) =>
            await _db.QuerySingleOrDefaultAsync<Model_Models_StorageLocation>(
                "SELECT * FROM Models_Storage_Locations WHERE Id = @Id", new { Id = id });

        public async Task<int> CreateLocationAsync(Model_Models_StorageLocation l)
        {
            l.CreatedAt = l.UpdatedAt = DateTime.UtcNow;
            return await _db.ExecuteScalarAsync<int>(@"
                INSERT INTO Models_Storage_Locations (Name, Path, SortOrder, Notes, CreatedAt, UpdatedAt)
                VALUES (@Name, @Path, @SortOrder, @Notes, @CreatedAt, @UpdatedAt);
                SELECT last_insert_rowid();", l);
        }

        public async Task<bool> UpdateLocationAsync(Model_Models_StorageLocation l)
        {
            l.UpdatedAt = DateTime.UtcNow;
            return await _db.ExecuteAsync(@"
                UPDATE Models_Storage_Locations SET Name = @Name, Path = @Path, SortOrder = @SortOrder,
                    Notes = @Notes, UpdatedAt = @UpdatedAt
                WHERE Id = @Id", l) > 0;
        }

        // A location's folders go with it: they only describe that path.
        public async Task<bool> DeleteLocationAsync(int id)
        {
            using var tx = _db.BeginTransaction();
            try
            {
                await _db.ExecuteAsync("DELETE FROM Models_Storage_Folders WHERE LocationId = @Id", new { Id = id }, tx);
                var deleted = await _db.ExecuteAsync("DELETE FROM Models_Storage_Locations WHERE Id = @Id", new { Id = id }, tx) > 0;
                tx.Commit();
                return deleted;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        public async Task<IEnumerable<Model_Models_StorageFolder>> GetFoldersAsync() =>
            await _db.QueryAsync<Model_Models_StorageFolder>(
                "SELECT * FROM Models_Storage_Folders ORDER BY LocationId ASC, Folder COLLATE NOCASE ASC");

        public async Task<Model_Models_StorageFolder?> GetFolderAsync(int id) =>
            await _db.QuerySingleOrDefaultAsync<Model_Models_StorageFolder>(
                "SELECT * FROM Models_Storage_Folders WHERE Id = @Id", new { Id = id });

        // The user's choice for one folder: a model, or null for 'not a model'. Assigned=false
        // hands the folder back to name matching at the next refresh.
        public async Task<bool> AssignFolderAsync(int id, int? modelId, bool assigned) =>
            await _db.ExecuteAsync(
                "UPDATE Models_Storage_Folders SET ModelId = @ModelId, Assigned = @Assigned WHERE Id = @Id",
                new { Id = id, ModelId = modelId, Assigned = assigned }) > 0;

        // The build that replaced this folder's build; null/'' clears it.
        public async Task<bool> SetFolderSupersededAsync(int id, string? supersededBy) =>
            await _db.ExecuteAsync("UPDATE Models_Storage_Folders SET SupersededBy = @S WHERE Id = @Id",
                new { Id = id, S = string.IsNullOrWhiteSpace(supersededBy) ? null : supersededBy.Trim() }) > 0;

        // The folder's Hugging Face source, typed by the user. Its resolution is cleared so
        // the next refresh asks Hugging Face again. null/'' clears it (detection applies again).
        public async Task<bool> SetFolderSourceAsync(int id, string? sourceRepo) =>
            await _db.ExecuteAsync(@"
                UPDATE Models_Storage_Folders SET SourceRepo = @SourceRepo, HfId = NULL, HfError = NULL, HfResolvedAt = NULL
                WHERE Id = @Id", new { Id = id, SourceRepo = string.IsNullOrWhiteSpace(sourceRepo) ? null : sourceRepo.Trim() }) > 0;

        // A refresh of one location: its folders become exactly what was found.
        public async Task ReplaceFoldersAsync(int locationId, IEnumerable<Model_Models_StorageFolder> folders, DateTime scannedAt)
        {
            using var tx = _db.BeginTransaction();
            try
            {
                await _db.ExecuteAsync("DELETE FROM Models_Storage_Folders WHERE LocationId = @Id", new { Id = locationId }, tx);
                foreach (var f in folders)
                {
                    f.LocationId = locationId;
                    f.ScannedAt = scannedAt;
                    await _db.ExecuteAsync(@"
                        INSERT INTO Models_Storage_Folders (LocationId, Folder, SizeBytes, ModelId, Assigned,
                            SourceRepo, SupersededBy, HfId, HfError, HfResolvedAt, QuantsJson, ScannedAt)
                        VALUES (@LocationId, @Folder, @SizeBytes, @ModelId, @Assigned,
                            @SourceRepo, @SupersededBy, @HfId, @HfError, @HfResolvedAt, @QuantsJson, @ScannedAt)", f, tx);
                }
                await _db.ExecuteAsync(
                    "UPDATE Models_Storage_Locations SET LastScannedAt = @At, LastScanError = NULL WHERE Id = @Id",
                    new { Id = locationId, At = scannedAt }, tx);
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        // A refresh that could not read the path keeps the folders it had.
        public async Task MarkScanFailedAsync(int locationId, string error, DateTime scannedAt) =>
            await _db.ExecuteAsync(
                "UPDATE Models_Storage_Locations SET LastScannedAt = @At, LastScanError = @Error WHERE Id = @Id",
                new { Id = locationId, Error = error, At = scannedAt });
    }
}
