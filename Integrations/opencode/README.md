# OpenCode integration

An [OpenCode](https://opencode.ai) plugin that makes OpenCode a JunctionRelay **integration**: its
providers, model ids, context windows, output caps and vision flags follow the serving contract
(`GET /api/serving/<alias>`), and it reports the contract version it applied.

Nothing is written to `opencode.json`. The plugin contributes the providers to the running OpenCode
server (`ctx.provider.transform`) and re-reads the contract while it runs, so a changed window
reaches OpenCode without a restart.

Needs OpenCode 2.3 or newer (written against the 2.3.2 plugin API).

## Install

Copy this folder to the machine that runs OpenCode and add it to `plugins` in
`~/.config/opencode/opencode.json`, with its options:

```jsonc
{
  "plugins": [
    {
      "package": "/path/to/Integrations/opencode",
      "options": {
        "url": "http://junctionrelay.local:7180",
        "keyFile": "~/.config/opencode/jr-key",
        "aliases": ["my-box"]
      }
    }
  ]
}
```

Or let OpenCode fetch it from the repository, then add the `options` to the entry it wrote:

```sh
opencode plugin add 'git+https://github.com/catapultcase/JunctionRelay.git#main::path:Integrations/opencode'
```

`keyFile` holds the Integration key from Settings → Local MCP → Integration key (mode 600). It is
read-only: it can read what each model server is serving and report what was applied, and nothing
else. Use it, not the Local MCP key, which can also load and swap models. Then, in JunctionRelay, add an
integration of type OpenCode under Models → Serving → Integrations, named as the plugin reports
(below) and bound to the same aliases.

`opencode models` lists the result: one provider per alias.

## Options

| Option | Default | |
|---|---|---|
| `url` | required | the JunctionRelay server |
| `keyFile` | required | file holding the Integration key; `~/` is the home folder. Read on every refresh, never logged |
| `aliases` | required | the serving aliases to bind: a list of names, or a map of alias → settings (below) |
| `integration` | `<hostname> - OpenCode` | the name reported to JunctionRelay; must match the integration's name there |
| `refreshMinutes` | `10` | how often a running server re-reads the contract (`1` is cheap); `0` = only at start and on a manual refresh |
| `variants` | `low`, `medium`, `high` | the effort levels offered on every alias: `[{ "id": "Brief", "effort": "low" }, ...]`. `effort` is sent as `reasoning_effort` |

Per alias (`"aliases": { "my-box": { ... } }`):

| Setting | Default | |
|---|---|---|
| `provider` | the alias | OpenCode provider id |
| `name` | the contract's name | provider display name |
| `variants` | the shared list | this alias's own effort levels |
| `style` | `"variant"` | `"variant"`: one model, the levels are its variants (`my-box/my-box#high`). `"model"`: one model per level (`my-box/my-box`, `my-box/my-box-<id>`; the first level takes the bare id) |
| `output` | the contract's `maxTokens` | output cap for this app |
| `settings` | none | extra provider settings, e.g. `{ "timeout": 900000, "apiKey": "..." }` |

Anything you set for the same provider or model under `providers` in `opencode.json` still wins.

## What it applies

| Contract | OpenCode |
|---|---|
| `baseUrl` | provider `baseURL` (OpenAI-compatible) |
| `servedId` (else `alias`) | the model id sent to the engine |
| `contextTokens`, `maxTokens` | `limit.context`, `limit.output` |
| `vision` | image input |
| `reasoning` | `false` = no effort levels |
| `display`, `model`, `quant`, `slots`, `sharedWith` | the model's name |

| The server says | The plugin |
|---|---|
| 200 | applies it, reports `contractVersion` to `POST /api/serving/<alias>/applied` |
| 200, nothing served yet | keeps the last models |
| 404 with a reason (alias not in the active profile) | removes that provider |
| unreachable, or 404 without a reason (wrong key) | keeps the last models; they also survive an OpenCode restart |

One line per change goes to the OpenCode server's output, prefixed `[junctionrelay]`.

## Delivery

OpenCode reads the contract itself at start and every `refreshMinutes`, so register it with
delivery `none` and set `refreshMinutes` to `1`: one GET a minute is cheap, and nothing is written
when nothing changed. JunctionRelay never reaches the OpenCode machine (no SSH, no webhook:
OpenCode's HTTP API sits behind its own password).

To re-read now by hand, on the OpenCode machine:

```sh
opencode api post /api/rpc/junctionrelay/refresh -d '{"input":{}}'
```

It answers with each alias's state (`applied`, `kept`, `not-in-profile`). `.../status` gives the
same without asking JunctionRelay.

## Tests

```sh
npm test                                              # the contract-to-provider logic (Node 22.18+)
node test/mock-junctionrelay.mjs contracts.json 7180  # a stand-in server for trying the plugin (key: test-key)
```
