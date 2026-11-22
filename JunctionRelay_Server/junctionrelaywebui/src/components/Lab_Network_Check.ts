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

import { computeGeometry, Geometry, Graph, isSide, Layout, NetPort, pathOf, Point, Rect, routeObstacles, routeRequests, Side, titleWidth, withTabs } from "./Lab_Network_Model";
import { routeLinks } from "./Lab_Network_Router";

// The Network page's layout checks: what makes the map hard to read, found from the same geometry and
// routes the page draws. No DOM - the server runs this under Node for MCP (lab_network_check).

export interface Problem {
    kind: "overlap" | "foreign-frame" | "frame-overlap" | "zone-outside" | "over-text" | "hugs-edge" | "crossing" | "racks-unequal" | "long-title" | "unrouted";
    text: string;
    nodeIds?: number[]; linkIds?: number[]; portIds?: number[]; spaceIds?: number[];
    fix?: string;                    // what would clear it, in the words of the MCP tools
}

const hit = (a: Rect, b: Rect, slack = 0) =>
    a.x + slack < b.x + b.w && b.x + slack < a.x + a.w && a.y + slack < b.y + b.h && b.y + slack < a.y + a.h;
const contains = (outer: Rect, inner: Rect) =>
    inner.x >= outer.x - 0.5 && inner.y >= outer.y - 0.5 && inner.x + inner.w <= outer.x + outer.w + 0.5 && inner.y + inner.h <= outer.y + outer.h + 0.5;
type Seg = { a: Point; b: Point };
const segsOf = (pts: Point[]): Seg[] => pts.slice(1).map((b, i) => ({ a: pts[i], b }));
// an axis-aligned segment through a rect's inside (shrunk by slack, so touching an edge does not count)
const segHits = (s: Seg, r: Rect, slack = 2) => {
    const x0 = Math.min(s.a.x, s.b.x), x1 = Math.max(s.a.x, s.b.x), y0 = Math.min(s.a.y, s.b.y), y1 = Math.max(s.a.y, s.b.y);
    return x1 > r.x + slack && x0 < r.x + r.w - slack && y1 > r.y + slack && y0 < r.y + r.h - slack;
};
// two axis-aligned segments crossing at right angles, away from their ends
const segsCross = (p: Seg, q: Seg) => {
    const ph = p.a.y === p.b.y, qh = q.a.y === q.b.y;
    if (ph === qh) return false;
    const [h, v] = ph ? [p, q] : [q, p];
    const hx0 = Math.min(h.a.x, h.b.x), hx1 = Math.max(h.a.x, h.b.x), vy0 = Math.min(v.a.y, v.b.y), vy1 = Math.max(v.a.y, v.b.y);
    return v.a.x > hx0 && v.a.x < hx1 && h.a.y > vy0 && h.a.y < vy1;
};
export const crosses = (a: Point[], b: Point[]) => segsOf(a).some(p => segsOf(b).some(q => segsCross(p, q)));

const HUG = 20, HUG_RUN = 60;        // a run closer than HUG to a frame edge, alongside it for HUG_RUN or more
const AIR = 20;                      // the gap a device keeps from a frame it is not in

