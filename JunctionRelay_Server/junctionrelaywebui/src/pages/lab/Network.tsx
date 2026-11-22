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
import { useCallback, useEffect, useMemo, useState } from "react";
import {
    Box, Button, ButtonGroup, FormControlLabel, MenuItem, Paper, Switch, TextField, ToggleButton, ToggleButtonGroup, Typography, useTheme,
} from "@mui/material";
import CheckCircleIcon from "@mui/icons-material/CheckCircle";
import WarningAmberIcon from "@mui/icons-material/WarningAmber";
import InfoOutlinedIcon from "@mui/icons-material/InfoOutlined";
import { usePageTitle } from "../../hooks/usePageTitle";
import { useCanvasViewport } from "../../hooks/useCanvasViewport";
import {
    applyPatch, carries, computeGeometry, sameBend, Graph, inkOn, LabComponent, LabMachine, LabSpace, Layout, layoutOf, mediaTxt, MODULE_ORANGE, NetLink, NetNode, NetPlan,
    NetPort, QSFP_PURPLE, SFP_BLUE, speedTxt, VlanHighlight, VlanPathResult, ZONE_RED,
} from "../../components/Lab_Network_Model";
import { arrange } from "../../components/Lab_Network_Arrange";
import { evaluate } from "../../components/Lab_Network_Check";
import LabNetworkCanvas from "../../components/Lab_Network_Canvas";
import { AddDeviceDialog, EditDeviceDialog, FrameStyleDialog, netUrl, putJson, setNetPlan, VlansDialog, ZonesDialog } from "../../components/Lab_Network_Dialogs";
import LabNetworkPlanBar from "../../components/Lab_Network_PlanBar";
import { errorMessage } from "../../utils/errors";

// The NETWORK page - the topology of machines and switches, their ports and links, driven by the Lab
// inventory (a switch brings its ports with it) and editable here and over MCP. No site data is in this file:
//   * A DEVICE is a Lab machine, a Lab component (a switch, a modem) or a placeholder for something not
//     bought yet. It is drawn at its x/y; its FRAME is the Lab Space it is placed in, drawn around it.
//   * PORTS come from each record's 'ports' spec field when it is added, then are ordinary rows.
//   * LINKS join port to port, live or planned; a link's speed is the slower end. Lines are routed around
//     the cards, each in its own lane (Lab_Network_Router).
//   * ZONES (dmz | untrusted) are drawn as a red hatched band around their devices.
//   * VLANS live on ports (untagged = access, tagged = trunk). Every VLAN is drawn as a halo in its colour
//     around the cables that carry it; hiding some with the chips dims what the rest do not touch; VLAN path
//     lays one from a start device to end devices.
//   * PLANS are other versions of the page, one tab each beside Deployed (Lab_Network_PlanBar); every call
//     carries the tab's plan (netUrl). An archived plan is read-only, so its editing buttons are hidden.
// The map pans and zooms inside its box (useCanvasViewport). Edit layout drags devices, frames and port tabs
// on a grid; Save writes the moves in one go (PUT api/lab/network/layout).

const isGraph = (v: unknown): v is Graph => typeof v === "object" && v !== null && "nodes" in v && "ports" in v && "links" in v;
const listOf = <T,>(v: unknown): T[] => (Array.isArray(v) ? v : []);
const isPathResult = (v: unknown): v is VlanPathResult => typeof v === "object" && v !== null && "linkIds" in v && "ports" in v && "conflicts" in v;

