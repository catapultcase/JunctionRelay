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

import assert from "node:assert/strict"
import { test } from "node:test"
import { build, fold, readOptions, type Contract, type Fetched } from "../src/contract.ts"

const env = { home: "/home/me", hostname: "desk" }
const contract: Contract = {
  alias: "big",
  servedId: "big",
  display: "Big box",
  baseUrl: "http://10.0.0.5:8888/v1",
  model: "some-model",
  quant: "Q4",
  contextTokens: 262144,
  maxTokens: 65536,
  slots: 4,
  vision: true,
  reasoning: true,
  contractVersion: "v1",
}

test("options: defaults, home expansion, required fields", () => {
  const options = readOptions({ url: "http://jr:7180/", keyFile: "~/key", aliases: ["big"] }, env)
  assert.equal(options.url, "http://jr:7180")
  assert.equal(options.keyFile, "/home/me/key")
  assert.equal(options.integration, "desk - OpenCode")
  assert.equal(options.refreshMinutes, 10)
  assert.deepEqual(options.aliases[0].variants.map((item) => item.id), ["low", "medium", "high"])
  assert.equal(options.aliases[0].provider, "big")
  assert.throws(() => readOptions({ keyFile: "k", aliases: ["a"] }, env), /"url"/)
  assert.throws(() => readOptions({ url: "u", aliases: ["a"] }, env), /"keyFile"/)
  assert.throws(() => readOptions({ url: "u", keyFile: "k" }, env), /"aliases"/)
  assert.throws(
    () => readOptions({ url: "u", keyFile: "k", aliases: { a: { provider: "p" }, b: { provider: "p" } } }, env),
    /share one provider/,
  )
})

test("build: one model with variants, window and cap from the contract", () => {
  const [item] = readOptions({ url: "u", keyFile: "k", aliases: ["big"] }, env).aliases
  const spec = build(item, contract)
  assert.equal(spec.settings.baseURL, "http://10.0.0.5:8888/v1")
  assert.equal(spec.models.length, 1)
  assert.deepEqual(spec.models[0].variants.map((item) => item.effort), ["low", "medium", "high"])
  assert.deepEqual([spec.models[0].context, spec.models[0].output], [262144, 65536])
  assert.deepEqual(spec.models[0].input, ["text", "image"])
  assert.match(spec.models[0].name, /Big box \| some-model · Q4 · 262K · 4 streams · vision/)
})

test("build: one model per effort, a server that does not reason, the old contract shape, a shared pool", () => {
  const variants = [{ id: "Full", effort: "max" }, { id: "High", effort: "high" }, { id: "Brief", effort: "low" }]
  const [item] = readOptions(
    { url: "u", keyFile: "k", aliases: { big: { provider: "pair", style: "model", variants, output: 8192 } } },
    env,
  ).aliases
  const spec = build(item, contract)
  assert.equal(spec.id, "pair")
  assert.deepEqual(spec.models.map((model) => [model.id, model.effort]), [["big", "max"], ["big-High", "high"], ["big-Brief", "low"]])
  assert.ok(spec.models.every((model) => model.modelID === "big" && model.output === 8192))
  assert.equal(build(item, { ...contract, reasoning: false }).models.length, 1)
  assert.equal(build(item, { ...contract, reasoning: false }).models[0].effort, undefined)
  // Old servers send no servedId/sharedWith/server: the alias is the wire id.
  assert.equal(build(item, { ...contract, servedId: undefined }).models[0].modelID, "big")
  assert.match(build(item, { ...contract, sharedWith: ["other"] }).models[0].name, /4 streams shared with other/)
})

test("fold: same answer changes nothing; unreachable and idle keep; a 404 with a reason removes", () => {
  const last = new Map([["big", contract]])
  const answer = (value: Fetched) => new Map([["big", value]])
  assert.equal(fold(last, answer({ type: "ok", contract: { ...contract, contractVersion: "v2" } })), last)
  assert.equal(fold(last, answer({ type: "failed", reason: "down" })), last)
  assert.equal(fold(last, answer({ type: "ok", contract: { alias: "big" } })), last)
  assert.equal(fold(last, answer({ type: "gone", reason: "not in profile" })).size, 0)
  const moved = fold(last, answer({ type: "ok", contract: { ...contract, contextTokens: 1048576 } }))
  assert.notEqual(moved, last)
  assert.equal(moved.get("big")?.contextTokens, 1048576)
})
