-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Evm.Precompiles.AltBn128
import EthLib.Execution.Proofs.Evm.Precompiles.AltBn128.Basic
import Nethermind.Evm.Precompiles.CurveInputs.Bytes

/-!
# BN254 add, mul and pairing check: input handling and gas

Transcriptions of the managed code of `BN254AddPrecompile`, `BN254MulPrecompile`,
`BN254PairingCheckPrecompile` and `BN254` (EIP-196, EIP-197, EIP-1108), proved equal to EthLib's
`Execution/Evm/Precompiles/AltBn128`. MCL, which the C# calls for field and curve arithmetic, is an
assumed contract (`Mcl.Valid`).
-/

namespace Bn254Proof
open EthLib.Base EthLib.Execution.Evm EthLib.Execution.Evm.Precompiles.AltBn128
open EthLib.Cryptography.AltBn128 CurveInputsProof

/-! ## Constants -/

/-- The bytes of a field element in the call data. -/
macro "coordinateBytes" : term => `(32)

/-- The bytes of a `G1` point in the call data: `x`, then `y`. -/
macro "g1Bytes" : term => `(64)

theorem g1Bytes_eq : (g1Bytes : Nat) = 2 * coordinateBytes := rfl

/-- The bytes of a `G2` point in the call data: `x_im`, `x_re`, `y_im`, `y_re`. -/
macro "g2Bytes" : term => `(128)

theorem g2Bytes_eq : (g2Bytes : Nat) = 4 * coordinateBytes := rfl

/-- `BN254AddPrecompile`'s call data: two points. -/
macro "addInputBytes" : term => `(128)

theorem addInputBytes_eq : (addInputBytes : Nat) = 2 * g1Bytes := rfl

/-- `BN254MulPrecompile`'s call data: a point and a 32-byte scalar. -/
macro "mulInputBytes" : term => `(96)

theorem mulInputBytes_eq : (mulInputBytes : Nat) = g1Bytes + coordinateBytes := rfl

/-- `BN254.PairSize`: a `G1` point and a `G2` point. -/
macro "pairBytes" : term => `(192)

theorem pairBytes_eq : (pairBytes : Nat) = g1Bytes + g2Bytes := rfl

/-! ## Gas

`IsEip1108Enabled` is set from Istanbul, so each theorem takes it as `fork ≥ .istanbul`. -/

/-- EthLib's ECADD price, unfolded. -/
theorem ecaddGas_eq (fork : Fork) : ecaddGas fork = if fork ≥ .istanbul then 150 else 500 := rfl

/-- EthLib's ECMUL price, unfolded. -/
theorem ecmulGas_eq (fork : Fork) : ecmulGas fork = if fork ≥ .istanbul then 6000 else 40000 := rfl

/-- `BN254AddPrecompile.BaseGasCost`; its `DataGasCost` is 0. -/
def addGas (eip1108 : Bool) : Nat := if eip1108 then 150 else 500

/-- `BN254MulPrecompile.BaseGasCost`; its `DataGasCost` is 0. -/
def mulGas (eip1108 : Bool) : Nat := if eip1108 then 6000 else 40000

/-- `BN254PairingCheckPrecompile.BaseGasCost`. -/
def pairingBaseGas (eip1108 : Bool) : Nat := if eip1108 then 45000 else 100000

/-- `BN254PairingCheckPrecompile.DataGasCost` on `length` bytes: a price per whole pair. -/
def pairingDataGas (eip1108 : Bool) (length : Nat) : Nat :=
  (if eip1108 then 34000 else 80000) * (length / pairBytes)

theorem addGas_eq (fork : Fork) : addGas (decide (fork ≥ .istanbul)) = ecaddGas fork := by
  rw [ecaddGas_eq]
  by_cases h : fork ≥ .istanbul <;> simp [addGas, h]

theorem mulGas_eq (fork : Fork) : mulGas (decide (fork ≥ .istanbul)) = ecmulGas fork := by
  rw [ecmulGas_eq]
  by_cases h : fork ≥ .istanbul <;> simp [mulGas, h]

