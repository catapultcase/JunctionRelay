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

// The Network page's data and geometry - no React, no DOM: the server runs this same file under Node
// (Lab_Network_Engine) so MCP sees exactly what the page draws. A device's card sits at its stored x/y
// (canvas pixels on a 20px grid); its size follows its ports and its title; frames (Lab Spaces, nested to
// any depth: room > desk > rack) are DRAWN AROUND their devices, so moving a frame means moving its
// devices. A rack is never drawn squatter than the real thing, and racks of the same size standing in
// the same room are drawn the same size. Port tabs are centred on 10px grid lines so the link router
// (Lab_Network_Router) can run lines straight out of them.

export interface NetNode {
    id: number; machineId: number | null; componentId: number | null; label: string | null; portsSpec: string | null;
    status: string; spaceId: number | null; x: number | null; y: number | null; notes: string | null;
    displayName: string | null; refLine: string | null; resolvedSpaceId: number | null; resolvedSpaceName: string | null;
    placementNote: string | null; missing: boolean;
    frameSpaceId: number | null; frameSpaceName: string | null; subSpaceId: number | null; subSpaceName: string | null;
    spacePath?: number[] | null;    // root first: [Den, Den Workbench, RackMate T2]; absent from older servers
}
export interface NetPort {
    id: number; nodeId: number; name: string; media: string; speedGb: number | null; side: string; position: number;
    moduleComponentId: number | null; moduleLabel: string | null; sourceComponentId: number | null; notes: string | null;
    moduleName: string | null; sourceName: string | null;
    untaggedVlanId?: number | null; taggedVlanIds?: number[];     // its VLANs: access, and trunk; absent from older servers
}
export interface NetLink { id: number; portAId: number; portBId: number; status: string; notes: string | null; speedGb: number | null; bendX?: number | null; bendY?: number | null }
export interface NetZone { id: number; name: string; kind: string; notes: string | null; nodeIds: number[] }
export interface NetCheck { level: string; text: string }
// A VLAN: membership is on ports; gatewayNodeId is where its path starts (pfSense).
export interface NetVlan { id: number; tag: number; name: string; color: string; subnet: string | null; gatewayNodeId: number | null; notes: string | null }
// What laying a VLAN along a path would set (POST vlans/{id}/path): the links and devices on it, each port's change.
export interface VlanPathResult {
    nodeIds: number[]; linkIds: number[]; conflicts: string[]; applied: boolean;
    ports: { portId: number; mode: string; change: string; text: string }[];
}
export interface NetMargin { key: string; growLeft: number; growTop: number; growRight: number; growBottom: number }
// What the page needs to know about a Lab Space to draw its frame: where it sits and, for a rack, its size.
export interface NetSpace { id: number; name: string; kind: string | null; parentSpaceId: number | null; heightU: number | null; widthInches: number | null }
// A version of the page other than Deployed (0): draft = being planned, archived = a replaced Deployed page, read-only.
export interface NetPlan { id: number; name: string; status: string; notes: string | null; archivedAt: string | null }
export interface Graph { planId?: number; readOnly?: boolean; nodes: NetNode[]; ports: NetPort[]; links: NetLink[]; zones: NetZone[]; margins?: NetMargin[]; checks: NetCheck[]; spaces?: NetSpace[]; vlans?: NetVlan[] }
export interface LabMachine { id: number; name: string; os: string | null }
export interface LabComponent { id: number; name: string | null; manufacturer: string | null; model: string | null; type: string; status: string }
export interface LabSpace { id: number; name: string; sortOrder?: number; status?: string; frameColor?: string | null; frameWidth?: number | null; fillColor?: string | null }

export type Side = "left" | "right" | "top" | "bottom";
export const SIDES: readonly Side[] = ["left", "right", "top", "bottom"];
export const isSide = (s: string): s is Side => SIDES.some(x => x === s);
export type Rect = { x: number; y: number; w: number; h: number };
export type Point = { x: number; y: number };

