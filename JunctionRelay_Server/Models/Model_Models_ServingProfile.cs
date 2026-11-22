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
    // Models module (MODELS) — a PROFILE: a saved choice of model servers that run together, and
    // which alias reaches which server. Exactly one is active; every alias (contract, applied,
    // poke, integration status) resolves through it.
    //
    // ⛔ Not a preset. A preset is a model setup a server can load ('deepseek-1017'); a profile
    // says which servers are up. The box's own files still say "profile" for a preset.
    public class Model_Models_ServingProfile
    {
        public sealed class Member
        {
            public int TargetId { get; set; }
            // The aliases that reach this server in this profile. Usually the server's own alias;
            // an extra one may be the own alias of a server that is NOT in the profile.
            public List<string> Aliases { get; set; } = new();
        }

        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public bool IsActive { get; set; }

        // The column. Kept as JSON so a profile saves in one write.
        [JsonIgnore]
        public string? MembersJson { get; set; }

        public List<Member> Members
        {
            get
            {
                if (string.IsNullOrWhiteSpace(MembersJson)) return new List<Member>();
                try { return JsonSerializer.Deserialize<List<Member>>(MembersJson!, Web) ?? new List<Member>(); }
                catch (JsonException) { return new List<Member>(); }
            }
            set => MembersJson = JsonSerializer.Serialize(value ?? new List<Member>(), Web);
        }

        [JsonIgnore]
        public DateTime CreatedAt { get; set; }
        [JsonIgnore]
        public DateTime UpdatedAt { get; set; }
    }

    // One ACTIVATION of a profile: stop the servers that leave, mark the profile active, load each
    // arriving server's last-good preset, poke every integration.
    //   queued -> stopping -> starting -> poking -> ready | failed
    public class Model_Models_ServingProfileJob
    {
        public sealed class Step
        {
            public int TargetId { get; set; }
            public string Alias { get; set; } = "";
            // stop | start | idle (an arriving server with no last-good preset is left idle)
            public string Action { get; set; } = "";
            // queued | running | done | failed | skipped
            public string Phase { get; set; } = "queued";
            public string? Note { get; set; }
            // The preset a start loads. Not part of the page's shape; the runner reads it.
            public string? Preset { get; set; }
        }

        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        public int Id { get; set; }
        public int ProfileId { get; set; }
        public string Phase { get; set; } = "queued";
        public string? Note { get; set; }

        [JsonIgnore]
        public string? StepsJson { get; set; }

        public List<Step> Steps
        {
            get
            {
                if (string.IsNullOrWhiteSpace(StepsJson)) return new List<Step>();
                try { return JsonSerializer.Deserialize<List<Step>>(StepsJson!, Web) ?? new List<Step>(); }
                catch (JsonException) { return new List<Step>(); }
            }
            set => StepsJson = JsonSerializer.Serialize(value ?? new List<Step>(), Web);
        }

        public string? RequestedBy { get; set; }
        public DateTime StartedAt { get; set; }
        [JsonIgnore]
        public DateTime UpdatedAt { get; set; }
        public DateTime? FinishedAt { get; set; }
    }
}
