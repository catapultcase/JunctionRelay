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

"""The agent against a fake control script: auth, every endpoint, busy, bad presets, injection,
job polling. python3 -m unittest -v test_model_server_agent"""

import http.client
import io
import json
import logging
import os
from pathlib import Path
import sys
import tempfile
import textwrap
import threading
import time
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
import model_server_agent as msa  # noqa: E402

KEY = "k" * 40

# A control script with swap.sh's verbs. Every call is logged as its argv (JSON), so a test can see
# exactly what reached the script. Its behavior is steered by files in its folder.
FAKE = textwrap.dedent('''\
    #!{python}
    import json, os, sys, time
    D = {dir!r}
    def f(name): return os.path.join(D, name)
    def has(name): return os.path.exists(f(name))
    with open(f("calls.log"), "a") as log: log.write(json.dumps(sys.argv[1:]) + "\\n")
    verb = sys.argv[1] if len(sys.argv) > 1 else ""
    if verb == "profiles":
        print(json.dumps({{"profiles": [
            {{"name": "alpha", "catalog": "org/Alpha", "quant": "Q4", "container": "a", "running": True, "stageable": True}},
            {{"name": "beta", "catalog": "org/Beta", "quant": "", "container": "b", "running": False, "stageable": False}},
            {{"name": "status", "catalog": "", "quant": "", "container": "s", "running": False, "stageable": True}}]}}))
    elif verb == "status":
        if has("slow"): time.sleep(5)
        if has("status-broken"): print("not json"); sys.exit(0)
        if has("status-fails"): print("swap: boom", file=sys.stderr); sys.exit(1)
        st = json.load(open(f("status.json")))
        if has("pending"):
            n = int(open(f("polls")).read() or 0) + 1 if has("polls") else 1
            open(f("polls"), "w").write(str(n))
            if n >= 2 and not has("never-ready"):
                target = open(f("pending")).read()
                st.update(phase="ready", loaded="other" if has("wrong") else target, up=True, served="id-" + target)
                os.remove(f("pending"))
                json.dump(st, open(f("status.json"), "w"))
        print(json.dumps(st))
    elif verb == "held":
        print("org/Alpha|abc123|120G")
        print("org/Beta|?|8.0K")
        print("garbage line")
    elif verb == "stage":
        if has("stage-sleep"): time.sleep(float(open(f("stage-sleep")).read()))
        if has("stage-fail"): print("swap: the archive is not mounted", file=sys.stderr); sys.exit(1)
        print("== stage load.sh (head)"); print("staged: " + sys.argv[2])
    elif verb == "stop":
        print("stopped alpha")
    elif verb in ("restart", "rollback") or verb in ("alpha", "beta"):
        if has("refuse"): print("swap: another serving operation is running", file=sys.stderr); sys.exit(1)
        target = sys.argv[2] if verb == "restart" else ("beta" if verb == "rollback" else verb)
        open(f("pending"), "w").write(target)
        st = json.load(open(f("status.json"))); st.update(phase="loading", loaded="")
        json.dump(st, open(f("status.json"), "w"))
        print("swap: alpha -> " + target)
    else:
        print("swap: usage", file=sys.stderr); sys.exit(2)
''')


class AgentTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)
        script = self.dir / "swap.sh"
        script.write_text(FAKE.format(python=sys.executable, dir=str(self.dir)))
        script.chmod(0o755)
        self.status = {"phase": "ready", "loaded": "alpha", "up": True, "served": "id-alpha",
                       "catalog": "org/Alpha", "quant": "Q4", "last_good": "beta"}
        (self.dir / "status.json").write_text(json.dumps(self.status))
        keyfile = self.dir / "key"
        keyfile.write_text(KEY + "\n")
        keyfile.chmod(0o600)
        cfgfile = self.dir / "agent.json"
        cfgfile.write_text(json.dumps({"listen": "127.0.0.1", "port": 1, "control_script": str(script),
                                       "key_file": str(keyfile), "poll_s": 0.05, "read_timeout_s": 2,
                                       "start_timeout_s": 5}))
        self.config = msa.load_config(str(cfgfile))
        self.config["port"] = 0   # any free port; load_config insists on a positive one
        self.key = msa.load_key(self.config["key_file"])
        self.logs = io.StringIO()
        self.handler = logging.StreamHandler(self.logs)
        msa.log.addHandler(self.handler)
        msa.log.setLevel(logging.INFO)
        self.server = msa.make_server(self.config, self.key)
        self.port = self.server.server_address[1]
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        msa.log.removeHandler(self.handler)
        self.assertNotIn(KEY, self.logs.getvalue())   # the key is never logged
        self.tmp.cleanup()

    # -- helpers
    def req(self, method, path, body=None, key=KEY, raw=None, headers=None):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=10)
        h = dict(headers or {})
        if key is not None:
            h["Authorization"] = f"Bearer {key}"
        data = raw if raw is not None else (json.dumps(body).encode() if body is not None else None)
        if data is not None:
            h["Content-Type"] = "application/json"
        conn.request(method, path, body=data, headers=h)
        res = conn.getresponse()
        text = res.read()
        conn.close()
        return res.status, (json.loads(text) if text else None), res

    def calls(self):
        p = self.dir / "calls.log"
        return [json.loads(l) for l in p.read_text().splitlines()] if p.exists() else []

    def mutations(self):
        return [c for c in self.calls() if c and c[0] not in ("status", "profiles", "held")]

    def touch(self, name, text=""):
        (self.dir / name).write_text(text)

    def wait_done(self, job_id, limit=10):
        end = time.time() + limit
        while time.time() < end:
            code, body, _ = self.req("GET", f"/v1/jobs/{job_id}")
            self.assertEqual(code, 200)
            if body["job"]["done"]:
                return body["job"]
            time.sleep(0.05)
        self.fail(f"job {job_id} did not finish")

    # -- auth
    def test_auth(self):
        for key in (None, "wrong", KEY + "x", ""):
            code, body, _ = self.req("GET", "/v1/status", key=key)
            self.assertEqual((code, body), (404, None), key)
        code, body, _ = self.req("GET", "/v1/status", key=None, headers={"Authorization": f"Basic {KEY}"})
        self.assertEqual(code, 404)
        code, body, _ = self.req("GET", "/v1/nope", key=None)
        self.assertEqual((code, body), (404, None))   # no key: unknown path and known path look the same
        code, body, _ = self.req("POST", "/v1/stop", key="wrong")
        self.assertEqual(code, 404)
        self.assertEqual(self.mutations(), [])
        code, body, _ = self.req("GET", "/v1/agent")
        self.assertEqual(code, 200)
        self.assertEqual((body["contract"], body["busy"]), (1, False))
        self.assertEqual(self.req("GET", "/v1/nope")[0], 404)
        self.assertEqual(self.req("POST", "/v1/status")[0], 405)
        self.assertEqual(self.req("GET", "/v1/serve")[0], 405)

    def test_key_file_rules(self):
        loose = self.dir / "loose"
        loose.write_text(KEY)
        loose.chmod(0o640)
        with self.assertRaises(msa.ConfigError):
            msa.load_key(str(loose))
        short = self.dir / "short"
        short.write_text("tooshort")
        short.chmod(0o600)
        with self.assertRaises(msa.ConfigError):
            msa.load_key(str(short))
        creds = self.dir / "creds"
        creds.mkdir()
        (creds / msa.CREDENTIAL_NAME).write_text(KEY)
        os.environ["CREDENTIALS_DIRECTORY"] = str(creds)
        try:
            self.assertEqual(msa.load_key(""), KEY)
        finally:
            del os.environ["CREDENTIALS_DIRECTORY"]

    # -- reads
    def test_status(self):
        code, body, _ = self.req("GET", "/v1/status")
        self.assertEqual(code, 200)
        self.assertEqual(body, self.status)
        self.status.update(up=False)
        (self.dir / "status.json").write_text(json.dumps(self.status))
        self.assertEqual(self.req("GET", "/v1/status")[1]["phase"], "failed")

    def test_status_errors(self):
        self.touch("status-fails")
        code, body, _ = self.req("GET", "/v1/status")
        self.assertEqual(code, 502)
        self.assertIn("boom", body["output"])
        os.remove(self.dir / "status-fails")
        self.touch("status-broken")
        self.assertEqual(self.req("GET", "/v1/status")[0], 502)
        os.remove(self.dir / "status-broken")
        self.touch("slow")
        self.assertEqual(self.req("GET", "/v1/status")[0], 504)

    def test_presets(self):
        code, body, _ = self.req("GET", "/v1/presets")
        self.assertEqual(code, 200)
        self.assertEqual(body["presets"][0], {"name": "alpha", "catalog": "org/Alpha", "quant": "Q4",
                                              "container": "a", "running": True, "stageable": True})
        self.assertFalse(body["presets"][1]["stageable"])

    def test_held(self):
        code, body, _ = self.req("GET", "/v1/held")
        self.assertEqual(code, 200)
        self.assertEqual(body["held"], [{"repo": "org/Alpha", "revision": "abc123", "size": "120G"},
                                        {"repo": "org/Beta", "revision": "?", "size": "8.0K"}])

    # -- jobs
    def test_serve_follows_to_ready(self):
        code, body, res = self.req("POST", "/v1/serve", {"preset": "beta"})
        self.assertEqual(code, 202)
        job = body["job"]
        self.assertEqual(res.getheader("Location"), f"/v1/jobs/{job['id']}")
        self.assertEqual((job["action"], job["preset"], job["done"]), ("serve", "beta", False))
        job = self.wait_done(job["id"])
        self.assertEqual(job["phase"], "ready")
        self.assertEqual(job["status"]["loaded"], "beta")
        self.assertEqual(job["status"]["served"], "id-beta")
        self.assertIn("alpha -> beta", job["output"])
        self.assertIsNotNone(job["finished_at"])
        self.assertEqual(self.mutations(), [["beta"]])
        code, body, _ = self.req("GET", "/v1/jobs")
        self.assertEqual((body["active"], body["jobs"][0]["id"]), (None, job["id"]))

    def test_restart_and_rollback(self):
        job = self.wait_done(self.req("POST", "/v1/restart", {"preset": "alpha"})[1]["job"]["id"])
        self.assertEqual(job["phase"], "ready")
        job = self.wait_done(self.req("POST", "/v1/rollback")[1]["job"]["id"])
        self.assertEqual((job["phase"], job["preset"]), ("ready", None))
        self.assertEqual(self.mutations(), [["restart", "alpha"], ["rollback"]])

    def test_serve_wrong_preset_loaded_fails(self):
        self.touch("wrong")
        job = self.wait_done(self.req("POST", "/v1/serve", {"preset": "beta"})[1]["job"]["id"])
        self.assertEqual(job["phase"], "failed")
        self.assertIn("different loaded preset", job["note"])

    def test_box_refusal_fails_job(self):
        self.touch("refuse")
        job = self.wait_done(self.req("POST", "/v1/serve", {"preset": "alpha"})[1]["job"]["id"])
        self.assertEqual(job["phase"], "failed")
        self.assertIn("another serving operation", job["note"])

    def test_follow_timeout(self):
        self.touch("never-ready")
        job = self.wait_done(self.req("POST", "/v1/serve", {"preset": "beta", "timeout_s": 1})[1]["job"]["id"])
        self.assertEqual(job["phase"], "failed")
        self.assertIn("timed out", job["note"])

    def test_stage(self):
        job = self.wait_done(self.req("POST", "/v1/stage", {"preset": "alpha"})[1]["job"]["id"])
        self.assertEqual((job["phase"], job["note"]), ("staged", "staged: alpha"))
        self.touch("stage-fail")
        job = self.wait_done(self.req("POST", "/v1/stage", {"preset": "alpha"})[1]["job"]["id"])
        self.assertEqual(job["phase"], "failed")
        self.assertIn("archive is not mounted", job["note"])
        code, body, _ = self.req("POST", "/v1/stage", {"preset": "beta"})
        self.assertEqual(code, 422)   # no loader
        self.assertEqual(self.mutations(), [["stage", "alpha"], ["stage", "alpha"]])

    def test_stop(self):
        job = self.wait_done(self.req("POST", "/v1/stop", {})[1]["job"]["id"])
        self.assertEqual((job["phase"], job["note"], job["preset"]), ("stopped", "stopped alpha", None))

    def test_busy_409_and_reads_still_answer(self):
        self.touch("stage-sleep", "1.5")
        code, body, _ = self.req("POST", "/v1/stage", {"preset": "alpha"})
        self.assertEqual(code, 202)
        first = body["job"]["id"]
        for path, b in (("/v1/serve", {"preset": "alpha"}), ("/v1/stop", None), ("/v1/rollback", None)):
            code, body, _ = self.req("POST", path, b)
            self.assertEqual(code, 409, path)
            self.assertEqual(body["job"]["id"], first)
        self.assertEqual(self.req("GET", "/v1/status")[0], 200)
        self.assertEqual(self.req("GET", "/v1/agent")[1]["active_job"], first)
        self.assertEqual(self.wait_done(first)["phase"], "staged")
        self.assertEqual(self.req("POST", "/v1/stop")[0], 202)

    def test_cancel(self):
        self.touch("never-ready")
        job = self.req("POST", "/v1/serve", {"preset": "beta"})[1]["job"]
        code, body, _ = self.req("POST", f"/v1/jobs/{job['id']}/cancel")
        self.assertEqual((code, body["job"]["phase"], body["job"]["done"]), (200, "cancelled", True))
        self.assertEqual(self.req("POST", f"/v1/jobs/{job['id']}/cancel")[0], 409)
        self.assertEqual(self.req("GET", f"/v1/jobs/{job['id']}/cancel")[0], 405)
        self.assertEqual(self.req("GET", "/v1/jobs/" + "0" * 32)[0], 404)
        self.assertEqual(self.req("POST", "/v1/stop")[0], 202)   # the slot is free at once

    # -- bad input
    def test_bad_presets(self):
        for body in ({}, {"preset": ""}, {"preset": 5}, {"preset": "gamma"}, {"preset": "status"},
                     {"preset": "a" * 65}):
            code, res, _ = self.req("POST", "/v1/serve", body)
            self.assertEqual(code, 422, body)
        self.assertEqual(self.mutations(), [])

    def test_injection_attempts(self):
        marker = self.dir / "pwned"
        for preset in (f"alpha; touch {marker}", f"$(touch {marker})", f"`touch {marker}`",
                       "alpha\nstop", "alpha stop", "-h", "--wait", "../alpha", "alpha|stop",
                       "alpha&&stop", "alpha\x00", "ａlpha"):
            for path in ("/v1/serve", "/v1/stage", "/v1/restart"):
                code, _, _ = self.req("POST", path, {"preset": preset})
                self.assertEqual(code, 422, (path, preset))
        self.assertFalse(marker.exists())
        self.assertEqual(self.mutations(), [])

    def test_bad_bodies(self):
        self.assertEqual(self.req("POST", "/v1/serve", raw=b"{not json")[0], 400)
        self.assertEqual(self.req("POST", "/v1/serve", raw=b"[1,2]")[0], 400)
        self.assertEqual(self.req("POST", "/v1/serve", raw=b"{" + b" " * 5000 + b"}")[0], 400)
        for t in ("10", -1, 0, True, 1.5):
            self.assertEqual(self.req("POST", "/v1/serve", {"preset": "alpha", "timeout_s": t})[0], 400, t)
        job = self.req("POST", "/v1/stop", {"timeout_s": 10 ** 9})[1]["job"]
        self.assertEqual(job["timeout_s"], self.config["max_timeout_s"])
        self.wait_done(job["id"])
        self.assertEqual(self.mutations(), [["stop"]])


if __name__ == "__main__":
    unittest.main()
