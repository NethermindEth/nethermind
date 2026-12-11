-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Evm.Precompiles.CurveInputs.PointEvaluation

/-! # Point evaluation: the call

`RunInternal` returns EthLib's output, under the native contract and `RejectsNoncanonical`. -/

namespace PointEvaluationProof
open EthLib.Base EthLib.Execution.Evm.Precompiles.PointEvaluation EthLib.Cryptography.Kzg
open EthLib.Cryptography.Bls CurveInputsProof KzgProof.BlsModulus

set_option maxHeartbeats 50000

open Classical in
/-- EthLib's call, with the gas paid, on 192 bytes. -/
theorem pointEvaluation_toOption {data : ByteArray} {gas : Nat} (size : data.size = INPUT_BYTES)
    (enough : GAS_POINT_EVALUATION ≤ gas) :
    (pointEvaluation data gas).toOption =
      if kzgCommitmentToVersionedHash ⟨readBytes data 96 48 (by simp [size, INPUT_BYTES])⟩ =
          ⟨readBytes data 0 32 (by simp [size, INPUT_BYTES])⟩ ∧
        verifyKzgProof (readBytes data 96 48 (by simp [size, INPUT_BYTES]))
          (readBytes data 32 32 (by simp [size, INPUT_BYTES]))
          (readBytes data 64 32 (by simp [size, INPUT_BYTES]))
          (readBytes data 144 48 (by simp [size, INPUT_BYTES])) = .ok true
      then some output else none := by
  unfold pointEvaluation
  rw [dite_eq_left size]
  simp only [Nat.not_lt.mpr enough, ↓reduceIte]
  by_cases hash : kzgCommitmentToVersionedHash ⟨readBytes data 96 48 (by simp [size, INPUT_BYTES])⟩ =
      ⟨readBytes data 0 32 (by simp [size, INPUT_BYTES])⟩
  · cases verified : verifyKzgProof (readBytes data 96 48 (by simp [size, INPUT_BYTES]))
        (readBytes data 32 32 (by simp [size, INPUT_BYTES]))
        (readBytes data 64 32 (by simp [size, INPUT_BYTES]))
        (readBytes data 144 48 (by simp [size, INPUT_BYTES])) with
    | error e =>
      simp [hash, verified, bind, Except.bind, Except.toOption, throw, throwThe, MonadExceptOf.throw]
    | ok holds =>
      cases holds <;>
        simp [hash, verified, bind, Except.bind, pure, Except.pure, Except.toOption, throw, throwThe,
          MonadExceptOf.throw]
  · simp [hash, bind, Except.bind, Except.toOption, throw, throwThe, MonadExceptOf.throw]

/-- With the gas paid, `RunInternal` returns EthLib's output, and fails where EthLib does. -/
theorem run_eq {native : Native} (valid : native.Valid) (rejects : RejectsNoncanonical)
    (input : List UInt8) {gas : Nat} (enough : GAS_POINT_EVALUATION ≤ gas) :
    run native input = ((pointEvaluation ⟨input.toArray⟩ gas).toOption).map (·.data.toList) := by
  by_cases fits : input.length = kzgInputBytes
  · have size : (⟨input.toArray⟩ : ByteArray).size = INPUT_BYTES := by rw [size_mk]; exact fits
    have inside : ∀ offset length, offset + length ≤ kzgInputBytes →
        offset + length ≤ (⟨input.toArray⟩ : ByteArray).size := fun _ _ h => by rw [size_mk, fits]; exact h
    rw [pointEvaluation_toOption size enough]
    simp only [run, ite_eq_left fits]
    rw [slice_eq_readBytes (inside 0 32 (by decide)), slice_eq_readBytes (inside 32 32 (by decide)),
      slice_eq_readBytes (inside 64 32 (by decide)), slice_eq_readBytes (inside 96 48 (by decide)),
      slice_eq_readBytes (inside 144 48 (by decide)), versionedHash_eq valid]
    by_cases hash : kzgCommitmentToVersionedHash ⟨readBytes ⟨input.toArray⟩ 96 48 (inside 96 48 (by decide))⟩ =
        ⟨readBytes ⟨input.toArray⟩ 0 32 (inside 0 32 (by decide))⟩
    · have bytes : (kzgCommitmentToVersionedHash
            ⟨readBytes ⟨input.toArray⟩ 96 48 (inside 96 48 (by decide))⟩).bytes.toList =
          (readBytes ⟨input.toArray⟩ 0 32 (inside 0 32 (by decide))).toList := by
        rw [hash]
      rw [ite_eq_left bytes]
      by_cases verified : verifyKzgProof (readBytes ⟨input.toArray⟩ 96 48 (inside 96 48 (by decide)))
          (readBytes ⟨input.toArray⟩ 32 32 (inside 32 32 (by decide)))
          (readBytes ⟨input.toArray⟩ 64 32 (inside 64 32 (by decide)))
          (readBytes ⟨input.toArray⟩ 144 48 (inside 144 48 (by decide))) = .ok true
      · rw [ite_eq_left ((verifyProof_iff valid rejects _ _ _ _).mpr verified), ite_eq_left (And.intro hash verified),
          successResult_eq]
        all_goals rfl
      · rw [ite_eq_right (mt (verifyProof_iff valid rejects _ _ _ _).mp verified),
          ite_eq_right (not_and_of_not_right _ verified)]
        all_goals rfl
    · have bytes : (kzgCommitmentToVersionedHash
            ⟨readBytes ⟨input.toArray⟩ 96 48 (inside 96 48 (by decide))⟩).bytes.toList ≠
          (readBytes ⟨input.toArray⟩ 0 32 (inside 0 32 (by decide))).toList := fun same =>
        hash (congrArg VersionedHash.mk (Vector.toList_inj.mp same))
      rw [ite_eq_right bytes, ite_eq_right (not_and_of_not_left _ hash)]
      all_goals rfl
  · have size : (⟨input.toArray⟩ : ByteArray).size ≠ INPUT_BYTES := by rw [size_mk]; exact fits
    simp only [run, ite_eq_right fits]
    unfold pointEvaluation
    rw [dite_eq_right size]
    rfl

end PointEvaluationProof
