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
    // Models module (MODELS) — model servers ("targets" in code): what the Serving page can drive.
    public class Service_Database_Manager_Models_ServingTargets
    {
        private readonly IDbConnection _db;

        public Service_Database_Manager_Models_ServingTargets(IDbConnection db)
        {
            _db = db;
        }

        public async Task<IEnumerable<Model_Models_ServingTarget>> GetAllAsync(bool enabledOnly = false)
        {
            var sql = enabledOnly
                ? "SELECT * FROM Models_Serving_Targets WHERE Enabled = 1 ORDER BY Alias COLLATE NOCASE ASC"
                : "SELECT * FROM Models_Serving_Targets ORDER BY Enabled DESC, Alias COLLATE NOCASE ASC";
            return await _db.QueryAsync<Model_Models_ServingTarget>(sql);
        }

        public async Task<Model_Models_ServingTarget?> GetByIdAsync(int id)
        {
            const string sql = "SELECT * FROM Models_Serving_Targets WHERE Id = @Id";
            return await _db.QuerySingleOrDefaultAsync<Model_Models_ServingTarget>(sql, new { Id = id });
        }

        public async Task<Model_Models_ServingTarget?> GetByAliasAsync(string alias)
        {
            const string sql = "SELECT * FROM Models_Serving_Targets WHERE Alias = @Alias COLLATE NOCASE LIMIT 1";
            return await _db.QuerySingleOrDefaultAsync<Model_Models_ServingTarget>(sql, new { Alias = alias });
        }

        public async Task<int> CreateAsync(Model_Models_ServingTarget target)
        {
            const string sql = @"
                INSERT INTO Models_Serving_Targets (
                    MachineId, WorkerMachineIdsJson, Alias, DisplayName, Kind, ControlJson, Enabled,
                    ContractVersion, ContractPokedAt, CreatedAt, UpdatedAt
                ) VALUES (
                    @MachineId, @WorkerMachineIdsJson, @Alias, @DisplayName, @Kind, @ControlJson, @Enabled,
                    @ContractVersion, @ContractPokedAt, @CreatedAt, @UpdatedAt
                );
                SELECT last_insert_rowid();";

            target.CreatedAt = DateTime.UtcNow;
            target.UpdatedAt = DateTime.UtcNow;
            Normalize(target);

            return await _db.ExecuteScalarAsync<int>(sql, Row(target));
        }

        public async Task<bool> UpdateAsync(Model_Models_ServingTarget target)
        {
            const string sql = @"
                UPDATE Models_Serving_Targets SET
                    MachineId = @MachineId, WorkerMachineIdsJson = @WorkerMachineIdsJson, Alias = @Alias, DisplayName = @DisplayName,
                    Kind = @Kind, ControlJson = @ControlJson, Enabled = @Enabled,
                    ContractVersion = @ContractVersion, ContractPokedAt = @ContractPokedAt, UpdatedAt = @UpdatedAt
                WHERE Id = @Id";

            target.UpdatedAt = DateTime.UtcNow;
            Normalize(target);
            return await _db.ExecuteAsync(sql, Row(target)) > 0;
        }

        public async Task<bool> DeleteAsync(int id)
        {
            return await _db.ExecuteAsync("DELETE FROM Models_Serving_Targets WHERE Id = @Id", new { Id = id }) > 0;
        }

        // The old words are still accepted on a save and stored as the new ones.
        private static void Normalize(Model_Models_ServingTarget target)
        {
            target.Kind = Model_Models_ServingTarget.NormalizeKind(target.Kind);
            target.ControlJson = Model_Models_ServingTarget.NormalizeControl(target.ControlJson);
        }

        // The columns only: the model also carries WorkerMachineIds (a view of the JSON column).
        private static object Row(Model_Models_ServingTarget t) => new
        {
            t.Id, t.MachineId, t.WorkerMachineIdsJson, t.Alias, t.DisplayName, t.Kind, t.ControlJson, t.Enabled,
            t.ContractVersion, t.ContractPokedAt, t.CreatedAt, t.UpdatedAt
        };

        // A server's own alias is the id its engine answers with, so two servers cannot share
        // one. Null = fine; otherwise the reason.
        public async Task<string?> AliasProblemAsync(Model_Models_ServingTarget target)
        {
            if (string.IsNullOrWhiteSpace(target.Alias)) return "alias is required - it is the id integrations bind to.";
            if (target.Alias.Contains(' ')) return "alias cannot contain spaces: it appears in a CLI and in URLs.";
            if (int.TryParse(target.Alias, out _)) return "alias cannot be a number: a number is read as a server id.";
            var other = await GetByAliasAsync(target.Alias);
            if (other != null && other.Id != target.Id)
                return $"alias '{target.Alias}' is already used by model server #{other.Id}.";
            return null;
        }

        // A machine is the head of a server or one of its workers, never both, and a worker is
        // listed once. Null = fine; otherwise the reason.
        public static string? WorkersProblem(Model_Models_ServingTarget target)
        {
            var workers = target.WorkerMachineIds;
            if (target.MachineId.HasValue && workers.Contains(target.MachineId.Value))
                return "a worker is the same machine as the head - a cluster names each machine once.";
            return null;
        }
    }
}
