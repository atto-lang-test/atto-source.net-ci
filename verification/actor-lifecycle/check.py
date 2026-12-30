"""Compile and execute single-turn actors. Pass an oresnet executable or its developer DLL."""
from pathlib import Path
import argparse
import hashlib
import subprocess
from tempfile import TemporaryDirectory
from xml.sax.saxutils import escape

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
HASHES = {
    "ordinary": "397c490145fbfa93f5a63587ffcc22488d489c46",
    "serial": "639263486210e33c0e0fad529271a0579b1cba5c",
}


def run(args, success=True, timeout=60):
    p = subprocess.run(args, capture_output=True, timeout=timeout)
    if (p.returncode == 0) != success:
        raise RuntimeError((args, p.returncode, p.stdout, p.stderr))
    return p


def verify(compiler, mode, native, extra):
    source = HERE / f"{mode}-lifecycle.atto"
    raw = source.read_bytes()
    blob = hashlib.sha1(f"blob {len(raw)}\0".encode() + raw).hexdigest()
    if blob != HASHES[mode]:
        raise ValueError(f"source drift {mode}: {blob}")
    with TemporaryDirectory() as td:
        work = Path(td)
        cs = work / "Guest.cs"
        project = work / "Guest.csproj"
        runtime = ROOT / "runtime/Ores.Net.Runtime/Ores.Net.Runtime.csproj"
        project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <DefineConstants>ATTO_LIFECYCLE_TRACE</DefineConstants>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup><ProjectReference Include="{escape(str(runtime))}" /></ItemGroup>
</Project>
""")
        original = raw.decode()
        trial = work / "trial.atto"
        for before, after in [
            ("spawn A1()", "spawn Other()"),
            ("worker.send(41);", "worker.send(9223372036854775807);"),
            ("await worker.get_ready();", ""),
            ("mail.value", "other.value"),
            ("ActorMail<int>", "ActorMail<bool>"),
            ("self.end();", ""),
            ("await worker.get_done();", ""),
            ("val reply =", "val worker ="),
            ("spawn A1()", "spawn A1() with limits"),
            ("worker.send(41);", "worker.send(41); worker.send(10);"),
        ]:
            if original.count(before) != 1:
                raise ValueError(before)
            trial.write_text(original.replace(before, after))
            rejected = run([*compiler, "emit-csharp", trial, "--out", cs], False)
            if rejected.returncode != 1 or b"oresnet:" not in rejected.stderr or cs.exists():
                raise RuntimeError((before, rejected))
        for before, after in [("mail", "cpu"), ("worker", "gpu"), ("reply", "quantum"),
                              ("A1", "cpu")]:
            trial.write_text(original.replace(before, after))
            rejected = run([*compiler, "emit-csharp", trial, "--out", cs], False)
            if rejected.returncode != 1 or not any(why in rejected.stderr for why in (b"reserved binding", b"execution region")) or cs.exists():
                raise RuntimeError((before, rejected))
        underflow = original.replace("41", "-9223372036854775808").replace("+ 1", "+ -1")
        trial.write_text(underflow)
        rejected = run([*compiler, "check", trial], False)
        if b"reply overflow" not in rejected.stderr:
            raise RuntimeError(rejected)
        for path, expected in [(source, b"42"), (trial, b"-5")]:
            if path == trial:
                # Prove both the input and checked receive operand affect guest output.
                trial.write_text(original.replace("41", "-14").replace("+ 1", "+ 9")
                                 .replace("A1", "Other").replace("worker", "peer"))
            run([*compiler, "check", path])
            run([*compiler, "emit-csharp", path, "--out", cs])
            if native and path == source:
                out = work / "publish"
                run(["dotnet", "publish", project, "-c", "Release", "-r", "linux-x64",
                     "-p:PublishAot=true", "-o", out, *extra], timeout=600)
                cmd = [out / "Guest"]
                if not cmd[0].read_bytes().startswith(b"\x7fELF"):
                    raise RuntimeError("expected native Linux guest")
            else:
                run(["dotnet", "build", project, "-c", "Release", *extra], timeout=600)
                cmd = ["dotnet", work / "bin/Release/net10.0/Guest.dll"]
            result = run(cmd, timeout=30)
            if result.stdout != expected or result.stderr.decode().splitlines() != [
                f"{mode} ready", "sent", "output", "done"
            ]:
                raise RuntimeError((path, result))
            print(mode, path.name, expected.decode(), result.stderr.decode().splitlines(), flush=True)
            cs.unlink()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("compiler", type=Path)
    parser.add_argument("--native", action="store_true")
    parser.add_argument("--mode", choices=list(HASHES))
    opts, extra = parser.parse_known_args()
    command = [opts.compiler.resolve()]
    if opts.compiler.suffix == ".dll":
        command.insert(0, "dotnet")
    for mode in ([opts.mode] if opts.mode else HASHES):
        verify(command, mode, opts.native, extra)