export function checkLayout(g: Graph, lay: Layout, geo: Geometry, routes: Map<number, Point[]>, failed: Set<number> = new Set()): Problem[] {
    const out: Problem[] = [];
    const nodeName = new Map(g.nodes.map(n => [n.id, n.displayName ?? `#${n.id}`]));
    const portById = new Map(g.ports.map(p => [p.id, p]));
    const placedIds = [...geo.cards.keys()].filter(id => !geo.unplaced.has(id));
    const frameOfSpace = new Map(geo.frames.map(f => [f.spaceId, f]));
    const pathOfNode = new Map(g.nodes.map(n => [n.id, new Set(pathOf(n))]));
    const linkName = (id: number) => {
        const l = g.links.find(x => x.id === id), a = l && portById.get(l.portAId), b = l && portById.get(l.portBId);
        return a && b ? `${nodeName.get(a.nodeId)} ${a.name} - ${nodeName.get(b.nodeId)} ${b.name}` : `link #${id}`;
    };

    // cards (with their tabs) on top of each other
    for (let i = 0; i < placedIds.length; i++) for (let j = i + 1; j < placedIds.length; j++) {
        const a = placedIds[i], b = placedIds[j];
        const ra = geo.cards.get(a), rb = geo.cards.get(b);
        if (ra && rb && hit(withTabs(ra), withTabs(rb)))
            out.push({ kind: "overlap", text: `${nodeName.get(a)} and ${nodeName.get(b)} overlap.`, nodeIds: [a, b], fix: "move one with lab_set_network_node x/y" });
    }
    // a card (with its tabs, and a little air) over a frame it is not in - or wedged against one
    for (const id of placedIds) {
        const c = geo.cards.get(id), mine = pathOfNode.get(id) ?? new Set<number>();
        if (!c) continue;
        const t = withTabs(c), r = { x: t.x - AIR, y: t.y - AIR, w: t.w + AIR * 2, h: t.h + AIR * 2 };
        for (const f of geo.frames) if (!mine.has(f.spaceId) && hit(r, f))
            out.push({ kind: "foreign-frame", text: `${nodeName.get(id)} sits over ${f.name}, which it is not in.`, nodeIds: [id], spaceIds: [f.spaceId],
                fix: "move the device, or move it into that space with lab_set_network_node space=" });
    }
    // frames side by side in the same parent on top of each other
    for (let i = 0; i < geo.frames.length; i++) for (let j = i + 1; j < geo.frames.length; j++) {
        const a = geo.frames[i], b = geo.frames[j];
        if (a.parentKey === b.parentKey && hit(a, b))
            out.push({ kind: "frame-overlap", text: `${a.name} and ${b.name} overlap.`, spaceIds: [a.spaceId, b.spaceId], fix: "move a frame's devices apart" });
    }
    // a zone outline poking out of the frame its devices are in
    for (const z of geo.zones) {
        const f = z.spaceId != null ? frameOfSpace.get(z.spaceId) : undefined;
        if (f && !contains(f, z))
            out.push({ kind: "zone-outside", text: `The ${z.zone.name} outline pokes out of ${f.name}.`, spaceIds: [f.spaceId],
                fix: `lab_set_frame space="${f.name}" to grow it, or shrink zone:${z.zone.id}` });
    }
    // lines through cards, port tabs or names; lines running along a frame edge
    const labels = [...geo.frames.map(f => ({ r: f.label, what: `the ${f.name} label` })), ...geo.zones.map(z => ({ r: z.label, what: `the ${z.zone.name} label` }))];
    for (const l of g.links) {
        const pts = routes.get(l.id);
        if (!pts) continue;
        if (failed.has(l.id)) { out.push({ kind: "unrouted", text: `No clear path for ${linkName(l.id)}; it is drawn as a plain L.`, linkIds: [l.id], fix: "move the devices apart" }); continue; }
        const pa = portById.get(l.portAId), pb = portById.get(l.portBId);
        const ends = new Set([pa?.nodeId, pb?.nodeId]);
        const segs = segsOf(pts);
        const over = new Set<string>();
        for (const s of segs) {
            for (const id of placedIds) { const r = geo.cards.get(id); if (r && !ends.has(id) && segHits(s, r)) over.add(nodeName.get(id) ?? `#${id}`); }
            for (const [pid, t] of geo.tabs) if (pid !== l.portAId && pid !== l.portBId && segHits(s, t)) {
                const p = portById.get(pid);
                if (p && !ends.has(p.nodeId)) over.add(`${nodeName.get(p.nodeId)} ${p.name}`);
            }
            for (const lb of labels) if (segHits(s, lb.r)) over.add(lb.what);
        }
        if (over.size) out.push({ kind: "over-text", text: `${linkName(l.id)} runs over ${[...over].join(", ")}.`, linkIds: [l.id], fix: "move the devices or flip a port's side" });
        for (const f of geo.frames) {
            const lines: { horiz: boolean; at: number; from: number; to: number }[] = [
                { horiz: true, at: f.y, from: f.x, to: f.x + f.w }, { horiz: true, at: f.y + f.h, from: f.x, to: f.x + f.w },
                { horiz: false, at: f.x, from: f.y, to: f.y + f.h }, { horiz: false, at: f.x + f.w, from: f.y, to: f.y + f.h }];
            const hugs = segs.some(s => lines.some(e => {
                const sh = s.a.y === s.b.y;
                if (sh !== e.horiz) return false;
                const off = Math.abs((sh ? s.a.y : s.a.x) - e.at);
                const s0 = Math.min(sh ? s.a.x : s.a.y, sh ? s.b.x : s.b.y), s1 = Math.max(sh ? s.a.x : s.a.y, sh ? s.b.x : s.b.y);
                return off < HUG && Math.min(s1, e.to) - Math.max(s0, e.from) >= HUG_RUN;
            }));
            if (hugs) out.push({ kind: "hugs-edge", text: `${linkName(l.id)} runs along the edge of ${f.name}.`, linkIds: [l.id], spaceIds: [f.spaceId],
                fix: "move the devices so the line has room, or flip a port's side" });
        }
    }
    // two links from the same card edge that cross: swapping the two ports' order clears it
    const sideOf = (pid: number): Side => lay.edge.get(pid)?.side ?? (() => { const s = portById.get(pid)?.side ?? "bottom"; return isSide(s) ? s : "bottom"; })();
    const linkOfPort = new Map<number, number>();
    g.links.forEach(l => { linkOfPort.set(l.portAId, l.id); linkOfPort.set(l.portBId, l.id); });
    for (const n of g.nodes) {
        const mine = g.ports.filter(p => p.nodeId === n.id && linkOfPort.has(p.id) && geo.tabs.has(p.id));
        for (let i = 0; i < mine.length; i++) for (let j = i + 1; j < mine.length; j++) {
            const p = mine[i], q = mine[j];
            if (sideOf(p.id) !== sideOf(q.id)) continue;
            const rp = routes.get(linkOfPort.get(p.id) ?? -1), rq = routes.get(linkOfPort.get(q.id) ?? -1);
            if (rp && rq && crosses(rp, rq))
                out.push({ kind: "crossing", text: `${n.displayName}'s ${p.name} and ${q.name} lines cross.`, nodeIds: [n.id], portIds: [p.id, q.id],
                    fix: `lab_set_network_port id=${p.id} swapWith=${q.id}` });
        }
    }
    // racks of the same size in the same room drawn at different sizes
    const spaceById = new Map((g.spaces ?? []).map(s => [s.id, s]));
    const racks = geo.frames.filter(f => (spaceById.get(f.spaceId)?.kind ?? "").toLowerCase() === "rack" && spaceById.get(f.spaceId)?.heightU);
    for (let i = 0; i < racks.length; i++) for (let j = i + 1; j < racks.length; j++) {
        const a = racks[i], b = racks[j], sa = spaceById.get(a.spaceId), sb = spaceById.get(b.spaceId);
        if (a.parentKey !== b.parentKey || !sa || !sb || sa.heightU !== sb.heightU || (sa.widthInches ?? 19) !== (sb.widthInches ?? 19)) continue;
        if (Math.abs(a.w - b.w) > 1 || Math.abs(a.h - b.h) > 1)
            out.push({ kind: "racks-unequal", text: `${a.name} (${Math.round(a.w)}x${Math.round(a.h)}) and ${b.name} (${Math.round(b.w)}x${Math.round(b.h)}) are the same rack size but drawn differently.`,
                spaceIds: [a.spaceId, b.spaceId], fix: `lab_set_frame space="${a.name}" reset=true and space="${b.name}" reset=true` });
    }
    // a title too long for its card wraps
    for (const id of placedIds) {
        const n = g.nodes.find(x => x.id === id), r = geo.cards.get(id);
        if (n && r && titleWidth(n.displayName) > r.w - 24)
            out.push({ kind: "long-title", text: `${n.displayName}'s title wraps on its card.`, nodeIds: [id], fix: `lab_set_network_node id=${id} label="<shorter name>"` });
    }
    return out;
}

// Geometry, routes and problems for a graph and layout - what the page would draw.
export function evaluate(graph: Graph, lay: Layout, showFree = false) {
    const linked = new Set(graph.links.flatMap(l => [l.portAId, l.portBId]));
    const visible = (p: NetPort) => showFree || linked.has(p.id);
    const geo = computeGeometry(graph, lay, visible);
    const failed = new Set<number>();
    const routes = routeLinks(routeRequests(graph, lay, geo), geo.bounds, routeObstacles(geo), failed);
    const problems = checkLayout(graph, lay, geo, routes, failed);
    return { geo, routes, failed, problems };
}

