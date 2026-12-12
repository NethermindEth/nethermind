-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import CIL.Safety.EntryBinding
import CIL.Safety.CallingFields
import CIL.Safety.CallingTransport
import CIL.Safety.LocalSnapshotSteps
import CIL.Safety.FixtureMemory
import Nethermind.Core.Extensions.Bytes.Model
open CIL.Safety
open BytesProof

namespace BytesProof.AreEqual32

bind_entry entry (initial : Memory) (a b : Reference) (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address a), .reference (.address b)] from initial
    allocating formed

/-- `Vector256.op_Equality`, which LeanCIL models as `equalsAll 256`, on two complete vectors. -/
theorem checked_equalsAll256 (x y : BitVec 256) :
    checkedIntrinsic (.vector (.equalsAll 256)) [.v256 x, .v256 y] =
      .ok (.i32 (if x == y then 1 else 0)) := rfl

theorem eval_equalsAll256 (x y : BitVec 256) :
    CIL.evalIntrinsic (.vector (.equalsAll 256)) [.v256 x, .v256 y] =
      some (.i32 (if x == y then 1 else 0)) := rfl

/-- `Bytes.AreEqual32(ref a, ref b)` with each reference at 32 readable bytes. -/
def contract : MethodContract (Reference × Reference) (BitVec 32) where
  args refs := [.reference (.address refs.1), .reference (.address refs.2)]
  results v := [.scalar (.i32 v)]
  pre refs memory := ValidCall memory [⟨refs.1, wordBytes⟩, ⟨refs.2, wordBytes⟩] []
  footprint _ := []
  post refs initial _ v :=
    v = areEqual32 ((⟨refs.1, wordBytes⟩ : ArgumentView).bytes initial)
      ((⟨refs.2, wordBytes⟩ : ArgumentView).bytes initial)

/-- The precondition is satisfiable: two buffers of 32 readable bytes. -/
example : contract.pre (fixtureRef 0, fixtureRef 1) (fixtureMemory wordBytes [[], []]) :=
  fixtureMemory_validCall wordBytes _ _ _

/-- `Bytes.AreEqual32` returns `areEqual32` of the 32 bytes at each reference, which
    `areEqual32_eq_one_iff` makes `1` exactly when they are equal. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨a, b⟩ memory valid
  dsimp only [contract] at valid
  obtain ⟨entered, enter⟩ := entry.checked memory a b valid.wellFormed
  have frame := enter.frame []
  have loadedA : read memory a wordBytes 1 =
      .ok ((⟨a, wordBytes⟩ : ArgumentView).bytes memory) :=
    valid.input_snapshot ⟨a, wordBytes⟩ (by simp)
  have loadedB : read memory b wordBytes 1 =
      .ok ((⟨b, wordBytes⟩ : ArgumentView).bytes memory) :=
    valid.input_snapshot ⟨b, wordBytes⟩ (by simp)
  cil_contract_steps (snapshots := frame.snapshots)
    [enter.setup, loadedA, loadedB, checked_equalsAll256, eval_equalsAll256]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  -- No bare `rfl` on the result: a mismatch would make it evaluate the bytes read from memory.
  all_goals try first
    | exact Confined.refl _ _
    | exact frameConfined
    | (simp only [areEqual32, vectorOf]; done)
    | (simp only [areEqual32, vectorOf, BEq.comm]; done)
    | (simp [areEqual32, vectorOf, ArgumentView.bytes]; done)
#print axioms correctness

end BytesProof.AreEqual32
