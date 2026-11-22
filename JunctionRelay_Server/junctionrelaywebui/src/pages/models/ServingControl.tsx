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
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useLocation, useNavigate } from "react-router-dom";
import {
    Alert, Box, Button, Chip, CircularProgress, Divider, Paper, Tab,
    Tabs, Tooltip, Typography,
} from "@mui/material";
import AddIcon from "@mui/icons-material/Add";
import DnsIcon from "@mui/icons-material/Dns";
import ExtensionIcon from "@mui/icons-material/Extension";
import DownloadIcon from "@mui/icons-material/Download";
import PlayArrowIcon from "@mui/icons-material/PlayArrow";
import RefreshIcon from "@mui/icons-material/Refresh";
import RestartAltIcon from "@mui/icons-material/RestartAlt";
import SdStorageIcon from "@mui/icons-material/SdStorage";
import SyncIcon from "@mui/icons-material/Sync";
import WarningAmberIcon from "@mui/icons-material/WarningAmber";
import { type ColumnDefinition } from "@junctionrelay/styles";
import { usePageTitle } from "../../hooks/usePageTitle";
import { errorMessage } from "../../utils/errors";
import { ModelsCatalogEntry, ModelsServingAssignment, fetchMachineNames } from "./modelsTypes";
import {
    HeldRow, Integration, IntegrationStatusMap, IntegrationType, IntegrationsStatus, ModelServer, Picker, PresetRow,
    ServerRow, ServingJob, ServingProfile, integrationAliases, phaseColor, serverAliases, servingApi,
} from "./servingTypes";
import {
    AliasChip, ColumnPicker, ConfirmDialog, DataTable, InfoTip, Section, StateChip, TableControls, useServingTable,
    useViewMode,
} from "./ServingShared";
import ServingProfiles from "./ServingProfiles";
import ServingServers, { ServingServersHandle } from "./ServingServers";
import ServingIntegrations, { ServingIntegrationsHandle } from "./ServingIntegrations";

// The SERVING page as a CONTROL PANEL:
//   Profiles bar  - which model servers run together (a slim bar; it opens to the list)
//   Serving tab   - the ACTIVE profile's servers: what each serves, and the LOAD that changes it
//   Model servers - the catalog every profile picks from
//   Integrations  - the apps bound to the aliases, and their true-up
//
// ⛔ NOTHING HERE IS SITE DATA. Servers, profiles, presets, integrations and their types come
// from the server, so a new box is a row, never a build.
//
// A card's picker is what the BOX can load: each preset it holds, joined to its catalog entry,
// with a presence badge - served, staged, archive or absent. Stage transfers the weights without
// swapping. The card offers LOAD, Restart and Stage; it has no Rollback button.
//
// An alias is the id integrations bind to and it does not change when the checkpoint does; the
// capabilities it carries (window, slots) do, which is why a true-up runs after a switch.

const ACTIVE = new Set(["queued", "staging", "loading"]);

// The selected tab lives in the URL hash, so a reload (or a link) lands on the same tab.
const TABS = ["serving", "servers", "integrations"] as const;
type TabId = typeof TABS[number];

// The card's window label follows the integrations' rule: 1048576 reads 1M, smaller reads in
// thousands (262144 -> 262K), so the page says what the contract says.
const fmtCtx = (n?: number | null) =>
    !n ? "?" : n >= 1048576 ? `${Math.round(n / 1048576)}M` : `${Math.round(n / 1000)}K`;

const badgeColor = (badge: string): "success" | "info" | "warning" | "default" => {
    switch (badge) {
        case "served": return "success";
        case "staged": return "info";
        case "archive": return "warning";
        default: return "default";
    }
};

const PRESET_COLUMNS: ColumnDefinition<string>[] = [
    { field: "name", label: "Preset", sortable: true, alwaysVisible: true },
    { field: "badge", label: "Weights", sortable: true },
    { field: "model", label: "Model", sortable: true },
    { field: "quant", label: "Quant", sortable: true },
    { field: "sizeGb", label: "Size", sortable: true, align: "right" },
    { field: "actions", label: "Actions", align: "right", pinned: "end", alwaysVisible: true, width: 200 },
];

