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
import { Fragment, useCallback, useEffect, useState, type ReactNode } from "react";
import {
    Accordion, AccordionDetails, AccordionSummary, Box, Button, Card, CardContent, Chip, Dialog, DialogActions,
    DialogContent, DialogTitle, IconButton, Paper, Table, TableBody, TableCell, TableContainer, TableHead, TableRow,
    TableSortLabel, ToggleButton, ToggleButtonGroup, Tooltip, Typography,
} from "@mui/material";
import ExpandMoreIcon from "@mui/icons-material/ExpandMore";
import DashboardIcon from "@mui/icons-material/Dashboard";
import SettingsIcon from "@mui/icons-material/Settings";
import TableViewIcon from "@mui/icons-material/TableView";
import ViewModuleIcon from "@mui/icons-material/ViewModule";
import InfoOutlinedIcon from "@mui/icons-material/InfoOutlined";
import CheckCircleIcon from "@mui/icons-material/CheckCircle";
import ScheduleIcon from "@mui/icons-material/Schedule";
import HelpOutlineIcon from "@mui/icons-material/HelpOutline";
import LinkOffIcon from "@mui/icons-material/LinkOff";
import {
    ACCORDION_CONTROLS_SX, ACCORDION_HEADER_BOX_SX, ACCORDION_SUMMARY_SX, ColumnPickerPopover, TABLE_CELL_SX,
    TABLE_HEADER_CELL_SX, TABLE_HEADER_ROW_SX, getAccordionDetailsSx, useColumnVisibility,
    type ColumnDefinition, type UseColumnVisibilityReturn,
} from "@junctionrelay/styles";
import { toViewMode, ViewMode } from "../../types/devices";
import { IntegrationState, stateColor } from "./servingTypes";

// The pieces the Serving page's sections share, so its tables, chips and confirms read as one page.

// A section's open/closed state, kept in local storage as FrameEngine's bars keep theirs
// (String(open)). Read synchronously, so a section opens to its saved state without animating on load.
export const useExpanded = (key: string, initial: boolean): [boolean, (open: boolean) => void] => {
    const [expanded, setExpanded] = useState<boolean>(() => {
        try {
            const stored = window.localStorage.getItem(key);
            return stored === null ? initial : stored === "true";
        } catch { return initial; }
    });
    const set = useCallback((open: boolean) => {
        setExpanded(open);
        try { window.localStorage.setItem(key, String(open)); } catch { /* no storage */ }
    }, [key]);
    return [expanded, set];
};

// The explanation behind a heading: the page says it in a tooltip, not in a paragraph.
export const InfoTip = ({ title }: { title: ReactNode }) => (
    <Tooltip title={title}>
        <InfoOutlinedIcon fontSize="small" color="action" sx={{ cursor: "help" }} />
    </Tooltip>
);

// An alias reads the same wherever it is shown: it is the id integrations bind to.
export const AliasChip = ({ alias }: { alias: string }) => (
    <Chip size="small" variant="outlined" color="primary" label={alias} />
);

const stateIcon = (state: string) => {
    switch (state) {
        case "trued up": return <CheckCircleIcon />;
        case "pending": return <ScheduleIcon />;
        case "not in profile": return <LinkOffIcon />;
        default: return <HelpOutlineIcon />;
    }
};

// What an integration reported for one alias: trued up = success, pending = warning, unknown =
// default, not in profile = outlined.
export const StateChip = ({ label, st, detail }: { label: string; st: IntegrationState | undefined; detail?: string }) => {
    const state = st?.state ?? "unknown";
    const when = st?.at ? `reported ${new Date(st.at).toLocaleString()}` : "never reported";
    return (
        <Tooltip title={`${detail || state} · ${when}`}>
            <Chip size="small" icon={stateIcon(state)} label={label} color={stateColor(state)}
                variant={state === "not in profile" ? "outlined" : "filled"} />
        </Tooltip>
    );
};

// ---------------------------------------------------------------------------------------------
// The page's tables. Each is the app's standard table: columns defined once, shown, hidden and
// reordered through the shared column picker (useColumnVisibility + ColumnPickerPopover), every
// data column sortable, and both the columns and the sort kept in local storage.

export type SortOrder = "asc" | "desc";
export interface SortState { orderBy: string; order: SortOrder }

export interface ServingTable {
    columns: ColumnDefinition<string>[];
    cols: UseColumnVisibilityReturn<string>;
    sort: SortState;
    requestSort: (field: string) => void;
}

