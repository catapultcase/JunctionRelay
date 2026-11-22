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

import { Fragment, useCallback, useEffect, useState } from "react";
import {
    Accordion, AccordionDetails, AccordionSummary, Box, Button, Chip, Dialog,
    DialogActions, DialogContent, DialogTitle, IconButton, MenuItem, Select,
    Table, TableBody, TableCell, TableHead, TableRow, TextField, Tooltip,
    Typography
} from "@mui/material";
import ExpandMoreIcon from "@mui/icons-material/ExpandMore";
import KeyboardArrowRightIcon from "@mui/icons-material/KeyboardArrowRight";
import SettingsIcon from "@mui/icons-material/Settings";
import {
    ACCORDION_HEADER_BOX_SX, ACCORDION_SUMMARY_SX, ACCORDION_CONTROLS_SX,
    TABLE_CELL_SX, TABLE_HEADER_CELL_SX, TABLE_HEADER_ROW_SX,
    useColumnVisibility, ColumnPickerPopover, type ColumnDefinition
} from "@junctionrelay/styles";
import ColumnFilterButton, {
    BLANK, ColumnFilters, distinctValues, passesFilters
} from "../../components/Lab_Column_Filter";
import { usePageTitle } from "../../hooks/usePageTitle";
import {
    ModelsCatalogEntry, ModelsReferenceScore, ModelsStorageFolder, ModelsStorageLocation, fetchMachineNames,
} from "./modelsTypes";
import StorageLocationsDialog, { gb } from "./StorageLocationsDialog";
import FolderIcon from "@mui/icons-material/Folder";
import RefreshIcon from "@mui/icons-material/Refresh";
import {
    readRefPref, refLabel, refMetricsPresent, refScoresFor, usePersistedTableState, writeRefPref
} from "./benchmarkContract";

// THE MODELS WE OWN - one row per checkpoint+quant actually held (archive or
// a box's local disk), MEASURED sizes, cited scores. Serving facts (windows,
// KV precision, slots) live on the Serving tab and in benchmark configJson,
// not here. "Runs on" is ENTERED (here or models_update_model) as Lab machine
// ids on the entry - never derived from the benchmark ledger. House table
// treatment: column picker (shared hook), per-column funnels, sortable
// headers - the lab/Machines conventions.

const STATUSES = ["active", "superseded"] as const;

// v3 (0.9.0.253): Size (GB), the typed size, is gone - On disk (measured) is the only size.
const STORAGE_KEY_CATALOG_COLUMNS = "models_catalog_visible_columns_v3";
const STORAGE_KEY_CATALOG_SORT = "models_catalog_sort";
const STORAGE_KEY_CATALOG_FILTERS = "models_catalog_filters";
const CATALOG_COLUMNS: ColumnDefinition<string>[] = [
    { field: "location", label: "Location", align: "left", sortable: true },
    { field: "name", label: "Name", align: "left", sortable: true },
    { field: "hf", label: "Hugging Face", align: "left", sortable: true },
    { field: "family", label: "Family", align: "left", sortable: true },
    { field: "params", label: "Params", align: "right", sortable: true },
    { field: "arch", label: "Architecture", align: "left", sortable: true },
    { field: "active", label: "Active (B)", align: "right", sortable: true },
    { field: "released", label: "Released", align: "left", sortable: true },
    { field: "quant", label: "Quant", align: "left", sortable: true },
    { field: "context", label: "Native ctx", align: "right", sortable: true },
    { field: "censored", label: "Censored", align: "left", sortable: true },
    { field: "score", label: "Score", align: "right", sortable: true },
    { field: "runs", label: "Runs on", align: "left", sortable: true },
    { field: "disk", label: "On disk (GB)", align: "right", sortable: true },
    { field: "category", label: "Category", align: "left", sortable: true, defaultHidden: true },
    { field: "traits", label: "Traits", align: "left", sortable: true, defaultHidden: true },
    { field: "status", label: "Status", align: "left", sortable: true, defaultHidden: true },
];

interface EditState {
    id: number | null;    // null = new entry
    name: string;
    family: string;
    paramsB: string;
    architecture: string;
    activeParamsB: string;
    releaseDate: string;
    quant: string;
    contextLength: string;
    kvCachePrecision: string;
    sizeGb: string;
    traitsJson: string;
    runsOn: number[];     // Lab machine ids
    hfId: string;         // the identity - Hugging Face id of the model
    // Never edited: the storage refresh DERIVES the quant list, summary and size from the folders
    // (quant, size, MTP read from the files). Carried through because the PUT replaces every column.
    quantsJson: string | null;
    category: string;
    status: string;
    supersededById: string;
    notes: string;
}

const emptyEdit: EditState = {
    id: null, name: "", family: "", paramsB: "", architecture: "", activeParamsB: "", releaseDate: "", quant: "", contextLength: "",
    kvCachePrecision: "", sizeGb: "", traitsJson: "", runsOn: [], hfId: "", quantsJson: null,
    category: "", status: "active", supersededById: "", notes: ""
};

const runsOnIds = (json: string | null): number[] => {
    try {
        const ids = JSON.parse(json ?? "[]");
        return Array.isArray(ids) ? ids.filter((id): id is number => typeof id === "number") : [];
    } catch { return []; }
};

