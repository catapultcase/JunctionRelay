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
    // Lab module (HOMELAB) — the key check in front of /mcp and /api/serving.
    //
    // The global AuthorizeFilter covers MVC controllers only, so these endpoints carry their own
    // check: a machine-to-machine client cannot refresh an 8-hour user JWT, and the key must hold
    // even when the server's auth mode is `none`.
    //
    // Two keys. The LOCAL key (Service_Lab_McpKey) opens both. The INTEGRATION key
    // (Service_Lab_IntegrationKey) opens /api/serving only: it is not even read for /mcp.
    // Both are resolved per request, so they can be set, unlocked or cleared while the server runs.
    public static class LabKeyGateExtensions
    {
        public static IApplicationBuilder UseLabKeyGate(this IApplicationBuilder app) => app.UseWhen(
            context => context.Request.Path.StartsWithSegments("/mcp") ||
                       context.Request.Path.StartsWithSegments("/api/serving"),
            branch => branch.Use(async (context, next) =>
            {
                var local = await context.RequestServices.GetRequiredService<Service_Lab_McpKey>().ResolveKeyAsync();
                var integration = context.Request.Path.StartsWithSegments("/api/serving")
                    ? await context.RequestServices.GetRequiredService<Service_Lab_IntegrationKey>().ResolveKeyAsync()
                    : null;

                var header = context.Request.Headers.Authorization.ToString();
                const string scheme = "Bearer ";

                var presented = header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)
                    ? System.Text.Encoding.UTF8.GetBytes(header[scheme.Length..].Trim())
                    : Array.Empty<byte>();

                // Both compared, no short circuit, so the answer's timing does not say which
                // key exists. A key that is absent or still locked matches nothing.
                if (!(Matches(presented, local) | Matches(presented, integration)))
                {
                    // 404 rather than 401, for no key, a locked key and a wrong key alike (and
                    // matching the cloud head): the endpoint must be indistinguishable from a
                    // route that does not exist, or probing with garbage keys confirms it is here.
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                await next();
            }));

        private static bool Matches(byte[] presented, string? expected) =>
            !string.IsNullOrEmpty(expected) &&
            System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                presented, System.Text.Encoding.UTF8.GetBytes(expected));
    }
}
