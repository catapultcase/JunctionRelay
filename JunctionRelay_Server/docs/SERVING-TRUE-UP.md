# Serving: connecting an integration (true-up)

The Serving page says what each model server serves. Your apps — a coding agent, a chat UI, a bot, a
dashboard — need to know **which model id to ask for and how big it is**. That is what a *true-up* is:
one small HTTP call, then write the answer into whatever your app calls a "model provider".

You write the true-up. The server only promises the JSON. Ready-made ones for OpenCode and Open WebUI
are in `Integrations/` at the repo root.

## The words

| Word | Meaning |
|---|---|
| **Model server** | anything that serves one endpoint: one machine, or a head plus N workers. It has its own alias (`box-ab`) |
| **Preset** | a model setup a model server can load (`deepseek-1017`) |
| **Profile** | a saved choice of model servers that run together, and which alias reaches which server. Exactly one is active |
| **Integration** | an app that binds to aliases and re-reads the contract when it changes |

The files on a serving box still call a preset a "profile" (`swap/profiles`); JunctionRelay translates.

---

## 1. Find the alias

On **Models → Serving**, each model server has an alias (`box-ab`, `workstation`, …). Integrations bind
to the **alias**, never to a checkpoint name. That is the whole point: the checkpoint can change all
day and your config never has to.

The same page is the control: each card lists the presets its server can load, each badged
**served**, **staged**, **archive** or **absent** (staged = the weights are already on the box;
archive = they must be transferred first). **LOAD** swaps the server to a preset, **Restart** stops
and starts the preset it already runs, **Stage** copies the weights only and leaves the serving model
up, and **Rollback** returns the box to its last good preset.

### Profiles

A profile says which model servers run together. Each server answers to its own alias; a profile may
add aliases, and an extra alias may be the own alias of a server that is **not** in the profile. In a
"Cluster of four" profile, `box-ab` and `box-cd` both reach the one `box-abcd` server, so no
integration has to be rebound.

- Within a profile an alias reaches exactly one server, and a machine (head or worker) is in at most
  one server. A save that breaks either is refused with the reason.
- Every alias resolves through the **active** profile. One it does not map answers 404:
  `alias 'x' is not in the active profile 'Y'`. A server outside it cannot be loaded or staged.
- **Activate** shows the plan first (which servers stop and what each serves, which start and with
  which preset, which machines are touched), then runs as one job: stop what leaves, switch, load each
  arriving server's last good preset (none = left idle, and said so), poke every integration. A server
  that will not stop ends the job before the switch.
- With one profile there is nothing to manage: a new server joins it under its own alias.

## 2. Read the contract

```
GET http://<server>:7180/api/serving/<alias>
Authorization: Bearer <Integration key>
```

Use the **Integration key** from **Settings → Local MCP → Integration key**: generate, save, and give it to
the integration. A read-only key for integrations (OpenCode, Open WebUI, ClankerShift Clankers and your own scripts): it can read what each model server is serving and report what was applied, and nothing else (this read and the report below). It is refused on `/mcp`, so an
integration on another machine holds nothing that can load or swap a model. Saving a new one rotates
it; **Revoke** stops it. The Local MCP key also opens these two routes, but give integrations the
Integration key, not the Local MCP key.

```json
{
  "machine": "box-ab",
  "alias": "box-ab",
  "server": "box-ab",
  "display": "Box AB",
  "servedId": "box-ab",
  "sharedWith": [],
  "profile": "Default",
  "baseUrl": "http://head-a.example:8888/v1",
  "model": "deepseek-v4.1-flash-1017",
  "quant": "EXL3",
  "contextTokens": 1048576,
  "maxTokens": 65536,
  "slots": 4,
  "vision": true,
  "reasoning": true,
  "censored": true,
  "phase": "ready",
  "updated": "2026-10-24T18:20:00Z",
  "contractVersion": "3f9a1c2d4e5b6a70"
}
```

