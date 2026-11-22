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

// A stand-in JunctionRelay for trying the plugin: serves the contracts in a JSON file and prints what is reported.
//   node test/mock-junctionrelay.mjs contracts.json [port]
// contracts.json: { "<alias>": { ...contract }, "<alias>": null }   (null = not in the active profile)
// The file is re-read on every request, so editing it is a contract change.
import { readFileSync } from "node:fs"
import { createServer } from "node:http"

const [file, port = "7180"] = process.argv.slice(2)
createServer((request, response) => {
  const send = (status, body) => response.writeHead(status, { "content-type": "application/json" }).end(JSON.stringify(body))
  const [, alias, applied] = /^\/api\/serving\/([^/]+)(\/applied)?$/.exec(request.url ?? "") ?? []
  if (!alias || request.headers.authorization !== "Bearer test-key") return send(404, {})
  const contract = JSON.parse(readFileSync(file, "utf8"))[decodeURIComponent(alias)]
  if (!contract) return send(404, { error: `alias '${alias}' is not in the active profile 'Test'` })
  if (!applied) return send(200, { alias, ...contract })
  let text = ""
  request.on("data", (chunk) => (text += chunk))
  request.on("end", () => {
    console.log(`applied ${alias} ${text}`)
    send(200, { ok: true, alias, status: "trued up" })
  })
}).listen(Number(port), "127.0.0.1", () => console.log(`mock JunctionRelay on http://127.0.0.1:${port}`))
