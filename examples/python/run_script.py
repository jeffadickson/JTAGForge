"""Run a Cameo-JTAG script from Python and read its results. Needs Python 3.9 or later and no packages.

python examples/python/run_script.py examples/board_check.cameo --board copper-bench --enable-extest

Set JTAGFORGE to the jtagforge program, or to jtagforge.dll, if it is not on PATH.
"""
import json
import os
import subprocess
import sys


class JtagForgeError(Exception):
    """The script could not be run. `code` is a stable name such as UNAUTHORIZED."""

    def __init__(self, code, message):
        super().__init__(f"{code}: {message}")
        self.code = code


def run_script(path, *options):
    """Runs a script and returns its report. Failed checks are in the report; they do not raise."""
    program = os.environ.get("JTAGFORGE", "jtagforge")
    command = ["dotnet", program] if program.endswith(".dll") else [program]
    done = subprocess.run([*command, "run", path, *options, "--json"], capture_output=True, encoding="utf-8")
    try:
        report = json.loads(done.stdout)
    except json.JSONDecodeError:
        raise JtagForgeError("NO_REPORT", done.stderr.strip() or f"exit code {done.returncode}") from None
    if done.returncode != 0:
        raise JtagForgeError(report["code"], report["message"])
    return report


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    try:
        report = run_script(*sys.argv[1:])
    except (JtagForgeError, OSError) as error:
        sys.exit(str(error))
    for check in report["assertions"]:
        print("PASS" if check["passed"] else "FAIL", check["name"], "-", check["detail"])
    print("Returned:", ", ".join(report["values"]))
    # The program itself exits with 0 when a check fails, so always look at allAssertionsPassed.
    sys.exit(0 if report["allAssertionsPassed"] else 1)