export const GRID = 20;                 // where cards snap
export const LANE_GRID = 10;            // the router's grid: tab centres and every line run sit on it
export const TAB_W = 46, TAB_H = 34, STEP_V = 40, STEP_H = 50, NODE_MIN_W = 160, NODE_MIN_H = 100;
export const FRAME_PAD = 80, FRAME_LABEL = 40, SUB_PAD = 60, SUB_LABEL = 30;
// A card's title is 14px / weight 800 on the page; this is a generous average advance per character, so a
// card sized from it fits its title on one line. The server has no fonts, so both sides use the estimate.
export const TITLE_CHAR_W = 8.6, TITLE_PAD = 48, TITLE_MAX_W = 360;
export const titleWidth = (t: string | null | undefined) => (t ?? "").length * TITLE_CHAR_W;
// A frame's name is drawn centred in its bottom band (15px rooms, 13px racks/desks); a zone's name top-left.
// (room names are uppercase, 15px / 700 with 0.06em spacing - wider than mixed case)
export const LABEL_CHAR_W = 11.5, SUB_LABEL_CHAR_W = 8;
// A rack's outer box in inches: 1.75in per U plus top and bottom panels, rails plus posts across.
export const RACK_U_IN = 1.75, RACK_END_IN = 6, RACK_SIDE_IN = 4;
export const ZONE_PAD = 56, ZONE_BAND = 9, ZONE_RED = "#d32f2f";
export const ZONE_KINDS = [["untrusted", "Untrusted"], ["dmz", "DMZ"]] as const;
export const zoneKindTxt = (k: string) => ZONE_KINDS.find(x => x[0] === k)?.[1] ?? k;
export const MEDIA = [["rj45", "RJ45"], ["sfp", "SFP+"], ["sfp28", "SFP28"], ["qsfp", "QSFP"], ["other", "Other"]] as const;
export const SFP_BLUE = "#4a8fe0", QSFP_PURPLE = "#9c4dcc", MODULE_ORANGE = "#f0892c";
export const speedTxt = (g: number | null | undefined) => (g == null ? "?" : g >= 1 ? `${+g.toFixed(2)}G` : `${Math.round(g * 1000)}M`);
// 100G+ (Spark pair DACs, QSFP), 10G, 2.5G, 1G or less
export const lineColour = (g: number | null | undefined) =>
    (g == null ? "#78909c" : g >= 100 ? QSFP_PURPLE : g >= 10 ? "#1e6fd9" : g >= 2.5 ? "#2e7d32" : "#78909c");
export const carries = (p: NetPort | undefined, vlanId: number) => !!p && (p.untaggedVlanId === vlanId || (p.taggedVlanIds ?? []).includes(vlanId));
// black or white, whichever reads on a user-chosen VLAN colour
export const inkOn = (hex: string) => {
    const n = parseInt(hex.replace("#", ""), 16);
    return Number.isNaN(n) || ((n >> 16) & 255) * 0.299 + ((n >> 8) & 255) * 0.587 + (n & 255) * 0.114 > 150 ? "#000" : "#fff";
};
// What the canvas draws over the map for the picked VLANs (or a path being laid): the colours each link,
// device and port carries. Anything not in it is dimmed.
// dim: grey out what no shown VLAN touches - only while laying a path or with some VLANs hidden, so the everyday view stays readable
export interface VlanHighlight { links: Map<number, string[]>; nodes: Map<number, string[]>; ports: Map<number, string[]>; dim: boolean }
export const mediaTxt = (m: string) => MEDIA.find(x => x[0] === m)?.[1] ?? m;
export const compName = (c: LabComponent) => c.name || [c.manufacturer, c.model].filter(Boolean).join(" ") || `#${c.id}`;

const ceilTo = (v: number, step: number) => Math.ceil(v / step) * step;
const roundTo = (v: number, step: number) => Math.round(v / step) * step;
export const snap = (v: number) => roundTo(v, GRID);

