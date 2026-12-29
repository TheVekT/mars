import argparse
import filecmp
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
from urllib.request import urlopen
import zipfile

ROOT = Path(__file__).resolve().parents[1]
RUNTIME_RELEASE = "https://github.com/TheVekT/mars/releases/download/v1.0.0"
RUNTIMES = {
    "win-x64": ("win64.zip", "99476af1a1c7ecda557b7c77f3c84a0b91bcd479ea626e0904285e583202d53b"),
    "linux-x64": ("linux.tar.gz", "d75b4e97a886291777d3bde8a42526e28e83e497e05b83557d0c86bc04fcd8e3"),
}
PROJECTS = ("Mars.Daemon", "Mars.CLI", "Mars.UI")


def runtime_archive(args, work):
    name, digest = RUNTIMES[args.rid]
    if args.runtime_dir:
        asset = "win64.zip" if args.rid == "win-x64" else "linux-x64.tar.gz"
        archive = args.runtime_dir / f"python-runtime-{asset}"
        sums = (args.runtime_dir / "SHA256SUMS.txt").read_text(encoding="ascii")
        digests = re.findall(rf"^([a-fA-F0-9]{{64}}) [ *]{re.escape(archive.name)}$", sums, re.MULTILINE)
        if len(digests) != 1:
            raise ValueError(f"Expected exactly one SHA-256 entry for {archive.name}.")
        digest = digests[0].lower()
    else:
        archive = ROOT / "python-runtime" / name
        if not archive.is_file():
            if not args.download_runtime:
                raise ValueError(f"Missing {archive}. Provide the archive or pass --download-runtime.")
            print(f"Downloading the pinned runtime for {args.rid}.", flush=True)
            archive = work / name
            with urlopen(f"{RUNTIME_RELEASE}/python-runtime-{name}", timeout=120) as response, archive.open("wb") as output:
                shutil.copyfileobj(response, output)
    with archive.open("rb") as source:
        if hashlib.file_digest(source, "sha256").hexdigest() != digest:
            raise ValueError(f"Unexpected SHA-256 for {archive}.")
    return archive


def merge_publish(source, destination):
    for path in sorted(source.rglob("*")):
        target = destination / path.relative_to(source)
        if path.is_dir():
            target.mkdir(parents=True, exist_ok=True)
        elif target.exists():
            if not target.is_file() or not filecmp.cmp(path, target, shallow=False):
                raise ValueError(f"Conflicting publish outputs: {path.relative_to(source)} ({source.name}).")
        else:
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(path, target)


def linux_runtime_filter(member, destination):
    path = Path(member.name)
    if path.is_relative_to("share") or path.is_relative_to("lib/python3.12/test"):
        return None
    return tarfile.data_filter(member, destination)


def add_runtime(archive, rid, payload):
    if rid == "win-x64":
        runtime = payload / "python-runtime" / "win64"
        with zipfile.ZipFile(archive) as bundled:
            bundled.extractall(runtime)
        executable = runtime / "python.exe"
    else:
        runtime = payload / "python-runtime" / "linux"
        with tarfile.open(archive, "r:gz") as bundled:
            bundled.extractall(runtime, filter=linux_runtime_filter)
        executable = runtime / "bin" / "python"
    if not executable.is_file() or not os.access(executable, os.X_OK):
        raise ValueError(f"Bundled executable is missing or not executable: {executable}.")
    return executable


def smoke_test(payload, python, rid):
    suffix = ".exe" if rid == "win-x64" else ""
    for name in ("Mars.Daemon", "Mars App", "mars"):
        path = payload / (name + suffix)
        if not path.is_file() or not os.access(path, os.X_OK):
            raise ValueError(f"Missing app executable: {path}.")
    subprocess.run([payload / ("mars" + suffix), "--help"], cwd=payload, check=True, timeout=30,
                   stdout=subprocess.DEVNULL)
    missing_arg = subprocess.run([payload / ("mars" + suffix), "--set-port"], cwd=payload,
                                 capture_output=True, text=True, timeout=30)
    if missing_arg.returncode != 2 or "port number" not in missing_arg.stderr:
        raise ValueError("Packaged CLI did not report a missing argument correctly.")
    result = subprocess.run([python, "-B", payload / "mars-server" / "server.py", "--dump-schema"], cwd=payload,
                            check=True, capture_output=True, encoding="utf-8", timeout=30)
    json.loads(result.stdout)


def write_archive(payload, archive, rid):
    if rid == "win-x64":
        with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as output:
            for path in sorted(payload.rglob("*")):
                if path.is_file():
                    output.write(path, path.relative_to(payload))
    else:
        with tarfile.open(archive, "w:gz", compresslevel=6) as output:
            for path in sorted(payload.iterdir()):
                output.add(path, arcname=path.name)


def publish(args):
    host = {"Windows": "win-x64", "Linux": "linux-x64"}.get(platform.system())
    if host != args.rid or platform.machine().lower() not in {"x86_64", "amd64"}:
        raise ValueError(f"Publishing {args.rid} requires an x64 runner for that operating system.")

    output = ROOT / "artifacts" / "publish"
    output.mkdir(parents=True, exist_ok=True)
    suffix = "zip" if args.rid == "win-x64" else "tar.gz"
    filename = f"MARS-{args.version}-{args.rid}.{suffix}"
    final_payload = output / args.rid
    if final_payload.exists():
        raise ValueError(f"Move or remove the previous staging directory before publishing: {final_payload}.")

    with tempfile.TemporaryDirectory(prefix=f".{args.rid}-", dir=output) as temp:
        work = Path(temp)
        runtime = runtime_archive(args, work)
        payload = work / "payload"
        payload.mkdir()
        for project in PROJECTS:
            target = work / project
            subprocess.run([
                args.dotnet, "publish", ROOT / project / f"{project}.csproj", "-c", "Release",
                "-r", args.rid, "--self-contained", "true", "--output", target,
                f"-p:Version={args.version}", "--nologo",
            ], cwd=ROOT, check=True)
            merge_publish(target, payload)
        shutil.copy2(ROOT / "LICENSE", payload / "LICENSE")
        python = add_runtime(runtime, args.rid, payload)
        smoke_test(payload, python, args.rid)
        if not args.stage_only:
            write_archive(payload, work / filename, args.rid)
        payload.rename(final_payload)
        if not args.stage_only:
            (work / filename).replace(output / filename)
            print(f"Archive: {output / filename}")
    print(f"Payload: {final_payload}")


def main():
    parser = argparse.ArgumentParser(description="Build one native MARS distribution.")
    parser.add_argument("rid", choices=RUNTIMES)
    parser.add_argument("--version", required=True)
    runtime = parser.add_mutually_exclusive_group()
    runtime.add_argument("--download-runtime", action="store_true", help="Download the legacy pinned runtime.")
    runtime.add_argument("--runtime-dir", type=Path, help="Directory with CI runtime assets and SHA256SUMS.txt.")
    parser.add_argument("--stage-only", action="store_true", help="Prepare the payload without creating a portable archive.")
    parser.add_argument("--dotnet", default="dotnet")
    args = parser.parse_args()
    if not re.fullmatch(r"\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", args.version):
        parser.error("--version must be a version such as 1.0.0 or 1.1.0-preview.1")
    try:
        publish(args)
    except (OSError, ValueError, tarfile.TarError, zipfile.BadZipFile, subprocess.SubprocessError) as exc:
        if isinstance(exc, subprocess.CalledProcessError) and exc.stderr:
            print(exc.stderr.rstrip(), file=sys.stderr)
        parser.exit(1, f"Publish failed: {exc}\n")


if __name__ == "__main__":
    main()
