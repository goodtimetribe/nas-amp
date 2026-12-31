import sys
import unittest
from pathlib import Path


REPOSITORY = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPOSITORY / "scripts"))

from extract_changelog import extract_release_notes


class ExtractChangelogTests(unittest.TestCase):
    def test_extracts_only_requested_version(self) -> None:
        changelog = """# Changelog

## [Unreleased]

- Future work

## [1.2.0] - 2026-01-02

### Added

- Release item

## [1.1.0] - 2025-01-01

- Older item
"""

        notes = extract_release_notes(changelog, "1.2.0")

        self.assertIn("- Release item", notes)
        self.assertNotIn("Future work", notes)
        self.assertNotIn("Older item", notes)

    def test_rejects_missing_version(self) -> None:
        with self.assertRaisesRegex(ValueError, "was not found"):
            extract_release_notes("## [1.0.0] - 2026-01-01\n\n- Item\n", "2.0.0")

    def test_rejects_empty_version(self) -> None:
        with self.assertRaisesRegex(ValueError, "is empty"):
            extract_release_notes(
                "## [1.0.0] - 2026-01-01\n\n## [0.9.0]\n\n- Item\n",
                "1.0.0",
            )


if __name__ == "__main__":
    unittest.main()
