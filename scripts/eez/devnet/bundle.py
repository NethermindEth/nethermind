#!/usr/bin/env python3
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess


def libraries(executables, destination):
    destination.mkdir(exist_ok=True)
    base = {"libc.so.6", "libm.so.6", "libpthread.so.0", "libdl.so.2", "librt.so.1", "libresolv.so.2", "libutil.so.1"}
    for executable in executables:
        result = subprocess.run(["ldd", str(executable)], text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, check=False)
        if "not found" in result.stdout:
            raise ValueError("compiled executable has unresolved runtime libraries: " + str(executable))
        for match in re.finditer(r"=> (/[^\s]+)", result.stdout):
            source = Path(match[1])
            if source.name not in base and not (destination / source.name).exists():
                shutil.copy2(source, destination / source.name)


def tests(directory):
    root = Path(os.environ["EEZ_UPSTREAM"]).resolve()
    binaries = {}
    for line in (directory / "test-build.jsonl").read_text().splitlines():
        item = json.loads(line)
        if item.get("reason") == "compiler-artifact" and item.get("executable") and item["target"]["kind"] == ["test"]:
            binaries[item["target"]["name"]] = str(Path(item["executable"]).resolve().relative_to(root))
    (directory / "test-binaries.json").write_text(json.dumps(binaries, indent=2) + "\n")


def pack(directory):
    upstream = Path(os.environ["EEZ_UPSTREAM"]).resolve()
    runtime = Path(os.environ["EEZ_RUNTIME_DIR"])
    keep = directory / "executables"
    keep.mkdir()
    binaries = json.loads((directory / "test-binaries.json").read_text()).values()
    for relative in binaries:
        (keep / relative).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(upstream / relative, keep / relative)
    (keep / "target/ci-e2e").mkdir(parents=True, exist_ok=True)
    for name in ("eez-composer", "eez-follower", "eez-proof-signer"):
        shutil.copy2(runtime / name, keep / "target/ci-e2e" / name)
    libraries([*(upstream / name for name in binaries),
               *(path for path in runtime.iterdir() if path.is_file() and os.access(path, os.X_OK))], runtime / "lib")
    subprocess.run(["tar", "--exclude=./target", "--exclude=./artifacts", "--exclude=./broadcast",
                    "--exclude=./eez-core-protocol/tmp", "-C", str(upstream),
                    "-cf", str(directory / "sources.tar"), "."], check=True)
    subprocess.run(["tar", "-C", str(keep), "-rf", str(directory / "sources.tar"), "."], check=True)
    subprocess.run(["zstd", "-T0", "-3", "--rm", str(directory / "sources.tar")], check=True)
    shutil.rmtree(keep)
    subprocess.run(["tar", "-I", "zstd", "-C", str(runtime.parent), "-cf", str(directory / "runtime.tar.zst"), runtime.name], check=True)
    shutil.rmtree(runtime)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=("tests", "pack"))
    parser.add_argument("--directory", type=Path, required=True)
    args = parser.parse_args()
    {"tests": tests, "pack": pack}[args.mode](args.directory)


if __name__ == "__main__":
    main()