const statusColor = (status: string): "success" | "default" | "warning" =>
    status === "active" ? "success" : status === "superseded" ? "warning" : "default";

const ModelsCatalog = () => {
    usePageTitle("Models Catalog");

    const [entries, setEntries] = useState<ModelsCatalogEntry[]>([]);
    const [refScores, setRefScores] = useState<ModelsReferenceScore[]>([]);
    // The same one-benchmark rule and remembered choice as Benchmarks/Serving.
    const [refMetric, setRefMetric] = useState<string | null>(readRefPref());
    const [error, setError] = useState<string | null>(null);
    const [edit, setEdit] = useState<EditState | null>(null);
    const [saving, setSaving] = useState(false);
    // House table treatment: per-column funnels picking from the values the
    // eye sees, and sortable headers (lab/Inventory conventions).
    const [filters, setFilters] = usePersistedTableState<ColumnFilters>(STORAGE_KEY_CATALOG_FILTERS, {});
    const [sort, setSort] = usePersistedTableState<{ col: string; desc: boolean }>(
        STORAGE_KEY_CATALOG_SORT, { col: "name", desc: false });
    // Accordion expansion - persisted, the Machines convention.
    // Which model rows have their per-quant sub-rows open.
    const [openQuants, setOpenQuants] = useState<Set<number>>(new Set());
    const toggleQuants = (id: number) => setOpenQuants(prev => {
        const next = new Set(prev);
        next.has(id) ? next.delete(id) : next.add(id);
        return next;
    });
    const quantsOf = (e: ModelsCatalogEntry): { quant: string; sizeGb?: number }[] => {
        try {
            const q = JSON.parse(e.quantsJson ?? "[]");
            if (Array.isArray(q) && q.length) return q;
        } catch { /* fall through to the summary string */ }
        // Older entries carry only the summary - show the names, sizes unknown.
        return (e.quant ?? "").split("·").map(s => s.trim()).filter(Boolean).map(quant => ({ quant }));
    };
    const [tableExpanded, setTableExpanded] = useState<boolean>(() => {
        const s = localStorage.getItem("models_catalog_expanded");
        return s !== null ? JSON.parse(s) : true;
    });
    useEffect(() => {
        localStorage.setItem("models_catalog_expanded", JSON.stringify(tableExpanded));
    }, [tableExpanded]);
    const [machines, setMachines] = useState<Map<number, string>>(new Map());
    // Location column: the folders the last storage refresh measured, per location.
    const [locations, setLocations] = useState<ModelsStorageLocation[]>([]);
    const [folders, setFolders] = useState<ModelsStorageFolder[]>([]);
    const [locationsOpen, setLocationsOpen] = useState(false);
    // Refresh from the main view: re-measure every location, then reload.
    const [refreshing, setRefreshing] = useState(false);
    const [refreshNote, setRefreshNote] = useState<string | null>(null);
    const refreshStorage = async () => {
        setRefreshing(true);
        try {
            const res = await fetch("/api/models/storage/refresh", { method: "POST" });
            if (!res.ok) throw new Error(await res.text());
            const results: { name: string; folders: number; created: number; noSource: number; unmatched: number; error: string | null }[] = await res.json();
            setRefreshNote(results.map(r => r.error ? `${r.name}: ${r.error}`
                : `${r.name}: ${r.folders} folders` + (r.created ? `, ${r.created} new` : "")
                  + (r.noSource ? `, ${r.noSource} without a source` : "") + (r.unmatched ? `, ${r.unmatched} unmatched` : "")).join(" · "));
            await load();
        } catch (e) {
            setRefreshNote(e instanceof Error ? e.message : "Refresh failed");
        } finally {
            setRefreshing(false);
        }
    };
    // Group by location: one section per location (Hot, Replaceable, Cold...), remembered.
    const [groupByLocation, setGroupByLocation] = usePersistedTableState<boolean>("models_catalog_group_location", false);
    const {
        visibleColumns, orderedColumns, hiddenColumns,
        toggleColumn, moveColumn, resetToDefault,
        anchorEl: colPickerAnchor, openPopover: openColPicker, closePopover: closeColPicker,
    } = useColumnVisibility(STORAGE_KEY_CATALOG_COLUMNS, CATALOG_COLUMNS);

    const load = useCallback(async () => {
        try {
            const res = await fetch("/api/models/catalog");
            // Published, cited eval figures - catalog-domain facts about the
            // checkpoint (their own table; an older server just lacks them).
            const scoresRes = await fetch("/api/models/reference-scores");
            if (scoresRes.ok) setRefScores(await scoresRes.json());
            // Lab machine names - the Runs on column and its picker.
            setMachines(await fetchMachineNames());
            const [locRes, folderRes] = await Promise.all([
                fetch("/api/models/storage/locations"), fetch("/api/models/storage/folders")]);
            if (locRes.ok) setLocations(await locRes.json());
            if (folderRes.ok) setFolders(await folderRes.json());
            if (!res.ok) throw new Error(await res.text());
            setEntries(await res.json());
            setError(null);
        } catch (e) {
            setError(e instanceof Error ? e.message : "Failed to load catalog");
        }
    }, []);

    useEffect(() => { load(); }, [load]);
    useEffect(() => {
        const opts = refMetricsPresent(refScores);
        if ((!refMetric || !opts.includes(refMetric)) && opts.length) setRefMetric(opts[0]);
    }, [refScores, refMetric]);


    const openEdit = (entry: ModelsCatalogEntry | null) => {
        if (!entry) { setEdit(emptyEdit); return; }
        setEdit({
            id: entry.id,
            name: entry.name,
            family: entry.family ?? "",
            paramsB: entry.paramsB?.toString() ?? "",
            architecture: entry.architecture ?? "",
            activeParamsB: entry.activeParamsB?.toString() ?? "",
            releaseDate: entry.releaseDate ?? "",
            quant: entry.quant ?? "",
            contextLength: entry.contextLength?.toString() ?? "",
            kvCachePrecision: entry.kvCachePrecision ?? "",
            sizeGb: entry.sizeGb?.toString() ?? "",
            traitsJson: entry.traitsJson ?? "",
            runsOn: runsOnIds(entry.runsOnJson),
            hfId: entry.hfId ?? "",
            quantsJson: entry.quantsJson,
            category: entry.category ?? "",
            status: entry.status,
            supersededById: entry.supersededById?.toString() ?? "",
            notes: entry.notes ?? ""
        });
    };

    const save = async () => {
        if (!edit) return;
        setSaving(true);
        try {
            const body = {
                id: edit.id ?? 0,
                name: edit.name.trim(),
                family: edit.family || null,
                paramsB: edit.paramsB ? Number(edit.paramsB) : null,
                architecture: edit.architecture || null,
                activeParamsB: edit.activeParamsB ? Number(edit.activeParamsB) : null,
                releaseDate: edit.releaseDate.trim() || null,
                quant: edit.quant || null,
                contextLength: edit.contextLength ? Number(edit.contextLength) : null,
                kvCachePrecision: edit.kvCachePrecision || null,
                sizeGb: edit.sizeGb ? Number(edit.sizeGb) : null,
                traitsJson: edit.traitsJson || null,
                runsOnJson: edit.runsOn.length ? JSON.stringify([...edit.runsOn].sort((a, b) => a - b)) : null,
                quantsJson: edit.quantsJson,
                hfId: edit.hfId.trim() || null,
                category: edit.category || null,
                status: edit.status,
                supersededById: edit.supersededById ? Number(edit.supersededById) : null,
                notes: edit.notes || null
            };
            const res = await fetch(
                `/api/models/catalog/${edit.id}`,
                {
                    method: "PUT",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify(body)
                });
            if (!res.ok) throw new Error(await res.text());
            setEdit(null);
            await load();
        } catch (e) {
            setError(e instanceof Error ? e.message : "Failed to save");
        } finally {
            setSaving(false);
        }
    };

    const field = (label: string, key: keyof EditState, opts?: { multiline?: boolean; helper?: string }) => (
        <TextField
            label={label}
            value={edit ? String(edit[key] ?? "") : ""}
            onChange={(e) => setEdit(prev => prev ? { ...prev, [key]: e.target.value } : prev)}
            size="small"
            fullWidth
            multiline={opts?.multiline}
            minRows={opts?.multiline ? 2 : undefined}
            helperText={opts?.helper}
        />
    );

    const scoreOf = (id: number) => refMetric ? refScoresFor(refScores, refMetric).get(id)?.value : undefined;
    // Location: where the last storage refresh found this model's folders, in the
    // locations' own order. On disk: their measured size - only in the locations the
    // Location filter picked, so filtering to Hot totals what is IN Hot.
    const locOrder = new Map(locations.map((l, i) => [l.id, i]));
    const locName = new Map(locations.map(l => [l.id, l.name]));
    const foldersOf = (e: ModelsCatalogEntry) => folders.filter(f => f.modelId === e.id && locName.has(f.locationId));
    const locationsOf = (e: ModelsCatalogEntry): string[] =>
        [...new Set(foldersOf(e).sort((a, b) => locOrder.get(a.locationId)! - locOrder.get(b.locationId)!)
            .map(f => locName.get(f.locationId)!))];
    const pickedLocations = (filters["location"] ?? []).filter(v => v !== BLANK);
    const diskGbOf = (e: ModelsCatalogEntry): number | null => {
        const mine = foldersOf(e).filter(f => !pickedLocations.length || pickedLocations.includes(locName.get(f.locationId)!));
        return mine.length ? gb(mine.reduce((s, f) => s + f.sizeBytes, 0)) : null;
    };
    // A model in Hot and Replaceable passes a Hot filter: the filter matches ANY of its
    // locations, not the joined cell text.
    const passesLocation = (e: ModelsCatalogEntry): boolean => {
        const picked = filters["location"] ?? [];
        if (!picked.length) return true;
        const mine = locationsOf(e);
        return mine.length ? mine.some(l => picked.includes(l)) : picked.includes(BLANK);
    };
    // ⛔ "Models we own" = catalog entries with a folder on disk. A model enters the
    // catalog only from its folder (Locations); entries no refresh found are kept -
    // benchmarks and serving rows point at them - but listed apart.
    const owned = entries.filter(e => foldersOf(e).length > 0);
    const missing = entries.filter(e => foldersOf(e).length === 0);
    const locationValues = (): string[] => [
        ...locations.map(l => l.name),
    ];

    // Runs on: the machines entered on the entry, by Lab name.
    const runsOn = (e: ModelsCatalogEntry): string =>
        runsOnIds(e.runsOnJson).map(id => machines.get(id) ?? `#${id}`).sort().join(" · ") || "—";
    const traitsOf = (e: ModelsCatalogEntry): string => {
        try { return (JSON.parse(e.traitsJson ?? "[]") as string[]).join(" · ") || "—"; }
        catch { return "—"; }
    };
    // Censored is READ FROM THE TRAITS, never a second field to keep in step: a build with the
    // refusal direction removed carries "uncensored" or "abliterated", so yes/no filters in one click.
    const censoredOf = (e: ModelsCatalogEntry): string => {
        try {
            const t = (JSON.parse(e.traitsJson ?? "[]") as string[]).map(x => x.toLowerCase());
            return t.includes("uncensored") || t.includes("abliterated") ? "no" : "yes";
        } catch { return "yes"; }
    };
    // Architecture and active params are two columns, not one string:
    // "35B · MoE · 3B" reads as three sortable facts, and a dense shows a dash for active.
    // What each cell READS AS - filters offer exactly these values.
    const cellText = (e: ModelsCatalogEntry, field: string): string =>
        field === "name" ? e.name
            : field === "hf" ? (e.hfId ?? "—")
            : field === "family" ? (e.family ?? "—")
            : field === "params" ? (e.paramsB != null ? `${e.paramsB}B` : "—")
            : field === "arch" ? (e.architecture ?? "—")
            : field === "active" ? (e.activeParamsB != null ? `${e.activeParamsB}B` : "—")
            : field === "released" ? (e.releaseDate ?? "—")
            : field === "quant" ? (e.quant ?? "—")
            : field === "context" ? (e.contextLength != null ? `${Math.round(e.contextLength / 1024)}K` : "—")
            : field === "score" ? (scoreOf(e.id)?.toString() ?? "—")
            : field === "runs" ? runsOn(e)
            : field === "location" ? (locationsOf(e).join(" · ") || "—")
            : field === "disk" ? (diskGbOf(e) != null ? diskGbOf(e)!.toFixed(1) : "—")
            : field === "category" ? (e.category ?? "—")
            : field === "traits" ? traitsOf(e)
            : field === "censored" ? censoredOf(e)
            : field === "status" ? e.status
            : "";
    // What a FILTER matches, where it differs from what the cell shows: Released filters by
    // month - the cell keeps the full date, the filter offers YYYY-MM under
    // year headers, so "August" and "2026" are one click each.
    const filterText = (e: ModelsCatalogEntry, field: string): string =>
        field === "released" ? (e.releaseDate?.slice(0, 7) ?? "") : cellText(e, field);
    const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
    const monthLabel = (v: string): string => {
        const m = /^(\d{4})-(\d{2})$/.exec(v);
        return m ? `${MONTHS[Number(m[2]) - 1]} ${m[1]}` : v;
    };
    const sortVal = (e: ModelsCatalogEntry, col: string): number | string => {
        switch (col) {
            case "params": return e.paramsB ?? -1;
            case "arch": return (e.architecture ?? "").toLowerCase();
            case "active": return e.activeParamsB ?? -1;
            case "context": return e.contextLength ?? -1;
            case "score": return scoreOf(e.id) ?? -1;
            case "disk": return diskGbOf(e) ?? -1;
            default: return cellText(e, col).toLowerCase();
        }
    };
    const otherFilters: ColumnFilters = { ...filters };
    delete otherFilters["location"];
    const shown = owned
        .filter(e => passesFilters(e, otherFilters, filterText) && passesLocation(e))
        .sort((a, b) => {
            const x = sortVal(a, sort.col), y = sortVal(b, sort.col);
            const d = typeof x === "number" && typeof y === "number"
                ? x - y : String(x).localeCompare(String(y));
            return sort.desc ? -d : d;
        });
    const NO_FILTER = new Set(["gb", "disk", "score", "context", "params"]);
    // The footer: totals over the rows SHOWN, so a filter's total is one glance.
    // A total with its unit: TB from 1,000 GB, else GB.
    const sizeText = (gbTotal: number) => gbTotal >= 1000 ? `${(gbTotal / 1000).toFixed(2)} TB` : `${gbTotal.toFixed(1)} GB`;
    const sumOf = (vals: (number | null)[]) => vals.reduce<number>((s, v) => s + (v ?? 0), 0);
    const footerText = (f: string): string =>
        f === "name" ? `${shown.length} model${shown.length === 1 ? "" : "s"}`
            : f === "disk" ? sizeText(sumOf(shown.map(diskGbOf)))
            : "";
    const labelFor = (f: string) =>
        f === "score" ? (refMetric ? refLabel(refMetric) : "Score")
            : CATALOG_COLUMNS.find(c => c.field === f)?.label ?? f;
    const alignFor = (f: string) => CATALOG_COLUMNS.find(c => c.field === f)?.align ?? "left";
    const sortGlyph = (col: string) => (
        <Box component="span" sx={{ fontSize: 9, ml: "2px", color: sort.col === col ? "text.primary" : "rgba(0,0,0,0.26)" }}>
            {sort.col === col ? (sort.desc ? "▾" : "▴") : "↕"}
        </Box>
    );

    // On disk for ONE location: a model held in two tiers counts in each section.
    const diskIn = (e: ModelsCatalogEntry, locId: number): string =>
        gb(foldersOf(e).filter(f => f.locationId === locId).reduce((t, f) => t + f.sizeBytes, 0)).toFixed(1);
    // One model's row (plus its open quant sub-rows); locId = drawn inside that location's section.
    // A folder's BUILD, read from its name and its source repo's: the format words
    // (mirrors Service_Models_HfResolver.FormatWord) - "GGUF", "NVFP4", "EXL3 2.75bpw
    // TensorFold". None = the model's original weights.
    const FORMAT_WORD = /^(gguf|ggml|safetensors|fp8|fp4|fp16|bf16|f16|f32|nvfp4|mxfp4|int4|int8|w\d+a\d+|awq|gptq|exl\d|mlx|\d+(\.\d+)?bpw|\d+bit|oq\d+\w*|mtp|tensorfold|tr\d|ud|i?q\d\w*|dynamic|high|highest)$/i;
    const buildOf = (fo: ModelsStorageFolder): string => {
        const words: string[] = [];
        for (const n of [fo.folder, (fo.sourceRepo ?? "").split("/").pop() ?? ""])
            for (const t of n.split(/[-_]/))
                if (t && FORMAT_WORD.test(t) && !words.some(w => w.toLowerCase() === t.toLowerCase())) words.push(t);
        return words.length ? words.join(" ") : "original weights";
    };
    // The folders a row expands to: in one location's section only that location's.
    const foldersShown = (e: ModelsCatalogEntry, locId?: number) =>
        foldersOf(e).filter(fo => locId == null || fo.locationId === locId)
            .sort((x, y) => (locOrder.get(x.locationId)! - locOrder.get(y.locationId)!) || x.folder.localeCompare(y.folder));

    // A model's name, flagged when any of its folders is a last copy (source gone upstream).
    const modelName = (e: ModelsCatalogEntry) => {
        const gone = foldersOf(e).filter(fo => fo.upstreamRemoved);
        return gone.length === 0 ? e.name : (
            <Tooltip arrow title={`Upstream removed for ${gone.map(fo => fo.folder).join(", ")} - that copy may be the last`}>
                <span>{e.name} <Box component="span" sx={{ color: "warning.main" }}>⚠</Box></span>
            </Tooltip>);
    };

    // A model row's cell.
    const modelCell = (e: ModelsCatalogEntry, f: string, locId?: number) =>
        f === "quant" ? (foldersShown(e, locId).length > 1 ? `${foldersShown(e, locId).length} builds`
                         : foldersShown(e, locId).length === 1 ? buildOf(foldersShown(e, locId)[0]) : (quantsOf(e)[0]?.quant ?? "—"))
        : f === "score" ? (() => {
            const ref = refMetric ? refScoresFor(refScores, refMetric).get(e.id) : undefined;
            return ref ? (
                <Tooltip arrow placement="top" title={
                    `${refLabel(ref.metric)}: ${ref.value} — published for the full-precision checkpoint, not any served quant. Source: ${ref.source ?? "unknown"}`}>
                    <Box component="span" sx={{ cursor: "help", whiteSpace: "nowrap", borderBottom: "1px dotted rgba(0,0,0,0.3)" }}>
                        {ref.value}
                    </Box>
                </Tooltip>
            ) : "—";
        })()
        : f === "status" ? <Chip label={e.status} size="small" color={statusColor(e.status)} />
        // the model's page on Hugging Face; none yet = a prompt to add it (the row opens the editor)
        : f === "hf" ? (e.hfId
            ? <Box component="a" href={`https://huggingface.co/${e.hfId}`} target="_blank" rel="noopener noreferrer"
                onClick={ev => ev.stopPropagation()} sx={{ color: "primary.main", whiteSpace: "nowrap" }}>{e.hfId}</Box>
            : <Box component="span" sx={{ color: "text.disabled" }}>add link</Box>)
        : f === "disk" && locId != null ? diskIn(e, locId)
        // Inside a location's section the row IS that location's copy - not every tier it is in.
        : f === "location" && locId != null ? (locName.get(locId) ?? "—")
        : cellText(e, f);

    // A folder sub-row's cell: the folder's own facts where it has them (tier, name, build,
    // measured size), the model's everywhere else - every column filled.
    const folderCell = (e: ModelsCatalogEntry, fo: ModelsStorageFolder, f: string) =>
        f === "location" ? (locName.get(fo.locationId) ?? "—")
        : f === "name" ? (
            <Box sx={{ pl: 3.5, display: "flex", flexDirection: "column", lineHeight: 1.25, gap: "2px" }}>
                <span>{fo.folder}</span>
                {fo.sourceRepo && <Box component="span" sx={{ fontSize: 11, color: "text.secondary" }}>{fo.sourceRepo}</Box>}
                {(fo.upstreamRemoved || fo.supersededBy) && (
                    <Box sx={{ display: "flex", gap: 0.5, flexWrap: "wrap" }}>
                        {fo.upstreamRemoved && (
                            <Tooltip arrow title="Its source repo is gone from Hugging Face - this copy may be the last. Keep it on a backed-up tier, not Replaceable.">
                                <Chip size="small" color="warning" variant="outlined" label="⚠ Upstream removed" sx={{ height: 18, fontSize: 10.5 }} />
                            </Tooltip>
                        )}
                        {fo.supersededBy && <Chip size="small" variant="outlined" label={`Superseded by ${fo.supersededBy}`} sx={{ height: 18, fontSize: 10.5 }} />}
                    </Box>
                )}
            </Box>)
        : f === "quant" ? buildOf(fo)
        : f === "disk" ? gb(fo.sizeBytes).toFixed(1)
        : modelCell(e, f);

    // One model's row, and when expanded one full row per folder it is stored in;
    // locId = drawn inside that location's section.
    const renderModel = (e: ModelsCatalogEntry, locId?: number) => (
                            <Fragment key={`${locId ?? "all"}-${e.id}`}>
                            <TableRow hover sx={{ cursor: "pointer" }} onClick={() => openEdit(e)}>
                                {visibleColumns.map((f: string) => (
                                    <TableCell key={f} align={alignFor(f) as "left" | "right"}
                                        sx={f === "name" ? { ...TABLE_CELL_SX, fontWeight: 600 } : { ...TABLE_CELL_SX, color: "text.secondary" }}>
                                        {f === visibleColumns[0] ? (
                                            // The expand caret leads the FIRST column, whichever it is.
                                            <Box sx={{ display: "flex", alignItems: "center", gap: 0.5 }}>
                                                {foldersShown(e, locId).length > 0 ? (
                                                    <Box component="span" onClick={ev => { ev.stopPropagation(); toggleQuants(e.id); }}
                                                        sx={{ display: "flex", cursor: "pointer", color: "text.secondary" }}>
                                                        {openQuants.has(e.id) ? <ExpandMoreIcon fontSize="small" /> : <KeyboardArrowRightIcon fontSize="small" />}
                                                    </Box>
                                                ) : <Box component="span" sx={{ width: 20 }} />}
                                                {f === "name" ? modelName(e) : modelCell(e, f, locId)}
                                            </Box>
                                        ) : f === "name" ? modelName(e) : modelCell(e, f, locId)}
                                    </TableCell>
                                ))}
                            </TableRow>
                            {openQuants.has(e.id) && foldersShown(e, locId).map(fo => (
                                <TableRow key={`${locId ?? "all"}-${e.id}-f${fo.id}`} hover sx={{ cursor: "pointer" }} onClick={() => openEdit(e)}>
                                    {visibleColumns.map((f: string) => (
                                        <TableCell key={f} align={alignFor(f) as "left" | "right"}
                                            sx={{ ...TABLE_CELL_SX, color: f === "name" ? "text.primary" : "text.secondary" }}>
                                            {f === visibleColumns[0] && f !== "name"
                                                ? <Box component="span" sx={{ pl: 3 }}>{folderCell(e, fo, f)}</Box>
                                                : folderCell(e, fo, f)}
                                        </TableCell>
                                    ))}
                                </TableRow>
                            ))}
                            </Fragment>
    );

    return (
        <Box sx={{ padding: 2 }}>
            <Typography variant="h6" sx={{ mb: 2 }}>Catalog</Typography>

            {error && <Typography color="error" variant="body2" sx={{ mb: 2 }}>{error}</Typography>}
            {refreshNote && (
                <Typography variant="body2" color="text.secondary" sx={{ mb: 2 }}>
                    Refreshed - {refreshNote}
                </Typography>
            )}

            <Accordion expanded={tableExpanded} onChange={() => setTableExpanded(!tableExpanded)}
                TransitionProps={{ timeout: tableExpanded ? undefined : 0 }}>
                <AccordionSummary expandIcon={<ExpandMoreIcon />} sx={ACCORDION_SUMMARY_SX}>
                    <Box sx={ACCORDION_HEADER_BOX_SX}>
                        <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
                            Models we own ({owned.length})
                        </Typography>
                        <Box sx={ACCORDION_CONTROLS_SX} onClick={(e) => e.stopPropagation()}>
                            {refMetricsPresent(refScores).length > 0 && (
                                <Select size="small" value={refMetric ?? ""}
                                    onChange={(e: { target: { value: string } }) => { setRefMetric(e.target.value); writeRefPref(e.target.value); }}
                                    sx={{ height: 32, fontSize: 12.5, minWidth: 170 }}>
                                    {refMetricsPresent(refScores).map(m => (
                                        <MenuItem key={m} value={m} sx={{ fontSize: 12.5 }}>{refLabel(m)}</MenuItem>
                                    ))}
                                </Select>
                            )}
                            <IconButton size="small" onClick={openColPicker}>
                                <SettingsIcon fontSize="small" />
                            </IconButton>
                            <Button size="small" variant={groupByLocation ? "contained" : "outlined"}
                                disabled={locations.length === 0}
                                onClick={() => setGroupByLocation(!groupByLocation)}>
                                Group by location
                            </Button>
                            <Button startIcon={<FolderIcon />} variant="outlined" size="small"
                                onClick={() => setLocationsOpen(true)}>
                                Locations
                            </Button>
                            {locations.length > 0 && (
                                <Button startIcon={<RefreshIcon />} variant="outlined" size="small"
                                    disabled={refreshing} onClick={refreshStorage}>
                                    {refreshing ? "Refreshing…" : "Refresh"}
                                </Button>
                            )}
                        </Box>
                    </Box>
                </AccordionSummary>
                <AccordionDetails sx={{ p: 0 }}>
                {owned.length === 0 && !error ? (
                    <Typography variant="body2" color="text.secondary" sx={{ p: 2 }}>
                        {locations.length === 0
                            ? "Models enter this list from disk: open Locations, add the path your model folders live under, and Refresh."
                            : "No catalog model has a folder in any location yet. Open Locations, give each folder its Hugging Face source (see How this works) and Refresh."}
                    </Typography>
                ) : (
                // Too many columns scroll INSIDE this box rather than spilling past
                // the page. minWidth 0 lets the flex child shrink so the
                // scrollbar appears instead of the page widening. The box is capped
                // to the viewport, so the horizontal bar sits at the bottom of the
                // visible area - not at the end of a long page.
                <Box sx={{ overflow: "auto", maxWidth: "100%", minWidth: 0, maxHeight: "calc(100vh - 220px)" }}>
                <Table size="small" sx={{ width: "max-content", minWidth: "100%", "& th, & td": { whiteSpace: "nowrap" } }}>
                    <TableHead>
                        <TableRow sx={TABLE_HEADER_ROW_SX}>
                            {visibleColumns.map((f: string) => (
                                <TableCell key={f} align={alignFor(f) as "left" | "right"}
                                    onClick={() => setSort(prev => ({ col: f, desc: prev.col === f ? !prev.desc : false }))}
                                    sx={{ ...TABLE_HEADER_CELL_SX, cursor: "pointer", userSelect: "none" }}>
                                    {labelFor(f)}{sortGlyph(f)}
                                    {!NO_FILTER.has(f) && (
                                        <ColumnFilterButton label={labelFor(f)}
                                            values={f === "released"
                                                ? distinctValues(owned, e => filterText(e, f)).sort((a, b) => a === BLANK ? 1 : b === BLANK ? -1 : b.localeCompare(a))
                                                : f === "location" ? locationValues()
                                                : distinctValues(owned, e => filterText(e, f))}
                                            selected={filters[f] ?? []}
                                            groupOf={f === "released" ? (v => v === BLANK ? null : v.slice(0, 4)) : undefined}
                                            labelOf={f === "released" ? monthLabel : undefined}
                                            onChange={next => setFilters(fl => ({ ...fl, [f]: next }))} />
                                    )}
                                </TableCell>
                            ))}
                        </TableRow>
                    </TableHead>
                    <TableBody>
                        {groupByLocation
                            ? locations.filter(l => !pickedLocations.length || pickedLocations.includes(l.name)).map(l => {
                                const here = shown.filter(e => foldersOf(e).some(f => f.locationId === l.id));
                                if (!here.length) return null;
                                const gbHere = here.reduce((t, e) => t + Number(diskIn(e, l.id)), 0);
                                return (
                                    <Fragment key={`loc-${l.id}`}>
                                        <TableRow sx={{ bgcolor: "action.selected" }}>
                                            <TableCell colSpan={visibleColumns.length} sx={{ ...TABLE_CELL_SX, fontWeight: 700 }}>
                                                {l.name}
                                                <Box component="span" sx={{ fontWeight: 400, color: "text.secondary", ml: 1.5 }}>
                                                    {here.length} model{here.length === 1 ? "" : "s"} · {sizeText(gbHere)} on disk · {l.path}
                                                </Box>
                                            </TableCell>
                                        </TableRow>
                                        {here.map(e => renderModel(e, l.id))}
                                    </Fragment>
                                );
                            })
                            : shown.map(e => renderModel(e))}
                        <TableRow sx={{ "& td": { borderTop: "2px solid rgba(0,0,0,0.12)", borderBottom: "none" } }}>
                            {visibleColumns.map((f: string) => (
                                <TableCell key={f} align={alignFor(f) as "left" | "right"}
                                    sx={{ ...TABLE_CELL_SX, fontWeight: 600 }}>
                                    {f === "name" ? <Box component="span" sx={{ pl: 3.5 }}>{footerText(f)}</Box> : footerText(f)}
                                </TableCell>
                            ))}
                        </TableRow>
                    </TableBody>
                </Table>
                </Box>
                )}
                </AccordionDetails>
            </Accordion>

            {missing.length > 0 && (
                <Accordion defaultExpanded={false} sx={{ mt: 2 }}>
                    <AccordionSummary expandIcon={<ExpandMoreIcon />} sx={ACCORDION_SUMMARY_SX}>
                        <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
                            In the catalog, not found on disk ({missing.length})
                        </Typography>
                    </AccordionSummary>
                    <AccordionDetails>
                        <Typography variant="body2" color="text.secondary" sx={{ mb: 1 }}>
                            No refreshed location holds a folder for these. Their benchmarks, serving rows and scores
                            carry the model's Hugging Face id: deleting an entry keeps them, and they re-attach when a folder holding that model is back. Its serving rows, scores and verdicts go with it.
                        </Typography>
                        <Box sx={{ display: "flex", flexWrap: "wrap", gap: 1 }}>
                            {[...missing].sort((a, b) => a.name.localeCompare(b.name)).map(e =>
                                <Chip key={e.id} label={e.name} size="small" variant="outlined" onClick={() => openEdit(e)} />)}
                        </Box>
                    </AccordionDetails>
                </Accordion>
            )}

            <StorageLocationsDialog open={locationsOpen} onClose={() => setLocationsOpen(false)}
                locations={locations} folders={folders} entries={entries} onChanged={load} />

            <ColumnPickerPopover
                allColumns={CATALOG_COLUMNS}
                orderedColumns={orderedColumns}
                hiddenColumns={hiddenColumns}
                anchorEl={colPickerAnchor}
                onClose={closeColPicker}
                onToggle={toggleColumn}
                onMove={moveColumn}
                onReset={resetToDefault}
            />

            <Dialog open={edit !== null} onClose={() => setEdit(null)} maxWidth="sm" fullWidth>
                <DialogTitle>Edit model</DialogTitle>
                <DialogContent sx={{ display: "flex", flexDirection: "column", gap: 2, pt: "8px !important" }}>
                    {field("Name (serving id)", "name", { helper: "The MODEL, not a serving id: qwen3.8-27b. Quant, window and MTP are ways of RUNNING it and live on the serving map" })}
                    {field("Hugging Face", "hfId", { helper: "Paste the model's Hugging Face page link, or owner/repo - the MODEL, not a quant repo: Qwen/Qwen3.8-27B. It is the identity: Refresh sets it from the folders' sources; benchmarks, serving rows and scores re-attach by it" })}
                    <Box sx={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: 2 }}>
                        {field("Family", "family")}
                        {field("Params (B)", "paramsB")}
                        <TextField
                            select label="Architecture" size="small"
                            value={edit?.architecture ?? ""}
                            onChange={(e) => setEdit(prev => prev ? { ...prev, architecture: e.target.value } : prev)}
                            helperText="What predicts how it serves"
                        >
                            <MenuItem value="">—</MenuItem>
                            <MenuItem value="Dense">Dense</MenuItem>
                            <MenuItem value="MoE">MoE</MenuItem>
                            <MenuItem value="Hybrid">Hybrid</MenuItem>
                        </TextField>
                        {field("Active params (B) — MoE only", "activeParamsB", { helper: "35B-A3B → 3" })}
                        {field("Release date", "releaseDate", { helper: "Upstream release, YYYY-MM-DD" })}
                        {field("Context (tokens)", "contextLength")}
                        {field("KV cache precision", "kvCachePrecision")}
                    </Box>
                    {field("Traits (JSON array)", "traitsJson", { helper: '["vision","mtp"]' })}
                    <TextField
                        select label="Runs on" size="small" fullWidth
                        value={edit?.runsOn ?? []}
                        onChange={(e) => {
                            const v = e.target.value as unknown as number[] | string;
                            const ids = typeof v === "string" ? v.split(",").map(Number) : v;
                            setEdit(prev => prev ? { ...prev, runsOn: ids } : prev);
                        }}
                        SelectProps={{
                            multiple: true,
                            renderValue: (sel) => (sel as number[]).map(id => machines.get(id) ?? `#${id}`).sort().join(" · "),
                        }}
                        helperText="Lab machines this model runs on"
                    >
                        {[...machines.entries()].sort((a, b) => a[1].localeCompare(b[1])).map(([id, name]) =>
                            <MenuItem key={id} value={id}>{name}</MenuItem>)}
                    </TextField>
                    {field("Category", "category", { helper: "Workload class: Agentic Coding, General AI, Vision, Utility… — groups the Benchmarks tables" })}
                    <Box sx={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: 2 }}>
                        <TextField
                            select label="Status" size="small"
                            value={edit?.status ?? "active"}
                            onChange={(e) => setEdit(prev => prev ? { ...prev, status: e.target.value } : prev)}
                        >
                            {STATUSES.map(s => <MenuItem key={s} value={s}>{s}</MenuItem>)}
                        </TextField>
                        <TextField
                            select label="Superseded by" size="small"
                            value={edit?.supersededById ?? ""}
                            onChange={(e) => setEdit(prev => prev ? { ...prev, supersededById: e.target.value } : prev)}
                        >
                            <MenuItem value="">—</MenuItem>
                            {entries.filter(e => e.id !== edit?.id).map(e =>
                                <MenuItem key={e.id} value={e.id.toString()}>{e.name}</MenuItem>)}
                        </TextField>
                    </Box>
                    {field("Notes", "notes", { multiline: true })}
                </DialogContent>
                <DialogActions>
                    <Button color="error" sx={{ mr: "auto" }} disabled={saving} onClick={async () => {
                        if (!edit?.id) return;
                        // Benchmarks keep the HF id and re-attach when the model is back; serving rows, scores and verdicts go with it.
                        const res = await fetch(`/api/models/catalog/${edit.id}`, { method: "DELETE" });
                        if (!res.ok) { setError(await res.text()); return; }
                        setEdit(null);
                        await load();
                    }}>Delete entry</Button>
                    <Button onClick={() => setEdit(null)}>Cancel</Button>
                    <Button variant="contained" onClick={save} disabled={saving || !edit?.name.trim()}>
                        {saving ? "Saving…" : "Save"}
                    </Button>
                </DialogActions>
            </Dialog>
        </Box>
    );
};

export default ModelsCatalog;
