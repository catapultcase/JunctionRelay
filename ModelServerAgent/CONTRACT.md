# Model server agent: HTTP contract v1

JunctionRelay drives a model server through a small HTTP agent on that server (on a cluster, on the
HEAD: the machine that answers on the API port). JR never logs in to the box. This contract is the
product; `model_server_agent.py` is one implementation of it, wrapping a control script with the
verbs of `Serving Examples/swap.sh`. Any agent that answers as below works with JR.

## Transport and auth

- Plain HTTP/1.1 (put TLS in front if the network needs it). Request and response bodies are JSON
  (`Content-Type: application/json; charset=utf-8`). Base path `/v1`.
- Every request carries `Authorization: Bearer <model server key>`. The key is a per-server secret,
  at least 32 characters; JR stores it encrypted and the agent reads it from a file only root (or
  the service's own credential store) can read.
- Key compare is constant-time. **No key, a wrong key and an unknown path all answer `404`** with an
  empty body: a probe cannot tell an agent is there. An authenticated request to an unknown path is
  also `404` (`{"error":"not found"}`); a known path with the wrong method is `405`.

## Endpoints

| Method and path | Body | Success | What it does |
|---|---|---|---|
| `GET /v1/agent` | - | `200` Agent | who answers, and whether it is busy |
| `GET /v1/status` | - | `200` Status | what the box serves now |
| `GET /v1/presets` | - | `200` `{"presets":[Preset]}` | what the box can load |
| `GET /v1/held` | - | `200` `{"held":[Held]}` | the checkpoints in the box's cache |
| `POST /v1/serve` | `{"preset":"<name>","timeout_s"?:int}` | `202` `{"job":Job}` | load a preset (a no-op if it already serves) |
| `POST /v1/restart` | `{"preset":"<name>","timeout_s"?:int}` | `202` `{"job":Job}` | stop and start the same preset |
| `POST /v1/rollback` | `{"timeout_s"?:int}` or none | `202` `{"job":Job}` | back to the box's `last_good` |
| `POST /v1/stage` | `{"preset":"<name>","timeout_s"?:int}` | `202` `{"job":Job}` | copy the weights only; serving is untouched |
| `POST /v1/stop` | `{"timeout_s"?:int}` or none | `202` `{"job":Job}` | stop what serves |
| `GET /v1/jobs` | - | `200` `{"active":Job\|null,"jobs":[Job]}` | the running job and the recent ones, newest first |
| `GET /v1/jobs/<id>` | - | `200` `{"job":Job}` | one job (JR polls this) |
| `POST /v1/jobs/<id>/cancel` | - | `200` `{"job":Job}` | stop following a job (see Jobs) |

A `202` also sets `Location: /v1/jobs/<id>`. Unknown body fields are ignored.

### Agent

```json
{"agent":"junctionrelay-model-server-agent","version":"1.0.0","contract":1,
 "busy":false,"active_job":null,"machine":"<hostname>"}
```

`contract` is this document's version: JR refuses an agent whose `contract` it does not know.

### Status

The control script's own status object, passed through as it prints it. JR reads these fields
(all optional; a field the box cannot report is absent or empty):

| Field | Type | Meaning |
|---|---|---|
| `phase` | string | `queued`, `staging`, `loading`, `ready`, `failed`, `stopped`, or empty (never swapped) |
| `note` | string | why, for `failed` |
| `loaded` | string | the preset whose container runs, empty if none |
| `served` | string | the model id(s) the API lists, comma-separated |
| `up` | bool | the API answers |
| `catalog` | string | the loaded preset's checkpoint (Hugging Face id) |
| `quant` | string | the loaded preset's quant label |
| `image` | string | the container image running now |
| `slots`, `context_tokens`, `pool_tokens` | int | the running setup, when the recipe passes it |
| `kv` | string | KV cache precision |
| `engine_version` | string | the engine's own version |
| `boot_conf` | string | non-empty = a reboot would load something else |
| `last_good` | string | what `rollback` goes back to |
| `target`, `since`, `at`, `machine` | | the box's own bookkeeping |

The agent enforces one rule on top: `phase:"ready"` with `up:false` is reported as `phase:"failed"`.

### Preset

```json
{"name":"glm-q4","catalog":"org/Model","quant":"Q4","container":"glm-serve","running":true,"stageable":true}
```

`stageable:false` = the preset has no loader of its own (its serve stages), so `stage` refuses it.

### Held

```json
{"repo":"org/Model","revision":"<commit or ?>","size":"212G"}
```

`size` is the box's human-readable figure (`du -h`), not a number.

## Jobs

One operation at a time per agent: while a job is not `done`, every `POST` that starts a job
answers `409` with `{"error":"busy: job <id> (<action>) is <phase>","job":Job}`. Reads
(`status`, `presets`, `held`, `jobs`) always answer, also during a job.

```json
{"id":"9f2c...","action":"serve","preset":"glm-q4","phase":"loading","done":false,
 "note":"","output":"swap: nothing -> glm-q4","status":{...},
 "created_at":1763750000,"updated_at":1763750120,"finished_at":null,"timeout_s":2400}
```

| Field | Meaning |
|---|---|
| `id` | 32 hex characters |
| `action` | `serve`, `restart`, `rollback`, `stage`, `stop` |
| `preset` | the preset asked for; `null` for `rollback` and `stop` |
| `phase` | `queued`, `staging`, `loading` (running), or `ready`, `staged`, `stopped`, `failed`, `cancelled` (done) |
| `done` | the phase is final |
| `note` | the reason for `failed`/`cancelled`, else short context |
| `output` | the control script's own output for the command that started the job (stdout, plus stderr on failure), at most 2000 characters |
| `status` | the last Status the agent read while following; on `ready` it is the status to record |
| `created_at`, `updated_at`, `finished_at` | Unix seconds (`finished_at` is `null` until done) |
| `timeout_s` | how long the agent follows the job before it fails it |

How each action runs and ends:

| Action | Agent does | Ends |
|---|---|---|
| `serve`, `restart` | runs the load verb (it detaches on the box), then reads Status every few seconds | `ready` when the box is ready and `loaded` equals the preset (else `failed`: "the box reports a different loaded preset"); `failed`/`stopped` when the box says so |
| `rollback` | the same, with no preset check | as above |
| `stage` | runs the stage verb and waits for it (a transfer can take 20+ minutes) | `staged` on exit 0, else `failed` |
| `stop` | runs the stop verb and waits for it | `stopped` on exit 0, else `failed` |

- A refusal by the box (unknown preset, its own lock held, archive not mounted ...) ends the job
  `failed` with the box's words in `note` and `output`.
- `timeout_s` defaults to the agent's config and is capped by it. A job that runs out of time ends
  `failed` ("timed out ..."); the agent does not kill the box's work, which may still finish.
- `cancel` marks a running job `cancelled` and frees the slot at once; it does not stop the box's own
  work (a load or a stage goes on; `stop` brings a load down). Cancelling a finished job is `409`.
- Jobs live in the agent's memory: the newest 50 are kept, and a restart of the agent forgets them.
  A `404` for a job id JR knows means the agent restarted; JR then reads `GET /v1/status` and
  closes its job from that. The box's load survives an agent restart.

## Errors

Every error body is `{"error":"<message>"}` (plus fields named above).

| Code | When |
|---|---|
| `400` | the body is not a JSON object, a field has the wrong type, or the body is over 4 KiB |
| `404` | no key, a wrong key, an unknown path, or an unknown job id |
| `405` | a known path with the wrong method |
| `409` | busy (another job runs), or cancelling a finished job |
| `422` | `preset` missing, malformed, not in the box's own preset list, or not stageable (for `stage`) |
| `502` | the control script failed or printed something unreadable (`output` carries its words) |
| `504` | the control script did not answer in time |

A preset name must match `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`, must not be one of the control
script's verbs, and must be in `GET /v1/presets` at the time of the call.

## What JR keeps

JR stores per model server: the agent's URL (`http://host:port`, a host JR knows) and the key
(encrypted). It polls `GET /v1/jobs/<id>` about every 10 seconds while a job runs.