const HomelabNetwork = () => {
    usePageTitle("Homelab Network");
    const theme = useTheme();
    const [graph, setGraph] = useState<Graph>({ nodes: [], ports: [], links: [], zones: [], checks: [], vlans: [] });
    const [machines, setMachines] = useState<LabMachine[]>([]);
    const [components, setComponents] = useState<LabComponent[]>([]);
    const [spaces, setSpaces] = useState<LabSpace[]>([]);
    const [frameEdit, setFrameEdit] = useState<LabSpace | null>(null);
    const frameStyles = useMemo(() => new Map(spaces.map(s => [s.id, { frameColor: s.frameColor ?? null, frameWidth: s.frameWidth ?? null, fillColor: s.fillColor ?? null }])), [spaces]);
    const [error, setError] = useState<string | null>(null);
    const [loaded, setLoaded] = useState(false);
    // the tab on screen, remembered per browser
    const [plans, setPlans] = useState<NetPlan[]>([]);
    const [planId, setPlanId] = useState<number>(() => {
        try { return Number(localStorage.getItem("jr.network.plan")) || 0; } catch { return 0; }
    });
    const choosePlan = (id: number) => {
        try { localStorage.setItem("jr.network.plan", String(id)); } catch { /* private window */ }
        setPlanId(id);
    };

    const load = useCallback(async () => {
        try {
            const pRes = await fetch("/api/lab/network/plans");
            const known = pRes.ok ? listOf<NetPlan>(await pRes.json()) : [];
            setPlans(known);
            const plan = planId && known.some(p => p.id === planId) ? planId : 0;     // a deleted or deployed plan falls back to Deployed
            if (plan !== planId) setPlanId(plan);
            setNetPlan(plan);
            const [gRes, mRes, cRes, sRes] = await Promise.all([
                fetch(netUrl("/api/lab/network")), fetch("/api/lab/machines?placeholders=false"), fetch("/api/lab/components"), fetch("/api/lab/spaces"),
            ]);
            if (!gRes.ok) throw new Error(await gRes.text());
            const g: unknown = await gRes.json();
            if (!isGraph(g)) throw new Error("The network came back in an unexpected shape.");
            setGraph(g);
            if (mRes.ok) setMachines(listOf<LabMachine>(await mRes.json()));
            if (cRes.ok) setComponents(listOf<LabComponent>(await cRes.json()));
            if (sRes.ok) setSpaces(listOf<LabSpace>(await sRes.json()));
            setError(null);
        } catch (e) {
            setError(errorMessage(e));
        } finally { setLoaded(true); }
    }, [planId]);
    useEffect(() => { load(); }, [load]);
    const readOnly = !!graph.readOnly;

    const [showFree, setShowFree] = useState(false);
    const viewport = useCanvasViewport("jr.network.view");

    // ---- edit layout: a draft, an undo stack, Save / Cancel ----
    const committed = useMemo(() => layoutOf(graph), [graph]);
    const [editing, setEditing] = useState(false);
    const [draft, setDraft] = useState<Layout | null>(null);
    const [undo, setUndo] = useState<Layout[]>([]);
    const [problem, setProblem] = useState<string | null>(null);
    const [saving, setSaving] = useState(false);
    const layout = editing && draft ? draft : committed;
    const [tidying, setTidying] = useState(false);
    const [tidyNote, setTidyNote] = useState<string | null>(null);
    const startEdit = () => { setDraft(committed); setUndo([]); setProblem(null); setTidyNote(null); setEditing(true); setConnectMode(false); };
    const cancelEdit = () => { setDraft(null); setUndo([]); setProblem(null); setTidyNote(null); setEditing(false); };
    const onLayout = (next: Layout) => { setUndo(u => [...u, layout]); setDraft(next); setProblem(null); };
    // Tidy: the same arrange as MCP's lab_network_arrange, into the draft - see it, Undo it, or Save it
    const tidy = () => {
        setTidying(true); setTidyNote(null);
        setTimeout(() => {      // let the button show "Tidying..." before the search holds the page
            try {
                const a = arrange(graph, layout, showFree);
                const changes = (a.patch.nodes?.length ?? 0) + (a.patch.ports?.length ?? 0) + (a.patch.margins?.length ?? 0);
                if (changes === 0) setTidyNote(a.before.length === 0 ? "Nothing to tidy." : `No change helps the ${a.before.length} problem(s) left.`);
                else {
                    onLayout(applyPatch(layout, a.patch));
                    setTidyNote(`${a.before.length} problem(s) before, ${a.after.length} after - Undo to go back.`);
                }
            } finally { setTidying(false); }
        }, 30);
    };
    const undoOne = useCallback(() => {
        setUndo(u => {
            const prev = u[u.length - 1];
            if (prev) setDraft(prev);
            return u.slice(0, -1);
        });
    }, []);
    useEffect(() => {
        if (!editing) return;
        const key = (e: KeyboardEvent) => {
            if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "z") { e.preventDefault(); undoOne(); }
        };
        window.addEventListener("keydown", key);
        return () => window.removeEventListener("keydown", key);
    }, [editing, undoOne]);
    const saveLayout = async () => {
        if (!draft) return;
        const nodes = [...draft.at.entries()]
            .filter(([id, p]) => { const o = committed.at.get(id); return !o || o.x !== p.x || o.y !== p.y; })
            .map(([id, p]) => ({ id, x: p.x, y: p.y }));
        const ports = [...draft.edge.entries()]
            .filter(([id, e]) => { const o = committed.edge.get(id); return !o || o.side !== e.side || o.position !== e.position; })
            .map(([id, e]) => ({ id, side: e.side, position: e.position }));
        const keys = new Set([...draft.grow.keys(), ...committed.grow.keys()]);
        const margins = [...keys].flatMap(key => {
            const g = draft.grow.get(key), o = committed.grow.get(key);
            const same = (g?.left ?? 0) === (o?.left ?? 0) && (g?.top ?? 0) === (o?.top ?? 0) && (g?.right ?? 0) === (o?.right ?? 0) && (g?.bottom ?? 0) === (o?.bottom ?? 0);
            return same ? [] : [{ key, growLeft: g?.left ?? 0, growTop: g?.top ?? 0, growRight: g?.right ?? 0, growBottom: g?.bottom ?? 0 }];
        });
        const links = [...new Set([...draft.bend.keys(), ...committed.bend.keys()])]
            .filter(id => !sameBend(draft.bend.get(id), committed.bend.get(id)))
            .map(id => ({ id, bendX: draft.bend.get(id)?.x ?? null, bendY: draft.bend.get(id)?.y ?? null }));
        setSaving(true);
        try {
            if (nodes.length || ports.length || margins.length || links.length) {
                const res = await putJson("/api/lab/network/layout", "PUT", { nodes, ports, margins, links });
                if (!res.ok) throw new Error(await res.text());
                await load();
            }
            setDraft(null); setUndo([]); setEditing(false);
        } catch (e) { setProblem(errorMessage(e)); } finally { setSaving(false); }
    };

    // ---- the view: fit once on first visit, and on demand ----
    const linked = useMemo(() => new Set(graph.links.flatMap(l => [l.portAId, l.portBId])), [graph.links]);
    const bounds = useMemo(() => computeGeometry(graph, layout, p => showFree || linked.has(p.id)).bounds, [graph, layout, showFree, linked]);
    // the layout's own problems (overlaps, lines over text...): the same checks as MCP's lab_network_check
    const layoutProblems = useMemo(() => (graph.nodes.length ? evaluate(graph, layout, showFree).problems : []), [graph, layout, showFree]);
    const [fitted, setFitted] = useState(false);
    useEffect(() => {
        if (fitted || !loaded || graph.nodes.length === 0) return;
        setFitted(true);
        if (!viewport.restored) viewport.fit(bounds);
    }, [fitted, loaded, graph.nodes.length, viewport, bounds]);

    // ---- selection and connect mode ----
    const [selected, setSelected] = useState<{ port?: number; link?: number } | null>(null);
    const [connectMode, setConnectMode] = useState(false);
    const [armed, setArmed] = useState<number | null>(null);
    const [actionError, setActionError] = useState<string | null>(null);
    // Two picks make a PENDING link; nothing is written until "Connect" on the confirm bar.
    const [pending, setPending] = useState<{ a: number; b: number; status: "live" | "planned" } | null>(null);
    const onPort = (id: number) => {
        setActionError(null);
        if (!connectMode || linked.has(id)) { setSelected({ port: id }); setArmed(null); setPending(null); return; }
        if (armed == null) { setArmed(id); setPending(null); return; }
        if (armed === id) { setArmed(null); setPending(null); return; }
        setPending({ a: armed, b: id, status: "live" });
    };
    const confirmLink = async () => {
        if (!pending) return;
        const res = await putJson("/api/lab/network/links", "POST", { portAId: pending.a, portBId: pending.b, status: pending.status });
        if (!res.ok) { setActionError(await res.text()); return; }
        const saved: unknown = await res.json();
        setArmed(null); setPending(null);
        if (typeof saved === "object" && saved !== null && "id" in saved && typeof saved.id === "number") setSelected({ link: saved.id });
        await load();
    };
    const cancelLink = () => { setArmed(null); setPending(null); };
    // Escape leaves connect mode, dropping a half-made link.
    useEffect(() => {
        if (!connectMode) return;
        const onKey = (e: KeyboardEvent) => { if (e.key === "Escape") { setConnectMode(false); setArmed(null); setPending(null); } };
        window.addEventListener("keydown", onKey);
        return () => window.removeEventListener("keydown", onKey);
    }, [connectMode]);
    const setLinkStatus = async (l: NetLink, status: string) => {
        const res = await putJson(`/api/lab/network/links/${l.id}`, "PUT", { ...l, status });
        if (!res.ok) setActionError(await res.text());
        await load();
    };
    const deleteLink = async (id: number) => {
        await putJson(`/api/lab/network/links/${id}`, "DELETE");
        setSelected(null);
        await load();
    };

    const [addOpen, setAddOpen] = useState(false);
    const [zonesOpen, setZonesOpen] = useState(false);
    const [editNode, setEditNode] = useState<NetNode | null>(null);

    const portById = useMemo(() => new Map(graph.ports.map(p => [p.id, p])), [graph.ports]);
    const nodeById = useMemo(() => new Map(graph.nodes.map(n => [n.id, n])), [graph.nodes]);
    const linkOf = (id: number) => graph.links.find(l => l.portAId === id || l.portBId === id);
    const sel = selected?.port != null ? portById.get(selected.port) : undefined;
    const selLink = selected?.link != null ? graph.links.find(l => l.id === selected.link) : sel ? linkOf(sel.id) : undefined;
    const otherEnd = (l: NetLink, from?: NetPort) => portById.get(from && l.portAId === from.id ? l.portBId : l.portAId);
    const portLabel = (p?: NetPort) => (p ? `${nodeById.get(p.nodeId)?.displayName ?? `#${p.nodeId}`} · ${p.name}` : "?");

    // ---- VLANs: chips pick which paths are drawn; VLAN path lays one along the links ----
    const vlans = useMemo(() => graph.vlans ?? [], [graph.vlans]);
    const [vlansOpen, setVlansOpen] = useState(false);
    // ⛔ Every VLAN is drawn unless hidden: the map is where VLANs are seen, not a mode. Hidden ones are remembered per browser.
    const [hiddenVlans, setHiddenVlansState] = useState<number[]>(() => {
        try { const v = JSON.parse(localStorage.getItem("lab_network_hidden_vlans") ?? "[]"); return Array.isArray(v) ? v : []; } catch { return []; }
    });
    const setHiddenVlans = useCallback((f: (s: number[]) => number[]) => setHiddenVlansState(s => {
        const next = f(s);
        try { localStorage.setItem("lab_network_hidden_vlans", JSON.stringify(next)); } catch { /* storage blocked: still works for this visit */ }
        return next;
    }), []);
    const shownVlans = useMemo(() => vlans.filter(v => !hiddenVlans.includes(v.id)).map(v => v.id), [vlans, hiddenVlans]);
    // picking: a VLAN, then the start device (its gateway by default), then end devices; the server previews, Apply writes
    const [path, setPath] = useState<{ vlanId: number; from: number | null; to: number[]; tagged: boolean } | null>(null);
    const [preview, setPreview] = useState<{ result: VlanPathResult | null; error: string | null }>({ result: null, error: null });
    const vlanTxt = (id: number) => { const v = vlans.find(x => x.id === id); return v ? `${v.tag} ${v.name}` : `#${id}`; };
    const startPath = () => {
        const v = vlans.find(x => shownVlans.includes(x.id)) ?? vlans[0];
        if (!v) { setVlansOpen(true); return; }
        setPath({ vlanId: v.id, from: v.gatewayNodeId, to: [], tagged: false }); setConnectMode(false); setSelected(null);
    };
    const pickNode = (id: number) => {
        if (!path) return;
        if (path.from == null) setPath({ ...path, from: id });
        else if (id === path.from) setPath({ ...path, from: null });
        else setPath({ ...path, to: path.to.includes(id) ? path.to.filter(x => x !== id) : [...path.to, id] });
    };
    const runPath = useCallback(async (apply: boolean) => {
        if (!path || path.from == null || path.to.length === 0) { setPreview({ result: null, error: null }); return; }
        const res = await putJson(`/api/lab/network/vlans/${path.vlanId}/path`, "POST", { fromNodeId: path.from, toNodeIds: path.to, tagged: path.tagged, apply });
        if (!res.ok) { setPreview({ result: null, error: await res.text() }); return; }
        const result: unknown = await res.json();
        if (!isPathResult(result)) { setPreview({ result: null, error: "The path came back in an unexpected shape." }); return; }
        if (apply && result.applied) {
            setPath(null); setPreview({ result: null, error: null });
            setHiddenVlans(s => s.filter(x => x !== path.vlanId));
            await load();
        } else setPreview({ result, error: null });
    }, [path, load, setHiddenVlans]);
    useEffect(() => { const t = setTimeout(() => runPath(false), 200); return () => clearTimeout(t); }, [runPath]);
    useEffect(() => {
        if (!path) return;
        const onKey = (e: KeyboardEvent) => { if (e.key === "Escape") setPath(null); };
        window.addEventListener("keydown", onKey);
        return () => window.removeEventListener("keydown", onKey);
    }, [path]);
    const highlight = useMemo((): VlanHighlight | null => {
        const add = (m: Map<number, string[]>, id: number, c: string) => { const cs = m.get(id) ?? []; if (!cs.includes(c)) m.set(id, [...cs, c]); };
        const h: VlanHighlight = { links: new Map(), nodes: new Map(), ports: new Map(), dim: !!path || shownVlans.length < vlans.length };
        if (path) {
            // laying a path: what it would cover, in its VLAN's colour
            const c = vlans.find(v => v.id === path.vlanId)?.color ?? "#1e88e5";
            [path.from, ...path.to].forEach(id => { if (id != null) add(h.nodes, id, c); });
            preview.result?.nodeIds.forEach(id => add(h.nodes, id, c));
            preview.result?.linkIds.forEach(id => add(h.links, id, c));
            preview.result?.ports.forEach(p => add(h.ports, p.portId, c));
            return h;
        }
        const picked = vlans.filter(v => shownVlans.includes(v.id));
        if (picked.length === 0) return null;
        for (const p of graph.ports) for (const v of picked) if (carries(p, v.id)) { add(h.ports, p.id, v.color); add(h.nodes, p.nodeId, v.color); }
        for (const l of graph.links) for (const v of picked)
            if (carries(portById.get(l.portAId), v.id) && carries(portById.get(l.portBId), v.id)) add(h.links, l.id, v.color);
        return h;
    }, [path, preview.result, vlans, shownVlans, graph.ports, graph.links, portById]);

    return (
        <Box sx={{ p: 3 }}>
            <LabNetworkPlanBar plans={plans} planId={planId}
                onSelect={id => { cancelEdit(); setConnectMode(false); setPath(null); choosePlan(id); }}
                onChanged={async select => { if (select !== undefined && select !== planId) choosePlan(select); else await load(); }} />
            <Box sx={{ display: "flex", alignItems: "flex-end", gap: 2, flexWrap: "wrap", mb: 2 }}>
                <Box sx={{ flex: 1, minWidth: 280 }}>
                    <Typography variant="h5" sx={{ fontWeight: 700 }}>Network</Typography>
                    <Typography sx={{ fontSize: 13, color: "text.secondary" }}>
                        Every device is a Lab machine or component (or a placeholder for one not bought yet); frames are the rooms they are
                        in, with each rack or desk drawn inside its room. Ports come from each record&#39;s ports field; links join port to port. Edited here and through MCP
                        (lab_network, lab_set_network_node, lab_set_network_port, lab_connect, lab_set_vlan, lab_vlan_path).
                    </Typography>
                </Box>
                <FormControlLabel control={<Switch size="small" checked={showFree} onChange={e => setShowFree(e.target.checked)} />} label="Show free ports" />
                {editing ? (
                    <>
                        <Typography sx={{ fontSize: 12.5, color: "text.secondary", maxWidth: 360 }}>
                            Drag devices, frames (by their top bar), port tabs, and frame or zone edges to resize. Ctrl+Z undoes.
                        </Typography>
                        {tidyNote && <Typography sx={{ fontSize: 12.5, color: "text.secondary" }}>{tidyNote}</Typography>}
                        <Button size="small" variant="outlined" onClick={tidy} disabled={tidying || saving}
                            title="Clear overlaps, crossings and lines over text with small moves - the same as MCP lab_network_arrange">
                            {tidying ? "Tidying…" : "Tidy"}
                        </Button>
                        <Button size="small" onClick={undoOne} disabled={undo.length === 0}>Undo</Button>
                        <Button size="small" onClick={cancelEdit} disabled={saving}>Cancel</Button>
                        <Button size="small" variant="contained" onClick={saveLayout} disabled={saving || undo.length === 0}>{saving ? "Saving…" : "Save layout"}</Button>
                    </>
                ) : readOnly ? null : (
                    <>
                        <Button size="small" variant={connectMode ? "contained" : "outlined"}
                            onClick={() => { setConnectMode(!connectMode); setArmed(null); setPending(null); if (!connectMode) setShowFree(true); }}>
                            {connectMode ? (pending ? "Confirm below" : armed != null ? "Pick the other port…" : "Connect: pick a port") : "Connect"}
                        </Button>
                        {connectMode && (
                            <Button size="small" onClick={() => { setConnectMode(false); setArmed(null); setPending(null); }}>Cancel</Button>
                        )}
                        <Button size="small" variant="outlined" onClick={() => setZonesOpen(true)}>Zones</Button>
                        <Button size="small" variant="outlined" onClick={() => setVlansOpen(true)}>VLANs</Button>
                        {vlans.length > 0 && (
                            <Button size="small" variant={path ? "contained" : "outlined"} onClick={() => (path ? setPath(null) : startPath())}
                                title="Lay a VLAN along the links: pick the start device, then the end devices">
                                {path ? "Cancel VLAN path" : "VLAN path"}
                            </Button>
                        )}
                        <Button size="small" variant="outlined" onClick={() => setAddOpen(true)}>Add device</Button>
                        <Button size="small" variant="outlined" onClick={() => { setPath(null); startEdit(); }}>Edit layout</Button>
                    </>
                )}
            </Box>
            {pending && (
                <Paper variant="outlined" sx={{ p: 1, mb: 1.5, display: "flex", alignItems: "center", gap: 1.5, flexWrap: "wrap", borderColor: "#ed6c02" }}>
                    <Typography sx={{ fontSize: 13, fontWeight: 600 }}>{portLabel(portById.get(pending.a))} ↔ {portLabel(portById.get(pending.b))}</Typography>
                    <TextField select size="small" value={pending.status}
                        onChange={e => setPending({ ...pending, status: e.target.value === "planned" ? "planned" : "live" })} sx={{ minWidth: 110 }}>
                        <MenuItem value="live">live</MenuItem>
                        <MenuItem value="planned">planned</MenuItem>
                    </TextField>
                    <Button size="small" variant="contained" onClick={confirmLink}>Connect</Button>
                    <Button size="small" onClick={cancelLink}>Cancel</Button>
                    {actionError && <Typography color="error" sx={{ fontSize: 12 }}>{actionError}</Typography>}
                </Paper>
            )}
            {path && (
                <Paper variant="outlined" sx={{ p: 1, mb: 1.5, borderColor: vlans.find(v => v.id === path.vlanId)?.color }}>
                    <Box sx={{ display: "flex", alignItems: "center", gap: 1.5, flexWrap: "wrap" }}>
                        <TextField select size="small" label="VLAN" value={path.vlanId} sx={{ minWidth: 150 }}
                            onChange={e => { const v = vlans.find(x => x.id === Number(e.target.value)); if (v) setPath({ ...path, vlanId: v.id, from: path.from ?? v.gatewayNodeId }); }}>
                            {vlans.map(v => <MenuItem key={v.id} value={v.id}>{v.tag} {v.name}</MenuItem>)}
                        </TextField>
                        <Typography sx={{ fontSize: 13 }}>
                            <b>From</b> {path.from != null ? nodeById.get(path.from)?.displayName : "click the start device (pfSense or a switch)"}
                            {path.from != null && <> · <b>to</b> {path.to.length ? path.to.map(id => nodeById.get(id)?.displayName).join(", ") : "click the end devices"}</>}
                        </Typography>
                        <FormControlLabel control={<Switch size="small" checked={path.tagged} onChange={e => setPath({ ...path, tagged: e.target.checked })} />}
                            label="Tagged at the end devices too" />
                        <Box sx={{ flex: 1 }} />
                        <Button size="small" variant="contained" onClick={() => runPath(true)}
                            disabled={!preview.result || preview.result.conflicts.length > 0 || preview.result.ports.every(p => p.change === "none")}>Apply</Button>
                        <Button size="small" onClick={() => setPath(null)}>Cancel</Button>
                    </Box>
                    <Typography sx={{ fontSize: 12, color: "text.secondary", mt: 0.5 }}>
                        Click a device to add or drop it; click the start device to pick another. Tagged on every link between, untagged on the last hop to each end device.
                    </Typography>
                    {preview.error && <Typography color="error" sx={{ fontSize: 12.5, mt: 0.5 }}>{preview.error}</Typography>}
                    {preview.result && (
                        <Box sx={{ mt: 0.5 }}>
                            {preview.result.conflicts.map(c => <Typography key={c} color="error" sx={{ fontSize: 12.5 }}>{c}</Typography>)}
                            {preview.result.ports.map(p => (
                                <Typography key={p.portId} sx={{ fontSize: 12.5, color: p.change === "none" ? "text.disabled" : "text.primary" }}>{p.text}</Typography>
                            ))}
                        </Box>
                    )}
                </Paper>
            )}

            <Box sx={{ display: "flex", gap: 2, flexWrap: "wrap", alignItems: "center", mb: 1.5, fontSize: 12, color: "text.secondary" }}>
                {[["RJ45", theme.palette.background.paper], ["SFP+", SFP_BLUE], ["QSFP", QSFP_PURPLE], ["SFP+ with RJ45 module", MODULE_ORANGE]].map(([l, c]) => (
                    <Box key={l} sx={{ display: "flex", alignItems: "center", gap: 0.5 }}>
                        <Box sx={{ width: 18, height: 13, bgcolor: c, border: `1.5px solid ${theme.palette.text.primary}`, borderRadius: "3px" }} />{l}
                    </Box>
                ))}
                {([["100G+", QSFP_PURPLE, false], ["10G", "#1e6fd9", false], ["2.5G", "#2e7d32", false], ["1G or less", "#78909c", false], ["planned", "#78909c", true]] as const).map(([l, c, d]) => (
                    <Box key={l} sx={{ display: "flex", alignItems: "center", gap: 0.5 }}>
                        <Box sx={{ width: 22, borderTop: `3px ${d ? "dashed" : "solid"} ${c}` }} />{l}
                    </Box>
                ))}
                <Box sx={{ display: "flex", alignItems: "center", gap: 0.5 }}>
                    <Box sx={{ width: 22, height: 13, border: `4px solid transparent`, borderRadius: "2px",
                        borderImage: `repeating-linear-gradient(45deg, ${ZONE_RED} 0 3px, transparent 3px 6px) 4` }} />DMZ / untrusted zone
                </Box>
                {vlans.length > 0 && !path && (
                    <Box sx={{ display: "flex", alignItems: "center", gap: 0.75, flexWrap: "wrap" }}>
                        <Typography sx={{ fontSize: 12, fontWeight: 700 }}>VLANs:</Typography>
                        {vlans.map(v => {
                            const on = shownVlans.includes(v.id);
                            return (
                                <Box key={v.id} component="button" type="button" title={`${on ? "Hide" : "Show"} VLAN ${v.tag}'s path${v.subnet ? ` (${v.subnet})` : ""}`}
                                    onClick={() => setHiddenVlans(s => (on ? [...s, v.id] : s.filter(x => x !== v.id)))}
                                    sx={{ font: "inherit", fontSize: 12, fontWeight: 700, cursor: "pointer", borderRadius: "10px", px: 1, py: 0.1,
                                        border: `2px solid ${v.color}`, bgcolor: on ? v.color : "transparent", color: on ? inkOn(v.color) : "text.primary" }}>
                                    {v.tag} {v.name}
                                </Box>
                            );
                        })}
                        {hiddenVlans.length > 0 && <Button size="small" onClick={() => setHiddenVlans(() => [])} sx={{ minWidth: 0, fontSize: 12 }}>show all</Button>}
                    </Box>
                )}
                <Box sx={{ flex: 1 }} />
                <Typography sx={{ fontSize: 12, color: "text.secondary" }}>Wheel zooms the map; drag its background (or middle-drag) to move around.</Typography>
                <ButtonGroup size="small" variant="outlined">
                    <Button onClick={() => viewport.zoomAt(1 / 1.2)} title="Zoom out">−</Button>
                    <Button onClick={viewport.actualSize} title="Back to 100%" sx={{ fontVariantNumeric: "tabular-nums", minWidth: 56 }}>{Math.round(viewport.view.scale * 100)}%</Button>
                    <Button onClick={() => viewport.zoomAt(1.2)} title="Zoom in">+</Button>
                    <Button onClick={() => viewport.fit(bounds)} title="Fit the whole map">Fit</Button>
                </ButtonGroup>
            </Box>

            {error && <Typography color="error" sx={{ mb: 2 }}>{error}</Typography>}
            {actionError && !pending && <Typography color="error" sx={{ mb: 1, fontSize: 13 }}>{actionError}</Typography>}
            {problem && <Typography color="error" sx={{ mb: 1, fontSize: 13 }}>{problem}</Typography>}

            {loaded && graph.nodes.length === 0 ? (
                <Paper sx={{ p: 3 }}>
                    <Typography sx={{ fontSize: 14 }}>
                        No devices yet. Add a switch, router or machine with Add device: its ports come from the ports field on its Lab record
                        (a machine&#39;s from its NICs and motherboard). Frames appear for the Lab Spaces the devices are placed in.
                    </Typography>
                </Paper>
            ) : (
                <LabNetworkCanvas graph={graph} layout={layout} editing={editing} showFree={showFree} viewport={viewport}
                    selected={selected} armed={armed} pendingPort={pending?.b ?? null}
                    onPort={onPort} onLink={id => { setSelected({ link: id }); setActionError(null); }} onEditNode={setEditNode}
                    onLayout={onLayout} frameStyles={frameStyles}
                    onEditFrame={id => setFrameEdit(spaces.find(s => s.id === id) ?? null)}
                    vlanHighlight={editing ? null : highlight} onNode={path ? pickNode : undefined} />
            )}

            <Box sx={{ display: "grid", gridTemplateColumns: { xs: "1fr", md: "1fr 1fr" }, gap: 2, mt: 2 }}>
                <Paper sx={{ p: 2 }}>
                    <Typography sx={{ fontSize: 14, fontWeight: 700, mb: 1 }}>Selected</Typography>
                    {!sel && !selLink && <Typography sx={{ fontSize: 13, color: "text.disabled" }}>Click a port or a link.</Typography>}
                    {sel && (
                        <Box sx={{ display: "grid", gridTemplateColumns: "max-content 1fr", gap: "3px 12px", fontSize: 13 }}>
                            <Typography sx={{ fontSize: 13, color: "text.secondary" }}>Port</Typography><Typography sx={{ fontSize: 13 }}>{portLabel(sel)}</Typography>
                            <Typography sx={{ fontSize: 13, color: "text.secondary" }}>Media</Typography><Typography sx={{ fontSize: 13 }}>{mediaTxt(sel.media)}, {speedTxt(sel.speedGb)}</Typography>
                            <Typography sx={{ fontSize: 13, color: "text.secondary" }}>Module</Typography><Typography sx={{ fontSize: 13 }}>{sel.moduleName || sel.moduleLabel || "none"}</Typography>
                            <Typography sx={{ fontSize: 13, color: "text.secondary" }}>Provided by</Typography><Typography sx={{ fontSize: 13 }}>{sel.sourceName || nodeById.get(sel.nodeId)?.refLine}</Typography>
                            {vlans.length > 0 && (
                                <>
                                    <Typography sx={{ fontSize: 13, color: "text.secondary" }}>VLANs</Typography>
                                    <Typography sx={{ fontSize: 13 }}>
                                        {[sel.untaggedVlanId != null ? `untagged ${vlanTxt(sel.untaggedVlanId)}` : null,
                                            (sel.taggedVlanIds ?? []).length ? `tagged ${(sel.taggedVlanIds ?? []).map(vlanTxt).join(", ")}` : null].filter(Boolean).join(" · ") || "none"}
                                    </Typography>
                                </>
                            )}
                            <Typography sx={{ fontSize: 13, color: "text.secondary" }}>Connected to</Typography>
                            <Typography sx={{ fontSize: 13 }}>{selLink ? portLabel(otherEnd(selLink, sel)) : "free"}</Typography>
                        </Box>
                    )}
                    {selLink && (
                        <Box sx={{ mt: sel ? 1.5 : 0 }}>
                            {!sel && <Typography sx={{ fontSize: 13 }}>{portLabel(portById.get(selLink.portAId))} ↔ {portLabel(portById.get(selLink.portBId))}</Typography>}
                            <Typography sx={{ fontSize: 13, color: "text.secondary", mt: 0.5 }}>Link #{selLink.id} · {speedTxt(selLink.speedGb)}</Typography>
                            <Box sx={{ display: "flex", gap: 1, alignItems: "center", mt: 1 }}>
                                <ToggleButtonGroup size="small" exclusive value={selLink.status} onChange={(_, v) => typeof v === "string" && setLinkStatus(selLink, v)}>
                                    <ToggleButton value="live">live</ToggleButton>
                                    <ToggleButton value="planned">planned</ToggleButton>
                                </ToggleButtonGroup>
                                <Button size="small" color="error" onClick={() => deleteLink(selLink.id)}>Remove link</Button>
                            </Box>
                        </Box>
                    )}
                </Paper>
                <Paper sx={{ p: 2 }}>
                    <Typography sx={{ fontSize: 14, fontWeight: 700, mb: 1 }}>Checks</Typography>
                    {graph.checks.length === 0 && layoutProblems.length === 0 && <Typography sx={{ fontSize: 13, color: "text.disabled" }}>Nothing to report.</Typography>}
                    {layoutProblems.map((p, i) => (
                        <Box key={`l${i}`} sx={{ display: "flex", gap: 1, alignItems: "flex-start", mb: 0.75 }}>
                            <WarningAmberIcon sx={{ fontSize: 18, color: "#ed6c02" }} />
                            <Typography sx={{ fontSize: 13 }}>Layout: {p.text}{editing ? "" : " (Edit layout, then Tidy)"}</Typography>
                        </Box>
                    ))}
                    {graph.checks.map((c, i) => (
                        <Box key={i} sx={{ display: "flex", gap: 1, alignItems: "flex-start", mb: 0.75 }}>
                            {c.level === "warn" ? <WarningAmberIcon sx={{ fontSize: 18, color: "#ed6c02" }} />
                                : c.level === "ok" ? <CheckCircleIcon sx={{ fontSize: 18, color: "#2e7d32" }} />
                                : <InfoOutlinedIcon sx={{ fontSize: 18, color: "#1565c0" }} />}
                            <Typography sx={{ fontSize: 13 }}>{c.text}</Typography>
                        </Box>
                    ))}
                </Paper>
            </Box>

            <AddDeviceDialog open={addOpen} onClose={() => setAddOpen(false)} onSaved={load}
                graph={graph} machines={machines} components={components} spaces={spaces} />
            <EditDeviceDialog node={editNode} onClose={() => setEditNode(null)} onSaved={load}
                graph={graph} components={components} spaces={spaces} />
            <FrameStyleDialog space={frameEdit} onClose={() => setFrameEdit(null)} onSaved={load} />
            <ZonesDialog open={zonesOpen} onClose={() => setZonesOpen(false)} onSaved={load} graph={graph} />
            <VlansDialog open={vlansOpen} onClose={() => setVlansOpen(false)} onSaved={load} graph={graph} />
        </Box>
    );
};

export default HomelabNetwork;
