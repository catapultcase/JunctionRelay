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

"""Offline checks: a stale ready state cannot mask downtime; mutations share a lock; stop leaves a
state the next serve works from; a box has any number of workers."""
import fcntl
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

SCRIPT = Path(__file__).with_name('swap.sh')

class SwapState(unittest.TestCase):
    def test_stale_ready_and_lock(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            swap = root / 'swap'
            swap.mkdir()
            (swap / 'profiles').write_text('fixture|fixture||./start.sh|||fixture-container\n')
            (swap / 'state.json').write_text('{"phase":"ready"}')
            bindir = root / 'bin'
            bindir.mkdir()
            for name, content in {'docker': '#!/bin/sh\nexit 0\n',
                                  'curl': '#!/bin/sh\necho 503\n'}.items():
                path = bindir / name
                path.write_text(content)
                path.chmod(0o755)
            env = dict(os.environ, SERVING_ROOT=str(root), SERVING_CONF=str(root / 'absent'),
                       PATH=str(bindir) + ':' + os.environ['PATH'])
            before = (swap / 'state.json').read_bytes()
            result = subprocess.run(['bash', str(SCRIPT), 'status'], env=env, capture_output=True, text=True, check=True)
            self.assertEqual(json.loads(result.stdout)['phase'], 'failed')
            self.assertEqual((swap / 'state.json').read_bytes(), before)
            with (swap / 'mutation.lock').open('w') as lock:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                result = subprocess.run(['bash', str(SCRIPT), 'stop'], env=env, capture_output=True, text=True)
                self.assertEqual(result.returncode, 1)
                self.assertIn('another serving operation', result.stderr)
    def test_status_reports_running_image(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            swap = root / 'swap'
            swap.mkdir()
            (swap / 'profiles').write_text('fixture|fixture||./start.sh|||fixture-container\n')
            bindir = root / 'bin'
            bindir.mkdir()
            docker = ('#!/bin/sh\ncase "$1" in\n  ps) echo fixture-container ;;\n'
                      '  inspect) echo engine-repo:tag-new ;;\nesac\n')
            for name, content in {'docker': docker, 'curl': '#!/bin/sh\necho 200\n'}.items():
                path = bindir / name
                path.write_text(content)
                path.chmod(0o755)
            env = dict(os.environ, SERVING_ROOT=str(root), SERVING_CONF=str(root / 'absent'),
                       PATH=str(bindir) + ':' + os.environ['PATH'])
            result = subprocess.run(['bash', str(SCRIPT), 'status'], env=env, capture_output=True, text=True, check=True)
            status = json.loads(result.stdout)
            self.assertEqual(status['loaded'], 'fixture')
            self.assertEqual(status['image'], 'engine-repo:tag-new')

    def fixture(self, root, workers=None):
        """A box with one preset whose container 'runs' while the file `running` exists."""
        swap = root / 'swap'
        swap.mkdir()
        (swap / 'profiles').write_text('fixture|fixture||./start.sh|load.sh||fixture-container\n')
        recipe = root / 'fixture'
        recipe.mkdir()
        (root / 'load.sh').write_text('#!/bin/sh\nexit 0\n')
        running = root / 'running'
        scripts = {recipe / 'start.sh': f'#!/bin/sh\ntouch {running}\n',
                   recipe / 'stop.sh': f'#!/bin/sh\nrm -f {running}\n'}
        bindir = root / 'bin'
        bindir.mkdir()
        scripts[bindir / 'docker'] = f'#!/bin/sh\n[ "$1" = ps ] && [ -e {running} ] && echo fixture-container\nexit 0\n'
        scripts[bindir / 'curl'] = f'#!/bin/sh\n[ -e {running} ] && echo 200 || echo 503\n'
        # the serve runs in tmux on a real box; here it runs at once
        scripts[bindir / 'tmux'] = '#!/bin/sh\ncase "$1" in new-session) shift 4; sh -c "$1" ;; has-session) exit 1 ;; esac\nexit 0\n'
        scripts[bindir / 'df'] = '#!/bin/sh\nprintf "Avail\\n100G\\n"\n'
        scripts[bindir / 'ping'] = '#!/bin/sh\nexit 0\n'
        scripts[bindir / 'mountpoint'] = '#!/bin/sh\nexit 0\n'
        scripts[bindir / 'ssh'] = f'#!/bin/sh\nprintf "%s\\n" "$*" >> {root}/ssh.log\nexit 0\n'
        scripts[bindir / 'sleep'] = '#!/bin/sh\nexec /bin/sleep 0.1\n'
        for path, content in scripts.items():
            path.write_text(content)
            path.chmod(0o755)
        env = dict(os.environ, SERVING_ROOT=str(root), SERVING_CONF=str(root / 'absent'),
                   SERVING_BOOT_CONF=str(root / 'boot.conf'), PATH=str(bindir) + ':' + os.environ['PATH'])
        if workers is not None:
            env['SERVING_WORKERS'] = workers
        return env, swap, running

    def run_swap(self, env, *args):
        return subprocess.run(['bash', str(SCRIPT), *args], env=env, capture_output=True, text=True)

    def test_stop_then_serve_again(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            env, swap, running = self.fixture(root, workers='')
            running.touch()
            (swap / 'state.json').write_text('{"phase":"ready","target":"fixture"}')
            result = self.run_swap(env, 'stop')
            self.assertEqual((result.returncode, result.stdout.strip()), (0, 'stopped fixture'), result.stderr)
            self.assertFalse(running.exists())
            state = json.loads((swap / 'state.json').read_text())
            self.assertEqual((state['phase'], state['last_good']), ('stopped', 'fixture'))
            status = json.loads(self.run_swap(env, 'status').stdout)
            self.assertEqual((status['phase'], status['loaded'], status['up']), ('stopped', '', False))
            # stopping a stopped box is not an error, and the state stays sane
            again = self.run_swap(env, 'stop')
            self.assertEqual(again.returncode, 0, again.stderr)
            self.assertIn('nothing', again.stdout)
            self.assertEqual(json.loads((swap / 'state.json').read_text())['phase'], 'stopped')
            # a later serve works from the stopped state
            result = self.run_swap(env, '--wait', 'fixture')
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn('ready: fixture', result.stdout)
            status = json.loads(self.run_swap(env, 'status').stdout)
            self.assertEqual((status['phase'], status['loaded'], status['up']), ('ready', 'fixture', True))

    def test_stop_refuses_to_lie(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            env, swap, running = self.fixture(root, workers='')
            running.touch()
            (root / 'fixture' / 'stop.sh').write_text('#!/bin/sh\nexit 0\n')   # says it stopped; did not
            result = self.run_swap(env, 'stop')
            self.assertEqual(result.returncode, 1)
            self.assertIn('still runs', result.stderr)
            self.assertFalse((swap / 'state.json').exists())

    def test_any_number_of_workers(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            # no worker list at all: a cluster that lost its conf must not load head-only
            env, swap, running = self.fixture(root)
            result = self.run_swap(env, 'stage', 'fixture')
            self.assertEqual(result.returncode, 1)
            self.assertIn('no SIBLING', result.stderr)
            # the boot conf's line: one worker, as before
            (root / 'boot.conf').write_text('SIBLING="w1"\n')
            self.assertIn('ssh w1 bash', self.run_swap(env, 'plan', 'fixture').stdout)
            # several, in the conf or in SERVING_WORKERS
            (root / 'boot.conf').write_text('SIBLING="w1 w2,w3"\n')
            plan = self.run_swap(env, 'plan', 'fixture').stdout
            self.assertEqual([l.split()[3] for l in plan.splitlines() if l.startswith('stage work:')], ['w1', 'w2', 'w3'])
            result = self.run_swap(env, 'stage', 'fixture')
            self.assertEqual(result.returncode, 0, result.stderr)
            staged = (root / 'ssh.log').read_text().splitlines()
            self.assertEqual([l.split()[3] for l in staged], ['w1', 'w2', 'w3'])
            # none: a box that is alone says so
            env['SERVING_WORKERS'] = ''
            (root / 'ssh.log').unlink()
            result = self.run_swap(env, 'stage', 'fixture')
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertFalse((root / 'ssh.log').exists())
            self.assertNotIn('stage work:', self.run_swap(env, 'plan', 'fixture').stdout)

if __name__ == '__main__':
    unittest.main()