// One table's view state. storageKey names it in local storage: its columns under
// <key>_visible_columns, its sort under <key>_sort_state.
export const useServingTable = (storageKey: string, columns: ColumnDefinition<string>[], defaultSort: SortState): ServingTable => {
    const cols = useColumnVisibility(`${storageKey}_visible_columns`, columns);
    const sortKey = `${storageKey}_sort_state`;
    const [sort, setSort] = useState<SortState>(() => {
        try {
            const stored = JSON.parse(window.localStorage.getItem(sortKey) ?? "null");
            return stored && typeof stored.orderBy === "string" && (stored.order === "asc" || stored.order === "desc") ? stored : defaultSort;
        } catch { return defaultSort; }
    });
    useEffect(() => {
        try { window.localStorage.setItem(sortKey, JSON.stringify(sort)); } catch { /* no storage */ }
    }, [sort, sortKey]);
    const requestSort = useCallback((field: string) =>
        setSort(s => ({ orderBy: field, order: s.orderBy === field && s.order === "asc" ? "desc" : "asc" })), []);
    return { columns, cols, sort, requestSort };
};

export const sortedRows = <R,>(rows: R[], table: ServingTable, sortValue: (row: R, field: string) => string | number): R[] => {
    const { orderBy, order } = table.sort;
    return [...rows].sort((a, b) => {
        const x = sortValue(a, orderBy), y = sortValue(b, orderBy);
        const c = typeof x === "number" && typeof y === "number" ? x - y
            : String(x).localeCompare(String(y), undefined, { numeric: true, sensitivity: "base" });
        return order === "asc" ? c : -c;
    });
};

// The gear that opens a table's column picker. It sits in the section's header, so its click
// must not reach the header (openPopover stops it).
export const ColumnGear = ({ table }: { table: ServingTable }) => (
    <IconButton size="small" aria-label="columns" onClick={table.cols.openPopover}>
        <SettingsIcon fontSize="small" />
    </IconButton>
);

// The picker itself. Rendered OUTSIDE any accordion: it floats from the gear.
export const ColumnPicker = ({ table }: { table: ServingTable }) => (
    <ColumnPickerPopover
        allColumns={table.columns}
        orderedColumns={table.cols.orderedColumns}
        hiddenColumns={table.cols.hiddenColumns}
        anchorEl={table.cols.anchorEl}
        onClose={table.cols.closePopover}
        onToggle={table.cols.toggleColumn}
        onMove={table.cols.moveColumn}
        onReset={table.cols.resetToDefault}
    />
);

// The TABLE / STANDARD / MINI toggle, as Devices shows it (icon plus its word).
export const ViewModeToggle = ({ value, onChange }: { value: ViewMode; onChange: (mode: ViewMode) => void }) => (
    <Box onClick={e => e.stopPropagation()}>
        <ToggleButtonGroup value={value} exclusive size="small" aria-label="view mode"
            onChange={(_, mode: ViewMode | null) => { if (mode) onChange(mode); }}>
            <ToggleButton value="table" aria-label="table view">
                <TableViewIcon fontSize="small" />
                <Typography variant="caption" sx={{ ml: 0.5, display: { xs: "none", sm: "inline" } }}>Table</Typography>
            </ToggleButton>
            <ToggleButton value="standard" aria-label="standard tiles">
                <DashboardIcon fontSize="small" />
                <Typography variant="caption" sx={{ ml: 0.5, display: { xs: "none", sm: "inline" } }}>Standard</Typography>
            </ToggleButton>
            <ToggleButton value="mini" aria-label="mini tiles">
                <ViewModuleIcon fontSize="small" />
                <Typography variant="caption" sx={{ ml: 0.5, display: { xs: "none", sm: "inline" } }}>Mini</Typography>
            </ToggleButton>
        </ToggleButtonGroup>
    </Box>
);

// A list's view mode, kept in local storage under the given key.
export const useViewMode = (key: string): [ViewMode, (mode: ViewMode) => void] => {
    const [mode, setMode] = useState<ViewMode>(() => {
        try { return toViewMode(window.localStorage.getItem(key)); } catch { return "table"; }
    });
    const set = useCallback((next: ViewMode) => {
        setMode(next);
        try { window.localStorage.setItem(key, next); } catch { /* no storage */ }
    }, [key]);
    return [mode, set];
};

// The grid the card views lay out on: the same steps as Devices' tiles.
export const cardGridSx = (mode: ViewMode) => ({
    display: "grid",
    gap: mode === "mini" ? 1 : 2,
    gridTemplateColumns: mode === "mini"
        ? { xs: "repeat(2, minmax(0, 1fr))", sm: "repeat(3, minmax(0, 1fr))", md: "repeat(4, minmax(0, 1fr))", lg: "repeat(6, minmax(0, 1fr))" }
        : { xs: "minmax(0, 1fr)", sm: "repeat(2, minmax(0, 1fr))", md: "repeat(3, minmax(0, 1fr))", lg: "repeat(4, minmax(0, 1fr))" },
});

