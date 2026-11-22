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
    // Models module (MODELS) — the integrations the true-up push can poke.
    public class Service_Database_Manager_Models_ServingIntegrations
    {
        private readonly IDbConnection _db;

        public Service_Database_Manager_Models_ServingIntegrations(IDbConnection db) { _db = db; }

        public async Task<IEnumerable<Model_Models_ServingIntegration>> GetAllAsync() =>
            await _db.QueryAsync<Model_Models_ServingIntegration>(
                "SELECT * FROM Models_Serving_Integrations ORDER BY Enabled DESC, Name COLLATE NOCASE ASC");

        public async Task<Model_Models_ServingIntegration?> GetByIdAsync(int id) =>
            await _db.QuerySingleOrDefaultAsync<Model_Models_ServingIntegration>(
                "SELECT * FROM Models_Serving_Integrations WHERE Id = @Id", new { Id = id });

        public async Task<int> CreateAsync(Model_Models_ServingIntegration c)
        {
            c.CreatedAt = c.UpdatedAt = DateTime.UtcNow;
            if (string.IsNullOrWhiteSpace(c.AppType)) c.AppType = "custom";
            return await _db.ExecuteScalarAsync<int>(@"
                INSERT INTO Models_Serving_Integrations (Name, AppType, MachineId, AliasesJson, PokeJson, Enabled, CreatedAt, UpdatedAt)
                VALUES (@Name, @AppType, @MachineId, @AliasesJson, @PokeJson, @Enabled, @CreatedAt, @UpdatedAt);
                SELECT last_insert_rowid();", c);
        }

        public async Task<bool> UpdateAsync(Model_Models_ServingIntegration c)
        {
            c.UpdatedAt = DateTime.UtcNow;
            if (string.IsNullOrWhiteSpace(c.AppType)) c.AppType = "custom";
            return await _db.ExecuteAsync(@"
                UPDATE Models_Serving_Integrations SET
                    Name = @Name, AppType = @AppType, MachineId = @MachineId, AliasesJson = @AliasesJson, PokeJson = @PokeJson,
                    Enabled = @Enabled, UpdatedAt = @UpdatedAt
                WHERE Id = @Id", c) > 0;
        }

        public async Task<bool> RecordPokeAsync(int id, string result, bool seen)
        {
            var now = DateTime.UtcNow;
            return await _db.ExecuteAsync(@"
                UPDATE Models_Serving_Integrations SET
                    LastPokedAt = @Now, LastResult = @Result,
                    LastSeenAt = CASE WHEN @Seen = 1 THEN @Now ELSE LastSeenAt END
                WHERE Id = @Id", new { Id = id, Now = now, Result = result, Seen = seen }) > 0;
        }

        public async Task<Model_Models_ServingIntegration?> GetByNameAsync(string name) =>
            await _db.QueryFirstOrDefaultAsync<Model_Models_ServingIntegration>(
                "SELECT * FROM Models_Serving_Integrations WHERE Name = @Name COLLATE NOCASE ORDER BY Id LIMIT 1", new { Name = name });

        public async Task<bool> DeleteAsync(int id) =>
            await _db.ExecuteAsync("DELETE FROM Models_Serving_Integrations WHERE Id = @Id", new { Id = id }) > 0;

        // What an integration applied, per alias. Written only by the app's own report
        // (POST api/serving/<alias>/applied) - never by an admin edit, which is why UpdateAsync
        // leaves the column alone.
        public sealed class AppliedInfo
        {
            public string Version { get; set; } = "";
            public DateTime At { get; set; }
        }

        public static Dictionary<string, AppliedInfo> AppliedOf(Model_Models_ServingIntegration c)
        {
            if (string.IsNullOrWhiteSpace(c.AppliedJson)) return new Dictionary<string, AppliedInfo>();
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, AppliedInfo>>(c.AppliedJson!)
                       ?? new Dictionary<string, AppliedInfo>();
            }
            catch (System.Text.Json.JsonException) { return new Dictionary<string, AppliedInfo>(); }
        }

        public async Task<bool> RecordAppliedAsync(int id, string alias, string version)
        {
            var integration = await GetByIdAsync(id);
            if (integration == null) return false;
            var map = AppliedOf(integration);
            map[alias] = new AppliedInfo { Version = version, At = DateTime.UtcNow };
            var now = DateTime.UtcNow;
            return await _db.ExecuteAsync(@"
                UPDATE Models_Serving_Integrations SET
                    AppliedJson = @Json, LastSeenAt = @Now, UpdatedAt = @Now
                WHERE Id = @Id",
                new { Id = id, Json = System.Text.Json.JsonSerializer.Serialize(map), Now = now }) > 0;
        }

        // The aliases an integration binds to; empty/null means every alias of the active profile.
        public static List<string> AliasesOf(Model_Models_ServingIntegration c)
        {
            if (string.IsNullOrWhiteSpace(c.AliasesJson)) return new List<string>();
            try { return System.Text.Json.JsonSerializer.Deserialize<List<string>>(c.AliasesJson!) ?? new List<string>(); }
            catch (System.Text.Json.JsonException) { return new List<string>(); }
        }
    }
}
