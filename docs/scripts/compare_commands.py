#!/usr/bin/env python3
"""Compare the web terminal with zoa-reference-cli on the same commands.

Usage:
    uv run --no-project python docs/scripts/compare_commands.py [--cli PATH] [--web-url URL] [-c CMD ...]

Requirements:
    - A checkout of zoa-reference-cli and uv on PATH.
    - The web app running in Development, since the terminal API is off otherwise.

The two tools lay their answers out differently on purpose, so this compares facts, not
text: every fix, altitude, distance, procedure or chart name listed in CASES must appear
in both outputs. Facts must hold across AIRAC cycles; update them when a procedure is
renumbered. `--show` prints both outputs side by side for reading.
"""

import argparse
import json
import os
import re
import subprocess
import sys
import urllib.request
from pathlib import Path

DEFAULT_CLI = Path("X:/dev/zoa-reference-cli")
DEFAULT_WEB_URL = "http://localhost:5063"

# command -> facts both outputs must contain
CASES: dict[str, list[str]] = {
    "descent 100 020": ["25.2 nm"],
    "descent 100 12.5": ["12.5 nm", "6,025 ft"],
    "descent 080 040": ["12.6 nm"],
    "descent TUDOR KSMF": ["17.5 nm", "5,558 ft"],
    "distance KSMF SUU": ["31.7", "211.8°", "SSW"],
    "bearing OAK FMG": ["162.0", "47.2°", "NE"],
    "airway V334": ["SAC (SACRAMENTO)", "VISTO", "SUNOL", "6 fixes"],
    "airway V108": ["3 segments", "no airway between CROIT and OAKEY"],
    "airway V112": ["25 fixes"],
    "mea V112": ["U.S. border", "11,000"],
    "mea INLET V1 PLANN": ["2,100"],
    "mea PLANN V1 INLET": ["5,000"],
    "airway SUNOL": ["V301", "V334", "ALTAM..[SUNOL]..SJC (SAN JOSE)"],
    "navaid FMG": ["MUSTANG", "VORTAC", "39.5313, -119.6561"],
    "approaches RNO SCOLA1": ["KLOCK", "ILS Z OR LOC Z RWY 17R", "RNAV (RNP) Y RWY 17L"],
    "approaches RNO FMG": ["APIME", "ROXJO", "RNAV (RNP) W RWY 35L"],
    "approaches SFO SERFR9": ["EDDYY", "GLS RWY 28L"],
    "approaches SJC SILCN6 12": ["HITIR", "ILS OR LOC RWY 12R", "4000"],
    "approaches SJC SILCN6 30": ["KLIDE", "at or above 4000"],
    "approaches SFO PYE3": ["STINS", "assign a crossing altitude"],
    "cifp RNO SCOLA1": ["KENNO--->RUSME--->GRAFT", "FL280-FL240", "13000-12000", "280K-"],
    "cifp SFO LEGGS.BDEGA4": ["LEGGS--->PYLLE", "FL230-FL190", "RWY 01R/28L/28R"],
    "cifp OAK ILS28R": ["MYSHN--->CYMBL--->NAGVY", "9000-7000", "GROVE--->URZAF"],
    "uses KLOCK": ["SCOLA1", "I17RZ", "L17RZ"],
    "list OAK STAR": ["PANOCHE", "EMZOH"],
    "list SMF APP TENCO": ["ILS OR LOC RWY 17L", "RNAV (RNP) Z RWY 17R"],
    "list OAK DP PORTE": ["CNDEL"],
    "chart --link RNO FMG1": ["00346MUSTANG.PDF"],
    "metar KSFO": ["KSFO", "Flight Category", "Altimeter"],
    "position 125.35": ["3G", "OAK_G_APP", "BAY_G_APP"],
    "airline UAL": ["UNITED", "UNITED STATES"],
    "airport KSFO": ["San Francisco Intl"],
    "aircraft B738": ["BOEING 737-800", "III"],
    "scratchpad OAK": ["G8L", "Visual Approach to Runway 28L"],
    'sop SJC "IFR Departures" SJCE': ["San Jose ATCT SOP", "6"],
    "OAK sop 2-2": ["Oakland ATCT SOP", "5"],
    "sop --list": ["Oakland Center SOP", "NORCAL TRACON SOP"],
}

ANSI_RE = re.compile(r"\x1b\[[0-9;?]*[A-Za-z]|\x1b\][^\x07]*\x07")


def run_cli(commands: list[str], cli_root: Path) -> dict[str, str]:
    """Run every command through the CLI in one process."""
    runner = Path(__file__).with_name("cli_runner.py")
    result = subprocess.run(
        ["uv", "run", "--frozen", "--project", str(cli_root), "python", str(runner)],
        input=json.dumps(commands),
        capture_output=True,
        text=True,
        encoding="utf-8",
        env={**os.environ, "PYTHONUTF8": "1"},
    )
    if result.returncode != 0:
        sys.exit(f"The CLI run failed:\n{result.stderr}")
    return json.loads(result.stdout)


def run_web(command: str, web_url: str) -> str:
    """Run one command through the web app's development-only terminal API."""
    request = urllib.request.Request(
        f"{web_url.rstrip('/')}/api/v1/terminal/run",
        data=json.dumps({"command": command}).encode(),
        headers={"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(request, timeout=120) as response:
        return json.loads(response.read())["output"]


def main() -> None:
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--cli", type=Path, default=DEFAULT_CLI, help="zoa-reference-cli checkout")
    parser.add_argument("--web-url", default=DEFAULT_WEB_URL, help="web app base URL")
    parser.add_argument("--commands", "-c", nargs="+", metavar="CMD", help="run only these commands")
    parser.add_argument("--show", action="store_true", help="print both outputs")
    args = parser.parse_args()

    commands = args.commands or list(CASES)
    cli_outputs = run_cli(commands, args.cli)
    failures = 0
    for command in commands:
        outputs = {
            "CLI": ANSI_RE.sub("", cli_outputs[command]),
            "Web": run_web(command, args.web_url),
        }
        missing = [
            f"{tool} lacks {fact!r}"
            for tool, output in outputs.items()
            for fact in CASES.get(command, [])
            if fact not in output
        ]
        failures += bool(missing)
        print(f"{'FAIL' if missing else 'ok  '}  {command}" + "".join(f"\n        {m}" for m in missing))
        if args.show:
            for tool, output in outputs.items():
                print(f"--- {tool}\n{output.strip()}\n")

    print(f"\n{len(commands) - failures} of {len(commands)} commands agree")
    sys.exit(1 if failures else 0)


if __name__ == "__main__":
    main()