// ---------------------------------------------------------------------------------------------
// A section bar: FrameEngine's collapsible bar (the shared accordion styles). Left: icon, title,
// summary chips. Right: status chips and the section's controls (their clicks stay off the
// header). Open or closed is kept in local storage under storageKey.

interface SectionProps {
    storageKey: string;
    defaultExpanded: boolean;
    icon: ReactNode;
    title: ReactNode;
    // Chips beside the title: what the section holds, readable while it is closed.
    chips?: ReactNode;
    // Chips and buttons on the right.
    controls?: ReactNode;
    // Held open whatever was saved (an activation in flight).
    forceOpen?: boolean;
    // Details padding: 0 for a table, 2 otherwise (getAccordionDetailsSx).
    viewMode?: ViewMode | "content";
    dimmed?: boolean;
    nested?: boolean;
    children: ReactNode;
}

export const Section = ({ storageKey, defaultExpanded, icon, title, chips, controls, forceOpen, viewMode = "table", dimmed, nested, children }: SectionProps) => {
    const [expanded, setExpanded] = useExpanded(storageKey, defaultExpanded);
    return (
        <Accordion square={!nested} variant={nested ? "outlined" : "elevation"} disableGutters={nested}
            expanded={expanded || !!forceOpen} onChange={(_, open) => setExpanded(open)}
            sx={{ mb: nested ? 0 : 1, opacity: dimmed ? 0.7 : 1 }}>
            <AccordionSummary expandIcon={<ExpandMoreIcon />} sx={ACCORDION_SUMMARY_SX}>
                <Box sx={{ ...ACCORDION_HEADER_BOX_SX, gap: 1, minWidth: 0 }}>
                    <Box sx={{ display: "flex", alignItems: "center", columnGap: 1.5, rowGap: 0.5, flexWrap: "wrap", minWidth: 0 }}>
                        {icon}
                        <Typography variant="h6" sx={{ fontSize: nested ? "0.95rem" : "1rem" }}>{title}</Typography>
                        {chips}
                    </Box>
                    {controls && (
                        <Box sx={{ ...ACCORDION_CONTROLS_SX, flexShrink: 0 }} onClick={e => e.stopPropagation()}>
                            {controls}
                        </Box>
                    )}
                </Box>
            </AccordionSummary>
            <AccordionDetails sx={viewMode === "content" ? undefined : getAccordionDetailsSx(viewMode)}>
                {children}
            </AccordionDetails>
        </Accordion>
    );
};

// A table section's right-hand controls: the column gear (table view only, as the house shows
// it) and, where the list has tiles, the view toggle.
export const TableControls = ({ table, viewMode, onViewMode }: { table: ServingTable; viewMode?: ViewMode; onViewMode?: (m: ViewMode) => void }) => (
    <>
        {(viewMode ?? "table") === "table" && <ColumnGear table={table} />}
        {viewMode && onViewMode && <ViewModeToggle value={viewMode} onChange={onViewMode} />}
    </>
);

interface DataTableProps<R> {
    table: ServingTable;
    rows: R[];
    rowKey: (row: R) => string | number;
    renderCell: (row: R, field: string) => ReactNode;
    sortValue: (row: R, field: string) => string | number;
    emptyText: string;
    // Rows that are switched off read dimmed.
    dimmed?: (row: R) => boolean;
    // Table (default), or the STANDARD / MINI tiles.
    viewMode?: ViewMode;
    // A tile of its own; without one the tile is built from the visible columns.
    renderCard?: (row: R, mode: "standard" | "mini") => ReactNode;
}

// The pinned-end Actions column stays in view while the table scrolls sideways.
// The header cell lays the header row's tint over the paper, so it reads as one row.
type TintTheme = { palette: { divider: string; action: { hover: string } } };
const stickyEndSx = (header: boolean) => ({
    position: "sticky" as const,
    right: 0,
    zIndex: header ? 3 : 1,
    bgcolor: "background.paper",
    backgroundImage: header ? (t: TintTheme) => `linear-gradient(${t.palette.action.hover}, ${t.palette.action.hover})` : "none",
    boxShadow: (t: TintTheme) => `inset 1px 0 0 ${t.palette.divider}`,
});

