import tempfile
import unittest
from pathlib import Path

from matrix import hardware_summary, summarize, validate_result


class MatrixTests(unittest.TestCase):
    def test_warmup_and_unavailable_gpu_are_excluded(self):
        run = {
            "frames": {"columns": {
                "phase": [0, 1, 1, 2],
                "frame_us": [8000, 2000, 4000, 8000],
                "work_us": [2000, 900, 1100, 2000],
                "gpu_us": [8000, -1, 1500, 8000],
                "alloc_total_bytes": [10, 50, 70, 30],
                "sprites_queried": [1, 10, 20, 1],
                "sprite_query_us": [0, 2, 4, 0],
                "sprite_process_us": [0, 5, 10, 0],
                "sprite_sort_us": [0, 3, 6, 0],
                "sprite_snapshot_us": [0, 2, 4, 0],
            }},
            "samples": {"columns": {
                "phase": [0, 1, 1, 2],
                "working_set_bytes": [500, 50, 100, 500],
                "gc_pause_total_ms": [0, 20, 25, 500],
            }},
        }
        result = summarize(run)
        self.assertEqual(result["frames"], 2)
        self.assertEqual(result["frame_p50_ms"], 3)
        self.assertEqual(result["cpu_work_p50_ms"], 1)
        self.assertEqual(result["gpu_samples"], 1)
        self.assertEqual(result["gpu_p99_ms"], 1.5)
        self.assertEqual(result["allocated_bytes_per_frame"], 60)
        self.assertEqual(result["peak_sampled_working_set_bytes"], 100)
        self.assertEqual(result["gc_pause_ms_between_first_and_last_sample"], 5)
        self.assertEqual(result["sprite_preparation_ns_per_candidate"], 1000)
        self.assertEqual(result["sprite_snapshot_ns_per_candidate"], 200)

    def test_incomplete_and_mismatched_results_are_rejected(self):
        build = {"engine_commit": "engine", "build_label": "stock", "content_commit": "content"}
        run = {"schema": "rucm.perf.run/1", "status": {"complete": False},
               "build": build, "scenario": {"config_sha256": "scenario"}}
        with self.assertRaises(ValueError):
            validate_result(run, build, "scenario")
        run["status"]["complete"] = True
        validate_result(run, build, "scenario")
        with self.assertRaises(ValueError):
            validate_result(run, build, "other")

    def test_unavailable_and_multiplexed_counters_remain_missing(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "perf.txt"
            path.write_text("20000;;instructions;110;100.00\n10000;;cycles;110;100.00\n"
                            "100;;l1-cache;110;99.90\n<not supported>;;l2-cache;0;0.00\n"
                            "200;;l3-cache;65;59.10\n")
            result = hardware_summary(path, {"cycles": "cycles", "instructions": "instructions",
                                             "l1d_misses": "l1-cache", "l2_misses": "l2-cache",
                                             "l3_misses": "l3-cache"})
            self.assertEqual(result["ipc"], 2)
            self.assertEqual(result["l1d_mpki"], 5)
            self.assertIsNone(result["l2_mpki"])
            self.assertIsNone(result["l3_mpki"])
            self.assertIsNone(result["memory_stall_cycles"])


if __name__ == "__main__":
    unittest.main()
