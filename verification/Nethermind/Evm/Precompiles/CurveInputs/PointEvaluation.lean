-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Evm.Precompiles.PointEvaluation
import Nethermind.Crypto.Kzg.BlsModulus
import Nethermind.Evm.Precompiles.CurveInputs.Bytes

/-!
# Point evaluation: input handling and gas

Transcriptions of the managed code of `KzgPointEvaluationPrecompile` and of
`KzgPolynomialCommitments.TryComputeCommitmentHashV1` and `VerifyProof` (EIP-4844), proved equal to
EthLib's `Execution/Evm/Precompiles/PointEvaluation`. SHA-256 and blst, which decode the points and
check the pairing, are an assumed contract (`Native.Valid`).
-/

namespace PointEvaluationProof
open EthLib.Base EthLib.Execution.Evm.Precompiles.PointEvaluation EthLib.Cryptography.Kzg
open EthLib.Cryptography.Bls CurveInputsProof KzgProof.BlsModulus

/-! ## Constants -/

/-- `RequiredInputLength`. -/
macro "kzgInputBytes" : term => `(192)

theorem kzgInputBytes_eq : (kzgInputBytes : Nat) = INPUT_BYTES := rfl

/-- `BaseGasCost`; `DataGasCost` is 0. -/
macro "pointEvaluationGas" : term => `(50000)

theorem pointEvaluationGas_eq : (pointEvaluationGas : Nat) = GAS_POINT_EVALUATION := rfl

/-- The bytes of a compressed `G1` point: a commitment or a proof. -/
macro "compressedG1Bytes" : term => `(48)

/-- Where `z` starts in the call data, after the versioned hash. -/
macro "zOffset" : term => `(32)

/-- Where `y` starts in the call data. -/
macro "yOffset" : term => `(64)

/-- Where the commitment starts in the call data. -/
macro "commitmentOffset" : term => `(96)

/-- Where the proof starts in the call data. -/
macro "proofOffset" : term => `(144)

/-- The call data is the versioned hash, `z` and `y`, then the commitment and the proof, as in
    EthLib's `pointEvaluation`. -/
theorem layout : (zOffset : Nat) = blsScalarBytes ∧ (yOffset : Nat) = zOffset + blsScalarBytes ∧
    (commitmentOffset : Nat) = yOffset + blsScalarBytes ∧
    (proofOffset : Nat) = commitmentOffset + compressedG1Bytes ∧
    (kzgInputBytes : Nat) = proofOffset + compressedG1Bytes :=
  ⟨rfl, rfl, rfl, rfl, rfl⟩

/-- `KzgBlobHashVersionV1`. -/
macro "versionByte" : term => `(1)

theorem versionByte_eq : (versionByte : UInt8) = VERSIONED_HASH_VERSION_KZG := rfl

/-! ## The modulus -/

/-- `BlsModulusBigEndian` as bytes. -/
def blsModulus : List UInt8 := blsModulusBytes.map UInt8.ofBitVec

/-- `BlsModulusBigEndian` is EthLib's `Fr.modulus`, big-endian. -/
theorem blsModulus_eq : blsModulus = (ByteOrder.toBE blsScalarBytes Fr.modulus).toList := by
  decide +kernel

theorem ofBE_blsModulus : ByteOrder.ofBE blsModulus = Fr.modulus := by
  rw [blsModulus_eq]
  exact ByteOrder.ofBE_toBE_of_lt (by decide)

/-- `IsCanonicalFieldElement`: 32 bytes, below `BlsModulusBigEndian` in `SequenceCompareTo`. -/
def isCanonical (element : List UInt8) : Bool :=
  element.length == blsScalarBytes && lexLt element blsModulus

/-- `IsCanonicalFieldElement` holds exactly for a 32-byte big-endian number below `BLS_MODULUS`. -/
theorem isCanonical_iff {element : List UInt8} (length : element.length = blsScalarBytes) :
    isCanonical element = true ↔ ByteOrder.ofBE element < Fr.modulus := by
  have same : element.length = blsModulus.length := by rw [length]; rfl
  simp only [isCanonical, length, beq_self_eq_true, Bool.true_and]
  rw [lexLt_iff _ _ same, ofBE_blsModulus]

/-! ## Native code -/

/-- What the C# calls natively. -/
structure Native where
  /-- SHA-256 (`ThreadSha256.TryHashDataArm` or `SHA256.TryHashData`). -/
  sha256 : List UInt8 → List UInt8
  /-- `VerifyProof` past its length and canonical checks: blst decodes the commitment and the proof
      into the `G1` subgroup and checks the pairing. -/
  verifyPoints : List UInt8 → List UInt8 → List UInt8 → List UInt8 → Bool

/-- The contract the C# assumes of its native code: SHA-256, and blst agreeing with EthLib's
    `verifyKzgProof` on canonical scalars. -/
structure Native.Valid (native : Native) : Prop where
  sha256_eq : ∀ commitment : Vector UInt8 48,
    native.sha256 commitment.toList = (EthLib.Cryptography.Hash.Sha256.hash32 (packBytes commitment)).toList
  verifyPoints_iff : ∀ (commitment proof : Vector UInt8 48) (z y : Vector UInt8 32),
    ByteOrder.ofBE z.toList < Fr.modulus → ByteOrder.ofBE y.toList < Fr.modulus →
      (native.verifyPoints commitment.toList z.toList y.toList proof.toList = true ↔
        verifyKzgProof commitment z y proof = .ok true)

