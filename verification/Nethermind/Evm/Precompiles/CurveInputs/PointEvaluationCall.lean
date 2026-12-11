-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Evm.Precompiles.CurveInputs.PointEvaluation

/-! # Point evaluation: the call

`RunInternal` returns EthLib's output, under the native contract and `RejectsNoncanonical`. -/

namespace PointEvaluationProof
open EthLib.Base EthLib.Execution.Evm.Precompiles.PointEvaluation EthLib.Cryptography.Kzg
open CurveInputsProof

/-- EthLib's call succeeds exactly when the input has 192 bytes, the gas is paid, the versioned hash
    names the commitment and the proof verifies; it then returns `output`. -/
theorem pointEvaluation_ok_iff (data : ByteArray) (gas : Nat) (out : ByteArray) :
    pointEvaluation data gas = .ok out ↔
      ∃ fits : data.size = INPUT_BYTES, GAS_POINT_EVALUATION ≤ gas ∧
        (kzgCommitmentToVersionedHash ⟨readBytes data 96 48 (by simp [fits, INPUT_BYTES])⟩).bytes =
          readBytes data 0 32 (by simp [fits, INPUT_BYTES]) ∧
        verifyKzgProof (readBytes data 96 48 (by simp [fits, INPUT_BYTES]))
          (readBytes data 32 32 (by simp [fits, INPUT_BYTES]))
          (readBytes data 64 32 (by simp [fits, INPUT_BYTES]))
          (readBytes data 144 48 (by simp [fits, INPUT_BYTES])) = .ok true ∧
        out = output := by
  unfold pointEvaluation
  by_cases fits : data.size = INPUT_BYTES
  · rw [dite_eq_left fits]
    simp only [bind, Except.bind, throw, throwThe, MonadExceptOf.throw, pure, Except.pure]
    split
    · rename_i short
      simp only [reduceCtorEq, false_iff, not_exists, not_and]
      intro _ paid
      omega
    split
    · rename_i _ differ
      simp only [reduceCtorEq, false_iff, not_exists, not_and]
      intro _ _ same
      exact absurd (congrArg VersionedHash.mk same) differ
    rename_i _ agree
    split
    · rename_i _ failed
      simp only [reduceCtorEq, false_iff, not_exists, not_and]
      intro _ _ _ accepted
      have contradiction := failed.symm.trans accepted
      cases contradiction
    · rename_i verdict verified
      cases verdict
      · simp only [Bool.not_false, ↓reduceIte, reduceCtorEq, false_iff, not_exists, not_and]
        intro _ _ _ accepted
        have contradiction := verified.symm.trans accepted
        cases contradiction
      · simp only [Bool.not_true, Bool.false_eq_true, ↓reduceIte, Except.ok.injEq]
        constructor
        · intro same
          exact ⟨fits, by omega, congrArg (·.bytes) (Decidable.not_not.mp agree), verified, same.symm⟩
        · intro ⟨_, _, _, _, same⟩
          exact same.symm
  · rw [dite_eq_right fits]
    simp only [reduceCtorEq, false_iff, not_exists]
    intro sized
    exact absurd sized fits

/-- A call that returns no output fails. -/
theorem map_toOption_eq_none {result : Except PointEvaluationError ByteArray}
    (never : ∀ out, result ≠ .ok out) : (result.toOption).map (·.data.toList) = none := by
  cases result with
  | error _ => rfl
  | ok out => exact absurd rfl (never out)

/-- With the gas paid, `RunInternal` returns EthLib's output, and fails where EthLib does. -/
theorem run_eq {native : Native} (valid : native.Valid) (rejects : RejectsNoncanonical)
    (input : List UInt8) {gas : Nat} (enough : GAS_POINT_EVALUATION ≤ gas) :
    run native input = ((pointEvaluation ⟨input.toArray⟩ gas).toOption).map (·.data.toList) := by
  by_cases fits : input.length = kzgInputBytes
  · have size : (⟨input.toArray⟩ : ByteArray).size = INPUT_BYTES := by rw [size_mk]; exact fits
    have inside : ∀ offset length, offset + length ≤ kzgInputBytes →
        offset + length ≤ (⟨input.toArray⟩ : ByteArray).size := fun _ _ h => by rw [size_mk, fits]; exact h
    simp only [run, ite_eq_left fits]
    rw [slice_eq_readBytes (inside 0 32 (by decide)), slice_eq_readBytes (inside 32 32 (by decide)),
      slice_eq_readBytes (inside 64 32 (by decide)), slice_eq_readBytes (inside 96 48 (by decide)),
      slice_eq_readBytes (inside 144 48 (by decide)), versionedHash_eq valid]
    by_cases hash : (kzgCommitmentToVersionedHash
          ⟨readBytes ⟨input.toArray⟩ 96 48 (inside 96 48 (by decide))⟩).bytes.toList =
        (readBytes ⟨input.toArray⟩ 0 32 (inside 0 32 (by decide))).toList
    · rw [ite_eq_left hash]
      by_cases verified : verifyProof native
          (readBytes ⟨input.toArray⟩ 96 48 (inside 96 48 (by decide))).toList
          (readBytes ⟨input.toArray⟩ 32 32 (inside 32 32 (by decide))).toList
          (readBytes ⟨input.toArray⟩ 64 32 (inside 64 32 (by decide))).toList
          (readBytes ⟨input.toArray⟩ 144 48 (inside 144 48 (by decide))).toList = true
      · rw [ite_eq_left verified, (pointEvaluation_ok_iff ⟨input.toArray⟩ gas output).mpr
          ⟨size, enough, Vector.toList_inj.mp hash, (verifyProof_iff valid rejects _ _ _ _).mp verified,
            rfl⟩, successResult_eq]
        all_goals rfl
      · rw [ite_eq_right verified]
        refine (map_toOption_eq_none fun out ok => ?_).symm
        obtain ⟨_, _, _, accepted, _⟩ := (pointEvaluation_ok_iff _ _ _).mp ok
        exact verified ((verifyProof_iff valid rejects _ _ _ _).mpr accepted)
    · rw [ite_eq_right hash]
      refine (map_toOption_eq_none fun out ok => ?_).symm
      obtain ⟨_, _, same, _, _⟩ := (pointEvaluation_ok_iff _ _ _).mp ok
      exact hash (congrArg Vector.toList same)
  · have size : (⟨input.toArray⟩ : ByteArray).size ≠ INPUT_BYTES := by rw [size_mk]; exact fits
    simp only [run, ite_eq_right fits]
    refine (map_toOption_eq_none fun out ok => ?_).symm
    obtain ⟨sized, _⟩ := (pointEvaluation_ok_iff _ _ _).mp ok
    exact size sized

#print axioms pointEvaluation_ok_iff
#print axioms run_eq

end PointEvaluationProof
