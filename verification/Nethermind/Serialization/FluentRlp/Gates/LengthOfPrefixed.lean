-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Serialization.FluentRlp.Gates.LengthOfPrefixed.Contract

/-!
# `RlpCodec.LengthOfString` and `RlpCodec.LengthOfSequence`

Both forward their argument to `LengthOfPrefixed`, so one proof serves the two gates: the entry is
method 0 of either extraction.
-/

open CIL.Safety

namespace RlpProof.LengthOfPrefixed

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
