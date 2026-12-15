import os
import shlex
import shutil
import subprocess
from pathlib import Path

BASH = shutil.which("bash")
LIB = Path(__file__).resolve().parents[3] / ".githooks" / "lib.sh"


def _bash_path(path: Path) -> str:
    native = path.as_posix()
    if os.name != "nt":
        return native
    drive, rest = native.split(":", 1)
    wsl = f"/mnt/{drive.lower()}{rest}"
    probe = subprocess.run(
        [BASH, "-c", f"test -f {shlex.quote(wsl)}"],
        check=False, capture_output=True,
    )
    return wsl if probe.returncode == 0 else native


def run_hook_bash(script: str, *args: str, cwd: Path | None = None) -> subprocess.CompletedProcess:
    command = [BASH, "-c", f"source {shlex.quote(_bash_path(LIB))} || exit; {script}"]
    if args:
        command.extend(("hook-probe", *args))
    return subprocess.run(
        command,
        check=False, capture_output=True, text=True, cwd=cwd,
    )