const HELD_COLUMNS: ColumnDefinition<string>[] = [
    { field: "name", label: "Checkpoint", sortable: true, alwaysVisible: true },
    { field: "quant", label: "Quant", sortable: true },
    { field: "size", label: "Size", sortable: true, align: "right" },
    { field: "preset", label: "Loaded by preset", sortable: true },
    { field: "actions", label: "Actions", align: "right", pinned: "end", alwaysVisible: true, width: 200 },
];

// The box reports a cache size as du prints it ("190G", "16K"): bytes, so Size sorts by size.
const heldBytes = (size: string): number => {
    const m = /^([\d.]+)\s*([KMGT]?)/i.exec(size.trim());
    if (!m) return 0;
    return parseFloat(m[1]) * Math.pow(1024, " KMGT".indexOf(m[2].toUpperCase() || " "));
};

const isRunning = (p: PresetRow | undefined) => p != null && (p.running || p.badge === "served");

// Why a preset's Stage is off, or what it does when it is on.
const stageHint = (p: PresetRow) =>
    !p.stageable ? "This preset has no loader: its serve script stages its own weights"
        : p.badge === "served" ? "Already served: its weights are on the box"
        : p.badge === "staged" ? "Already staged: its weights are on the box"
        : "Copy the weights only; the serving model stays up";

interface Ask { server: ModelServer; action: "serve" | "restart"; preset: string }

interface CardProps {
    server: ModelServer;
    job: ServingJob | null;
    machineLine: string;
    served: ModelsServingAssignment | undefined;
    servedName: string | undefined;
    picker: Picker | undefined;
    integrations: Integration[];
    integrationStatus: IntegrationStatusMap;
    busy: boolean;
    onLoad: (ask: Ask) => void;
    onStage: (server: ModelServer, preset: string) => void;
}

