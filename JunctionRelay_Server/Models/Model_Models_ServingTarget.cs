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

using System.Text.Json;
using System.Text.Json.Serialization;

namespace JunctionRelayServer.Models
{
    // Models module (MODELS) — a MODEL SERVER (the code still says "target"): anything that
    // serves one endpoint - one machine, or a head plus N workers.
    //
    // This is the row that makes the page a control instead of a record. It says HOW to reach a
    // box and WHICH driver speaks to it; what it serves is its Models_Serving row. Servers are
    // defined once and exist whether or not the active profile uses them.
    public class Model_Models_ServingTarget
    {
        public int Id { get; set; }

        // The HEAD: soft ref to Lab_Machines.Id, NO foreign key — the Lab module stays removable
        // as a unit. NULL = a box not tracked in Lab.
        public int? MachineId { get; set; }

        // The WORKERS of a cluster (0..N Lab machine ids), as the column stores them. A cluster
        // serves from its head and the workers only compute, so the serving row names the head;
        // this is what lets a query for any of its machines answer for the cluster.
        [JsonIgnore]
        public string? WorkerMachineIdsJson { get; set; }

        public List<int> WorkerMachineIds
        {
            get
            {
                if (string.IsNullOrWhiteSpace(WorkerMachineIdsJson)) return new List<int>();
                try { return JsonSerializer.Deserialize<List<int>>(WorkerMachineIdsJson!) ?? new List<int>(); }
                catch (JsonException) { return new List<int>(); }
            }
            set => WorkerMachineIdsJson = value == null || value.Count == 0 ? null : JsonSerializer.Serialize(value.Distinct().ToList());
        }

        // Head first, then the workers.
        public IEnumerable<int> AllMachineIds() =>
            (MachineId.HasValue ? new[] { MachineId.Value } : Array.Empty<int>()).Concat(WorkerMachineIds).Distinct();

        // The server's OWN alias: unique among all servers, the id its engine answers with, and
        // the alias that reaches it unless a profile says otherwise. Stable across every
        // checkpoint change: 'box-ab', 'workstation'.
        public string Alias { get; set; } = "";

        // What every picker shows: 'Sparks A+B'.
        public string? DisplayName { get; set; }

        // agent | llama-swap | static | tp-cluster (deprecated). The driver decides how a swap is issued.
        public string Kind { get; set; } = "static";

        // The driver's own block, as JSON — shape depends on Kind:
        //   agent:      { "url": "http://host:8790", "timeoutS": 2400, "port": 8888 } - the model server
        //               agent on the head (ModelServerAgent/CONTRACT.md); its host must be a Lab machine
        //               on record or on JR_SERVING_ALLOWED_HOSTS. Its key is stored encrypted on its own
        //               (Service_Models_ServerKeys), never in this block. 'port' (or 'baseUrl') is the
        //               model API the contract publishes; default the agent's host on 8888.
        //   llama-swap: { "baseUrl": "http://host:8080/v1", "port": 8080 } (host on JR_SERVING_ALLOWED_HOSTS)
        //   tp-cluster: DEPRECATED (SSH). { "head": "host", "workers": ["host", ...], "timeoutS": 2400 }
        //               head/workers must be a model server or a Lab machine on record; the swap
        //               script and key are server config (JR_SERVING_SCRIPT, JR_SERVING_SSH_KEY).
        //   static:     { "baseUrl": "..." } (nothing to swap)
        // Kept as JSON so a driver can grow without a schema change, and so no column is ever
        // a second copy of a value the block already holds.
        public string? ControlJson { get; set; }

        // false keeps the row as history / a box that is offline for good; the page hides it.
        public bool Enabled { get; set; } = true;

        // The contract version last pushed to the integrations, and when. A switch that leaves it
        // unchanged pokes nobody - the alias design's whole point.
        public string? ContractVersion { get; set; }
        public DateTime? ContractPokedAt { get; set; }

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        // DEPRECATED: a head driven over SSH. Replaced by AgentKind; removed with JR_SERVING_SSH_KEY.
        public const string ClusterKind = "tp-cluster";

        // A model server driven through its agent over HTTP (ModelServerAgent/CONTRACT.md).
        public const string AgentKind = "agent";

        // The kinds whose box can stage, roll back and report its presets and checkpoint cache.
        public static bool IsBoxDriven(string? kind) => kind == AgentKind || kind == ClusterKind;

        // 'tp-pair' was the kind's name while a cluster was always two; callers may still send it.
        public static string NormalizeKind(string? kind) =>
            string.IsNullOrWhiteSpace(kind) ? "static"
            : kind.Trim().Equals("tp-pair", StringComparison.OrdinalIgnoreCase) ? ClusterKind
            : kind.Trim();

        // {"worker":"host"} -> {"workers":["host"]}: the block's old single worker, in the new
        // list. Everything else in the block is kept as written. Not JSON = returned untouched.
        public static string? NormalizeControl(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return json;
            System.Text.Json.Nodes.JsonObject? root;
            try { root = System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject; }
            catch (JsonException) { return json; }
            if (root == null || !root.ContainsKey("worker")) return json;

            var old = root["worker"];
            root.Remove("worker");
            if (old is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var host) && !string.IsNullOrWhiteSpace(host))
            {
                if (root["workers"] is not System.Text.Json.Nodes.JsonArray list)
                {
                    list = new System.Text.Json.Nodes.JsonArray();
                    root["workers"] = list;
                }
                if (!list.Any(n => n is System.Text.Json.Nodes.JsonValue jv && jv.TryGetValue<string>(out var h) && h == host))
                    list.Add(host);
            }
            return root.ToJsonString();
        }
    }
}
