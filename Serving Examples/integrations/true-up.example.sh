#!/usr/bin/env bash
# This file is part of JunctionRelay.
#
# Copyright (C) 2024–present Jonathan Mills, CatapultCase
#
# JunctionRelay is free software: you can redistribute it and/or modify
# it under the terms of the GNU General Public License as published by
# the Free Software Foundation, either version 3 of the License, or
# (at your option) any later version.
#
# JunctionRelay is distributed in the hope that it will be useful,
# but WITHOUT ANY WARRANTY; without even the implied warranty of
# MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
# GNU General Public License for more details.
#
# You should have received a copy of the GNU General Public License
# along with JunctionRelay. If not, see <https://www.gnu.org/licenses/>.

# true-up.example.sh - an INTEGRATION applying JunctionRelay's serving contract.
#
# This is an example. Your app is probably not a shell script, and for OpenCode and Open WebUI
# there are ready ones under Integrations/ at the repo root. What matters is the shape:
#
#   1. read   GET <JR>/api/serving/<alias>   (alias, servedId, baseUrl, contextTokens, ...)
#   2. write  whatever your app needs, from that object
#   3. be idempotent - write nothing when nothing changed, so a scheduled run is free
#   4. report the contractVersion you applied, so the Integrations table can say trued up / pending
#
# Bind to the ALIAS; send the engine `servedId` as the model id. They are the same until a
# profile points two aliases at one model server - then servedId is that server's.
#
# JR never edits an app's files. It publishes the contract and asks the app to run its own
# true-up. Run this at boot, and whenever JR tells you the contract moved.
#
# The key is the Integration key under Settings -> Local MCP -> Integration key: read-only, it can read what
# each model server is serving and report what was applied, and nothing else. Use it, not the Local MCP key.
# The GET and the report both need it;
# without it the server answers 404 (it does not say whether the route exists).
#
# Usage:
#   JR=http://junctionrelay.local:7180 JR_KEY_FILE=~/.config/jr-key ALIAS=my-box \
#   INTEGRATION="my laptop - my editor" ./true-up.example.sh
# INTEGRATION must match the name you registered on Models -> Serving -> Integrations.
set -euo pipefail

JR="${JR:-http://junctionrelay.local:7180}"
ALIAS="${ALIAS:-${MACHINE:-my-box}}"
OUT="${OUT:-$HOME/.config/my-app/serving.json}"
INTEGRATION="${INTEGRATION:-$(hostname) - my-app}"
KEY_FILE="${JR_KEY_FILE:-$HOME/.config/jr-key}"
KEY="$(cat "$KEY_FILE")"          # never printed, never logged
TMP="$(mktemp)"
trap 'rm -f "$TMP"' EXIT

curl -sf -m 10 -H "Authorization: Bearer $KEY" "$JR/api/serving/$ALIAS" -o "$TMP" \
  || { echo "true-up: JR unreachable; keeping the current config" >&2; exit 1; }

python3 - "$TMP" "$OUT" <<'PY'
import json, os, sys
src, dst = sys.argv[1], sys.argv[2]
new = json.load(open(src))

# alias is what the app binds to; servedId is the model id to send the engine. The rest are what
# it may need to copy.
want = {
    "alias": new["alias"],
    "servedId": new["servedId"],
    "baseUrl": new["baseUrl"],
    "contextTokens": new["contextTokens"],
    "maxTokens": new["maxTokens"],
    "vision": new["vision"],
}

try:
    have = json.load(open(dst))
except (OSError, ValueError):
    have = None

if have == want:
    print("true-up: same")
else:
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    json.dump(want, open(dst, "w"), indent=2)
    print("true-up: UPDATED " + dst)
PY

# Report what this integration applied. Best-effort: a failed report must not undo a written
# config - the chip simply stays where it was, and the message says why.
VERSION="$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1]))["contractVersion"])' "$TMP")"
BODY="$(python3 -c 'import json,sys;print(json.dumps({"integration":sys.argv[1],"contractVersion":sys.argv[2]}))' "$INTEGRATION" "$VERSION")"
curl -sf -m 10 -X POST "$JR/api/serving/$ALIAS/applied" \
    -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
    -d "$BODY" \
  && echo "true-up: reported $ALIAS $VERSION as $INTEGRATION" \
  || echo "true-up: report failed - is '$INTEGRATION' registered on Models -> Serving -> Integrations?" >&2
