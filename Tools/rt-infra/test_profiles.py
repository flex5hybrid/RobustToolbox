from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
import tempfile
from threading import Thread
import unittest
from unittest.mock import patch
import uuid

from profiles import (DEFAULTS, command, digest, expand_profiles, make_floor, prepare_scenario,
                      profile_summary, read_json, repeat_order, uploader, validate_capture,
                      verify_captures, verify_conditions, verify_scene, visible_load, write_comparison)


class ProfileTests(unittest.TestCase):
    def test_default_profiles_and_rotation(self):
        manifest = read_json(Path(__file__).with_name("profiles.windows.json"))
        profiles = expand_profiles(manifest["profiles"])
        self.assertEqual(profiles["A"], DEFAULTS)
        self.assertEqual(len(DEFAULTS), 15)
        self.assertEqual(sum(bool(value) for value in profiles["B"].values()), 3)
        self.assertEqual(sum(bool(value) for value in profiles["C"].values()), 6)
        self.assertFalse(profiles["C"]["rtinfra.compact_state_history"])
        self.assertEqual([repeat_order(list(profiles), i) for i in range(3)],
                         [list("ABC"), list("BCA"), list("CAB")])

    def test_invalid_profiles_fail_before_launch(self):
        for profiles in (
            {"Stock": {}}, {"A": {}, "a": {}}, {"A": {}, "B": {}},
            {"A": {"rtcoa.sprite_batch_mode": True}}, {"A": {"unknown": False}},
            {"A": {"rtinfra.persistent_render_world": True}},
            {"A": {"rtinfra.direct_pose_rows": True}},
        ):
            with self.subTest(profiles=profiles), self.assertRaises(ValueError):
                expand_profiles(profiles)

    def test_pilot_scenario_and_argument_boundaries(self):
        source = Path(__file__).with_name("scene-scaling.json")
        pilot = prepare_scenario(source, True)
        campaign = prepare_scenario(source, False)
        self.assertEqual(pilot["params"], campaign["params"])
        self.assertEqual(pilot["setup"], campaign["setup"])
        self.assertEqual(pilot["setup"][1], {"server": "aghost"})
        self.assertEqual(pilot["setup"][4], {"server": "tp 0 0 900"})
        self.assertLess(pilot["measure_s"], campaign["measure_s"])
        self.assertNotEqual(pilot["id"], campaign["id"])
        self.assertEqual(command("C:/A B/game.exe", [], {"x": False, "y": "a b"}),
                         ["C:/A B/game.exe", "--cvar", "x=false", "--cvar", "y=a b"])

    def test_scene_fixture_and_server_entity_evidence(self):
        with tempfile.TemporaryDirectory() as directory:
            floor = Path(directory) / "floor.yml"
            make_floor(floor)
            fixture = floor.read_text()
            self.assertEqual(fixture.count("          version: 6"), 16)
            scenario = {"params": {"sprites": 2}, "setup": [
                {"place": {"proto": "CMChair", "count_param": "sprites"}},
            ]}
            with self.assertRaisesRegex(ValueError, "prototype counts"):
                verify_scene(floor, scenario)
            chairs = '- proto: CMChair\n  entities:\n' + ''.join(
                f'  - uid: {uid}\n    components:\n    - type: Transform\n      pos: {uid},0\n'
                for uid in (2, 3)
            )
            floor.write_text(fixture + chairs)
            evidence = verify_scene(floor, scenario)
            self.assertEqual(evidence["observed_prototypes"], {"CMChair": 2})
            floor.write_text(fixture + chairs.replace("pos: 2,0", "pos: 0,0"))
            self.assertNotEqual(verify_scene(floor, scenario)["layout_sha256"], evidence["layout_sha256"])

    def test_recorder_validation(self):
        scenario = prepare_scenario(Path(__file__).with_name("scene-scaling.json"), True)
        run_id = str(uuid.uuid4())
        expected = {"build": {"engine_commit": "engine", "content_commit": "content", "build_label": "profile"},
                    "run_id": run_id, "session_id": "session", "repetition": 1}
        run = expected | {
            "schema": "rucm.perf.run/1",
            "status": {"complete": True, "gpu_dropped_frames": 0},
            "collection": {"instrumentation_version": "1.3.0", "mode": "basic", "counters": {}},
            "scenario": {"id": scenario["id"], "params": scenario["params"], "config_sha256": "sha"},
            "timing": {"warmup_s": 5, "measure_s": 10, "actual_measure_s": 10},
            "graphics": scenario["client_cvars"].copy(),
            "engine_options": {key: str(value) for key, value in DEFAULTS.items()},
            "environment": {"framebuffer_width": 1280, "framebuffer_height": 720,
                            "graphics_backend": {"gl_renderer": "fixture"}},
            "frames": {"count": 40, "columns": {"phase": [1] * 40, "gpu_us": [1] * 40,
                       "frame_us": [2] * 40, "sprites_drawn": [200] * 40, "lights": [3] * 40,
                       "occluders": [4] * 40}},
            "samples": {"count": 0, "columns": {"phase": []}},
        }
        minimum = {"gpu_coverage": .95, "sprites_drawn": 100, "lights": 1, "occluders": 1}
        measured = profile_summary(run)
        validate_capture(run, expected, "sha", scenario, DEFAULTS, measured, minimum)
        run["collection"]["instrumentation_version"] = "1.2.0"
        validate_capture(run, expected, "sha", scenario, DEFAULTS, measured, minimum)
        with self.assertRaisesRegex(ValueError, "coverage"):
            validate_capture(run, expected, "sha", scenario, DEFAULTS, measured | {"gpu_coverage": .5}, minimum)
        with self.assertRaisesRegex(ValueError, "renderer"):
            validate_capture(run, expected, "sha", scenario, DEFAULTS, measured,
                             minimum | {"renderer_contains": "RTX 3060 Ti"})
        run["engine_options"].pop("rtinfra.sprite_pose_index")
        with self.assertRaisesRegex(ValueError, "CVar mismatch"):
            validate_capture(run, expected, "sha", scenario, DEFAULTS, measured, minimum)
        persistent = DEFAULTS | {"rtcoa.sprite_render_world": True,
                                 "rtinfra.sprite_snapshot_jobs": True,
                                 "rtinfra.persistent_render_world": True}
        run["engine_options"] = {key: str(value) for key, value in persistent.items()}
        run["frames"]["columns"]["sprite_snapshot_us"] = [10] * 40
        run["frames"]["columns"]["sprite_projections_updated"] = [600] * 40
        validate_capture(run, expected, "sha", scenario, persistent, profile_summary(run), minimum)

    def test_comparison_keeps_unavailable_values_blank(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory)
            write_comparison(output, [{"profile": "A", "frame_p50_ms": 4, "gpu_p95_ms": None},
                                      {"profile": "B", "frame_p50_ms": 3, "gpu_p95_ms": None}], ["A", "B"])
            report = (output / "comparison.csv").read_text()
            self.assertIn("frame_p50_ms,B,3,-25.0", report)
            self.assertIn("gpu_p95_ms,A,,", report)
            self.assertTrue((output / "comparison.html").is_file())

    def test_capture_hash_must_match_recorder(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            run_id = str(uuid.uuid4())
            image = folder / f"{run_id}.final.png"
            image.write_bytes(b"image fixture")
            sha = digest(image)
            run = {"run_id": run_id, "captures": [{"name": "final", "file": image.name, "sha256": sha}]}
            self.assertEqual(verify_captures(folder, run), {image.name: sha})
            image.write_bytes(b"changed fixture")
            with self.assertRaisesRegex(ValueError, "recorder digest"):
                verify_captures(folder, run)

    def test_visible_load_compares_camera_time_segments(self):
        def capture(dense):
            times = [0, 2, 4, 6, 8] + dense
            times.sort()
            return {"timing": {"measure_s": 10}, "frames": {"columns": {
                "t_us": [round(t * 1_000_000) for t in times], "phase": [1] * len(times),
                "sprites_drawn": [100] * len(times), "lights": [5] * len(times),
                "occluders": [18 if t < 2 or t >= 8 else 36 for t in times],
            }}}
        first = visible_load(capture([.1, .2, .3, .4]))
        second = visible_load(capture([2.1, 2.2, 2.3, 2.4]))
        verify_conditions({}, {}, first, second, "fixture")
        second["occluders"][0] = 36
        with self.assertRaisesRegex(ValueError, "time segment 1"):
            verify_conditions({}, {}, first, second, "fixture")

    def test_upload_requires_explicit_loopback_origin(self):
        for url in ("https://example.com", "http://127.0.0.1@example.com", "http://127.0.0.1/path"):
            with self.assertRaisesRegex(ValueError, "loopback"):
                uploader(url)

    def test_upload_sends_original_gzip_and_capture_with_api_key(self):
        requests = []

        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):
                body = self.rfile.read(int(self.headers["Content-Length"]))
                requests.append((self.path, self.headers["X-Api-Key"], body))
                self.send_response(201)
                self.end_headers()

            def log_message(self, *_):
                pass

        with HTTPServer(("127.0.0.1", 0), Handler) as server, tempfile.TemporaryDirectory() as directory:
            worker = Thread(target=server.handle_request, daemon=True)
            worker.start()
            folder = Path(directory)
            raw = folder / "00000000-0000-0000-0000-000000000000.json.gz"
            raw.write_bytes(b"\x1f\x8bfixture")
            raw.with_name(raw.name.split(".")[0] + ".final.png").write_bytes(b"png-fixture")
            with patch.dict("os.environ", {"PERFLAB_KEY": "fixture-key"}):
                uploader(f"http://127.0.0.1:{server.server_port}")(raw)
            worker.join(5)
        path, key, body = requests[0]
        self.assertEqual((path, key), ("/api/v1/runs", "fixture-key"))
        self.assertIn(b'name="result"', body)
        self.assertIn(raw.name.encode(), body)
        self.assertIn(b"\x1f\x8bfixture", body)
        self.assertIn(b'name="captures"', body)
        self.assertIn(b"png-fixture", body)


class PackedClientTests(unittest.TestCase):
    def test_packed_client_root(self):
        from profiles import PACKED_EMPTY, PACKED_ZIP, stage_packed_client
        with tempfile.TemporaryDirectory() as directory:
            stage = Path(directory) / "snapshot"
            for relative, name in (("bin/Content.Client", "Content.Client.exe"),
                                   ("RobustToolbox/Resources", "engine.txt"),
                                   ("Resources/Prototypes", "dev.yml")):
                (stage / relative).mkdir(parents=True)
                (stage / relative / name).write_text(name)
            pack = Path(directory) / "pack.zip"
            pack.write_bytes(b"zip")
            root = stage_packed_client(stage, pack)
            self.assertEqual((root / "bin/Content.Client/Content.Client.exe").read_text(), "Content.Client.exe")
            self.assertEqual((root / "RobustToolbox/Resources/engine.txt").read_text(), "engine.txt")
            for relative in PACKED_EMPTY:
                self.assertEqual(list((root / relative).iterdir()), [])
            self.assertEqual((root / PACKED_ZIP).read_bytes(), b"zip")
