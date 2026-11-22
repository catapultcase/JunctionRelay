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

using JunctionRelayServer.Services;

namespace JunctionRelayServer.Extensions
{
    // The body of POST api/serving/<alias>/applied: what an integration's own true-up applied.
    // `client` is the field's old name; deployed true-ups still send it.
    public record ServingAppliedReport(string? Integration, string? Client, string? ContractVersion);

    // Models module (MODELS) — the two routes an integration calls with the integration key (or the
    // local key, the one /mcp takes), so a machine-to-machine caller needs no user JWT. The key
    // check is LabKeyGateExtensions. The server never edits an
    // app's files: it publishes the contract and records what the app says it applied.
    public static class ServingContractEndpoints
    {
        public static RouteGroupBuilder MapServingContract(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/api/serving");

            // The SERVING CONTRACT: GET /api/serving/<alias> (or a server id). The alias resolves
            // through the ACTIVE profile; one it does not map is a 404 with the plain reason.
            group.MapGet("/{alias}", async (string alias, Service_Models_Serving_Contract contracts) =>
            {
                var (contract, error) = await contracts.ForAliasAsync(alias);
                return contract == null ? Results.NotFound(new { error }) : Results.Json(contract);
            });

            // An integration REPORTS the contract version it applied, so the Serving page can say
            // "trued up" or "pending" instead of guessing from a last-poke time. It is matched by
            // its registry name; a name that matches no row is a 404, because a typo must not
            // look like a successful true-up.
            group.MapPost("/{alias}/applied", async (string alias, ServingAppliedReport report, Service_Models_Serving_Contract contracts) =>
            {
                var (status, body) = await contracts.RecordAppliedAsync(alias, report.Integration ?? report.Client, report.ContractVersion);
                return Results.Json(body, statusCode: status);
            });

            return group;
        }
    }
}
