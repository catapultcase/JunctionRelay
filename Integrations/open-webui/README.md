# Open WebUI integration

`junctionrelay_serving.py` is an Open WebUI **Function** (a manifold Pipe). It makes Open WebUI follow
JunctionRelay's **Models → Serving** page with nothing stored on the Open WebUI side:

- **Model list**: one model per serving alias and effort tier, named from the serving contract
  (`Box A (Brief) | model · quant · 1M · 4 streams · vision`). Read each time Open WebUI lists models.
- **Chats**: forwarded to the contract's `baseUrl` with the contract's `servedId` and the tier's
  `reasoning_effort`. Read again on each message, so a chat follows a model load at once.
- **Applied report**: `POST /api/serving/<alias>/applied` with the contract version in use.

Loading another model in JunctionRelay shows on the next model list. There is no poke to receive, no
timer, no script and no database edit.

Checked against Open WebUI **0.12.3** and **0.13.3** (`backend/open_webui/functions.py`,
`utils/models.py`, `utils/chat.py`, `routers/audio/realtime.py`).

## Install

1. Open WebUI → **Admin Panel → Functions → +** (New Function). Paste `junctionrelay_serving.py`, save.
   The id you give it prefixes the model ids (`junctionrelay_serving.box-a-brief`).
2. Gear icon on the function → set the **Valves** → save.
3. Switch the function **on**. The models appear in the picker.
4. In JunctionRelay, add the integration under **Models → Serving → Integrations**: type Open WebUI, the
   same name as `INTEGRATION_NAME`, the same aliases, delivery **none** (it pulls).

## Valves

| Valve | What |
|---|---|
| `JR_URL` | JunctionRelay's address, `http://host:7180` |
| `JR_KEY` | JunctionRelay's Integration key (Settings → Local MCP → Integration key): read-only, it can read what each model server is serving and report what was applied, and nothing else. Use it, not the Local MCP key |
| `ALIASES` | serving aliases to list, comma separated |
| `INTEGRATION_NAME` | this instance's name in JunctionRelay's Integrations table; empty = no report |
| `TIERS` | effort tiers as JSON; see below |
| `ENGINE_API_KEY` | Bearer token for the model servers, if they check one |
| `SEND_MAX_TOKENS` | off (default): no cap is sent. On: the contract's `maxTokens` when the chat sets none |
| `SYNC_MODEL_ROWS` | on (default): see [Settings rows](#settings-rows) |
| `CACHE_SECONDS` | how long one contract read is reused (15) |
| `TIMEOUT_SECONDS` | timeout for JunctionRelay and for connecting to a model server (10) |

`TIERS` maps a label to the `reasoning_effort` sent, per alias or `"*"` for every alias:

```json
{"*": {"Full": "high", "Brief": "low"}, "box-b": {"Full": "max", "High": "medium", "Brief": "low"}}
```

- Model id: `<function id>.<alias>-<label in lower case>`. `{}` lists one model per alias, id `<function id>.<alias>`.
- An empty effort sends none. An effort set in the chat's controls or on the model's settings row wins over the tier.
- The ids never change with the model loaded, so a **default model**, the order list and workspace
  models built on these keep working across loads.

## What it keeps and what it does not

- Streaming, reasoning, image input, native tool calling and token usage pass through untouched: the
  engine's event stream is relayed line by line.
- No `max_tokens` is added. (Open WebUI's own title and tag tasks set theirs.)
- An alias the active profile does not map (404) is not listed. JunctionRelay unreachable: the last
  contract stays in use.
- A Function cannot receive HTTP requests, so JunctionRelay's poke has nowhere to land; it is not needed.
  The report is sent when the contract version changes and every 10 minutes while the instance is in use.
  An instance nobody opens reports nothing, and has applied nothing.
- With a row-less model Open WebUI shows it to admins only. Give other users access in
  **Admin Panel → Settings → Models** as for any model.

## Settings rows

Saving a model in **Admin Panel → Settings → Models** (a system prompt, tools, access) creates a row, and
Open WebUI then shows the **row's** name instead of the function's. With `SYNC_MODEL_ROWS` on, the
function keeps the name and the vision switch of such rows equal to the contract, through Open WebUI's
own model store. It never creates a row and never touches a workspace model built on top of one.
A model that does not take images shows the vision switch off only once it has a row.

## Voice calls

Realtime voice calls accept these models: the call checks that the chat's model is server-configured
(it is) and the answer runs through the ordinary chat path. No direct connection is needed for voice.

## Moving from a direct connection

The model ids change (`<function id>.<alias>…`). Set the default model and the order list again, and move
per-model settings (system prompt, tools) to the new ids. Old chats keep their old model id and ask for a
model to be picked. Then remove the direct connection and whatever script kept its rows in step.
