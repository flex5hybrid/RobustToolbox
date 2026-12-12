import unittest

from simbench_equivalence import check, validate


class EvidenceTests(unittest.TestCase):
    def setUp(self):
        self.row = dict(scenario="idle", variant="base", rep=0, ticks=100, fingerprint_lag=0,
                        applied_states=100, applied_payload_bytes=1000,
                        state_hash="1"*16, lookup_hash="2"*16, wall_s=1, process_rss_bytes=10000,
                        boundary=dict(tick=101, simulation="3"*16, lookup="4"*16, visual="5"*16),
                        alloc_bytes_per_tick=100, total_ms=dict(p50=1, p95=2, p99=3),
                        server_step_ms=dict(p50=1))

    def test_requires_finite_observations(self):
        validate(self.row, "idle", "base", 0, 100, True)
        for change in (dict(ticks=99), dict(variant="cand"), dict(rep=False), dict(fingerprint_lag=1),
                       dict(alloc_bytes_per_tick=float("nan")), dict(wall_s=0), dict(boundary={}), dict(applied_states=0),
                       dict(process_rss_bytes=None), dict(lookup_hash="")):
            with self.subTest(change=change), self.assertRaises((ValueError, KeyError)):
                validate(self.row | change, "idle", "base", 0, 100, True)

    def test_r3_can_only_differ_after_interpolation(self):
        r3 = self.row | dict(variant="r3", state_hash="6"*16)
        self.assertTrue(check([self.row, r3], "equivalence", "idle"))
        for key in ("simulation", "lookup", "visual", "tick"):
            bad = r3 | dict(boundary=r3["boundary"] | {key: 123})
            self.assertFalse(check([self.row, bad], "equivalence", "idle"))

    def test_missing_reference_fails(self):
        with self.assertRaises(ValueError):
            check([self.row], "performance", "idle")

    def test_short_soak_fails(self):
        self.assertFalse(check([self.row], "stability", "idle"))


    def test_soak_requires_monotonic_progress(self):
        samples = [dict(seconds=i*10+0.1, rss=100, ticks=1+30*i, lastProcessed=1+30*i, heap=50)
                   for i in range(90)]
        long_run = self.row | dict(wall_s=901, stability=samples)
        self.assertTrue(check([long_run], "stability", "idle"))
        samples[30]["lastProcessed"] = samples[29]["lastProcessed"]
        self.assertFalse(check([long_run], "stability", "idle"))
