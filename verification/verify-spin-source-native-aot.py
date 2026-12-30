#!/usr/bin/env python3
"""Publish actual Spin actor examples and server, then run unchanged socket suites."""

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
    sources = [f"examples/{name}.atto" for name in ("mixed", "unary_http", "serial_concurrent", "pooled_http")]
    sources.append("tests/server.atto")
    for name in sources:
        source = spin / name
        target = out / source.stem
        subprocess.run([
            sys.executable, str(builder), args.rid, str(source),
            "--root", str(spin), "--out", str(target), "--dotnet", args.dotnet
        ], check=True)
        binaries[name] = target / (
            "AttoGuest.exe" if args.rid.startswith("win-") else "AttoGuest")
    # The published executable comes from the actual requested source graph.
    # Existing Spin tests select it through their server-adapter interface.
    adapter = out / "run-native-example.sh"
    cases = "\n".join(
        f"  {shlex.quote(source)}|{shlex.quote(str(spin / source))}) exec {shlex.quote(str(binary))} ;;"
        for source, binary in binaries.items()
    )
    compiler = Path(__file__).resolve().parents[1] / "compiler/Ores.Net.Compiler"
    check_output = out / "check.g.cs"
    check = " ".join(shlex.quote(str(arg)) for arg in (
        args.dotnet, "run", "--project", compiler, "-c", "Release", "--no-build", "--",
        "emit-owned-nominal-modules-csharp"
    ))
    adapter.write_text(
        '#!/usr/bin/env bash\nset -euo pipefail\n'
        + 'if [[ "$1" == "--check" ]]; then exec ' + check
        + ' "${@: -1}" --root ' + shlex.quote(str(spin))
        + ' --out ' + shlex.quote(str(check_output)) + '; fi\n'
        + 'case "${@: -1}" in\n' + cases +
        '\n  *) echo "Unpublished Spin source request" >&2; exit 2 ;;\nesac\n')
    adapter.chmod(0o755)
    env = dict(os.environ, ORESLANG_COMPILER=str(adapter))
    for script in ("mixed-http.sh", "actor-profiles-http.sh", "integration.py"):
        runner = sys.executable if script.endswith(".py") else "bash"
        result = subprocess.run([runner, str(spin / "tests" / script)], cwd=spin,
                                env=env, capture_output=True, text=True)
        (out / (script + ".log")).write_text(result.stdout + result.stderr)
        print(result.stdout, end="")
        if result.returncode:
            print(result.stderr, file=sys.stderr)
            raise SystemExit(result.returncode)


if __name__ == "__main__":
    main()