// The editable layout: where each device is and which edge/order each port has. The page keeps a draft of
// this while Edit layout is on; Save sends the difference.
// How far a frame or zone outline is grown past its devices, per edge ("space:8", "zone:3").
export type Grow = { left: number; top: number; right: number; bottom: number };
export const NO_GROW: Grow = { left: 0, top: 0, right: 0, bottom: 0 };
// A dragged run: x pins a line's vertical run, y its horizontal run (one or the other).
export type Bend = { x?: number; y?: number };
export const sameBend = (a: Bend | undefined, b: Bend | undefined) => a?.x === b?.x && a?.y === b?.y;
export interface Layout {
    at: Map<number, Point>;                                        // node id -> card top-left (placed nodes only)
    edge: Map<number, { side: Side; position: number }>;           // port id -> its edge and order
    grow: Map<string, Grow>;                                       // frame/zone key -> grown edges
    bend: Map<number, Bend>;                                       // link id -> where a dragged run is pinned
}
export const layoutOf = (g: Graph): Layout => ({
    at: new Map(g.nodes.filter(n => n.x != null && n.y != null).map(n => [n.id, { x: n.x ?? 0, y: n.y ?? 0 }])),
    edge: new Map(g.ports.map(p => [p.id, { side: isSide(p.side) ? p.side : "bottom", position: p.position }])),
    grow: new Map((g.margins ?? []).map(m => [m.key, { left: m.growLeft, top: m.growTop, right: m.growRight, bottom: m.growBottom }])),
    bend: new Map(g.links.flatMap(l => (l.bendX != null ? [[l.id, { x: l.bendX }] as [number, Bend]] : l.bendY != null ? [[l.id, { y: l.bendY }] as [number, Bend]] : []))),
});
const grown = (r: Rect, g: Grow | undefined): Rect =>
    g ? { x: r.x - g.left, y: r.y - g.top, w: r.w + g.left + g.right, h: r.h + g.top + g.bottom } : r;

// base: the box around its members before any grown edges - what an edge drag measures from.
// depth 0 is a room (or anything placed at the top); sub is depth > 0. label: where the name is drawn.
export interface Frame extends Rect { key: string; growKey: string; base: Rect; spaceId: number; name: string; sub: boolean; depth: number;
    parentKey: string | null; parentSpaceId: number | null; nodeIds: number[]; label: Rect }
export interface Geometry {
    cards: Map<number, Rect>;               // every node, placed or in the tray
    tabs: Map<number, Rect>;                // visible ports only
    frames: Frame[];                        // rooms first, then the racks/desks inside them
    zones: (Rect & { key: string; growKey: string; base: Rect; zone: NetZone; spaceId: number | null; label: Rect })[];
    tray: Rect | null;                      // where devices that are not placed yet wait
    unplaced: Set<number>;
    bounds: Rect;
}

// A node's chain of Lab Spaces, root first. Older servers send only the room and the rack/desk.
export const pathOf = (n: NetNode): number[] => {
    if (n.spacePath && n.spacePath.length) return n.spacePath;
    const top = n.frameSpaceId ?? n.resolvedSpaceId;
    if (top == null) return [];
    return n.subSpaceId != null && n.subSpaceId !== top ? [top, n.subSpaceId] : [top];
};
const deepestOf = (n: NetNode) => { const p = pathOf(n); return p.length ? p[p.length - 1] : null; };

const boxAround = (rs: Rect[], pad: number, label: number): Rect => {
    const x0 = Math.min(...rs.map(r => r.x)) - pad, y0 = Math.min(...rs.map(r => r.y)) - pad;
    return { x: x0, y: y0, w: Math.max(...rs.map(r => r.x + r.w)) + pad - x0, h: Math.max(...rs.map(r => r.y + r.h)) + pad + label - y0 };
};
export const withTabs = (r: Rect): Rect => ({ x: r.x - TAB_W, y: r.y - TAB_H, w: r.w + TAB_W * 2, h: r.h + TAB_H * 2 });

// How tall a rack's frame must be for its width: the real thing's outer proportions.
export const rackAspect = (sp: NetSpace | undefined): number | null => {
    if (!sp || (sp.kind ?? "").toLowerCase() !== "rack" || !sp.heightU) return null;
    return (sp.heightU * RACK_U_IN + RACK_END_IN) / ((sp.widthInches ?? 19) + RACK_SIDE_IN);
};
// Grow a box about its centre to at least w x h.
const atLeast = (r: Rect, w: number, h: number): Rect => {
    const dw = Math.max(0, w - r.w), dh = Math.max(0, h - r.h);
    return dw === 0 && dh === 0 ? r : { x: r.x - Math.floor(dw / 2), y: r.y - Math.floor(dh / 2), w: r.w + dw, h: r.h + dh };
};

