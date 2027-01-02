-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Lean

/-! Prints the root namespace of every theorem declared in the given modules, one per line, for
    `leancil audit-library --prefix`. Private theorems count by their user name, as in the audit;
    equation lemmas, which Lean generates on demand, do not.
    Run from the Lake package: `lake env lean --run theorem-namespaces.lean Module...`. -/

open Lean

def main (modules : List String) : IO UInt32 := do
  if modules.isEmpty then
    IO.eprintln "Usage: lake env lean --run theorem-namespaces.lean Module..."
    return 1
  initSearchPath (← findSysroot)
  let names := modules.map String.toName
  let env ← importModules (names.toArray.map ({ module := · })) {}
  let mut roots : NameSet := {}
  for m in env.header.moduleNames, data in env.header.moduleData do
    unless names.contains m do continue
    for c in data.constNames do
      let user := (privateToUserName? c).getD c
      -- Equation lemmas of a definition from another module are realized where first used.
      if let .str _ suffix := user then
        if Meta.isEqnLikeSuffix suffix then continue
      if let some (.thmInfo _) := env.find? c then
        roots := roots.insert user.getRoot
  for root in roots.toList.mergeSort (·.toString < ·.toString) do
    IO.println root
  return 0
