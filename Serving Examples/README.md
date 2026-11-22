# Serving Examples

Reference implementations for JunctionRelay's **Models → Serving** page. They are **examples, not a
supported matrix**: your serving box and your apps will differ, so adapt them.

The words: a **model server** is anything that serves one endpoint (one machine, or a head plus N
workers); a **preset** is a model setup it can load; a **profile** says which servers run together;
an **integration** is an app bound to an alias. How an app connects:
`JunctionRelay_Server/docs/SERVING-TRUE-UP.md`.

| File | Side | What it is |
|---|---|---|
| `swap.sh` | the model server | stage, stop and start one model on a box (alone, or a head with any number of workers), with a job state, progress and a `last_good` rollback |
| `profiles.example` | the model server | the preset table `swap.sh` reads: one line per model setup the box can serve (the box's file is still named `profiles`) |
| `test_swap.py` | here | offline checks of `swap.sh`: `python3 test_swap.py` |
| `integrations/true-up.example.sh` | an integration | read the serving contract, write your own config, report what you applied |

Ready-made integrations (OpenCode, Open WebUI) live in `Integrations/` at the repo root.

## swap.sh

Drop it on the **head** of a model server (the box that answers on the API port) and make a preset
table beside it (`swap/profiles`). Workers need nothing: each recipe's own `stop.sh`/`start.sh`
reaches them.

**Workers** come from the boot conf's `SIBLING=` line (one host, or several separated by spaces or
commas) or from `SERVING_WORKERS` in `swap.env`. A box that is alone sets `SERVING_WORKERS=` (set,
empty); with neither, a swap is refused rather than loaded head-only.

**Paths are per install, never in the repo.** The script's defaults are placeholders; put the real ones
in `~/.config/serving/swap.env` (or the environment):

```sh
# ~/.config/serving/swap.env  - this box's real paths
ROOT="$HOME/serving"                 # recipes and profiles
ARCHIVE="/mnt/llm-archive"           # the read-only weights share
BOOT_CONF="/etc/serving-boot.conf"   # what a reboot would load
```


```
./swap.sh list                 presets and which one's container is running
./swap.sh profiles             JSON: every preset with its catalog, quant and whether it runs
./swap.sh status               JSON: loaded, phase, served id, catalog, quant, running image and its setup (streams, window, KV, pool, engine version), boot-conf drift
./swap.sh held                 what this box holds in its HF cache
./swap.sh plan <preset>        what it would stage/stop/serve; changes nothing
./swap.sh stage <preset>       transfer the weights only, no swap
./swap.sh restart <preset>     stop it and start it again, same weights (serving it again is a no-op)
./swap.sh <preset>             detached swap; returns at once
./swap.sh --wait <preset>      stay until ready or failed
./swap.sh rollback             back to the last preset that worked
./swap.sh stop                 stop what serves; the state is left ready for the next serve
./swap.sh sync                 reconcile the state file with what is actually running
./swap.sh boot <preset>        print the boot-conf block, so a reboot keeps the model
```

**A box that has never run a swap** has no `~/…/swap/state.json`, so it carries no phase. `status`
reports **ready** when a preset's container is loaded and the API answers — a missing phase is not
"loading". `sync` rebuilds the state after a lost or interrupted job; it changes no model.

**Why stage comes first.** A transfer can take twenty minutes. Staging before the stop keeps the old
model answering while the new weights land; only then does the swap become downtime.

**stop** is what JunctionRelay calls when a profile switch takes a server out: it runs the running
recipe's `stop.sh`, checks the container is gone, and records the stopped preset as `last_good`, so
`rollback` or any later serve starts from a clean state. Stopping a stopped box is not an error.

**Why it prints the boot conf instead of writing it.** A box usually cannot write `/etc/` as its own
user. `boot <preset>` prints the block; you install it however your box does that.

## profiles.example

`name|dir|env|serve|load|load_arg|container|catalog|quant`

- `dir` — the recipe folder; its `stop.sh` stops every rank.
- `env` — prefix for the serve command (`KV`, `PARALLEL`, `SERVED_NAME` …), may be empty.
- `serve` — `./start.sh` inside `dir`, or an absolute launcher.
- `load` — a loader run on the head and **every** worker before the serve, may be empty.
- `load_arg` — extra argument for the loader on the head only.
- `container` — the docker name that proves this preset is the one running.
- `catalog` — the catalog **entry's** Hugging Face id (the checkpoint), the key the server matches
  its entry on. Not the weights repo: a quant fork (`nvidia/…`, `Mia-AiLab/…`) lives in the catalog's
  storage folders.
- `quant` — the quant label this preset loads. The server needs it: an entry is a checkpoint, so a
  box can hold several rows of it at different quants, and the checkpoint alone cannot tell them apart.

## integrations/

`true-up.example.sh` reads `GET /api/serving/<alias>`, writes a config and reports the version it
applied. That is the whole idea: **JR publishes the contract; the app applies it.** It has to be
idempotent and safe to run when nothing changed. Bind to the alias; send the engine `servedId`.
