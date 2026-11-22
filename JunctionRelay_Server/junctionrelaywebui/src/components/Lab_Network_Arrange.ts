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

import { evaluate, Problem } from "./Lab_Network_Check";
import { GRID, Graph, isSide, Layout, LayoutPatch, NetPort, sameBend, Side } from "./Lab_Network_Model";

// Tidy the Network page's layout: a greedy search that only keeps a change when the checker scores the
// whole map better. It never invents a layout from nothing - devices stay roughly where the user put
// them. In order:
//   1. a rack frame's hand-grown edges go when they make same-size racks differ (the model sizes racks);
//   2. each linked port turns to the side facing the device at its other end, and the ports on an edge are
//      ordered like the devices they lead to, so a card's own lines do not cross;
//   3. a card that overlaps another, or sits over a frame it is not in, moves the shortest way clear;
//   4. lines that cross, run over text or hug a frame edge: try swapping the two ports, then nudging a card.
// The result is a patch (what changed) - the server saves it only when asked (lab_network_arrange apply=true).

const WEIGHT: Record<Problem["kind"], number> = {
    "overlap": 100, "foreign-frame": 60, "frame-overlap": 80, "zone-outside": 20, "unrouted": 50,
    "over-text": 25, "hugs-edge": 8, "crossing": 10, "racks-unequal": 30, "long-title": 0,
};
const score = (ps: Problem[]) => ps.reduce((s, p) => s + WEIGHT[p.kind], 0);
const FACING_SIDES: Side[] = ["left", "right", "top", "bottom"];

export interface ArrangeResult { patch: LayoutPatch; before: Problem[]; after: Problem[]; steps: string[]; final: ReturnType<typeof evaluate> }

