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

import { arrange } from "./Lab_Network_Arrange";
import { evaluate, Problem } from "./Lab_Network_Check";
import { applyPatch, Graph, layoutOf, LayoutPatch, Point, Rect } from "./Lab_Network_Model";

// The Network page's layout, computed without a browser: the server pipes a request through Node into
// run() (Lab_Network_Engine_Cli) and MCP gets the same frames, cards, lines and problems the page shows.
// A request may carry layout changes to try (a dry run): they are applied on top of the stored layout.

// op "check" (default): problems, and geometry when asked. op "arrange": a tidied layout as a patch on top of
// the request's, with the problems before and after.
export interface EngineRequest { graph: Graph; op?: "check" | "arrange"; patch?: LayoutPatch; showFree?: boolean; geometry?: boolean; budget?: number }
export interface EngineResult {
    problems: Problem[];
    bounds: Rect;
    frames?: { spaceId: number; name: string; depth: number; parentSpaceId: number | null; x: number; y: number; w: number; h: number; base: Rect }[];
    cards?: { id: number; name: string; x: number; y: number; w: number; h: number }[];
    zones?: { id: number; name: string; spaceId: number | null; x: number; y: number; w: number; h: number }[];
    routes?: { id: number; points: Point[] }[];
    arrange?: { patch: LayoutPatch; before: Problem[]; steps: string[] };
}

export function run(req: EngineRequest): EngineResult {
    const lay = applyPatch(layoutOf(req.graph), req.patch);
    let arranged: EngineResult["arrange"], done: ReturnType<typeof evaluate> | undefined;
    if (req.op === "arrange") {
        const a = arrange(req.graph, lay, req.showFree ?? false, req.budget ?? 400);
        // the patch to save is the request's own changes plus what arrange did
        arranged = { patch: mergePatch(req.patch, a.patch), before: a.before, steps: a.steps };
        done = a.final;
    }
    const { geo, routes, problems } = done ?? evaluate(req.graph, lay, req.showFree ?? false);
    const res: EngineResult = { problems, bounds: geo.bounds, arrange: arranged };
    if (req.geometry) {
        const name = new Map(req.graph.nodes.map(n => [n.id, n.displayName ?? `#${n.id}`]));
        res.frames = geo.frames.map(f => ({ spaceId: f.spaceId, name: f.name, depth: f.depth, parentSpaceId: f.parentSpaceId, x: f.x, y: f.y, w: f.w, h: f.h, base: f.base }));
        res.cards = [...geo.cards.entries()].filter(([id]) => !geo.unplaced.has(id)).map(([id, r]) => ({ id, name: name.get(id) ?? `#${id}`, ...r }));
        res.zones = geo.zones.map(z => ({ id: z.zone.id, name: z.zone.name, spaceId: z.spaceId, x: z.x, y: z.y, w: z.w, h: z.h }));
        res.routes = [...routes.entries()].map(([id, points]) => ({ id, points }));
    }
    return res;
}

const mergePatch = (a: LayoutPatch | undefined, b: LayoutPatch): LayoutPatch => {
    const byId = <T extends { id: number }>(x: T[] = [], y: T[] = []) => [...new Map([...x, ...y].map(i => [i.id, i])).values()];
    const byKey = <T extends { key: string }>(x: T[] = [], y: T[] = []) => [...new Map([...x, ...y].map(i => [i.key, i])).values()];
    return { nodes: byId(a?.nodes, b.nodes), ports: byId(a?.ports, b.ports), margins: byKey(a?.margins, b.margins), links: byId(a?.links, b.links) };
};
