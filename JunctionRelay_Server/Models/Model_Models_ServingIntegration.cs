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

namespace JunctionRelayServer.Models
{
    // Models module (MODELS) — an INTEGRATION: an app that binds to one or more serving aliases and
    // is poked when the contract changes. The server never edits an app's files: it publishes the
    // contract and pokes the app to run its own true-up. One that is off is skipped, never queued.
    public class Model_Models_ServingIntegration
    {
        public int Id { get; set; }

        // What it is: 'Laptop - OpenCode', 'Gateway - OpenClaw', 'Server - Open WebUI'.
        public string Name { get; set; } = "";

        // An id from the type catalog (Resources/serving-integration-types.json): opencode,
        // openclaw, open-webui, clankershift-clanker, custom. The catalog carries the category.
        public string AppType { get; set; } = "custom";

        // Soft ref to Lab_Machines.Id: the machine the app runs on. NULL = not tracked in Lab.
        public int? MachineId { get; set; }

        // JSON array of aliases it binds to (["box-ab","box-cd"]). Empty/null = every alias of the
        // active profile.
        public string? AliasesJson { get; set; }

        // How to poke it. JSON, shape depends on Type:
        //   webhook: { "type":"webhook", "url":"http://host:port/true-up", "method":"POST" } - the host
        //            must be on JR_SERVING_ALLOWED_HOSTS; the push carries "Authorization: Bearer
        //            <the Integration key>" so the app can check it came from this server.
        //   none:    pull-only — it reads the contract at boot and on its own timer; a poke is skipped.
        // There is no ssh delivery: a row stored with one is moved to none at boot.
        public string? PokeJson { get; set; }

        public bool Enabled { get; set; } = true;

        // Last push result: "ok", "failed: ...", "pull-only (no poke)".
        public DateTime? LastPokedAt { get; set; }
        public string? LastResult { get; set; }
        // Set when a poke succeeds; null means the server has not seen it.
        public DateTime? LastSeenAt { get; set; }

        // What the app APPLIED, per alias, reported by its own true-up:
        //   {"box-ab":{"version":"c6c72dceedbd035f","at":"2026-10-25T18:20:00Z"}, ...}
        // Compared with the alias's live contractVersion: equal = trued up, different = pending,
        // absent = unknown. An app that cannot reach the server stays unknown - never invented.
        public string? AppliedJson { get; set; }

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
