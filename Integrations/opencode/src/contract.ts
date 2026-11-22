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

// Pure half of the plugin: options in, serving contracts in, provider and model specs out.
// No OpenCode imports here, so `node --test` runs it without the app.

/** The serving contract, `GET <JunctionRelay>/api/serving/<alias>`. Every field but `alias` may be missing. */
export interface Contract {
  alias: string
  server?: string
  servedId?: string
  display?: string
  baseUrl?: string
  model?: string
  quant?: string
  contextTokens?: number
  maxTokens?: number
  slots?: number
  sharedWith?: string[]
  vision?: boolean
  reasoning?: boolean
  phase?: string
  profile?: string
  contractVersion?: string
}

/** One effort level a model server is offered at. `effort` is sent as `reasoning_effort`. */
export interface Variant {
  id: string
  effort: string
}

export interface AliasOptions {
  alias: string
  /** OpenCode provider id. */
  provider: string
  /** Provider display name; the contract's own name when unset. */
  name?: string
  /** "variant": one model with switchable variants. "model": one model entry per effort level. */
  style: "variant" | "model"
  variants: Variant[]
  /** Output cap for this app; the contract's `maxTokens` when unset. */
  output?: number
  /** Extra provider settings (timeout, apiKey, ...). */
  settings: Record<string, unknown>
}

export interface Options {
  url: string
  keyFile: string
  integration: string
  refreshMinutes: number
  aliases: AliasOptions[]
}

export const DEFAULT_VARIANTS: Variant[] = [
  { id: "low", effort: "low" },
  { id: "medium", effort: "medium" },
  { id: "high", effort: "high" },
]

const record = (value: unknown): Record<string, unknown> =>
  value && typeof value === "object" && !Array.isArray(value) ? (value as Record<string, unknown>) : {}

function variants(value: unknown, fallback: Variant[]): Variant[] {
  if (!Array.isArray(value)) return fallback
  return value.flatMap((item) => {
    if (typeof item === "string" && item) return [{ id: item, effort: item }]
    const entry = record(item)
    const id = typeof entry.id === "string" ? entry.id : ""
    if (!id) return []
    return [{ id, effort: typeof entry.effort === "string" && entry.effort ? entry.effort : id }]
  })
}

/** Reads the plugin's options. Throws with the option's name when a required one is missing. */
export function readOptions(raw: unknown, env: { home: string; hostname: string }): Options {
  const input = record(raw)
  const url = typeof input.url === "string" ? input.url.trim().replace(/\/+$/, "") : ""
  if (!url) throw new Error('option "url" is required (the JunctionRelay server, e.g. http://host:7180)')
  const keyFile = typeof input.keyFile === "string" ? input.keyFile.trim() : ""
  if (!keyFile) throw new Error('option "keyFile" is required (a file holding the JunctionRelay Integration key)')

  const shared = variants(input.variants, DEFAULT_VARIANTS)
  const entries: [string, unknown][] = Array.isArray(input.aliases)
    ? input.aliases.map((item) => (typeof item === "string" ? [item, {}] : [String(record(item).alias ?? ""), item]))
    : Object.entries(record(input.aliases))
  const aliases = entries
    .filter(([alias]) => alias)
    .map(([alias, value]): AliasOptions => {
      const item = record(value)
      return {
        alias,
        provider: typeof item.provider === "string" && item.provider ? item.provider : alias,
        name: typeof item.name === "string" && item.name ? item.name : undefined,
        style: item.style === "model" ? "model" : "variant",
        variants: variants(item.variants, shared),
        output: typeof item.output === "number" && item.output > 0 ? Math.floor(item.output) : undefined,
        settings: record(item.settings),
      }
    })
  if (aliases.length === 0) throw new Error('option "aliases" is required (the serving aliases this app binds)')
  const providers = new Set(aliases.map((item) => item.provider))
  if (providers.size !== aliases.length) throw new Error('option "aliases": two aliases share one provider id')

  const minutes = typeof input.refreshMinutes === "number" && input.refreshMinutes >= 0 ? input.refreshMinutes : 10
  return {
    url,
    keyFile: keyFile === "~" || keyFile.startsWith("~/") ? env.home + keyFile.slice(1) : keyFile,
    integration:
      typeof input.integration === "string" && input.integration.trim()
        ? input.integration.trim()
        : `${env.hostname} - OpenCode`,
    refreshMinutes: minutes,
    aliases,
  }
}

