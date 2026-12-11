# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
"""Exits 0 when a change to verification/lakefile.toml or verification/gates.json only adds
modules or gates, so it cannot affect an existing gate.

Usage: python3 additive-change.py <old file> <new file>

Allowed in lakefile.toml: an existing `lean_lib` gaining `globs`, and a new `lean_lib` with only
`name` and `globs`. Allowed in gates.json: new entries in `gates`, with names not already used.
Anything else (a removed glob or gate, a changed key, a new `srcDir`, a pin, a default) exits 1,
and the caller then runs every gate.
"""

import json
import sys
import tomllib


def by_name(entries: list) -> dict:
    named = {entry.get("name"): entry for entry in entries}
    if len(named) != len(entries):
        sys.exit(1)
    return named


def without_globs(lib: dict) -> dict:
    return {key: value for key, value in lib.items() if key != "globs"}


def lakefile_additive(old: dict, new: dict) -> bool:
    old_libs, new_libs = by_name(old.pop("lean_lib", [])), by_name(new.pop("lean_lib", []))
    for name, lib in old_libs.items():
        added = new_libs.get(name)
        if added is None or without_globs(lib) != without_globs(added):
            return False
        if any(glob not in added.get("globs", []) for glob in lib.get("globs", [])):
            return False
    return old == new and all(name in old_libs or set(lib) <= {"name", "globs"} for name, lib in new_libs.items())


def gates_additive(old: dict, new: dict) -> bool:
    old_gates, new_gates = by_name(old.pop("gates", [])), by_name(new.pop("gates", []))
    return old == new and all(new_gates.get(name) == gate for name, gate in old_gates.items())


old_path, new_path = sys.argv[1:]
if new_path.endswith("lakefile.toml"):
    with open(old_path, "rb") as old_file, open(new_path, "rb") as new_file:
        additive = lakefile_additive(tomllib.load(old_file), tomllib.load(new_file))
elif new_path.endswith("gates.json"):
    with open(old_path) as old_file, open(new_path) as new_file:
        additive = gates_additive(json.load(old_file), json.load(new_file))
else:
    additive = False
sys.exit(0 if additive else 1)
