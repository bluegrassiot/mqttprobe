#!/usr/bin/env python3
"""Regression tests for the DevSkim directory skip globs in scripts/ci/inspect.py.

Run: python -m unittest discover -s scripts/ci/tests
"""

import fnmatch
import importlib.util
import subprocess
import unittest
from pathlib import Path

_SPEC = importlib.util.spec_from_file_location(
    "ci_inspect", Path(__file__).resolve().parents[1] / "inspect.py",
)
if _SPEC is None or _SPEC.loader is None:
    raise SystemExit("Cannot load scripts/ci/inspect.py")
inspect_ci = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(inspect_ci)


def is_skipped(path):
    # DevSkim's ** matches zero directories too, as Python's fnmatch does not.
    return any(
        fnmatch.fnmatch(path, glob) or fnmatch.fnmatch(path, glob.removeprefix("**/"))
        for glob in inspect_ci.DEVSKIM_GLOBS
    )


class TestWorktreeContainerSkip(unittest.TestCase):
    """The checkout container is a repo copy per worktree, never our source."""

    def test_worktrees_container_is_skipped_at_any_depth(self):
        for path in (
            ".worktrees/fast-git-hooks/src/MqttProbe.Core/Broker.cs",
            "src/.worktrees/fast-git-hooks/nested.cs",
        ):
            self.assertTrue(is_skipped(path), path)

    def test_no_tracked_path_lives_under_worktrees(self):
        tracked = subprocess.run(
            ["git", "ls-files", "-z"],
            cwd=inspect_ci.ROOT,
            capture_output=True,
            check=True,
        ).stdout.decode("utf-8").split("\0")
        self.assertEqual([p for p in tracked if ".worktrees/" in p], [])


if __name__ == "__main__":
    unittest.main()