/-- The base and data gas of a pairing check are EthLib's price. -/
theorem pairingGas_eq (fork : Fork) (length : Nat) :
    pairingBaseGas (decide (fork ≥ .istanbul)) + pairingDataGas (decide (fork ≥ .istanbul)) length =
      ecpairingGas fork length := by
  unfold pairingBaseGas pairingDataGas ecpairingGas
  by_cases h : fork ≥ .istanbul <;> simp [h] <;> omega

/-- The C# computes `DataGasCost` in `ulong` from an `int` length, and it does not wrap. -/
theorem pairingDataGas_fits (eip1108 : Bool) (length : Nat) (small : length < 2 ^ 31) :
    pairingDataGas eip1108 length < 2 ^ 64 := by
  have bound : length < 2147483648 := small
  show _ < 18446744073709551616
  unfold pairingDataGas
  cases eip1108 <;> simp <;> omega

/-! ## Call data -/

/-- `Run` of ECADD reads `fixedInput input addInputBytes`; its two points are EthLib's two reads. -/
theorem addInput_points (input : List UInt8) :
    (fixedInput input addInputBytes).take g1Bytes = bufferRead ⟨input.toArray⟩ 0 g1Bytes ∧
      (fixedInput input addInputBytes).drop g1Bytes = bufferRead ⟨input.toArray⟩ g1Bytes g1Bytes := by
  have whole : fixedInput input addInputBytes =
      bufferRead ⟨input.toArray⟩ 0 g1Bytes ++ bufferRead ⟨input.toArray⟩ g1Bytes g1Bytes :=
    (fixedInput_eq input _).trans (bufferRead_add _ 0 g1Bytes g1Bytes)
  rw [whole]
  exact ⟨List.take_left' (bufferRead_length _ _ _), List.drop_left' (bufferRead_length _ _ _)⟩

/-- `Run` of ECMUL reads `fixedInput input mulInputBytes`; its point and scalar are EthLib's reads. -/
theorem mulInput_parts (input : List UInt8) :
    (fixedInput input mulInputBytes).take g1Bytes = bufferRead ⟨input.toArray⟩ 0 g1Bytes ∧
      (fixedInput input mulInputBytes).drop g1Bytes = bufferRead ⟨input.toArray⟩ g1Bytes coordinateBytes := by
  have whole : fixedInput input mulInputBytes =
      bufferRead ⟨input.toArray⟩ 0 g1Bytes ++ bufferRead ⟨input.toArray⟩ g1Bytes coordinateBytes :=
    (fixedInput_eq input _).trans (bufferRead_add _ 0 g1Bytes coordinateBytes)
  rw [whole]
  exact ⟨List.take_left' (bufferRead_length _ _ _), List.drop_left' (bufferRead_length _ _ _)⟩

/-- `BN254PairingCheckPrecompile.ValidateInputLength`: whole pairs only. -/
def pairingLengthValid (length : Nat) : Bool := length % pairBytes == 0

/-- A length the C# rejects is one EthLib rejects, with enough gas. -/
theorem pairing_invalidLength {fork : Fork} {data : ByteArray} {gas : Nat}
    (enough : ecpairingGas fork data.size ≤ gas) (invalid : pairingLengthValid data.size = false) :
    ecpairing fork data gas = .error (.invalidInputLength data.size) :=
  ecpairing_invalidInputLength enough (by simpa [pairingLengthValid] using invalid)

/-- Pair `i` of a call data of whole pairs: its `G1` and `G2` slices are EthLib's reads. -/
theorem pair_slices (input : List UInt8) (i : Nat) (pair : i < input.length / pairBytes) :
    slice input (pairBytes * i) g1Bytes = bufferRead ⟨input.toArray⟩ (pairBytes * i) g1Bytes ∧
      slice input (pairBytes * i + g1Bytes) g2Bytes =
        bufferRead ⟨input.toArray⟩ (pairBytes * i + g1Bytes) g2Bytes :=
  ⟨slice_eq_bufferRead (by omega), slice_eq_bufferRead (by omega)⟩

