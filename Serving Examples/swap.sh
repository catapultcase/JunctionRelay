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

# swap.sh - change what a serving box serves, in one command.
#
# Lives at $ROOT/swap.sh on the HEAD of a box (the one that answers on the API port). A cluster's
# workers (none, one or several) need nothing: each recipe's stop.sh and start.sh already reach
# them over the link.
#
# Why it exists: a box holds ONE model at a time, so changing it is a stop, a stage and a start that
# takes minutes - and the boot conf is a second record that silently undoes the change on the next
# boot. This script does all of that and keeps one state file, so a caller (the server, a tray, a
# person) can ask what is loading and what is ready.
#
#   ./swap.sh list                 profiles and which one's container is running
#   ./swap.sh profiles             JSON: every profile with its catalog, quant and whether it runs
#   ./swap.sh status               JSON: loaded, phase, served id, and whether a reboot would revert
#   ./swap.sh held                 what this box holds in its checkpoint cache (repo|revision|size)
#   ./swap.sh plan <profile>       what it would stop/stage/serve; changes nothing
#   ./swap.sh stage <profile>      transfer the weights only, no swap (the next LOAD is fast)
#   ./swap.sh <profile>            detached swap; returns at once (serving it again is a no-op)
#   ./swap.sh restart <profile>    stop it and start it again, same weights (a real restart)
#   ./swap.sh --wait <profile>     stay until ready or failed (the manual test)
#   ./swap.sh rollback             back to the last profile that worked
#   ./swap.sh stop                 stop what serves; a later serve or rollback brings it back
#   ./swap.sh sync                 reconcile the state with what is actually running
#   ./swap.sh boot <profile>       print the boot-conf block (so a reboot keeps the model)
#
# Profiles: $ROOT/swap/profiles
#   name|dir|env|serve|load|load_arg|container
#     dir       recipe folder under $ROOT; its stop.sh stops every rank
#     env       prefix for the serve command (KV, PARALLEL, SERVED_NAME ...), may be empty
#     serve     ./start.sh inside dir, or an absolute launcher
#     load      loader under $ROOT, run on the head and EVERY worker first, may be empty
#     load_arg  extra argument for the loader on the HEAD only
#     container the docker name that proves this profile is the one running
#     catalog   the catalog entry's Hugging Face id (the checkpoint), may be empty
#     quant     the quant label this profile loads, may be empty
#               (the weights repo - a quant fork - is not this field: the catalog's folders
#                carry it; catalog is the key the server matches its entry on)
#
# Paths are per install, never in this file: put them in $SERVING_CONF (default
# ~/.config/serving/swap.env) or the environment. The defaults below are placeholders.
#
# Workers: the boot conf's SIBLING= line (one host, or several separated by spaces or commas), or
# SERVING_WORKERS in the conf/environment. A box that is alone says so: SERVING_WORKERS=
# (set and empty). Neither = refused, because a cluster that lost its conf must not load head-only.
#
# State: $ROOT/swap/state.json   Log: $ROOT/swap/swap.log   Exit: 0 ok, 1 refused, 2 usage.
# ⛔ A swap ends every request on the box, including a live client session.
set -uo pipefail

ROOT="${SERVING_ROOT:-$HOME/serving}"                # recipes and profiles
ARCHIVE="${SERVING_ARCHIVE:-/mnt/llm-archive}"        # the read-only weights share
BOOT_CONF="${SERVING_BOOT_CONF:-/etc/serving-boot.conf}"  # what a reboot would load
HF_HUB="${SERVING_HF_HUB:-$HOME/.cache/huggingface/hub}"  # the checkpoint cache
API="${SERVING_API:-http://127.0.0.1:8888/v1/models}"  # the box's OpenAI endpoint
CONF="${SERVING_CONF:-$HOME/.config/serving/swap.env}"
[ -r "$CONF" ] && . "$CONF"   # per-install paths; this file never goes in the repo

S="$ROOT/swap"
PROF="$S/profiles"
STATE="$S/state.json"
LOG="$S/swap.log"
RC="$S/rc"
WAIT="${WAIT:-2400}"          # seconds to wait for the API once the serve starts
mkdir -p "$S"

