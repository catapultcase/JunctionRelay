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
    // Models module (MODELS) — the swap jobs. One row per request; the runner writes the phase.
    public class Service_Database_Manager_Models_ServingJobs
    {
        private readonly IDbConnection _db;

        public Service_Database_Manager_Models_ServingJobs(IDbConnection db)
        {
            _db = db;
        }

        public async Task<Model_Models_ServingJob?> GetByIdAsync(int id)
        {
            const string sql = "SELECT * FROM Models_Serving_Jobs WHERE Id = @Id";
            return await _db.QuerySingleOrDefaultAsync<Model_Models_ServingJob>(sql, new { Id = id });
        }

        // The job the page shows on a target's card: the newest one that is still running, else
        // the newest finished one (so a failure stays visible until the next switch).
        public async Task<Model_Models_ServingJob?> LatestForTargetAsync(int targetId)
        {
            const string sql = @"
                SELECT * FROM Models_Serving_Jobs
                WHERE TargetId = @TargetId
                ORDER BY CASE Phase WHEN 'queued' THEN 0 WHEN 'staging' THEN 0 WHEN 'loading' THEN 0 ELSE 1 END,
                         Id DESC
                LIMIT 1";
            return await _db.QuerySingleOrDefaultAsync<Model_Models_ServingJob>(sql, new { TargetId = targetId });
        }

        public async Task<Model_Models_ServingJob?> ActiveForTargetAsync(int targetId)
        {
            const string sql = @"
                SELECT * FROM Models_Serving_Jobs
                WHERE TargetId = @TargetId AND Phase IN ('queued', 'staging', 'loading')
                ORDER BY Id DESC LIMIT 1";
            return await _db.QuerySingleOrDefaultAsync<Model_Models_ServingJob>(sql, new { TargetId = targetId });
        }

        public async Task<IEnumerable<Model_Models_ServingJob>> RecentAsync(int limit = 20)
        {
            const string sql = "SELECT * FROM Models_Serving_Jobs ORDER BY Id DESC LIMIT @Limit";
            return await _db.QueryAsync<Model_Models_ServingJob>(sql, new { Limit = limit });
        }

        public async Task<int> CreateAsync(Model_Models_ServingJob job)
        {
            const string sql = @"
                INSERT INTO Models_Serving_Jobs (
                    TargetId, Action, Preset, Phase, Step, Note, LogTail, RequestedBy, StartedAt, UpdatedAt
                ) VALUES (
                    @TargetId, @Action, @Preset, @Phase, @Step, @Note, @LogTail, @RequestedBy, @StartedAt, @UpdatedAt
                );
                SELECT last_insert_rowid();";

            job.StartedAt = DateTime.UtcNow;
            job.UpdatedAt = DateTime.UtcNow;
            if (string.IsNullOrWhiteSpace(job.Phase)) job.Phase = "queued";

            return await _db.ExecuteScalarAsync<int>(sql, job);
        }

        public async Task<bool> UpdateAsync(Model_Models_ServingJob job)
        {
            const string sql = @"
                UPDATE Models_Serving_Jobs SET
                    Phase = @Phase, Step = @Step, Note = @Note, LogTail = @LogTail,
                    UpdatedAt = @UpdatedAt, FinishedAt = @FinishedAt
                WHERE Id = @Id";

            job.UpdatedAt = DateTime.UtcNow;
            return await _db.ExecuteAsync(sql, job) > 0;
        }

        // The preset a server last LOADED successfully: its newest serve/restart job that ended
        // ready. What an activation loads when the server arrives. Null = never loaded here.
        public async Task<string?> LastGoodPresetAsync(int targetId)
        {
            const string sql = @"
                SELECT Preset FROM Models_Serving_Jobs
                WHERE TargetId = @TargetId AND Phase = 'ready' AND Action IN ('serve', 'restart')
                      AND Preset IS NOT NULL AND Preset <> ''
                ORDER BY Id DESC LIMIT 1";
            return await _db.QuerySingleOrDefaultAsync<string?>(sql, new { TargetId = targetId });
        }

        // A job that never reached a terminal state and has no runner (a server restart, a crash)
        // is not "loading" any more. The caller reconciles it against the box before closing it.
        public async Task<IEnumerable<Model_Models_ServingJob>> UnfinishedAsync()
        {
            const string sql = @"
                SELECT * FROM Models_Serving_Jobs
                WHERE Phase IN ('queued', 'staging', 'loading') ORDER BY Id ASC";
            return await _db.QueryAsync<Model_Models_ServingJob>(sql);
        }
    }
}
