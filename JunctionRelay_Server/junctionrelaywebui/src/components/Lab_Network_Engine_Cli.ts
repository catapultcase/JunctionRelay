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

import { run } from "./Lab_Network_Engine";

// Node entry point for the server (Service_Lab_Network_Engine): one JSON request on stdin, one JSON
// result on stdout. Built by `npm run build` (postbuild, tsconfig.engine.json) into wwwroot/lab-network-engine.
// Not part of the React bundle - nothing imports it.

declare const process: {
    stdin: { setEncoding(e: string): void; on(ev: string, f: (chunk?: string) => void): void };
    stdout: { write(s: string): void };
    stderr: { write(s: string): void };
    exitCode?: number;
};

let input = "";
process.stdin.setEncoding("utf8");
process.stdin.on("data", chunk => { input += chunk ?? ""; });
process.stdin.on("end", () => {
    try {
        process.stdout.write(JSON.stringify(run(JSON.parse(input))));
    } catch (e) {
        process.stderr.write(String(e instanceof Error ? e.stack ?? e.message : e));
        process.exitCode = 1;
    }
});

export {};
