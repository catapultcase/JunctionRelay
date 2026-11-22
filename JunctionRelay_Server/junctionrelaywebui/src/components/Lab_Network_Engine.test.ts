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

import { arrange, diff } from "./Lab_Network_Arrange";
import { evaluate } from "./Lab_Network_Check";
import { run } from "./Lab_Network_Engine";
import { applyPatch, Graph, layoutOf, NetNode, NetPort } from "./Lab_Network_Model";
import sample from "./__fixtures__/lab-network-synthetic.json";

// A made-up 24-device map (rooms, desks, nested and twin racks, zones, frame edges grown by hand) and
// small made-up maps for one rule each. Run: npm test -- Lab_Network_Engine

const sampleGraph = sample as unknown as Graph;
const node = (id: number, name: string, x: number, y: number, path: number[]): NetNode => ({
    id, machineId: id, componentId: null, label: null, portsSpec: null, status: "live", spaceId: path[path.length - 1] ?? null, x, y, notes: null,
    displayName: name, refLine: "machine", resolvedSpaceId: path[path.length - 1] ?? null, resolvedSpaceName: null, placementNote: null, missing: false,
    frameSpaceId: path[0] ?? null, frameSpaceName: null, subSpaceId: path.length > 1 ? path[path.length - 1] : null, subSpaceName: null, spacePath: path,
});
const port = (id: number, nodeId: number, side: string): NetPort => ({
    id, nodeId, name: `P${id}`, media: "rj45", speedGb: 1, side, position: 1, moduleComponentId: null, moduleLabel: null,
    sourceComponentId: null, notes: null, moduleName: null, sourceName: null,
});
const link = (id: number, a: number, b: number) => ({ id, portAId: a, portBId: b, status: "live", notes: null, speedGb: 1 });
const space = (id: number, name: string, kind: string, parentSpaceId: number | null, heightU: number | null = null, widthInches: number | null = null) =>
    ({ id, name, kind, parentSpaceId, heightU, widthInches });

