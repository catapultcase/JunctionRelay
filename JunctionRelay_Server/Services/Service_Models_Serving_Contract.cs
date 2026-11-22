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

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JunctionRelayServer.Models;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — the SERVING CONTRACT an integration's true-up reads:
    // GET /api/serving/<alias>. The alias is the id an app binds to, resolved through the ACTIVE
    // profile to a model server; the capability block (window, streams, vision, reasoning)
    // changes with the checkpoint, which is why a true-up runs after a switch. ContractVersion
    // fingerprints the block so a switch that changes nothing an app must know about pokes nobody.
    public class Service_Models_Serving_Contract
    {
        private readonly Service_Database_Manager_Models_Serving _serving;
        private readonly Service_Database_Manager_Models_Catalog _catalog;
        private readonly Service_Database_Manager_Models_ServingJobs _jobs;
        private readonly Service_Models_Serving_Profiles _profiles;
        private readonly Service_Database_Manager_Models_ServingIntegrations _integrations;

        public Service_Models_Serving_Contract(
            Service_Database_Manager_Models_Serving serving,
            Service_Database_Manager_Models_Catalog catalog,
            Service_Database_Manager_Models_ServingJobs jobs,
            Service_Models_Serving_Profiles profiles,
            Service_Database_Manager_Models_ServingIntegrations integrations)
        {
            _integrations = integrations;
            _profiles = profiles;
            _serving = serving;
            _catalog = catalog;
            _jobs = jobs;
        }

        public sealed class Contract
        {
            public string Machine { get; set; } = "";
            // The alias asked for.
            public string Alias { get; set; } = "";
            // The model server's own alias, and the id its engine answers with (the same thing).
            public string Server { get; set; } = "";
            public string? Display { get; set; }
            public string ServedId { get; set; } = "";
            // The OTHER aliases that reach the same server in the active profile. Their slots are one pool.
            public List<string> SharedWith { get; set; } = new();
            // The active profile's name.
            public string Profile { get; set; } = "";
            public string? BaseUrl { get; set; }
            public string? Model { get; set; }
            public string? Quant { get; set; }
            public int? ContextTokens { get; set; }
            public int MaxTokens { get; set; } = 65536;
            public int? Slots { get; set; }
            public bool Vision { get; set; }
            public bool Reasoning { get; set; }
            public bool Censored { get; set; }
            public string Phase { get; set; } = "idle";
            public DateTime Updated { get; set; }
            public string ContractVersion { get; set; } = "";
        }

        // The contract for an alias (or a server id), through the active profile. Null + the
        // plain reason when the active profile does not map it.
        public async Task<(Contract? Contract, string? Error)> ForAliasAsync(string aliasOrId)
        {
            var (resolved, error) = await _profiles.ResolveAsync(aliasOrId);
            return resolved == null ? (null, error) : (await BuildAsync(resolved), null);
        }

        // The contract for a server under its own alias; null when it is not in the active profile.
        public async Task<Contract?> BuildAsync(int targetId) =>
            (await ForAliasAsync(targetId.ToString())).Contract;

        // contractVersion per alias of the active profile.
        public async Task<Dictionary<string, string>> VersionsAsync()
        {
            var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var resolved in await _profiles.ActiveAliasesAsync())
                versions[resolved.Alias] = (await BuildAsync(resolved)).ContractVersion;
            return versions;
        }

        // POST /api/serving/<alias>/applied: an integration says which contract version it applied.
        // Returns the HTTP status and the JSON body. The alias resolves through the active
        // profile; the integration is matched by its registry name, and a name that matches no
        // row is a 404 - a typo must not look like a successful true-up.
        public async Task<(int Status, object Body)> RecordAppliedAsync(string alias, string? integrationName, string? contractVersion)
        {
            var (resolved, error) = await _profiles.ResolveAsync(alias);
            if (resolved == null) return (404, new { error });

            var name = integrationName?.Trim() ?? "";
            var version = contractVersion?.Trim() ?? "";
            if (name.Length == 0 || version.Length == 0)
                return (400, new { error = "integration and contractVersion are required." });

            var integration = await _integrations.GetByNameAsync(name);
            if (integration == null) return (404, new { error = $"no integration named '{name}'." });

            var bound = Service_Database_Manager_Models_ServingIntegrations.AliasesOf(integration);
            if (bound.Count > 0 && !bound.Any(a => a.Equals(resolved.Alias, StringComparison.OrdinalIgnoreCase)))
                return (400, new { error = $"integration '{integration.Name}' does not bind {resolved.Alias}." });

            await _integrations.RecordAppliedAsync(integration.Id, resolved.Alias, version);

            var current = (await BuildAsync(resolved)).ContractVersion;
            return (200, new
            {
                ok = true,
                alias = resolved.Alias,
                integration = integration.Name,
                applied = version,
                current,
                status = current == version ? "trued up" : "pending"
            });
        }

        public async Task<Contract> BuildAsync(Service_Models_Serving_Profiles.Resolved resolved)
        {
            var target = resolved.Target;

            var rows = await _serving.GetAllAsync();
            var row = rows.FirstOrDefault(r => r.MachineId == target.MachineId && r.Status == "active" &&
                                               string.Equals(r.Alias, target.Alias, StringComparison.OrdinalIgnoreCase));
            Model_Models_CatalogEntry? entry = null;
            if (row != null) entry = await _catalog.GetByIdAsync(row.ModelId);

            var job = await _jobs.LatestForTargetAsync(target.Id);
            var phase = job != null && job.Action != "stage" &&
                        job.Phase is "queued" or "staging" or "loading" or "failed" or "stopped" or "cancelled"
                ? job.Phase
                : row != null ? "ready" : "idle";

            var (head, baseUrl, port, agentUrl) = Control(target.ControlJson);
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                // An agent's model API is on its own host: the agent's host, on the cluster port.
                var host = HeadHost(head) ?? (Uri.TryCreate(agentUrl, UriKind.Absolute, out var agent) ? agent.Host : null);
                var p = port ?? (Model_Models_ServingTarget.IsBoxDriven(target.Kind) ? 8888 : 8080);
                if (!string.IsNullOrWhiteSpace(host)) baseUrl = $"http://{host}:{p}/v1";
            }

            var updated = row?.UpdatedAt ?? job?.FinishedAt ?? DateTime.UtcNow;
            if (updated.Kind != DateTimeKind.Utc) updated = DateTime.SpecifyKind(updated, DateTimeKind.Utc);

            var contract = new Contract
            {
                Machine = resolved.Alias,
                Alias = resolved.Alias,
                Server = target.Alias,
                Display = target.DisplayName,
                ServedId = target.Alias,
                SharedWith = resolved.Aliases.Where(a => !a.Equals(resolved.Alias, StringComparison.OrdinalIgnoreCase)).ToList(),
                Profile = resolved.Profile.Name,
                BaseUrl = baseUrl,
                Model = entry?.Name,
                Quant = row?.Quant,
                ContextTokens = row?.ContextTokens,
                MaxTokens = 65536,
                Slots = row?.Slots,
                Vision = row?.Vision ?? false,
                Reasoning = row != null && !string.Equals(row.Thinking, "off", StringComparison.OrdinalIgnoreCase),
                Censored = CensoredOf(entry),
                Phase = phase,
                Updated = updated
            };
            contract.ContractVersion = VersionOf(contract);
            return contract;
        }

        public static string VersionOf(Contract c)
        {
            // Only the fields an app must know about; phase, time and the profile's name are not
            // the contract.
            var fields = new List<string>
            {
                c.Alias, c.ServedId, c.BaseUrl ?? "", c.Model ?? "", c.Quant ?? "",
                c.ContextTokens?.ToString() ?? "", c.MaxTokens.ToString(),
                c.Slots?.ToString() ?? "", c.Vision ? "1" : "0", c.Reasoning ? "1" : "0", c.Censored ? "1" : "0"
            };
            // ⛔ server and sharedWith join the fingerprint ONLY when they say something: an alias
            // that reaches its own server alone hashes exactly as it did before they existed, so
            // adding the fields poked nobody.
            if (c.SharedWith.Count > 0 || !string.Equals(c.Server, c.Alias, StringComparison.OrdinalIgnoreCase))
            {
                fields.Add(c.Server);
                fields.Add(string.Join(",", c.SharedWith.OrderBy(a => a, StringComparer.OrdinalIgnoreCase)));
            }
            var canonical = string.Join("|", fields);
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            return Convert.ToHexString(hash).ToLowerInvariant()[..16];
        }

        private static bool CensoredOf(Model_Models_CatalogEntry? entry)
        {
            if (entry == null) return true;
            try
            {
                var traits = JsonSerializer.Deserialize<List<string>>(entry.TraitsJson ?? "[]") ?? new List<string>();
                return !traits.Any(t => t.Equals("uncensored", StringComparison.OrdinalIgnoreCase)
                                     || t.Equals("abliterated", StringComparison.OrdinalIgnoreCase));
            }
            catch (JsonException) { return true; }
        }

        private static (string? Head, string? BaseUrl, int? Port, string? Url) Control(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return (null, null, null, null);
            try
            {
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                string? S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                int? I(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
                return (S("head"), S("baseUrl"), I("port"), S("url"));
            }
            catch (JsonException) { return (null, null, null, null); }
        }

        private static string? HeadHost(string? head)
        {
            if (string.IsNullOrWhiteSpace(head)) return null;
            var at = head.IndexOf('@');
            return at > 0 ? head[(at + 1)..] : head;
        }
    }
}