/** True when the contract describes a model that is being served: it has an endpoint and a window. */
export function serving(contract: Contract | undefined): contract is Contract {
  return !!contract && typeof contract.baseUrl === "string" && !!contract.baseUrl && (contract.contextTokens ?? 0) > 0
}

export function windowLabel(tokens: number | undefined) {
  if (!tokens) return "?"
  return tokens >= 1048576 ? `${Math.round(tokens / 1048576)}M` : `${Math.round(tokens / 1000)}K`
}

export interface ModelSpec {
  id: string
  /** The id the engine answers to. */
  modelID: string
  name: string
  context: number
  output: number
  input: string[]
  /** Sent with every request of this model; unset leaves the server's own default. */
  effort?: string
  /** Switchable efforts on this one model. */
  variants: Variant[]
}

export interface ProviderSpec {
  id: string
  name: string
  settings: Record<string, unknown>
  models: ModelSpec[]
}

/** What one alias becomes in OpenCode. The same contract and options always give the same spec. */
export function build(options: AliasOptions, contract: Contract): ProviderSpec {
  const context = contract.contextTokens ?? 0
  const display = contract.display || options.name || contract.alias
  const detail = [
    contract.model || "?",
    contract.quant || "?",
    windowLabel(context),
    `${contract.slots ?? "?"} streams` +
      (contract.sharedWith?.length ? ` shared with ${contract.sharedWith.join(", ")}` : ""),
    ...(contract.vision ? ["vision"] : []),
  ].join(" · ")
  const base = {
    modelID: contract.servedId || contract.alias,
    context,
    output: Math.min(options.output ?? contract.maxTokens ?? 32000, context),
    input: contract.vision ? ["text", "image"] : ["text"],
  }
  // A server that says it does not reason gets no effort levels at all.
  const levels = contract.reasoning === false ? [] : options.variants
  const models: ModelSpec[] =
    options.style === "model" && levels.length > 0
      ? levels.map((level, index) => ({
          ...base,
          id: index === 0 ? options.alias : `${options.alias}-${level.id}`,
          name: `${display} (${level.id}) | ${detail}`,
          effort: level.effort,
          variants: [],
        }))
      : [{ ...base, id: options.alias, name: `${display} | ${detail}`, variants: levels }]
  return {
    id: options.provider,
    name: options.name || contract.display || options.provider,
    settings: { ...options.settings, baseURL: contract.baseUrl },
    models,
  }
}

export type Fetched =
  | { type: "ok"; contract: Contract }
  /** The server said the alias is not in the active profile (or does not exist). */
  | { type: "gone"; reason: string }
  /** Unreachable, refused or unreadable: nothing is known, so nothing changes. */
  | { type: "failed"; reason: string }

/** Folds one round of answers into the last good contracts. Returns the same map when nothing moved. */
export function fold(last: ReadonlyMap<string, Contract>, answers: ReadonlyMap<string, Fetched>) {
  const next = new Map(last)
  for (const [alias, answer] of answers) {
    if (answer.type === "gone") next.delete(alias)
    // An idle server (no window yet) keeps what it last served, like an unreachable one.
    if (answer.type === "ok" && serving(answer.contract)) next.set(alias, answer.contract)
  }
  return fingerprint(next) === fingerprint(last) ? last : next
}

/** Only the fields a provider is built from: a contract that differs elsewhere changes nothing in the app. */
export function fingerprint(contracts: ReadonlyMap<string, Contract>) {
  return JSON.stringify(
    [...contracts.entries()]
      .sort(([a], [b]) => a.localeCompare(b))
      .map(([alias, c]) => [
        alias,
        c.servedId,
        c.display,
        c.baseUrl,
        c.model,
        c.quant,
        c.contextTokens,
        c.maxTokens,
        c.slots,
        c.sharedWith ?? [],
        !!c.vision,
        c.reasoning !== false,
      ]),
  )
}
