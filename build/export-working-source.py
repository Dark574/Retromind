#!/usr/bin/env python3
"""Overlay proposed source files on a disposable checkout, without changing either index."""

import argparse
import os
from pathlib import Path
import shutil
import stat
import subprocess


def files(repo, *args):
    return [os.fsdecode(name) for name in subprocess.check_output(
        ["git", "-C", repo, *args, "-z"]).split(b"\0") if name]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    options = parser.parse_args()
    source = options.source.resolve(strict=True)
    destination = options.destination.resolve(strict=True)
    scratch = Path(os.environ["RETROMIND_LOCAL_RUN_DIR"]).resolve(strict=True)
    if destination == source or not destination.is_relative_to(scratch) or destination == scratch:
        parser.error("destination must be a separate directory below RETROMIND_LOCAL_RUN_DIR")

    paths = sorted(set(files(source, "diff", "--name-only", "--diff-filter=ACMRT", "HEAD")) |
                   set(files(source, "ls-files", "--others", "--exclude-standard")))
    removed = sorted(set(files(source, "diff", "--name-only", "--diff-filter=D", "HEAD")))
    for name in [*paths, *removed]:
        if not (destination / name).parent.resolve().is_relative_to(destination):
            parser.error(f"destination parent escapes the test checkout: {name}")
    for name in paths:
        origin = source / name
        target = destination / name
        if not origin.parent.resolve().is_relative_to(source) or not stat.S_ISREG(origin.lstat().st_mode):
            parser.error(f"expected a regular source file: {name}")
        if target.is_symlink() or (target.exists() and not target.is_file()):
            parser.error(f"unsafe destination: {name}")
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(origin, target)
        print(f"copy\t{name}")
    for name in removed:
        (destination / name).unlink(missing_ok=True)
        print(f"remove\t{name}")


if __name__ == "__main__":
    main()
