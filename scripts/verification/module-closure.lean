-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Lean

/-! Prints every module in the import closure of the given modules, one per line, toolchain modules
    included. Run from the Lake package: `lake env lean --run module-closure.lean Module...`. -/

open Lean

def main (modules : List String) : IO UInt32 := do
  if modules.isEmpty then
    IO.eprintln "Usage: lake env lean --run module-closure.lean Module..."
    return 1
  initSearchPath (← findSysroot)
  let env ← importModules (modules.toArray.map ({ module := ·.toName })) {}
  for m in env.header.moduleNames do
    IO.println m
  return 0
