#!/usr/bin/env python3
"""JunctionRelay model server agent: the HTTP side of a model server's control script.

JunctionRelay drives a model server through this agent (CONTRACT.md) instead of logging in to the
box. It wraps the box's own control script (the verbs of `Serving Examples/swap.sh`): reads answer
at once, a load, stage or stop runs as a background job that JunctionRelay polls. Python 3 standard
library only.
"""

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

import argparse
import hmac
import http.server
import json
import logging
import os
import re
import signal
import socket
import stat
import subprocess
import sys
import tempfile
import threading
import time
import uuid
from collections import OrderedDict

AGENT = "junctionrelay-model-server-agent"
VERSION = "1.0.0"
CONTRACT = 1

# ⛔ A preset reaches the control script as ONE argv element, never through a shell. It must also
# look like a name, must not be a verb of the script (`swap.sh <name>` serves, so a preset called
# `stop` would stop), and must be in the script's own list at the time of the call.
PRESET_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")
SCRIPT_VERBS = frozenset({"list", "profiles", "status", "held", "plan", "stage", "restart",
                          "rollback", "stop", "sync", "boot", "help", "__run"})
CREDENTIAL_NAME = "model-server-key"   # systemd LoadCredential= name, when key_file is not set
MIN_KEY_LEN = 32
MAX_BODY = 4096
OUTPUT_MAX = 2000
KEEP_JOBS = 50
FINAL = ("ready", "staged", "stopped", "failed", "cancelled")

DEFAULTS = {
    "listen": "127.0.0.1",
    "port": 8790,
    "control_script": "",
    "key_file": "",
    "read_timeout_s": 30,      # status, presets
    "held_timeout_s": 120,     # held walks the checkpoint cache
    "start_timeout_s": 60,     # a load verb detaches; it only has to start
    "follow_timeout_s": 2400,  # serve, restart, rollback: until the box says ready
    "stage_timeout_s": 2400,
    "stop_timeout_s": 600,
    "max_timeout_s": 7200,     # the cap on a request's timeout_s
    "poll_s": 10,
}

log = logging.getLogger("model-server-agent")


class ConfigError(Exception):
    pass


class ControlTimeout(Exception):
    pass


class ControlFailed(Exception):
    def __init__(self, message, output=""):
        super().__init__(message)
        self.output = output


def trim(text, limit=OUTPUT_MAX):
    text = (text or "").strip()
    return text if len(text) <= limit else text[:limit] + "…"


# ---------------------------------------------------------------- config and key

def load_config(path):
    config = dict(DEFAULTS)
    if path:
        try:
            with open(path, encoding="utf-8") as f:
                given = json.load(f)
        except (OSError, ValueError) as e:
            raise ConfigError(f"cannot read config {path}: {e}")
        if not isinstance(given, dict):
            raise ConfigError(f"config {path} must be a JSON object")
        unknown = sorted(set(given) - set(DEFAULTS))
        if unknown:
            raise ConfigError(f"unknown config field(s): {', '.join(unknown)}")
        config.update(given)
    for name in ("listen", "control_script", "key_file"):
        if not isinstance(config[name], str):
            raise ConfigError(f"{name} must be a string")
    for name, value in config.items():
        if name.endswith("_s") or name == "port":
            if isinstance(value, bool) or not isinstance(value, (int, float)) or value <= 0:
                raise ConfigError(f"{name} must be a positive number")
    script = config["control_script"]
    if not os.path.isabs(script):
        raise ConfigError("control_script must be an absolute path")
    if not (os.path.isfile(script) and os.access(script, os.X_OK)):
        raise ConfigError(f"control_script {script} is not an executable file")
    return config


def load_key(key_file):
    """The model server key: key_file, else systemd's credential. Never logged."""
    if not key_file:
        creds = os.environ.get("CREDENTIALS_DIRECTORY")
        if not creds:
            raise ConfigError("no key_file in the config and no systemd credential "
                              f"'{CREDENTIAL_NAME}' (LoadCredential=)")
        key_file = os.path.join(creds, CREDENTIAL_NAME)
    else:
        # A key file of our own must not be readable by anyone else. systemd's credential
        # directory is private to the service already.
        try:
            mode = os.stat(key_file).st_mode
        except OSError as e:
            raise ConfigError(f"cannot read the key file: {e.strerror}")
        if mode & (stat.S_IRWXG | stat.S_IRWXO):
            raise ConfigError(f"the key file {key_file} is readable by group or others (chmod 600)")
    try:
        with open(key_file, encoding="utf-8") as f:
            key = f.read().strip()
    except OSError as e:
        raise ConfigError(f"cannot read the key file: {e.strerror}")
    if len(key) < MIN_KEY_LEN or any(c.isspace() for c in key):
        raise ConfigError(f"the key must be at least {MIN_KEY_LEN} characters with no spaces")
    return key


