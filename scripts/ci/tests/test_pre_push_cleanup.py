#!/usr/bin/env python3
"""Regression tests for pre-push parallel test cleanup."""

import os
import shlex
import shutil
import subprocess
import tempfile
import time
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]

FAKE_DOTNET = """#!/usr/bin/env bash
suite=$1
mode=${FAKE_MODE:-cancel}
if [[ "$mode" == "cancel" || "$mode" == "stubborn" ]]; then
    printf '%s\\n' "$$" > "$TRACE/$suite.pid"
    echo "$suite start"
    if [[ "$mode" == "stubborn" ]]; then
        trap '' TERM INT HUP
    fi
    bash "$FAKE_TESTHOST" "$suite" &
    wait
    exit 0
fi
printf '%s\\n' "$$" > "$TRACE/$suite.started"
deadline=$((SECONDS + 10))
while [[ ! -f "$TRACE/core.started" || ! -f "$TRACE/ui.started" ]]; do
    if (( SECONDS >= deadline )); then
        echo "$suite timed out waiting for peer"
        exit 1
    fi
    sleep 0.05
done
if [[ "${FAKE_FAIL:-none}" == "$suite" ]]; then
    echo "$suite failure detail"
    exit 7
fi
echo "$suite success detail"
exit 0
"""

FAKE_TESTHOST = """#!/usr/bin/env bash
suite=$1
printf '%s\\n' "$$" > "$TRACE/$suite.descendant.pid"
trap 'sleep 0.3; if [[ -d "$LOG_DIR" ]]; then echo yes > "$TRACE/$suite.logdir"; else echo no > "$TRACE/$suite.logdir"; fi; exit 0' TERM INT HUP
deadline=$((SECONDS + 10))
while (( SECONDS < deadline )); do
    sleep 0.1
done
"""


def _bash_root(path: Path) -> str:
    text = str(path)
    if os.name != "nt":
        return text.replace("\\", "/")
    drive, rest = text.split(":", 1)
    wsl = f"/mnt/{drive.lower()}/{rest.lstrip('/').replace(chr(92), '/')}"
    probe = subprocess.run(
        ["bash", "-c", f'test -d "{wsl}" && echo ok || echo no'],
        check=False, capture_output=True, text=True,
    )
    if probe.stdout.strip() == "ok":
        return wsl
    return text.replace("\\", "/")


def _write_script(tmp: Path, name: str, content: str) -> str:
    path = tmp / name
    path.write_bytes(content.encode("utf-8"))
    return _bash_root(tmp) + "/" + name


def _hook_script(tmp: Path, mode: str, fail: str = "") -> str:
    bash_tmp = _bash_root(tmp)
    trace = tmp / "trace"
    trace.mkdir()
    (tmp / "fake-dotnet.sh").write_bytes(FAKE_DOTNET.encode("utf-8"))
    (tmp / "fake-testhost.sh").write_bytes(FAKE_TESTHOST.encode("utf-8"))
    refs = trace / "refs.txt"
    refs.write_bytes(
        (f"refs/heads/main {'1' * 40} refs/heads/main {'2' * 40}\n").encode("utf-8")
    )
    hook = _bash_root(ROOT) + "/.githooks/pre-push"
    wrapper = f"""set -u
export TRACE={shlex.quote(bash_tmp + "/trace")}
export LOG_DIR={shlex.quote(bash_tmp + "/logs")}
export FAKE_DOTNET={shlex.quote(bash_tmp + "/fake-dotnet.sh")}
export FAKE_TESTHOST={shlex.quote(bash_tmp + "/fake-testhost.sh")}
export FAKE_MODE={shlex.quote(mode)}
export FAKE_FAIL={shlex.quote(fail)}

dotnet() {{
    if [[ "$1" == "build" ]]; then
        return 0
    fi
    if [[ "$1" == "test" ]]; then
        case "$2" in
            *Core.Tests*) exec bash "$FAKE_DOTNET" core ;;
            *UI.Tests*) exec bash "$FAKE_DOTNET" ui ;;
        esac
    fi
    echo "unexpected dotnet invocation: $*" >&2
    return 2
}}
git() {{
    printf '%s\\n' "src/MqttProbe.Core/Changed.cs"
}}
mktemp() {{
    mkdir -p "$LOG_DIR"
    printf '%s\\n' "$LOG_DIR"
}}

printf '%s\\n' "$$" > {shlex.quote(bash_tmp + "/trace/hook.pid")}
source {shlex.quote(hook)} < {shlex.quote(bash_tmp + "/trace/refs.txt")}
"""
    return _write_script(tmp, "run-hook.sh", wrapper)


