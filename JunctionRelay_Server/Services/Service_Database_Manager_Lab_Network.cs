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
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JunctionRelayServer.Services
{
    // Homelab module (LAB) — the network page: nodes, their ports and the links between ports. ONE copy of
    // the rules and of the port generator, used by the API and the MCP tools. See Model_Lab_Network.
    public class Service_Database_Manager_Lab_Network
    {
        private readonly IDbConnection _db;
        public Service_Database_Manager_Lab_Network(IDbConnection db) { _db = db; }

        // ── plans ───────────────────────────────────────────────────────────────────────────────
        // Which version of the page the list reads and the creates work on: 0 = Deployed, else a
        // Lab_Network_Plans row. Set per request (?plan= on the API, plan= on the MCP tools). Reads and
        // writes by id act on that row's own plan; a write into an archived plan is refused.
        public int Plan { get; set; }

        public async Task<int> PlanOfAsync(string kind, int id) => await _db.ExecuteScalarAsync<int?>(kind switch
        {
            "node" => "SELECT PlanId FROM Lab_Network_Nodes WHERE Id = @Id",
            "port" => "SELECT n.PlanId FROM Lab_Network_Ports p JOIN Lab_Network_Nodes n ON n.Id = p.NodeId WHERE p.Id = @Id",
            "link" => "SELECT n.PlanId FROM Lab_Network_Links l JOIN Lab_Network_Ports p ON p.Id = l.PortAId JOIN Lab_Network_Nodes n ON n.Id = p.NodeId WHERE l.Id = @Id",
            "zone" => "SELECT PlanId FROM Lab_Network_Zones WHERE Id = @Id",
            "vlan" => "SELECT PlanId FROM Lab_Network_Vlans WHERE Id = @Id",
            _ => throw new ArgumentException(kind),
        }, new { Id = id }) ?? 0;

        // Null when the plan can be written; else why not.
        public async Task<string?> ReadOnlyAsync(int planId)
        {
            if (planId == 0) return null;
            var status = await _db.ExecuteScalarAsync<string?>("SELECT Status FROM Lab_Network_Plans WHERE Id = @Id", new { Id = planId });
            return status == null ? $"No plan #{planId}." : status == "archived" ? "This plan is an archived Deployed page: read-only (deploy it to put it back, or copy it to a new plan)." : null;
        }
        private async Task WritableAsync(int planId) { if (await ReadOnlyAsync(planId) is string why) throw new InvalidOperationException(why); }
        private async Task WritableAsync(string kind, int id) => await WritableAsync(await PlanOfAsync(kind, id));

        public async Task<List<Model_Lab_NetworkPlan>> GetPlansAsync() =>
            (await _db.QueryAsync<Model_Lab_NetworkPlan>("SELECT * FROM Lab_Network_Plans ORDER BY Status DESC, Id")).ToList();

        public async Task<Model_Lab_NetworkPlan?> GetPlanAsync(int id) =>
            (await _db.QueryAsync<Model_Lab_NetworkPlan>("SELECT * FROM Lab_Network_Plans WHERE Id = @Id", new { Id = id })).FirstOrDefault();

        // By id or name, for the MCP tools; "" / "deployed" = 0.
        public async Task<(int? Id, string? Error)> FindPlanAsync(string? text)
        {
            var t = (text ?? "").Trim();
            if (t == "" || t.Equals("deployed", StringComparison.OrdinalIgnoreCase) || t == "0") return (0, null);
            var plans = await GetPlansAsync();
            if (int.TryParse(t.TrimStart('#'), out var id)) return plans.Any(p => p.Id == id) ? (id, null) : (null, $"No plan #{id}.");
            var hits = plans.Where(p => p.Name.Equals(t, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0) hits = plans.Where(p => p.Name.Contains(t, StringComparison.OrdinalIgnoreCase)).ToList();
            return hits.Count == 1 ? (hits[0].Id, null)
                : (null, hits.Count == 0 ? $"No plan matches '{t}' (plans: {string.Join(", ", plans.Select(p => $"#{p.Id} {p.Name}"))})." : $"'{t}' matches {string.Join(", ", hits.Select(p => $"#{p.Id} {p.Name}"))}.");
        }

        // A new draft plan, a copy of another version (Deployed by default): every node, port, link, zone,
        // VLAN, port VLAN and margin, with new ids. Lab records are shared, never copied.
        public async Task<int> CreatePlanAsync(string name, int fromPlan = 0)
        {
            var now = DateTime.UtcNow;
            using var tx = _db.BeginTransaction();
            try
            {
                var planId = await _db.ExecuteScalarAsync<int>(@"INSERT INTO Lab_Network_Plans (Name, Status, CreatedAt, UpdatedAt) VALUES (@Name, 'draft', @Now, @Now);
                    SELECT last_insert_rowid();", new { Name = name.Trim(), Now = now }, tx);
                await CopyPlanAsync(fromPlan, planId, tx);
                tx.Commit();
                return planId;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        private async Task CopyPlanAsync(int from, int to, IDbTransaction tx)
        {
            var nodeMap = new Dictionary<int, int>(); var portMap = new Dictionary<int, int>();
            var zoneMap = new Dictionary<int, int>(); var vlanMap = new Dictionary<int, int>();
            foreach (var id in await _db.QueryAsync<int>("SELECT Id FROM Lab_Network_Nodes WHERE PlanId = @P ORDER BY Id", new { P = from }, tx))
                nodeMap[id] = await _db.ExecuteScalarAsync<int>(@"INSERT INTO Lab_Network_Nodes (PlanId, MachineId, ComponentId, Label, PortsSpec, Status, SpaceId, X, Y, Notes, CreatedAt, UpdatedAt)
                    SELECT @To, MachineId, ComponentId, Label, PortsSpec, Status, SpaceId, X, Y, Notes, CreatedAt, UpdatedAt FROM Lab_Network_Nodes WHERE Id = @Id;
                    SELECT last_insert_rowid();", new { To = to, Id = id }, tx);
            foreach (var (oldNode, newNode) in nodeMap)
                foreach (var id in await _db.QueryAsync<int>("SELECT Id FROM Lab_Network_Ports WHERE NodeId = @N ORDER BY Id", new { N = oldNode }, tx))
                    portMap[id] = await _db.ExecuteScalarAsync<int>(@"INSERT INTO Lab_Network_Ports (NodeId, Name, Media, SpeedGb, Side, Position, ModuleComponentId, ModuleLabel, SourceComponentId, Notes, CreatedAt, UpdatedAt)
                        SELECT @N, Name, Media, SpeedGb, Side, Position, ModuleComponentId, ModuleLabel, SourceComponentId, Notes, CreatedAt, UpdatedAt FROM Lab_Network_Ports WHERE Id = @Id;
                        SELECT last_insert_rowid();", new { N = newNode, Id = id }, tx);
            foreach (var l in await _db.QueryAsync<Model_Lab_NetworkLink>("SELECT * FROM Lab_Network_Links ORDER BY Id", transaction: tx))
                if (portMap.TryGetValue(l.PortAId, out var a) && portMap.TryGetValue(l.PortBId, out var b))
                    await _db.ExecuteAsync(@"INSERT INTO Lab_Network_Links (PortAId, PortBId, Status, Notes, BendX, BendY, CreatedAt, UpdatedAt)
                        VALUES (@A, @B, @Status, @Notes, @BendX, @BendY, @CreatedAt, @UpdatedAt)", new { A = a, B = b, l.Status, l.Notes, l.BendX, l.BendY, l.CreatedAt, l.UpdatedAt }, tx);
            foreach (var id in await _db.QueryAsync<int>("SELECT Id FROM Lab_Network_Zones WHERE PlanId = @P ORDER BY Id", new { P = from }, tx))
                zoneMap[id] = await _db.ExecuteScalarAsync<int>(@"INSERT INTO Lab_Network_Zones (PlanId, Name, Kind, Notes, CreatedAt, UpdatedAt)
                    SELECT @To, Name, Kind, Notes, CreatedAt, UpdatedAt FROM Lab_Network_Zones WHERE Id = @Id;
                    SELECT last_insert_rowid();", new { To = to, Id = id }, tx);
            foreach (var (nodeId, zoneId) in await _db.QueryAsync<(int, int)>("SELECT NodeId, ZoneId FROM Lab_Network_ZoneNodes", transaction: tx))
                if (nodeMap.TryGetValue(nodeId, out var n) && zoneMap.TryGetValue(zoneId, out var z))
                    await _db.ExecuteAsync("INSERT OR REPLACE INTO Lab_Network_ZoneNodes (NodeId, ZoneId) VALUES (@N, @Z)", new { N = n, Z = z }, tx);
            foreach (var v in await _db.QueryAsync<Model_Lab_NetworkVlan>("SELECT * FROM Lab_Network_Vlans WHERE PlanId = @P ORDER BY Id", new { P = from }, tx))
                vlanMap[v.Id] = await _db.ExecuteScalarAsync<int>(@"INSERT INTO Lab_Network_Vlans (PlanId, Tag, Name, Color, Subnet, GatewayNodeId, Notes, CreatedAt, UpdatedAt)
                    VALUES (@To, @Tag, @Name, @Color, @Subnet, @Gw, @Notes, @CreatedAt, @UpdatedAt); SELECT last_insert_rowid();",
                    new { To = to, v.Tag, v.Name, v.Color, v.Subnet, Gw = v.GatewayNodeId is int g && nodeMap.TryGetValue(g, out var ng) ? ng : (int?)null, v.Notes, v.CreatedAt, v.UpdatedAt }, tx);
            foreach (var (portId, vlanId, tagged) in await _db.QueryAsync<(int, int, bool)>("SELECT PortId, VlanId, Tagged FROM Lab_Network_PortVlans", transaction: tx))
                if (portMap.TryGetValue(portId, out var pp) && vlanMap.TryGetValue(vlanId, out var vv))
                    await _db.ExecuteAsync("INSERT OR REPLACE INTO Lab_Network_PortVlans (PortId, VlanId, Tagged) VALUES (@P, @V, @T)", new { P = pp, V = vv, T = tagged }, tx);
            foreach (var m in await _db.QueryAsync<Model_Lab_NetworkMargin>("SELECT Key, GrowLeft, GrowTop, GrowRight, GrowBottom FROM Lab_Network_Margins WHERE PlanId = @P", new { P = from }, tx))
            {
                var key = m.Key.StartsWith("zone:") && int.TryParse(m.Key[5..], out var zid) ? (zoneMap.TryGetValue(zid, out var nz) ? $"zone:{nz}" : null) : m.Key;
                if (key != null)
                    await _db.ExecuteAsync(@"INSERT OR REPLACE INTO Lab_Network_Margins (PlanId, Key, GrowLeft, GrowTop, GrowRight, GrowBottom, UpdatedAt)
                        VALUES (@To, @Key, @GrowLeft, @GrowTop, @GrowRight, @GrowBottom, @Now)", new { To = to, Key = key, m.GrowLeft, m.GrowTop, m.GrowRight, m.GrowBottom, Now = DateTime.UtcNow }, tx);
            }
        }

        public async Task RenamePlanAsync(int id, string name) =>
            await _db.ExecuteAsync("UPDATE Lab_Network_Plans SET Name = @Name, UpdatedAt = @Now WHERE Id = @Id", new { Id = id, Name = name.Trim(), Now = DateTime.UtcNow });

        // A plan and everything on it (never Deployed).
        public async Task<bool> DeletePlanAsync(int id)
        {
            if (id == 0) return false;
            using var tx = _db.BeginTransaction();
            try
            {
                await DeletePlanRowsAsync(id, tx);
                var deleted = await _db.ExecuteAsync("DELETE FROM Lab_Network_Plans WHERE Id = @Id", new { Id = id }, tx) > 0;
                tx.Commit();
                return deleted;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        private async Task DeletePlanRowsAsync(int planId, IDbTransaction tx)
        {
            const string Ports = "SELECT p.Id FROM Lab_Network_Ports p JOIN Lab_Network_Nodes n ON n.Id = p.NodeId WHERE n.PlanId = @P";
            await _db.ExecuteAsync($"DELETE FROM Lab_Network_Links WHERE PortAId IN ({Ports}) OR PortBId IN ({Ports})", new { P = planId }, tx);
            await _db.ExecuteAsync($"DELETE FROM Lab_Network_PortVlans WHERE PortId IN ({Ports})", new { P = planId }, tx);
            await _db.ExecuteAsync("DELETE FROM Lab_Network_Ports WHERE NodeId IN (SELECT Id FROM Lab_Network_Nodes WHERE PlanId = @P)", new { P = planId }, tx);
            await _db.ExecuteAsync("DELETE FROM Lab_Network_ZoneNodes WHERE ZoneId IN (SELECT Id FROM Lab_Network_Zones WHERE PlanId = @P)", new { P = planId }, tx);
            foreach (var t in new[] { "Lab_Network_Zones", "Lab_Network_Vlans", "Lab_Network_Margins", "Lab_Network_Nodes" })
                await _db.ExecuteAsync($"DELETE FROM {t} WHERE PlanId = @P", new { P = planId }, tx);
        }

        // Deploy: the plan becomes the Deployed page and the old Deployed page is kept as an archived plan
        // (read-only; deploying it is the undo). Ids never change - only PlanIds move. Returns the archive's id.
        public async Task<int> DeployPlanAsync(int id)
        {
            var plan = await GetPlanAsync(id) ?? throw new InvalidOperationException($"No plan #{id}.");
            var now = DateTime.UtcNow;
            var components = (await _db.QueryAsync<int>("SELECT ComponentId FROM Lab_Network_Nodes WHERE ComponentId IS NOT NULL AND PlanId IN (0, @Id)", new { Id = id })).Distinct().ToList();
            int archive;
            using (var tx = _db.BeginTransaction())
            {
                try
                {
                    archive = await _db.ExecuteScalarAsync<int>(@"INSERT INTO Lab_Network_Plans (Name, Status, ArchivedAt, CreatedAt, UpdatedAt)
                        VALUES (@Name, 'archived', @Now, @Now, @Now); SELECT last_insert_rowid();",
                        new { Name = $"Deployed until {now.ToLocalTime():yyyy-MM-dd HH:mm}", Now = now }, tx);
                    foreach (var t in new[] { "Lab_Network_Nodes", "Lab_Network_Zones", "Lab_Network_Vlans", "Lab_Network_Margins" })
                    {
                        await _db.ExecuteAsync($"UPDATE {t} SET PlanId = @A WHERE PlanId = 0", new { A = archive }, tx);
                        await _db.ExecuteAsync($"UPDATE {t} SET PlanId = 0 WHERE PlanId = @Id", new { Id = id }, tx);
                    }
                    await _db.ExecuteAsync("DELETE FROM Lab_Network_Plans WHERE Id = @Id", new { Id = id }, tx);
                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
            foreach (var c in components) await SyncComponentStatusAsync(c);
            return archive;
        }

        public static readonly string[] Medias = { "rj45", "sfp", "sfp28", "qsfp", "other" };
        public static readonly string[] Sides = { "left", "right", "top", "bottom" };
        public static readonly string[] ZoneKinds = { "dmz", "untrusted" };
        private static readonly Regex HexColour = new(@"^#[0-9a-fA-F]{6}$");

        // ── the port spec grammar ───────────────────────────────────────────────────────────────
        // "4x RJ45 2.5G, 2x SFP+ 10G" - comma or semicolon separated; each part COUNT x MEDIA SPEED, with an
        // optional label in brackets that becomes the port name prefix: "1x RJ45 2.5G (onboard)".
        private static readonly Regex SpecPart = new(
            @"^\s*(\d+)\s*[x×]\s*(RJ-?45|SFP28|SFP\+|SFP|QSFP28|QSFP\+?)\s*(?:([\d.]+)\s*(G|M)(?:b(?:ps|it)?|bE)?)?\s*(?:\(([^)]*)\))?\s*$",
            RegexOptions.IgnoreCase);

        public record SpecGroup(int Count, string Media, double? SpeedGb, string? Label);

        // Null when the spec is empty; otherwise the groups, or the part it could not read.
        public static (List<SpecGroup> Groups, string? Error) ParseSpec(string? spec)
        {
            var groups = new List<SpecGroup>();
            if (string.IsNullOrWhiteSpace(spec)) return (groups, null);
            foreach (var raw in spec.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var m = SpecPart.Match(raw);
                if (!m.Success) return (groups, $"Cannot read '{raw.Trim()}' - write it as e.g. '4x RJ45 2.5G' or '2x SFP+ 10G'.");
                var media = m.Groups[2].Value.ToUpperInvariant() switch
                {
                    var s when s.StartsWith("RJ") => "rj45",
                    "SFP28" => "sfp28",
                    var s when s.StartsWith("QSFP") => "qsfp",
                    _ => "sfp",
                };
                double? speed = null;
                if (m.Groups[3].Success && double.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    speed = m.Groups[4].Value.Equals("M", StringComparison.OrdinalIgnoreCase) ? v / 1000.0 : v;
                groups.Add(new SpecGroup(int.Parse(m.Groups[1].Value), media, speed,
                    m.Groups[5].Success && !string.IsNullOrWhiteSpace(m.Groups[5].Value) ? m.Groups[5].Value.Trim() : null));
            }
            return (groups, null);
        }

        private static string SpeedText(double? gb) => gb is null ? "" : gb >= 1 ? $"{gb.Value.ToString("0.##", CultureInfo.InvariantCulture)}G" : $"{gb.Value * 1000:0}M";
        private static string MediaText(string media) => media switch { "sfp" => "SFP+", "sfp28" => "SFP28", "qsfp" => "QSFP", "rj45" => "RJ45", _ => "Port" };

        private static string? SpecOf(string? specJson)
        {
            if (string.IsNullOrWhiteSpace(specJson)) return null;
            try
            {
                using var doc = JsonDocument.Parse(specJson);
                return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("ports", out var p)
                       && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            }
            catch (JsonException) { return null; }
        }

        private class Source { public int? ComponentId { get; set; } public string? Spec { get; set; } }

        // What a node's ports should be, from the Lab: a placeholder's own list, a component's spec field, or a
        // machine's installed parts that carry one (its NICs and motherboard). Names count per media and speed
        // across the whole node, so two NICs give SFP+ 1..4, not two SFP+ 1s.
        public async Task<(List<Model_Lab_NetworkPort> Ports, string? Error)> PortsFromSpecAsync(Model_Lab_NetworkNode n)
        {
            var sources = new List<Source>();
            if (n.ComponentId.HasValue)
                sources.Add(new Source { ComponentId = n.ComponentId, Spec = SpecOf(await _db.ExecuteScalarAsync<string?>(
                    "SELECT SpecJson FROM Lab_Components WHERE Id = @Id", new { Id = n.ComponentId })) });
            else if (n.MachineId.HasValue)
                sources.AddRange((await _db.QueryAsync<(int Id, string? SpecJson)>(
                        "SELECT Id, SpecJson FROM Lab_Components WHERE CurrentMachineId = @M ORDER BY Id", new { M = n.MachineId }))
                    .Select(r => new Source { ComponentId = r.Id, Spec = SpecOf(r.SpecJson) })
                    .Where(s => !string.IsNullOrWhiteSpace(s.Spec)));
            else
                sources.Add(new Source { Spec = n.PortsSpec });

            var ports = new List<Model_Lab_NetworkPort>();
            var counters = new Dictionary<string, int>();
            var sideCount = new Dictionary<string, int>();
            foreach (var s in sources)
            {
                var (groups, error) = ParseSpec(s.Spec);
                if (error != null) return (ports, error);
                foreach (var g in groups)
                    for (int i = 0; i < g.Count; i++)
                    {
                        var key = g.Media == "rj45" ? $"rj45|{g.SpeedGb}|{g.Label}" : $"{g.Media}|{g.Label}";
                        counters[key] = counters.GetValueOrDefault(key) + 1;
                        var stem = g.Media == "rj45" ? (SpeedText(g.SpeedGb) is { Length: > 0 } st ? st : "RJ45") : MediaText(g.Media);
                        var name = $"{(g.Label != null ? g.Label + " " : "")}{stem}{(g.Media == "rj45" ? "-" : " ")}{counters[key]}";
                        // Machines draw their ports on top (toward the switch above); a switch puts cages on the
                        // right and copper along the bottom. Every port can be moved afterwards.
                        var side = n.MachineId.HasValue ? "top" : g.Media == "rj45" ? "bottom" : "right";
                        sideCount[side] = sideCount.GetValueOrDefault(side) + 1;
                        ports.Add(new Model_Lab_NetworkPort
                        {
                            NodeId = n.Id, Name = name, Media = g.Media, SpeedGb = g.SpeedGb,
                            Side = side, Position = sideCount[side], SourceComponentId = n.MachineId.HasValue ? s.ComponentId : null,
                        });
                    }
            }
            return (ports, null);
        }

        // ── reads ───────────────────────────────────────────────────────────────────────────────
        private class NodeRow : Model_Lab_NetworkNode
        {
            public string? MName { get; set; }
            public string? MOS { get; set; }
            public string? MRole { get; set; }
            public string? CName { get; set; }
            public string? CManufacturer { get; set; }
            public string? CModel { get; set; }
            public string? CType { get; set; }
            public int? CMachineId { get; set; }
            public bool MachineExists { get; set; }
            public bool ComponentExists { get; set; }
        }
        private class PlaceRow { public int SpaceId { get; set; } public string? SpaceName { get; set; } public int? MachineId { get; set; } public int? ComponentId { get; set; } public int? PositionU { get; set; } public int? HeightU { get; set; } }

        public async Task<List<Model_Lab_NetworkNode>> GetNodesAsync(int? id = null)
        {
            var rows = (await _db.QueryAsync<NodeRow>(@"
                SELECT n.*, m.Name AS MName, m.OS AS MOS, m.Role AS MRole,
                       c.Name AS CName, c.Manufacturer AS CManufacturer, c.Model AS CModel, c.Type AS CType, c.CurrentMachineId AS CMachineId,
                       (m.Id IS NOT NULL) AS MachineExists, (c.Id IS NOT NULL) AS ComponentExists
                FROM Lab_Network_Nodes n
                LEFT JOIN Lab_Machines m ON m.Id = n.MachineId
                LEFT JOIN Lab_Components c ON c.Id = n.ComponentId
                WHERE (@Id IS NULL AND n.PlanId = @Plan) OR n.Id = @Id
                ORDER BY n.Id", new { Id = id, Plan })).ToList();
            var places = (await _db.QueryAsync<PlaceRow>(@"
                SELECT p.SpaceId, s.Name AS SpaceName, p.MachineId, p.ComponentId, p.PositionU, p.HeightU
                FROM Lab_Placements p JOIN Lab_Spaces s ON s.Id = p.SpaceId")).ToList();
            var spaceRows = (await _db.QueryAsync<(int Id, string Name, int? ParentSpaceId)>("SELECT Id, Name, ParentSpaceId FROM Lab_Spaces")).ToDictionary(s => s.Id);
            var spaces = spaceRows.ToDictionary(kv => kv.Key, kv => kv.Value.Name);
            int TopOf(int id)
            {
                var seen = new HashSet<int>();
                while (spaceRows.TryGetValue(id, out var s) && s.ParentSpaceId is int p && spaceRows.ContainsKey(p) && seen.Add(id)) id = p;
                return id;
            }

            foreach (var r in rows)
            {
                PlaceRow? place = null;
                if (r.MachineId.HasValue)
                {
                    r.Missing = !r.MachineExists;
                    r.DisplayName = r.Label ?? r.MName ?? $"machine #{r.MachineId}";
                    r.RefLine = "machine" + string.Concat(new[] { r.MName != null && r.Label != null ? r.MName : null, r.MOS }
                        .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => " · " + s));
                    place = places.FirstOrDefault(p => p.MachineId == r.MachineId);
                }
                else if (r.ComponentId.HasValue)
                {
                    r.Missing = !r.ComponentExists;
                    var model = r.CName ?? string.Join(" ", new[] { r.CManufacturer, r.CModel }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    r.DisplayName = r.Label ?? (string.IsNullOrWhiteSpace(model) ? $"component #{r.ComponentId}" : model);
                    r.RefLine = $"component #{r.ComponentId}" + (r.Label != null && !string.IsNullOrWhiteSpace(model) ? $" · {model}" : "");
                    place = places.FirstOrDefault(p => p.ComponentId == r.ComponentId)
                            ?? (r.CMachineId.HasValue ? places.FirstOrDefault(p => p.MachineId == r.CMachineId) : null);
                }
                else
                {
                    r.DisplayName = r.Label ?? "placeholder";
                    r.RefLine = "placeholder · not in the Lab";
                }
                if (r.SpaceId.HasValue)
                {
                    r.ResolvedSpaceId = r.SpaceId;
                    r.ResolvedSpaceName = spaces.GetValueOrDefault(r.SpaceId.Value);
                }
                else if (place != null)
                {
                    r.ResolvedSpaceId = place.SpaceId;
                    r.ResolvedSpaceName = place.SpaceName;
                    if (place.PositionU.HasValue)
                        r.PlacementNote = place.HeightU is > 1 ? $"U{place.PositionU}-U{place.PositionU + place.HeightU - 1}" : $"U{place.PositionU}";
                }
                if (r.ResolvedSpaceId is int direct)
                {
                    var path = new List<int>();
                    for (int? at = direct; at is int a && spaceRows.TryGetValue(a, out var row) && !path.Contains(a); at = row.ParentSpaceId) path.Insert(0, a);
                    r.SpacePath = path;
                    var top = TopOf(direct);
                    r.FrameSpaceId = top;
                    r.FrameSpaceName = spaces.GetValueOrDefault(top);
                    if (top != direct) { r.SubSpaceId = direct; r.SubSpaceName = r.ResolvedSpaceName; }
                }
            }
            return rows.Cast<Model_Lab_NetworkNode>().ToList();
        }

        public async Task<Model_Lab_NetworkNode?> GetNodeAsync(int id) => (await GetNodesAsync(id)).FirstOrDefault();

        public async Task<List<Model_Lab_NetworkPort>> GetPortsAsync(int? nodeId = null) =>
            await WithVlansAsync((await _db.QueryAsync<Model_Lab_NetworkPort>(@"
                SELECT p.*,
                       COALESCE(mc.Name, TRIM(COALESCE(mc.Manufacturer, '') || ' ' || COALESCE(mc.Model, ''))) AS ModuleName,
                       COALESCE(sc.Name, TRIM(COALESCE(sc.Manufacturer, '') || ' ' || COALESCE(sc.Model, ''))) AS SourceName
                FROM Lab_Network_Ports p
                LEFT JOIN Lab_Components mc ON mc.Id = p.ModuleComponentId
                LEFT JOIN Lab_Components sc ON sc.Id = p.SourceComponentId
                WHERE (@NodeId IS NULL AND p.NodeId IN (SELECT Id FROM Lab_Network_Nodes WHERE PlanId = @Plan)) OR p.NodeId = @NodeId
                ORDER BY p.NodeId, p.Side, p.Position, p.Id", new { NodeId = nodeId, Plan })).ToList());

        public async Task<Model_Lab_NetworkPort?> GetPortAsync(int id) =>
            (await WithVlansAsync((await _db.QueryAsync<Model_Lab_NetworkPort>("SELECT * FROM Lab_Network_Ports WHERE Id = @Id", new { Id = id })).ToList())).FirstOrDefault();

        // Each port's VLANs from Lab_Network_PortVlans (one read for the lot).
        private async Task<List<Model_Lab_NetworkPort>> WithVlansAsync(List<Model_Lab_NetworkPort> ports)
        {
            var rows = (await _db.QueryAsync<(int PortId, int VlanId, bool Tagged)>("SELECT PortId, VlanId, Tagged FROM Lab_Network_PortVlans ORDER BY VlanId"))
                .ToLookup(r => r.PortId);
            foreach (var p in ports)
            {
                p.UntaggedVlanId = rows[p.Id].Where(r => !r.Tagged).Select(r => (int?)r.VlanId).FirstOrDefault();
                p.TaggedVlanIds = rows[p.Id].Where(r => r.Tagged).Select(r => r.VlanId).ToList();
            }
            return ports;
        }

        public async Task<List<Model_Lab_NetworkLink>> GetLinksAsync() =>
            (await _db.QueryAsync<Model_Lab_NetworkLink>(@"SELECT l.* FROM Lab_Network_Links l
                JOIN Lab_Network_Ports p ON p.Id = l.PortAId JOIN Lab_Network_Nodes n ON n.Id = p.NodeId
                WHERE n.PlanId = @Plan ORDER BY l.Id", new { Plan })).ToList();

        public async Task<Model_Lab_NetworkLink?> GetLinkAsync(int id) =>
            (await _db.QueryAsync<Model_Lab_NetworkLink>("SELECT * FROM Lab_Network_Links WHERE Id = @Id", new { Id = id })).FirstOrDefault();

        public async Task<Model_Lab_NetworkGraph> GetGraphAsync()
        {
            var g = new Model_Lab_NetworkGraph { PlanId = Plan, ReadOnly = await ReadOnlyAsync(Plan) != null, Nodes = await GetNodesAsync(), Ports = await GetPortsAsync(), Links = await GetLinksAsync(), Zones = await GetZonesAsync(), Vlans = await GetVlansAsync(),
                Margins = (await _db.QueryAsync<Model_Lab_NetworkMargin>("SELECT Key, GrowLeft, GrowTop, GrowRight, GrowBottom FROM Lab_Network_Margins WHERE PlanId = @Plan", new { Plan })).ToList(),
                Spaces = (await _db.QueryAsync<Model_Lab_NetworkSpace>("SELECT Id, Name, Kind, ParentSpaceId, HeightU, WidthInches FROM Lab_Spaces")).ToList() };
            var ports = g.Ports.ToDictionary(p => p.Id);
            var nodes = g.Nodes.ToDictionary(n => n.Id);
            string Where(Model_Lab_NetworkPort p) => $"{(nodes.TryGetValue(p.NodeId, out var n) ? n.DisplayName : $"node #{p.NodeId}")} {p.Name}";
            foreach (var l in g.Links)
            {
                if (!ports.TryGetValue(l.PortAId, out var a) || !ports.TryGetValue(l.PortBId, out var b)) continue;
                l.SpeedGb = a.SpeedGb.HasValue && b.SpeedGb.HasValue ? Math.Min(a.SpeedGb.Value, b.SpeedGb.Value) : a.SpeedGb ?? b.SpeedGb;
                if (a.SpeedGb.HasValue && b.SpeedGb.HasValue && a.SpeedGb != b.SpeedGb)
                    g.Checks.Add(new() { Level = "warn", Text = $"{Where(a)} ({SpeedText(a.SpeedGb)}) to {Where(b)} ({SpeedText(b.SpeedGb)}) runs at {SpeedText(l.SpeedGb)}." });
                if (l.Status == "live" && ((nodes.GetValueOrDefault(a.NodeId)?.Status == "planned") || (nodes.GetValueOrDefault(b.NodeId)?.Status == "planned")))
                    g.Checks.Add(new() { Level = "warn", Text = $"Link #{l.Id} is live but touches a planned device." });
            }
            foreach (var n in g.Nodes.Where(n => n.Missing))
                g.Checks.Add(new() { Level = "warn", Text = $"{n.DisplayName}: its Lab record is gone (node #{n.Id})." });
            foreach (var n in g.Nodes.Where(n => !n.Missing && !g.Ports.Any(p => p.NodeId == n.Id)))
                g.Checks.Add(new() { Level = "info", Text = $"{n.DisplayName} has no ports yet: set the 'ports' spec field on its record (or its NICs) and sync, or add ports by hand." });
            foreach (var z in g.Zones.Where(z => z.NodeIds.Count == 0))
                g.Checks.Add(new() { Level = "info", Text = $"Zone {z.Name} has no devices yet, so it is not drawn." });
            var planned = g.Links.Count(l => l.Status == "planned");
            if (planned > 0) g.Checks.Add(new() { Level = "info", Text = $"{planned} planned link{(planned > 1 ? "s" : "")}." });
            var modules = g.Ports.Count(p => p.Media is "sfp" or "sfp28" && (p.ModuleComponentId.HasValue || p.ModuleLabel != null));
            if (g.Links.Count > 0 && !g.Checks.Any(c => c.Level == "warn"))
                g.Checks.Add(new() { Level = "ok", Text = $"Every link runs at both ends' speed{(modules > 0 ? $"; {modules} cage{(modules > 1 ? "s" : "")} hold a module" : "")}." });
            g.VlanProblems = FindVlanProblems(g);
            foreach (var p in g.VlanProblems) g.Checks.Add(new() { Level = "warn", Text = p.Text });
            foreach (var v in g.Vlans.Where(v => !g.Ports.Any(p => Carries(p, v.Id))))
                g.Checks.Add(new() { Level = "info", Text = $"VLAN {v.Tag} ({v.Name}) is on no port yet: lay it with VLAN path, or set it on each port." });
            return g;
        }

        // ── VLANs ──────────────────────────────────────────────────────────────────────────────
        // Stored per port; a link carries a VLAN when both ends do. Every rule here works on a graph already
        // read, so the page, the API and the MCP tools see the same paths and the same gaps.
        public async Task<List<Model_Lab_NetworkVlan>> GetVlansAsync() =>
            (await _db.QueryAsync<Model_Lab_NetworkVlan>("SELECT * FROM Lab_Network_Vlans WHERE PlanId = @Plan ORDER BY Tag", new { Plan })).ToList();

        public async Task<Model_Lab_NetworkVlan?> GetVlanAsync(int id) =>
            (await _db.QueryAsync<Model_Lab_NetworkVlan>("SELECT * FROM Lab_Network_Vlans WHERE Id = @Id", new { Id = id })).FirstOrDefault();

        // By tag ("30") or name, for the MCP tools.
        public async Task<List<Model_Lab_NetworkVlan>> FindVlansAsync(string text)
        {
            var t = text.Trim();
            var all = await GetVlansAsync();
            if (int.TryParse(t, out var tag)) return all.Where(v => v.Tag == tag).ToList();
            var exact = all.Where(v => v.Name.Equals(t, StringComparison.OrdinalIgnoreCase)).ToList();
            return exact.Count > 0 ? exact : all.Where(v => v.Name.Contains(t, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        public async Task<string?> InvalidVlanAsync(Model_Lab_NetworkVlan v)
        {
            if (v.Tag is < 1 or > 4094) return "A VLAN tag is 1 to 4094.";
            if (string.IsNullOrWhiteSpace(v.Name)) return "A VLAN needs a name.";
            if (!HexColour.IsMatch(v.Color ?? "")) return "Colour must be #rrggbb.";
            var plan = v.Id > 0 ? await PlanOfAsync("vlan", v.Id) : Plan;
            if (await ReadOnlyAsync(plan) is string ro) return ro;
            if (await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Lab_Network_Vlans WHERE Tag = @Tag AND Id <> @Id AND PlanId = @P", new { v.Tag, v.Id, P = plan }) > 0)
                return $"VLAN {v.Tag} already exists.";
            if (v.GatewayNodeId.HasValue && await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Lab_Network_Nodes WHERE Id = @Id AND PlanId = @P", new { Id = v.GatewayNodeId, P = plan }) == 0)
                return $"No network node with id {v.GatewayNodeId} for the gateway.";
            return null;
        }

        public async Task<int> CreateVlanAsync(Model_Lab_NetworkVlan v)
        {
            v.CreatedAt = v.UpdatedAt = DateTime.UtcNow;
            v.PlanId = Plan;
            await WritableAsync(Plan);
            return await _db.ExecuteScalarAsync<int>(@"
                INSERT INTO Lab_Network_Vlans (PlanId, Tag, Name, Color, Subnet, GatewayNodeId, Notes, CreatedAt, UpdatedAt)
                VALUES (@PlanId, @Tag, @Name, @Color, @Subnet, @GatewayNodeId, @Notes, @CreatedAt, @UpdatedAt);
                SELECT last_insert_rowid();", v);
        }

        public async Task UpdateVlanAsync(Model_Lab_NetworkVlan v)
        {
            await WritableAsync("vlan", v.Id);
            v.UpdatedAt = DateTime.UtcNow;
            await _db.ExecuteAsync(@"UPDATE Lab_Network_Vlans SET Tag = @Tag, Name = @Name, Color = @Color, Subnet = @Subnet,
                GatewayNodeId = @GatewayNodeId, Notes = @Notes, UpdatedAt = @UpdatedAt WHERE Id = @Id", v);
        }

        // A VLAN goes from every port with it.
        public async Task<bool> DeleteVlanAsync(int id)
        {
            await WritableAsync("vlan", id);
            using var tx = _db.BeginTransaction();
            try
            {
                await _db.ExecuteAsync("DELETE FROM Lab_Network_PortVlans WHERE VlanId = @Id", new { Id = id }, tx);
                var deleted = await _db.ExecuteAsync("DELETE FROM Lab_Network_Vlans WHERE Id = @Id", new { Id = id }, tx) > 0;
                tx.Commit();
                return deleted;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        public async Task<string?> InvalidPortVlansAsync(Model_Lab_NetworkPortVlans m)
        {
            if (m.UntaggedVlanId is int u && m.TaggedVlanIds.Contains(u)) return "A port carries a VLAN untagged or tagged, not both.";
            if (m.TaggedVlanIds.Count != m.TaggedVlanIds.Distinct().Count()) return "A tagged VLAN is listed twice.";
            if (await ReadOnlyAsync(Plan) is string ro) return ro;
            var known = (await _db.QueryAsync<int>("SELECT Id FROM Lab_Network_Vlans WHERE PlanId = @Plan", new { Plan })).ToHashSet();
            var unknown = m.TaggedVlanIds.Concat(m.UntaggedVlanId is int u2 ? new[] { u2 } : Array.Empty<int>()).Where(id => !known.Contains(id)).ToList();
            return unknown.Count > 0 ? $"No VLAN with id {string.Join(", ", unknown)}." : null;
        }

        // Replaces the port's VLANs.
        public async Task SetPortVlansAsync(int portId, Model_Lab_NetworkPortVlans m, IDbTransaction? tx = null)
        {
            await _db.ExecuteAsync("DELETE FROM Lab_Network_PortVlans WHERE PortId = @PortId", new { PortId = portId }, tx);
            if (m.UntaggedVlanId is int u)
                await _db.ExecuteAsync("INSERT INTO Lab_Network_PortVlans (PortId, VlanId, Tagged) VALUES (@PortId, @VlanId, 0)", new { PortId = portId, VlanId = u }, tx);
            foreach (var t in m.TaggedVlanIds.Distinct())
                await _db.ExecuteAsync("INSERT INTO Lab_Network_PortVlans (PortId, VlanId, Tagged) VALUES (@PortId, @VlanId, 1)", new { PortId = portId, VlanId = t }, tx);
        }

        public static bool Carries(Model_Lab_NetworkPort p, int vlanId) => p.UntaggedVlanId == vlanId || p.TaggedVlanIds.Contains(vlanId);
        public static string? ModeOf(Model_Lab_NetworkPort p, int vlanId) => p.UntaggedVlanId == vlanId ? "untagged" : p.TaggedVlanIds.Contains(vlanId) ? "tagged" : null;

        // Breadth-first from one device over the links that pass `use`: each device reached, with the device and
        // link it was reached by (the start has neither). Ties go to the lower link id, so a path is stable.
        public static Dictionary<int, (int? From, int? LinkId)> Reach(Model_Lab_NetworkGraph g, int start, Func<Model_Lab_NetworkLink, bool> use)
        {
            var ports = g.Ports.ToDictionary(p => p.Id);
            var adj = new Dictionary<int, List<(int To, int LinkId)>>();
            foreach (var l in g.Links.Where(use).OrderBy(l => l.Id))
            {
                if (!ports.TryGetValue(l.PortAId, out var a) || !ports.TryGetValue(l.PortBId, out var b)) continue;
                (adj.TryGetValue(a.NodeId, out var la) ? la : adj[a.NodeId] = new()).Add((b.NodeId, l.Id));
                (adj.TryGetValue(b.NodeId, out var lb) ? lb : adj[b.NodeId] = new()).Add((a.NodeId, l.Id));
            }
            var seen = new Dictionary<int, (int? From, int? LinkId)> { [start] = (null, null) };
            var queue = new Queue<int>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                var at = queue.Dequeue();
                foreach (var (to, linkId) in adj.GetValueOrDefault(at) ?? new())
                    if (seen.TryAdd(to, (at, linkId))) queue.Enqueue(to);
            }
            return seen;
        }

        public static Func<Model_Lab_NetworkLink, bool> CarriesLink(Model_Lab_NetworkGraph g, int vlanId)
        {
            var ports = g.Ports.ToDictionary(p => p.Id);
            return l => ports.TryGetValue(l.PortAId, out var a) && ports.TryGetValue(l.PortBId, out var b) && Carries(a, vlanId) && Carries(b, vlanId);
        }

        // The gaps: a link that carries a VLAN at one end only, or tagged at one end and untagged at the other,
        // two different untagged VLANs on one link, a gateway that carries its VLAN on no port, and a device on
        // a VLAN that no chain of links carrying it joins to the gateway. Each names the fix in MCP tool terms.
        public static List<Model_Lab_NetworkProblem> FindVlanProblems(Model_Lab_NetworkGraph g)
        {
            var problems = new List<Model_Lab_NetworkProblem>();
            if (g.Vlans.Count == 0) return problems;
            var ports = g.Ports.ToDictionary(p => p.Id);
            var nodes = g.Nodes.ToDictionary(n => n.Id);
            var vlans = g.Vlans.ToDictionary(v => v.Id);
            string Dev(int nodeId) => nodes.TryGetValue(nodeId, out var n) ? n.DisplayName ?? $"node #{nodeId}" : $"node #{nodeId}";
            string Where(Model_Lab_NetworkPort p) => $"{Dev(p.NodeId)} {p.Name} (port #{p.Id})";
            string V(int id) => vlans.TryGetValue(id, out var v) ? $"VLAN {v.Tag} ({v.Name})" : $"VLAN #{id}";
            string Tag(int id) => vlans.TryGetValue(id, out var v) ? v.Tag.ToString() : $"#{id}";
            foreach (var l in g.Links)
            {
                if (!ports.TryGetValue(l.PortAId, out var a) || !ports.TryGetValue(l.PortBId, out var b)) continue;
                // two access ends on different VLANs: the native VLAN does not match
                if (a.UntaggedVlanId is int ua && b.UntaggedVlanId is int ub && ua != ub)
                {
                    problems.Add(new() { Kind = "vlan", LinkIds = new() { l.Id }, PortIds = new() { a.Id, b.Id },
                        Text = $"Link #{l.Id}: {Where(a)} is untagged on {V(ua)}, {Where(b)} on {V(ub)} - the two ends disagree.",
                        Fix = $"lab_set_network_port id={b.Id} untaggedVlan={Tag(ua)} (or id={a.Id} untaggedVlan={Tag(ub)})" });
                    continue;
                }
                foreach (var vid in a.TaggedVlanIds.Concat(b.TaggedVlanIds).Append(a.UntaggedVlanId ?? 0).Append(b.UntaggedVlanId ?? 0).Where(v => v != 0).Distinct())
                {
                    var (ma, mb) = (ModeOf(a, vid), ModeOf(b, vid));
                    if (ma != null && mb != null && ma != mb)
                    {
                        var (u, t) = ma == "untagged" ? (a, b) : (b, a);
                        problems.Add(new() { Kind = "vlan", LinkIds = new() { l.Id }, PortIds = new() { a.Id, b.Id },
                            Text = $"Link #{l.Id}: {V(vid)} is untagged at {Where(u)} but tagged at {Where(t)} - frames would not match.",
                            Fix = $"tagged between switches: lab_set_network_port id={u.Id} untaggedVlan=\"\" addTagged={Tag(vid)}; untagged to a host: lab_set_network_port id={t.Id} untaggedVlan={Tag(vid)}" });
                    }
                    else if (ma == null || mb == null)
                    {
                        var (has, lacks, mode) = ma != null ? (a, b, ma) : (b, a, mb!);
                        problems.Add(new() { Kind = "vlan", LinkIds = new() { l.Id }, PortIds = new() { has.Id, lacks.Id },
                            Text = $"{Where(has)} carries {V(vid)} {mode}, but {Where(lacks)} at the other end of link #{l.Id} does not.",
                            Fix = mode == "untagged" ? $"lab_set_network_port id={lacks.Id} untaggedVlan={Tag(vid)}" : $"lab_set_network_port id={lacks.Id} addTagged={Tag(vid)}" });
                    }
                }
            }
            foreach (var v in g.Vlans.Where(v => v.GatewayNodeId.HasValue && nodes.ContainsKey(v.GatewayNodeId.Value)))
            {
                var gw = v.GatewayNodeId!.Value;
                var on = g.Ports.Where(p => Carries(p, v.Id)).Select(p => p.NodeId).Distinct().ToList();
                if (on.Count == 0) continue;
                if (!on.Contains(gw))
                {
                    problems.Add(new() { Kind = "vlan", NodeIds = new() { gw },
                        Text = $"{V(v.Id)}: its gateway {Dev(gw)} carries it on no port.",
                        Fix = $"lab_set_network_port id=<{Dev(gw)}'s LAN port> addTagged={v.Tag}, or lab_vlan_path vlan={v.Tag} to=<its devices>" });
                    continue;
                }
                var reached = Reach(g, gw, CarriesLink(g, v.Id));
                foreach (var n in on.Where(n => !reached.ContainsKey(n)))
                    problems.Add(new() { Kind = "vlan", NodeIds = new() { n },
                        Text = $"{Dev(n)} is on {V(v.Id)}, but no chain of links carrying it joins it to the gateway {Dev(gw)}.",
                        Fix = $"lab_vlan_path vlan={v.Tag} to={n} (a dry run lists the ports to set)" });
            }
            return problems;
        }

        // Lays a VLAN from one device to others along the shortest link path to each (live or planned links):
        // tagged on every link between, untagged on the last hop to an end device unless tagged. A link on two
        // paths in different roles is a trunk. Nothing is written while a port would lose another untagged VLAN.
        public async Task<Model_Lab_NetworkVlanPathResult> VlanPathAsync(int vlanId, Model_Lab_NetworkVlanPath req)
        {
            var g = await GetGraphAsync();
            var r = new Model_Lab_NetworkVlanPathResult();
            var vlan = g.Vlans.FirstOrDefault(v => v.Id == vlanId);
            if (vlan == null) { r.Error = $"No VLAN with id {vlanId}."; return r; }
            var nodes = g.Nodes.ToDictionary(n => n.Id);
            var ports = g.Ports.ToDictionary(p => p.Id);
            var links = g.Links.ToDictionary(l => l.Id);
            string Dev(int id) => nodes.TryGetValue(id, out var n) ? n.DisplayName ?? $"node #{id}" : $"node #{id}";
            if (!nodes.ContainsKey(req.FromNodeId)) { r.Error = $"No network node with id {req.FromNodeId} to start from."; return r; }
            if (req.ToNodeIds.Count == 0) { r.Error = "Pick at least one end device."; return r; }
            var reach = Reach(g, req.FromNodeId, _ => true);
            var role = new Dictionary<int, bool>();     // link id -> true when it is the last hop to an end device
            foreach (var to in req.ToNodeIds.Distinct())
            {
                if (!nodes.ContainsKey(to)) { r.Error = $"No network node with id {to}."; return r; }
                if (to == req.FromNodeId) { r.Error = $"{Dev(to)} is where the path starts."; return r; }
                if (!reach.ContainsKey(to))
                {
                    var theirs = Reach(g, to, _ => true).Keys.Where(k => k != to).Select(Dev).Take(8).ToList();
                    var ours = reach.Keys.Where(k => k != req.FromNodeId).Select(Dev).Take(8).ToList();
                    r.Error = theirs.Count == 0
                        ? $"No path from {Dev(req.FromNodeId)} to {Dev(to)}: {Dev(to)} has no links - connect it first (lab_connect)."
                        : $"No path from {Dev(req.FromNodeId)} to {Dev(to)}: {Dev(to)}'s links reach only {string.Join(", ", theirs)}, and no link joins those to " +
                          $"{Dev(req.FromNodeId)}{(ours.Count > 0 ? $" or what it reaches ({string.Join(", ", ours)})" : "")}.";
                    return r;
                }
                var last = true;
                for (int at = to; reach[at].From is int prev; at = prev)
                {
                    var lid = reach[at].LinkId!.Value;
                    role[lid] = role.TryGetValue(lid, out var was) ? was && last : last;
                    last = false;
                    if (!r.NodeIds.Contains(at)) r.NodeIds.Add(at);
                }
            }
            r.NodeIds.Insert(0, req.FromNodeId);
            r.LinkIds = role.Keys.OrderBy(id => id).ToList();
            foreach (var (lid, end) in role.OrderBy(x => x.Key))
                foreach (var pid in new[] { links[lid].PortAId, links[lid].PortBId })
                {
                    if (!ports.TryGetValue(pid, out var p)) continue;
                    var mode = end && !req.Tagged ? "untagged" : "tagged";
                    var cur = ModeOf(p, vlanId);
                    var where = $"{Dev(p.NodeId)} {p.Name} (port #{p.Id})";
                    if (mode == "untagged" && p.UntaggedVlanId is int other && other != vlanId)
                    {
                        var o = g.Vlans.FirstOrDefault(v => v.Id == other);
                        r.Conflicts.Add($"{where} is untagged on VLAN {o?.Tag.ToString() ?? $"#{other}"} ({o?.Name}) - change it first, or lay the path tagged.");
                        continue;
                    }
                    var change = cur == mode ? "none" : cur != null ? "mode" : "add";
                    r.Ports.Add(new() { PortId = p.Id, Mode = mode, Change = change,
                        Text = $"{where}: {mode} {vlan.Tag}{(change == "none" ? " (already)" : change == "mode" ? $" (was {cur})" : "")}" });
                }
            if (!req.Apply || r.Conflicts.Count > 0) return r;
            await WritableAsync("vlan", vlanId);
            using (var tx = _db.BeginTransaction())
            {
                try
                {
                    foreach (var c in r.Ports.Where(c => c.Change != "none"))
                    {
                        var p = ports[c.PortId];
                        var m = new Model_Lab_NetworkPortVlans { UntaggedVlanId = p.UntaggedVlanId, TaggedVlanIds = p.TaggedVlanIds.ToList() };
                        if (c.Mode == "untagged") { m.UntaggedVlanId = vlanId; m.TaggedVlanIds.Remove(vlanId); }
                        else { if (m.UntaggedVlanId == vlanId) m.UntaggedVlanId = null; if (!m.TaggedVlanIds.Contains(vlanId)) m.TaggedVlanIds.Add(vlanId); }
                        await SetPortVlansAsync(p.Id, m, tx);
                    }
                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
            r.Applied = true;
            return r;
        }

        // ── zones ──────────────────────────────────────────────────────────────────────────────
        public async Task<List<Model_Lab_NetworkZone>> GetZonesAsync()
        {
            var zones = (await _db.QueryAsync<Model_Lab_NetworkZone>("SELECT * FROM Lab_Network_Zones WHERE PlanId = @Plan ORDER BY Name, Id", new { Plan })).ToList();
            var members = (await _db.QueryAsync<(int NodeId, int ZoneId)>("SELECT NodeId, ZoneId FROM Lab_Network_ZoneNodes ORDER BY NodeId")).ToList();
            foreach (var z in zones) z.NodeIds = members.Where(m => m.ZoneId == z.Id).Select(m => m.NodeId).ToList();
            return zones;
        }

        public async Task<Model_Lab_NetworkZone?> GetZoneAsync(int id)
        {
            var z = (await _db.QueryAsync<Model_Lab_NetworkZone>("SELECT * FROM Lab_Network_Zones WHERE Id = @Id", new { Id = id })).FirstOrDefault();
            if (z != null) z.NodeIds = (await _db.QueryAsync<int>("SELECT NodeId FROM Lab_Network_ZoneNodes WHERE ZoneId = @Id ORDER BY NodeId", new { Id = id })).ToList();
            return z;
        }

        public async Task<string?> InvalidZoneAsync(Model_Lab_NetworkZone z)
        {
            if (string.IsNullOrWhiteSpace(z.Name)) return "A zone needs a name.";
            if (!ZoneKinds.Contains(z.Kind)) return $"Kind must be one of: {string.Join(", ", ZoneKinds)}.";
            if (z.NodeIds.Count != z.NodeIds.Distinct().Count()) return "A device is listed twice.";
            var plan = z.Id > 0 ? await PlanOfAsync("zone", z.Id) : Plan;
            if (await ReadOnlyAsync(plan) is string ro) return ro;
            var known = (await _db.QueryAsync<int>("SELECT Id FROM Lab_Network_Nodes WHERE PlanId = @P", new { P = plan })).ToHashSet();
            var unknown = z.NodeIds.Where(id => !known.Contains(id)).ToList();
            return unknown.Count > 0 ? $"No network node with id {string.Join(", ", unknown)}." : null;
        }

        // Saving a zone replaces its device list; a device taken into it leaves any other zone.
        private async Task SetZoneNodesAsync(int zoneId, List<int> nodeIds, IDbTransaction tx)
        {
            await _db.ExecuteAsync("DELETE FROM Lab_Network_ZoneNodes WHERE ZoneId = @ZoneId", new { ZoneId = zoneId }, tx);
            foreach (var nodeId in nodeIds)
                await _db.ExecuteAsync("INSERT OR REPLACE INTO Lab_Network_ZoneNodes (NodeId, ZoneId) VALUES (@NodeId, @ZoneId)", new { NodeId = nodeId, ZoneId = zoneId }, tx);
        }

        public async Task<int> CreateZoneAsync(Model_Lab_NetworkZone z)
        {
            z.CreatedAt = z.UpdatedAt = DateTime.UtcNow;
            z.PlanId = Plan;
            await WritableAsync(Plan);
            using var tx = _db.BeginTransaction();
            try
            {
                var id = await _db.ExecuteScalarAsync<int>(@"
                    INSERT INTO Lab_Network_Zones (PlanId, Name, Kind, Notes, CreatedAt, UpdatedAt) VALUES (@PlanId, @Name, @Kind, @Notes, @CreatedAt, @UpdatedAt);
                    SELECT last_insert_rowid();", z, tx);
                await SetZoneNodesAsync(id, z.NodeIds, tx);
                tx.Commit();
                return id;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        public async Task UpdateZoneAsync(Model_Lab_NetworkZone z)
        {
            await WritableAsync("zone", z.Id);
            z.UpdatedAt = DateTime.UtcNow;
            using var tx = _db.BeginTransaction();
            try
            {
                await _db.ExecuteAsync("UPDATE Lab_Network_Zones SET Name = @Name, Kind = @Kind, Notes = @Notes, UpdatedAt = @UpdatedAt WHERE Id = @Id", z, tx);
                await SetZoneNodesAsync(z.Id, z.NodeIds, tx);
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        // One device in or out of a zone (zoneId null = out of every zone) - the device dialog's picker.
        public async Task SetNodeZoneAsync(int nodeId, int? zoneId)
        {
            await WritableAsync("node", nodeId);
            if (zoneId.HasValue)
                await _db.ExecuteAsync("INSERT OR REPLACE INTO Lab_Network_ZoneNodes (NodeId, ZoneId) VALUES (@NodeId, @ZoneId)", new { NodeId = nodeId, ZoneId = zoneId });
            else
                await _db.ExecuteAsync("DELETE FROM Lab_Network_ZoneNodes WHERE NodeId = @NodeId", new { NodeId = nodeId });
        }

        public async Task<bool> DeleteZoneAsync(int id)
        {
            await WritableAsync("zone", id);
            using var tx = _db.BeginTransaction();
            try
            {
                await _db.ExecuteAsync("DELETE FROM Lab_Network_ZoneNodes WHERE ZoneId = @Id", new { Id = id }, tx);
                await _db.ExecuteAsync("DELETE FROM Lab_Network_Margins WHERE Key = @Key", new { Key = $"zone:{id}" }, tx);   // zone ids are unique across plans
                var deleted = await _db.ExecuteAsync("DELETE FROM Lab_Network_Zones WHERE Id = @Id", new { Id = id }, tx) > 0;
                tx.Commit();
                return deleted;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        // ── lookups for the MCP tools (by id or name) ───────────────────────────────────────────
        public async Task<List<(int Id, string Name)>> FindComponentsAsync(string text)
        {
            var t = text.Trim();
            if (int.TryParse(t.TrimStart('#'), out var id))
                return (await _db.QueryAsync<(int, string)>(@"SELECT Id, COALESCE(Name, TRIM(COALESCE(Manufacturer,'') || ' ' || COALESCE(Model,''))) FROM Lab_Components WHERE Id = @Id", new { Id = id })).ToList();
            var rows = (await _db.QueryAsync<(int Id, string Name)>(@"
                SELECT Id, COALESCE(Name, TRIM(COALESCE(Manufacturer,'') || ' ' || COALESCE(Model,''))) AS Name FROM Lab_Components
                WHERE Status NOT IN ('sold','disposed','lost')
                  AND (Name LIKE @Q OR Model LIKE @Q OR Nickname LIKE @Q OR (COALESCE(Manufacturer,'') || ' ' || COALESCE(Model,'')) LIKE @Q)",
                new { Q = $"%{t}%" })).ToList();
            var exact = rows.Where(r => r.Name.Equals(t, StringComparison.OrdinalIgnoreCase)).ToList();
            return exact.Count == 1 ? exact : rows;
        }

        public async Task<List<(int Id, string Name)>> FindSpacesAsync(string text)
        {
            var t = text.Trim();
            if (int.TryParse(t.TrimStart('#'), out var id))
                return (await _db.QueryAsync<(int, string)>("SELECT Id, Name FROM Lab_Spaces WHERE Id = @Id", new { Id = id })).ToList();
            var rows = (await _db.QueryAsync<(int Id, string Name)>("SELECT Id, Name FROM Lab_Spaces WHERE Name LIKE @Q", new { Q = $"%{t}%" })).ToList();
            var exact = rows.Where(r => r.Name.Equals(t, StringComparison.OrdinalIgnoreCase)).ToList();
            return exact.Count == 1 ? exact : rows;
        }

        // ── rules ───────────────────────────────────────────────────────────────────────────────
        public async Task<string?> InvalidNodeAsync(Model_Lab_NetworkNode n)
        {
            if (n.MachineId.HasValue && n.ComponentId.HasValue) return "A node is a machine or a component, not both.";
            if (n.Status is not ("live" or "planned")) return "Status must be live or planned.";
            var plan = n.Id > 0 ? await PlanOfAsync("node", n.Id) : Plan;
            if (await ReadOnlyAsync(plan) is string ro) return ro;
            if (n.MachineId.HasValue)
            {
                if (await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Lab_Machines WHERE Id = @Id", new { Id = n.MachineId }) == 0)
                    return $"No Lab machine with id {n.MachineId}.";
                if (await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Lab_Network_Nodes WHERE MachineId = @M AND Id <> @Id AND PlanId = @P", new { M = n.MachineId, n.Id, P = plan }) > 0)
                    return "That machine is already on the network page.";
            }
            else if (n.ComponentId.HasValue)
            {
                if (await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Lab_Components WHERE Id = @Id", new { Id = n.ComponentId }) == 0)
                    return $"No Lab component with id {n.ComponentId}.";
                if (await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Lab_Network_Nodes WHERE ComponentId = @C AND Id <> @Id AND PlanId = @P", new { C = n.ComponentId, n.Id, P = plan }) > 0)
                    return "That component is already on the network page.";
            }
            else
            {
                if (string.IsNullOrWhiteSpace(n.Label)) return "A placeholder (no machine or component) needs a label.";
                if (n.Status != "planned") return "A placeholder is not in the Lab, so it is always planned.";
                if (ParseSpec(n.PortsSpec).Error is string e) return e;
            }
            if (n.SpaceId.HasValue && await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Lab_Spaces WHERE Id = @Id", new { Id = n.SpaceId }) == 0)
                return $"No Lab Space with id {n.SpaceId}.";
            return null;
        }

        public async Task<string?> InvalidPortAsync(Model_Lab_NetworkPort p)
        {
            if (await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Lab_Network_Nodes WHERE Id = @Id", new { Id = p.NodeId }) == 0)
                return $"No network node with id {p.NodeId}.";
            if (await ReadOnlyAsync(await PlanOfAsync("node", p.NodeId)) is string ro) return ro;
            if (string.IsNullOrWhiteSpace(p.Name)) return "A port needs a name.";
            if (!Medias.Contains(p.Media)) return $"Media must be one of: {string.Join(", ", Medias)}.";
            if (!Sides.Contains(p.Side)) return $"Side must be one of: {string.Join(", ", Sides)}.";
            if (p.SpeedGb is <= 0) return "Speed must be positive (Gb/s).";
            if (await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Lab_Network_Ports WHERE NodeId = @N AND Name = @Name AND Id <> @Id",
                    new { N = p.NodeId, p.Name, p.Id }) > 0) return $"This device already has a port named '{p.Name}'.";
            if (p.ModuleComponentId.HasValue && await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Lab_Components WHERE Id = @Id", new { Id = p.ModuleComponentId }) == 0)
                return $"No Lab component with id {p.ModuleComponentId} for the module.";
            return null;
        }

        public async Task<string?> InvalidLinkAsync(Model_Lab_NetworkLink l)
        {
            if (l.Status is not ("live" or "planned")) return "Status must be live or planned.";
            if (l.PortAId == l.PortBId) return "A link joins two different ports.";
            var a = await GetPortAsync(l.PortAId);
            var b = await GetPortAsync(l.PortBId);
            if (a == null || b == null) return $"No port with id {(a == null ? l.PortAId : l.PortBId)}.";
            if (a.NodeId == b.NodeId) return "A link joins two different devices.";
            var (pa, pb) = (await PlanOfAsync("port", a.Id), await PlanOfAsync("port", b.Id));
            if (pa != pb) return "The two ports are on different plans.";
            if (await ReadOnlyAsync(pa) is string ro) return ro;
            var busy = (await _db.QueryAsync<int>(@"SELECT PortAId FROM Lab_Network_Links WHERE Id <> @Id UNION SELECT PortBId FROM Lab_Network_Links WHERE Id <> @Id",
                new { l.Id })).ToHashSet();
            if (busy.Contains(a.Id)) return $"Port '{a.Name}' (#{a.Id}) already has a link.";
            if (busy.Contains(b.Id)) return $"Port '{b.Name}' (#{b.Id}) already has a link.";
            return null;
        }

        // ── writes ──────────────────────────────────────────────────────────────────────────────
        // A standalone component's status follows its use - Service_Database_Manager_Lab_Components holds the rule.
        private Task SyncComponentStatusAsync(int? componentId) =>
            Service_Database_Manager_Lab_Components.SyncStandaloneStatusAsync(_db, componentId);

        public async Task<(int Id, int PortsAdded, string? Warning)> CreateNodeAsync(Model_Lab_NetworkNode n, bool withPorts = true)
        {
            n.CreatedAt = n.UpdatedAt = DateTime.UtcNow;
            n.PlanId = Plan;
            await WritableAsync(Plan);
            if (!n.MachineId.HasValue && !n.ComponentId.HasValue) n.Status = "planned";
            // Not placed: a free spot below everything already on the map (the 20px grid; cards are ~110 tall).
            if (!n.X.HasValue || !n.Y.HasValue)
            {
                var bottom = await _db.ExecuteScalarAsync<int?>("SELECT MAX(Y) FROM Lab_Network_Nodes WHERE Y IS NOT NULL AND PlanId = @Plan", new { Plan });
                n.X = 40;
                n.Y = bottom.HasValue ? bottom.Value + 240 : 80;
            }
            // Ports are worked out before the transaction: every command inside one must carry it.
            var (ports, error) = withPorts ? await PortsFromSpecAsync(n) : (new List<Model_Lab_NetworkPort>(), null);
            using (var tx = _db.BeginTransaction())
            {
                try
                {
                    n.Id = await _db.ExecuteScalarAsync<int>(@"
                        INSERT INTO Lab_Network_Nodes (PlanId, MachineId, ComponentId, Label, PortsSpec, Status, SpaceId, X, Y, Notes, CreatedAt, UpdatedAt)
                        VALUES (@PlanId, @MachineId, @ComponentId, @Label, @PortsSpec, @Status, @SpaceId, @X, @Y, @Notes, @CreatedAt, @UpdatedAt);
                        SELECT last_insert_rowid();", n, tx);
                    foreach (var p in ports) { p.NodeId = n.Id; await CreatePortAsync(p, tx); }
                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
            await SyncComponentStatusAsync(n.ComponentId);
            if (!withPorts) return (n.Id, 0, null);
            return (n.Id, ports.Count, error ?? NoPortsWarning(n, ports.Count));
        }

        public async Task UpdateNodeAsync(Model_Lab_NetworkNode n)
        {
            await WritableAsync("node", n.Id);
            n.UpdatedAt = DateTime.UtcNow;
            if (!n.MachineId.HasValue && !n.ComponentId.HasValue) n.Status = "planned";
            await _db.ExecuteAsync(@"
                UPDATE Lab_Network_Nodes SET MachineId = @MachineId, ComponentId = @ComponentId, Label = @Label, PortsSpec = @PortsSpec,
                    Status = @Status, SpaceId = @SpaceId, X = @X, Y = @Y, Notes = @Notes, UpdatedAt = @UpdatedAt
                WHERE Id = @Id", n);
            await SyncComponentStatusAsync(n.ComponentId);
        }

        // The Edit layout Save: every moved device and re-edged port in one transaction, so a half-saved
        // layout never shows. Unknown ids are skipped (a device removed meanwhile).
        public async Task SaveLayoutAsync(Model_Lab_NetworkLayout layout)
        {
            var now = DateTime.UtcNow;
            await WritableAsync(Plan);
            using var tx = _db.BeginTransaction();
            try
            {
                foreach (var n in layout.Nodes)
                    await _db.ExecuteAsync("UPDATE Lab_Network_Nodes SET X = @X, Y = @Y, UpdatedAt = @Now WHERE Id = @Id", new { n.Id, n.X, n.Y, Now = now }, tx);
                foreach (var p in layout.Ports)
                    await _db.ExecuteAsync("UPDATE Lab_Network_Ports SET Side = @Side, Position = @Position, UpdatedAt = @Now WHERE Id = @Id", new { p.Id, p.Side, p.Position, Now = now }, tx);
                foreach (var l in layout.Links)
                    await _db.ExecuteAsync("UPDATE Lab_Network_Links SET BendX = @BendX, BendY = @BendY, UpdatedAt = @Now WHERE Id = @Id", new { l.Id, l.BendX, BendY = l.BendX.HasValue ? null : l.BendY, Now = now }, tx);
                foreach (var m in layout.Margins)
                {
                    if (m.GrowLeft == 0 && m.GrowTop == 0 && m.GrowRight == 0 && m.GrowBottom == 0)
                        await _db.ExecuteAsync("DELETE FROM Lab_Network_Margins WHERE Key = @Key AND PlanId = @Plan", new { m.Key, Plan }, tx);
                    else
                        await _db.ExecuteAsync(@"INSERT OR REPLACE INTO Lab_Network_Margins (PlanId, Key, GrowLeft, GrowTop, GrowRight, GrowBottom, UpdatedAt)
                            VALUES (@Plan, @Key, @GrowLeft, @GrowTop, @GrowRight, @GrowBottom, @Now)",
                            new { Plan, m.Key, GrowLeft = Math.Max(0, m.GrowLeft), GrowTop = Math.Max(0, m.GrowTop), GrowRight = Math.Max(0, m.GrowRight), GrowBottom = Math.Max(0, m.GrowBottom), Now = now }, tx);
                }
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        // Adds the spec's ports this node does not have yet (by name). Never deletes: a port that went away
        // from the spec may still carry a link, so removing it stays a deliberate edit.
        public async Task<(int Added, string? Warning)> SyncPortsAsync(int nodeId)
        {
            var node = (await _db.QueryAsync<Model_Lab_NetworkNode>("SELECT * FROM Lab_Network_Nodes WHERE Id = @Id", new { Id = nodeId })).FirstOrDefault();
            if (node == null) return (0, $"No network node with id {nodeId}.");
            if (await ReadOnlyAsync(node.PlanId) is string ro) return (0, ro);
            var (wanted, error) = await PortsFromSpecAsync(node);
            if (error != null) return (0, error);
            var have = (await GetPortsAsync(nodeId)).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sideMax = (await GetPortsAsync(nodeId)).GroupBy(p => p.Side).ToDictionary(g => g.Key, g => g.Max(p => p.Position));
            var missing = wanted.Where(p => !have.Contains(p.Name)).ToList();
            using (var tx = _db.BeginTransaction())
            {
                try
                {
                    foreach (var p in missing)
                    {
                        sideMax[p.Side] = sideMax.GetValueOrDefault(p.Side) + 1;
                        p.Position = sideMax[p.Side];
                        await CreatePortAsync(p, tx);
                    }
                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
            return (missing.Count, NoPortsWarning(node, wanted.Count));
        }

        private static string? NoPortsWarning(Model_Lab_NetworkNode node, int wanted) =>
            wanted > 0 ? null
            : node.MachineId.HasValue ? "None of this machine's installed parts has a 'ports' spec field yet."
            : "Its 'ports' spec field is empty.";

        public async Task<int> CreatePortAsync(Model_Lab_NetworkPort p, IDbTransaction? tx = null)
        {
            p.CreatedAt = p.UpdatedAt = DateTime.UtcNow;
            return await _db.ExecuteScalarAsync<int>(@"
                INSERT INTO Lab_Network_Ports (NodeId, Name, Media, SpeedGb, Side, Position, ModuleComponentId, ModuleLabel, SourceComponentId, Notes, CreatedAt, UpdatedAt)
                VALUES (@NodeId, @Name, @Media, @SpeedGb, @Side, @Position, @ModuleComponentId, @ModuleLabel, @SourceComponentId, @Notes, @CreatedAt, @UpdatedAt);
                SELECT last_insert_rowid();", p, tx);
        }

        public async Task UpdatePortAsync(Model_Lab_NetworkPort p)
        {
            await WritableAsync("port", p.Id);
            p.UpdatedAt = DateTime.UtcNow;
            await _db.ExecuteAsync(@"
                UPDATE Lab_Network_Ports SET Name = @Name, Media = @Media, SpeedGb = @SpeedGb, Side = @Side, Position = @Position,
                    ModuleComponentId = @ModuleComponentId, ModuleLabel = @ModuleLabel, SourceComponentId = @SourceComponentId,
                    Notes = @Notes, UpdatedAt = @UpdatedAt
                WHERE Id = @Id", p);
        }

        public async Task<int> CreateLinkAsync(Model_Lab_NetworkLink l)
        {
            l.CreatedAt = l.UpdatedAt = DateTime.UtcNow;
            return await _db.ExecuteScalarAsync<int>(@"
                INSERT INTO Lab_Network_Links (PortAId, PortBId, Status, Notes, CreatedAt, UpdatedAt)
                VALUES (@PortAId, @PortBId, @Status, @Notes, @CreatedAt, @UpdatedAt);
                SELECT last_insert_rowid();", l);
        }

        public async Task UpdateLinkAsync(Model_Lab_NetworkLink l)
        {
            await WritableAsync("link", l.Id);
            l.UpdatedAt = DateTime.UtcNow;
            await _db.ExecuteAsync("UPDATE Lab_Network_Links SET PortAId = @PortAId, PortBId = @PortBId, Status = @Status, Notes = @Notes, UpdatedAt = @UpdatedAt WHERE Id = @Id", l);
        }

        // BendX is left out of UpdateLinkAsync so the link dialog never clears a dragged bend.
        public async Task SetLinkBendAsync(int id, int? bendX, int? bendY = null)
        {
            await WritableAsync("link", id);
            await _db.ExecuteAsync("UPDATE Lab_Network_Links SET BendX = @BendX, BendY = @BendY, UpdatedAt = @Now WHERE Id = @Id", new { Id = id, BendX = bendX, BendY = bendX.HasValue ? null : bendY, Now = DateTime.UtcNow });
        }

        // Deletes take what hangs off them: a node its ports, zone place and gateway role, a port its link and VLANs - a line to nowhere draws nothing useful.
        public async Task<bool> DeleteNodeAsync(int id)
        {
            await WritableAsync("node", id);
            var componentId = await _db.ExecuteScalarAsync<int?>("SELECT ComponentId FROM Lab_Network_Nodes WHERE Id = @Id", new { Id = id });
            bool deleted;
            using (var tx = _db.BeginTransaction())
            {
                try
                {
                    await _db.ExecuteAsync(@"DELETE FROM Lab_Network_Links WHERE PortAId IN (SELECT Id FROM Lab_Network_Ports WHERE NodeId = @Id)
                                                                           OR PortBId IN (SELECT Id FROM Lab_Network_Ports WHERE NodeId = @Id)", new { Id = id }, tx);
                    await _db.ExecuteAsync("DELETE FROM Lab_Network_PortVlans WHERE PortId IN (SELECT Id FROM Lab_Network_Ports WHERE NodeId = @Id)", new { Id = id }, tx);
                    await _db.ExecuteAsync("DELETE FROM Lab_Network_Ports WHERE NodeId = @Id", new { Id = id }, tx);
                    await _db.ExecuteAsync("DELETE FROM Lab_Network_ZoneNodes WHERE NodeId = @Id", new { Id = id }, tx);
                    await _db.ExecuteAsync("UPDATE Lab_Network_Vlans SET GatewayNodeId = NULL WHERE GatewayNodeId = @Id", new { Id = id }, tx);
                    deleted = await _db.ExecuteAsync("DELETE FROM Lab_Network_Nodes WHERE Id = @Id", new { Id = id }, tx) > 0;
                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
            await SyncComponentStatusAsync(componentId);
            return deleted;
        }

        public async Task<bool> DeletePortAsync(int id)
        {
            await WritableAsync("port", id);
            using var tx = _db.BeginTransaction();
            try
            {
                await _db.ExecuteAsync("DELETE FROM Lab_Network_Links WHERE PortAId = @Id OR PortBId = @Id", new { Id = id }, tx);
                await _db.ExecuteAsync("DELETE FROM Lab_Network_PortVlans WHERE PortId = @Id", new { Id = id }, tx);
                var deleted = await _db.ExecuteAsync("DELETE FROM Lab_Network_Ports WHERE Id = @Id", new { Id = id }, tx) > 0;
                tx.Commit();
                return deleted;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        public async Task<bool> DeleteLinkAsync(int id)
        {
            await WritableAsync("link", id);
            return await _db.ExecuteAsync("DELETE FROM Lab_Network_Links WHERE Id = @Id", new { Id = id }) > 0;
        }
    }
}