# ---------------------------------------------------------------- the control script

class Control:
    """Runs the box's control script: argv only, no shell, output through files (a verb that
    detaches must not keep a pipe of ours open)."""

    def __init__(self, script):
        self.script = script
        self.env = {k: v for k, v in os.environ.items() if k != "CREDENTIALS_DIRECTORY"}

    def call(self, args, timeout, kill_on_timeout=True):
        with tempfile.TemporaryFile() as out, tempfile.TemporaryFile() as err:
            proc = subprocess.Popen([self.script, *args], stdin=subprocess.DEVNULL, stdout=out,
                                    stderr=err, close_fds=True, start_new_session=True,
                                    env=self.env)
            try:
                code = proc.wait(timeout=timeout)
            except subprocess.TimeoutExpired:
                if kill_on_timeout:
                    try:
                        os.killpg(proc.pid, signal.SIGKILL)
                    except OSError:
                        pass
                    proc.wait()
                else:
                    # ⛔ A stage or a stop that overruns is left to finish: killing a transfer or a
                    # recipe's stop.sh halfway is worse than waiting. Reap it when it ends.
                    threading.Thread(target=proc.wait, daemon=True).start()
                raise ControlTimeout(f"{args[0]} did not finish in {timeout:g}s")
            out.seek(0)
            err.seek(0)
            return (code, out.read().decode("utf-8", "replace"),
                    err.read().decode("utf-8", "replace"))

    def read(self, verb, timeout):
        code, out, err = self.call([verb], timeout)
        if code != 0:
            raise ControlFailed(f"the control script's {verb} exited {code}", trim(err or out))
        return out

    def status(self, timeout):
        out = self.read("status", timeout)
        try:
            status = json.loads(out)
        except ValueError:
            raise ControlFailed("the control script's status was not JSON", trim(out))
        if not isinstance(status, dict):
            raise ControlFailed("the control script's status was not a JSON object", trim(out))
        if status.get("phase") == "ready" and status.get("up") is False:
            status["phase"] = "failed"
            status["note"] = "the box says ready but its API does not answer"
        return status

    def presets(self, timeout):
        out = self.read("profiles", timeout)
        try:
            doc = json.loads(out)
        except ValueError:
            raise ControlFailed("the control script's profiles were not JSON", trim(out))
        items = doc.get("profiles") if isinstance(doc, dict) else None
        if not isinstance(items, list):
            raise ControlFailed("the control script's profiles carry no 'profiles' list", trim(out))

        def text(p, name):
            v = p.get(name)
            return v if isinstance(v, str) else ""

        presets = []
        for p in items:
            if isinstance(p, dict) and text(p, "name"):
                presets.append({"name": text(p, "name"), "catalog": text(p, "catalog"),
                                "quant": text(p, "quant"), "container": text(p, "container"),
                                "running": p.get("running") is True,
                                "stageable": p.get("stageable") is True})
        return presets

    def held(self, timeout):
        held = []
        for line in self.read("held", timeout).splitlines():
            parts = line.strip().split("|")
            if len(parts) >= 3 and parts[0]:
                held.append({"repo": parts[0], "revision": parts[1], "size": parts[2]})
        return held


# ---------------------------------------------------------------- jobs