/-- `bytes` as a vector of `n` bytes, the type the contract is stated over. -/
def asVector (n : Nat) (bytes : List UInt8) : Option (Vector UInt8 n) :=
  if h : bytes.length = n then some ⟨bytes.toArray, by simpa using h⟩ else none

theorem asVector_toList {n : Nat} (v : Vector UInt8 n) : asVector n v.toList = some v := by
  unfold asVector
  rw [dite_eq_left (by simp)]
  congr 1

/-- A model of the native code that meets the contract: EthLib's SHA-256 and `verifyKzgProof`. -/
def referenceNative : Native where
  sha256 bytes := match asVector 48 bytes with
    | some commitment => (EthLib.Cryptography.Hash.Sha256.hash32 (packBytes commitment)).toList
    | none => []
  verifyPoints commitment z y proof :=
    match asVector 48 commitment, asVector 32 z, asVector 32 y, asVector 48 proof with
    | some commitment, some z, some y, some proof =>
      match verifyKzgProof commitment z y proof with
      | .ok true => true
      | _ => false
    | _, _, _, _ => false

/-- The contract is satisfiable. -/
theorem referenceNative_valid : referenceNative.Valid where
  sha256_eq commitment := by simp [referenceNative, asVector_toList]
  verifyPoints_iff commitment proof z y _ _ := by
    simp only [referenceNative, asVector_toList]
    split <;> simp_all

/-- EthLib's `verifyKzgProof` rejects a scalar that is not below `Fr.modulus`. EthLib proves the
    decoding this rests on, `Fr.fromBytesBE_ok`, in a module that needs Mathlib, which the pinned
    EthLib build leaves out, so the theorems take it as a hypothesis. -/
def RejectsNoncanonical : Prop :=
  ∀ (commitment proof : Vector UInt8 48) (z y : Vector UInt8 32),
    ¬(ByteOrder.ofBE z.toList < Fr.modulus ∧ ByteOrder.ofBE y.toList < Fr.modulus) →
      verifyKzgProof commitment z y proof ≠ .ok true

/-! ## The call -/

/-- `TryComputeCommitmentHashV1` on a 48-byte commitment: SHA-256, with its first byte set to the
    version. -/
def versionedHash (native : Native) (commitment : List UInt8) : List UInt8 :=
  (native.sha256 commitment).set 0 versionByte

/-- `VerifyProof`, once the trusted setup's lines are loaded. -/
def verifyProof (native : Native) (commitment z y proof : List UInt8) : Bool :=
  commitment.length == compressedG1Bytes && proof.length == compressedG1Bytes &&
    isCanonical z && isCanonical y && native.verifyPoints commitment z y proof

/-- `_successResult`: `FIELD_ELEMENTS_PER_BLOB` and `BLS_MODULUS`, as 32-byte big-endian words. -/
def successResult : List UInt8 :=
  [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 16, 0,
    115, 237, 167, 83, 41, 157, 125, 72, 51, 57, 216, 8, 9, 161, 216, 5, 83, 189, 164, 2, 255, 254,
    91, 254, 255, 255, 255, 255, 0, 0, 0, 1]

theorem successResult_eq : successResult = output.data.toList := by
  decide +kernel

/-- `RunInternal`: the output, or none for a failure, which consumes all the gas. -/
def run (native : Native) (input : List UInt8) : Option (List UInt8) :=
  if input.length = kzgInputBytes then
    let hash := slice input 0 blsScalarBytes
    let z := slice input zOffset blsScalarBytes
    let y := slice input yOffset blsScalarBytes
    let commitment := slice input commitmentOffset compressedG1Bytes
    let proof := slice input proofOffset compressedG1Bytes
    if versionedHash native commitment = hash then
      if verifyProof native commitment z y proof then some successResult else none
    else none
  else none

/-- The hash `TryComputeCommitmentHashV1` writes is EthLib's versioned hash. -/
theorem versionedHash_eq {native : Native} (valid : native.Valid) (commitment : Vector UInt8 48) :
    versionedHash native commitment.toList =
      (kzgCommitmentToVersionedHash ⟨commitment⟩).bytes.toList := by
  simp [versionedHash, valid.sha256_eq, kzgCommitmentToVersionedHash, Vector.toList_set,
    VERSIONED_HASH_VERSION_KZG]

/-- `VerifyProof` holds exactly when EthLib's `verifyKzgProof` does. -/
theorem verifyProof_iff {native : Native} (valid : native.Valid) (rejects : RejectsNoncanonical)
    (commitment proof : Vector UInt8 48) (z y : Vector UInt8 32) :
    verifyProof native commitment.toList z.toList y.toList proof.toList = true ↔
      verifyKzgProof commitment z y proof = .ok true := by
  have canonicalZ := isCanonical_iff (element := z.toList) (by simp)
  have canonicalY := isCanonical_iff (element := y.toList) (by simp)
  by_cases both : ByteOrder.ofBE z.toList < Fr.modulus ∧ ByteOrder.ofBE y.toList < Fr.modulus
  · rw [← valid.verifyPoints_iff commitment proof z y both.1 both.2]
    simp [verifyProof, canonicalZ.mpr both.1, canonicalY.mpr both.2]
  · constructor
    · intro holds
      simp only [verifyProof, Bool.and_eq_true] at holds
      exact absurd ⟨canonicalZ.mp holds.1.1.2, canonicalY.mp holds.1.2⟩ both
    · intro holds
      exact absurd holds (rejects commitment proof z y both)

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
