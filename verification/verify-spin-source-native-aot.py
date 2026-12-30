#!/usr/bin/env python3
"""Publish actual Spin actor examples and run its unchanged socket suites."""

import argparse
import os
from pathlib import Path
import shlex
import subprocess
import sys


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("rid")
    parser.add_argument("--spin-root", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--dotnet", default=os.environ.get("DOTNET", "dotnet"))
    args = parser.parse_args()
    spin = args.spin_root.resolve()
    out = args.out.resolve()
    out.mkdir(parents=True, exist_ok=True)
    builder = Path(__file__).resolve().parent / "build-native-source.py"
    binaries = {}
    for name in ("mixed", "unary_http", "serial_concurrent", "pooled_http"):
        source = spin / "examples" / (name + ".atto")
        target = out / name
        subprocess.run([
            sys.executable, str(builder), args.rid, str(source),
            "--root", str(spin), "--out", str(target), "--dotnet", args.dotnet
        ], check=True)
        binaries[f"examples/{name}.atto"] = target / (
            "AttoGuest.exe" if args.rid.startswith("win-") else "AttoGuest")
    # The published executable comes from the actual requested source graph.
    # Existing Spin tests select it through their server-adapter interface.
    adapter = out / "run-native-example.sh"
    cases = "\n".join(
        f"  {shlex.quote(source)}|{shlex.quote(str(spin / source))}) exec {shlex.quote(str(binary))} ;;"
        for source, binary in binaries.items()
    )
    adapter.write_text(
        '#!/usr/bin/env bash\nset -euo pipefail\ncase "${@: -1}" in\n' + cases +
        '\n  *) echo "Unpublished Spin source request" >&2; exit 2 ;;\nesac\n')
    adapter.chmod(0o755)
    env = dict(os.environ, ORESLANG_COMPILER=str(adapter))
    for script in ("mixed-http.sh", "actor-profiles-http.sh"):
        result = subprocess.run(["bash", str(spin / "tests" / script)], cwd=spin,
                                env=env, capture_output=True, text=True)
        (out / (script + ".log")).write_text(result.stdout + result.stderr)
        print(result.stdout, end="")
        if result.returncode:
            print(result.stderr, file=sys.stderr)
            raise SystemExit(result.returncode)


if __name__ == "__main__":
    main()
