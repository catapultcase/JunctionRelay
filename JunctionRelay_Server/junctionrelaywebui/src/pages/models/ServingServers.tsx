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
import { forwardRef, useImperativeHandle, useMemo, useState } from "react";
import {
    Alert, Autocomplete, Box, Button, Card, CardContent, Checkbox, Chip, CircularProgress, Dialog, DialogActions,
    DialogContent, DialogTitle, FormControlLabel, IconButton, MenuItem, TextField, Tooltip, Typography,
} from "@mui/material";
import ContentCopyIcon from "@mui/icons-material/ContentCopy";
import DeleteIcon from "@mui/icons-material/Delete";
import DnsIcon from "@mui/icons-material/Dns";
import EditIcon from "@mui/icons-material/Edit";
import StorageIcon from "@mui/icons-material/Storage";
import { type ColumnDefinition } from "@junctionrelay/styles";
import { errorMessage } from "../../utils/errors";
import { LabMachineRef } from "./modelsTypes";
import { BOX_KINDS, DEPRECATED_KINDS, ModelServer, SERVER_KINDS, ServingProfile, servingApi } from "./servingTypes";
import {
    AliasChip, ColumnPicker, ConfirmDialog, DataTable, InfoTip, Section, TableControls, useServingTable, useViewMode,
} from "./ServingShared";

// MODEL SERVERS: the catalog. A server is defined once here - its own alias, a driver kind, a head
// machine, its workers and the driver's control block - and exists whether or not the active
// profile uses it. Which servers run is a Profile's business, not this table's.

interface ServerForm {
    // The stored row an edit started from: the save replaces the whole row, so the fields this
    // dialog does not show (the contract version it last poked for) go back as they came.
    original: ModelServer | null;
    id: number;
    alias: string;
    displayName: string;
    kind: string;
    machineId: number | null;
    workerMachineIds: number[];
    controlJson: string;
    enabled: boolean;
}

interface Props {
    servers: ModelServer[];
    // Which profiles hold each server: the Profiles column.
    profiles: ServingProfile[];
    machines: Map<number, string>;
    // false until the page's first read is back.
    loaded: boolean;
    onChanged: () => void;
}

// An agent server's key, as the dialog holds it. `shown` is a key generated here: it is on screen
// until the dialog closes and is never read back from the server.
interface KeyState {
    set: boolean;
    shown: string | null;
    paste: string;
    busy: boolean;
    error: string | null;
    confirm: "rotate" | "revoke" | null;
}
const NO_KEY: KeyState = { set: false, shown: null, paste: "", busy: false, error: null, confirm: null };

const kindLabel = (k: string) => DEPRECATED_KINDS.has(k) ? `${k} (deprecated)` : k;

// What the page's own buttons reach in here.
export interface ServingServersHandle { add: () => void }

// Every column says one thing: Alias is the server's own id, Profiles names the profiles that
// run it (the active one green), Enabled is the switch.
const COLUMNS: ColumnDefinition<string>[] = [
    { field: "name", label: "Name", sortable: true, alwaysVisible: true },
    { field: "alias", label: "Alias", sortable: true },
    { field: "kind", label: "Kind", sortable: true },
    { field: "head", label: "Head machine", sortable: true },
    { field: "workers", label: "Worker machines", sortable: true },
    { field: "profiles", label: "Profiles", sortable: true },
    { field: "enabled", label: "Enabled", sortable: true },
    { field: "actions", label: "Actions", align: "right", pinned: "end", alwaysVisible: true, width: 100 },
];

const BLANK: ServerForm = { original: null, id: 0, alias: "", displayName: "", kind: "llama-swap", machineId: null, workerMachineIds: [], controlJson: "", enabled: true };

