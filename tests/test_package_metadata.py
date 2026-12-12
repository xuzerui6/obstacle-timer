from pathlib import Path
import plistlib
import shutil
import subprocess
import sys
import tempfile
import unittest
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]


class PackageMetadataTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def test_source_version_and_override(self):
        script = self.root / "scripts/package-source.py"
        script.parent.mkdir()
        shutil.copyfile(ROOT / "scripts/package-source.py", script)
        project = self.root / "src/ObstacleTimer.Desktop/ObstacleTimer.Desktop.csproj"
        project.parent.mkdir(parents=True)
        project.write_text("<Project><PropertyGroup><Version>1.2.34</Version></PropertyGroup></Project>")
        for args, expected in [([], "artifacts/ObstacleTimer-1.2.34-source.zip"),
                               (["--output", "custom.zip"], "custom.zip")]:
            subprocess.run([sys.executable, script, *args], cwd=self.root, check=True)
            with ZipFile(self.root / expected) as archive:
                self.assertIn("obstacle-timer/src/ObstacleTimer.Desktop/ObstacleTimer.Desktop.csproj",
                              archive.namelist())

    def test_ipa_notes_require_both_fields(self):
        ipa = self.root / "test.ipa"
        notes = self.root / "READ-BEFORE-INSTALL.txt"
        for build in (None, "", "52"):
            info = {"CFBundleShortVersionString": "1.2.3"}
            if build is not None:
                info["CFBundleVersion"] = build
            with ZipFile(ipa, "w") as archive:
                archive.writestr("Payload/Native120Probe.app/Info.plist",
                                 plistlib.dumps(info, fmt=plistlib.FMT_BINARY))
            result = subprocess.run([sys.executable, ROOT / "scripts/ipa-notes.py", ipa],
                                    capture_output=True)
            if build:
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertIn("v1.2.3 (build 52)", notes.read_text(encoding="utf-8"))
            else:
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(notes.exists())
