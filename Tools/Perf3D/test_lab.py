import unittest

from lab import percentiles
from matrix import cases, comparison, evaluate, valid_transport


class Tests(unittest.TestCase):
    def test_nearest_rank(self):
        self.assertEqual(percentiles(list(range(101, 0, -1)))["p99"], 100)
        self.assertEqual(percentiles([17])["p99"], 17)

    def test_zero_uses_absolute_change(self):
        self.assertEqual(comparison({"x": 0}, {"x": 3}, "x"), dict(a=0, b=3, delta=-3, pct=None))

    def test_loss_fails_even_with_good_timings(self):
        self.assertFalse(valid_transport({"client.input_dropped": {"n": 1}}))
        self.assertFalse(valid_transport({"load": {"sessions": [{"Gaps": 1}]}}))
        self.assertFalse(valid_transport({"load": {"sessions": [{"Gaps": 0, "Sequence": 8, "LastAck": 6}]}}))

    def test_noise_and_guardrails(self):
        def row(kind, change):
            return dict(type=kind, transport=True, budget=True,
                        metrics={"work": {"pct": change}, "wire_bytes_s": dict(a=100, b=102)})
        aa = [row("AA", 2) for _ in range(7)]
        ab = [row("AB", 11) for _ in range(7)]
        def status():
            return evaluate(aa+ab, "work", 7, False)["status"]
        self.assertEqual(status(), "numeric-pass")
        ab[0]["metrics"]["work"]["pct"] = -1
        self.assertEqual(status(), "numeric-pass")
        ab[1]["metrics"]["work"]["pct"] = -1
        self.assertEqual(status(), "failed")
        ab[1]["metrics"]["work"]["pct"] = 20
        for item in ab:
            item["metrics"]["wire_bytes_s"]["b"] = 106
        self.assertEqual(status(), "failed")
        aa[0]["metrics"]["work"]["pct"] = -5.01
        self.assertEqual(status(), "unstable")
        self.assertEqual(evaluate(aa+ab, "work", 7, True)["status"], "pilot")

    def test_coverage(self):
        self.assertEqual(len({name for name, *_ in cases()}), 32)


if __name__ == "__main__":
    unittest.main()