const ServingServers = forwardRef<ServingServersHandle, Props>(({ servers, profiles, machines, loaded, onChanged }, ref) => {
    const [viewMode, setViewMode] = useViewMode("models_serving_servers_view_mode");
    const table = useServingTable("models_serving_servers", COLUMNS, { orderBy: "name", order: "asc" });
    const [deleting, setDeleting] = useState<ModelServer | null>(null);
    const [form, setForm] = useState<ServerForm | null>(null);
    const [formError, setFormError] = useState<string | null>(null);
    const [saving, setSaving] = useState(false);
    const [error, setError] = useState<string | null>(null);
    const [key, setKey] = useState<KeyState>(NO_KEY);

    const machineOptions = useMemo<LabMachineRef[]>(
        () => Array.from(machines, ([id, name]) => ({ id, name })).sort((a, b) => a.name.localeCompare(b.name)),
        [machines]);
    const machineName = (id: number | null | undefined) => id == null ? "" : machines.get(id) ?? `machine #${id}`;

    const openForm = (s: ModelServer | null) => {
        setForm(s == null ? BLANK : {
            original: s,
            id: s.id,
            alias: s.alias,
            displayName: s.displayName ?? "",
            kind: s.kind,
            machineId: s.machineId,
            workerMachineIds: s.workerMachineIds ?? [],
            controlJson: s.controlJson ?? "",
            enabled: s.enabled,
        });
        setFormError(null);
        setKey({ ...NO_KEY, set: !!s?.keySet });
    };

    const closeForm = () => {
        // A key that was generated or rotated changes the row's keySet: re-read the table.
        const changed = key.shown !== null || (form?.original != null && key.set !== !!form.original.keySet);
        setForm(null);
        setKey(NO_KEY);
        if (changed) onChanged();
    };

    // Generate (or rotate: the old key stops at once), set a key made on the box, or revoke.
    const keyAction = async (action: "generate" | "paste" | "revoke") => {
        if (!form?.id) return;
        setKey(k => ({ ...k, busy: true, error: null, confirm: null }));
        try {
            if (action === "revoke") {
                await servingApi(`targets/${form.id}/key`, { method: "DELETE" });
                setKey(k => ({ ...k, busy: false, set: false, shown: null }));
            } else {
                const r = await servingApi<{ configured: boolean; key?: string }>(`targets/${form.id}/key`,
                    { body: action === "paste" ? { key: key.paste.trim() } : {} });
                setKey(k => ({ ...k, busy: false, set: r.configured, shown: r.key ?? null, paste: "" }));
            }
        } catch (e) {
            setKey(k => ({ ...k, busy: false, error: errorMessage(e) }));
        }
    };

    const save = async () => {
        if (!form) return;
        setSaving(true);
        try {
            await servingApi<ModelServer>("targets", {
                body: {
                    ...(form.original ?? {}),
                    id: form.id || undefined,
                    alias: form.alias.trim(),
                    displayName: form.displayName.trim() || null,
                    kind: form.kind,
                    machineId: form.machineId,
                    workerMachineIds: BOX_KINDS.has(form.kind) ? form.workerMachineIds : [],
                    // Sent back exactly as stored unless it was edited: the server refuses a
                    // control block that newly names a host it does not know, a command or a key.
                    controlJson: form.controlJson.trim() ? form.controlJson : null,
                    enabled: form.enabled,
                },
            });
            setForm(null);
            setKey(NO_KEY);
            onChanged();
        } catch (e) {
            setFormError(errorMessage(e));
        } finally {
            setSaving(false);
        }
    };

    useImperativeHandle(ref, () => ({ add: () => openForm(null) }));

    const remove = async (s: ModelServer) => {
        setDeleting(null);
        try {
            await servingApi(`targets/${s.id}`, { method: "DELETE" });
            setError(null);
            onChanged();
        } catch (e) {
            setError(errorMessage(e));
        }
    };

    const workerNames = (s: ModelServer) => (s.workerMachineIds ?? []).map(machineName).join(", ");
    // The profiles that hold a server, the active one first.
    const profilesOf = (s: ModelServer) => profiles
        .filter(p => p.members.some(m => m.targetId === s.id))
        .sort((x, y) => Number(y.isActive) - Number(x.isActive) || x.name.localeCompare(y.name));
    const profileChips = (s: ModelServer) => {
        const ps = profilesOf(s);
        return ps.length === 0 ? <Typography variant="body2" color="text.secondary">None</Typography> : (
            <Box sx={{ display: "flex", gap: 0.5, flexWrap: "wrap" }}>
                {ps.map(p => <Chip key={p.id} size="small" label={p.name}
                    color={p.isActive ? "success" : "default"} variant={p.isActive ? "filled" : "outlined"} />)}
            </Box>
        );
    };
    // The kind, marked when it is deprecated or an agent has no key yet.
    const kindChips = (s: ModelServer) => (
        <Box sx={{ display: "flex", gap: 0.5, flexWrap: "wrap" }}>
            {DEPRECATED_KINDS.has(s.kind) ? (
                <Tooltip title="Drives the box over SSH and is going away: switch it to agent">
                    <Chip size="small" color="warning" variant="outlined" label={kindLabel(s.kind)} />
                </Tooltip>
            ) : <Chip size="small" label={s.kind} />}
            {s.kind === "agent" && !s.keySet && (
                <Tooltip title="JR has no key for this server's agent: Edit, then generate or set one">
                    <Chip size="small" color="warning" variant="outlined" label="No key" />
                </Tooltip>
            )}
        </Box>
    );
    const enabledChip = (s: ModelServer) => (
        <Chip size="small" label={s.enabled ? "Yes" : "No"} color={s.enabled ? "success" : "default"} variant="outlined" />
    );

    const sortValue = (s: ModelServer, field: string): string | number => {
        switch (field) {
            case "alias": return s.alias;
            case "kind": return s.kind;
            case "head": return machineName(s.machineId);
            case "workers": return workerNames(s);
            case "profiles": return profilesOf(s).map(p => `${p.isActive ? 0 : 1}${p.name}`).join(",") || "~";
            case "enabled": return s.enabled ? 0 : 1;
            default: return s.displayName ?? s.alias;
        }
    };

    const actions = (s: ModelServer) => (
        <Box sx={{ display: "flex", justifyContent: "flex-end", gap: 0.5 }}>
            <Tooltip title="Edit">
                <IconButton size="small" onClick={() => openForm(s)}><EditIcon fontSize="small" /></IconButton>
            </Tooltip>
            <Tooltip title="Delete">
                <IconButton size="small" onClick={() => setDeleting(s)}><DeleteIcon fontSize="small" /></IconButton>
            </Tooltip>
        </Box>
    );

    const renderCell = (s: ModelServer, field: string) => {
        switch (field) {
            case "name": return (
                <Box sx={{ display: "flex", alignItems: "center", gap: 1 }}>
                    <DnsIcon fontSize="small" color="action" />
                    <Typography fontWeight="medium">{s.displayName ?? s.alias}</Typography>
                </Box>
            );
            case "alias": return <AliasChip alias={s.alias} />;
            case "kind": return kindChips(s);
            case "head": return machineName(s.machineId) || "-";
            case "workers": return workerNames(s) || "-";
            case "profiles": return profileChips(s);
            case "enabled": return enabledChip(s);
            case "actions": return actions(s);
            default: return "-";
        }
    };

    const emptyText = "No model servers found";

    const card = (s: ModelServer, mode: "standard" | "mini") => (
        <Card variant="outlined" sx={{ display: "flex", flexDirection: "column", height: "100%", opacity: s.enabled ? 1 : 0.7 }}>
            <CardContent sx={{ flex: 1, display: "flex", flexDirection: "column", gap: 1, p: mode === "mini" ? 1 : 2, "&:last-child": { pb: mode === "mini" ? 1 : 2 } }}>
                <Box sx={{ display: "flex", alignItems: "center", gap: 1, minWidth: 0 }}>
                    <DnsIcon fontSize="small" color="action" />
                    <Typography variant={mode === "mini" ? "body2" : "body1"} fontWeight="medium" noWrap sx={{ flex: 1 }}>
                        {s.displayName ?? s.alias}
                    </Typography>
                </Box>
                <Box sx={{ display: "flex", gap: 0.5, flexWrap: "wrap" }}>
                    <AliasChip alias={s.alias} />
                    {mode === "standard" && kindChips(s)}
                    {!s.enabled && <Chip size="small" variant="outlined" label="Disabled" />}
                </Box>
                {mode === "standard" && (
                    <>
                        <Typography variant="body2" color="text.secondary">
                            {[machineName(s.machineId), workerNames(s)].filter(Boolean).join(" + ") || "No Lab machine"}
                        </Typography>
                        {profileChips(s)}
                    </>
                )}
                <Box sx={{ flex: 1 }} />
                {actions(s)}
            </CardContent>
        </Card>
    );

    const active = servers.filter(s => s.inActiveProfile).length;

    return (
        <>
            <Section storageKey="models_serving_servers_expanded" defaultExpanded viewMode={viewMode}
                icon={<StorageIcon color="primary" />}
                title={<>Model servers ({loaded ? servers.length : "..."})</>}
                chips={<>
                    {loaded && <Chip size="small" label={`${active} in the active profile`} />}
                    <InfoTip title="Everything that can serve an endpoint: one machine, or a head plus its workers. A server is defined once and stays here whether or not a profile runs it; Profiles says which do." />
                </>}
                controls={<TableControls table={table} viewMode={viewMode} onViewMode={setViewMode} />}>
                {error && <Alert severity="error" sx={{ m: 2 }} onClose={() => setError(null)}>{error}</Alert>}
                {!loaded ? (
                    <Box sx={{ display: "flex", justifyContent: "center", padding: 3 }}>
                        <CircularProgress size={24} />
                    </Box>
                ) : (
                    <DataTable table={table} rows={servers} rowKey={s => s.id} renderCell={renderCell} sortValue={sortValue}
                        emptyText={emptyText} dimmed={s => !s.enabled} viewMode={viewMode} renderCard={card} />
                )}
            </Section>

            <ColumnPicker table={table} />

            <ConfirmDialog open={deleting !== null} color="error" confirmLabel="Delete"
                title={`Delete the model server ${deleting?.alias ?? ""}?`}
                onCancel={() => setDeleting(null)} onConfirm={() => deleting && remove(deleting)}>
                <Typography variant="body2">The box itself is untouched.</Typography>
            </ConfirmDialog>

            <Dialog open={form !== null} onClose={closeForm} maxWidth="sm" fullWidth>
                <DialogTitle>{form?.id ? `Edit ${form.alias}` : "Add model server"}</DialogTitle>
                <DialogContent>
                    {form && (
                    <Box sx={{ display: "flex", flexDirection: "column", gap: 2, mt: 1 }}>
                        {formError && <Alert severity="error">{formError}</Alert>}
                        <TextField size="small" label="Name" value={form.displayName}
                            onChange={e => setForm(f => f && ({ ...f, displayName: e.target.value }))}
                            helperText="How the card reads, e.g. Sparks A+B" />
                        <TextField size="small" label="Alias" required value={form.alias}
                            onChange={e => setForm(f => f && ({ ...f, alias: e.target.value }))}
                            helperText="The server's own id: unique among all model servers, and what its engine answers with" />
                        <TextField select size="small" label="Kind" value={form.kind}
                            onChange={e => setForm(f => f && ({ ...f, kind: e.target.value }))}
                            helperText="agent = a head plus workers, driven through the model server agent on the head; llama-swap and static are one machine">
                            {/* A kind this build does not list still shows, so a row is never silently rewritten. */}
                            {Array.from(new Set<string>([...SERVER_KINDS, form.kind])).map(k => <MenuItem key={k} value={k}>{kindLabel(k)}</MenuItem>)}
                        </TextField>
                        {DEPRECATED_KINDS.has(form.kind) && (
                            <Alert severity="warning">
                                tp-cluster drives the box over SSH and is going away. Install the model server agent on the
                                head (ModelServerAgent/ in the repo), then switch this server to agent with
                                {" "}<code>{"{\"url\":\"http://<head>:8790\"}"}</code> and give it the agent's key.
                            </Alert>
                        )}
                        <Autocomplete size="small" options={machineOptions} getOptionLabel={m => m.name}
                            isOptionEqualToValue={(a, b) => a.id === b.id}
                            value={machineOptions.find(m => m.id === form.machineId) ?? null}
                            onChange={(_, v) => setForm(f => f && ({
                                ...f, machineId: v?.id ?? null, workerMachineIds: f.workerMachineIds.filter(w => w !== v?.id),
                            }))}
                            renderInput={params => <TextField {...params} label="Head machine" helperText="The Lab machine that serves the API" />} />
                        <Autocomplete multiple size="small" disabled={!BOX_KINDS.has(form.kind)}
                            options={machineOptions.filter(m => m.id !== form.machineId)} getOptionLabel={m => m.name}
                            isOptionEqualToValue={(a, b) => a.id === b.id}
                            value={machineOptions.filter(m => form.workerMachineIds.includes(m.id))}
                            onChange={(_, vs) => setForm(f => f && ({ ...f, workerMachineIds: vs.map(v => v.id) }))}
                            renderInput={params => <TextField {...params} label="Worker machines"
                                helperText={BOX_KINDS.has(form.kind) ? "The other Lab machines in the cluster; none = the head alone" : "An agent server only"} />} />
                        <TextField size="small" label="Control JSON" multiline minRows={3} value={form.controlJson}
                            onChange={e => setForm(f => f && ({ ...f, controlJson: e.target.value }))}
                            sx={{ "& textarea": { fontFamily: "monospace" } }}
                            helperText="The driver's control block. A host must be a machine the server already knows; it refuses a new script, command or key written here" />
                        <FormControlLabel control={<Checkbox checked={form.enabled}
                            onChange={e => setForm(f => f && ({ ...f, enabled: e.target.checked }))} />} label="Enabled" />
                        {form.kind === "agent" && (
                            <Box sx={{ display: "flex", flexDirection: "column", gap: 1.5, borderTop: 1, borderColor: "divider", pt: 2 }}>
                                <Box sx={{ display: "flex", alignItems: "center", gap: 1 }}>
                                    <Typography variant="subtitle2">Agent key</Typography>
                                    {form.original?.kind === "agent" && (
                                        <Chip size="small" variant="outlined" color={key.set ? "success" : "warning"} label={key.set ? "Set" : "Not set"} />
                                    )}
                                    <InfoTip title="The bearer key JR presents to this server's agent. Stored encrypted; never shown again after it is generated. It must match /etc/model-server-agent/key on the head." />
                                </Box>
                                {form.original?.kind !== "agent" ? (
                                    <Typography variant="body2" color="text.secondary">Save the server as agent first, then set its key here.</Typography>
                                ) : (
                                    <>
                                        {key.error && <Alert severity="error" onClose={() => setKey(k => ({ ...k, error: null }))}>{key.error}</Alert>}
                                        {key.shown && (
                                            <Alert severity="info">
                                                Shown once: put it in /etc/model-server-agent/key on the head (root, mode 600) and restart the agent.
                                                <TextField size="small" fullWidth value={key.shown} sx={{ mt: 1, "& input": { fontFamily: "monospace" } }}
                                                    slotProps={{ input: { readOnly: true, endAdornment: (
                                                        <Tooltip title="Copy">
                                                            <IconButton size="small" onClick={() => navigator.clipboard?.writeText(key.shown ?? "")}>
                                                                <ContentCopyIcon fontSize="small" />
                                                            </IconButton>
                                                        </Tooltip>
                                                    ) } }} />
                                            </Alert>
                                        )}
                                        <Box sx={{ display: "flex", gap: 1, flexWrap: "wrap" }}>
                                            {key.set ? (
                                                <>
                                                    <Button size="small" variant="outlined" disabled={key.busy} onClick={() => setKey(k => ({ ...k, confirm: "rotate" }))}>Rotate</Button>
                                                    <Button size="small" variant="outlined" color="error" disabled={key.busy} onClick={() => setKey(k => ({ ...k, confirm: "revoke" }))}>Revoke</Button>
                                                </>
                                            ) : (
                                                <Button size="small" variant="outlined" disabled={key.busy} onClick={() => keyAction("generate")}>Generate</Button>
                                            )}
                                        </Box>
                                        <Box sx={{ display: "flex", gap: 1, alignItems: "flex-start" }}>
                                            <TextField size="small" type="password" fullWidth autoComplete="off" label="Or use a key made on the box"
                                                value={key.paste} onChange={e => setKey(k => ({ ...k, paste: e.target.value }))}
                                                helperText="At least 32 characters; replaces the stored key" />
                                            <Button size="small" variant="outlined" sx={{ mt: 0.5 }} disabled={key.busy || key.paste.trim().length < 32}
                                                onClick={() => keyAction("paste")}>Set</Button>
                                        </Box>
                                    </>
                                )}
                            </Box>
                        )}
                    </Box>
                    )}
                </DialogContent>
                <DialogActions>
                    <Button onClick={closeForm}>{key.shown ? "Close" : "Cancel"}</Button>
                    <Button variant="contained" disabled={saving || !form?.alias.trim()} onClick={save}>Save</Button>
                </DialogActions>
            </Dialog>
            <ConfirmDialog open={key.confirm !== null} color={key.confirm === "revoke" ? "error" : "primary"}
                confirmLabel={key.confirm === "revoke" ? "Revoke" : "Rotate"}
                title={key.confirm === "revoke" ? `Revoke ${form?.alias ?? ""}'s agent key?` : `Rotate ${form?.alias ?? ""}'s agent key?`}
                onCancel={() => setKey(k => ({ ...k, confirm: null }))}
                onConfirm={() => keyAction(key.confirm === "revoke" ? "revoke" : "generate")}>
                <Typography variant="body2">
                    {key.confirm === "revoke"
                        ? "JR stops reaching this server's agent until a key is set again."
                        : "The old key stops at once: JR cannot reach the agent until the new key is on the head."}
                </Typography>
            </ConfirmDialog>
        </>
    );
});

export default ServingServers;
