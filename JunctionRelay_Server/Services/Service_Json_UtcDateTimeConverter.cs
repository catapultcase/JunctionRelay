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

namespace JunctionRelayServer.Services
{
    // Every timestamp this server stores is UTC: SQLite's CURRENT_TIMESTAMP is UTC and the managers
    // write DateTime.UtcNow. SQLite hands them back as DateTimeKind.Unspecified, and System.Text.Json
    // writes an Unspecified DateTime WITHOUT a trailing Z — so the browser reads it as LOCAL time and
    // every time on every page is off by the viewer's offset (2026-10-25: "last seen 6:20 PM" when it
    // was 1:20 PM CDT).
    //
    // Marking Unspecified as UTC here fixes every endpoint at once, and the frontend's existing
    // `new Date(value).toLocaleString()` then renders it in the viewer's own zone — which is the
    // behaviour the pages already assume. There is no display-timezone setting to add: a browser on
    // America/Chicago shows CST/CDT without being told. A fixed-zone display (a dashboard on a wall)
    // would be a separate feature, not a correctness fix.
    public sealed class Service_Json_UtcDateTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetDateTime();

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        {
            if (value.Kind == DateTimeKind.Unspecified)
                value = DateTime.SpecifyKind(value, DateTimeKind.Utc);
            writer.WriteStringValue(value.ToUniversalTime());
        }
    }
}
