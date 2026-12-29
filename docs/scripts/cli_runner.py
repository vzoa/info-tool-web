"""Run zoa CLI commands in one process, without opening a browser.

Reads a JSON list of command lines on stdin and writes {command: output} as JSON to stdout.
compare_commands.py starts it inside the CLI's own environment.
"""

import contextlib
import io
import json
import shlex
import sys
import webbrowser

import zoa_ref.cli as cli
import zoa_ref.commands as commands
from zoa_ref.playwright_bootstrap import ensure_chromium_installed


def main() -> None:
    webbrowser.open = lambda url, *args, **kwargs: True
    commands.open_in_browser = lambda *args, **kwargs: True
    commands.record_airport = lambda airport: None
    commands.prompt_single_choice = lambda *args: None
    ensure_chromium_installed()
    cli.ensure_chromium_installed = lambda: None

    outputs = {}
    for command in json.load(sys.stdin):
        buffer = io.StringIO()
        with contextlib.redirect_stdout(buffer), contextlib.redirect_stderr(buffer):
            try:
                cli.main.main(args=shlex.split(command), prog_name="zoa")
            except SystemExit:
                pass
            except Exception as error:  # one broken command must not hide the others
                print(f"[CLI error: {type(error).__name__}: {error}]")
        outputs[command] = buffer.getvalue()
    json.dump(outputs, sys.stdout)


if __name__ == "__main__":
    main()
