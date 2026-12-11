-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import Nethermind.Serialization.FluentRlp.LeadingZeros

/-!
# `RlpWriter.LengthOfLength`

The number of bytes of a length in a long prefix, `4 - LeadingZeroCount((uint)length) / 8`.
-/

open CIL.Safety
open CIL (W32)
open EthLib.Base.ByteOrder (byteLength)

namespace RlpProof.LengthOfLength

/-- The number of bytes of `length`, read as a `uint`, in base 256 with no leading zero byte. -/
def contract : MethodContract W32 W32 where
  args length := [.scalar (.i32 length)]
  results size := [.scalar (.i32 size)]
  pre _ _ := True
  footprint _ := []
  post length initial final size := final = initial ∧ size.toNat = byteLength length.toNat

/-- `LengthOfLength` returns EthLib's `byteLength` of its argument, for every 32-bit argument. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro length memory -
  have bound := leadingZeros_le length
  refine MethodContract.Holds.intro memory (4#32 - BitVec.ofNat 32 (CIL.leadingZeros length / 8))
    ?_ (Confined.refl _ memory) ⟨rfl, ?_⟩
  · show ∃ fuel, invoke Extracted.program fuel 0 [.scalar (.i32 length)] memory =
      .ok (memory, [.scalar (.i32 (4#32 - BitVec.ofNat 32 (CIL.leadingZeros length / 8)))])
    have div := divideValues_eight (CIL.leadingZeros length) (by omega)
    have div' : CIL.divideValues true false (.i32 (BitVec.ofNat 32 (CIL.leadingZeros length)))
        (.i32 8) = .ok (.i32 (BitVec.ofNat 32 (CIL.leadingZeros length / 8))) := div
    cil_checked_steps [div, div']
  · show (4#32 - BitVec.ofNat 32 (CIL.leadingZeros length / 8)).toNat = byteLength length.toNat
    rw [BitVec.toNat_sub, BitVec.toNat_ofNat,
      Nat.mod_eq_of_lt (by omega : CIL.leadingZeros length / 8 < 2 ^ 32)]
    by_cases zero : length.toNat = 0
    · obtain rfl : length = 0#32 := BitVec.eq_of_toNat_eq zero
      first | rfl | decide
    · rw [← lengthOfLength_eq length zero]
      have four : (4#32).toNat = 4 := rfl
      rw [four]
      omega
#print axioms correctness

end RlpProof.LengthOfLength
