from pathlib import Path
import socket
import tempfile
import time
import unittest

from network import LoopbackLink, describe, network_summary, relay_columns, trace_columns
from network_matrix import validate
from profiles import expand_profiles


class NetworkTest(unittest.TestCase):
    def test_ab_uses_identical_engine_settings(self):
        modes = {"off": {}, "on": {}}
        with self.assertRaisesRegex(ValueError, "duplicate effective profile"):
            expand_profiles(modes)
        expanded = expand_profiles(modes, allow_identical=True)
        self.assertEqual(expanded["off"], expanded["on"])

    def test_summary_distinguishes_zero_and_missing(self):
        self.assertEqual(describe([]), {"count": 0, "mean": None, "p50": None, "p95": None,
                                        "p99": None, "max": None})
        self.assertEqual(describe([0, 10]), {"count": 2, "mean": 5, "p50": 5,
                                             "p95": 9.5, "p99": 9.9, "max": 10})

    def test_loss_and_throughput_use_different_denominators(self):
        events = [(100, "tx", "drop", 20, 100, 0), (101, "tx", "accept", 30, 101, 0),
                  (102, "tx", "sent", 30, 101, 101),
                  (1_000_000_101, "rx", "accept", 20, 1_000_000_101, 0),
                  (1_000_000_102, "rx", "sent", 20, 1_000_000_101, 1_000_000_101)]
        actual = relay_columns(events, 100, 1_500_000_100)
        self.assertEqual(actual["tx_relay_loss_total_pct"], [50])
        self.assertEqual(actual["rx_relay_loss_total_pct"], [0])
        self.assertEqual(actual["tx_udp_payload_bytes_per_s"], [30, 0])
        self.assertEqual(actual["rx_udp_payload_bytes_per_s"], [0, 40])
        self.assertEqual(actual["tx_relay_scheduling_late_ms"], [.000001])

    def test_relay_rejects_icmp_only_inside_measurement(self):
        event = (100, "rx", "icmp", 0, 100, 0)
        self.assertEqual(relay_columns([event], 0, 100)["rx_relay_loss_pct"], [])
        with self.assertRaisesRegex(ValueError, "unreachable"):
            relay_columns([event], 0, 101)

    def test_trace_window_zero_and_watermark(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "client-net.csv"
            path.write_text("frequency,1000\ntick,metric,value,cpu_us,allocated_bytes\n"
                            "1,gamestate_deserialize,111,12,0\n"
                            "10,gamestate_deserialize,6,0,0\n"
                            "11,gamestate_deserialize,5,-1,20\n"
                            "13,gc_gen0_total,1,-1,-1\n"
                            "14,gc_gen0_total,1,-1,-1\n"
                            "15,prediction_correction_units,0,-1,-1\n"
                            "16,prediction_correction_units,0.5,-1,-1\n"
                            "20,gamestate_deserialize,222,2,0\n"
                            "21,trace_heartbeat,8,-1,-1\n"
                            "22,incomplete", encoding="ascii")
            actual = trace_columns(path, "client", 10, 20, 1000)
            self.assertEqual(actual["gamestate_deserialize_elapsed_us"], [6, 5])
            self.assertEqual(actual["gamestate_deserialize_cpu_us"], [0])
            self.assertEqual(actual["gamestate_deserialize_allocated_bytes"], [0, 20])
            self.assertEqual(actual["gamestate_apply_elapsed_us"], [])
            self.assertEqual(actual["gc_gen0_delta_per_interval"], [0])
            self.assertEqual(actual["prediction_correction_detected"], [0, 1])
            with self.assertRaisesRegex(ValueError, "before the measurement"):
                trace_columns(path, "client", 10, 30, 1000)
            path.write_text(path.read_text().split("22,incomplete")[0] + "22,trace_overflow,1,-1,-1\n")
            with self.assertRaisesRegex(ValueError, "overflow"):
                trace_columns(path, "client", 10, 20, 1000)

    def test_rtt_filters_warmup_and_missing_samples(self):
        run = {"collection": {"timestamp_frequency": 1000},
               "timing": {"measure_start_tick": 1, "measure_end_tick": 1001},
               "samples": {"columns": {"phase": [0, 1, 1, 1, 1, 2], "rtt_ms": [10, 20, 23, -1, 42, 7]}}}
        report = network_summary(run, [(1_000_000, "tx", "accept", 10, 0, 0)], {})
        self.assertEqual(report["client_rtt_smoothed_ms"]["count"], 3)
        self.assertEqual(report["client_rtt_smoothed_adjacent_difference_ms"]["mean"], 3)
        self.assertEqual(report["client_prediction_depth_ticks"]["count"], 0)

    def test_udp_round_trip_and_delay(self):
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as server, \
                socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as client:
            server.bind(("127.0.0.1", 0))
            server.settimeout(2)
            client.settimeout(2)
            with LoopbackLink(server.getsockname()[1], 42, 8, 2, 0) as relay:
                client.sendto(b"state", ("127.0.0.1", relay.port))
                payload, sender = server.recvfrom(512)
                self.assertEqual(payload, b"state")
                server.sendto(b"ack", sender)
                self.assertEqual(client.recvfrom(512), (b"ack", ("127.0.0.1", relay.port)))
            forwarded = [event for event in relay.events if event[2] == "sent"]
            self.assertEqual([event[1] for event in forwarded], ["tx", "rx"])
            self.assertTrue(all(6e6 <= deadline - received <= 10e6 and tick >= deadline
                                for tick, _, _, _, received, deadline in forwarded))

    def test_udp_seeded_drop_sequence(self):
        def sample():
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as server, \
                    socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as client:
                server.bind(("127.0.0.1", 0))
                with LoopbackLink(server.getsockname()[1], 297, 1, 1, .25) as relay:
                    for _ in range(80):
                        client.sendto(b"x", ("127.0.0.1", relay.port))
                    deadline = time.monotonic() + 3
                    while time.monotonic() < deadline:
                        observed = [event[2] for event in relay.events if event[2] != "sent"]
                        if len(observed) >= 80:
                            break
                        time.sleep(.01)
            self.assertEqual(len(observed), 80)
            self.assertIn("drop", observed)
            self.assertIn("accept", observed)
            return observed

        self.assertEqual(sample(), sample())

    def test_validate_rejects_invalid_links(self):
        valid = {"schema": "rucm.perf.network-matrix/1", "seed": 42, "revisions": {"base": {}},
                 "links": {"test": {"latency_ms": 30, "jitter_ms": 10, "loss": .02}}}
        validate(valid)
        valid["links"]["test"]["loss"] = float("nan")
        with self.assertRaisesRegex(ValueError, "loss"):
            validate(valid)