export function arrange(graph: Graph, start: Layout, showFree = false, budget = 400): ArrangeResult {
    let lay = start, evals = 0;
    const ev = (l: Layout) => { evals++; return evaluate(graph, l, showFree); };
    const first = ev(lay);
    let current = first, best = first.problems, bestScore = score(best);
    const steps: string[] = [];
    const nodeName = new Map(graph.nodes.map(n => [n.id, n.displayName ?? `#${n.id}`]));
    const portById = new Map(graph.ports.map(p => [p.id, p]));
    const tryLay = (cand: Layout, why: string) => {
        if (evals >= budget) return false;
        const r = ev(cand), s = score(r.problems);
        if (s < bestScore) { lay = cand; current = r; best = r.problems; bestScore = s; steps.push(why); return true; }
        return false;
    };

    // 1. hand-grown rack edges that make same-size racks differ
    for (const p of best.filter(x => x.kind === "racks-unequal")) {
        const grow = new Map(lay.grow);
        (p.spaceIds ?? []).forEach(id => grow.delete(`space:${id}`));
        tryLay({ ...lay, grow }, `cleared the grown edges of ${p.text.split(" (")[0]} and its twin`);
    }

    // 2. ports face the device at the other end, ordered like those devices
    let geo = current.geo;
    const linkOf = new Map<number, number>();
    graph.links.forEach(l => { linkOf.set(l.portAId, l.portBId); linkOf.set(l.portBId, l.portAId); });
    const centre = (id: number) => { const r = geo.cards.get(id); return r ? { x: r.x + r.w / 2, y: r.y + r.h / 2 } : null; };
    for (const n of graph.nodes) {
        const mine = graph.ports.filter(p => p.nodeId === n.id && linkOf.has(p.id));
        if (!mine.length || geo.unplaced.has(n.id)) continue;
        const c = centre(n.id);
        if (!c) continue;
        const cur = lay, edge = new Map(cur.edge);
        const peerAt = (p: NetPort) => { const q = portById.get(linkOf.get(p.id) ?? -1); return q ? centre(q.nodeId) : null; };
        const facing = (p: NetPort): Side => {
            const t = peerAt(p);
            if (!t) return cur.edge.get(p.id)?.side ?? "bottom";
            const dx = t.x - c.x, dy = t.y - c.y;
            return Math.abs(dx) > Math.abs(dy) ? (dx < 0 ? "left" : "right") : (dy < 0 ? "top" : "bottom");
        };
        for (const side of FACING_SIDES) {
            const onSide = mine.filter(p => facing(p) === side)
                .sort((a, b) => { const ta = peerAt(a), tb = peerAt(b); return !ta || !tb ? 0 : side === "top" || side === "bottom" ? ta.x - tb.x : ta.y - tb.y; });
            // free ports keep their place after the linked ones
            const free = graph.ports.filter(p => p.nodeId === n.id && !linkOf.has(p.id) && (cur.edge.get(p.id)?.side ?? p.side) === side);
            [...onSide, ...free].forEach((p, i) => edge.set(p.id, { side, position: i + 1 }));
        }
        tryLay({ ...cur, edge }, `turned ${nodeName.get(n.id)}'s ports to face their links`);
        geo = current.geo;
    }

    // 3. cards on top of each other or over a frame they are not in: shortest move clear
    const offsets: { dx: number; dy: number }[] = [];
    for (let d = GRID * 2; d <= GRID * 40; d += GRID * 2) offsets.push({ dx: 0, dy: d }, { dx: d, dy: 0 }, { dx: -d, dy: 0 }, { dx: 0, dy: -d });
    const moveFix = (kinds: Problem["kind"][]) => {
        for (const p of best.filter(x => kinds.includes(x.kind))) {
            const ids = p.nodeIds ?? [];
            const id = ids[ids.length - 1];
            const at = id != null ? lay.at.get(id) : undefined;
            if (!at) continue;
            for (const o of offsets) {
                const next = new Map(lay.at);
                next.set(id, { x: at.x + o.dx, y: at.y + o.dy });
                if (tryLay({ ...lay, at: next }, `moved ${nodeName.get(id)} by ${o.dx},${o.dy}`)) break;
                if (evals >= budget) return;
            }
        }
    };
    moveFix(["overlap", "foreign-frame"]);

    // 4. crossings: swap the two ports; lines over text or along an edge: nudge one end
    for (const p of best.filter(x => x.kind === "crossing")) {
        const [a, b] = p.portIds ?? [];
        const ea = lay.edge.get(a), eb = lay.edge.get(b);
        if (!ea || !eb) continue;
        const edge = new Map(lay.edge);
        edge.set(a, { ...ea, position: eb.position }); edge.set(b, { ...eb, position: ea.position });
        tryLay({ ...lay, edge }, `swapped ${nodeName.get(portById.get(a)?.nodeId ?? -1)}'s ${portById.get(a)?.name} and ${portById.get(b)?.name}`);
    }
    for (const p of best.filter(x => x.kind === "over-text" || x.kind === "hugs-edge")) {
        const l = graph.links.find(x => x.id === (p.linkIds ?? [])[0]);
        if (!l) continue;
        for (const pid of [l.portBId, l.portAId]) {
            const id = portById.get(pid)?.nodeId, at = id != null ? lay.at.get(id) : undefined;
            if (id == null || !at) continue;
            let moved = false;
            for (const o of offsets.slice(0, 24)) {
                const next = new Map(lay.at);
                next.set(id, { x: at.x + o.dx, y: at.y + o.dy });
                if (tryLay({ ...lay, at: next }, `moved ${nodeName.get(id)} by ${o.dx},${o.dy} to clear a line`)) { moved = true; break; }
            }
            if (moved || evals >= budget) break;
        }
    }

    return { patch: diff(start, lay), before: first.problems, after: best, steps, final: current };
}

// What changed between two layouts, in the shape PUT /api/lab/network/layout takes.
export function diff(a: Layout, b: Layout): LayoutPatch {
    const nodes: NonNullable<LayoutPatch["nodes"]> = [], ports: NonNullable<LayoutPatch["ports"]> = [], margins: NonNullable<LayoutPatch["margins"]> = [];
    b.at.forEach((p, id) => { const o = a.at.get(id); if (!o || o.x !== p.x || o.y !== p.y) nodes.push({ id, x: p.x, y: p.y }); });
    b.edge.forEach((e, id) => { const o = a.edge.get(id); if (!o || o.side !== e.side || o.position !== e.position) ports.push({ id, side: e.side, position: e.position }); });
    const keys = new Set([...a.grow.keys(), ...b.grow.keys()]);
    keys.forEach(k => {
        const o = a.grow.get(k), n = b.grow.get(k) ?? { left: 0, top: 0, right: 0, bottom: 0 };
        if (!o || o.left !== n.left || o.top !== n.top || o.right !== n.right || o.bottom !== n.bottom)
            margins.push({ key: k, growLeft: n.left, growTop: n.top, growRight: n.right, growBottom: n.bottom });
    });
    const links: NonNullable<LayoutPatch["links"]> = [];
    new Set([...a.bend.keys(), ...b.bend.keys()]).forEach(id => { const o = a.bend.get(id), n = b.bend.get(id); if (!sameBend(o, n)) links.push({ id, bendX: n?.x ?? null, bendY: n?.y ?? null }); });
    return { nodes, ports: ports.filter(p => isSide(p.side)), margins, links };
}