/-- The output of a pairing check that holds (`_successResult`): 1 as a 32-byte word. -/
def pairingTrue : List UInt8 := List.replicate 31 0 ++ [1]

/-- The output of a pairing check that fails (`Bytes.Zero32`). -/
def pairingFalse : List UInt8 := List.replicate 32 0

theorem pairingTrue_eq : pairingTrue = ecpairingWord true := rfl

theorem pairingFalse_eq : pairingFalse = ecpairingWord false := rfl

/-! ## Points -/

/-- MCL, as the C# calls it. -/
structure Mcl where
  /-- `mclBnFp_deserialize` on 32 little-endian bytes: the element, or none. -/
  fp : List UInt8 → Option Fp
  /-- `mclBnG1_isValid` on a point with `z = 1`. -/
  g1IsValid : Point → Bool

/-- The contract the C# assumes of MCL: `mclBnFp_deserialize` reads the 32 little-endian bytes it
    is given, the reversal of big-endian `bytes`, and fails unless they encode a number below `p`;
    `mclBnG1_isValid` is the curve equation, as `G1` has cofactor 1. -/
structure Mcl.Valid (mcl : Mcl) : Prop where
  fp_eq_some : ∀ (bytes : List UInt8) (x : Fp), bytes.length = coordinateBytes →
    (mcl.fp bytes.reverse = some x ↔ x.val = ByteOrder.ofBE bytes)
  g1IsValid_eq : ∀ p : Point, mcl.g1IsValid p = p.isOnCurve

/-- A model of MCL that meets the contract: the reference decoder and curve equation. -/
def referenceMcl : Mcl where
  fp le := if h : ByteOrder.ofBE le.reverse < Fp.modulus then some ⟨_, h⟩ else none
  g1IsValid p := p.isOnCurve

/-- The contract is satisfiable. -/
theorem referenceMcl_valid : referenceMcl.Valid where
  fp_eq_some bytes x _ := by
    simp only [referenceMcl, List.reverse_reverse]
    split
    · rename_i lt
      constructor
      · intro found
        cases found
        rfl
      · intro same
        exact congrArg some (Fin.ext same.symm)
    · rename_i ge
      constructor
      · intro found
        cases found
      · intro same
        have lt : ByteOrder.ofBE bytes < Fp.modulus := by rw [← same]; exact x.isLt
        exact absurd lt ge
  g1IsValid_eq _ := rfl

/-- What `mclBnFp_deserialize` returns, under the contract. -/
theorem Mcl.Valid.fp_eq {mcl : Mcl} (valid : mcl.Valid) {bytes : List UInt8}
    (length : bytes.length = coordinateBytes) :
    mcl.fp bytes.reverse =
      if h : ByteOrder.ofBE bytes < Fp.modulus then some ⟨ByteOrder.ofBE bytes, h⟩ else none := by
  cases found : mcl.fp bytes.reverse with
  | none =>
    split
    · rename_i lt
      have hit := (valid.fp_eq_some bytes ⟨_, lt⟩ length).mpr rfl
      rw [found] at hit
      cases hit
    · rfl
  | some x =>
    have same : x.val = ByteOrder.ofBE bytes := (valid.fp_eq_some bytes x length).mp found
    have lt : ByteOrder.ofBE bytes < Fp.modulus := by rw [← same]; exact x.isLt
    rw [dite_eq_left lt]
    exact congrArg some (Fin.ext same)

/-- `BN254.DeserializeG1` on 64 bytes: all zero is the point at infinity (`IsZero64`); otherwise each
    coordinate is reversed to little-endian (`CopyReverse32`) and deserialized, and the point must be
    on the curve. -/
def deserializeG1 (mcl : Mcl) (raw : List UInt8) : Option Point :=
  if raw.all isZeroByte then some .infinity
  else
    match mcl.fp (raw.take coordinateBytes).reverse with
    | none => none
    | some x =>
      match mcl.fp (raw.drop coordinateBytes).reverse with
      | none => none
      | some y => if mcl.g1IsValid (.affine x y) then some (.affine x y) else none

