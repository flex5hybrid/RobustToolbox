import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

from lab import percentiles, summarize
from phases import shares
from matrix import cases, comparison, evaluate, valid_transport


class Tests(unittest.TestCase):
    def test_nearest_rank(self):
        self.assertEqual(percentiles(list(range(101, 0, -1)))["p99"], 100)
        self.assertEqual(percentiles([17])["p99"], 17)

    def test_counters_use_only_bracketed_work(self):
        with TemporaryDirectory() as folder:
            out = Path(folder)
            (out/"manifest.json").write_text("{}")
            (out/"server.csv").write_text(
                "run_id,process,player_id,tick,frame,phase,start_us,duration_us,bytes,value\n"
                "x,server,0,1,0,tick,0,10,,0\n"
                "x,server,0,1,0,allocated_bytes,1,0,100,100\n"
                "x,server,0,1,0,cpu_us,2,0,,50\n"
                "x,server,0,2,0,tick,100,10,,0\n"
                "x,server,0,3,0,tick,200,10,,0\n"
                "x,server,0,3,0,allocated_bytes,201,0,200,200\n"
                "x,server,0,3,0,cpu_us,202,0,,150\n"
                "x,server,0,4,0,tick,300,10,,0\n")
            result = summarize(out, 0, 1)
            self.assertEqual(result["server_bytes_per_tick"], 50)
            self.assertEqual(result["server_cpu_core_pct"], 50)

    def test_phase_share_excludes_warmup_and_averages_per_tick(self):
        with TemporaryDirectory() as folder:
            out = Path(folder)
            (out/"manifest.json").write_text('{"warm":1, "seconds":2}')
            (out/"events.csv").write_text(
                "run_id,process,player_id,tick,frame,phase,start_us,duration_us,bytes,value\n"
                "x,server,0,1,0,tick,0,100,,0\n"
                "x,server,0,2,0,tick,1000000,40,,0\n"
                "x,server,0,3,0,tick,2000000,60,,0\n"
                "x,server,0,3,0,broadcast,2000001,30,,0\n"
                "x,server,0,4,0,tick,3000000,50,,0\n")
            rows = {r[4]: r[5:] for r in shares(out)}
            self.assertEqual(rows["broadcast"], (1, 30, 15, 30))
            self.assertEqual(rows["tick"], (2, 100, 50, 100))

    def test_bad_heap_estimate_invalidates_window(self):
        with TemporaryDirectory() as folder:
            out = Path(folder)
            (out/"manifest.json").write_text("{}")
            (out/"server.csv").write_text(
                "run_id,process,player_id,tick,frame,phase,start_us,duration_us,bytes,value\n"
                "x,server,0,1,0,tick,0,10,,0\n"
                "x,server,0,7200,0,retained_bytes,60000000,0,-12,-12\n"
                "x,server,0,14400,0,retained_bytes,120000000,0,250,250\n"
                "x,server,0,420000,0,retained_bytes,3500000000,0,300,300\n")
            result = summarize(out, 0, 3600)
            self.assertEqual(result["invalid_memory_samples"], {"server.retained_bytes": 1})
            self.assertNotIn("retained_bytes_windows", result)
            self.assertEqual(result["server.retained_bytes"]["n"], 2)
            self.assertFalse(valid_transport(result))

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
