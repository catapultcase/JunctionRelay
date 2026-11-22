# Model server agent

JunctionRelay drives a model server (load a preset, stage weights, restart, roll back, stop, read
what it serves and holds) through a small HTTP agent on that server, with a per-server key. JR
never logs in to the box.

- [`CONTRACT.md`](CONTRACT.md) - the HTTP contract. **The contract is the product**: any agent
  that answers it works with JR.
- `model_server_agent.py` - the reference agent. Python 3.8+, standard library only (no pip). It
  wraps a control script with the verbs of [`Serving Examples/swap.sh`](../Serving%20Examples/swap.sh).
- `model-server-agent.service` - the systemd unit. `agent.example.json` - the config.
- `test_model_server_agent.py` - tests against a fake control script: `python3 -m unittest -v test_model_server_agent`.

## Install

On the model server (on a cluster, the HEAD - the machine that answers on the API port), as root:

```sh
install -d -m 755 /opt/model-server-agent
install -m 644 model_server_agent.py /opt/model-server-agent/
install -d -m 755 /etc/model-server-agent
install -m 644 agent.example.json /etc/model-server-agent/agent.json      # then edit it
( umask 077; python3 -c 'import secrets; print(secrets.token_urlsafe(32))' > /etc/model-server-agent/key )
install -m 644 model-server-agent.service /etc/systemd/system/            # then set User=
systemctl daemon-reload && systemctl enable --now model-server-agent
```

Then in JR, add the model server with driver `agent`, URL `http://<host>:8790`, and its key (JR can
generate one instead: write that into `/etc/model-server-agent/key` the same way). The key file is
root-only (`600`); the unit's `LoadCredential=` gives the service its own private copy, so the agent
can run as the control script's user. Do not open the port wider than the network JR is on.

Check it (prints the box's status; the key goes from the file straight into the header):

```sh
curl -s -H "Authorization: Bearer $(cat /etc/model-server-agent/key)" http://127.0.0.1:8790/v1/status
```

**Rotate the key:** write a new one to `/etc/model-server-agent/key` as above, `systemctl restart
model-server-agent` while no job runs (`GET /v1/agent` says `busy`), then give JR the new key. A
restart forgets the agent's job list; the box's own work carries on.

## Config

`/etc/model-server-agent/agent.json` (no secrets in it):

| Field | Default | |
|---|---|---|
| `listen`, `port` | `127.0.0.1`, `8790` | where it listens; `0.0.0.0` for JR on another machine |
| `control_script` | - | absolute path of the control script, run as argv (never a shell) |
| `key_file` | empty | empty = the systemd credential `model-server-key`; a file of its own must be `600` |
| `read_timeout_s`, `held_timeout_s` | 30, 120 | status/presets, held |
| `start_timeout_s` | 60 | for a load verb to return (it detaches) |
| `follow_timeout_s`, `stage_timeout_s`, `stop_timeout_s` | 2400, 2400, 600 | job defaults; a request's `timeout_s` overrides |
| `max_timeout_s` | 7200 | the cap on a request's `timeout_s` |
| `poll_s` | 10 | how often a load job reads status |

The agent logs each request (client, method, path, code) and each job's start and end to the
journal. It never logs the key, request bodies or the control script's output.

## Another engine

Two ways:

1. **Keep this agent, write a control script.** An executable taking these verbs (exit 0 = ok,
   non-zero = refused, with the reason on stderr):

   | Verb | Prints | Returns |
   |---|---|---|
   | `status` | one JSON object (CONTRACT.md, Status) | at once |
   | `profiles` | `{"profiles":[{"name","catalog","quant","container","running","stageable"}]}` | at once |
   | `held` | one `repo\|revision\|size` line per checkpoint | at once |
   | `<preset>` | anything | at once: the load runs detached, `status` follows it |
   | `restart <preset>` | anything | as `<preset>`, but reloads even when it already serves |
   | `rollback` | anything | as `<preset>`, for the last preset that worked |
   | `stage <preset>` | anything (last line = the job's note) | when the weights are in place |
   | `stop` | anything (last line = the job's note) | when nothing serves |

   A detached load must not keep the caller's stdout open, and must survive its parent (`setsid`).
   Preset names follow `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$` and are never a verb's name.
2. **Write your own agent** in any language that answers [`CONTRACT.md`](CONTRACT.md): the same
   paths, the 404-on-a-bad-key rule, one job at a time with `409`, jobs JR can poll.
