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

using System.Reflection;
using System.Text.Json;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — the INTEGRATION TYPE CATALOG. Data, not code: one JSON file
    // (Resources/serving-integration-types.json) shipped inside the server, read once. A new app
    // type is a new entry there.
    public static class Service_Models_Serving_IntegrationTypes
    {
        public sealed class IntegrationType
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            // coding | chat | agent | dashboard | other
            public string Category { get; set; } = "other";
            // ssh | webhook | none - the delivery the Add dialog starts with.
            public string DefaultPoke { get; set; } = "none";
            // The contract fields an app of this type applies.
            public List<string> Uses { get; set; } = new();
            // Short Markdown shown when adding one: what to install on the destination.
            public string? Setup { get; set; }
        }

        public const string Custom = "custom";

        private static readonly Lazy<IReadOnlyList<IntegrationType>> Loaded = new(() =>
        {
            var assembly = typeof(Service_Models_Serving_IntegrationTypes).Assembly;
            var name = assembly.GetManifestResourceNames()
                .First(n => n.EndsWith("serving-integration-types.json", StringComparison.OrdinalIgnoreCase));
            using var stream = assembly.GetManifestResourceStream(name)!;
            return JsonSerializer.Deserialize<List<IntegrationType>>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                   ?? new List<IntegrationType>();
        });

        public static IReadOnlyList<IntegrationType> All => Loaded.Value;

        public static IntegrationType? Find(string? id) =>
            All.FirstOrDefault(t => t.Id.Equals((id ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

        // 'coding' for opencode; 'other' for an id the catalog does not hold.
        public static string CategoryOf(string? id) => Find(id)?.Category ?? "other";
    }
}
