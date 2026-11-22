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

import { readFile } from "node:fs/promises"
import { homedir, hostname } from "node:os"
import { Model, Plugin, Provider } from "@opencode/plugin"
import { build, fold, readOptions, serving, type Contract, type Fetched, type Options } from "./contract.js"
import { JunctionRelay } from "./rpc.js"

const PACKAGE = "@opencode/ai/providers/openai-compatible"
const STORAGE_KEY = "contracts"
const TIMEOUT = 10_000

type AliasState = {
  alias: string
  state: "applied" | "kept" | "not-in-profile"
  detail?: string
  contextTokens?: number
  contractVersion?: string
}

// One server process loads the plugin once per project location. A poke to any of them refreshes all.
const instances = new Set<() => Promise<{ changed: boolean; aliases: AliasState[] }>>()

const log = (message: string) => console.log(`[junctionrelay] ${message}`)

async function get(options: Options, key: string, alias: string): Promise<Fetched> {
  try {
    const response = await fetch(`${options.url}/api/serving/${encodeURIComponent(alias)}`, {
      headers: { authorization: `Bearer ${key}`, accept: "application/json" },
      signal: AbortSignal.timeout(TIMEOUT),
    })
    const body = (await response.json().catch(() => undefined)) as (Contract & { error?: string }) | undefined
    // The server also answers a bare 404 to a wrong key. Only a 404 that gives its reason retires the alias.
    if (response.status === 404 && typeof body?.error === "string") return { type: "gone", reason: body.error }
    if (!response.ok) return { type: "failed", reason: `HTTP ${response.status}` }
    if (!body || typeof body !== "object") return { type: "failed", reason: "not a contract" }
    return { type: "ok", contract: { ...body, alias } }
  } catch (cause) {
    return { type: "failed", reason: cause instanceof Error ? cause.message : String(cause) }
  }
}

async function report(options: Options, key: string, alias: string, contractVersion: string) {
  try {
    const response = await fetch(`${options.url}/api/serving/${encodeURIComponent(alias)}/applied`, {
      method: "POST",
      headers: { authorization: `Bearer ${key}`, "content-type": "application/json" },
      body: JSON.stringify({ integration: options.integration, contractVersion }),
      signal: AbortSignal.timeout(TIMEOUT),
    })
    if (response.ok) return undefined
    const body = (await response.json().catch(() => undefined)) as { error?: string } | undefined
    return body?.error ?? `HTTP ${response.status}`
  } catch (cause) {
    return cause instanceof Error ? cause.message : String(cause)
  }
}

