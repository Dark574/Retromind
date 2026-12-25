#!/usr/bin/env python3
"""List explicitly approved workspace candidates for one completed version."""

import argparse
from pathlib import Path
import os
import re
import stat


def identity(path):
    return path.lstat()


def inspect(path, device, mounts):
    def on_error(error):
        raise error

    for folder, directories, files in os.walk(path, followlinks=False, onerror=on_error):
        current = Path(folder)
        for name in [*directories, *files]:
            entry = current / name
            status = identity(entry)
            if name in {".keep", ".git"}:
                return f"protection marker {entry.relative_to(path)}"
            if entry in mounts or status.st_dev != device:
                return f"mount {entry.relative_to(path)}"
            if not (stat.S_ISDIR(status.st_mode) or stat.S_ISREG(status.st_mode)):
                return f"link or special file {entry.relative_to(path)}"
    return None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("version", help="exact completed release, for example 0.2.6-alpha")
    arguments = parser.parse_args()
    version = arguments.version
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9]+(?:[.-][A-Za-z0-9]+)*)?", version):
        parser.error("provide an exact release version")
    checkout = Path(__file__).resolve().parent.parent
    release = checkout / ".build-work" / "releases" / version
    if release.resolve() != release or not release.is_dir():
        parser.error("release workspace is missing or uses a symbolic link")
    if os.path.lexists(release / ".keep"):
        parser.error("release workspace is protected by .keep")
    completed = release / ".release-complete"
    manifest = release / ".cleanup-candidates"
    try:
        if not all(stat.S_ISREG(identity(path).st_mode) for path in (completed, manifest)):
            parser.error("completion marker and candidate list must be regular files")
        if completed.read_text().strip() != version:
            parser.error("release-complete marker must contain the selected version")
        names = [name.strip() for name in manifest.read_text().splitlines()
                 if name.strip() and not name.lstrip().startswith("#")]
    except OSError as error:
        parser.error(str(error))

    if not names or len(set(names)) != len(names) or not all(
        re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]*", name) for name in names
    ):
        parser.error("list each candidate once as a single immediate directory name")

    decode_mount = lambda s: re.sub(r"\\([0-7]{3})", lambda match: chr(int(match[1], 8)), s)
    mounts = {Path(decode_mount(line.split()[4])) for line in Path("/proc/self/mountinfo").read_text().splitlines()}
    if any(part in mounts for part in (release.parent.parent, release.parent, release)):
        parser.error("release workspace cannot be a mount point")
    device = identity(release).st_dev
    for name in names:
        path = release / name
        try:
            status = identity(path)
            reason = "expected a local directory"
            if stat.S_ISDIR(status.st_mode) and status.st_dev == device and path not in mounts:
                reason = inspect(path, device, mounts)
        except OSError as error:
            reason = str(error)
        relative = path.relative_to(checkout)
        if reason:
            print(f"keep\t{relative}\t{reason}")
        else:
            print(f"candidate\t{relative}")


if __name__ == "__main__":
    main()
