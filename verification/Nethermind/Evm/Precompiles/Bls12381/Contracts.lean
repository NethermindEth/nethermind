-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL
import Nethermind.Evm.Precompiles.Bls12381.Encoding

/-! Contracts for the `Bls12381Affine` methods that the LeanCIL pin cannot extract yet, stated
    against their intended extraction so that a gate can prove them once it can. -/

namespace Bls12381Proof
open CIL.Safety
open CIL (W32 W64)
open EthLib.Cryptography.Bls (Fp)

/-- The integer of six little-endian 64-bit words held as `W64`, an `Fp` as blst stores it. -/
def fieldValue (words : List W64) : Nat := wordsValue (words.map fun word => ⟨word⟩)

/-- `TryInvertPlain(Fp* value, Fp* inverse, int maxBatches)`, for a reduced value and a cap of
    1 to `MaxBatches = 18` batches, so that the cap alone ends the loop: it writes only
    the 48 bytes at `inverse` and returns `false` for zero; when it returns `false`, `inverse` is
    unchanged; when it returns `true`, `inverse` holds the inverse of `value` modulo `p`, as
    integers. `Divsteps.correct` is this
    contract's arithmetic. -/
def tryInvertPlainContract : MethodContract (Reference × Reference × List W64 × W32) W32 where
  args input := [.reference (.address input.1), .reference (.address input.2.1),
    .scalar (.i32 input.2.2.2)]
  results returned := [.scalar (.i32 returned)]
  pre input memory := memory.WellFormed ∧ form memory input.1 = .ok input.1 ∧
    form memory input.2.1 = .ok input.2.1 ∧ input.2.2.1.length = 6 ∧
    Contents memory input.1 8 input.2.2.1 ∧ Writable memory input.2.1 8 0 6 ∧
    fieldValue input.2.2.1 < Fp.modulus ∧ 0 < input.2.2.2.toInt ∧ input.2.2.2.toInt ≤ 18
  footprint input := [(input.2.1, 8 * 6)]
  post input initial final returned :=
    (fieldValue input.2.2.1 = 0 → returned = 0) ∧
    (returned = 0 → read final input.2.1 (8 * 6) 1 = read initial input.2.1 (8 * 6) 1) ∧
    (returned ≠ 0 → ∃ inverse : List W64, inverse.length = 6 ∧
      Contents final input.2.1 8 inverse ∧ fieldValue inverse < Fp.modulus ∧
      fieldValue inverse * fieldValue input.2.2.1 % Fp.modulus = 1)

/-! Witnesses for `tryInvertPlainContract`'s precondition, and for the oddness `InverseMod2Pow62`'s
    contract requires of `PSigned[0]`, the only input the static constructor passes it. -/

example : (Fp.modulus % 2 ^ 62) % 2 = 1 := by decide

/-- `p - 1`, the largest reduced value, as six little-endian words. -/
def largestValue : List W64 :=
  [0xb9feffffffffaaaa#64, 0x1eabfffeb153ffff#64, 0x6730d2a0f6b0f624#64, 0x64774b84f38512bf#64,
    0x4b1ba7b6434bacd7#64, 0x1a0111ea397fe69a#64]

example : fieldValue largestValue = Fp.modulus - 1 := by decide

/-- `value = p - 1` in one caller buffer, room for the inverse in another, and either end of the
    batch cap, `MaxBatches` among them. -/
example (maxBatches : W32) (cap : maxBatches = 1#32 ∨ maxBatches = 18#32) :
    tryInvertPlainContract.pre (fixtureRef 0, fixtureRef 1, largestValue, maxBatches)
      (fixtureMemory 48 [largestValue.flatMap fun word => numberBytes word.toNat 8, []]) := by
  rcases cap with rfl | rfl <;>
  refine ⟨fixtureMemory_wellFormed _ _, rfl, rfl, rfl, ?_, ?_, by decide, by decide, by decide⟩
  all_goals first
    | intro i x h
      match i, h with
      | 0, h | 1, h | 2, h | 3, h | 4, h | 5, h => cases h; rfl
    | intro i hi
      match i, hi with
      | 0, _ | 1, _ | 2, _ | 3, _ | 4, _ | 5, _ => rfl

end Bls12381Proof
