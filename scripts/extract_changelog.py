#!/usr/bin/env python3

import argparse
import re
from pathlib import Path


def extract_release_notes(changelog: str, version: str) -> str:
    heading = re.compile(
        rf"^## \[{re.escape(version)}\](?:\s+-\s+\d{{4}}-\d{{2}}-\d{{2}})?\s*$"
    )
    lines = changelog.splitlines()

    for index, line in enumerate(lines):
        if not heading.fullmatch(line):
            continue

        end = index + 1
        while end < len(lines) and not lines[end].startswith("## "):
            end += 1

        notes = "\n".join(lines[index + 1 : end]).strip()
        if not notes:
            raise ValueError(f"Changelog section for {version} is empty.")
        return notes

    raise ValueError(f"Changelog section for {version} was not found.")


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Extract one version's notes from CHANGELOG.md."
    )
    parser.add_argument("changelog", type=Path)
    parser.add_argument("version")
    args = parser.parse_args()

    try:
        notes = extract_release_notes(args.changelog.read_text("utf-8"), args.version)
    except (OSError, ValueError) as error:
        parser.error(str(error))

    print(notes)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