const ServerCard = ({ server, job, machineLine, served, servedName, picker, integrations, integrationStatus, busy, onLoad, onStage }: CardProps) => {
    // Open or closed is remembered per server; the SSD inventory starts closed.
    const [presetView, setPresetView] = useViewMode(`models_serving_presets_${server.id}_view_mode`);
    const [heldView, setHeldView] = useViewMode(`models_serving_ssd_${server.id}_view_mode`);
    const presetTable = useServingTable(`models_serving_presets_${server.id}`, PRESET_COLUMNS, { orderBy: "badge", order: "asc" });
    const heldTable = useServingTable(`models_serving_ssd_${server.id}`, HELD_COLUMNS, { orderBy: "name", order: "asc" });

    const aliases = serverAliases(server);
    const shared = aliases.filter(a => a.toLowerCase() !== server.alias.toLowerCase());
    const active = job != null && ACTIVE.has(job.phase);
    const locked = active || !server.enabled || busy;
    const held = picker?.held ?? [];
    // One chip per integration and alias of this card it binds to (none listed = all).
    const bound = integrations.flatMap(c => {
        const mine = integrationAliases(c).map(a => a.toLowerCase());
        return aliases.filter(a => mine.length === 0 || mine.includes(a.toLowerCase())).map(alias => ({ c, alias }));
    });

    const loadButton = (preset: string, running: boolean, label?: string) => (
        <Button size="small" variant="outlined" disabled={locked} sx={{ whiteSpace: "nowrap" }}
            startIcon={running ? <RestartAltIcon /> : <PlayArrowIcon />}
            onClick={() => onLoad({ server, action: running ? "restart" : "serve", preset })}>
            {label ?? (running ? "Restart" : "LOAD")}
        </Button>
    );

    const presetModel = (p: PresetRow) => p.modelName ?? p.catalog ?? "";
    // served first, then staged, archive, absent: the order the badge reads in.
    const badgeRank = (badge: string) => { const i = ["served", "staged", "archive"].indexOf(badge); return i < 0 ? 3 : i; };
    const presetSort = (p: PresetRow, field: string): string | number => {
        switch (field) {
            case "badge": return badgeRank(p.badge);
            case "model": return presetModel(p);
            case "quant": return p.quant ?? "";
            case "sizeGb": return p.sizeGb ?? 0;
            default: return p.name;
        }
    };
    const presetCell = (p: PresetRow, field: string) => {
        switch (field) {
            case "badge": return <Chip size="small" color={badgeColor(p.badge)} label={p.badge} />;
            case "name": return <Typography fontWeight="medium">{p.name}</Typography>;
            case "model": return presetModel(p) || "-";
            case "quant": return p.quant ?? "-";
            case "sizeGb": return p.sizeGb ? `${p.sizeGb.toFixed(1)} GB` : "-";
            case "actions": return (
                <Box sx={{ display: "flex", justifyContent: "flex-end", gap: 1 }}>
                    {loadButton(p.name, isRunning(p))}
                    <Tooltip title={stageHint(p)}>
                        <span>
                            <Button size="small" variant="outlined" color="secondary" startIcon={<DownloadIcon />}
                                disabled={locked || p.badge === "served" || p.badge === "staged" || !p.stageable}
                                onClick={() => onStage(server, p.name)}>
                                Stage
                            </Button>
                        </span>
                    </Tooltip>
                </Box>
            );
            default: return "-";
        }
    };

    const heldPreset = (h: HeldRow) => (h.presets ?? [])[0];
    const heldSort = (h: HeldRow, field: string): string | number => {
        switch (field) {
            case "quant": return h.quant ?? "";
            case "size": return heldBytes(h.size);
            case "preset": return heldPreset(h) ?? "";
            default: return h.modelName ?? h.repo;
        }
    };
    const heldCell = (h: HeldRow, field: string) => {
        const preset = heldPreset(h);
        switch (field) {
            case "name": return <Typography fontWeight="medium">{h.modelName ?? h.repo}</Typography>;
            case "quant": return h.quant ?? "-";
            case "size": return h.size;
            case "preset": return preset ?? "-";
            case "actions": {
                if (!preset) return <Tooltip title="No preset loads this checkpoint, so it cannot be served"><Chip size="small" variant="outlined" label="No preset" /></Tooltip>;
                return isRunning(picker?.presets.find(p => p.name === preset))
                    ? <Chip size="small" color="success" label="Running" />
                    : loadButton(preset, false);
            }
            default: return "-";
        }
    };

    return (
        <>
        {/* Header: who this is, what it runs and how it is doing - the whole story when closed */}
        <Section storageKey={`models_serving_server_${server.id}_expanded`} defaultExpanded viewMode="content"
            dimmed={!server.enabled}
            icon={<DnsIcon color="primary" />}
            title={server.displayName ?? server.alias}
            chips={<>
                <Tooltip title="Alias: the id integrations bind to. It stays the same when the model changes.">
                    <span><AliasChip alias={server.alias} /></span>
                </Tooltip>
                {served ? (
                    <>
                        <Chip size="small" label={`${servedName ?? `model #${served.modelId}`}${served.quant ? ` · ${served.quant}` : ""}`} />
                        <Chip size="small" label={`${fmtCtx(served.contextTokens)} window`} />
                        {served.slots ? <Chip size="small" label={`${served.slots} stream${served.slots > 1 ? "s" : ""}`} /> : null}
                    </>
                ) : (
                    <Chip size="small" label="nothing served" />
                )}
            </>}
            controls={<>
                {!server.enabled && <Chip size="small" variant="outlined" label="Disabled" />}
                {shared.length > 0 && (
                    <Tooltip title={`Shared in this profile: one pool of streams between ${aliases.length} aliases`}>
                        <Chip size="small" variant="outlined" color="info" label={`Also ${shared.join(", ")}`} />
                    </Tooltip>
                )}
                <Tooltip title={job ? `Last job: ${job.action}` : "No job has run on this server"}>
                    <Chip size="small" variant="outlined" color={phaseColor(job?.phase)} label={job ? job.phase : "idle"}
                        icon={active ? <CircularProgress size={12} color="inherit" /> : undefined} />
                </Tooltip>
            </>}>
            <Box sx={{ display: "flex", flexDirection: "column", gap: 2 }}>
            {/* What runs, and who is bound to it, side by side; the tables below take the full width */}
            <Box sx={{ display: "grid", gap: 3, alignItems: "start", gridTemplateColumns: { xs: "minmax(0, 1fr)", md: "repeat(2, minmax(0, 1fr))" } }}>
                {/* Running */}
                <Box>
                    <Box sx={{ display: "flex", alignItems: "baseline", gap: 1, mb: 0.5 }}>
                        <Typography variant="subtitle2" color="text.secondary">Running</Typography>
                        <Typography variant="caption" color="text.secondary">{server.kind} on {machineLine}</Typography>
                    </Box>
                    {served == null ? (
                        <Typography variant="body2" color="text.secondary">
                            Nothing recorded as served. A LOAD writes the row.
                        </Typography>
                    ) : (
                        <>
                            <Typography fontWeight="medium" sx={{ overflowWrap: "anywhere" }}>
                                {servedName ?? `model #${served.modelId}`}{served.quant ? ` · ${served.quant}` : ""}
                            </Typography>
                            <Box sx={{ display: "flex", gap: 0.5, flexWrap: "wrap", mt: 0.5 }}>
                                <Chip size="small" variant="outlined" label={`${fmtCtx(served.contextTokens)} window`} />
                                {served.slots ? <Chip size="small" variant="outlined" label={`${served.slots} stream${served.slots > 1 ? "s" : ""}`} /> : null}
                                {served.kvPrecision && <Chip size="small" variant="outlined" label={`KV ${served.kvPrecision}`} />}
                                {served.thinking && <Chip size="small" variant="outlined" label={`thinking ${served.thinking}`} />}
                            </Box>
                        </>
                    )}
                </Box>

                {/* Integrations bound to this card's aliases */}
                <Box>
                    <Box sx={{ display: "flex", alignItems: "center", gap: 0.5, mb: 0.5 }}>
                        <Typography variant="subtitle2" color="text.secondary">Integrations</Typography>
                        <InfoTip title="Which apps true up to this server. Full/High/Brief are each app's own tiers; this card carries the window, output cap and vision they share." />
                    </Box>
                    {bound.length === 0 ? (
                        <Typography variant="body2" color="text.secondary">None registered.</Typography>
                    ) : (
                        <Box sx={{ display: "flex", flexWrap: "wrap", gap: 0.5 }}>
                            {bound.map(({ c, alias }) => (
                                <StateChip key={`${c.id}:${alias}`} st={integrationStatus[c.id]?.[alias]}
                                    label={`${c.name}${aliases.length > 1 ? ` (${alias})` : ""}`} />
                            ))}
                        </Box>
                    )}
                </Box>
            </Box>

                {/* Presets */}
                <Box>
                    <Box sx={{ display: "flex", alignItems: "center", gap: 0.5, mb: 0.5 }}>
                        <Typography variant="subtitle2" color="text.secondary">
                            Presets{picker ? ` (${picker.presets.length})` : ""}
                        </Typography>
                        <InfoTip title="The recipes this box can load: a checkpoint, a quant and a loader. LOAD swaps the box; Restart reloads the preset it already runs; Stage only copies weights." />
                        <Box sx={{ flex: 1 }} />
                        <TableControls table={presetTable} viewMode={presetView} onViewMode={setPresetView} />
                    </Box>
                    {picker == null ? (
                        <Box sx={{ display: "flex", alignItems: "center", gap: 1, py: 1 }}>
                            <CircularProgress size={16} />
                            <Typography variant="body2" color="text.secondary">Reading the box...</Typography>
                        </Box>
                    ) : (
                        <>
                            <DataTable table={presetTable} rows={picker.presets} rowKey={p => p.name} renderCell={presetCell} sortValue={presetSort}
                                viewMode={presetView} emptyText="No presets found (a llama-swap or static box loads its own models)" />
                            <Box sx={{ display: "flex", alignItems: "center", gap: 0.5, mt: 1 }}>
                                <WarningAmberIcon fontSize="small" color="warning" />
                                <Typography variant="caption" color="text.secondary">
                                    LOAD or Restart ends every request on this server while it works.
                                </Typography>
                            </Box>
                        </>
                    )}
                </Box>

                {/* The box's own cache: closed until asked for */}
                <Section nested storageKey={`models_serving_server_${server.id}_ssd_expanded`} defaultExpanded={false}
                    viewMode={heldView}
                    icon={<SdStorageIcon color="primary" fontSize="small" />}
                    title={<>On this box's SSD ({picker ? held.length : "..."})</>}
                    chips={<InfoTip title="Every checkpoint in the box's own cache. A preset can load it; without one it cannot be served." />}
                    controls={<>
                        {picker?.heldError && <Chip size="small" variant="outlined" color="warning" label="Not read" />}
                        <TableControls table={heldTable} viewMode={heldView} onViewMode={setHeldView} />
                    </>}>
                    {picker?.heldError && (
                        <Alert severity="warning" sx={{ m: 2 }}>
                            The box's cache could not be read: {picker.heldError}
                        </Alert>
                    )}
                    {picker == null ? (
                        <Box sx={{ display: "flex", justifyContent: "center", padding: 3 }}>
                            <CircularProgress size={24} />
                        </Box>
                    ) : (
                        <DataTable table={heldTable} rows={held} rowKey={h => h.repo} renderCell={heldCell} sortValue={heldSort}
                            viewMode={heldView} emptyText="No checkpoints found" />
                    )}
                </Section>

                {/* The last job, quietly */}
                {job && (
                    <Box>
                        <Divider sx={{ mb: 1 }} />
                        <Typography variant="caption" color="text.secondary" sx={{ display: "block" }}>
                            Job #{job.id} · {job.action} · {job.preset ?? "last_good"} · {job.step ?? job.phase}
                            {job.finishedAt ? ` · ended ${new Date(job.finishedAt).toLocaleString()}` : ""}
                        </Typography>
                        {job.note && (
                            <Typography variant="caption" color={job.phase === "failed" ? "error" : "text.secondary"} sx={{ display: "block", overflowWrap: "anywhere" }}>
                                {job.note}
                            </Typography>
                        )}
                    </Box>
                )}
            </Box>
        </Section>
        <ColumnPicker table={presetTable} />
        <ColumnPicker table={heldTable} />
        </>
    );
};

const ServingControl = () => {
    usePageTitle("Serving");
    const location = useLocation();
    const navigate = useNavigate();

    const [servers, setServers] = useState<ServerRow[]>([]);
    const [profiles, setProfiles] = useState<ServingProfile[]>([]);
    const [assignments, setAssignments] = useState<ModelsServingAssignment[]>([]);
    const [catalog, setCatalog] = useState<ModelsCatalogEntry[]>([]);
    const [machines, setMachines] = useState<Map<number, string>>(new Map());
    const [pickers, setPickers] = useState<Record<number, Picker>>({});
    const [integrations, setIntegrations] = useState<Integration[]>([]);
    const [integrationStatus, setIntegrationStatus] = useState<IntegrationStatusMap>({});
    const [integrationTypes, setIntegrationTypes] = useState<IntegrationType[]>([]);
    const [error, setError] = useState<string | null>(null);
    const [loaded, setLoaded] = useState(false);
    const [busy, setBusy] = useState<number | null>(null);
    // The LOAD or Restart waiting on its confirm.
    const [ask, setAsk] = useState<Ask | null>(null);

    const serversRef = useRef<ServingServersHandle>(null);
    const integrationsRef = useRef<ServingIntegrationsHandle>(null);

    const tab: TabId = TABS.find(t => `#${t}` === location.hash) ?? "serving";
    const setTab = useCallback((t: TabId) => navigate({ hash: t }, { replace: true }), [navigate]);

    // The light half: servers, their jobs, the profiles, the serving rows and the integrations.
    // Polled while a job runs. Only the servers are required; the rest leave their section empty.
    const load = useCallback(async () => {
        try {
            const optional = <T,>(p: Promise<T>) => p.catch(() => null);
            const [rows, profs, aRes, cRes, integs, st, names] = await Promise.all([
                servingApi<ServerRow[]>("targets"),
                optional(servingApi<ServingProfile[]>("profiles")),
                fetch("/api/models/serving"),
                fetch("/api/models/catalog"),
                optional(servingApi<Integration[]>("integrations")),
                optional(servingApi<IntegrationsStatus>("integrations/status")),
                fetchMachineNames(),
            ]);
            setServers(rows);
            if (profs) setProfiles(profs);
            if (aRes.ok) setAssignments(await aRes.json());
            if (cRes.ok) setCatalog(await cRes.json());
            if (integs) setIntegrations(integs);
            if (st) setIntegrationStatus(Object.fromEntries((st.integrations ?? []).map(c => [c.id, c.status])));
            setMachines(names);
            setError(null);
        } catch (e) {
            setError(errorMessage(e));
        } finally {
            setLoaded(true);
        }
    }, []);

    // The picker costs a round trip to the box, so it is read on demand - not on every poll.
    const loadPicker = useCallback(async (alias: string, serverId: number) => {
        try {
            const q = new URLSearchParams({ target: alias });
            const body = await servingApi<Partial<Picker>>(`catalog?${q}`);
            setPickers(p => ({ ...p, [serverId]: { heldError: body.heldError ?? null, held: body.held ?? [], presets: body.presets ?? [] } }));
        } catch (e) {
            setError(errorMessage(e));
        }
    }, []);

    // Only the active profile's servers get a card (and a picker): the rest cannot be loaded.
    const cards = useMemo(() => servers.filter(r => r.target.inActiveProfile), [servers]);
    const cardKey = cards.map(r => r.target.id).join(",");

    // The page's Refresh: the light half plus every card's picker (the box's presets and cache).
    const refreshAll = useCallback(() => {
        load();
        cards.forEach(({ target }) => loadPicker(target.alias, target.id));
    }, [load, loadPicker, cards]);

    useEffect(() => { load(); }, [load]);

    // The integration types are data shipped with the server: read once.
    useEffect(() => {
        servingApi<IntegrationType[]>("integration-types").then(setIntegrationTypes).catch(() => setIntegrationTypes([]));
    }, []);

    // First picker read once a card is known - at load, and when a profile switch brings a new one.
    useEffect(() => {
        cards.forEach(({ target }) => {
            if (!pickers[target.id]) loadPicker(target.alias, target.id);
        });
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [cardKey]);

    // Poll only while something is moving.
    const anyActive = servers.some(r => r.job && ACTIVE.has(r.job.phase));
    useEffect(() => {
        if (!anyActive) return;
        const id = window.setInterval(load, 5000);
        return () => window.clearInterval(id);
    }, [anyActive, load]);

    // A job that just ended changed what the box holds and serves: re-read its picker once.
    const prevActive = useRef(false);
    useEffect(() => {
        if (prevActive.current && !anyActive) {
            cards.forEach(({ target }) => loadPicker(target.alias, target.id));
        }
        prevActive.current = anyActive;
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [anyActive]);

    const catalogById = useMemo(() => new Map(catalog.map(c => [c.id, c])), [catalog]);
    const allServers = useMemo(() => servers.map(r => r.target), [servers]);
    const activeProfile = profiles.find(p => p.isActive);

    // Every alias an integration could bind to: the active profile's first, then each server's own.
    const aliasOptions = useMemo(() => {
        const seen = new Set<string>();
        for (const s of allServers) if (s.inActiveProfile) serverAliases(s).forEach(a => seen.add(a));
        for (const s of allServers) seen.add(s.alias);
        return Array.from(seen);
    }, [allServers]);

    // The serving row carries the server's OWN alias (the id its engine answers with), whichever
    // alias an integration reached it by.
    const servedRow = (server: ModelServer) =>
        assignments.find(a => a.machineId === server.machineId && a.status === "active" &&
                              (a.alias ?? "").toLowerCase() === server.alias.toLowerCase());

    const machineLine = (server: ModelServer) => {
        const head = server.machineId != null ? machines.get(server.machineId) : undefined;
        const workers = (server.workerMachineIds ?? []).map(id => machines.get(id) ?? `machine #${id}`);
        return [head, ...workers].filter(Boolean).join(" + ") ||
            (server.machineId == null ? "a box not in the Lab inventory" : `machine #${server.machineId}`);
    };

    const run = async (t: ModelServer, action: string, preset?: string) => {
        setBusy(t.id);
        try {
            await servingApi("serve", { body: { target: t.alias, preset: preset ?? "", action, requestedBy: "page" } });
            setError(null);
            await load();
        } catch (e) {
            setError(errorMessage(e));
        } finally {
            setBusy(null);
        }
    };

    const confirmAsk = () => {
        if (!ask) return;
        const { server, action, preset } = ask;
        setAsk(null);
        run(server, action, preset);
    };

    return (
        <Box sx={{ padding: 2 }}>
            <Typography variant="h6" sx={{ mb: 2 }}>Serving</Typography>

            <Box sx={{ display: "flex", gap: 2, mb: 3, flexWrap: "wrap" }}>
                <Button variant="contained" color="primary" size="small" startIcon={<AddIcon />}
                    onClick={() => { setTab("servers"); serversRef.current?.add(); }}>
                    Add model server
                </Button>
                <Button variant="contained" color="primary" size="small" startIcon={<ExtensionIcon />}
                    onClick={() => { setTab("integrations"); integrationsRef.current?.add(); }}>
                    Add integration
                </Button>
                <Tooltip title="Poke every integration that takes a poke to run its true-up now">
                    <span>
                        <Button variant="outlined" size="small" startIcon={<SyncIcon />} disabled={integrations.length === 0}
                            onClick={() => { setTab("integrations"); integrationsRef.current?.trueUpAll(); }}>
                            True up all
                        </Button>
                    </span>
                </Tooltip>
                <Button variant="outlined" size="small" startIcon={<RefreshIcon />} onClick={refreshAll}>
                    Refresh
                </Button>
            </Box>

            {error && <Alert severity="error" sx={{ mb: 2 }} onClose={() => setError(null)}>{error}</Alert>}

            <ServingProfiles profiles={profiles} servers={allServers} onChanged={load} />

            <Paper sx={{ display: "flex", flexDirection: "column" }}>
                <Box sx={{ borderBottom: 1, borderColor: "divider", px: 2 }}>
                    <Tabs value={tab} onChange={(_, v: TabId) => setTab(v)} variant="scrollable" scrollButtons="auto">
                        <Tab value="serving" label={loaded ? `Serving (${cards.length})` : "Serving"} />
                        <Tab value="servers" label={loaded ? `Model servers (${servers.length})` : "Model servers"} />
                        <Tab value="integrations" label={loaded ? `Integrations (${integrations.length})` : "Integrations"} />
                    </Tabs>
                </Box>

                {/* Every panel stays mounted: its dialogs open from the buttons above whichever tab shows. */}
                <Box role="tabpanel" sx={{ display: tab === "serving" ? "block" : "none" }}>
                    {!loaded ? (
                        <Box sx={{ display: "flex", justifyContent: "center", padding: 3 }}>
                            <CircularProgress size={24} />
                        </Box>
                    ) : cards.length === 0 ? (
                        <Typography color="text.secondary" sx={{ textAlign: "center", py: 3 }}>
                            {servers.length === 0
                                ? "No model servers yet. Add one with Add model server."
                                : `The active profile${activeProfile ? ` “${activeProfile.name}”` : ""} has no model servers. Edit it under Profiles, or activate another.`}
                        </Typography>
                    ) : (
                        cards.map(({ target, job }) => {
                            const served = servedRow(target);
                            return (
                                <ServerCard key={target.id} server={target} job={job}
                                    machineLine={machineLine(target)}
                                    served={served}
                                    servedName={served ? catalogById.get(served.modelId)?.name : undefined}
                                    picker={pickers[target.id]}
                                    integrations={integrations} integrationStatus={integrationStatus}
                                    busy={busy === target.id}
                                    onLoad={setAsk}
                                    onStage={(s, preset) => run(s, "stage", preset)} />
                            );
                        })
                    )}
                </Box>

                <Box role="tabpanel" sx={{ display: tab === "servers" ? "block" : "none" }}>
                    <ServingServers ref={serversRef} servers={allServers} profiles={profiles} machines={machines} loaded={loaded} onChanged={load} />
                </Box>

                <Box role="tabpanel" sx={{ display: tab === "integrations" ? "block" : "none" }}>
                    <ServingIntegrations ref={integrationsRef} integrations={integrations} status={integrationStatus}
                        types={integrationTypes} machines={machines} aliasOptions={aliasOptions} loaded={loaded} onChanged={load} />
                </Box>
            </Paper>

            <ConfirmDialog open={ask !== null} color="warning" onCancel={() => setAsk(null)} onConfirm={confirmAsk}
                title={ask ? `${ask.action === "restart" ? "Restart" : "LOAD"} ${ask.preset} on ${ask.server.alias}?` : ""}
                confirmLabel={ask?.action === "restart" ? "Restart" : "LOAD"}>
                {ask && (
                    <Alert severity="warning">
                        This ends every request on <strong>{ask.server.displayName ?? ask.server.alias}</strong> while it{" "}
                        {ask.action === "restart" ? "stops and starts again" : "loads"}. A cluster takes minutes.
                    </Alert>
                )}
            </ConfirmDialog>
        </Box>
    );
};

export default ServingControl;