describe("Network layout engine", () => {
    test("the sample map's hand-grown rack edges make its twin racks differ, and the checker says so", () => {
        const { problems } = evaluate(sampleGraph, layoutOf(sampleGraph));
        expect(problems.some(p => p.kind === "racks-unequal")).toBe(true);
    });

    test("arrange clears every problem on the sample map, and its patch reproduces the result", () => {
        const start = layoutOf(sampleGraph);
        const a = arrange(sampleGraph, start);
        expect(a.before.length).toBeGreaterThan(0);
        expect(a.after).toEqual([]);
        expect(evaluate(sampleGraph, applyPatch(start, a.patch)).problems).toEqual([]);
        expect(run({ graph: sampleGraph, op: "arrange" }).problems).toEqual([]);
    });

    test("frames nest to any depth: a rack on a desk in a room is drawn inside the desk", () => {
        const { geo } = evaluate(sampleGraph, layoutOf(sampleGraph));
        const f = (name: string) => geo.frames.find(x => x.name === name);
        const lab = f("Lab"), bench = f("Lab Bench"), t2 = f("Bench Rack");
        expect(lab && bench && t2).toBeTruthy();
        const inside = (o: { x: number; y: number; w: number; h: number }, i: { x: number; y: number; w: number; h: number }) =>
            i.x >= o.x && i.y >= o.y && i.x + i.w <= o.x + o.w && i.y + i.h <= o.y + o.h;
        expect(inside(bench!, t2!)).toBe(true);
        expect(inside(lab!, bench!)).toBe(true);
        expect(t2!.depth).toBe(2);
    });

    test("twin racks are drawn the same size, standing on one floor, at least as tall as the real thing", () => {
        const g: Graph = {
            nodes: [node(1, "A", 0, 0, [1, 2]), node(2, "B", 600, 300, [1, 3]), node(3, "C", 600, 600, [1, 3])],
            ports: [], links: [], zones: [], checks: [],
            spaces: [space(1, "Room", "Room", null), space(2, "Left", "Rack", 1, 42, 19), space(3, "Right", "Rack", 1, 42, 19)],
        };
        const { geo, problems } = evaluate(g, layoutOf(g));
        const l = geo.frames.find(f => f.name === "Left")!, r = geo.frames.find(f => f.name === "Right")!;
        expect([l.w, l.h, l.y]).toEqual([r.w, r.h, r.y]);
        expect(l.h / l.w).toBeGreaterThanOrEqual((42 * 1.75 + 6) / (19 + 4) - 0.01);
        expect(problems.filter(p => p.kind === "racks-unequal")).toEqual([]);
    });

    test("a line goes round a card it does not connect, and round a frame's name", () => {
        const g: Graph = {
            nodes: [node(1, "A", 0, 0, [1]), node(2, "B", 0, 600, [1]), node(3, "Between", 0, 300, [1])],
            ports: [port(1, 1, "bottom"), port(2, 2, "top")], links: [link(1, 1, 2)], zones: [], checks: [],
            spaces: [space(1, "Room", "Room", null)],
        };
        const { problems } = evaluate(g, layoutOf(g));
        expect(problems.filter(p => p.kind === "over-text" || p.kind === "unrouted")).toEqual([]);
    });

    test("a dragged bend pins where a line turns, survives arrange, and round-trips through a patch", () => {
        // A on the left, B lower right, facing tabs: a Z whose vertical run sits at the bend
        const g: Graph = {
            nodes: [node(1, "A", 0, 0, [1]), node(2, "B", 800, 400, [1])],
            ports: [port(1, 1, "right"), port(2, 2, "left")], links: [{ ...link(1, 1, 2), bendX: 300 }], zones: [], checks: [],
            spaces: [space(1, "Room", "Room", null)],
        };
        const lay = layoutOf(g);
        const pts = evaluate(g, lay).routes.get(1) ?? [];
        const vertical = pts.slice(1).filter((q, i) => q.x === pts[i].x && q.y !== pts[i].y);
        expect(vertical.map(q => q.x)).toEqual([300]);
        expect(arrange(g, lay).patch.links ?? []).toEqual([]);
        const moved = { ...lay, bend: new Map([[1, { x: 500 }]]) };
        expect(applyPatch(lay, diff(lay, moved)).bend.get(1)).toEqual({ x: 500 });
        const cleared = { ...lay, bend: new Map() };
        expect(applyPatch(lay, diff(lay, cleared)).bend.has(1)).toBe(false);
    });

    test("a horizontal run pins at a dragged y the same way", () => {
        // A above, B lower right, A's tab on its bottom and B's on its top: the horizontal run sits at the bend
        const g: Graph = {
            nodes: [node(1, "A", 0, 0, [1]), node(2, "B", 800, 600, [1])],
            ports: [port(1, 1, "bottom"), port(2, 2, "top")], links: [{ ...link(1, 1, 2), bendY: 400 }], zones: [], checks: [],
            spaces: [space(1, "Room", "Room", null)],
        };
        const lay = layoutOf(g);
        expect(lay.bend.get(1)).toEqual({ y: 400 });
        const pts = evaluate(g, lay).routes.get(1) ?? [];
        const horizontal = pts.slice(1).filter((q, i) => q.y === pts[i].y && q.x !== pts[i].x);
        expect(horizontal.map(q => q.y)).toEqual([400]);
        const moved = { ...lay, bend: new Map([[1, { y: 300 }]]) };
        expect(applyPatch(lay, diff(lay, moved)).bend.get(1)).toEqual({ y: 300 });
    });

    test("two lines crossing from one card edge are found, and arrange swaps the ports", () => {
        // A's two ports on its right: the upper goes to the lower device and the lower to the upper
        const g: Graph = {
            nodes: [node(1, "A", 0, 200, [1]), node(2, "Up", 600, 0, [1]), node(3, "Down", 600, 500, [1])],
            ports: [{ ...port(1, 1, "right"), position: 1 }, { ...port(2, 1, "right"), position: 2 }, port(3, 2, "left"), port(4, 3, "left")],
            links: [link(1, 1, 4), link(2, 2, 3)], zones: [], checks: [], spaces: [space(1, "Room", "Room", null)],
        };
        expect(evaluate(g, layoutOf(g)).problems.some(p => p.kind === "crossing")).toBe(true);
        expect(arrange(g, layoutOf(g)).after.filter(p => p.kind === "crossing")).toEqual([]);
    });

    test("diff and applyPatch are inverses", () => {
        const a = layoutOf(sampleGraph), b = applyPatch(a, { nodes: [{ id: 2, x: 40, y: 80 }], margins: [{ key: "space:10", growLeft: 0, growTop: 0, growRight: 0, growBottom: 0 }] });
        expect(diff(a, applyPatch(a, diff(a, b)))).toEqual(diff(a, b));
    });
});
