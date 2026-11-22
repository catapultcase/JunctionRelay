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
import { Fragment, forwardRef, useImperativeHandle, useMemo, useState, type ReactNode } from "react";
import {
    Alert, Autocomplete, Box, Button, Card, CardContent, Checkbox, Chip,
    CircularProgress, Collapse, Dialog, DialogActions, DialogContent, DialogTitle, Divider, FormControl,
    FormControlLabel, IconButton, InputLabel, List, ListItemButton, ListItemIcon, ListItemText, MenuItem, Modal, Paper,
    Select, TextField, Tooltip, Typography,
} from "@mui/material";
import ChatIcon from "@mui/icons-material/Chat";
import CodeIcon from "@mui/icons-material/Code";
import DeleteIcon from "@mui/icons-material/Delete";
import EditIcon from "@mui/icons-material/Edit";
import ExpandLessIcon from "@mui/icons-material/ExpandLess";
import ExpandMoreIcon from "@mui/icons-material/ExpandMore";
import ExtensionIcon from "@mui/icons-material/Extension";
import SmartToyIcon from "@mui/icons-material/SmartToy";
import SyncIcon from "@mui/icons-material/Sync";
import {
    MODAL_ACTIONS_SX, MODAL_CONTENT_SX, MODAL_FORM_AREA_SX, MODAL_GROUP_HEADER_SX, MODAL_HEADER_SX,
    MODAL_INSTRUCTIONS_CONTENT_SX, MODAL_INSTRUCTIONS_PANEL_SX, MODAL_INSTRUCTIONS_TOGGLE_SX, MODAL_LEFT_PANEL_SX,
    MODAL_LIST_ITEM_ICON_SX, MODAL_LIST_ITEM_SX, MODAL_MOBILE_DROPDOWN_SX, MODAL_MOBILE_GROUP_HEADER_SX,
    MODAL_RIGHT_PANEL_SX, MODAL_SHELL_SX, MODAL_TITLE_SX, MODAL_TYPE_DESCRIPTION_SX, type ColumnDefinition,
} from "@junctionrelay/styles";
import { errorMessage } from "../../utils/errors";
import { LabMachineRef } from "./modelsTypes";
import { renderSummary } from "./SummaryMarkdown";
import {
    Integration, IntegrationStatusMap, IntegrationType,
    deliveryOf, integrationAliases, servingApi,
} from "./servingTypes";
import {
    AliasChip, ColumnPicker, ConfirmDialog, DataTable, InfoTip, Section, StateChip, TableControls, useServingTable,
    useViewMode,
} from "./ServingShared";

// INTEGRATIONS: the apps that bind to aliases. The server never writes an app's files; it
// publishes the contract and pokes the app to run its own true-up, and the app reports the
// contract version it applied. What an app IS comes from the type catalog (data on the server),
// which also carries the setup text shown when one is added.

const COLUMNS: ColumnDefinition<string>[] = [
    { field: "name", label: "Name", sortable: true, alwaysVisible: true },
    { field: "type", label: "Type", sortable: true },
    { field: "machine", label: "Machine", sortable: true },
    { field: "aliases", label: "Aliases", sortable: true },
    { field: "delivery", label: "Delivery", sortable: true },
    { field: "status", label: "True-up", sortable: true },
    { field: "lastResult", label: "Last result", sortable: true },
    { field: "lastSeenAt", label: "Last report", sortable: true, defaultHidden: true },
    { field: "actions", label: "Actions", align: "right", pinned: "end", alwaysVisible: true, width: 130 },
];

// The icon follows the type's CATEGORY (data from the server), so a new type needs no build.
const categoryIcon = (category: string | undefined, fontSize: "small" | "medium" = "small"): ReactNode => {
    switch ((category ?? "").toLowerCase()) {
        case "coding": return <CodeIcon fontSize={fontSize} color="action" />;
        case "chat": return <ChatIcon fontSize={fontSize} color="action" />;
        case "agent": return <SmartToyIcon fontSize={fontSize} color="action" />;
        default: return <ExtensionIcon fontSize={fontSize} color="action" />;
    }
};

interface IntegrationForm {
    // The stored row an edit started from: the save sends the whole row back, so what this dialog
    // does not show (what the app last reported) is not lost.
    original: Integration | null;
    id: number;
    name: string;
    appType: string;
    machineId: number | null;
    aliases: string[];
    pokeJson: string;
    enabled: boolean;
}