// Lay the page out from a Layout: card sizes from the ports shown and the title, tabs centred on their edge,
// zones, frames as the box around their devices, their zones and the frames inside them (deepest first),
// and a tray below everything for devices with no position yet.
export function computeGeometry(g: Graph, lay: Layout, visible: (p: NetPort) => boolean): Geometry {
    const cards = new Map<number, Rect>(), tabs = new Map<number, Rect>();
    const bySide = new Map<number, Record<Side, NetPort[]>>();
    for (const n of g.nodes) bySide.set(n.id, { left: [], right: [], top: [], bottom: [] });
    for (const p of g.ports) {
        if (!visible(p)) continue;
        const e = lay.edge.get(p.id);
        bySide.get(p.nodeId)?.[e?.side ?? "bottom"].push(p);
    }
    const order = (a: NetPort, b: NetPort) => (lay.edge.get(a.id)?.position ?? 0) - (lay.edge.get(b.id)?.position ?? 0) || a.id - b.id;
    bySide.forEach(s => SIDES.forEach(k => s[k].sort(order)));
    const nodeById = new Map(g.nodes.map(n => [n.id, n]));
    const sizeOf = (id: number) => {
        const s = bySide.get(id);
        const across = Math.max(s?.top.length ?? 0, s?.bottom.length ?? 0), down = Math.max(s?.left.length ?? 0, s?.right.length ?? 0);
        const title = Math.min(TITLE_MAX_W, titleWidth(nodeById.get(id)?.displayName) + TITLE_PAD);
        return { w: ceilTo(Math.max(NODE_MIN_W, 40 + across * STEP_H, title), GRID), h: ceilTo(Math.max(NODE_MIN_H, 40 + down * STEP_V), GRID) };
    };

    const placed = g.nodes.filter(n => lay.at.has(n.id));
    const unplaced = new Set(g.nodes.filter(n => !lay.at.has(n.id)).map(n => n.id));
    placed.forEach(n => { const p = lay.at.get(n.id) ?? { x: 0, y: 0 }; cards.set(n.id, { ...p, ...sizeOf(n.id) }); });
    const cardOf = (id: number) => cards.get(id) ?? { x: 0, y: 0, w: 0, h: 0 };

    // zones: one outline per zone per room its devices are in, held by the deepest Space that has all of
    // that room's members in it (a zone on one desk sits inside the desk; one across a rack and the room, the room)
    const zones: Geometry["zones"] = [];
    const commonSpace = (ns: NetNode[]) => {
        const paths = ns.map(pathOf);
        if (!paths.length) return -1;
        let common = paths[0];
        for (const p of paths) {
            let i = 0;
            while (i < common.length && i < p.length && common[i] === p[i]) i++;
            common = common.slice(0, i);
        }
        return common.length ? common[common.length - 1] : -1;
    };
    for (const z of g.zones ?? []) {
        const members = placed.filter(n => z.nodeIds.includes(n.id));
        for (const room of [...new Set(members.map(n => pathOf(n)[0] ?? -1))]) {
            const inRoom = members.filter(n => (pathOf(n)[0] ?? -1) === room);
            const f = commonSpace(inRoom);
            const rs = inRoom.map(n => withTabs(cardOf(n.id)));
            const base = boxAround(rs, ZONE_PAD - TAB_H, 0), growKey = `zone:${z.id}`;
            const r = grown(base, lay.grow.get(growKey));
            const text = `${z.kind} · ${z.name}`;
            zones.push({ key: `z${z.id}f${room}`, growKey, base, zone: z, spaceId: f === -1 ? null : f, ...r,
                label: { x: r.x + 10, y: r.y + ZONE_BAND + 2, w: text.length * 9 + 12, h: 22 } });
        }
    }

    // frames: the tree of Lab Spaces the placed devices sit in, built deepest first
    const spaceById = new Map((g.spaces ?? []).map(s => [s.id, s]));
    const parentOf = new Map<number, number | null>(), nameOf = new Map<number, string>();
    for (const n of placed) {
        const p = pathOf(n);
        p.forEach((sid, i) => { if (!parentOf.has(sid)) parentOf.set(sid, i ? p[i - 1] : null); });
        if (p.length) {
            const top = n.frameSpaceName, own = n.resolvedSpaceName ?? n.subSpaceName;
            if (top) nameOf.set(p[0], top);
            if (own) nameOf.set(p[p.length - 1], own);
        }
    }
    const kids = new Map<number | null, number[]>();
    parentOf.forEach((par, sid) => kids.set(par, [...(kids.get(par) ?? []), sid]));
    kids.forEach(list => list.sort((a, b) => a - b));
    const built = new Map<number, Frame>();
    const subtree = (sid: number): number[] => [...placed.filter(n => deepestOf(n) === sid).map(n => n.id), ...(kids.get(sid) ?? []).flatMap(subtree)];
    const build = (sid: number, depth: number) => {
        const children = kids.get(sid) ?? [];
        children.forEach(c => build(c, depth + 1));
        // racks of the same size side by side in this space are drawn the same size, standing on one floor:
        // the same width, and the same top and bottom (the span of all of them)
        const groups = new Map<string, number[]>();
        children.forEach(c => {
            const sp = spaceById.get(c);
            if (rackAspect(sp) == null || !sp) return;
            const k = `${sp.heightU}x${sp.widthInches ?? 19}`;
            groups.set(k, [...(groups.get(k) ?? []), c]);
        });
        groups.forEach(ids => {
            if (ids.length < 2) return;
            const bases = ids.map(i => built.get(i)?.base).filter((b): b is Rect => !!b);
            const w = Math.max(...bases.map(b => b.w)), h = Math.max(...bases.map(b => b.h));
            const sized = bases.map(b => atLeast(b, w, h));
            const top = Math.min(...sized.map(b => b.y)), bottom = Math.max(...sized.map(b => b.y + b.h));
            ids.forEach((i, k) => {
                const f = built.get(i);
                if (!f) return;
                built.set(i, finish({ ...f, base: { x: sized[k].x, y: top, w: sized[k].w, h: bottom - top } }));
            });
        });
        const direct = placed.filter(n => deepestOf(n) === sid).map(n => withTabs(cardOf(n.id)));
        const inner = [...direct, ...children.map(c => built.get(c)).filter((f): f is Frame => !!f),
            ...zones.filter(z => z.spaceId === sid)];
        const sub = depth > 0;
        let base = boxAround(inner, (sub ? SUB_PAD : FRAME_PAD) - TAB_H, sub ? SUB_LABEL : FRAME_LABEL);
        const aspect = rackAspect(spaceById.get(sid));
        if (aspect != null) base = atLeast(base, base.w, Math.ceil(base.w * aspect));
        const growKey = `space:${sid}`;
        built.set(sid, finish({ key: sub ? `s${sid}` : `f${sid}`, growKey, base, x: 0, y: 0, w: 0, h: 0, spaceId: sid,
            name: spaceById.get(sid)?.name ?? nameOf.get(sid) ?? `Space #${sid}`, sub, depth,
            parentKey: null, parentSpaceId: parentOf.get(sid) ?? null, nodeIds: subtree(sid), label: { x: 0, y: 0, w: 0, h: 0 } }));
    };
    // the drawn box (base plus grown edges) and where its name sits
    const finish = (f: Frame): Frame => {
        const r = grown(f.base, lay.grow.get(f.growKey));
        const lw = f.name.length * (f.sub ? SUB_LABEL_CHAR_W : LABEL_CHAR_W) + 16, lh = f.sub ? 20 : 22;
        return { ...f, ...r, label: { x: r.x + (r.w - lw) / 2, y: r.y + r.h - (f.sub ? 6 : 10) - lh, w: lw, h: lh } };
    };
    (kids.get(null) ?? []).forEach(r => build(r, 0));
    // parents first, so a room is drawn under its racks
    const frames: Frame[] = [];
    const emit = (sid: number) => {
        const f = built.get(sid);
        if (!f) return;
        const par = f.parentSpaceId != null ? built.get(f.parentSpaceId) : undefined;
        frames.push({ ...f, parentKey: par?.key ?? null });
        (kids.get(sid) ?? []).forEach(emit);
    };
    (kids.get(null) ?? []).forEach(emit);

    // the tray: one row under everything placed
    const all = [...cards.values(), ...frames];
    const bottom = all.length ? Math.max(...all.map(r => r.y + r.h)) : 0;
    let tray: Rect | null = null;
    if (unplaced.size) {
        const y = snap(bottom + 120) + 40;
        let x = all.length ? snap(Math.min(...all.map(r => r.x))) + 40 : 80;
        const x0 = x;
        g.nodes.filter(n => unplaced.has(n.id)).forEach(n => { const s = sizeOf(n.id); cards.set(n.id, { x, y, ...s }); x += s.w + 100; });
        const hMax = Math.max(...g.nodes.filter(n => unplaced.has(n.id)).map(n => sizeOf(n.id).h));
        tray = { x: x0 - 60, y: y - 60, w: x - 100 - x0 + 120, h: hMax + 120 };
    }

    // tabs, centred along their edge with their centres on the router's grid
    for (const n of g.nodes) {
        const r = cards.get(n.id), s = bySide.get(n.id);
        if (!r || !s) continue;
        for (const side of SIDES) {
            const ps = s[side], horiz = side === "top" || side === "bottom";
            const step = horiz ? STEP_H : STEP_V, span = horiz ? r.w : r.h;
            const first = roundTo((span - (ps.length - 1) * step) / 2, LANE_GRID);
            ps.forEach((p, i) => {
                const c = first + i * step;
                tabs.set(p.id, side === "left" ? { x: r.x - TAB_W, y: r.y + c - TAB_H / 2, w: TAB_W, h: TAB_H }
                    : side === "right" ? { x: r.x + r.w, y: r.y + c - TAB_H / 2, w: TAB_W, h: TAB_H }
                    : side === "top" ? { x: r.x + c - TAB_W / 2, y: r.y - TAB_H, w: TAB_W, h: TAB_H }
                    : { x: r.x + c - TAB_W / 2, y: r.y + r.h, w: TAB_W, h: TAB_H });
            });
        }
    }

    const everything = [...cards.values(), ...frames, ...zones, ...(tray ? [tray] : [])].map(r => withTabs(r));
    const bounds = everything.length ? boxAround(everything, 80, 0) : { x: 0, y: 0, w: 1200, h: 600 };
    return { cards, tabs, frames, zones, tray, unplaced, bounds };
}

