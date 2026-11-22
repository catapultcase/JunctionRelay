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

import { Rpc } from "@opencode/plugin/rpc"

const result = {
  type: "object",
  properties: {
    changed: { type: "boolean" },
    aliases: {
      type: "array",
      items: {
        type: "object",
        properties: {
          alias: { type: "string" },
          state: { type: "string", enum: ["applied", "kept", "not-in-profile"] },
          detail: { type: "string" },
          contextTokens: { type: "number" },
          contractVersion: { type: "string" },
        },
        required: ["alias", "state"],
      },
    },
  },
  required: ["changed", "aliases"],
} as const

// Neither method takes an argument, but a call must still carry one: {"input":{}}.
const anything = { type: "object" } as const

/** `refresh` re-reads the serving contract now; `status` says what is applied without asking the server. */
export const JunctionRelay = Rpc.define({
  id: "junctionrelay",
  methods: {
    refresh: { input: anything, output: result },
    status: { input: anything, output: result },
  },
  events: {},
})