interface Props {
    integrations: Integration[];
    status: IntegrationStatusMap;
    types: IntegrationType[];
    machines: Map<number, string>;
    // Every alias worth offering: the active profile's, plus each model server's own.
    aliasOptions: string[];
    // false until the page's first read is back.
    loaded: boolean;
    onChanged: () => void;
}

// What the page's own buttons reach in here.
export interface ServingIntegrationsHandle { add: () => void; trueUpAll: () => void }

// The delivery a type starts with: a webhook, or none (pull-only - the app re-reads on its own timer).
const pokeTemplate = (defaultPoke: string | undefined): string =>
    defaultPoke === "webhook" ? '{"type":"webhook","url":""}' : '{"type":"none"}';

const ServingIntegrations = forwardRef<ServingIntegrationsHandle, Props>((
    { integrations, status, types, machines, aliasOptions, loaded, onChanged }, ref) => {
    const [viewMode, setViewMode] = useViewMode("models_serving_integrations_view_mode");
    const table = useServingTable("models_serving_integrations", COLUMNS, { orderBy: "name", order: "asc" });
    const [deleting, setDeleting] = useState<Integration | null>(null);
    const [showSetup, setShowSetup] = useState(true);
    // null = closed; a form with no appType = Add before its type is picked.
    const [form, setForm] = useState<IntegrationForm | null>(null);
    const [formError, setFormError] = useState<string | null>(null);
    const [saving, setSaving] = useState(false);
    const [error, setError] = useState<string | null>(null);
    const [pokeResult, setPokeResult] = useState<string | null>(null);
    const [poking, setPoking] = useState(false);

    const typeById = useMemo(() => new Map(types.map(t => [t.id, t])), [types]);
    const machineOptions = useMemo<LabMachineRef[]>(
        () => Array.from(machines, ([id, name]) => ({ id, name })).sort((a, b) => a.name.localeCompare(b.name)),
        [machines]);

    const openAdd = () => {
        setForm({ original: null, id: 0, name: "", appType: "", machineId: null, aliases: [], pokeJson: '{"type":"none"}', enabled: true });
        setFormError(null);
    };

    const openEdit = (c: Integration) => {
        setForm({
            original: c,
            id: c.id,
            name: c.name,
            appType: c.appType || "custom",
            machineId: c.machineId,
            aliases: integrationAliases(c),
            pokeJson: c.pokeJson || '{"type":"none"}',
            enabled: c.enabled,
        });
        setFormError(null);
    };

    const pickType = (t: IntegrationType) =>
        setForm(f => f && ({ ...f, appType: t.id, pokeJson: pokeTemplate(t.defaultPoke) }));

    const save = async () => {
        if (!form) return;
        setSaving(true);
        try {
            await servingApi<Integration>("integrations", {
                body: {
                    ...(form.original ?? {}),
                    id: form.id || undefined,
                    name: form.name.trim(),
                    appType: form.appType,
                    machineId: form.machineId,
                    aliasesJson: form.aliases.length ? JSON.stringify(form.aliases) : null,
                    pokeJson: form.pokeJson,
                    enabled: form.enabled,
                },
            });
            setForm(null);
            onChanged();
        } catch (e) {
            setFormError(errorMessage(e));
        } finally {
            setSaving(false);
        }
    };

    const remove = async (c: Integration) => {
        setDeleting(null);
        try {
            await servingApi(`integrations/${c.id}`, { method: "DELETE" });
            setError(null);
            onChanged();
        } catch (e) {
            setError(errorMessage(e));
        }
    };

    const poke = async (integrationId?: number) => {
        setPoking(true);
        try {
            const body = await servingApi<unknown>("poke", { body: { integrationId, all: integrationId == null } });
            const lines = Array.isArray(body)
                ? body.map((r: { name?: string; message?: string }) => `${r.name ?? "?"}: ${r.message ?? ""}`) : [];
            setPokeResult(lines.join("; ") || "nothing to true up");
            setError(null);
            onChanged();
        } catch (e) {
            setError(errorMessage(e));
        } finally {
            setPoking(false);
        }
    };

    useImperativeHandle(ref, () => ({ add: openAdd, trueUpAll: () => { if (!poking) poke(); } }));

    const formType = form?.appType ? typeById.get(form.appType) : undefined;
    const adding = form !== null && form.id === 0;
    const machineName = (c: Integration) => c.machineId == null ? "" : machines.get(c.machineId) ?? `machine #${c.machineId}`;
    const typeName = (c: Integration) => typeById.get(c.appType)?.name ?? (c.appType || "custom");

    // The type list of Add, grouped by the category the server gives each type.
    const typeGroups = useMemo(() => {
        const groups = new Map<string, IntegrationType[]>();
        for (const t of types) groups.set(t.category, [...(groups.get(t.category) ?? []), t]);
        return Array.from(groups, ([name, items]) => ({ name, items }));
    }, [types]);

    const aliasText = (c: Integration) => integrationAliases(c).join(", ") || "all";
    // One word when every alias it binds to stands the same; else each alias says its own.
    const states = (c: Integration) => Object.entries(status[c.id] ?? {});
    const statusText = (c: Integration) => {
        const all = Array.from(new Set(states(c).map(([, st]) => st.state)));
        return all.length === 0 ? "unknown" : all.length === 1 ? all[0] : "mixed";
    };
    const reported = (c: Integration) => c.lastSeenAt ? new Date(c.lastSeenAt).toLocaleString() : "never";

    const sortValue = (c: Integration, field: string): string | number => {
        switch (field) {
            case "type": return typeName(c);
            case "machine": return machineName(c);
            case "aliases": return aliasText(c);
            case "delivery": return deliveryOf(c);
            case "status": return statusText(c);
            case "lastResult": return c.lastResult ?? "";
            case "lastSeenAt": return c.lastSeenAt ? new Date(c.lastSeenAt).getTime() : 0;
            default: return c.name;
        }
    };

    const aliasChips = (c: Integration) => {
        const aliases = integrationAliases(c);
        return (
            <Box sx={{ display: "flex", gap: 0.5 }}>
                {aliases.length === 0
                    ? <Tooltip title="Every alias in the active profile"><Chip size="small" variant="outlined" label="all" /></Tooltip>
                    : aliases.map(a => <AliasChip key={a} alias={a} />)}
            </Box>
        );
    };

    const statusChips = (c: Integration) => {
        const all = states(c);
        const word = statusText(c);
        return (
            <Box sx={{ display: "flex", gap: 0.5, flexWrap: "wrap" }}>
                {word === "mixed"
                    ? all.map(([alias, st]) => <StateChip key={alias} label={`${alias} · ${st.state}`} st={st} />)
                    : <StateChip label={word} st={all[0]?.[1]} detail={all.map(([alias, st]) => `${alias}: ${st.state}`).join(", ")} />}
            </Box>
        );
    };

    const lastResult = (c: Integration) => (
        <Tooltip title={c.lastResult ? `${c.lastResult} (reported ${reported(c)})` : ""}>
            <Typography variant="body2" noWrap color={(c.lastResult ?? "").startsWith("failed") ? "error" : undefined} sx={{ maxWidth: 240 }}>
                {c.lastResult ?? "-"}
            </Typography>
        </Tooltip>
    );

    const actions = (c: Integration) => {
        const pullOnly = deliveryOf(c) === "pull-only";
        return (
            <Box sx={{ display: "flex", justifyContent: "flex-end", gap: 0.5 }}>
                <Tooltip title={pullOnly ? "Pull-only: it reads the contract itself and is never poked"
                    : !c.enabled ? "Off: it is skipped, not queued" : "True up now"}>
                    <span>
                        <IconButton size="small" disabled={poking || !c.enabled || pullOnly} onClick={() => poke(c.id)}>
                            <SyncIcon fontSize="small" />
                        </IconButton>
                    </span>
                </Tooltip>
                <Tooltip title="Edit">
                    <IconButton size="small" onClick={() => openEdit(c)}><EditIcon fontSize="small" /></IconButton>
                </Tooltip>
                <Tooltip title="Delete">
                    <IconButton size="small" onClick={() => setDeleting(c)}><DeleteIcon fontSize="small" /></IconButton>
                </Tooltip>
            </Box>
        );
    };

    const renderCell = (c: Integration, field: string) => {
        switch (field) {
            case "name": return (
                <Box sx={{ display: "flex", alignItems: "center", gap: 1 }}>
                    {categoryIcon(typeById.get(c.appType)?.category)}
                    <Typography fontWeight="medium">{c.name}</Typography>
                    {!c.enabled && <Chip size="small" variant="outlined" label="Off" />}
                </Box>
            );
            case "type": return <Chip size="small" label={typeName(c)} />;
            case "machine": return machineName(c) || "-";
            case "aliases": return aliasChips(c);
            case "delivery": return <Chip size="small" variant="outlined" label={deliveryOf(c)} />;
            case "status": return statusChips(c);
            case "lastResult": return lastResult(c);
            case "lastSeenAt": return reported(c);
            case "actions": return actions(c);
            default: return "-";
        }
    };

    const emptyText = "No integrations found";

    // The fields Add and Edit share.
    const fields = form && (
        <>
            <TextField size="small" fullWidth label="Name" required value={form.name}
                onChange={e => setForm(f => f && ({ ...f, name: e.target.value }))}
                helperText="The name the app reports as when it says which contract version it applied" />
            <Autocomplete size="small" fullWidth options={machineOptions} getOptionLabel={m => m.name}
                isOptionEqualToValue={(a, b) => a.id === b.id}
                value={machineOptions.find(m => m.id === form.machineId) ?? null}
                onChange={(_, v) => setForm(f => f && ({ ...f, machineId: v?.id ?? null }))}
                renderInput={params => <TextField {...params} label="Machine (optional)" helperText="The Lab machine the app runs on" />} />
            <Autocomplete multiple freeSolo size="small" fullWidth options={aliasOptions}
                value={form.aliases}
                onChange={(_, vs) => setForm(f => f && ({ ...f, aliases: vs.map(v => String(v).trim()).filter(Boolean) }))}
                renderInput={params => <TextField {...params} label="Aliases" helperText="The aliases it binds to; none = every alias in the active profile" />} />
            <TextField size="small" fullWidth label="Delivery (poke JSON)" multiline minRows={3} value={form.pokeJson}
                onChange={e => setForm(f => f && ({ ...f, pokeJson: e.target.value }))}
                sx={{ "& textarea": { fontFamily: "monospace" } }}
                helperText='{"type":"none"} for pull-only (the app re-reads on its own timer), or {"type":"webhook","url":"..."} (an allow-listed host; the push carries the Integration key as its bearer token)' />
            <FormControlLabel control={<Checkbox checked={form.enabled}
                onChange={e => setForm(f => f && ({ ...f, enabled: e.target.checked }))} />} label="Enabled" />
        </>
    );

    const setupText = formType?.setup && (
        <>
            {renderSummary(formType.setup)}
            {(formType.uses ?? []).length > 0 && (
                <Typography variant="body2" color="text.secondary">
                    Applies from the contract: {(formType.uses ?? []).join(", ")}
                </Typography>
            )}
        </>
    );

    const card = (c: Integration, mode: "standard" | "mini") => (
        <Card variant="outlined" sx={{ display: "flex", flexDirection: "column", height: "100%", opacity: c.enabled ? 1 : 0.7 }}>
            <CardContent sx={{ flex: 1, display: "flex", flexDirection: "column", gap: 1, p: mode === "mini" ? 1 : 2, "&:last-child": { pb: mode === "mini" ? 1 : 2 } }}>
                <Box sx={{ display: "flex", alignItems: "center", gap: 1, minWidth: 0 }}>
                    {categoryIcon(typeById.get(c.appType)?.category)}
                    <Tooltip title={c.name}>
                        <Typography variant={mode === "mini" ? "body2" : "body1"} fontWeight="medium" noWrap sx={{ flex: 1 }}>
                            {c.name}
                        </Typography>
                    </Tooltip>
                    {!c.enabled && <Chip size="small" variant="outlined" label="Off" />}
                </Box>
                {statusChips(c)}
                {mode === "standard" && (
                    <>
                        <Box sx={{ display: "flex", gap: 0.5, flexWrap: "wrap" }}>
                            <Chip size="small" label={typeName(c)} />
                            <Chip size="small" variant="outlined" label={deliveryOf(c)} />
                            {aliasChips(c)}
                        </Box>
                        {machineName(c) && <Typography variant="body2" color="text.secondary">{machineName(c)}</Typography>}
                        <Box sx={{ minWidth: 0 }}>{lastResult(c)}</Box>
                    </>
                )}
                <Box sx={{ flex: 1 }} />
                {actions(c)}
            </CardContent>
        </Card>
    );

    // The bar's own summary: how many are trued up, and how many wait on a true-up.
    const counts = integrations.reduce((n, c) => {
        const w = statusText(c);
        if (w === "trued up") n.ok++; else if (w === "pending" || w === "mixed") n.pending++;
        return n;
    }, { ok: 0, pending: 0 });

    return (
        <>
            <Section storageKey="models_serving_integrations_expanded" defaultExpanded viewMode={viewMode}
                icon={<ExtensionIcon color="primary" />}
                title={<>Integrations ({loaded ? integrations.length : "..."})</>}
                chips={<>
                    {loaded && counts.ok > 0 && <Chip size="small" color="success" variant="outlined" label={`${counts.ok} trued up`} />}
                    {loaded && counts.pending > 0 && <Chip size="small" color="warning" variant="outlined" label={`${counts.pending} pending`} />}
                    <InfoTip title={
                        <>
                            The apps that bind to an alias. When an alias's contract changes (a new model, window,
                            streams or vision, or a profile switch) the server pokes the integrations bound to it and
                            each runs its own true-up. Pull-only integrations read the contract themselves and are
                            never poked. One that is off is skipped, not queued.<br /><br />
                            <strong>trued up</strong>: the contract version it applied matches.<br />
                            <strong>pending</strong>: the contract moved and its true-up has not run yet.<br />
                            <strong>unknown</strong>: it has never reported.<br />
                            <strong>not in profile</strong>: the active profile does not map that alias.
                        </>
                    } />
                </>}
                controls={<TableControls table={table} viewMode={viewMode} onViewMode={setViewMode} />}>
                {pokeResult && <Alert severity="info" sx={{ m: 2 }} onClose={() => setPokeResult(null)}>{pokeResult}</Alert>}
                {error && <Alert severity="error" sx={{ m: 2 }} onClose={() => setError(null)}>{error}</Alert>}
                {!loaded ? (
                    <Box sx={{ display: "flex", justifyContent: "center", padding: 3 }}>
                        <CircularProgress size={24} />
                    </Box>
                ) : (
                    <DataTable table={table} rows={integrations} rowKey={c => c.id} renderCell={renderCell} sortValue={sortValue}
                        emptyText={emptyText} dimmed={c => !c.enabled} viewMode={viewMode} renderCard={card} />
                )}
            </Section>

            <ColumnPicker table={table} />

            <ConfirmDialog open={deleting !== null} color="error" confirmLabel="Delete"
                title={`Delete the integration ${deleting?.name ?? ""}?`}
                onCancel={() => setDeleting(null)} onConfirm={() => deleting && remove(deleting)}>
                <Typography variant="body2">The app's own config is untouched.</Typography>
            </ConfirmDialog>

            {/* Add: the app's configuration modal - what the app is on the left, its form on the right */}
            <Modal open={adding} onClose={() => setForm(null)}>
                <Box sx={MODAL_SHELL_SX}>
                    <Box sx={MODAL_HEADER_SX}>
                        <Typography variant="h6" sx={MODAL_TITLE_SX}>Add Integration</Typography>
                        <Typography variant="caption" color="text.secondary">
                            An app that binds to an alias and trues up when its contract changes
                        </Typography>
                    </Box>
                    <Box sx={MODAL_CONTENT_SX}>
                        <Paper variant="outlined" sx={MODAL_LEFT_PANEL_SX}>
                            <List dense disablePadding>
                                {typeGroups.map((group, i) => (
                                    <Fragment key={group.name}>
                                        {i > 0 && <Divider />}
                                        <Typography variant="caption" sx={MODAL_GROUP_HEADER_SX}>{group.name}</Typography>
                                        {group.items.map(t => (
                                            <ListItemButton key={t.id} selected={form?.appType === t.id} onClick={() => pickType(t)} sx={MODAL_LIST_ITEM_SX}>
                                                <ListItemIcon sx={MODAL_LIST_ITEM_ICON_SX}>{categoryIcon(t.category)}</ListItemIcon>
                                                <ListItemText primary={t.name} primaryTypographyProps={{ variant: "body2", fontSize: "0.85rem" }} />
                                            </ListItemButton>
                                        ))}
                                    </Fragment>
                                ))}
                            </List>
                        </Paper>

                        <Box sx={MODAL_RIGHT_PANEL_SX}>
                            <Box sx={MODAL_FORM_AREA_SX}>
                                {formError && <Alert severity="error" sx={{ mb: 2 }}>{formError}</Alert>}
                                <Box sx={{ display: "flex", flexDirection: "column", gap: 2 }}>
                                    <Box sx={MODAL_MOBILE_DROPDOWN_SX}>
                                        <FormControl fullWidth size="small">
                                            <InputLabel id="integration-type-label">Type *</InputLabel>
                                            <Select labelId="integration-type-label" label="Type *" value={form?.appType ?? ""}
                                                onChange={e => { const t = typeById.get(e.target.value); if (t) pickType(t); }}>
                                                {typeGroups.map(group => [
                                                    <MenuItem key={`header-${group.name}`} disabled sx={MODAL_MOBILE_GROUP_HEADER_SX}>{group.name}</MenuItem>,
                                                    ...group.items.map(t => <MenuItem key={t.id} value={t.id}>{t.name}</MenuItem>),
                                                ])}
                                            </Select>
                                        </FormControl>
                                    </Box>
                                    {types.length === 0 ? (
                                        <Typography variant="body2" color="text.secondary">The server sent no integration types.</Typography>
                                    ) : !form?.appType ? (
                                        <Typography variant="body2" color="text.secondary">Select what the app is to continue.</Typography>
                                    ) : (
                                        <>
                                            <Alert severity="info" sx={MODAL_TYPE_DESCRIPTION_SX}>
                                                {formType?.name ?? form.appType}: {formType?.category ?? "other"} app,{" "}
                                                {formType?.defaultPoke && formType.defaultPoke !== "none" ? `delivery by ${formType.defaultPoke}` : "pull-only"} by default.
                                            </Alert>
                                            {fields}
                                        </>
                                    )}
                                </Box>
                            </Box>

                            {setupText && (
                                <Paper variant="outlined" sx={MODAL_INSTRUCTIONS_PANEL_SX}>
                                    <Box sx={MODAL_INSTRUCTIONS_TOGGLE_SX} onClick={() => setShowSetup(v => !v)}>
                                        <Typography variant="subtitle2">Setup Instructions</Typography>
                                        {showSetup ? <ExpandLessIcon /> : <ExpandMoreIcon />}
                                    </Box>
                                    <Collapse in={showSetup}>
                                        <Divider />
                                        <Box sx={MODAL_INSTRUCTIONS_CONTENT_SX}>{setupText}</Box>
                                    </Collapse>
                                </Paper>
                            )}

                            <Box sx={MODAL_ACTIONS_SX}>
                                <Button variant="outlined" size="small" onClick={() => setForm(null)} sx={{ order: { xs: 2, sm: 1 } }}>
                                    Cancel
                                </Button>
                                <Button variant="contained" size="small" onClick={save} sx={{ order: { xs: 1, sm: 2 } }}
                                    disabled={saving || !form?.appType || !form.name.trim()}>
                                    {saving ? "Creating..." : "Create Integration"}
                                </Button>
                            </Box>
                        </Box>
                    </Box>
                </Box>
            </Modal>

            {/* Edit: the same fields, the type as a picklist */}
            <Dialog open={form !== null && !adding} onClose={() => setForm(null)} maxWidth="sm" fullWidth>
                <DialogTitle>{form ? `Edit ${form.name}` : ""}</DialogTitle>
                <DialogContent>
                    {form && !adding && (
                        <Box sx={{ display: "flex", flexDirection: "column", gap: 2, mt: 1 }}>
                            {formError && <Alert severity="error">{formError}</Alert>}
                            <TextField select size="small" label="Type" value={form.appType}
                                onChange={e => setForm(f => f && ({ ...f, appType: e.target.value }))}>
                                {Array.from(new Set<string>([...types.map(t => t.id), form.appType])).map(id =>
                                    <MenuItem key={id} value={id}>{typeById.get(id)?.name ?? id}</MenuItem>)}
                            </TextField>
                            {fields}
                            {setupText && (
                                <Paper variant="outlined">
                                    <Box sx={MODAL_INSTRUCTIONS_TOGGLE_SX} onClick={() => setShowSetup(v => !v)}>
                                        <Typography variant="subtitle2">Setup Instructions</Typography>
                                        {showSetup ? <ExpandLessIcon /> : <ExpandMoreIcon />}
                                    </Box>
                                    <Collapse in={showSetup}>
                                        <Divider />
                                        <Box sx={MODAL_INSTRUCTIONS_CONTENT_SX}>{setupText}</Box>
                                    </Collapse>
                                </Paper>
                            )}
                        </Box>
                    )}
                </DialogContent>
                <DialogActions>
                    <Button onClick={() => setForm(null)}>Cancel</Button>
                    <Button variant="contained" disabled={saving || !form?.name.trim()} onClick={save}>Save</Button>
                </DialogActions>
            </Dialog>
        </>
    );
});

export default ServingIntegrations;
