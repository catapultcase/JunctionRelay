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
    // Models module (MODELS) — serving profiles and the jobs that activate them. The rules a
    // profile must keep live in Service_Models_Serving_Profiles; this is storage only.
    public class Service_Database_Manager_Models_ServingProfiles
    {
        private readonly IDbConnection _db;

        public Service_Database_Manager_Models_ServingProfiles(IDbConnection db) { _db = db; }

        public async Task<List<Model_Models_ServingProfile>> GetAllAsync() =>
            (await _db.QueryAsync<Model_Models_ServingProfile>(
                "SELECT * FROM Models_Serving_Profiles ORDER BY IsActive DESC, Name COLLATE NOCASE ASC")).ToList();

        public async Task<Model_Models_ServingProfile?> GetByIdAsync(int id) =>
            await _db.QuerySingleOrDefaultAsync<Model_Models_ServingProfile>(
                "SELECT * FROM Models_Serving_Profiles WHERE Id = @Id", new { Id = id });

        public async Task<Model_Models_ServingProfile?> GetActiveAsync() =>
            await _db.QueryFirstOrDefaultAsync<Model_Models_ServingProfile>(
                "SELECT * FROM Models_Serving_Profiles WHERE IsActive = 1 ORDER BY Id LIMIT 1");

        public async Task<int> CreateAsync(Model_Models_ServingProfile p)
        {
            p.CreatedAt = p.UpdatedAt = DateTime.UtcNow;
            return await _db.ExecuteScalarAsync<int>(@"
                INSERT INTO Models_Serving_Profiles (Name, Description, IsActive, MembersJson, CreatedAt, UpdatedAt)
                VALUES (@Name, @Description, @IsActive, @MembersJson, @CreatedAt, @UpdatedAt);
                SELECT last_insert_rowid();", Row(p));
        }

        // Name, description and members. The active flag moves only through SetActiveAsync.
        public async Task<bool> UpdateAsync(Model_Models_ServingProfile p)
        {
            p.UpdatedAt = DateTime.UtcNow;
            return await _db.ExecuteAsync(@"
                UPDATE Models_Serving_Profiles SET
                    Name = @Name, Description = @Description, MembersJson = @MembersJson, UpdatedAt = @UpdatedAt
                WHERE Id = @Id", Row(p)) > 0;
        }

        public async Task<bool> DeleteAsync(int id) =>
            await _db.ExecuteAsync("DELETE FROM Models_Serving_Profiles WHERE Id = @Id", new { Id = id }) > 0;

        // Exactly one profile is active: one statement, so there is never a moment with two or none.
        public async Task SetActiveAsync(int id) =>
            await _db.ExecuteAsync(
                "UPDATE Models_Serving_Profiles SET IsActive = CASE WHEN Id = @Id THEN 1 ELSE 0 END, UpdatedAt = @Now",
                new { Id = id, Now = DateTime.UtcNow });

        private static object Row(Model_Models_ServingProfile p) =>
            new { p.Id, p.Name, p.Description, p.IsActive, p.MembersJson, p.CreatedAt, p.UpdatedAt };

        // ---- activation jobs

        public async Task<Model_Models_ServingProfileJob?> GetJobAsync(int id) =>
            await _db.QuerySingleOrDefaultAsync<Model_Models_ServingProfileJob>(
                "SELECT * FROM Models_Serving_ProfileJobs WHERE Id = @Id", new { Id = id });

        public async Task<Model_Models_ServingProfileJob?> RunningJobAsync() =>
            await _db.QueryFirstOrDefaultAsync<Model_Models_ServingProfileJob>(
                "SELECT * FROM Models_Serving_ProfileJobs WHERE Phase IN ('queued','stopping','starting','poking') ORDER BY Id DESC LIMIT 1");

        public async Task<int> CreateJobAsync(Model_Models_ServingProfileJob job)
        {
            job.StartedAt = job.UpdatedAt = DateTime.UtcNow;
            return await _db.ExecuteScalarAsync<int>(@"
                INSERT INTO Models_Serving_ProfileJobs (ProfileId, Phase, Note, StepsJson, RequestedBy, StartedAt, UpdatedAt)
                VALUES (@ProfileId, @Phase, @Note, @StepsJson, @RequestedBy, @StartedAt, @UpdatedAt);
                SELECT last_insert_rowid();", JobRow(job));
        }

        public async Task<bool> UpdateJobAsync(Model_Models_ServingProfileJob job)
        {
            job.UpdatedAt = DateTime.UtcNow;
            return await _db.ExecuteAsync(@"
                UPDATE Models_Serving_ProfileJobs SET
                    Phase = @Phase, Note = @Note, StepsJson = @StepsJson, UpdatedAt = @UpdatedAt, FinishedAt = @FinishedAt
                WHERE Id = @Id", JobRow(job)) > 0;
        }

        private static object JobRow(Model_Models_ServingProfileJob j) =>
            new { j.Id, j.ProfileId, j.Phase, j.Note, j.StepsJson, j.RequestedBy, j.StartedAt, j.UpdatedAt, j.FinishedAt };
    }
}
