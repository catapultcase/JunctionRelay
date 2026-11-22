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

using System.Text;
using System.Text.Json;
using JunctionRelayServer.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — the TRUE-UP PUSH. The server never edits an app's files: it
    // publishes the contract and pokes a registered integration to run its own true-up.
    //
    // Best-effort, from the registry: one that is off is skipped, not queued; a failed push is
    // recorded once and never retried in a loop. Because the alias is stable, a switch that
    // changes nothing an app must know about pokes nobody (the contract version is unchanged).
    //
    // ⛔ HTTP ONLY. Delivery is a webhook or nothing (pull-only: the app re-reads on its own timer).
    // A webhook carries "Authorization: Bearer <the Integration key>" so the app can check the
    // push came from its own server; with no Integration key saved, it carries none.
    public class Service_Models_Serving_Poke
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<Service_Models_Serving_Poke> _log;
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
        // The webhook allow-list is server config (see ServingPolicy).
        private readonly ServingPolicy _policy;

        public Service_Models_Serving_Poke(IServiceScopeFactory scopeFactory, ILogger<Service_Models_Serving_Poke> log)
            : this(scopeFactory, log, ServingPolicy.FromEnvironment()) { }

        public Service_Models_Serving_Poke(IServiceScopeFactory scopeFactory, ILogger<Service_Models_Serving_Poke> log, ServingPolicy policy)
        {
            _scopeFactory = scopeFactory;
            _log = log;
            _policy = policy;
        }

        public sealed class PokeResult
        {
            public int IntegrationId { get; set; }
            public string Name { get; set; } = "";
            public bool Ok { get; set; }
            public bool PullOnly { get; set; }
            public string Message { get; set; } = "";
        }

        // Poke the integrations bound to a server's aliases in the active profile (or one
        // integration, or all enabled ones).
        public async Task<List<PokeResult>> PokeAsync(int? targetId, int? integrationId, bool all)
        {
            using var scope = _scopeFactory.CreateScope();
            var integrationsMgr = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingIntegrations>();
            var profiles = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>();

            var integrations = (await integrationsMgr.GetAllAsync()).Where(c => c.Enabled).ToList();
            // The aliases that reach the server now; none when it is not in the active profile.
            List<string>? reach = null;
            if (targetId.HasValue)
                reach = (await profiles.ActiveAliasesByTargetAsync()).TryGetValue(targetId.Value, out var found) ? found : new List<string>();

            if (integrationId.HasValue)
                integrations = integrations.Where(c => c.Id == integrationId.Value).ToList();
            else if (!all && reach != null)
                integrations = integrations.Where(c =>
                {
                    var bound = Service_Database_Manager_Models_ServingIntegrations.AliasesOf(c);
                    return reach.Count > 0 && (bound.Count == 0 || bound.Any(a => reach.Contains(a, StringComparer.OrdinalIgnoreCase)));
                }).ToList();
            else if (!all)
                return new List<PokeResult>();

            if (integrations.Count == 0) return new List<PokeResult>();

            // The alias a webhook is told about: the one this integration binds, of those that moved.
            string? AliasFor(Model_Models_ServingIntegration c)
            {
                if (reach == null || reach.Count == 0) return null;
                var bound = Service_Database_Manager_Models_ServingIntegrations.AliasesOf(c);
                return bound.FirstOrDefault(a => reach.Contains(a, StringComparer.OrdinalIgnoreCase)) ?? reach[0];
            }

            // The key a webhook presents. Optional: a server with no Integration key sends no header.
            var integrationKey = scope.ServiceProvider.GetService<Service_Lab_IntegrationKey>();
            var bearer = integrationKey == null ? null : await integrationKey.ResolveKeyAsync();
            var results = await Task.WhenAll(integrations.Select(c => PokeOneAsync(c, AliasFor(c), bearer)));
            foreach (var r in results)
                await integrationsMgr.RecordPokeAsync(r.IntegrationId, r.Message, r.Ok && !r.PullOnly);

            _log.LogInformation("[Serving] poked {N} integration(s) for {Alias}: {Results}",
                results.Length, reach == null ? "all" : string.Join(",", reach),
                string.Join("; ", results.Select(r => $"{r.Name}: {r.Message}")));
            return results.ToList();
        }

        // After a LOAD wrote a row (or a server or the active profile changed): poke only if the
        // contract version moved. A server outside the active profile has no contract and pokes nobody.
        public async Task PokeForTargetIfChangedAsync(int targetId, string requestedBy)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var targetsMgr = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();
                var contractSvc = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Contract>();

                var target = await targetsMgr.GetByIdAsync(targetId);
                if (target == null) return;
                var contract = await contractSvc.BuildAsync(targetId);
                if (contract == null) return;
                if (string.Equals(target.ContractVersion, contract.ContractVersion, StringComparison.Ordinal)) return;

                var results = await PokeAsync(targetId, null, false);

                target.ContractVersion = contract.ContractVersion;
                target.ContractPokedAt = DateTime.UtcNow;
                await targetsMgr.UpdateAsync(target);

                _log.LogInformation("[Serving] contract {Version} on {Alias} ({By}): {N} integration(s) poked",
                    contract.ContractVersion, target.Alias, requestedBy, results.Count);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[Serving] true-up push for model server {Target} failed", targetId);
            }
        }

        // A profile was activated: every integration is poked once, and each server of the new
        // profile is stamped with the version it carries now, so its next LOAD pokes only on a change.
        public async Task<List<PokeResult>> PokeAllForProfileAsync()
        {
            var results = await PokeAsync(null, null, true);
            using var scope = _scopeFactory.CreateScope();
            var targetsMgr = scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();
            var contractSvc = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Contract>();
            var profiles = scope.ServiceProvider.GetRequiredService<Service_Models_Serving_Profiles>();
            foreach (var targetId in (await profiles.ActiveAliasesByTargetAsync()).Keys)
            {
                var target = await targetsMgr.GetByIdAsync(targetId);
                var contract = await contractSvc.BuildAsync(targetId);
                if (target == null || contract == null) continue;
                target.ContractVersion = contract.ContractVersion;
                target.ContractPokedAt = DateTime.UtcNow;
                await targetsMgr.UpdateAsync(target);
            }
            return results;
        }

        private async Task<PokeResult> PokeOneAsync(Model_Models_ServingIntegration c, string? alias, string? bearer)
        {
            var poke = ParsePoke(c.PokeJson);
            var result = new PokeResult { IntegrationId = c.Id, Name = c.Name };
            try
            {
                switch (poke.Type)
                {
                    case "none":
                        result.PullOnly = true;
                        result.Ok = true;
                        result.Message = "pull-only (no poke)";
                        return result;

                    // A row the boot migration has not reached yet: ssh is gone, so it is pull-only.
                    case "ssh":
                        result.PullOnly = true;
                        result.Ok = true;
                        result.Message = "pull-only (ssh delivery is gone)";
                        return result;

                    case "webhook":
                        if (string.IsNullOrWhiteSpace(poke.Url)) throw new InvalidOperationException("webhook has no url");
                        // ⛔ Checked again here, before any request: the row may predate the allow-list.
                        var urlProblem = Service_Models_Serving_Guard.UrlProblem("url", poke.Url, _policy);
                        if (urlProblem != null) throw new InvalidOperationException(urlProblem);
                        var body = JsonSerializer.Serialize(new { machine = alias, alias });
                        using (var request = new HttpRequestMessage(
                                   poke.Method?.ToUpperInvariant() == "PUT" ? HttpMethod.Put : HttpMethod.Post, poke.Url!))
                        {
                            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                            if (!string.IsNullOrEmpty(bearer))
                                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
                            using var res = await _http.SendAsync(request);
                            result.Ok = res.IsSuccessStatusCode;
                            result.Message = result.Ok ? $"ok {(int)res.StatusCode}" : $"failed {(int)res.StatusCode}";
                        }
                        return result;

                    default:
                        throw new InvalidOperationException($"unknown poke type '{poke.Type}'");
                }
            }
            catch (Exception ex)
            {
                result.Ok = false;
                result.Message = $"failed: {ex.Message}";
                return result;
            }
        }

        private sealed record Poke(string Type, string? Url, string? Method);

        private static Poke ParsePoke(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new Poke("none", null, null);
            try
            {
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                string? S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                return new Poke(S("type") ?? "none", S("url"), S("method"));
            }
            catch (JsonException) { return new Poke("none", null, null); }
        }
    }
}