export const DataTable = <R,>({ table, rows, rowKey, renderCell, sortValue, emptyText, dimmed, viewMode = "table", renderCard }: DataTableProps<R>) => {
    const visible = table.cols.visibleColumns
        .map(field => table.columns.find(c => c.field === field))
        .filter((c): c is ColumnDefinition<string> => c != null);
    const { sort } = table;
    const sorted = sortedRows(rows, table, sortValue);

    if (viewMode !== "table") {
        if (sorted.length === 0) {
            return (
                <Paper variant="outlined" sx={{ p: 3, textAlign: "center" }}>
                    <Typography color="textSecondary">{emptyText}</Typography>
                </Paper>
            );
        }
        // The default tile: the first visible column is its title, the rest label: value
        // (STANDARD) or only the next one (MINI), and the Actions at the foot.
        const dataCols = visible.filter(c => c.field !== "actions");
        const [titleCol, ...rest] = dataCols;
        const shown = viewMode === "mini" ? rest.slice(0, 1) : rest;
        return (
            <Box sx={cardGridSx(viewMode)}>
                {sorted.map(row => renderCard ? <Fragment key={rowKey(row)}>{renderCard(row, viewMode)}</Fragment> : (
                    <Card key={rowKey(row)} variant="outlined" sx={{ display: "flex", flexDirection: "column", opacity: dimmed?.(row) ? 0.7 : 1 }}>
                        <CardContent sx={{ flex: 1, display: "flex", flexDirection: "column", gap: 0.75, p: viewMode === "mini" ? 1 : 2, "&:last-child": { pb: viewMode === "mini" ? 1 : 2 } }}>
                            {titleCol && <Box sx={{ minWidth: 0, overflow: "hidden" }}>{renderCell(row, titleCol.field)}</Box>}
                            {shown.map(c => (
                                <Box key={c.field} sx={{ display: "flex", alignItems: "center", gap: 1, minWidth: 0, flexWrap: "wrap" }}>
                                    {viewMode === "standard" && <Typography variant="caption" color="text.secondary" sx={{ minWidth: 72 }}>{c.label}</Typography>}
                                    <Box sx={{ minWidth: 0, fontSize: "0.875rem" }}>{renderCell(row, c.field)}</Box>
                                </Box>
                            ))}
                            <Box sx={{ flex: 1 }} />
                            {table.columns.some(c => c.field === "actions") && <Box>{renderCell(row, "actions")}</Box>}
                        </CardContent>
                    </Card>
                ))}
            </Box>
        );
    }

    return (
        <TableContainer sx={{ overflowX: "auto" }}>
            <Table size="small">
                <TableHead>
                    <TableRow sx={TABLE_HEADER_ROW_SX}>
                        {visible.map(col => (
                            <TableCell key={col.field} align={col.align}
                                sortDirection={sort.orderBy === col.field ? sort.order : false}
                                sx={{
                                    ...TABLE_HEADER_CELL_SX,
                                    ...(col.width ? { width: col.width } : {}),
                                    ...(col.minWidth ? { minWidth: col.minWidth } : {}),
                                    ...(col.pinned === "end" ? stickyEndSx(true) : {}),
                                }}>
                                {col.sortable ? (
                                    <TableSortLabel active={sort.orderBy === col.field}
                                        direction={sort.orderBy === col.field ? sort.order : "asc"}
                                        onClick={() => table.requestSort(col.field)}>
                                        {col.label}
                                    </TableSortLabel>
                                ) : col.label}
                            </TableCell>
                        ))}
                    </TableRow>
                </TableHead>
                <TableBody>
                    {sorted.length === 0 ? (
                        <TableRow>
                            <TableCell colSpan={visible.length} sx={{ textAlign: "center", py: 3 }}>
                                <Typography color="textSecondary">{emptyText}</Typography>
                            </TableCell>
                        </TableRow>
                    ) : sorted.map(row => (
                        <TableRow key={rowKey(row)} hover sx={dimmed?.(row) ? { opacity: 0.7 } : undefined}>
                            {visible.map(col => (
                                <TableCell key={col.field} align={col.align}
                                    sx={{ ...TABLE_CELL_SX, ...(col.pinned === "end" ? stickyEndSx(false) : {}) }}>
                                    {renderCell(row, col.field)}
                                </TableCell>
                            ))}
                        </TableRow>
                    ))}
                </TableBody>
            </Table>
        </TableContainer>
    );
};

interface ConfirmProps {
    open: boolean;
    title: string;
    children: ReactNode;
    confirmLabel: string;
    color?: "primary" | "warning" | "error";
    onConfirm: () => void;
    onCancel: () => void;
}

// The page's one confirm: what is about to happen, then Cancel or the named action.
export const ConfirmDialog = ({ open, title, children, confirmLabel, color = "primary", onConfirm, onCancel }: ConfirmProps) => (
    <Dialog open={open} onClose={onCancel} maxWidth="xs" fullWidth>
        <DialogTitle>{title}</DialogTitle>
        <DialogContent>
            <Box sx={{ display: "flex", flexDirection: "column", gap: 2 }}>{children}</Box>
        </DialogContent>
        <DialogActions>
            <Button onClick={onCancel}>Cancel</Button>
            <Button variant="contained" color={color} onClick={onConfirm}>{confirmLabel}</Button>
        </DialogActions>
    </Dialog>
);