class Job:
    def __init__(self, action, preset, timeout_s):
        now = int(time.time())
        self.id = uuid.uuid4().hex
        self.action = action
        self.preset = preset
        self.phase = "queued"
        self.note = ""
        self.output = ""
        self.status = None
        self.created_at = now
        self.updated_at = now
        self.finished_at = None
        self.timeout_s = timeout_s
        self.cancel = threading.Event()
        self.lock = threading.Lock()

    @property
    def done(self):
        return self.phase in FINAL

    def set(self, phase=None, note=None, output=None, status=None):
        """Moves the job on; a finished job never changes again. False if it had finished."""
        with self.lock:
            if self.done:
                return False
            if phase is not None:
                self.phase = phase
            if note is not None:
                self.note = trim(note)
            if output is not None:
                self.output = trim(output)
            if status is not None:
                self.status = status
            self.updated_at = int(time.time())
            if self.done:
                self.finished_at = self.updated_at
            return True

    def to_dict(self):
        with self.lock:
            return {"id": self.id, "action": self.action, "preset": self.preset,
                    "phase": self.phase, "done": self.done, "note": self.note,
                    "output": self.output, "status": self.status,
                    "created_at": self.created_at, "updated_at": self.updated_at,
                    "finished_at": self.finished_at, "timeout_s": self.timeout_s}


class Busy(Exception):
    def __init__(self, job):
        super().__init__(f"busy: job {job.id} ({job.action}) is {job.phase}")
        self.job = job


class Agent:
    def __init__(self, config, control):
        self.config = config
        self.control = control
        self.machine = socket.gethostname()
        self._lock = threading.Lock()
        self._jobs = OrderedDict()
        self._active = None

    # -- reads
    def info(self):
        active = self.active()
        return {"agent": AGENT, "version": VERSION, "contract": CONTRACT,
                "busy": active is not None, "active_job": active.id if active else None,
                "machine": self.machine}

    def active(self):
        with self._lock:
            if self._active is not None and self._active.done:
                self._active = None
            return self._active

    def job(self, job_id):
        with self._lock:
            return self._jobs.get(job_id)

    def jobs(self):
        with self._lock:
            return list(reversed(self._jobs.values()))

    # -- one operation at a time
    def start(self, action, preset, timeout_s):
        with self._lock:
            if self._active is not None and not self._active.done:
                raise Busy(self._active)
            job = Job(action, preset, timeout_s)
            self._active = job
            self._jobs[job.id] = job
            while len(self._jobs) > KEEP_JOBS:
                self._jobs.popitem(last=False)
        log.info("job %s: %s%s started", job.id, action, f" {preset}" if preset else "")
        threading.Thread(target=self._run, args=(job,), daemon=True, name=f"job-{job.id[:8]}").start()
        return job

    def cancel(self, job):
        job.cancel.set()
        changed = job.set(phase="cancelled",
                          note="cancelled: the agent stopped following; the box may still be "
                               "finishing its own work - stop ends a load")
        if changed:
            log.info("job %s: cancelled", job.id)
        return changed

    def _finish_log(self, job):
        log.info("job %s: %s ended %s", job.id, job.action, job.phase)

    def _run(self, job):
        try:
            if job.action in ("serve", "restart", "rollback"):
                self._load(job)
            elif job.action == "stage":
                self._wait_verb(job, ["stage", job.preset], "staging", "staged")
            elif job.action == "stop":
                self._wait_verb(job, ["stop"], "queued", "stopped")
        except Exception as e:   # a bug here must still end the job, not leave the slot taken
            log.exception("job %s: %s", job.id, type(e).__name__)
            job.set(phase="failed", note=f"agent error: {type(e).__name__}")
        finally:
            if job.done:
                self._finish_log(job)

    def _wait_verb(self, job, args, running_phase, done_phase):
        """stage and stop: the box's verb is synchronous, so the job waits on it."""
        job.set(phase=running_phase, note=f"running {args[0]}")
        try:
            code, out, err = self.control.call(args, job.timeout_s, kill_on_timeout=False)
        except ControlTimeout:
            job.set(phase="failed", note=f"timed out after {job.timeout_s}s; the box may still be running {args[0]}")
            return
        if code == 0:
            last = out.strip().splitlines()[-1] if out.strip() else ""
            job.set(phase=done_phase, note=last, output=out)
        else:
            job.set(phase="failed", note=trim(err or out, 300) or f"{args[0]} exited {code}",
                    output=(out + "\n" + err).strip())

    def _load(self, job):
        """serve, restart, rollback: the box's verb detaches, so the job follows its status."""
        args = {"serve": [job.preset], "restart": ["restart", job.preset],
                "rollback": ["rollback"]}[job.action]
        job.set(note=f"issuing {job.action}")
        try:
            code, out, err = self.control.call(args, self.config["start_timeout_s"], kill_on_timeout=False)
        except ControlTimeout:
            job.set(phase="failed", note=f"the box did not start the {job.action} in {self.config['start_timeout_s']:g}s")
            return
        if code != 0:
            job.set(phase="failed", note="the box refused: " + (trim(err or out, 300) or f"exit {code}"),
                    output=(out + "\n" + err).strip())
            return
        job.set(phase="loading", note="", output=out)

        deadline = time.monotonic() + job.timeout_s
        while time.monotonic() < deadline:
            if job.cancel.wait(min(self.config["poll_s"], max(0.0, deadline - time.monotonic()))):
                return
            try:
                status = self.control.status(self.config["read_timeout_s"])
            except (ControlFailed, ControlTimeout):
                continue   # one missed read is not a failed load
            phase = status.get("phase")
            phase = phase if phase in ("queued", "staging", "loading", "ready", "failed", "stopped") else "loading"
            note = status.get("note") if isinstance(status.get("note"), str) else ""
            if phase == "ready" and job.action != "rollback" and status.get("loaded") != job.preset:
                phase, note = "failed", "the box reports a different loaded preset"
            job.set(phase=phase, note=note, status=status)
            if job.done:
                return
        job.set(phase="failed", note=f"timed out after {job.timeout_s}s waiting for the box")