die() { echo "swap: $*" >&2; exit 1; }

profile_line() {   # $1 = name -> NAME DIR ENV SERVE LOAD LOADARG CONTAINER
    local line
    line=$(awk -F'|' -v n="$1" '$1==n {print; exit}' "$PROF" 2>/dev/null)
    [ -n "$line" ] || return 1
    IFS='|' read -r NAME DIR ENV SERVE LOAD LOADARG CONTAINER CATALOG QUANT <<<"$line"
    [ -n "$DIR" ] && [ -n "$SERVE" ] || return 1
    return 0
}

serve_cmd() {      # the command spark-boot would run, and this script runs now
    if [[ "$SERVE" == ./* ]]; then
        printf 'cd %s/%s && %s%s' "$ROOT" "$DIR" "${ENV:+$ENV }" "$SERVE"
    else
        printf '%s%s' "${ENV:+$ENV }" "$SERVE"
    fi
}

loaded() {         # the profile whose container is running, or empty
    local n d e s l la c
    while IFS='|' read -r n d e s l la c cat q; do
        [[ -z "$n" || "$n" == \#* ]] && continue
        if docker ps --format '{{.Names}}' | grep -qx "$c"; then echo "$n"; return 0; fi
    done < "$PROF"
    echo ""
}

up() { curl -s -m 4 -o /dev/null -w '%{http_code}' "$API" 2>/dev/null | grep -q 200; }
served_ids() { curl -s -m 4 "$API" 2>/dev/null | python3 -c 'import sys,json;d=json.load(sys.stdin);print(",".join(m.get("id","") for m in d.get("data",[])))' 2>/dev/null; }
workers() {        # the cluster's other machines, one per line; nothing for a box that is alone
    if [ -n "${SERVING_WORKERS+set}" ]; then printf '%s\n' "$SERVING_WORKERS"
    else sed -n 's/^SIBLINGS\{0,1\}=//p' $BOOT_CONF 2>/dev/null | tr -d '"'
    fi | tr ', ' '\n\n' | sed '/^$/d'
}
need_workers() {   # no worker list at all is a broken conf, not a box that is alone
    [ -n "${SERVING_WORKERS+set}" ] && return 0
    [ -n "$(workers)" ] || die "no SIBLING in $BOOT_CONF (a box with no workers sets SERVING_WORKERS= in $CONF)"
}
stage_workers() {  # $1 = loader: run it on every worker; FAILED_WORKER names the one that failed
    local w
    for w in $(workers); do
        echo "== $(date -Is) stage $1 (worker $w)"
        ssh -n -o BatchMode=yes "$w" "bash $ROOT/$1" || { FAILED_WORKER="$w"; return 1; }
    done
}
conf_load() { sed -n 's/^LOAD="\(.*\)"$/\1/p' $BOOT_CONF 2>/dev/null; }
conf_serve() { sed -n 's/^SERVE="\(.*\)"$/\1/p' $BOOT_CONF 2>/dev/null; }

phase() {
    local p
    for _ in 1 2 3; do   # a reader can catch a writer mid-write; retry, then give up quietly
        p=$(python3 -c "import json;print(json.load(open('$STATE')).get('phase',''))" 2>/dev/null) && { printf '%s' "$p"; return; }
        sleep 0.2
    done
    printf ''
}
state_get() { python3 -c "import json;print(json.load(open('$STATE')).get('$1',''))" 2>/dev/null; }
state_set() { python3 - "$STATE" "$@" <<'PY'
import json, os, sys, tempfile, time
path, kv = sys.argv[1], dict(a.split("=", 1) for a in sys.argv[2:])
try: d = json.load(open(path))
except (OSError, ValueError): d = {}
d.update(kv, at=int(time.time()))
fd, tmp = tempfile.mkstemp(dir=os.path.dirname(path))
with os.fdopen(fd, "w") as f: json.dump(d, f, indent=1)
os.replace(tmp, path)   # atomic: a concurrent reader never sees a half-written file
PY
}

rewrite_conf() {   # $1 = LOAD value, $2 = SERVE value (empty on a worker: its SERVE line is dropped)
    awk -v ld="$1" -v sv="$2" '
        /^LOAD=/  { printf "LOAD=\"%s\"\n", ld; dl=1; next }
        /^SERVE=/ { if (sv != "") { printf "SERVE=\"%s\"\n", sv; ds=1 }; next }
        { print }
        END { if (!dl) printf "LOAD=\"%s\"\n", ld
              if (sv != "" && !ds) printf "SERVE=\"%s\"\n", sv }'
}

preflight() {      # $1 = profile name
    profile_line "$1" || die "unknown profile: $1 (./swap.sh list)"
    [ -d "$ROOT/$DIR" ] || die "no recipe folder $ROOT/$DIR"
    [ -x "$ROOT/$DIR/stop.sh" ] || die "no $ROOT/$DIR/stop.sh"
    local w
    need_workers
    for w in $(workers); do
        ping -c1 -W2 "$w" >/dev/null 2>&1 || die "worker $w does not answer"
    done
    if [ -n "${LOAD:-}" ]; then
        [ -f "$ROOT/$LOAD" ] || die "no loader $ROOT/$LOAD"
        mountpoint -q $ARCHIVE || die "the archive is not mounted at $ARCHIVE"
    fi
    local free; free=$(df -BG --output=avail / | tail -1 | tr -dc '0-9')
    [ "${free:-0}" -ge 20 ] || die "only ${free}G free on / (need 20G)"
    return 0
}

do_swap() {        # $1 = profile, $2 = 1 to wait, $3 = 1 to restart even when it is already running
    local name="$1" wait="${2:-0}" force="${3:-0}" cur last
    preflight "$name"
    cur=$(loaded)
    if [ "$cur" = "$name" ] && up && [ "$force" != 1 ]; then echo "already serving $name"; return 0; fi
    if [ -z "$cur" ] && up; then
        die "port 8888 answers but no profile's container is running - something else holds it"
    fi
    last="${cur:-$(state_get last_good)}"
    if [ -n "$last" ] && [ "$last" != "$name" ]; then state_set last_good="$last"; fi
    state_set target="$name" phase=queued since="$(date +%s)" note=""
    echo "swap: ${cur:-nothing} -> $name  (log: $LOG)"
    # ⛔ setsid, not a disowned subshell: a subshell dies with the ssh session that started it,
    # and then the job's phase is never written. This is a real process in its own session.
    setsid "$0" __run "$name" >> "$LOG" 2>&1 < /dev/null &
    disown -h 2>/dev/null
    [ "$wait" = 1 ] || return 0
    local i=0 p
    while [ "$i" -lt $((WAIT / 5)) ]; do
        p=$(phase)
        case "$p" in ready|failed) break ;; esac
        sleep 5; i=$((i + 1))
        printf '\r  %s (%ds)' "${p:-starting}" $((i * 5))
    done
    printf '\r'
    case "$(phase)" in
        ready)  echo "ready: $name  served: $(served_ids)"; return 0 ;;
        *)      echo "FAILED: $(state_get note)"; return 1 ;;
    esac
}

run_job() {        # __run: the detached half. Re-reads everything, so it survives its parent.
    local name="$1" cur stop_dir="" rc i=0
    profile_line "$name" || { state_set phase=failed note="unknown profile: $name"; exit 1; }
    cur=$(loaded)
    if [ -n "$cur" ]; then   # stop what is running, which is not always the target's recipe
        profile_line "$cur" || { state_set phase=failed note="running container $cur is not in the profiles"; exit 1; }
        stop_dir="$DIR"
        profile_line "$name" || { state_set phase=failed note="unknown profile: $name"; exit 1; }
    fi
    # ⛔ stage FIRST: a transfer can take 20+ minutes, and the old model keeps serving meanwhile
    if [ -n "${LOAD:-}" ]; then
        state_set phase=staging
        echo "== $(date -Is) stage $LOAD ${LOADARG:-} (head)"
        bash "$ROOT/$LOAD" ${LOADARG:-} || { state_set phase=failed note="stage failed on the head"; exit 1; }
        stage_workers "$LOAD" || { state_set phase=failed note="stage failed on worker $FAILED_WORKER"; exit 1; }
    fi
    state_set phase=loading
    if [ -n "$stop_dir" ]; then
        echo "== $(date -Is) stop $stop_dir"
        ( cd "$ROOT/$stop_dir" && ./stop.sh ) || { state_set phase=failed note="stop.sh failed"; exit 1; }
    fi
    tmux kill-session -t swap 2>/dev/null
    echo "== $(date -Is) serve: $(serve_cmd)"
    rm -f "$RC"
    tmux new-session -d -s swap "$(serve_cmd) >> $LOG 2>&1; echo \$? > $RC"
    while [ "$i" -lt $((WAIT / 10)) ]; do
        sleep 10; i=$((i + 1))
        tmux has-session -t swap 2>/dev/null && continue
        rc=$(cat "$RC" 2>/dev/null || echo 1)
        if [ "$rc" = 0 ] && up; then state_set phase=ready note=""; exit 0; fi
        state_set phase=failed note="serve exited rc=$rc; see $LOG"; exit 1
    done
    state_set phase=failed note="timed out after ${WAIT}s; see $LOG"
}

# The launcher passes fd 9 to its detached child, keeping the mutation lock until the
# actual load ends. Status/list calls remain available while a load owns the lock.
case "${1:-}" in
    status|list|profiles|held|plan|boot|__run) ;;
    *) exec 9>"$S/mutation.lock"; flock -n 9 || die "another serving operation is running" ;;
esac

case "${1:-}" in
__run)   # internal: the detached half, started by setsid
    [ $# -ge 2 ] || die "__run needs a profile"
    run_job "$2"
    ;;
sync)    # reconcile the state with what is actually running (after a restart or a lost job)
    cur=$(loaded); u=0; up && u=1
    if [ -n "$cur" ] && [ "$u" = 1 ]; then
        state_set target="$cur" phase=ready note="reconciled"
        echo "reconciled: $cur is ready"
    elif [ -z "$cur" ]; then
        state_set phase=stopped note="reconciled"
        echo "reconciled: nothing from the profiles is running"
    else
        echo "reconciled: $cur runs but the API does not answer"
    fi
    ;;
list)
    printf '%-22s %-16s %s\n' PROFILE CONTAINER RUNNING
    while IFS='|' read -r n d e s l la c cat q; do
        [[ -z "$n" || "$n" == \#* ]] && continue
        r=""; docker ps --format '{{.Names}}' | grep -qx "$c" && r="yes"
        printf '%-22s %-16s %s\n' "$n" "$c" "$r"
    done < "$PROF"
    ;;
profiles)
    # JSON: what this box can load, for the Serving page's picker. A profile carries the
    # catalog repo and the quant it loads, which is how the server joins it to the catalog.
    # stageable=false means the profile has no loader of its own (its serve script stages).
    first=1
    printf '{"profiles":['
    while IFS='|' read -r n d e s l la c cat q; do
        [[ -z "$n" || "$n" == \#* ]] && continue
        r=false; docker ps --format '{{.Names}}' | grep -qx "$c" && r=true
        st=false; [ -n "$l" ] && st=true
        [ "$first" = 1 ] || printf ','
        first=0
        printf '{"name":"%s","catalog":"%s","quant":"%s","container":"%s","running":%s,"stageable":%s}' "$n" "$cat" "$q" "$c" "$r" "$st"
    done < "$PROF"
    printf ']}\n'
    ;;
status)
    cur=$(loaded); ids=$(served_ids); u=0; up && u=1
    drift=""
    img=""; slots=""; ctx=""; kv=""; ever=""; pool=""
    if [ -n "$cur" ] && profile_line "$cur"; then
        # the image the profile's container runs NOW: a restart can rebuild it from the recipe under a
        # new tag, and JR writes this into the serving row (a stale tag blanked the HUD, 2026-10-28)
        img=$(docker inspect -f '{{.Config.Image}}' "$CONTAINER" 2>/dev/null || true)
        # what the container was started with: JR writes these into the serving row on every load, so a row
        # never carries another recipe's setup. A recipe that doesn't pass a flag reports nothing for it.
        cmd=$(docker inspect -f '{{join .Config.Cmd " "}}' "$CONTAINER" 2>/dev/null || true)
        arg() { sed -nE "s/.*--$1[= ]([^ ]+).*/\\1/p" <<<"$cmd"; }
        slots=$(arg parallel); ctx=$(arg context); kv=$(arg kv-cache)
        ever=$(docker exec "$CONTAINER" tensorfold-native --version 2>/dev/null | awk 'NR==1{print $NF}' || true)
        pool=$(docker logs "$CONTAINER" 2>&1 | sed -nE 's/.*taking ([0-9]+) pages of 512 rows.*/\1/p' | tail -1)
        # compare like with like: the conf may spell the home folder as ~ and serve_cmd as $ROOT
        norm() { printf '%s' "${1//\~\//$HOME/}"; }
        # SERVING_BOOT_FOLLOWS_STATE=1: this box's boot reads state.json, so the conf cannot revert it
        [ "${SERVING_BOOT_FOLLOWS_STATE:-0}" = 1 ] || [ "$(norm "$(conf_serve)")" = "$(norm "$(serve_cmd)")" ] || drift="stale - a reboot would revert to the conf's SERVE"
    fi
    # ⛔ A box that has NEVER run a swap has no state.json, so it carries no phase; a no-op
    # serve on it (the target profile is already loaded) writes nothing, and a caller that
    # reads a missing phase as "loading" waits forever. A loaded container with the API
    # answering IS ready - report that, without writing the state (status stays read-only).
    ph=$(phase); nt=$(state_get note)
    if [ -z "$ph" ] && [ -n "$cur" ] && [ "$u" = 1 ]; then ph=ready; nt="reconciled"; fi
    if [ "$ph" = ready ] && { [ -z "$cur" ] || [ "$u" != 1 ]; }; then
        ph=failed; nt="stored ready state disagrees with the running container or API"
    fi
    SLOTS="$slots" CTX="$ctx" KV="$kv" EVER="$ever" POOL="$pool" CUR="$cur" IMG="$img" IDS="$ids" UP="$u" DRIFT="$drift" MACHINE="$(hostname)" CAT="${CATALOG:-}" QNT="${QUANT:-}" PH="$ph" NT="$nt" python3 - "$STATE" <<'PY'
import json, os, sys
try: d = json.load(open(sys.argv[1]))
except (OSError, ValueError): d = {}
d.update(machine=os.environ["MACHINE"], loaded=os.environ["CUR"], served=os.environ["IDS"],
         up=os.environ["UP"] == "1", boot_conf=os.environ["DRIFT"],
         phase=os.environ.get("PH", ""), note=os.environ.get("NT", ""),
         catalog=os.environ.get("CAT", ""), quant=os.environ.get("QNT", ""),
         image=os.environ.get("IMG", ""), kv=os.environ.get("KV", ""),
         engine_version=os.environ.get("EVER", ""))
for key, env, scale in (("slots", "SLOTS", 1), ("context_tokens", "CTX", 1), ("pool_tokens", "POOL", 512)):
    if os.environ.get(env, "").isdigit():
        d[key] = int(os.environ[env]) * scale
print(json.dumps(d, indent=1))
PY
    ;;
plan)
    [ $# -ge 2 ] || die "plan needs a profile"
    profile_line "$2" || die "unknown profile: $2"
    echo "profile:   $NAME"
    [ -n "${LOAD:-}" ] && echo "stage head: bash $ROOT/$LOAD ${LOADARG:-}"
    for w in $(workers); do
        [ -n "${LOAD:-}" ] && echo "stage work: ssh $w bash $ROOT/$LOAD"
    done
    echo "stop:      cd $ROOT/$DIR && ./stop.sh   (every rank)"
    echo "serve:     $(serve_cmd)"
    echo "boot head: LOAD=\"$ROOT/$LOAD${LOADARG:+ $LOADARG}\"  SERVE=\"$(serve_cmd)\""
    echo "boot work: LOAD=\"$ROOT/$LOAD\""
    echo "⛔ ends every request on the box."
    ;;
stage)
    [ $# -ge 2 ] || die "stage needs a profile"
    profile_line "$2" || die "unknown profile: $2"
    [ -n "${LOAD:-}" ] || die "profile $NAME has no loader - its serve script stages its own weights"
    need_workers
    for w in $(workers); do
        ping -c1 -W2 "$w" >/dev/null 2>&1 || die "worker $w does not answer"
    done
    mountpoint -q $ARCHIVE || die "the archive is not mounted at $ARCHIVE"
    echo "== stage $LOAD ${LOADARG:-} (head)"
    bash "$ROOT/$LOAD" ${LOADARG:-} || die "stage failed on the head"
    stage_workers "$LOAD" || die "stage failed on worker $FAILED_WORKER"
    echo "staged: $NAME (the serving model is untouched)"
    ;;
held)
    # what this box holds in its HF cache: repo|revision|size, one line per checkpoint
    for d in "$HF_HUB"/models--*; do
        [ -d "$d" ] || continue
        id=$(basename "$d"); id=${id#models--}; id=${id//--//}
        rev=$(cat "$d/refs/main" 2>/dev/null)
        printf '%s|%s|%s\n' "$id" "${rev:-?}" "$(du -sh "$d" 2>/dev/null | cut -f1)"
    done
    ;;
stop)    # stop what serves and leave the state ready for the next serve (or a rollback to this one)
    cur=$(loaded)
    if [ -z "$cur" ]; then
        # nothing to stop; a state still saying ready would read as a failure from here on
        [ -f "$STATE" ] && state_set phase=stopped note=""
        echo "nothing from the profile list is running"; exit 0
    fi
    profile_line "$cur" || die "running container $cur is not in the profiles"
    ( cd "$ROOT/$DIR" && ./stop.sh ) >> "$LOG" 2>&1 || die "stop.sh failed for $cur; see $LOG"
    [ -z "$(loaded)" ] || die "$cur still runs after its stop.sh; see $LOG"
    tmux kill-session -t swap 2>/dev/null   # the serve command's own session, if it outlived the container
    state_set phase=stopped note="" last_good="$cur"
    echo "stopped $cur"
    ;;
rollback)
    last=$(state_get last_good)
    [ -n "$last" ] || die "no last_good recorded yet"
    do_swap "$last" "${2:-0}"
    ;;
boot)
    [ $# -ge 2 ] || die "boot needs a profile"
    profile_line "$2" || die "unknown profile: $2"
    box=$(sed -n 's/^# box: //p' "$PROF" | head -1)
    head_load=""; work_load=""
    if [ -n "${LOAD:-}" ]; then
        head_load="$ROOT/$LOAD${LOADARG:+ $LOADARG}"
        work_load="$ROOT/$LOAD"
    fi
    echo "== head ($(hostname)) -> master copy of spark-${box:-?}.conf"
    rewrite_conf "$head_load" "$(serve_cmd)" < $BOOT_CONF
    for w in $(workers); do
        echo
        echo "== worker ($w) -> its own conf"
        ssh -n -o BatchMode=yes "$w" cat $BOOT_CONF | rewrite_conf "$work_load" ""
    done
    ;;
--wait)
    [ $# -ge 2 ] || die "--wait needs a profile"
    do_swap "$2" 1
    ;;
restart)   # the same weights, loaded again: a stop and a start, not a no-op
    [ $# -ge 2 ] || die "restart needs a profile"
    do_swap "$2" 0 1
    ;;
""|-h|--help|help)
    awk 'NR > 1 && /^#/ { sub(/^# ?/, ""); print; next } NR > 1 { exit }' "$0"
    ;;
*)
    do_swap "$1" 0
    ;;
esac
