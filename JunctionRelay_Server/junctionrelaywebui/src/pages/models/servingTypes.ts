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

// The Serving page's words, as the server sends them (/api/models/serving-control):
//   Model server = anything that serves one endpoint: one machine, or a head plus N workers.
//   Preset       = a model setup a model server can load.
//   Profile      = a saved choice of model servers that run together, and which alias reaches
//                  which server. Exactly one is active.
//   Integration  = an app that binds to aliases and is poked when the contract changes.

export interface ModelServer {
    id: number;
    machineId: number | null;
    workerMachineIds: number[] | null;
    // The server's own alias: unique among all servers, and the id its engine answers with.
    alias: string;
    displayName: string | null;
    kind: string;
    controlJson: string | null;
    enabled: boolean;
    inActiveProfile: boolean;
    // Every alias that reaches this server in the ACTIVE profile (empty when it is not in it).
    aliases: string[] | null;
    // An agent server: whether its key is stored. The key itself is never sent back.
    keySet?: boolean;
}

// agent = driven through the model server agent on its head (HTTP, its own key).
// tp-cluster = the old SSH driver, deprecated: it goes with the server's SSH key.
export const SERVER_KINDS = ["agent", "llama-swap", "static", "tp-cluster"] as const;
export const DEPRECATED_KINDS = new Set(["tp-cluster"]);
// The kinds that are a head plus workers, and whose box reports its presets and cache.
export const BOX_KINDS = new Set(["agent", "tp-cluster"]);

export interface ServingJob {
    id: number;
    targetId: number;
    action: string;
    preset: string | null;
    phase: string;
    step: string | null;
    note: string | null;
    startedAt: string;
    finishedAt: string | null;
}

export interface ServerRow { target: ModelServer; job: ServingJob | null }

export interface PresetRow {
    name: string;
    catalog: string | null;
    quant: string | null;
    container: string | null;
    running: boolean;
    // false = the preset has no loader; its serve script stages its own weights.
    stageable: boolean;
    modelId: number | null;
    modelName: string | null;
    sizeGb: number | null;
    badge: string;
}

export interface HeldRow {
    repo: string;
    rev: string;
    size: string;
    modelName: string | null;
    quant: string | null;
    presets: string[];
}

// What one model server can load, read off the box itself (a round trip to its agent).
export interface Picker {
    heldError: string | null;
    held: HeldRow[];
    presets: PresetRow[];
}

export interface ProfileMember { targetId: number; aliases: string[] }

export interface ServingProfile {
    id: number;
    name: string;
    description: string | null;
    isActive: boolean;
    members: ProfileMember[];
}

// The dry run of an activation: what it stops, what it starts, what it leaves alone.
export interface ProfilePlan {
    profileId: number;
    profileName: string;
    stopping: { targetId: number; alias: string; displayName: string | null; serving: string | null; preset: string | null }[];
    starting: { targetId: number; alias: string; displayName: string | null; preset: string | null }[];
    unchanged: { targetId: number; alias: string }[];
    machines: string[];
    warnings: string[];
}

export interface ProfileJob {
    id: number;
    profileId: number;
    phase: string;
    note: string | null;
    // action: stop | start | idle; phase: queued | running | done | failed | skipped.
    steps: { targetId: number; alias: string; action: string; phase: string; note: string | null; preset?: string | null }[];
    startedAt: string;
    finishedAt: string | null;
}

export const PROFILE_JOB_ACTIVE = new Set(["queued", "stopping", "starting", "poking"]);

export interface IntegrationType {
    id: string;
    name: string;
    category: string;
    defaultPoke: string;
    // The contract fields an app of this type applies.
    uses: string[] | null;
    // Markdown: what to install on the destination.
    setup: string | null;
}

// aliasesJson is a JSON array of aliases (empty = every alias in the active profile); pokeJson is
// webhook / none ("none" = pull-only).
export interface Integration {
    id: number;
    name: string;
    appType: string;
    machineId: number | null;
    aliasesJson: string | null;
    pokeJson: string | null;
    enabled: boolean;
    lastPokedAt: string | null;
    lastResult: string | null;
    lastSeenAt: string | null;
    appliedJson: string | null;
}

// What an integration reported it APPLIED, per alias, against the live contract version:
// trued up = it matches, pending = the contract moved and its true-up has not run yet,
// unknown = it has never reported, not in profile = the active profile does not map the alias.
export interface IntegrationState { state: string; version?: string; at?: string }
export type IntegrationStatusMap = Record<number, Record<string, IntegrationState>>;
export interface IntegrationsStatus {
    versions: Record<string, string>;
    integrations: { id: number; name: string; status: Record<string, IntegrationState> }[];
}

export const integrationAliases = (c: Integration): string[] => {
    try { const a = JSON.parse(c.aliasesJson || "[]"); return Array.isArray(a) ? a.map(String) : []; } catch { return []; }
};

export const deliveryOf = (c: Integration): string => {
    try { const t = JSON.parse(c.pokeJson || "{}")?.type; return t && t !== "none" ? String(t) : "pull-only"; } catch { return "pull-only"; }
};

export const stateColor = (state: string | undefined): "success" | "warning" | "default" =>
    state === "trued up" ? "success" : state === "pending" ? "warning" : "default";

export const phaseColor = (phase: string | undefined): "success" | "error" | "warning" | "info" | "default" => {
    switch (phase) {
        case "ready":
        case "done": return "success";
        case "failed": return "error";
        case "staging":
        case "loading":
        case "running":
        case "stopping":
        case "starting":
        case "poking": return "warning";
        case "queued":
        case "staged": return "info";
        default: return "default";
    }
};

// The aliases a card answers to: the active profile's, or the server's own when it has none.
export const serverAliases = (s: ModelServer): string[] => (s.aliases && s.aliases.length ? s.aliases : [s.alias]);

export const serverLabel = (s: { displayName: string | null; alias: string }): string =>
    s.displayName ? `${s.displayName} (${s.alias})` : s.alias;

// One call to the serving-control API. The server answers a refusal (400, 404, 409) with its
// reason as plain text, and that reason is what the page shows.
export const servingApi = async <T,>(path: string, send?: { method?: "POST" | "DELETE"; body?: unknown }): Promise<T> => {
    const res = await fetch(`/api/models/serving-control/${path}`, send && {
        method: send.method ?? "POST",
        ...(send.body !== undefined ? { headers: { "Content-Type": "application/json" }, body: JSON.stringify(send.body) } : {}),
    });
    const text = await res.text();
    let body: unknown = text;
    try { body = JSON.parse(text); } catch { /* plain text */ }
    if (!res.ok) {
        const o = body as { message?: unknown; title?: unknown } | null;
        const reason = typeof body === "string" ? body
            : typeof o?.message === "string" ? o.message
            : typeof o?.title === "string" ? o.title : "";
        throw new Error(reason.trim() || `${path}: ${res.status}`);
    }
    return body as T;
};