| Field | What to do with it |
|---|---|
| `baseUrl` | the OpenAI-compatible endpoint to point your provider at |
| `alias` | the alias you asked for — what your config is keyed on |
| `server` | the model server's own alias |
| `servedId` | the model id to **send the engine** (= `server`). The same as `alias` until a profile points your alias at another server |
| `sharedWith` | the other aliases that reach the same server in the active profile; their `slots` are one pool, not one each |
| `profile` | the active profile's name |
| `contextTokens` | the window to declare — too high and requests are refused, too low wastes the model |
| `maxTokens` | a sane reply cap |
| `slots` | how many streams the box decodes at once — informational for a client; a UI that shows capacity reads it |
| `vision` / `reasoning` | whether to advertise images / thinking |
| `phase` | `ready`, `loading`, `staging`, `failed` — do not switch to it mid-load |
| `contractVersion` | a fingerprint of the capability block; when it changes, your next read sees it (and a registered webhook is poked) |

⚠️ **The capability block changes with the checkpoint.** An alias keeps its id, but a 1M-window
checkpoint and a 262K one cannot share a declared window. That is why the true-up must run after a
switch, and why an app that caches its config needs a restart to pick up a changed window.

## 3. Point your provider at it

Every app has the same three knobs: **base URL**, **model id**, **context window**.

- **A coding agent** (OpenCode, Claude Code, any OpenAI-compatible client): add a provider with
  `baseUrl`, one model keyed on the alias that sends `servedId` as its id, and `contextWindow` from
  the contract.
- **A chat UI** (Open WebUI and friends): a connection with the base URL, the model id, and the
  context length. Its own database is the thing you write.
- **A bot or agent runtime**: its provider list gets one entry per alias.

You do not need a per-checkpoint entry. One alias per model server is the design; the effort levels
(`-High`, `-Brief`) are a suffix on the alias, not separate models.

## 4. Thinking level — one id, an effort per request

The level is **not** part of the model id. It goes with each request as `reasoning_effort`
(`low`, `medium`, `high`, `xhigh`); a request that names none gets the box's launch default.

- Present it as **variants of one id** — `box-ab#high`, `box-ab#brief` — not as separate models.
  A suffix on the id never reaches the engine; an option on the variant does.
- Measured on TensorFold, same prompt: `low` 59 reasoning tokens, `high` 72, `xhigh` 69. It is honoured.

⚠️ **The chosen level belongs to the app, and a true-up must preserve it.** Write the capability
block and the variant list; do not reset which variant the user picked. Copying a whole config file
on every switch throws the choice away.

## 5. Automate it

A true-up has to be:

- **idempotent** — write nothing when nothing changed, so running it on a schedule is free;
- **safe at boot** — an offline machine catches up on its own when it comes back;
- **quiet when the server is unreachable** — keep the last good config, do not wipe it.

Run it at boot, and whenever the server tells you the contract moved. Most switches change nothing an
app must know about, so the server usually does not ask.

### The push (optional)

Register the app so a change can **poke** it — **Models → Serving → Integrations → Add**, or
`models_set_integration`. Add picks a **type** first (OpenCode, Open WebUI, OpenClaw, ClankerShift
Clanker, Custom) and shows what to install for it; the types are one JSON file shipped with the server
(`GET /api/models/serving-control/integration-types`). Then a name, the machine it runs on, the
aliases it binds to, and how it is delivered:

- **`none`** — pull-only: it reads the contract at boot and on its own timer, and is never poked.
  The usual choice: one GET a minute is cheap, and the true-up writes nothing when nothing changed;
- **`webhook`** — `{"type":"webhook","url":"http://host:port/true-up"}`: the server POSTs
  `{"alias":"<alias>"}` there and the app re-reads at once. The host must be on
  `JR_SERVING_ALLOWED_HOSTS` (its old name, `JR_SERVING_WEBHOOK_HOSTS`, is still read). The push carries `Authorization: Bearer <the Integration key>`, so the
  app can check it came from its own server (compare it with the key it already holds). With no
  Integration key saved the push carries no header, so make one first.

The server never reaches an integration over SSH: delivery is HTTP or nothing. (A row saved with the
old `ssh` delivery is moved to `none` at boot, and the server log names it once.)

