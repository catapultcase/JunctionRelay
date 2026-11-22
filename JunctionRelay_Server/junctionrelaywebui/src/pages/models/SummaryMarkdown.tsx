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

import { Fragment, ReactNode } from "react";
import { Box, Table, TableBody, TableCell, TableHead, TableRow, Typography } from "@mui/material";

// The Markdown the dashboard summary is written in - by people and by agents over MCP.
// Small on purpose: headings, paragraphs, lists, **bold**, *italic*, `code`, code fences,
// pipe tables, and the box-drawing tables an agent's terminal prints (┌─┬─┐ │ ├─┼─┤),
// so findings pasted straight from a session render as tables. Everything is built as
// React elements - no HTML is ever injected.

// Cells never wrap ("Sparks A + B" and "1,620–1,780" broke over two lines): a table
// wider than the page scrolls sideways in its own box (the overflowX wrapper below).
const CELL_SX = { fontSize: 13, verticalAlign: "top", py: "6px", px: 1.5, whiteSpace: "nowrap" } as const;

const inline = (text: string): ReactNode[] =>
    text.split(/(\*\*[^*]+\*\*|`[^`]+`|\*[^*\s][^*]*\*)/g).filter(Boolean).map((part, i) =>
        part.startsWith("**") && part.endsWith("**") && part.length > 4 ? <strong key={i}>{part.slice(2, -2)}</strong>
            : part.startsWith("`") && part.endsWith("`") && part.length > 2
                ? <Box key={i} component="code" sx={{ fontFamily: "monospace", fontSize: "0.92em", bgcolor: "action.hover", px: 0.5, borderRadius: 0.5 }}>{part.slice(1, -1)}</Box>
            : part.startsWith("*") && part.endsWith("*") && part.length > 2 ? <em key={i}>{part.slice(1, -1)}</em>
            : <Fragment key={i}>{part}</Fragment>);

const table = (head: string[], rows: string[][], key: number) => (
    <Box key={key} sx={{ overflowX: "auto", my: 1.5 }}>
        <Table size="small" sx={{ width: "auto", minWidth: "60%", border: "1px solid", borderColor: "divider" }}>
            <TableHead>
                <TableRow sx={{ bgcolor: "action.hover" }}>
                    {head.map((h, i) => <TableCell key={i} sx={{ ...CELL_SX, fontWeight: 600 }}>{inline(h)}</TableCell>)}
                </TableRow>
            </TableHead>
            <TableBody>
                {rows.map((r, ri) => (
                    <TableRow key={ri}>
                        {head.map((_, ci) => <TableCell key={ci} sx={CELL_SX}>{inline(r[ci] ?? "")}</TableCell>)}
                    </TableRow>
                ))}
            </TableBody>
        </Table>
    </Box>
);

const BOX_START = /^[┌├└╞╘│]/;

// ┌───┬───┐ / │ a │ b │ / ├───┼───┤ ... one row per group of │ lines; a cell that wraps
// over several lines is joined back into one.
const boxTable = (lines: string[]): { head: string[]; rows: string[][] } => {
    const groups: string[][][] = [];
    let current: string[][] = [];
    for (const l of lines) {
        if (l.startsWith("│")) current.push(l.replace(/^│|│$/g, "").split("│").map(c => c.trim()));
        else if (current.length) { groups.push(current); current = []; }
    }
    if (current.length) groups.push(current);
    const rows = groups.map(g => {
        const width = Math.max(...g.map(r => r.length));
        return Array.from({ length: width }, (_, ci) => g.map(r => r[ci] ?? "").filter(Boolean).join(" "));
    });
    return { head: rows[0] ?? [], rows: rows.slice(1) };
};

const pipeCells = (l: string) => l.trim().replace(/^\||\|$/g, "").split("|").map(c => c.trim());

export const renderSummary = (text: string): ReactNode[] => {
    const lines = text.replace(/\r\n/g, "\n").split("\n");
    const out: ReactNode[] = [];
    let para: string[] = [];
    const flush = () => {
        if (para.length) out.push(<Typography key={out.length} variant="body2" sx={{ my: 1, lineHeight: 1.6 }}>{inline(para.join(" "))}</Typography>);
        para = [];
    };

    for (let i = 0; i < lines.length; i++) {
        const raw = lines[i];
        const l = raw.trim();

        if (!l) { flush(); continue; }

        if (l.startsWith("```")) {
            flush();
            const code: string[] = [];
            for (i++; i < lines.length && !lines[i].trim().startsWith("```"); i++) code.push(lines[i]);
            out.push(<Box key={out.length} component="pre" sx={{ fontFamily: "monospace", fontSize: 12.5, bgcolor: "action.hover", p: 1.5, borderRadius: 1, overflowX: "auto" }}>{code.join("\n")}</Box>);
            continue;
        }

        if (BOX_START.test(l)) {
            flush();
            const block: string[] = [];
            for (; i < lines.length && BOX_START.test(lines[i].trim()); i++) block.push(lines[i].trim());
            i--;
            const { head, rows } = boxTable(block);
            if (head.length) out.push(table(head, rows, out.length));
            continue;
        }

        if (l.startsWith("|") && i + 1 < lines.length && /^\|?\s*:?-{2,}/.test(lines[i + 1].trim())) {
            flush();
            const head = pipeCells(l);
            const rows: string[][] = [];
            for (i += 2; i < lines.length && lines[i].trim().startsWith("|"); i++) rows.push(pipeCells(lines[i]));
            i--;
            out.push(table(head, rows, out.length));
            continue;
        }

        const h = /^(#{1,4})\s+(.*)$/.exec(l);
        if (h) {
            flush();
            const variant = h[1].length === 1 ? "h5" : h[1].length === 2 ? "h6" : "subtitle1";
            out.push(<Typography key={out.length} variant={variant} sx={{ mt: 2.5, mb: 1, fontWeight: 600 }}>{inline(h[2])}</Typography>);
            continue;
        }

        // A question as an agent session shows it: "❯ what quant is #4?" or "> ...".
        if (/^(❯|>)\s?/.test(l)) {
            flush();
            out.push(<Box key={out.length} sx={{ borderLeft: "3px solid", borderColor: "primary.main", pl: 1.5, my: 2, fontWeight: 600, fontSize: 14 }}>{inline(l.replace(/^(❯|>)\s?/, ""))}</Box>);
            continue;
        }

        if (/^([-*•]|\d+\.)\s+/.test(l)) {
            flush();
            const ordered = /^\d+\./.test(l);
            const items: string[] = [];
            for (; i < lines.length && /^([-*•]|\d+\.)\s+/.test(lines[i].trim()); i++) items.push(lines[i].trim().replace(/^([-*•]|\d+\.)\s+/, ""));
            i--;
            out.push(<Box key={out.length} component={ordered ? "ol" : "ul"} sx={{ my: 1, pl: 3, fontSize: 14, lineHeight: 1.6 }}>
                {items.map((it, k) => <li key={k}>{inline(it)}</li>)}
            </Box>);
            continue;
        }

        para.push(l);
    }
    flush();
    return out;
};
