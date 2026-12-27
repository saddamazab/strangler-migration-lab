"""Run three real Kestrel processes. Only Python's standard library is needed."""

from contextlib import contextmanager
from pathlib import Path
import json
import os
import re
import subprocess
import tempfile
import time
import unittest
import urllib.error
import urllib.request


class Service:
    def __init__(self, role, **settings):
        self.role = role
        self.url = 'http://127.0.0.1:0'
        self.settings = settings
        self.process = None

    def start(self, **overrides):
        with tempfile.TemporaryDirectory() as work:
            log = Path(work) / 'startup.log'
            env = {**os.environ, **self.settings, **overrides, 'APP_ROLE': self.role,
                   'Logging__LogLevel__Microsoft.Hosting.Lifetime': 'Information'}
            with log.open('w') as output:
                self.process = subprocess.Popen(
                    ['dotnet', 'bin/Release/net10.0/Migration.dll', '--urls', self.url],
                    stdout=output, stderr=subprocess.STDOUT, env=env)
                until = time.monotonic() + 35
                while time.monotonic() < until and self.process.poll() is None:
                    match = re.search(r'Now listening on: (http://127[.]0[.]0[.]1:[0-9]+)', log.read_text())
                    if match:
                        self.url = match[1]
                        return
                    time.sleep(.05)
                self.stop()
                raise RuntimeError(self.role + ' startup failed: ' + log.read_text()[-1000:])

    def stop(self):
        if self.process and self.process.poll() is None:
            self.process.terminate()
            try:
                self.process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                self.process.kill()
                self.process.wait()

    @contextmanager
    def offline(self):
        self.stop()
        try:
            yield
        finally:
            self.start()

    @contextmanager
    def trial(self):
        self.stop()
        try:
            self.start(PRICING_BUILD='trial')
            yield
        finally:
            self.stop()
            self.start()


class RolloutTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.legacy = Service('legacy')
        cls.pricing = Service('pricing', PRICING_BUILD='aligned')
        for service in (cls.legacy, cls.pricing):
            cls.addClassCleanup(service.stop)
            service.start()
        cls.edge = Service('edge', LEGACY_URL=cls.legacy.url, PRICING_URL=cls.pricing.url)
        cls.addClassCleanup(cls.edge.stop)
        cls.edge.start()

    def setUp(self):
        self.change('legacy')

    def call(self, path, status=200, method='GET', group=None):
        headers = {} if group is None else {'X-Demo-Group': group}
        request = urllib.request.Request(self.edge.url + path, method=method, headers=headers)
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        try:
            response = opener.open(request, timeout=8)
        except urllib.error.HTTPError as ex:
            response = ex
        with response:
            raw = response.read()
            self.assertEqual(response.status, status, path + ' ' + str(raw))
            return response.headers, json.loads(raw) if raw else None

    def status(self):
        return self.call('/rollout')[1]

    def change(self, mode, percent=0, expected=None, status=200):
        if expected is None:
            expected = self.status()['revision']
        path = f'/rollout/{mode}?expected={expected}&percent={percent}'
        return self.call(path, status, method='PUT')[1]

    def read(self, members=20, group='G-7', status=200):
        return self.call('/estimate/' + str(members), status, group=group)

    def shadow(self):
        self.change('shadow')
        for n in (19, 20, 21):
            headers, price = self.read(n)
            self.assertEqual(headers['X-Served-By'], 'legacy')
            if n == 20:
                self.assertEqual(price['annualHalalas'], 1_916_400)
        until = time.monotonic() + 10
        while time.monotonic() < until:
            window = self.status()
            if not window['pending']:
                return window
            time.sleep(.05)
        self.fail('Shadow queue did not settle')

    def canary(self, percent=10):
        self.assertTrue(self.shadow()['ready'])
        self.change('canary', percent)

    def test_trial_disagrees_at_twenty_and_cannot_be_promoted(self):
        with self.pricing.trial():
            window = self.shadow()
            self.assertFalse(window['ready'])
            self.assertEqual(window['matchedBoundaries'], [19, 21])
            self.assertEqual(window['firstDifference']['extracted']['annualHalalas'], 2_028_240)
            self.change('canary', 10, status=409)
        self.assertTrue(self.shadow()['ready'])

    def test_rollout_rejects_stale_or_invalid_controls(self):
        old = self.status()['revision']
        self.change('canary', 100, status=409)
        self.change('shadow')
        self.change('legacy', expected=old, status=409)
        self.change('canary', 10, status=409)
        self.change('canary', 101, status=400)
        self.change('legacy', 1, status=400)
        self.assertEqual(self.status()['mode'], 'shadow')

    def test_sticky_cohorts_and_rollback(self):
        self.canary()
        for _ in range(2):
            a, first = self.read(group='G-7')
            b, second = self.read(group='G-1')
            self.assertEqual((a['X-Bucket'], a['X-Served-By']), ('4', 'pricing'))
            self.assertEqual((b['X-Bucket'], b['X-Served-By']), ('70', 'legacy'))
            self.assertEqual(first, second)
        self.change('canary', 100)
        self.assertEqual(self.read(group='G-1')[0]['X-Served-By'], 'pricing')
        self.change('legacy')
        self.assertEqual(self.read()[0]['X-Served-By'], 'legacy')

    def test_candidate_outage_and_recovery(self):
        self.canary()
        with self.pricing.offline():
            headers, price = self.read()
            self.assertEqual(headers['X-Fallback'], 'unavailable')
            self.assertEqual(headers['X-Served-By'], 'legacy')
            self.assertEqual(price['annualHalalas'], 1_916_400)
            self.assertEqual(self.status()['fallbacks'], 1)
        self.assertEqual(self.read()[0]['X-Served-By'], 'pricing')

    def test_unapproved_replacement_falls_back(self):
        self.canary()
        with self.pricing.trial():
            headers, price = self.read()
            self.assertEqual(headers['X-Fallback'], 'build-changed')
            self.assertEqual(price['annualHalalas'], 1_916_400)

    def test_full_cutover_preserves_valid_declines_without_legacy(self):
        self.canary(100)
        with self.legacy.offline():
            headers, price = self.read(101)
            self.assertEqual(headers['X-Served-By'], 'pricing')
            self.assertEqual(price, {'eligible': False, 'annualHalalas': None, 'currency': 'SAR'})
            self.assertEqual(self.read(100)[1]['annualHalalas'], 9_582_000)
            self.change('legacy')
            self.read(status=503)

    def test_shadow_failure_is_visible_and_blocks_promotion(self):
        with self.pricing.offline():
            window = self.shadow()
            self.assertEqual(window['faults'], 3)
            self.assertFalse(window['ready'])
            self.change('canary', 10, status=409)

    def test_no_price_when_both_services_are_down(self):
        self.canary()
        with self.pricing.offline(), self.legacy.offline():
            self.read(status=503)

    def test_input_bounds_and_required_cohort(self):
        self.read(0, status=400)
        self.read(501, status=400)
        self.read(group=None, status=400)
        self.read(group='bad key', status=400)
        self.assertEqual(self.read(1)[1]['annualHalalas'], 101_412)


if __name__ == '__main__':
    unittest.main(verbosity=2)
