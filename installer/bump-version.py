"""Bump the app version everywhere it appears, optionally pinning a newer yt-dlp.

Examples:
  python installer/bump-version.py 2.3.0
  python installer/bump-version.py --patch --yt-dlp latest --notes   (what the auto-update workflow runs)

Prints key=value lines (and appends them to $GITHUB_OUTPUT when set): changed, version, old_ytdlp, new_ytdlp.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
YTDLP_PIN = re.compile(r"^(yt-dlp\[default\]==)(\S+)(?=\r?$)", re.MULTILINE)


def read(path: str) -> str:
    # newline="" keeps each file's existing line endings.
    with open(ROOT / path, encoding="utf-8", newline="") as handle:
        return handle.read()


def write(path: str, text: str) -> None:
    (ROOT / path).write_bytes(text.encode("utf-8"))


def replace(path: str, pattern: str, replacement: str, count_expected: int | None = None) -> None:
    text = read(path)
    new, count = re.subn(pattern, replacement, text, flags=re.MULTILINE)
    if count == 0 or (count_expected is not None and count != count_expected):
        raise SystemExit(f"{path}: expected {count_expected or 'some'} matches for {pattern!r}, found {count}")
    write(path, new)


def current_version() -> str:
    match = re.search(r'^APP_VERSION = "([\d.]+)"', read("ytmusic_downloader.py"), re.MULTILINE)
    if not match:
        raise SystemExit("APP_VERSION not found in ytmusic_downloader.py")
    return match.group(1)


def pinned_ytdlp() -> str:
    match = YTDLP_PIN.search(read("requirements.txt"))
    if not match:
        raise SystemExit("yt-dlp[default]==… pin not found in requirements.txt")
    return match.group(2)


def latest_ytdlp() -> str:
    with urllib.request.urlopen("https://pypi.org/pypi/yt-dlp/json", timeout=30) as response:
        return json.load(response)["info"]["version"]


def version_key(version: str) -> tuple[int, ...]:
    return tuple(int(part) for part in re.findall(r"\d+", version))


def set_version(old: str, new: str) -> None:
    o = re.escape(old)
    replace("ytmusic_downloader.py", rf'^APP_VERSION = "{o}"', f'APP_VERSION = "{new}"', 1)
    replace("desktop/YouTubeMusicDownloader.Desktop.csproj", rf"<Version>{o}</Version>", f"<Version>{new}</Version>", 1)
    for path in ("installer/DesktopExtractor.cs", "installer/DesktopLauncher.cs"):
        replace(path, rf'"{o}\.0"', f'"{new}.0"', 2)
    replace("installer/package-desktop.py", rf'default="{o}"', f'default="{new}"', 1)
    replace("README.md", rf"v{o}\b", f"v{new}")
    replace("README.md", rf"--version {o}\b", f"--version {new}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("version", nargs="?", help="New app version, e.g. 2.3.0")
    parser.add_argument("--patch", action="store_true", help="Increase the patch number instead of giving a version")
    parser.add_argument("--yt-dlp", dest="ytdlp", help="Pin this yt-dlp version, or 'latest' for PyPI's newest stable")
    parser.add_argument("--notes", action="store_true", help="Write installer/RELEASE_NOTES_v<version>.md for a yt-dlp update")
    parser.add_argument("--only-if-ytdlp-newer", action="store_true", help="Change nothing unless yt-dlp is newer than the pin")
    args = parser.parse_args()

    old_version, old_ytdlp = current_version(), pinned_ytdlp()
    new_ytdlp = old_ytdlp
    if args.ytdlp:
        new_ytdlp = latest_ytdlp() if args.ytdlp == "latest" else args.ytdlp
        if not re.fullmatch(r"\d{4}\.\d{1,2}\.\d{1,2}(\.\d+)?", new_ytdlp):
            raise SystemExit(f"Unexpected yt-dlp version {new_ytdlp!r}")
    ytdlp_newer = version_key(new_ytdlp) > version_key(old_ytdlp)

    outputs = {"changed": "false", "version": old_version, "old_ytdlp": old_ytdlp, "new_ytdlp": new_ytdlp}
    if args.only_if_ytdlp_newer and not ytdlp_newer:
        print(f"yt-dlp {old_ytdlp} is already the newest ({new_ytdlp}); nothing to do.", file=sys.stderr)
    else:
        if args.patch:
            major, minor, patch = (int(p) for p in old_version.split("."))
            new_version = f"{major}.{minor}.{patch + 1}"
        elif args.version:
            if not re.fullmatch(r"\d+\.\d+\.\d+", args.version):
                raise SystemExit("Version must look like 2.3.0")
            new_version = args.version
        else:
            new_version = old_version
        if version_key(new_version) < version_key(old_version):
            raise SystemExit(f"{new_version} is older than {old_version}")
        if new_version != old_version:
            set_version(old_version, new_version)
        if ytdlp_newer:
            write("requirements.txt", YTDLP_PIN.sub(rf"\g<1>{new_ytdlp}", read("requirements.txt"), count=1))
        if args.notes:
            write(f"installer/RELEASE_NOTES_v{new_version}.md",
                  f"# YouTube Music Downloader v{new_version}\n\n"
                  f"- **Download engine updated:** yt-dlp {old_ytdlp} → {new_ytdlp}. "
                  "This keeps downloads working when YouTube changes how songs are delivered.\n\n"
                  "Released automatically after the test suite passed. "
                  "Use **Check for updates** in the app's sidebar to install it.\n")
        outputs.update(changed="true", version=new_version)

    lines = [f"{key}={value}" for key, value in outputs.items()]
    print("\n".join(lines))
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as handle:
            handle.write("\n".join(lines) + "\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