def _bash_kill(tmp: Path, pidfile: Path, signal_name: str) -> subprocess.CompletedProcess:
    script = _write_script(tmp, "kill.sh", 'kill -"$1" "$(cat "$2")"\n')
    return subprocess.run(
        ["bash", script, signal_name, _bash_root(tmp) + "/trace/" + pidfile.name],
        check=False, capture_output=True, text=True,
    )


def _kill_recorded_tests(tmp: Path) -> None:
    script = _write_script(tmp, "cleanup.sh", """
trace=$1
for name in core.pid core.descendant.pid ui.pid ui.descendant.pid; do
    pid=$(cat "$trace/$name" 2>/dev/null || true)
    [[ -n "$pid" ]] && kill -KILL "$pid" 2>/dev/null
done
exit 0
""".lstrip())
    subprocess.run(
        ["bash", script, _bash_root(tmp) + "/trace"],
        check=False, capture_output=True,
    )


def _wait_for_start(proc: subprocess.Popen, tmp: Path, timeout: float = 10) -> bool:
    pid_files = [
        tmp / "trace" / name for name in (
            "core.pid", "core.descendant.pid",
            "ui.pid", "ui.descendant.pid",
        )
    ]
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            return False
        if all(p.is_file() and p.stat().st_size > 0 for p in pid_files):
            return True
        time.sleep(0.05)
    return False


def _suite_states(tmp: Path) -> dict[str, str]:
    script = _write_script(tmp, "states.sh", """
trace=$1
is_alive() {
    kill -0 "$1" 2>/dev/null || return 1
    if [[ -r "/proc/$1/stat" ]]; then
        local stat
        stat=$(cat "/proc/$1/stat" 2>/dev/null) || return 1
        stat=${stat##*) }
        [[ "${stat%% *}" == "Z" ]] && return 1
    fi
    return 0
}
for name in core.pid core.descendant.pid ui.pid ui.descendant.pid; do
    pid=$(cat "$trace/$name" 2>/dev/null || true)
    if [[ -n "$pid" ]] && is_alive "$pid"; then
        echo "$name=alive"
    else
        echo "$name=stopped"
    fi
done
for suite in core ui; do
    if [[ -f "$trace/$suite.logdir" ]]; then
        echo "$suite-logdir=$(cat "$trace/$suite.logdir")"
    else
        echo "$suite-logdir=missing"
    fi
done
""".lstrip())
    result = subprocess.run(
        ["bash", script, _bash_root(tmp) + "/trace"],
        check=False, capture_output=True, text=True,
    )
    states = {}
    for line in result.stdout.splitlines():
        if "=" in line:
            key, value = line.split("=", 1)
            states[key] = value
    return states


