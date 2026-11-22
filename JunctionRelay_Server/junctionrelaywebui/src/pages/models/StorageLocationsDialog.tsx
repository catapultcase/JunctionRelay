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

import { useState } from "react";
import {
    Accordion, AccordionDetails, AccordionSummary, Box, Button, Dialog, DialogActions, DialogContent, DialogTitle, IconButton, MenuItem,
    Table, TableBody, TableCell, TableHead, TableRow, TextField, Typography
} from "@mui/material";
import DeleteIcon from "@mui/icons-material/Delete";
import ExpandMoreIcon from "@mui/icons-material/ExpandMore";
import RefreshIcon from "@mui/icons-material/Refresh";
import { TABLE_CELL_SX, TABLE_HEADER_CELL_SX, TABLE_HEADER_ROW_SX } from "@junctionrelay/styles";
import { ModelsCatalogEntry, ModelsStorageFolder, ModelsStorageLocation } from "./modelsTypes";

// Storage locations: named paths the server measures. Each top-level folder under a path
// is one model folder, matched to the catalog by name; a refresh re-measures them. Mounting
// the share where the server can see it is the user's job - a path it cannot see is
// reported, never read as empty. A folder is also the ONLY way a model enters the
// catalog ("New model from this folder"). Everything here is also an MCP tool
// (models_storage, models_set_storage_location, models_refresh_storage,
// models_assign_storage_folder).

interface Props {
    open: boolean;
    onClose: () => void;
    locations: ModelsStorageLocation[];
    folders: ModelsStorageFolder[];
    entries: ModelsCatalogEntry[];
    onChanged: () => Promise<void>;
}

interface LocationForm { id: number | null; name: string; path: string; sortOrder: string; }
const emptyForm: LocationForm = { id: null, name: "", path: "", sortOrder: "0" };

export const gb = (bytes: number) => bytes / 1e9;