After a LOAD writes the serving row, the server compares the new `contractVersion` with the last one
it pushed and pokes the integrations bound to that server's aliases **only if it changed** — a
same-window switch touches nobody. Activating a profile pokes everyone once. A poke is best-effort
and parallel; an app that is off is skipped, not queued, and a failure is shown once on the page,
never retried in a loop. **True up now** does the same by hand.

### Report what you applied

After each true-up, send the version you applied under the integration's registered name:

```bash
curl -s -X POST http://<server>:7180/api/serving/<alias>/applied \
  -H "Authorization: Bearer $JR_KEY" \
  -H "Content-Type: application/json" \
  -d '{"integration":"my laptop - my editor","contractVersion":"c6c72dceedbd035f"}'
```

It answers `{"status":"trued up"}` when the version matches the card, `"pending"` when it does not. A
name that is not registered is a 404 with the reason — so a typo cannot look like a successful
true-up. (The body's old field name, `client`, is still accepted.)

[`Serving Examples/integrations/true-up.example.sh`](https://github.com/catapultcase/JunctionRelay/blob/main/Serving%20Examples/integrations/true-up.example.sh)
does all four steps in one file: read the contract, write a config, report, and keep quiet when
nothing changed. **It is an example, not the answer.**

The **Integrations** table shows, per integration and per alias:

| Chip | Means |
|---|---|
| **trued up** | it applied the version the alias carries now |
| **pending** | the contract moved and it has not run its true-up yet |
| **unknown** | it has never reported — a box that cannot reach the server, or nothing installed |
| **not in profile** | the active profile does not map that alias |

A failed report never fails a true-up: the config is already written, the chip stays where it was,
and the app's log says why.

---

## Model servers: how the server drives a box

An integration only reads. Loading a preset is the server's own job, and it reaches a box one of three
ways, the model server's **kind**:

| Kind | How a LOAD reaches the box |
|---|---|
| **agent** | HTTP to the model server agent on the head, with that server's own key |
| **llama-swap** | the box swaps itself on request (one machine) |
| **static** | nothing to swap |
| **tp-cluster** | *deprecated*: a script over SSH. Switch it to `agent` |

The agent is a small stdlib-Python service that wraps the box's own control script (a `swap.sh`-style
`status | profiles | <preset> | stop | stage | rollback`). Its contract, install and tests are in
[`ModelServerAgent/`](https://github.com/catapultcase/JunctionRelay/tree/main/ModelServerAgent)
(`CONTRACT.md`, `README.md`). To move a server to it:

1. Install the agent on the head (the README's steps; it listens on 8790 and reads its key from
   `/etc/model-server-agent/key`, root only).
2. **Models → Serving → Model servers → Edit**: Kind `agent`, Control JSON
   `{"url":"http://<head>:8790"}` (optional `timeoutS`, and `port` or `baseUrl` for the model API the
   contract publishes; default the head on 8888). Save.
3. In the same dialog, **Agent key**: paste the key the box holds, or **Generate** one and put it in the
   key file on the head. It is shown once and stored encrypted; nothing reads it back.

The agent's host must be a Lab machine on record (hostname or address) or on `JR_SERVING_ALLOWED_HOSTS`.
A server with no key, or on a host the server does not know, is refused before a job starts. A wrong
key answers an empty 404, and the job says so.

---

## Notes

- **The alias is stable; the checkpoint is not.** An app that binds to the alias survives every
  model change, and every profile change that keeps the alias, without being rebound.
- **A switch ends live sessions.** If a server is `loading`, requests to it fail or hang. Check
  `phase` before you switch traffic to it. Activating a profile stops the servers that leave it.
- **Upgrading from before profiles**: nothing to do. The first start makes a `Default` profile holding
  every enabled server under its own alias, and no alias's `contractVersion` moves.
- **Do not expose the endpoint.** The local key is for the local network; it can start a swap on your
  serving boxes, which ends every request on them. Give integrations the Integration key instead.