// Every line leaves its tab straight out, from the tab's outer edge.
export function anchorOf(t: Rect, side: Side): Point {
    if (side === "left") return { x: t.x, y: t.y + t.h / 2 };
    if (side === "right") return { x: t.x + t.w, y: t.y + t.h / 2 };
    if (side === "top") return { x: t.x + t.w / 2, y: t.y };
    return { x: t.x + t.w / 2, y: t.y + t.h };
}

// The router's input for every link whose two ends are drawn: anchor, side and card at each end.
export function routeRequests(g: Graph, lay: Layout, geo: Geometry) {
    const portById = new Map(g.ports.map(p => [p.id, p]));
    const sideOf = (p: NetPort): Side => lay.edge.get(p.id)?.side ?? (isSide(p.side) ? p.side : "bottom");
    const endOf = (p: NetPort | undefined) => {
        const t = p && geo.tabs.get(p.id), card = p && geo.cards.get(p.nodeId);
        return p && t && card ? { anchor: anchorOf(t, sideOf(p)), side: sideOf(p), card } : null;
    };
    return g.links.flatMap(l => {
        const a = endOf(portById.get(l.portAId)), b = endOf(portById.get(l.portBId));
        const bend = lay.bend.get(l.id);
        return a && b ? [{ id: l.id, a, b, bend }] : [];
    });
}
// What a line must not cross (besides cards): frame and zone names. What it should not run along: frame edges.
export const routeObstacles = (geo: Geometry) => ({
    labels: [...geo.frames.map(f => f.label), ...geo.zones.map(z => z.label)],
    cards: [...geo.cards.values()],
    edges: geo.frames.map(f => ({ x: f.x, y: f.y, w: f.w, h: f.h })),
});