const StorageLocationsDialog = ({ open, onClose, locations, folders, entries, onChanged }: Props) => {
    const [form, setForm] = useState<LocationForm>(emptyForm);
    const [busy, setBusy] = useState(false);
    const [error, setError] = useState<string | null>(null);
    const nameOf = new Map(entries.map(e => [e.id, e.name]));
    const locName = new Map(locations.map(l => [l.id, l.name]));

    const call = async (url: string, init: RequestInit) => {
        setBusy(true);
        try {
            const res = await fetch(url, { headers: { "Content-Type": "application/json" }, ...init });
            if (!res.ok) throw new Error(await res.text());
            setError(null);
            await onChanged();
            return res;
        } catch (e) {
            setError(e instanceof Error ? e.message : "Request failed");
            return null;
        } finally {
            setBusy(false);
        }
    };

    const saveLocation = async () => {
        const body = JSON.stringify({ name: form.name.trim(), path: form.path.trim(), sortOrder: Number(form.sortOrder) || 0 });
        const res = form.id === null
            ? await call("/api/models/storage/locations", { method: "POST", body })
            : await call(`/api/models/storage/locations/${form.id}`, { method: "PUT", body });
        if (res) setForm(emptyForm);
    };

    // A folder's choice: "auto" = name matching, "none" = not a model, else a catalog id.
    const choiceOf = (f: ModelsStorageFolder) => !f.assigned ? "auto" : f.modelId == null ? "none" : String(f.modelId);
    // "new" is the ONLY way a model enters the catalog: the folder becomes an entry
    // named after it (rename it in the catalog's edit dialog).
    const assign = (f: ModelsStorageFolder, choice: string) => choice === "new"
        ? call(`/api/models/storage/folders/${f.id}/model`, { method: "POST", body: JSON.stringify({}) })
        : call(`/api/models/storage/folders/${f.id}`, {
            method: "PUT",
            body: JSON.stringify(choice === "auto" ? { modelId: null, assigned: false }
                : choice === "none" ? { modelId: null, assigned: true }
                : { modelId: Number(choice), assigned: true })
        });

    // Which build replaced this folder's build; shown on its row in the catalog.
    const setSuperseded = (f: ModelsStorageFolder, value: string) => {
        if ((f.supersededBy ?? "") === value.trim()) return;
        call(`/api/models/storage/folders/${f.id}/superseded`, { method: "PUT", body: JSON.stringify({ supersededBy: value.trim() || null }) });
    };

    // The folder's Hugging Face source; the next Refresh resolves it.
    const setSource = (f: ModelsStorageFolder, value: string) => {
        if ((f.sourceRepo ?? "") === value.trim()) return;
        call(`/api/models/storage/folders/${f.id}/source`, { method: "PUT", body: JSON.stringify({ sourceRepo: value.trim() || null }) });
    };

    // Needing a decision first: no source and not marked, then unmatched.
    const attention = (f: ModelsStorageFolder) => (f.sourceRepo == null && !f.assigned ? 2 : 0) + (f.modelId == null && !f.assigned ? 1 : 0);
    const sortedFolders = [...folders].sort((a, b) =>
        attention(b) - attention(a)
        || (locName.get(a.locationId) ?? "").localeCompare(locName.get(b.locationId) ?? "")
        || a.folder.localeCompare(b.folder));

    return (
        <Dialog open={open} onClose={onClose} maxWidth="lg" fullWidth>
            <DialogTitle>Storage locations</DialogTitle>
            <DialogContent sx={{ display: "flex", flexDirection: "column", gap: 2, pt: "8px !important" }}>
                <Accordion defaultExpanded={locations.length === 0} disableGutters
                    sx={{ bgcolor: "action.hover", boxShadow: "none", "&:before": { display: "none" } }}>
                    <AccordionSummary expandIcon={<ExpandMoreIcon />}>
                        <Typography variant="subtitle2">How this works - and how to make your downloads count</Typography>
                    </AccordionSummary>
                    <AccordionDetails sx={{ pt: 0, fontSize: 13.5, lineHeight: 1.6, "& p": { m: "0 0 8px" }, "& code": { fontFamily: "monospace", fontSize: 12.5 } }}>
                        <p><b>The catalog fills only from here.</b> Each location is a folder of model folders. <b>Refresh</b> measures
                            every model folder and works out which model it holds; a model appears under "Models we own" when a
                            folder holds it.</p>
                        <p><b>1. Mount it.</b> The path is as <i>this server</i> sees it. In Docker, map the share into the container
                            (read-only is enough), e.g. host <code>/mnt/llms</code> → container <code>/storage/hot</code>, then add
                            the location as <code>/storage/hot/Models</code>.</p>
                        <p><b>2. Give each folder its Hugging Face source</b> - the repo it was downloaded from
                            (<code>unsloth/Qwen3.8-27B-GGUF</code>). That is the key: JR asks Hugging Face which <i>model</i> the
                            repo holds - a quant (GGUF, FP8, NVFP4, EXL3…) leads up to its model, a fine-tune is its own model - so
                            every quant of one model files under one catalog entry, and the entry is created for you.</p>
                        <Box component="ul" sx={{ m: "0 0 8px", pl: 3 }}>
                            <li><b>git clone</b> from huggingface.co - detected automatically (from <code>.git/config</code>).</li>
                            <li><b>Hugging Face cache</b> (<code>~/.cache/huggingface/hub</code>) - add the cache folder as a location;
                                its <code>models--owner--repo</code> folders are detected automatically.</li>
                            <li><b><code>hf download owner/repo --local-dir …</code></b>, LM Studio, a browser or your own script - put a
                                one-line file <code>.hf-repo</code> in the folder containing <code>owner/repo</code> (your script can
                                write it), or type the repo in the <b>Source repo</b> column below.</li>
                        </Box>
                        <p><b>Gated repos</b> answer "HTTP 401" in the Model column. Give the server a Hugging Face read
                            token, or pick the folder's model by hand:</p>
                        <Box component="ol" sx={{ m: "0 0 8px", pl: 3 }}>
                            <li>On huggingface.co: <b>Settings → Access Tokens → Create new token</b>, type <b>Read</b>; copy it.
                                For a gated repo, also accept its terms on the repo's page while signed in.</li>
                            <li>Set it as the server's environment variable <code>HF_TOKEN</code>. Unraid: <b>Docker → JunctionRelay →
                                Edit</b>, paste it into <b>HF Token</b> (or add a <b>Variable</b> with key <code>HF_TOKEN</code>),
                                <b>Apply</b>. Plain Docker: <code>-e HF_TOKEN=…</code>.</li>
                            <li>Back here, <b>Refresh</b>.</li>
                        </Box>
                        <p><b>Fine-tunes</b> (uncensored, pruned/REAP, merges) are their own models even when the uploader
                            tagged them as a quant of the base.</p>
                        <p><b>3. Folders that aren't models</b> (tools, image-gen, mixed folders) - set <b>Holds</b> to "Not a model",
                            or pick the model by hand. A hand choice always wins and survives refreshes.</p>
                        <p><b>Benchmarks are safe.</b> They carry the model's Hugging Face id, so deleting a catalog entry keeps
                            them - they re-attach when a folder with that model is back. Its serving rows, published scores and
                            fit verdicts are deleted with it.
                            Everything here is also an MCP tool (<code>models_storage</code>, <code>models_set_storage_location</code>,
                            <code>models_set_folder_sources</code>, <code>models_refresh_storage</code>,
                            <code>models_assign_storage_folder</code>).</p>
                    </AccordionDetails>
                </Accordion>
                {error && <Typography color="error" variant="body2">{error}</Typography>}

                <Table size="small">
                    <TableHead>
                        <TableRow sx={TABLE_HEADER_ROW_SX}>
                            {["Name", "Path", "GB", "Folders", "Refreshed", ""].map(h =>
                                <TableCell key={h} sx={TABLE_HEADER_CELL_SX}>{h}</TableCell>)}
                        </TableRow>
                    </TableHead>
                    <TableBody>
                        {locations.map(l => {
                            const mine = folders.filter(f => f.locationId === l.id);
                            return (
                                <TableRow key={l.id} hover sx={{ cursor: "pointer" }}
                                    onClick={() => setForm({ id: l.id, name: l.name, path: l.path, sortOrder: String(l.sortOrder) })}>
                                    <TableCell sx={{ ...TABLE_CELL_SX, fontWeight: 600 }}>{l.name}</TableCell>
                                    <TableCell sx={TABLE_CELL_SX}>
                                        {l.path}
                                        {l.lastScanError && <Typography variant="caption" color="error" display="block">{l.lastScanError}</Typography>}
                                    </TableCell>
                                    <TableCell sx={TABLE_CELL_SX} align="right">{gb(mine.reduce((s, f) => s + f.sizeBytes, 0)).toFixed(1)}</TableCell>
                                    <TableCell sx={TABLE_CELL_SX} align="right">{mine.length}</TableCell>
                                    <TableCell sx={TABLE_CELL_SX}>{l.lastScannedAt ? new Date(l.lastScannedAt + (l.lastScannedAt.endsWith("Z") ? "" : "Z")).toLocaleString() : "never"}</TableCell>
                                    <TableCell sx={TABLE_CELL_SX} align="right">
                                        <IconButton size="small" disabled={busy}
                                            onClick={ev => { ev.stopPropagation(); call(`/api/models/storage/locations/${l.id}`, { method: "DELETE" }); }}>
                                            <DeleteIcon fontSize="small" />
                                        </IconButton>
                                    </TableCell>
                                </TableRow>
                            );
                        })}
                        {locations.length === 0 && (
                            <TableRow><TableCell colSpan={6} sx={{ ...TABLE_CELL_SX, color: "text.secondary" }}>No locations yet - add one below.</TableCell></TableRow>
                        )}
                    </TableBody>
                </Table>

                <Box sx={{ display: "grid", gridTemplateColumns: "1fr 2fr 80px auto", gap: 1, alignItems: "start" }}>
                    <TextField label="Name" size="small" value={form.name} placeholder="Hot"
                        onChange={e => setForm(f => ({ ...f, name: e.target.value }))} />
                    <TextField label="Path" size="small" value={form.path} placeholder="/storage/hot/Models"
                        onChange={e => setForm(f => ({ ...f, path: e.target.value }))} />
                    <TextField label="Order" size="small" value={form.sortOrder}
                        onChange={e => setForm(f => ({ ...f, sortOrder: e.target.value }))} />
                    <Box sx={{ display: "flex", gap: 1 }}>
                        <Button variant="contained" size="small" sx={{ height: 40 }}
                            disabled={busy || !form.name.trim() || !form.path.trim()} onClick={saveLocation}>
                            {form.id === null ? "Add" : "Save"}
                        </Button>
                        {form.id !== null && <Button size="small" sx={{ height: 40 }} onClick={() => setForm(emptyForm)}>New</Button>}
                    </Box>
                </Box>

                {folders.length > 0 && (
                    <>
                        <Typography variant="subtitle2" sx={{ mt: 1 }}>Folders</Typography>
                        <Table size="small">
                            <TableHead>
                                <TableRow sx={TABLE_HEADER_ROW_SX}>
                                    {["Location", "Folder", "GB", "Source repo (Hugging Face)", "Model", "Superseded by", "Holds"].map(h =>
                                        <TableCell key={h} sx={TABLE_HEADER_CELL_SX}>{h}</TableCell>)}
                                </TableRow>
                            </TableHead>
                            <TableBody>
                                {sortedFolders.map(f => (
                                    <TableRow key={f.id}>
                                        <TableCell sx={TABLE_CELL_SX}>{locName.get(f.locationId) ?? "?"}</TableCell>
                                        <TableCell sx={TABLE_CELL_SX}>{f.folder}</TableCell>
                                        <TableCell sx={TABLE_CELL_SX} align="right">{gb(f.sizeBytes).toFixed(1)}</TableCell>
                                        <TableCell sx={{ ...TABLE_CELL_SX, minWidth: 240 }}>
                                            <TextField size="small" fullWidth disabled={busy} key={`${f.id}-${f.sourceRepo ?? ""}`}
                                                defaultValue={f.sourceRepo ?? ""} placeholder="owner/repo"
                                                onBlur={e => setSource(f, e.target.value)}
                                                onKeyDown={e => { if (e.key === "Enter") (e.target as HTMLInputElement).blur(); }}
                                                inputProps={{ style: { fontSize: 12.5, fontFamily: "monospace" } }} />
                                        </TableCell>
                                        <TableCell sx={{ ...TABLE_CELL_SX, fontSize: 12.5, maxWidth: 260 }}>
                                            {f.upstreamRemoved
                                                ? <><span>{f.hfId ?? "—"}</span><Typography variant="caption" color="warning.main" display="block">⚠ Upstream removed - this copy may be the last</Typography></>
                                                : f.hfError
                                                ? <Typography variant="caption" color="error">{f.hfError}</Typography>
                                                : f.hfId ?? (f.sourceRepo ? <Typography variant="caption" color="text.secondary">refresh to resolve</Typography> : "—")}
                                        </TableCell>
                                        <TableCell sx={{ ...TABLE_CELL_SX, minWidth: 200 }}>
                                            <TextField size="small" fullWidth disabled={busy} key={`${f.id}-s-${f.supersededBy ?? ""}`}
                                                defaultValue={f.supersededBy ?? ""} placeholder="the build that replaced it"
                                                onBlur={e => setSuperseded(f, e.target.value)}
                                                onKeyDown={e => { if (e.key === "Enter") (e.target as HTMLInputElement).blur(); }}
                                                inputProps={{ style: { fontSize: 12.5 } }} />
                                        </TableCell>
                                        <TableCell sx={{ ...TABLE_CELL_SX, minWidth: 240 }}>
                                            <TextField select size="small" fullWidth disabled={busy}
                                                value={choiceOf(f)} onChange={e => assign(f, e.target.value)}>
                                                <MenuItem value="auto">
                                                    {f.assigned ? "Match by name" : `Matched: ${f.modelId != null ? nameOf.get(f.modelId) ?? `#${f.modelId}` : "— unmatched"}`}
                                                </MenuItem>
                                                <MenuItem value="none">Not a model</MenuItem>
                                                <MenuItem value="new">New model from this folder</MenuItem>
                                                {[...entries].sort((a, b) => a.name.localeCompare(b.name)).map(e =>
                                                    <MenuItem key={e.id} value={String(e.id)}>{e.name}</MenuItem>)}
                                            </TextField>
                                        </TableCell>
                                    </TableRow>
                                ))}
                            </TableBody>
                        </Table>
                    </>
                )}
            </DialogContent>
            <DialogActions>
                <Button startIcon={<RefreshIcon />} disabled={busy || locations.length === 0}
                    onClick={() => call("/api/models/storage/refresh", { method: "POST" })}>
                    {busy ? "Working…" : "Refresh"}
                </Button>
                <Button onClick={onClose}>Close</Button>
            </DialogActions>
        </Dialog>
    );
};

export default StorageLocationsDialog;