/-- 64 bytes are all zero exactly when both coordinates read as zero. -/
theorem all_isZeroByte_g1 (raw : List UInt8) :
    raw.all isZeroByte = true ↔
      ByteOrder.ofBE (raw.take coordinateBytes) = 0 ∧ ByteOrder.ofBE (raw.drop coordinateBytes) = 0 := by
  rw [← all_isZeroByte_iff, ← all_isZeroByte_iff, ← Bool.and_eq_true, ← List.all_append,
    List.take_append_drop]

/-- `DeserializeG1` decodes 64 bytes as EthLib's `bytesToG1` does: the same point, or a failure when
    a coordinate is not below `p` or the point is not on the curve. -/
theorem deserializeG1_eq {mcl : Mcl} (valid : mcl.Valid) {raw : List UInt8}
    (length : raw.length = g1Bytes) :
    deserializeG1 mcl raw = (bytesToG1 raw).toOption := by
  have lengthX : (raw.take coordinateBytes).length = coordinateBytes := by simp; omega
  have lengthY : (raw.drop coordinateBytes).length = coordinateBytes := by simp; omega
  have pos : 0 < Fp.modulus := by decide
  unfold deserializeG1
  rw [valid.fp_eq lengthX, valid.fp_eq lengthY]
  by_cases zero : raw.all isZeroByte = true
  · obtain ⟨zeroX, zeroY⟩ := (all_isZeroByte_g1 raw).mp zero
    simp [zero, bytesToG1, zeroX, zeroY, pos, Except.toOption, pure, Except.pure]
  · have nonzero : ¬(ByteOrder.ofBE (raw.take coordinateBytes) = 0 ∧
        ByteOrder.ofBE (raw.drop coordinateBytes) = 0) := fun both => zero ((all_isZeroByte_g1 raw).mpr both)
    rw [ite_eq_right zero]
    unfold bytesToG1
    by_cases hx : ByteOrder.ofBE (raw.take coordinateBytes) < Fp.modulus
    · by_cases hy : ByteOrder.ofBE (raw.drop coordinateBytes) < Fp.modulus
      · simp only [dite_eq_left hx, dite_eq_left hy, ite_eq_right nonzero, valid.g1IsValid_eq]
        by_cases curve : (Point.affine (⟨ByteOrder.ofBE (raw.take coordinateBytes), hx⟩ : Fp)
            ⟨ByteOrder.ofBE (raw.drop coordinateBytes), hy⟩).isOnCurve = true <;>
          simp [curve, Except.toOption, pure, Except.pure, throw, throwThe, MonadExceptOf.throw]
      · simp [dite_eq_left hx, dite_eq_right hy, Except.toOption, throw, throwThe, MonadExceptOf.throw]
    · simp [dite_eq_right hx, Except.toOption, throw, throwThe, MonadExceptOf.throw]

/-! ## ECADD and ECMUL -/

/-- What the C# assumes of `mclBnG1_add`, `mclBnG1_mul`, `mclBnG1_normalize` and `SerializeG1`: the
    output is EthLib's encoding of the sum, or of the multiple.

    The contract folds in two failure branches of the C#: `mclBnFr_setBigEndianMod` reduces the 32-byte
    scalar mod `r` and cannot fail on 32 bytes, so `mclBnFr_isValid` holds and the multiple by the
    reduced scalar equals the multiple by the unreduced one (`G1` has order `r`); and `SerializeG1`
    does not fail on a normalized point. -/
structure Arithmetic where
  add : Point → Point → List UInt8
  mul : Point → Nat → List UInt8

structure Arithmetic.Valid (arithmetic : Arithmetic) : Prop where
  add_eq : ∀ p q, arithmetic.add p q = g1ToBytes (p + q)
  mul_eq : ∀ p n, arithmetic.mul p n = g1ToBytes (Point.mulNat n p)

/-- A model of MCL's arithmetic that meets the contract: EthLib's group law and encoding. -/
def referenceArithmetic : Arithmetic where
  add p q := g1ToBytes (p + q)
  mul p n := g1ToBytes (Point.mulNat n p)

