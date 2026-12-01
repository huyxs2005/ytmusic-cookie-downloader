from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
FILES = ["ytmusic_downloader.py", "requirements.txt", "README.md", "desktop/YouTubeMusicDownloader.Desktop.csproj",
         "installer/DesktopExtractor.cs", "installer/DesktopLauncher.cs", "installer/package-desktop.py",
         "installer/bump-version.py"]


class BumpVersionTests(unittest.TestCase):
    def run_bump(self, folder, *args):
        result = subprocess.run([sys.executable, str(folder / "installer" / "bump-version.py"), *args],
                                capture_output=True, text=True, encoding="utf-8")
        self.assertEqual(result.returncode, 0, result.stderr)
        return dict(line.split("=", 1) for line in result.stdout.splitlines() if "=" in line)

    def copy_repo(self, folder):
        for name in FILES:
            (folder / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / name, folder / name)

    def test_patch_bump_with_newer_ytdlp_updates_every_version_reference(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            self.copy_repo(folder)
            old = self.run_bump(folder)["version"]
            major, minor, patch = (int(p) for p in old.split("."))
            expected = f"{major}.{minor}.{patch + 1}"
            out = self.run_bump(folder, "--patch", "--yt-dlp", "2099.1.2", "--notes", "--only-if-ytdlp-newer")
            self.assertEqual((out["changed"], out["version"], out["new_ytdlp"]), ("true", expected, "2099.1.2"))
            self.assertIn("yt-dlp[default]==2099.1.2", (folder / "requirements.txt").read_text(encoding="utf-8"))
            for name in FILES[:-1]:
                if name != "requirements.txt":
                    text = (folder / name).read_text(encoding="utf-8")
                    self.assertNotIn(old, text.replace(f"v{old}-", ""), name) if name != "README.md" else self.assertNotIn(f"v{old}", text)
            notes = (folder / "installer" / f"RELEASE_NOTES_v{expected}.md").read_text(encoding="utf-8")
            self.assertIn("2099.1.2", notes)

    def test_no_change_when_ytdlp_is_not_newer(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            self.copy_repo(folder)
            before = {name: (folder / name).read_bytes() for name in FILES}
            out = self.run_bump(folder, "--patch", "--yt-dlp", "2000.1.1", "--notes", "--only-if-ytdlp-newer")
            self.assertEqual(out["changed"], "false")
            self.assertEqual(before, {name: (folder / name).read_bytes() for name in FILES})


if __name__ == "__main__":
    unittest.main()