export default Plugin.define({
  id: "junctionrelay",
  async setup(ctx) {
    const options = readOptions(ctx.options, { home: homedir(), hostname: hostname() })
    const stored = (await ctx.storage.get(STORAGE_KEY).catch(() => undefined)) as Record<string, Contract> | undefined
    // The last good contracts: what the providers are built from, kept through an unreachable server.
    const state = { contracts: new Map<string, Contract>(Object.entries(stored ?? {})), said: new Map<string, string>() }
    for (const alias of state.contracts.keys())
      if (!options.aliases.some((item) => item.alias === alias)) state.contracts.delete(alias)

    const registration = await ctx.provider.transform((editor) => {
      for (const item of options.aliases) {
        const contract = state.contracts.get(item.alias)
        if (!serving(contract)) continue
        const spec = build(item, contract)
        const providerID = Provider.ID.make(spec.id)
        editor.add({
          info: {
            ...Provider.Info.empty(providerID),
            name: spec.name,
            activation: "enabled",
            package: PACKAGE,
            settings: { provider: spec.id, apiKey: "", ...spec.settings },
          },
          models: spec.models.map((model) => ({
            ...Model.Info.default(providerID, Model.ID.make(model.id)),
            modelID: Model.ID.make(model.modelID),
            name: model.name,
            capabilities: { tools: true, input: model.input, output: ["text"] },
            limit: { context: model.context, output: model.output },
            ...(model.effort ? { settings: { reasoningEffort: model.effort } } : {}),
            variants: model.variants.map((variant) => ({
              id: Model.VariantID.make(variant.id),
              settings: { reasoningEffort: variant.effort },
            })),
          })),
        })
      }
    })

    // Says a thing once, and again only when it changes: a server that stays down is one line, not one per tick.
    const say = (alias: string, message: string) => {
      if (state.said.get(alias) === message) return
      state.said.set(alias, message)
      log(`${alias}: ${message}`)
    }

    const describe = (alias: string, fetched?: Fetched): AliasState => {
      const contract = state.contracts.get(alias)
      const applied = {
        ...(contract?.contextTokens ? { contextTokens: contract.contextTokens } : {}),
        ...(contract?.contractVersion ? { contractVersion: contract.contractVersion } : {}),
      }
      if (fetched?.type === "gone") return { alias, state: "not-in-profile", detail: fetched.reason }
      if (fetched?.type === "failed") return { alias, state: "kept", detail: fetched.reason, ...applied }
      if (fetched?.type === "ok" && !serving(fetched.contract))
        return { alias, state: "kept", detail: "nothing is being served", ...applied }
      return contract ? { alias, state: "applied", ...applied } : { alias, state: "not-in-profile" }
    }

    let running: Promise<{ changed: boolean; aliases: AliasState[] }> | undefined
    const refresh = () =>
      (running ??= (async () => {
        const key = await readFile(options.keyFile, "utf8").then(
          (text) => text.trim(),
          () => "",
        )
        if (!key) {
          const reason = `cannot read the key file ${options.keyFile}`
          options.aliases.forEach((item) => say(item.alias, `${reason}; keeping the current models`))
          return {
            changed: false,
            aliases: options.aliases.map((item) => describe(item.alias, { type: "failed", reason })),
          }
        }
        const answers = new Map(
          await Promise.all(
            options.aliases.map(async (item) => [item.alias, await get(options, key, item.alias)] as const),
          ),
        )
        const next = fold(state.contracts, answers)
        const changed = next !== state.contracts
        // Versions are kept current even when nothing the app uses moved, so the report below is exact.
        for (const [alias, answer] of answers)
          if (answer.type === "ok" && next.has(alias)) next.set(alias, { ...next.get(alias)!, ...answer.contract })
        state.contracts = next
        if (changed) {
          await ctx.storage.set(STORAGE_KEY, Object.fromEntries(next)).catch(() => undefined)
          await ctx.provider.reload()
        }
        await Promise.all(
          [...answers].map(async ([alias, answer]) => {
            if (answer.type === "gone") return say(alias, `${answer.reason}; its provider is removed`)
            const kept = state.contracts.has(alias) ? "keeping the current models" : "no models yet"
            if (answer.type === "failed") return say(alias, `JunctionRelay did not answer (${answer.reason}); ${kept}`)
            if (!serving(answer.contract)) return say(alias, `nothing is being served; ${kept}`)
            const version = answer.contract.contractVersion
            const refused = version ? await report(options, key, alias, version) : "the contract has no version"
            say(
              alias,
              `${answer.contract.model ?? "?"}, ${answer.contract.contextTokens} tokens, contract ${version ?? "?"}` +
                (refused ? `; not reported as "${options.integration}": ${refused}` : `; reported as "${options.integration}"`),
            )
          }),
        )
        return { changed, aliases: options.aliases.map((item) => describe(item.alias, answers.get(item.alias))) }
      })().finally(() => {
        running = undefined
      }))

    const safely = () => refresh().catch((cause) => log(`refresh failed: ${cause instanceof Error ? cause.message : cause}`))
    // A first start has nothing to show until the server answers, so wait for it. Later starts show the last
    // good contracts at once and catch up behind them.
    if (state.contracts.size === 0) await safely()
    else void safely()

    const all = async () => {
      const others = [...instances].filter((run) => run !== refresh)
      const [own, ...rest] = await Promise.all([refresh(), ...others.map((run) => run())])
      return { changed: own.changed || rest.some((result) => result.changed), aliases: own.aliases }
    }
    instances.add(refresh)
    const rpc = await ctx.rpc.register(JunctionRelay, {
      refresh: all,
      status: async () => ({ changed: false, aliases: options.aliases.map((item) => describe(item.alias)) }),
    })
    const timer = options.refreshMinutes > 0 ? setInterval(safely, options.refreshMinutes * 60_000) : undefined

    return async () => {
      if (timer) clearInterval(timer)
      instances.delete(refresh)
      await rpc.dispose()
      await registration.dispose()
    }
  },
})