/-- The contract is satisfiable. -/
theorem referenceArithmetic_valid : referenceArithmetic.Valid := ⟨fun _ _ => rfl, fun _ _ => rfl⟩

/-- `BN254AddPrecompile.Run` with `BN254.Add`: pad or truncate the call data to two points, decode
    both, add. -/
def add (mcl : Mcl) (arithmetic : Arithmetic) (input : List UInt8) : Option (List UInt8) :=
  let data := fixedInput input addInputBytes
  (deserializeG1 mcl (data.take g1Bytes)).bind fun p =>
    (deserializeG1 mcl (data.drop g1Bytes)).bind fun q => some (arithmetic.add p q)

/-- `BN254MulPrecompile.Run` with `BN254.Mul`: pad or truncate the call data to a point and a scalar,
    decode the point, multiply. -/
def mul (mcl : Mcl) (arithmetic : Arithmetic) (input : List UInt8) : Option (List UInt8) :=
  let data := fixedInput input mulInputBytes
  (deserializeG1 mcl (data.take g1Bytes)).bind fun p =>
    some (arithmetic.mul p (ByteOrder.ofBE (data.drop g1Bytes)))

/-- ECADD with its price paid returns EthLib's output, or fails where EthLib does. -/
theorem add_eq {mcl : Mcl} {arithmetic : Arithmetic} (valid : mcl.Valid)
    (arithmeticValid : arithmetic.Valid) (fork : Fork) (input : List UInt8) {gas : Nat}
    (enough : ecaddGas fork ≤ gas) :
    add mcl arithmetic input = ((ecadd fork ⟨input.toArray⟩ gas).toOption).map (·.data.toList) := by
  obtain ⟨first, second⟩ := addInput_points input
  have firstLength : (bufferRead ⟨input.toArray⟩ 0 g1Bytes).length = g1Bytes := bufferRead_length _ _ _
  have secondLength : (bufferRead ⟨input.toArray⟩ g1Bytes g1Bytes).length = g1Bytes :=
    bufferRead_length _ _ _
  simp only [add, first, second]
  rw [deserializeG1_eq valid firstLength, deserializeG1_eq valid secondLength]
  unfold ecadd
  simp only [Nat.not_lt.mpr enough, ↓reduceIte]
  cases bytesToG1 (bufferRead ⟨input.toArray⟩ 0 g1Bytes) <;>
    cases bytesToG1 (bufferRead ⟨input.toArray⟩ g1Bytes g1Bytes) <;>
    simp [Except.toOption, bind, Except.bind, pure, Except.pure, arithmeticValid.add_eq]

/-- ECMUL with its price paid returns EthLib's output, or fails where EthLib does. -/
theorem mul_eq {mcl : Mcl} {arithmetic : Arithmetic} (valid : mcl.Valid)
    (arithmeticValid : arithmetic.Valid) (fork : Fork) (input : List UInt8) {gas : Nat}
    (enough : ecmulGas fork ≤ gas) :
    mul mcl arithmetic input = ((ecmul fork ⟨input.toArray⟩ gas).toOption).map (·.data.toList) := by
  obtain ⟨first, second⟩ := mulInput_parts input
  have firstLength : (bufferRead ⟨input.toArray⟩ 0 g1Bytes).length = g1Bytes := bufferRead_length _ _ _
  simp only [mul, first, second]
  rw [deserializeG1_eq valid firstLength]
  unfold ecmul
  simp only [Nat.not_lt.mpr enough, ↓reduceIte]
  cases bytesToG1 (bufferRead ⟨input.toArray⟩ 0 g1Bytes) <;>
    simp [Except.toOption, bind, Except.bind, pure, Except.pure, arithmeticValid.mul_eq]

#print axioms addGas_eq
#print axioms mulGas_eq
#print axioms pairingGas_eq
#print axioms pairingDataGas_fits
#print axioms pairing_invalidLength
#print axioms deserializeG1_eq
#print axioms add_eq
#print axioms mul_eq
#print axioms referenceMcl_valid
#print axioms referenceArithmetic_valid

end Bn254Proof