# ---------------------------------------------------------------- HTTP

class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "model-server-agent"
    sys_version = ""
    timeout = 30   # a client that stops sending does not hold a thread

    agent = None   # set by make_server
    key = b""

    ROUTES = {
        "/v1/agent": "GET", "/v1/status": "GET", "/v1/presets": "GET", "/v1/held": "GET",
        "/v1/jobs": "GET", "/v1/serve": "POST", "/v1/restart": "POST", "/v1/rollback": "POST",
        "/v1/stage": "POST", "/v1/stop": "POST",
    }
    JOB_RE = re.compile(r"^/v1/jobs/([0-9a-f]{32})(/cancel)?$")

    def log_message(self, fmt, *args):   # the stock line carries the request line only; ours below
        pass

    def log_request(self, code="-", size="-"):
        log.info("%s %s %s %s", self.client_address[0], self.command,
                 self.path.split("?", 1)[0][:200], getattr(code, "value", code))

    def do_GET(self):
        self._handle("GET")

    def do_POST(self):
        self._handle("POST")

    def do_PUT(self):
        self._handle("PUT")

    def do_DELETE(self):
        self._handle("DELETE")

    def do_PATCH(self):
        self._handle("PATCH")

    # -- responses
    def _send(self, code, body=None, headers=None):
        data = b"" if body is None else json.dumps(body).encode("utf-8")
        if code >= 400:
            self.close_connection = True   # an unread request body must not become the next request
        self.send_response(code)
        if body is not None:
            self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        for k, v in (headers or {}).items():
            self.send_header(k, v)
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(data)

    def _error(self, code, message, **extra):
        self._send(code, dict({"error": message}, **extra))

    def _authorized(self):
        header = self.headers.get("Authorization", "")
        presented = header[7:].strip() if header[:7].lower() == "bearer " else ""
        return hmac.compare_digest(presented.encode("utf-8"), self.key)

    def _body(self):
        if self.headers.get("Transfer-Encoding"):
            raise ValueError("send the body with Content-Length, not chunked")
        try:
            length = int(self.headers.get("Content-Length") or 0)
        except ValueError:
            raise ValueError("bad Content-Length")
        if length < 0 or length > MAX_BODY:
            raise ValueError(f"the body is over {MAX_BODY} bytes")
        raw = self.rfile.read(length) if length else b""
        if not raw.strip():
            return {}
        try:
            body = json.loads(raw)
        except ValueError:
            raise ValueError("the body is not JSON")
        if not isinstance(body, dict):
            raise ValueError("the body must be a JSON object")
        return body

    # -- routing
    def _handle(self, method):
        path = self.path.split("?", 1)[0]
        if not self._authorized():
            # ⛔ The same 404 as a route that does not exist: a probe learns nothing.
            self._send(404)
            return
        try:
            m = self.JOB_RE.match(path)
            if m:
                want = "POST" if m.group(2) else "GET"
                if method != want:
                    return self._error(405, "method not allowed")
                return self._job(m.group(1), cancel=bool(m.group(2)))
            want = self.ROUTES.get(path)
            if want is None:
                return self._error(404, "not found")
            if method != want:
                return self._error(405, "method not allowed")
            if method == "GET":
                return self._read(path)
            return self._mutate(path[len("/v1/"):])
        except ControlTimeout as e:
            return self._error(504, str(e))
        except ControlFailed as e:
            return self._error(502, str(e), output=e.output)

    def _read(self, path):
        agent, cfg = self.agent, self.agent.config
        if path == "/v1/agent":
            return self._send(200, agent.info())
        if path == "/v1/status":
            return self._send(200, agent.control.status(cfg["read_timeout_s"]))
        if path == "/v1/presets":
            return self._send(200, {"presets": agent.control.presets(cfg["read_timeout_s"])})
        if path == "/v1/held":
            return self._send(200, {"held": agent.control.held(cfg["held_timeout_s"])})
        if path == "/v1/jobs":
            active = agent.active()
            return self._send(200, {"active": active.to_dict() if active else None,
                                    "jobs": [j.to_dict() for j in agent.jobs()]})

    def _job(self, job_id, cancel):
        job = self.agent.job(job_id)
        if job is None:
            return self._error(404, "no such job (the agent may have restarted)")
        if cancel and not self.agent.cancel(job):
            return self._error(409, f"job {job.id} already ended in phase {job.phase}", job=job.to_dict())
        return self._send(200, {"job": job.to_dict()})

    def _mutate(self, action):
        agent, cfg = self.agent, self.agent.config
        try:
            body = self._body()
        except ValueError as e:
            return self._error(400, str(e))

        default = {"stage": "stage_timeout_s", "stop": "stop_timeout_s"}.get(action, "follow_timeout_s")
        timeout_s = body.get("timeout_s", cfg[default])
        if isinstance(timeout_s, bool) or not isinstance(timeout_s, int) or timeout_s <= 0:
            return self._error(400, "timeout_s must be a positive integer")
        timeout_s = min(timeout_s, int(cfg["max_timeout_s"]))

        active = agent.active()
        if active is not None:
            return self._error(409, str(Busy(active)), job=active.to_dict())

        preset = None
        if action in ("serve", "restart", "stage"):
            preset = body.get("preset")
            if not isinstance(preset, str) or not preset:
                return self._error(422, "preset is required")
            if not PRESET_RE.fullmatch(preset) or preset in SCRIPT_VERBS:
                return self._error(422, "preset is not a valid preset name")
            known = {p["name"]: p for p in agent.control.presets(cfg["read_timeout_s"])}
            if preset not in known:
                return self._error(422, f"unknown preset: {preset}")
            if action == "stage" and not known[preset]["stageable"]:
                return self._error(422, f"preset {preset} has no loader; its serve stages its own weights")

        try:
            job = agent.start(action, preset, timeout_s)
        except Busy as e:
            return self._error(409, str(e), job=e.job.to_dict())
        self._send(202, {"job": job.to_dict()}, {"Location": f"/v1/jobs/{job.id}"})


class Server(http.server.ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True


def make_server(config, key, control=None):
    agent = Agent(config, control or Control(config["control_script"]))
    handler = type("BoundHandler", (Handler,), {"agent": agent, "key": key.encode("utf-8")})
    Server.address_family = socket.AF_INET6 if ":" in config["listen"] else socket.AF_INET
    return Server((config["listen"], int(config["port"])), handler)


def main(argv=None):
    parser = argparse.ArgumentParser(description="JunctionRelay model server agent (CONTRACT.md)")
    parser.add_argument("--config", default="/etc/model-server-agent/agent.json",
                        help="JSON config (default: %(default)s)")
    args = parser.parse_args(argv)
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s", stream=sys.stderr)
    try:
        config = load_config(args.config)
        key = load_key(config["key_file"])
    except ConfigError as e:
        log.error("%s", e)
        return 2
    server = make_server(config, key)
    signal.signal(signal.SIGTERM, lambda *_: threading.Thread(target=server.shutdown, daemon=True).start())
    log.info("%s %s (contract %d) on %s:%s, control script %s", AGENT, VERSION, CONTRACT,
             config["listen"], config["port"], config["control_script"])
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
