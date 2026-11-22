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
    // Models module (MODELS) — one SWAP JOB. A row per request to change what a model server serves.
    //
    // The job is the record; the box is the truth. The runner issues the driver's command and
    // then polls the box, writing Phase as it goes, so the page can show progress and the server
    // can reconcile after a restart (the load runs on the box, so it survives us).
    //
    //   queued -> staging(eta) -> loading(eta) -> ready | failed | cancelled
    //   stopped is a separate terminal state: the box was asked to stop, nothing failed.
    public class Model_Models_ServingJob
    {
        public int Id { get; set; }

        public int TargetId { get; set; }

        // What was asked: serve (swap to a preset), stage (transfer the weights only, the box
        // keeps serving), rollback (back to the box's last_good preset), restart, or stop. The
        // box owns the work; the server only passes the verb through.
        public string Action { get; set; } = "serve";

        // The preset asked for, e.g. 'deepseek-1017' (the box's own files call it a profile). The
        // box resolves it; the server only passes it through, so a new checkpoint is a line on the
        // box, not a release here.
        public string? Preset { get; set; }

        // queued | staging | loading | ready | failed | cancelled | stopped
        public string Phase { get; set; } = "queued";

        // What the box says it is doing right now, verbatim ('staging glm-5.3-exl3').
        public string? Step { get; set; }

        // Why it failed, or anything worth keeping. Empty on success.
        public string? Note { get; set; }

        // The last lines of the box's log, trimmed. Not a log store — the box keeps the log.
        public string? LogTail { get; set; }

        // Who asked: an MCP client, the page, a dashboard. Free text.
        public string? RequestedBy { get; set; }

        public DateTime StartedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? FinishedAt { get; set; }
    }
}
