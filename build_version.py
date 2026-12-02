"""Allocate a version for an explicitly requested macOS test tag."""

import plistlib
import re
import subprocess
import sys
from pathlib import Path

VERSION = r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"
BUILD = r"[1-9][0-9]*"
TAG = re.compile(rf"v{VERSION}(?:-test\.[1-9][0-9]*)?")


def read_version(value):
    if not re.fullmatch(VERSION, value):
        raise ValueError(f"Invalid version: {value!r}")
    return tuple(map(int, value.split(".")))


def read_build(value):
    if not re.fullmatch(BUILD, value):
        raise ValueError(f"Invalid build number: {value!r}")
    return int(value)


def next_version(plist_path, project):
    with plist_path.open("rb") as stream:
        bundle = plistlib.load(stream)
    base_version = read_version(bundle["CFBundleShortVersionString"])
    base_build = read_build(bundle["CFBundleVersion"])
    latest, latest_build = base_version, base_build
    tags = subprocess.check_output(
        [
            "git", "-C", str(project), "for-each-ref",
            "--format=%(refname:strip=2)%09%(trailers:key=Build-Number,valueonly)",
            "refs/tags",
        ],
        text=True,
    )
    for line in tags.splitlines():
        tag, _, tag_build = line.partition("\t")
        if match := TAG.fullmatch(tag):
            latest = max(latest, tuple(map(int, match.groups())))
            if re.fullmatch(BUILD, tag_build.strip()):
                latest_build = max(latest_build, int(tag_build))

    major, minor, patch = latest
    version = f"{major}.{minor}.{patch + 1}"
    build = latest_build + 1
    if (major, minor) == base_version[:2]:
        build = max(build, base_build + patch + 1 - base_version[2])

    bundle["CFBundleShortVersionString"] = version
    bundle["CFBundleVersion"] = str(build)
    with plist_path.open("wb") as stream:
        plistlib.dump(bundle, stream)
    return version, build


if __name__ == "__main__":
    try:
        print(*next_version(*map(Path, sys.argv[1:])))
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        sys.exit(f"Cannot determine the macOS build version: {error}")
