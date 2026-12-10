-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import CIL.Safety.Forwarders
import CIL.MethodIdentity
import Nethermind.Serialization.FluentRlp.Prefix

/-!
# `RlpCodec.LengthOfString` and `RlpCodec.LengthOfSequence`

Both forward their argument to `LengthOfPrefixed`, so one proof serves the two gates: the entry is
method 0 of either extraction, and `LengthOfPrefixed` is bound by its signature.
-/

open CIL.Safety
open CIL (W32)

namespace RlpProof.LengthOfPrefixed

bind_method prefixed prefixedBody :=
  "System.Int32 Nethermind.Serialization.FluentRlp.RlpCodec::LengthOfPrefixed(System.Int32)"

/-- The size of the encoding of a payload of `length` bytes: its prefix and the payload.

    The length must be at most `int.MaxValue - 5`, where the checked sum still fits an `int`; the
    caller's memory must hold the string literal `"length"` that `ThrowIfNegative` names. -/
def contract : MethodContract W32 W32 where
  args length := [.scalar (.i32 length)]
  results size := [.scalar (.i32 size)]
  pre length memory := length.toNat ≤ 2147483642 ∧ ∃ literal : Reference,
    memory.literals.lookup "length" = some literal ∧
    formObject memory (.address literal) = .ok (.object (.address literal))
  footprint _ := []
  post length initial final size :=
    final = initial ∧ size.toNat = length.toNat + prefixSize length.toNat

private theorem prefixLadder_le (length : Nat) : prefixLadder length ≤ 5 := by
  unfold prefixLadder
  split <;> (try split) <;> (try split) <;> (try split) <;> omega

set_option hygiene false in
/-- Steps `LengthOfPrefixed` to its return once the ladder's result `k` is fixed: a branch the
    facts in context refute is closed by `omega`, the other is stepped on. -/
local macro "walk " k:num : tactic => `(tactic| (
  have add : CIL.checkedValues .add true (.i32 length) (.i32 (BitVec.ofNat 32 $k)) =
      .ok (.i32 (length + BitVec.ofNat 32 $k)) :=
    CIL.checkedValues_add_signed_i32 (by simp only [BitVec.reduceToInt]; exact ⟨by omega, by omega⟩)
  cil_checked_steps [literalObject_of_lookup bound, formed, outcome, add]
  iterate 4 (try (split <;> (first | (exfalso; omega) | cil_checked_steps [add])))))

/-- `LengthOfPrefixed` meets `contract`. -/
theorem prefixed_holds : contract.Holds Extracted.program prefixed := by
  rintro length memory ⟨small, literal, bound, formed⟩
  have toInt : length.toInt = (length.toNat : Int) := BitVec.toInt_eq_toNat_of_lt (by omega)
  have nonneg : ¬length.toInt < 0 := by omega
  have outcome : zeroGuardOutcome .negative 32 true (.i32 length) = .ok () := by
    simp [zeroGuardOutcome, CIL.guardOperand, CIL.ZeroGuard.throws, nonneg]
  have ladder := prefixLadder_le length.toNat
  have sized := prefixLadder_eq length.toNat (by omega)
  refine MethodContract.Holds.intro memory (length + BitVec.ofNat 32 (prefixLadder length.toNat))
    ?_ (Confined.refl _ memory) ⟨rfl, ?_⟩
  rotate_left
  · show (length + BitVec.ofNat 32 (prefixLadder length.toNat)).toNat =
      length.toNat + prefixSize length.toNat
    rw [BitVec.toNat_add, BitVec.toNat_ofNat]
    omega
  show ∃ fuel, invoke Extracted.program fuel prefixed [.scalar (.i32 length)] memory =
    .ok (memory, [.scalar (.i32 (length + BitVec.ofNat 32 (prefixLadder length.toNat)))])
  by_cases h1 : length.toNat ≤ 55
  · rw [show prefixLadder length.toNat = 1 by simp [prefixLadder, h1]]
    walk 1
  by_cases h2 : length.toNat < 0x100
  · rw [show prefixLadder length.toNat = 2 by simp [prefixLadder, h1, h2]]
    walk 2
  by_cases h3 : length.toNat < 0x10000
  · rw [show prefixLadder length.toNat = 3 by simp [prefixLadder, h1, h2, h3]]
    walk 3
  by_cases h4 : length.toNat < 0x1000000
  · rw [show prefixLadder length.toNat = 4 by simp [prefixLadder, h1, h2, h3, h4]]
    walk 4
  rw [show prefixLadder length.toNat = 5 by simp [prefixLadder, h1, h2, h3, h4]]
  walk 5

/-- `LengthOfString` and `LengthOfSequence` return the size of the encoding of a payload of
    `length` bytes, `prefixSize length + length`, for every length up to `int.MaxValue - 5`. -/
theorem correctness : contract.Holds Extracted.program 0 :=
  prefixed_holds.forward (forwarded := contract.args) (loads := [0]) (narrow := none)
    Extracted.program_method0 prefixed.found
    ⟨rfl, rfl, rfl, rfl, rfl, rfl, rfl, rfl⟩ (fun _ => rfl)
    (fun _ _ _ => plainLoads_unchanged (by decide) _)
    (fun _ _ _ _ member => .inl member)
    (fun _ _ _ => rfl) (fun _ _ _ _ _ => trivial)
#print axioms correctness

end RlpProof.LengthOfPrefixed
