#!/usr/bin/env python3
import base64
import gzip
import json
import os
import re
import sys

out_dir = sys.argv[1]
os.makedirs(out_dir, exist_ok=True)
for path in sys.argv[2:]:
    run = "".join(re.findall(r"\d", os.path.basename(path))) or os.path.basename(path)
    lines = [re.sub(r"^.*?\d{4}-\d\d-\d\dT[\d:.]+Z ", "", line.rstrip("\n")) for line in open(path, errors="replace")]
    for i, line in enumerate(lines):
        match = re.match(r"== (result-[\w-]+)\.json\.gz\.b64$", line)
        if not match or i + 1 >= len(lines):
            continue
        data = json.loads(gzip.decompress(base64.b64decode(lines[i + 1].strip())))
        data["label"] = f"run{run}-{data['label']}"
        target = os.path.join(out_dir, f"{match.group(1)}-{run}.json")
        with open(target, "w") as f:
            json.dump(data, f, indent=1)
        print(target)
