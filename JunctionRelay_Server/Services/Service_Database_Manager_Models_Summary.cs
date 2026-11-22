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
    // Models module (MODELS) — the dashboard's findings document. One row, Id 1.
    public class Service_Database_Manager_Models_Summary
    {
        private readonly IDbConnection _db;
        public Service_Database_Manager_Models_Summary(IDbConnection db) { _db = db; }

        public async Task<Model_Models_Summary> GetAsync() =>
            await _db.QuerySingleOrDefaultAsync<Model_Models_Summary>("SELECT * FROM Models_Summary WHERE Id = 1")
            ?? new Model_Models_Summary { Id = 1 };

        public async Task SaveAsync(string body, string updatedBy) =>
            await _db.ExecuteAsync(@"
                INSERT INTO Models_Summary (Id, Body, UpdatedBy, UpdatedAt) VALUES (1, @Body, @UpdatedBy, @UpdatedAt)
                ON CONFLICT(Id) DO UPDATE SET Body = excluded.Body, UpdatedBy = excluded.UpdatedBy, UpdatedAt = excluded.UpdatedAt",
                new { Body = body, UpdatedBy = updatedBy, UpdatedAt = DateTime.UtcNow });
    }
}
