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
    // Models module (MODELS) — the dashboard's findings: one Markdown document saying
    // what the best model to run is, per layout, and why. Written by people on the page
    // and by agents over MCP (models_set_summary). Editorial by design - the measured
    // facts stay on Benchmarks; this is the conclusion drawn from them.
    public class Model_Models_Summary
    {
        public int Id { get; set; }

        public string Body { get; set; } = string.Empty;

        // 'web' or 'mcp' - which surface saved it last.
        public string? UpdatedBy { get; set; }

        public DateTime? UpdatedAt { get; set; }
    }
}
