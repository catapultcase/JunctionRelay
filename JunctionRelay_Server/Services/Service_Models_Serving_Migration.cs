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

using System.Data;
using Dapper;
using JunctionRelayServer.Models;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — the one-time moves from the old serving shape to model servers,
    // presets, profiles and integrations (2026-11). Called by the database initializer around its
    // CREATE TABLE statements; every step checks what is there first, so it is safe on every boot
    // and on a fresh install.
    public static class Service_Models_Serving_Migration
    {
        private static bool TableExists(IDbConnection db, string table) =>
            db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @table", new { table }) > 0;

        private static bool ColumnExists(IDbConnection db, string table, string column) =>
            db.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info(@table) WHERE name = @column", new { table, column }) > 0;

        // BEFORE the tables are created or amended: renames, so the amend sees the new names and
        // adds nothing twice. Clients -> Integrations (the table), a job's Profile -> Preset.
        public static void RenameOldNames(IDbConnection db)
        {
            if (TableExists(db, "Models_Serving_Clients") && !TableExists(db, "Models_Serving_Integrations"))
            {
                db.Execute("ALTER TABLE Models_Serving_Clients RENAME TO Models_Serving_Integrations;");
                Console.WriteLine("[DB_SCHEMA] Models_Serving_Clients renamed to Models_Serving_Integrations");
            }
            if (TableExists(db, "Models_Serving_Jobs") &&
                ColumnExists(db, "Models_Serving_Jobs", "Profile") && !ColumnExists(db, "Models_Serving_Jobs", "Preset"))
            {
                db.Execute("ALTER TABLE Models_Serving_Jobs RENAME COLUMN Profile TO Preset;");
                Console.WriteLine("[DB_SCHEMA] Models_Serving_Jobs.Profile renamed to Preset");
            }
        }

        // AFTER the tables exist in their new shape: move the data across and drop what it replaced.
        public static void MigrateData(IDbConnection db)
        {
            // A server's single worker -> its worker list. The old column goes: it would be a
            // second copy.
            if (ColumnExists(db, "Models_Serving_Targets", "WorkerMachineId"))
            {
                db.Execute(@"UPDATE Models_Serving_Targets
                             SET WorkerMachineIdsJson = '[' || WorkerMachineId || ']'
                             WHERE WorkerMachineId IS NOT NULL AND (WorkerMachineIdsJson IS NULL OR WorkerMachineIdsJson = '')");
                DropColumn(db, "Models_Serving_Targets", "WorkerMachineId");
            }

            // tp-pair -> tp-cluster, and the block's "worker" -> "workers".
            db.Execute("UPDATE Models_Serving_Targets SET Kind = @New WHERE Kind = 'tp-pair'",
                       new { New = Model_Models_ServingTarget.ClusterKind });
            foreach (var row in db.Query<(int Id, string? ControlJson)>(
                         "SELECT Id, ControlJson FROM Models_Serving_Targets WHERE ControlJson LIKE '%\"worker\"%'").ToList())
            {
                var moved = Model_Models_ServingTarget.NormalizeControl(row.ControlJson);
                if (moved != row.ControlJson)
                    db.Execute("UPDATE Models_Serving_Targets SET ControlJson = @Json WHERE Id = @Id", new { Json = moved, row.Id });
            }

            // An integration's free-text kind -> its type from the catalog and the machine it runs
            // on, both read from the name ('Gateway - OpenCode'). The Kind column marks a table that
            // has not been through this yet; it is dropped at the end.
            if (ColumnExists(db, "Models_Serving_Integrations", "Kind"))
            {
                var machines = TableExists(db, "Lab_Machines")
                    ? db.Query<(int Id, string Name, string? Hostname)>("SELECT Id, Name, Hostname FROM Lab_Machines").ToList()
                    : new List<(int Id, string Name, string? Hostname)>();
                foreach (var row in db.Query<(int Id, string Name)>(
                             "SELECT Id, Name FROM Models_Serving_Integrations WHERE (AppType IS NULL OR AppType = 'custom') AND MachineId IS NULL").ToList())
                {
                    db.Execute("UPDATE Models_Serving_Integrations SET AppType = @AppType, MachineId = @MachineId WHERE Id = @Id",
                               new { row.Id, AppType = AppTypeFromName(row.Name), MachineId = MachineFromName(row.Name, machines) });
                }
                DropColumn(db, "Models_Serving_Integrations", "Kind");
            }

            // ssh delivery is gone (JunctionRelay reaches other machines over HTTP only): an integration
            // that was poked over ssh becomes pull-only, and the server log says which, once.
            var sshRows = db.Query<(int Id, string Name, string? PokeJson)>(
                    "SELECT Id, Name, PokeJson FROM Models_Serving_Integrations WHERE PokeJson LIKE '%ssh%'")
                .Where(r => PokeTypeOf(r.PokeJson) == "ssh").ToList();
            if (sshRows.Count > 0)
            {
                db.Execute("UPDATE Models_Serving_Integrations SET PokeJson = '{\"type\":\"none\"}' WHERE Id IN @Ids",
                           new { Ids = sshRows.Select(r => r.Id).ToList() });
                Console.WriteLine($"[DB_SCHEMA] ssh delivery is gone: {sshRows.Count} integration(s) moved to pull-only (none): " +
                                  string.Join(", ", sshRows.Select(r => r.Name)));
            }

            // No profile yet: 'Default', active, every enabled server under its own alias - what
            // the page did before profiles existed, so nothing resolves differently.
            if (db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Profiles") == 0)
            {
                var profile = new Model_Models_ServingProfile
                {
                    Members = db.Query<(int Id, string Alias)>(
                                    "SELECT Id, Alias FROM Models_Serving_Targets WHERE Enabled = 1 ORDER BY Alias COLLATE NOCASE")
                                .Select(t => new Model_Models_ServingProfile.Member { TargetId = t.Id, Aliases = new List<string> { t.Alias } })
                                .ToList()
                };
                db.Execute(@"INSERT INTO Models_Serving_Profiles (Name, Description, IsActive, MembersJson, CreatedAt, UpdatedAt)
                             VALUES ('Default', 'Every model server under its own alias.', 1, @MembersJson, @Now, @Now)",
                           new { profile.MembersJson, Now = DateTime.UtcNow });
                Console.WriteLine($"[DB_SCHEMA] serving profile 'Default' created with {profile.Members.Count} model server(s)");
            }
            else if (db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Profiles WHERE IsActive = 1") == 0)
            {
                db.Execute("UPDATE Models_Serving_Profiles SET IsActive = 1 WHERE Id = (SELECT MIN(Id) FROM Models_Serving_Profiles)");
            }
        }

        // Logged, not thrown: a column that cannot be dropped is a leftover, not a reason to stay down.
        private static void DropColumn(IDbConnection db, string table, string column)
        {
            try
            {
                db.Execute($"ALTER TABLE \"{table}\" DROP COLUMN \"{column}\";");
                Console.WriteLine($"[DB_SCHEMA] {table}.{column} dropped");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DB_SCHEMA] ❌ Could not drop {table}.{column}: {ex.Message}");
            }
        }

        private static string? PokeTypeOf(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                       doc.RootElement.TryGetProperty("type", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String
                    ? t.GetString() : null;
            }
            catch (System.Text.Json.JsonException) { return null; }
        }

        private static string Squash(string? s) =>
            new string((s ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        // 'Gateway - OpenCode' -> opencode. A name that says none of them is 'custom'.
        public static string AppTypeFromName(string name)
        {
            var n = Squash(name);
            if (n.Contains("openwebui")) return "open-webui";
            if (n.Contains("opencode")) return "opencode";
            if (n.Contains("openclaw")) return "openclaw";
            if (n.Contains("clanker")) return "clankershift-clanker";
            return "custom";
        }

        // 'Gateway - OpenCode' -> the Lab machine called Gateway (by name, then hostname). No " - " in
        // the name, or no single machine that matches = not set; a wrong machine is worse than none.
        public static int? MachineFromName(string name, IReadOnlyCollection<(int Id, string Name, string? Hostname)> machines)
        {
            var dash = name.IndexOf(" - ", StringComparison.Ordinal);
            if (dash <= 0) return null;
            var part = Squash(name[..dash]);
            if (part.Length == 0) return null;

            var exact = machines.Where(m => Squash(m.Name) == part || Squash(m.Hostname) == part).ToList();
            if (exact.Count == 1) return exact[0].Id;
            if (exact.Count > 1) return null;
            var loose = machines.Where(m =>
            {
                var mn = Squash(m.Name);
                return mn.Length >= 3 && (mn.StartsWith(part) || part.StartsWith(mn));
            }).ToList();
            return loose.Count == 1 ? loose[0].Id : null;
        }
    }
}
