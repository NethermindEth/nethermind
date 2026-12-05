#!/usr/bin/env python3
import gzip
import hashlib
import json
from pathlib import Path
import sys

fixtures, output = Path(sys.argv[1]), Path(sys.argv[2])
output.mkdir(parents=True)
files = {}


def pack(name, path):
    data = path.read_bytes()
    files[name] = {"length": len(data), "sha256": hashlib.sha256(data).hexdigest()}
    (output / (name + ".gz")).write_bytes(gzip.compress(data, mtime=0))
    return json.loads(data)


cases = sorted(path.name for path in (fixtures / "streaming-v2").glob("*.json") if path.name != "manifest.json")
for fixture in {pack(name, fixtures / "streaming-v2" / name)["fixture"] for name in cases}:
    for name, source in ((".genesis.json", "l2-genesis.json"), (".l1-genesis.json", "l1-genesis.json"), (".identity.json", "identity.json")):
        pack(fixture + name, fixtures / fixture / source)
(output / "provenance.json").write_text(json.dumps({"cases": cases, "files": files}, indent=2) + "\n")
