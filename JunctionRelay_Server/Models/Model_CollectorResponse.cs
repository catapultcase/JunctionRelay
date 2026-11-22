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
    public class Model_CollectorResponse
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string CollectorType { get; set; } = "";
        public string Status { get; set; } = "";
        public string SecurityStatus { get; set; } = "Unlocked";
        public string? Description { get; set; }
        public string? URL { get; set; }
        public bool ExternalAccessToken { get; set; }
        public int? PollRate { get; set; }
        public int? SendRate { get; set; }
        public int? ServiceId { get; set; }

        // Access token info
        public string? AccessToken { get; set; }
        public string AccessTokenStatus { get; set; } = "";

        // Testing info
        public DateTime? LastTested { get; set; }
        public int? TestFrequency { get; set; }

        // Error tracking
        public string? LastFetchErrorMessage { get; set; }

        // Sensor count (added/stored sensors, not total discovered)
        public int AddedSensorCount { get; set; }
    }
}