// A set of layout changes, in the shape PUT /api/lab/network/layout takes; applied on top of a Layout.
export interface LayoutPatch {
    nodes?: { id: number; x: number; y: number }[];
    ports?: { id: number; side: string; position: number }[];
    margins?: { key: string; growLeft: number; growTop: number; growRight: number; growBottom: number }[];
    links?: { id: number; bendX: number | null; bendY?: number | null }[];
}
export function applyPatch(lay: Layout, patch?: LayoutPatch): Layout {
    if (!patch) return lay;
    const at = new Map(lay.at), edge = new Map(lay.edge), grow = new Map(lay.grow), bend = new Map(lay.bend);
    patch.nodes?.forEach(n => at.set(n.id, { x: n.x, y: n.y }));
    patch.ports?.forEach(p => { if (isSide(p.side)) edge.set(p.id, { side: p.side, position: p.position }); });
    patch.margins?.forEach(m => grow.set(m.key, { left: m.growLeft, top: m.growTop, right: m.growRight, bottom: m.growBottom }));
    patch.links?.forEach(l => {
        if (l.bendX != null) bend.set(l.id, { x: l.bendX });
        else if (l.bendY != null) bend.set(l.id, { y: l.bendY });
        else bend.delete(l.id);
    });
    return { at, edge, grow, bend };
}

