import importlib.util
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import zipfile
from unittest.mock import patch


PACKAGER = Path(__file__).resolve().parents[1] / "package_client_build.py"


class ClientPackageTest(unittest.TestCase):
    def test_publish_preserves_existing_build_outputs(self):
        spec = importlib.util.spec_from_file_location("packager", PACKAGER)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        previous = os.getcwd()
        with tempfile.TemporaryDirectory() as work:
            os.chdir(work)
            try:
                Path("Resources").mkdir()
                Path("release").mkdir()
                Path("bin").mkdir()
                sentinel = Path("bin/running-server")
                sentinel.write_bytes(b"original")

                def publish(rid, target, output):
                    dest = Path(output).resolve()
                    self.assertIn(Path("release").resolve(), dest.parents)
                    dest.mkdir()
                    for name in ("Robust.Client.dll", "Robust.Client.deps.json", "Robust.Client.runtimeconfig.json"):
                        (dest / name).write_bytes(name.encode())

                with patch.object(module, "publish_client", side_effect=publish):
                    module.build_for_platform("linux-x64", skip_build=False)
                self.assertEqual(sentinel.read_bytes(), b"original")
                self.assertEqual(len(list(Path("release").iterdir())), 1)
            finally:
                os.chdir(previous)

    def test_retry_preserves_other_targets_and_last_complete_archive(self):
        with tempfile.TemporaryDirectory() as work:
            root = Path(work)
            resources = root / "Resources"
            resources.mkdir()
            payload = resources / "asset.txt"
            payload.write_bytes(b"first version")
            for rid in ("linux-x64", "osx-arm64"):
                publish = root / "bin" / "Client" / rid / "publish"
                publish.mkdir(parents=True)
                for name in ("Robust.Client.dll", "Robust.Client.runtimeconfig.json", "Robust.Client.deps.json"):
                    (publish / name).write_bytes(name.encode())

            bundle = root / "BuildFiles" / "Mac" / "Space Station 14.app" / "Contents" / "MacOS"
            bundle.mkdir(parents=True)
            (bundle / "SS14").write_bytes(b"launcher")

            def package(*rids, check=True):
                return subprocess.run([sys.executable, str(PACKAGER), "--skip-build", "-p", *rids],
                                      cwd=root, capture_output=True, check=check)

            package("linux-x64", "osx-arm64")
            linux = root / "release" / "Robust.Client_linux-x64.zip"
            mac = root / "release" / "Robust.Client_osx-arm64.zip"
            first = linux.read_bytes()
            first_mac = mac.read_bytes()
            with zipfile.ZipFile(mac) as archive:
                self.assertEqual(archive.read("Space Station 14.app/Contents/Resources/Resources/asset.txt"),
                                 b"first version")
                self.assertEqual(len(archive.namelist()), len(set(archive.namelist())))

            os.utime(payload, (1_500_000_000, 1_500_000_000))
            package("linux-x64")
            self.assertEqual(linux.read_bytes(), first)
            self.assertEqual(mac.read_bytes(), first_mac)

            resources.rename(root / "removed-resources")
            self.assertNotEqual(package("linux-x64", check=False).returncode, 0)
            self.assertEqual(linux.read_bytes(), first)
            self.assertEqual(mac.read_bytes(), first_mac)


if __name__ == "__main__":
    unittest.main()
