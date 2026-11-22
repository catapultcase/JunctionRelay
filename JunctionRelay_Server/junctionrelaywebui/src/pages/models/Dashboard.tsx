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

import { useCallback, useEffect, useState } from "react";
import { Box, Button, Paper, TextField, Typography } from "@mui/material";
import EditIcon from "@mui/icons-material/Edit";
import { usePageTitle } from "../../hooks/usePageTitle";
import { renderSummary } from "./SummaryMarkdown";

// The MODELS landing page: the FINDINGS - what the best model to run is, per layout,
// and why. One Markdown document, written here or by an agent over MCP
// (models_summary / models_set_summary). The measured detail it is drawn from lives
// on Benchmarks; this page is the conclusion.

interface Summary {
    body: string;
    updatedBy: string | null;
    updatedAt: string | null;
}

const ModelsDashboard = () => {
    usePageTitle("Models");

    const [summary, setSummary] = useState<Summary | null>(null);
    const [draft, setDraft] = useState<string | null>(null);   // non-null = editing
    const [saving, setSaving] = useState(false);
    const [error, setError] = useState<string | null>(null);

    const load = useCallback(async () => {
        try {
            const res = await fetch("/api/models/summary");
            if (!res.ok) throw new Error(await res.text());
            setSummary(await res.json());
            setError(null);
        } catch (e) {
            setError(e instanceof Error ? e.message : "Failed to load the summary");
        }
    }, []);

    useEffect(() => { load(); }, [load]);

    const save = async () => {
        if (draft === null) return;
        setSaving(true);
        try {
            const res = await fetch("/api/models/summary", {
                method: "PUT",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ body: draft })
            });
            if (!res.ok) throw new Error(await res.text());
            setSummary(await res.json());
            setDraft(null);
            setError(null);
        } catch (e) {
            setError(e instanceof Error ? e.message : "Failed to save");
        } finally {
            setSaving(false);
        }
    };

    const saved = summary?.updatedAt
        ? new Date(summary.updatedAt + (summary.updatedAt.endsWith("Z") ? "" : "Z")).toLocaleString()
        : null;

    return (
        <Box sx={{ padding: 2, maxWidth: 1400 }}>
            <Box sx={{ display: "flex", alignItems: "center", gap: 2, mb: 2 }}>
                <Typography variant="h6">Findings</Typography>
                {saved && draft === null && (
                    <Typography variant="caption" color="text.secondary">
                        saved {saved}{summary?.updatedBy ? ` via ${summary.updatedBy}` : ""}
                    </Typography>
                )}
                <Box sx={{ flex: 1 }} />
                {draft === null ? (
                    <Button startIcon={<EditIcon />} variant="outlined" size="small"
                        onClick={() => setDraft(summary?.body ?? "")}>
                        Edit
                    </Button>
                ) : (
                    <>
                        <Button size="small" onClick={() => setDraft(null)} disabled={saving}>Cancel</Button>
                        <Button variant="contained" size="small" onClick={save} disabled={saving}>
                            {saving ? "Saving…" : "Save"}
                        </Button>
                    </>
                )}
            </Box>

            {error && <Typography color="error" variant="body2" sx={{ mb: 2 }}>{error}</Typography>}

            {draft !== null ? (
                <Box sx={{ display: "grid", gridTemplateColumns: { xs: "1fr", lg: "1fr 1fr" }, gap: 2 }}>
                    <TextField
                        multiline fullWidth minRows={24} value={draft}
                        onChange={e => setDraft(e.target.value)}
                        placeholder={"## Best model per layout\n\n| Layout | Recommendation | Why |\n|---|---|---|\n| 2 × 1 | ... | ... |\n\nTables pasted from an agent session (┌─┬─┐) render too."}
                        InputProps={{ sx: { fontFamily: "monospace", fontSize: 13, alignItems: "flex-start" } }}
                        helperText="Markdown: # headings, - lists, **bold**, `code`, | pipe | tables |, and box-drawing tables pasted from a terminal"
                    />
                    <Paper sx={{ p: "16px 22px", overflowX: "auto" }}>
                        <Typography variant="caption" color="text.secondary">Preview</Typography>
                        {renderSummary(draft)}
                    </Paper>
                </Box>
            ) : summary && summary.body.trim() ? (
                <Paper sx={{ p: "16px 22px", overflowX: "auto" }}>{renderSummary(summary.body)}</Paper>
            ) : summary ? (
                <Paper sx={{ p: 3 }}>
                    <Typography variant="body2" color="text.secondary">
                        No findings yet. Click Edit to write what the best model to run is for each layout and why -
                        or ask an agent to write it with models_set_summary.
                    </Typography>
                </Paper>
            ) : null}
        </Box>
    );
};

export default ModelsDashboard;