@unittest.skipUnless(shutil.which("bash"), "bash is unavailable")
class TestPrePushCleanup(unittest.TestCase):
    def test_cancellation_stops_tests_before_removing_logs(self):
        for signal_name, expected_rc in (("TERM", 143), ("INT", 130)):
            with self.subTest(signal=signal_name):
                with tempfile.TemporaryDirectory() as raw:
                    tmp = Path(raw)
                    script = _hook_script(tmp, "cancel")
                    proc = subprocess.Popen(
                        ["bash", script], cwd=ROOT,
                        stdin=subprocess.DEVNULL,
                        stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                    )
                    try:
                        if not _wait_for_start(proc, tmp):
                            try:
                                out, err = proc.communicate(timeout=5)
                            except subprocess.TimeoutExpired:
                                proc.kill()
                                out, err = proc.communicate()
                            self.fail(f"hook tests did not start\nstdout={out!r}\nstderr={err!r}")

                        kill = _bash_kill(tmp, tmp / "trace" / "hook.pid", signal_name)
                        self.assertEqual(kill.returncode, 0, kill.stderr)

                        out, err = proc.communicate(timeout=10)
                        states = _suite_states(tmp)
                        for name in ("core.pid", "core.descendant.pid",
                                     "ui.pid", "ui.descendant.pid"):
                            self.assertEqual(
                                states.get(name), "stopped",
                                f"{name} process survived hook cancellation: {states}",
                            )
                        for suite in ("core", "ui"):
                            self.assertEqual(
                                states.get(f"{suite}-logdir"), "yes",
                                f"{suite} logs removed before descendant exited: {states}",
                            )
                        self.assertEqual(
                            proc.returncode, expected_rc,
                            f"stdout={out!r}\nstderr={err!r}",
                        )
                        self.assertFalse(
                            (tmp / "logs").exists(),
                            "test log directory remained after cleanup",
                        )
                    finally:
                        if proc.poll() is None:
                            _bash_kill(tmp, tmp / "trace" / "hook.pid", "KILL")
                            proc.kill()
                            try:
                                proc.communicate(timeout=5)
                            except subprocess.TimeoutExpired:
                                pass
                        _kill_recorded_tests(tmp)

    def test_stubborn_launcher_is_killed_after_shared_grace(self):
        with tempfile.TemporaryDirectory() as raw:
            tmp = Path(raw)
            script = _hook_script(tmp, "stubborn")
            proc = subprocess.Popen(
                ["bash", script], cwd=ROOT,
                stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
            )
            try:
                if not _wait_for_start(proc, tmp):
                    try:
                        out, err = proc.communicate(timeout=5)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        out, err = proc.communicate()
                    self.fail(f"hook tests did not start\nstdout={out!r}\nstderr={err!r}")

                kill = _bash_kill(tmp, tmp / "trace" / "hook.pid", "TERM")
                self.assertEqual(kill.returncode, 0, kill.stderr)
                sent = time.monotonic()
                out, err = proc.communicate(timeout=15)
                elapsed = time.monotonic() - sent

                states = _suite_states(tmp)
                for name in ("core.pid", "core.descendant.pid",
                             "ui.pid", "ui.descendant.pid"):
                    self.assertEqual(
                        states.get(name), "stopped",
                        f"{name} process survived kill escalation: {states}",
                    )
                self.assertEqual(
                    proc.returncode, 143,
                    f"stdout={out!r}\nstderr={err!r}",
                )
                self.assertFalse(
                    (tmp / "logs").exists(),
                    "test log directory remained after cleanup",
                )
                self.assertGreaterEqual(elapsed, 3.5)
                self.assertLess(elapsed, 12)
            finally:
                if proc.poll() is None:
                    _bash_kill(tmp, tmp / "trace" / "hook.pid", "KILL")
                    proc.kill()
                    try:
                        proc.communicate(timeout=5)
                    except subprocess.TimeoutExpired:
                        pass
                _kill_recorded_tests(tmp)

    def test_parallel_failure_prints_failed_suite_log(self):
        with tempfile.TemporaryDirectory() as raw:
            tmp = Path(raw)
            script = _hook_script(tmp, "normal", fail="core")
            result = subprocess.run(
                ["bash", script], cwd=ROOT,
                stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=20,
            )
            self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
            self.assertIn("Failed suites: Core", result.stdout)
            self.assertIn("core failure detail", result.stdout)
            self.assertNotIn("ui success detail", result.stdout)
            self.assertTrue((tmp / "trace" / "core.started").is_file())
            self.assertTrue((tmp / "trace" / "ui.started").is_file())
            self.assertFalse((tmp / "logs").exists())

    def test_parallel_success_passes(self):
        with tempfile.TemporaryDirectory() as raw:
            tmp = Path(raw)
            script = _hook_script(tmp, "normal")
            result = subprocess.run(
                ["bash", script], cwd=ROOT,
                stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=20,
            )
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn("Tests (unit)", result.stdout)
            self.assertIn("All checks passed", result.stdout)
            self.assertTrue((tmp / "trace" / "core.started").is_file())
            self.assertTrue((tmp / "trace" / "ui.started").is_file())
            self.assertFalse((tmp / "logs").exists())


if __name__ == "__main__":
    unittest.main()
