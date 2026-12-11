# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
"""Exits 0 when a lakefile.toml change can only add modules, so it cannot affect an existing gate.

Usage: python3 lakefile-local.py <old lakefile.toml> <new lakefile.toml>

Allowed: an existing `lean_lib` gaining `globs`, and a new `lean_lib` with only `name` and `globs`.
Anything else (a removed glob, a changed key, a new `srcDir`, a pin, a package option) exits 1, and
the caller then runs every gate.
"""

import sys
import tomllib


def lean_libs(lakefile: dict) -> dict:
    libs = lakefile.pop("lean_lib", [])
    named = {lib.get("name"): lib for lib in libs}
    if len(named) != len(libs):
        sys.exit(1)
    return named


def without_globs(lib: dict) -> dict:
    return {key: value for key, value in lib.items() if key != "globs"}


with open(sys.argv[1], "rb") as old_file, open(sys.argv[2], "rb") as new_file:
    old, new = tomllib.load(old_file), tomllib.load(new_file)
old_libs, new_libs = lean_libs(old), lean_libs(new)

local = old == new
for name, lib in old_libs.items():
    added = new_libs.get(name)
    local = local and added is not None and without_globs(lib) == without_globs(added) and all(
        glob in added.get("globs", []) for glob in lib.get("globs", [])
    )
for name, lib in new_libs.items():
    local = local and (name in old_libs or set(lib) <= {"name", "globs"})

sys.exit(0 if local else 1)
