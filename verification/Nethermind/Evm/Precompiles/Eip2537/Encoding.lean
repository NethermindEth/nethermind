-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Evm.Precompiles.Bls12381
import Nethermind.Evm.Precompiles.Eip2537.Bytes
import Nethermind.Evm.Precompiles.Eip2537.Gas

/-!
# EIP-2537 field elements and points

Transcriptions of `Eip2537.ValidRawFp`, `ValidateRawPoint` and the `TryDecodeRaw` overloads, with
the subgroup check the MSMs and the pairing check add, proved equal to EthLib's `unpadFp`,
`bytesToFieldElement`, `unpadG1`/`unpadG2` and `bytesToG1`/`bytesToG2`.

The C# hands the curve and subgroup checks to blst. `Blst` is what the precompiles call there, and
`Blst.Valid` the contract each theorem assumes of it. Four lemmas EthLib proves in modules that need
Mathlib, which the pinned EthLib build leaves out, and one value EthLib computes, are `EthLibLemmas`.
-/

namespace Eip2537Proof
open EthLib.Base EthLib.Execution.Evm.Precompiles.Bls12381
open EthLib.Cryptography.Bls (Fp Fp2 G1 G2 pairingCheck)

/-! ## `Except` -/

section
variable {ε α β : Type}

@[simp] theorem ok_bind (a : α) (f : α → Except ε β) : (Except.ok a >>= f) = f a := rfl

@[simp] theorem error_bind (e : ε) (f : α → Except ε β) : (Except.error e >>= f) = .error e := rfl

@[simp] theorem pure_ok (a : α) : (pure a : Except ε α) = .ok a := rfl

@[simp] theorem throw_error (e : ε) : (throw e : Except ε α) = .error e := rfl

@[simp] theorem toOption_ok (a : α) : (Except.ok a : Except ε α).toOption = some a := rfl

@[simp] theorem toOption_error (e : ε) : (Except.error e : Except ε α).toOption = none := rfl

end

/-! ## Failures -/

/-- The `Errors` an EIP-2537 precompile returns. -/
inductive Failure where
  | invalidInputLength
  | invalidFieldLength
  | invalidFieldElementTopBytes
  | invalidFieldElementEncoding
  | notOnCurve
  | g1PointSubgroup
  | g2PointSubgroup
  deriving DecidableEq, Repr

/-- The `Bls12381Error.code` of the EthLib error each failure stands for. -/
def Failure.code : Failure → UInt32
  | .invalidInputLength => 1
  | .invalidFieldLength => 1
  | .invalidFieldElementTopBytes => 3
  | .invalidFieldElementEncoding => 4
  | .notOnCurve => 5
  | .g1PointSubgroup => 6
  | .g2PointSubgroup => 6

/-! ## Field elements -/

/-- `Eip2537._baseFieldOrder`: `p`, big-endian. -/
def baseFieldOrder : List UInt8 :=
  [0x1a, 0x01, 0x11, 0xea, 0x39, 0x7f, 0xe6, 0x9a, 0x4b, 0x1b, 0xa7, 0xb6, 0x43, 0x4b, 0xac, 0xd7,
    0x64, 0x77, 0x4b, 0x84, 0xf3, 0x85, 0x12, 0xbf, 0x67, 0x30, 0xd2, 0xa0, 0xf6, 0xb0, 0xf6, 0x24,
    0x1e, 0xab, 0xff, 0xfe, 0xb1, 0x53, 0xff, 0xff, 0xb9, 0xfe, 0xff, 0xff, 0xff, 0xff, 0xaa, 0xab]

theorem baseFieldOrder_eq :
    baseFieldOrder = (ByteOrder.toBE blsFpTrimmedBytes Fp.modulus).toList := by
  decide +kernel

theorem ofBE_baseFieldOrder : ByteOrder.ofBE baseFieldOrder = Fp.modulus := by
  decide +kernel

/-- `fp[LenFpPad..].SequenceCompareTo(_baseFieldOrder) < 0` is the value being below `p`. -/
theorem lexLt_baseFieldOrder {value : List UInt8} (length : value.length = blsFpTrimmedBytes) :
    lexLt value baseFieldOrder = true ↔ ByteOrder.ofBE value < Fp.modulus := by
  rw [lexLt_iff value baseFieldOrder (by rw [length]; decide), ofBE_baseFieldOrder]

/-- `Eip2537.ValidRawFp`: 64 bytes, the first 16 zero, the other 48 below `p`. -/
def validRawFp (fp : List UInt8) : Except Failure Unit :=
  if fp.length ≠ blsFpBytes then .error .invalidFieldLength
  else if anyNonzero (fp.take blsFpPadBytes) then .error .invalidFieldElementTopBytes
  else if lexLt (fp.drop blsFpPadBytes) baseFieldOrder then .ok ()
  else .error .invalidFieldElementEncoding

/-- EthLib's reading of a padded field element: the padding, then the value. -/
def readFp (padded : List UInt8) : Except Bls12381Error Fp :=
  unpadFp padded >>= bytesToFieldElement

/-- `blst_fp_from_bendian` on 48 bytes below `p`: the element they write. -/
def fromBendian (bytes : List UInt8) : Fp := Fp.ofNat (ByteOrder.ofBE bytes)

/-- The 16 bytes in front of a padded field element are zero. -/
def padOk (fe : List UInt8) : Bool := !anyNonzero (fe.take blsFpPadBytes)

/-- The 48 bytes of a padded field element are below `p`. -/
def valueOk (fe : List UInt8) : Bool := decide (ByteOrder.ofBE (fe.drop blsFpPadBytes) < Fp.modulus)

/-- The 48 bytes of a padded field element are zero. -/
def valueZero (fe : List UInt8) : Bool := !anyNonzero (fe.drop blsFpPadBytes)

section
variable {fe : List UInt8}

theorem value_length (length : fe.length = blsFpBytes) :
    (fe.drop blsFpPadBytes).length = blsFpTrimmedBytes := by
  rw [List.length_drop, length]

theorem pad_zero (length : fe.length = blsFpBytes) (pad : padOk fe = true) :
    fe.take PAD_BYTES = List.replicate PAD_BYTES 0 := by
  have none : anyNonzero (fe.take blsFpPadBytes) = false := by simpa [padOk] using pad
  have all := (anyNonzero_eq_false_iff _).mp none
  rw [List.length_take, length] at all
  exact all

theorem pad_nonzero (pad : padOk fe = false) : ¬fe.take PAD_BYTES = List.replicate PAD_BYTES 0 := by
  intro zero
  have zero' : fe.take blsFpPadBytes = List.replicate blsFpPadBytes 0 := zero
  have none : anyNonzero (fe.take blsFpPadBytes) = false :=
    (anyNonzero_eq_false_iff _).mpr (by rw [zero']; simp)
  simp [padOk, none] at pad

theorem validRawFp_pad (length : fe.length = blsFpBytes) (pad : padOk fe = false) :
    validRawFp fe = .error .invalidFieldElementTopBytes := by
  have some : anyNonzero (fe.take blsFpPadBytes) = true := by simpa [padOk] using pad
  unfold validRawFp
  rw [ite_eq_right (show ¬fe.length ≠ blsFpBytes from fun h => h length), ite_eq_left some]

theorem validRawFp_value (length : fe.length = blsFpBytes) (pad : padOk fe = true)
    (value : valueOk fe = false) : validRawFp fe = .error .invalidFieldElementEncoding := by
  have none : ¬anyNonzero (fe.take blsFpPadBytes) = true := by simpa [padOk] using pad
  have above : ¬ByteOrder.ofBE (fe.drop blsFpPadBytes) < Fp.modulus := by
    simpa [valueOk] using value
  have notLt : ¬lexLt (fe.drop blsFpPadBytes) baseFieldOrder = true := fun lt =>
    above ((lexLt_baseFieldOrder (value_length length)).mp lt)
  unfold validRawFp
  rw [ite_eq_right (show ¬fe.length ≠ blsFpBytes from fun h => h length), ite_eq_right none, ite_eq_right notLt]

theorem validRawFp_ok (length : fe.length = blsFpBytes) (pad : padOk fe = true)
    (value : valueOk fe = true) : validRawFp fe = .ok () := by
  have none : ¬anyNonzero (fe.take blsFpPadBytes) = true := by simpa [padOk] using pad
  have below : ByteOrder.ofBE (fe.drop blsFpPadBytes) < Fp.modulus := by
    simpa [valueOk] using value
  unfold validRawFp
  rw [ite_eq_right (show ¬fe.length ≠ blsFpBytes from fun h => h length), ite_eq_right none,
    ite_eq_left ((lexLt_baseFieldOrder (value_length length)).mpr below)]

theorem unpadFp_pad (pad : padOk fe = false) :
    unpadFp fe = .error (.invalidPadding ⟨(fe.take PAD_BYTES).toArray⟩) := by
  unfold unpadFp
  exact ite_eq_right (pad_nonzero pad)

theorem unpadFp_ok (length : fe.length = blsFpBytes) (pad : padOk fe = true) :
    unpadFp fe = .ok (fe.drop blsFpPadBytes) := by
  unfold unpadFp
  exact ite_eq_left (pad_zero length pad)

theorem field_value (value : valueOk fe = false) :
    bytesToFieldElement (fe.drop blsFpPadBytes) =
      .error (.invalidFieldElement (ByteOrder.ofBE (fe.drop blsFpPadBytes))) := by
  have above : ¬ByteOrder.ofBE (fe.drop blsFpPadBytes) < Fp.modulus := by
    simpa [valueOk] using value
  unfold bytesToFieldElement
  exact ite_eq_right above

theorem field_ok (value : valueOk fe = true) :
    bytesToFieldElement (fe.drop blsFpPadBytes) = .ok (fromBendian (fe.drop blsFpPadBytes)) := by
  have below : ByteOrder.ofBE (fe.drop blsFpPadBytes) < Fp.modulus := by
    simpa [valueOk] using value
  unfold bytesToFieldElement
  exact ite_eq_left below

end

/-- `ValidRawFp` against EthLib: it succeeds exactly when EthLib reads a field element, and when it
    fails, EthLib fails with the same error code: `invalidPadding` for the top bytes,
    `invalidFieldElement` for a value not below `p`. -/
theorem validRawFp_spec {fe : List UInt8} (length : fe.length = blsFpBytes) :
    (validRawFp fe = .ok () ↔ (readFp fe).toOption.isSome) ∧
      ∀ e, validRawFp fe = .error e → ∃ e', readFp fe = .error e' ∧ e'.code = e.code := by
  unfold readFp
  cases pad : padOk fe
  · rw [validRawFp_pad length pad, unpadFp_pad pad]
    refine ⟨by simp, fun e failed => ?_⟩
    cases failed
    exact ⟨_, rfl, rfl⟩
  cases value : valueOk fe
  · rw [validRawFp_value length pad value, unpadFp_ok length pad, ok_bind, field_value value]
    refine ⟨by simp, fun e failed => ?_⟩
    cases failed
    exact ⟨_, rfl, rfl⟩
  · rw [validRawFp_ok length pad value, unpadFp_ok length pad, ok_bind, field_ok value]
    exact ⟨by simp, fun e failed => by cases failed⟩

/-! ## blst and EthLib -/

/-- The encoding a precompile returns for a G1 point (`EncodeRaw`). -/
def g1Encode (point : G1) : List UInt8 := padG1 (g1ToBytes point)

/-- The encoding a precompile returns for a G2 point (`EncodeRaw`). -/
def g2Encode (point : G2) : List UInt8 := padG2 (g2ToBytes point)

/-- `Σ [n] P` over the terms, left to right from the point at infinity, with EthLib's group law. -/
def g1Sum (terms : List (G1 × Nat)) : G1 :=
  terms.foldl (fun sum term => G1.add sum (G1.mulNat term.1 term.2)) G1.zero

/-- `Σ [n] P` over G2 terms. -/
def g2Sum (terms : List (G2 × Nat)) : G2 :=
  terms.foldl (fun sum term => G1.add sum (G1.mulNat term.1 term.2)) G1.zero

/-- What the precompiles compute in blst (`Nethermind.Crypto.Bls`, which calls `libblst`). A point
    is the one EthLib's decoder yields for the same bytes: `G1.zero` for the point at infinity, which
    the C# writes with `Zero()`, and `(x, y, 1)` for one decoded with `blst_fp_from_bendian`.

    - `g1OnCurve`, `g2OnCurve`: `OnCurve()` (`blst_p1_affine_on_curve`, `blst_p1_on_curve`, and the
      G2 ones) on the decoded coordinates.
    - `g1InGroup`, `g2InGroup`: `InGroup()` (`blst_p1_affine_in_g1`, `blst_p1_in_g1`, and the G2
      ones).
    - `g1IsInf`, `g2IsInf`: `IsInf()` (`blst_p1_affine_is_inf`, `blst_p1_is_inf`, and the G2 ones).
    - `g1Add`, `g2Add`: `Add` (`blst_p1_add_or_double_affine`) of two finite points, then `EncodeRaw`.
    - `g1Mul`, `g2Mul`: `Mult` (`blst_p1_mult`, 256 bits of the little-endian scalar), then
      `EncodeRaw`.
    - `g1Msm`, `g2Msm`: `MultiMultAffine` (`blst_p1s_mult_pippenger`, 256-bit scalars), then
      `EncodeRaw`.
    - `mapG1`, `mapG2`: `MapTo` (`blst_map_to_g1`, `blst_map_to_g2`), then `EncodeRaw`.
    - `pairing`: `MillerLoopN`, `FinalExp` and `IsOne` over the pairs. -/
structure Blst where
  g1OnCurve : Fp → Fp → Bool
  g2OnCurve : Fp2 → Fp2 → Bool
  g1InGroup : G1 → Bool
  g2InGroup : G2 → Bool
  g1IsInf : G1 → Bool
  g2IsInf : G2 → Bool
  g1Add : G1 → G1 → List UInt8
  g2Add : G2 → G2 → List UInt8
  g1Mul : G1 → Nat → List UInt8
  g2Mul : G2 → Nat → List UInt8
  g1Msm : List (G1 × Nat) → List UInt8
  g2Msm : List (G2 × Nat) → List UInt8
  mapG1 : Fp → List UInt8
  mapG2 : Fp2 → List UInt8
  pairing : List (G1 × G2) → Bool

/-- The contract the C# assumes of blst. Each clause covers only the inputs the C# passes: points it
    decoded, finite where blst needs them finite, and scalars it did not skip as zero.

    `EncodeRaw` is part of each result: it writes all zeros for the point at infinity, and otherwise
    `Bls12381Affine.TryEncode`'s output, or blst's serialization when that declines. -/
structure Blst.Valid (blst : Blst) : Prop where
  g1OnCurve_eq : ∀ x y : Fp, ¬(x.val = 0 ∧ y.val = 0) → blst.g1OnCurve x y = onCurveG1 x y
  g2OnCurve_eq : ∀ x y : Fp2, ¬(x.c0.val = 0 ∧ x.c1.val = 0 ∧ y.c0.val = 0 ∧ y.c1.val = 0) →
    blst.g2OnCurve x y = onCurveG2 x y
  g1InGroup_zero : blst.g1InGroup G1.zero = true
  g2InGroup_zero : blst.g2InGroup G1.zero = true
  g1InGroup_eq : ∀ x y : Fp, onCurveG1 x y = true →
    blst.g1InGroup ⟨x, y, Fp.one⟩ = G1.inSubgroup ⟨x, y, Fp.one⟩
  g2InGroup_eq : ∀ x y : Fp2, onCurveG2 x y = true →
    blst.g2InGroup ⟨x, y, Fp2.one⟩ = G2.inSubgroup ⟨x, y, Fp2.one⟩
  g1IsInf_zero : blst.g1IsInf G1.zero = true
  g2IsInf_zero : blst.g2IsInf G1.zero = true
  g1IsInf_one : ∀ x y : Fp, ¬(x.val = 0 ∧ y.val = 0) → blst.g1IsInf ⟨x, y, Fp.one⟩ = false
  g2IsInf_one : ∀ x y : Fp2, ¬(x.c0.val = 0 ∧ x.c1.val = 0 ∧ y.c0.val = 0 ∧ y.c1.val = 0) →
    blst.g2IsInf ⟨x, y, Fp2.one⟩ = false
  g1Add_eq : ∀ p q : G1, p.isInfinity = false → q.isInfinity = false →
    blst.g1Add p q = g1Encode (G1.add p q)
  g2Add_eq : ∀ p q : G2, p.isInfinity = false → q.isInfinity = false →
    blst.g2Add p q = g2Encode (G1.add p q)
  g1Mul_eq : ∀ (p : G1) (n : Nat), p.isInfinity = false → n ≠ 0 →
    blst.g1Mul p n = g1Encode (G1.mulNat p n)
  g2Mul_eq : ∀ (p : G2) (n : Nat), p.isInfinity = false → n ≠ 0 →
    blst.g2Mul p n = g2Encode (G1.mulNat p n)
  g1Msm_eq : ∀ terms : List (G1 × Nat), 2 ≤ terms.length →
    (∀ term ∈ terms, term.1.isInfinity = false ∧ term.2 ≠ 0) →
    blst.g1Msm terms = g1Encode (g1Sum terms)
  g2Msm_eq : ∀ terms : List (G2 × Nat), 2 ≤ terms.length →
    (∀ term ∈ terms, term.1.isInfinity = false ∧ term.2 ≠ 0) →
    blst.g2Msm terms = g2Encode (g2Sum terms)
  mapG1_eq : ∀ (u : Fp) (point : G1),
    EthLib.Cryptography.Bls.MapToCurve.mapToG1 u = .ok point → blst.mapG1 u = g1Encode point
  mapG2_eq : ∀ (u : Fp2) (point : G2),
    EthLib.Cryptography.Bls.MapToCurve.mapToG2 u = .ok point → blst.mapG2 u = g2Encode point
  pairing_eq : ∀ pairs : List (G1 × G2), pairs ≠ [] →
    (∀ pair ∈ pairs, pair.1.isInfinity = false ∧ pair.2.isInfinity = false) →
    blst.pairing pairs = pairingCheck pairs.toArray

/-- EthLib's map to G1, encoded; empty where it fails. -/
def mapG1Reference (u : Fp) : List UInt8 :=
  match EthLib.Cryptography.Bls.MapToCurve.mapToG1 u with
  | .ok point => g1Encode point
  | .error _ => []

/-- EthLib's map to G2, encoded; empty where it fails. -/
def mapG2Reference (u : Fp2) : List UInt8 :=
  match EthLib.Cryptography.Bls.MapToCurve.mapToG2 u with
  | .ok point => g2Encode point
  | .error _ => []

theorem mapG1Reference_ok {u : Fp} {point : G1}
    (mapped : EthLib.Cryptography.Bls.MapToCurve.mapToG1 u = .ok point) :
    mapG1Reference u = g1Encode point := by
  unfold mapG1Reference
  -- The map and the encoding stay abstract, so the kernel never unfolds them.
  generalize g1Encode = encode
  revert mapped
  generalize EthLib.Cryptography.Bls.MapToCurve.mapToG1 u = mapped
  intro same
  rw [same]

theorem mapG2Reference_ok {u : Fp2} {point : G2}
    (mapped : EthLib.Cryptography.Bls.MapToCurve.mapToG2 u = .ok point) :
    mapG2Reference u = g2Encode point := by
  unfold mapG2Reference
  -- The map and the encoding stay abstract, so the kernel never unfolds them.
  generalize g2Encode = encode
  revert mapped
  generalize EthLib.Cryptography.Bls.MapToCurve.mapToG2 u = mapped
  intro same
  rw [same]

/-- A model of blst that meets the contract: EthLib's own checks, group law, maps and pairing. -/
def referenceBlst : Blst where
  g1OnCurve := onCurveG1
  g2OnCurve := onCurveG2
  g1InGroup := G1.inSubgroup
  g2InGroup := G2.inSubgroup
  g1IsInf := G1.isInfinity
  g2IsInf := G1.isInfinity
  g1Add p q := g1Encode (G1.add p q)
  g2Add p q := g2Encode (G1.add p q)
  g1Mul p n := g1Encode (G1.mulNat p n)
  g2Mul p n := g2Encode (G1.mulNat p n)
  g1Msm terms := g1Encode (g1Sum terms)
  g2Msm terms := g2Encode (g2Sum terms)
  mapG1 := mapG1Reference
  mapG2 := mapG2Reference
  pairing pairs := pairingCheck pairs.toArray

theorem g1Zero_isInfinity : (G1.zero : G1).isInfinity = true := by decide +kernel

theorem g2Zero_isInfinity : (G1.zero : G2).isInfinity = true := by decide +kernel

/-- A point with `z = 1` is finite. -/
theorem g1One_isInfinity (x y : Fp) : (⟨x, y, Fp.one⟩ : G1).isInfinity = false := by
  have one : (⟨Fp.one, Fp.one, Fp.one⟩ : G1).isInfinity = false := by decide +kernel
  exact one

theorem g2One_isInfinity (x y : Fp2) : (⟨x, y, Fp2.one⟩ : G2).isInfinity = false := by
  have one : (⟨Fp2.one, Fp2.one, Fp2.one⟩ : G2).isInfinity = false := by decide +kernel
  exact one

theorem g1Zero_inSubgroup : G1.inSubgroup (G1.zero : G1) = true := by
  unfold G1.inSubgroup
  rw [ite_eq_left g1Zero_isInfinity]

theorem g2Zero_inSubgroup : G2.inSubgroup (G1.zero : G2) = true := by
  unfold G2.inSubgroup
  rw [ite_eq_left g2Zero_isInfinity]

/-- The contract is satisfiable. -/
theorem referenceBlst_valid : referenceBlst.Valid := by
  -- Each field reduces by projection, never by unfolding the operations on its two sides.
  unfold referenceBlst
  exact {
    g1OnCurve_eq _ _ _ := by dsimp only
    g2OnCurve_eq _ _ _ := by dsimp only
    g1InGroup_zero := by dsimp only; exact g1Zero_inSubgroup
    g2InGroup_zero := by dsimp only; exact g2Zero_inSubgroup
    g1InGroup_eq _ _ _ := by dsimp only
    g2InGroup_eq _ _ _ := by dsimp only
    g1IsInf_zero := by dsimp only; exact g1Zero_isInfinity
    g2IsInf_zero := by dsimp only; exact g2Zero_isInfinity
    g1IsInf_one x y _ := by dsimp only; exact g1One_isInfinity x y
    g2IsInf_one x y _ := by dsimp only; exact g2One_isInfinity x y
    g1Add_eq _ _ _ _ := by dsimp only
    g2Add_eq _ _ _ _ := by dsimp only
    g1Mul_eq _ _ _ _ := by dsimp only
    g2Mul_eq _ _ _ _ := by dsimp only
    g1Msm_eq _ _ _ := by dsimp only
    g2Msm_eq _ _ _ := by dsimp only
    mapG1_eq _ _ mapped := by dsimp only; exact mapG1Reference_ok mapped
    mapG2_eq _ _ mapped := by dsimp only; exact mapG2Reference_ok mapped
    pairing_eq _ _ _ := by dsimp only }

/-- Lemmas and a value the theorems rely on. EthLib proves the first four in modules that need
    Mathlib, which the pinned EthLib build leaves out:

    - `fp_val_ofNat_of_lt`: `Fp.val_ofNat_of_lt` (`Cryptography/Proofs/Bls/FpZMod.lean`);
    - `g1_toAffine_one`: `g1_toAffine_one` (`Execution/Proofs/Evm/Precompiles/Bls12381/Encoding.lean`);
    - `g2_toAffine_one`: `G2.toAffine_of_z_one` (`Cryptography/Proofs/Bls/G2Compress.lean`);
    - `mapToG1_ok`: `MapToCurve.mapToG1_ok` (`Cryptography/Proofs/Bls/MapToCurve.lean`).

    `pairingCheck_empty`, the empty product being 1, EthLib does not state; `Checks.lean` evaluates
    it. -/
structure EthLibLemmas : Prop where
  fp_val_ofNat_of_lt : ∀ n, n < Fp.modulus → (Fp.ofNat n).val = n
  g1_toAffine_one : ∀ x y : Fp, G1.toAffine (⟨x, y, Fp.one⟩ : G1) = (x, y)
  g2_toAffine_one : ∀ x y : Fp2, G1.toAffine (⟨x, y, Fp2.one⟩ : G2) = (x, y)
  mapToG1_ok : ∀ u : Fp, ∃ point, EthLib.Cryptography.Bls.MapToCurve.mapToG1 u = .ok point
  pairingCheck_empty : pairingCheck (#[] : Array (G1 × G2)) = true

/-- A value below `p` is zero as an element exactly when its bytes are all zero. -/
theorem fromBendian_val_zero (lemmas : EthLibLemmas) {fe : List UInt8} (value : valueOk fe = true) :
    (fromBendian (fe.drop blsFpPadBytes)).val = 0 ↔ valueZero fe = true := by
  have below : ByteOrder.ofBE (fe.drop blsFpPadBytes) < Fp.modulus := by
    simpa [valueOk] using value
  rw [fromBendian, lemmas.fp_val_ofNat_of_lt _ below]
  simp [valueZero, anyNonzero_eq_false_iff_ofBE]

/-! ## Points -/

/-- `ValidateRawPoint`'s loop: `ValidRawFp` on each field element in order; the point is at infinity
    unless some value has a nonzero byte. -/
def validateElements : List (List UInt8) → Bool → Except Failure Bool
  | [], isInfinity => .ok isInfinity
  | fe :: rest, isInfinity =>
    match validRawFp fe with
    | .error e => .error e
    | .ok () => validateElements rest (isInfinity && !anyNonzero (fe.drop blsFpPadBytes))

/-- `Eip2537.ValidateRawPoint` on a point of `fieldElements` field elements. -/
def validateRawPoint (raw : List UInt8) (fieldElements : Nat) : Except Failure Bool :=
  if raw.length ≠ fieldElements * blsFpBytes then .error .invalidFieldLength
  else validateElements (chunks blsFpBytes fieldElements raw) true

/-- `raw[start..stop]`. -/
def range (raw : List UInt8) (start stop : Nat) : List UInt8 := (raw.take stop).drop start

/-- `TryDecodeRaw(G1)` and `TryDecodeRaw(G1Affine)`: `ValidateRawPoint`, the point at infinity, or
    `Decode(raw[16..64], raw[80..])` and `OnCurve()`. -/
def tryDecodeG1 (blst : Blst) (raw : List UInt8) : Except Failure G1 :=
  match validateRawPoint raw 2 with
  | .error e => .error e
  | .ok true => .ok G1.zero
  | .ok false =>
    let x := fromBendian (range raw 16 64)
    let y := fromBendian (raw.drop 80)
    if blst.g1OnCurve x y then .ok ⟨x, y, Fp.one⟩ else .error .notOnCurve

/-- `TryDecodeRaw(G2)` and `TryDecodeRaw(G2Affine)`: `Decode(raw[16..64], raw[80..128],
    raw[144..192], raw[208..])`, `c0` before `c1`. -/
def tryDecodeG2 (blst : Blst) (raw : List UInt8) : Except Failure G2 :=
  match validateRawPoint raw 4 with
  | .error e => .error e
  | .ok true => .ok G1.zero
  | .ok false =>
    let x : Fp2 := ⟨fromBendian (range raw 16 64), fromBendian (range raw 80 128)⟩
    let y : Fp2 := ⟨fromBendian (range raw 144 192), fromBendian (raw.drop 208)⟩
    if blst.g2OnCurve x y then .ok ⟨x, y, Fp2.one⟩ else .error .notOnCurve

/-- A decoded G1 point, then, where the precompile checks the subgroup, `InGroup()`
    (`DecodeAndCheckSubgroupG1`, `Mul`, `TryDecodePairToBuffer`). -/
def decodeG1 (blst : Blst) (subgroupCheck : Bool) (raw : List UInt8) : Except Failure G1 :=
  match tryDecodeG1 blst raw with
  | .error e => .error e
  | .ok point =>
    if subgroupCheck && !blst.g1InGroup point then .error .g1PointSubgroup else .ok point

/-- A decoded G2 point, then `InGroup()` where the precompile checks the subgroup. -/
def decodeG2 (blst : Blst) (subgroupCheck : Bool) (raw : List UInt8) : Except Failure G2 :=
  match tryDecodeG2 blst raw with
  | .error e => .error e
  | .ok point =>
    if subgroupCheck && !blst.g2InGroup point then .error .g2PointSubgroup else .ok point

/-- EthLib's reading of a padded G1 point. -/
def readG1 (subgroupCheck : Bool) (padded : List UInt8) : Except Bls12381Error G1 :=
  unpadG1 padded >>= fun raw => bytesToG1 raw subgroupCheck

/-- EthLib's reading of a padded G2 point. -/
def readG2 (subgroupCheck : Bool) (padded : List UInt8) : Except Bls12381Error G2 :=
  unpadG2 padded >>= fun raw => bytesToG2 raw subgroupCheck

/-- Padded field elements, each with a valid padding and value. -/
def fpsOk : List (List UInt8) → Bool
  | [] => true
  | fe :: rest => padOk fe && valueOk fe && fpsOk rest

theorem some_bind' {α β : Type} (a : α) (f : α → Option β) : (some a).bind f = f a := rfl

theorem none_bind' {α β : Type} (f : α → Option β) : (none : Option α).bind f = none := rfl

theorem map_some' {α β : Type} (a : α) (f : α → β) : (some a).map f = some (f a) := rfl

theorem map_none' {α β : Type} (f : α → β) : (none : Option α).map f = none := rfl

/-- The point `bytesToG1` yields from its two field elements. -/
def g1Point (subgroupCheck : Bool) (x y : Fp) : Option G1 :=
  if x.val = 0 ∧ y.val = 0 then some G1.zero
  else if onCurveG1 x y then
    if subgroupCheck && !G1.inSubgroup ⟨x, y, Fp.one⟩ then none else some ⟨x, y, Fp.one⟩
  else none

/-- The point `bytesToG2` yields from its two field elements. -/
def g2Point (subgroupCheck : Bool) (x y : Fp2) : Option G2 :=
  if x.c0.val = 0 ∧ x.c1.val = 0 ∧ y.c0.val = 0 ∧ y.c1.val = 0 then some G1.zero
  else if onCurveG2 x y then
    if subgroupCheck && !G2.inSubgroup ⟨x, y, Fp2.one⟩ then none else some ⟨x, y, Fp2.one⟩
  else none

-- Each step below is rewritten, never reduced, and the field elements are variables, so the kernel
-- never evaluates field arithmetic.

theorem bytesToG1_toOption (raw : List UInt8) (subgroupCheck : Bool) :
    (bytesToG1 raw subgroupCheck).toOption =
      (bytesToFieldElement (raw.take 48)).toOption.bind fun x =>
        (bytesToFieldElement (raw.drop 48)).toOption.bind fun y => g1Point subgroupCheck x y := by
  rw [bytesToG1]
  generalize bytesToFieldElement (raw.take 48) = dx
  generalize bytesToFieldElement (raw.drop 48) = dy
  cases dx with
  | error e => simp only [error_bind, toOption_error, none_bind']
  | ok x =>
    cases dy with
    | error e => simp only [ok_bind, error_bind, toOption_error, toOption_ok, some_bind', none_bind']
    | ok y =>
      rw [ok_bind, ok_bind, toOption_ok, some_bind', toOption_ok, some_bind']
      unfold g1Point
      by_cases hz : x.val = 0 ∧ y.val = 0
      · rw [ite_eq_left hz, ite_eq_left hz]
        rfl
      · rw [ite_eq_right hz, ite_eq_right hz]
        dsimp only
        cases onCurveG1 x y <;> cases subgroupCheck <;> cases G1.inSubgroup ⟨x, y, Fp.one⟩ <;> rfl

theorem bytesToFq2_toOption (raw : List UInt8) :
    (bytesToFq2 raw).toOption =
      (bytesToFieldElement (raw.take 48)).toOption.bind fun c0 =>
        (bytesToFieldElement (raw.drop 48)).toOption.map fun c1 => (⟨c0, c1⟩ : Fp2) := by
  rw [bytesToFq2]
  generalize bytesToFieldElement (raw.take 48) = d0
  generalize bytesToFieldElement (raw.drop 48) = d1
  cases d0 <;> cases d1 <;> rfl

theorem bytesToG2_toOption (raw : List UInt8) (subgroupCheck : Bool) :
    (bytesToG2 raw subgroupCheck).toOption =
      (bytesToFq2 (raw.take 96)).toOption.bind fun x =>
        (bytesToFq2 (raw.drop 96)).toOption.bind fun y => g2Point subgroupCheck x y := by
  rw [bytesToG2]
  generalize bytesToFq2 (raw.take 96) = dx
  generalize bytesToFq2 (raw.drop 96) = dy
  cases dx with
  | error e => simp only [error_bind, toOption_error, none_bind']
  | ok x =>
    cases dy with
    | error e => simp only [ok_bind, error_bind, toOption_error, toOption_ok, some_bind', none_bind']
    | ok y =>
      rw [ok_bind, ok_bind, toOption_ok, some_bind', toOption_ok, some_bind']
      unfold g2Point
      by_cases hz : x.c0.val = 0 ∧ x.c1.val = 0 ∧ y.c0.val = 0 ∧ y.c1.val = 0
      · rw [ite_eq_left hz, ite_eq_left hz]
        rfl
      · rw [ite_eq_right hz, ite_eq_right hz]
        dsimp only
        cases onCurveG2 x y <;> cases subgroupCheck <;> cases G2.inSubgroup ⟨x, y, Fp2.one⟩ <;> rfl

/-! ### G1 -/

/-- The point both decoders yield from two padded coordinates whose paddings and values are valid. -/
def g1Outcome (subgroupCheck : Bool) (a b : List UInt8) : Option G1 :=
  if valueZero a && valueZero b then some G1.zero
  else if onCurveG1 (fromBendian (a.drop blsFpPadBytes)) (fromBendian (b.drop blsFpPadBytes)) then
    if subgroupCheck && !G1.inSubgroup
        ⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes), Fp.one⟩ then none
    else some ⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes), Fp.one⟩
  else none

theorem chunks_two (bytes : List UInt8) :
    chunks blsFpBytes 2 bytes = [bytes.take 64, (bytes.drop 64).take 64] := rfl

theorem not_both_zero (lemmas : EthLibLemmas) {a b : List UInt8} (va : valueOk a = true)
    (vb : valueOk b = true) (finite : (valueZero a && valueZero b) = false) :
    ¬((fromBendian (a.drop blsFpPadBytes)).val = 0 ∧
      (fromBendian (b.drop blsFpPadBytes)).val = 0) := by
  rw [fromBendian_val_zero lemmas va, fromBendian_val_zero lemmas vb]
  intro both
  rw [both.1, both.2] at finite
  cases finite

/-- The C# decoder on two padded coordinates. -/
theorem decodeG1_append (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid)
    (subgroupCheck : Bool) {a b : List UInt8} (la : a.length = blsFpBytes)
    (lb : b.length = blsFpBytes) :
    (decodeG1 blst subgroupCheck (a ++ b)).toOption =
      if fpsOk [a, b] then g1Outcome subgroupCheck a b else none := by
  have sx : range (a ++ b) 16 64 = a.drop blsFpPadBytes := by
    rw [range, take_append_of_length la]
  have sy : (a ++ b).drop 80 = b.drop blsFpPadBytes := by
    rw [show (80 : Nat) = a.length + 16 by omega]
    exact drop_append_add 16
  have points : validateRawPoint (a ++ b) 2 = validateElements [a, b] true := by
    unfold validateRawPoint
    rw [ite_eq_right (show ¬(a ++ b).length ≠ 2 * blsFpBytes by simp [la, lb]), chunks_two,
      take_append_of_length la, drop_append_of_length la, take_of_length lb]
  unfold decodeG1 tryDecodeG1
  rw [points, sx, sy]
  cases pa : padOk a
  · simp [fpsOk, validateElements, validRawFp_pad la pa, pa]
  cases va : valueOk a
  · simp [fpsOk, validateElements, validRawFp_value la pa va, pa, va]
  cases pb : padOk b
  · simp [fpsOk, validateElements, validRawFp_ok la pa va, validRawFp_pad lb pb, pa, va, pb]
  cases vb : valueOk b
  · simp [fpsOk, validateElements, validRawFp_ok la pa va, validRawFp_value lb pb vb, pa, va, pb,
      vb]
  simp only [fpsOk, validateElements, validRawFp_ok la pa va, validRawFp_ok lb pb vb, pa, va, pb,
    vb, Bool.and_self, Bool.true_and, ↓reduceIte]
  by_cases zero : (valueZero a && valueZero b) = true
  · have both : valueZero a = true ∧ valueZero b = true := by simpa using zero
    have na : anyNonzero (a.drop blsFpPadBytes) = false := by simpa [valueZero] using both.1
    have nb : anyNonzero (b.drop blsFpPadBytes) = false := by simpa [valueZero] using both.2
    simp [g1Outcome, zero, na, nb, valid.g1InGroup_zero]
  · have finite : (valueZero a && valueZero b) = false := by simpa using zero
    have curve := valid.g1OnCurve_eq _ _ (not_both_zero lemmas va vb finite)
    have nz : (!anyNonzero (a.drop blsFpPadBytes) && !anyNonzero (b.drop blsFpPadBytes)) = false :=
      by simpa [valueZero] using finite
    cases oc : onCurveG1 (fromBendian (a.drop blsFpPadBytes)) (fromBendian (b.drop blsFpPadBytes))
    · simp [g1Outcome, finite, nz, curve, oc]
    · cases ig : G1.inSubgroup
          ⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes), Fp.one⟩ <;>
        cases subgroupCheck <;>
        simp [g1Outcome, finite, nz, curve, oc, ig, valid.g1InGroup_eq _ _ oc]

/-- EthLib's decoder on two padded coordinates. -/
theorem readG1_append (lemmas : EthLibLemmas) (subgroupCheck : Bool) {a b : List UInt8}
    (la : a.length = blsFpBytes) (lb : b.length = blsFpBytes) :
    (readG1 subgroupCheck (a ++ b)).toOption =
      if fpsOk [a, b] then g1Outcome subgroupCheck a b else none := by
  have ta : (a ++ b).take 64 = a := take_append_of_length la
  have tb : ((a ++ b).drop 64).take 64 = b := by
    rw [drop_append_of_length la, take_of_length lb]
  have ux : (a.drop blsFpPadBytes ++ b.drop blsFpPadBytes).take 48 = a.drop blsFpPadBytes :=
    take_append_of_length (value_length la)
  have uy : (a.drop blsFpPadBytes ++ b.drop blsFpPadBytes).drop 48 = b.drop blsFpPadBytes :=
    drop_append_of_length (value_length la)
  unfold readG1 unpadG1
  rw [ta, tb]
  cases pa : padOk a
  · simp [fpsOk, unpadFp_pad pa, pa]
  cases pb : padOk b
  · simp [fpsOk, unpadFp_ok la pa, unpadFp_pad pb, pa, pb]
  simp only [unpadFp_ok la pa, unpadFp_ok lb pb, ok_bind, pure_ok]
  rw [bytesToG1_toOption, ux, uy]
  cases va : valueOk a
  · simp [fpsOk, field_value va, pa, pb, va]
  cases vb : valueOk b
  · simp [fpsOk, field_ok va, field_value vb, pa, pb, va, vb]
  rw [field_ok va, toOption_ok, some_bind', field_ok vb, toOption_ok, some_bind']
  have ok : fpsOk [a, b] = true := by simp [fpsOk, pa, pb, va, vb]
  rw [ite_eq_left ok]
  unfold g1Outcome g1Point
  have zx := fromBendian_val_zero lemmas va
  have zy := fromBendian_val_zero lemmas vb
  by_cases zero : (valueZero a && valueZero b) = true
  · have both : valueZero a = true ∧ valueZero b = true := by simpa using zero
    rw [ite_eq_left (⟨zx.mpr both.1, zy.mpr both.2⟩ : _ ∧ _), ite_eq_left zero]
  · have finite : (valueZero a && valueZero b) = false := by simpa using zero
    rw [ite_eq_right (not_both_zero lemmas va vb finite), ite_eq_right zero]

/-- 128 bytes are two padded coordinates. -/
theorem split_two {raw : List UInt8} (length : raw.length = blsG1Bytes) :
    ∃ a b : List UInt8, a.length = blsFpBytes ∧ b.length = blsFpBytes ∧ raw = a ++ b :=
  ⟨raw.take 64, raw.drop 64, by rw [List.length_take]; omega, by rw [List.length_drop]; omega,
    (List.take_append_drop 64 raw).symm⟩

/-- The G1 decoder, with or without the subgroup check, accepts exactly the points EthLib reads, and
    yields the same point. -/
theorem decodeG1_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid) (subgroupCheck : Bool)
    {raw : List UInt8} (length : raw.length = blsG1Bytes) :
    (decodeG1 blst subgroupCheck raw).toOption = (readG1 subgroupCheck raw).toOption := by
  obtain ⟨a, b, la, lb, rfl⟩ := split_two length
  rw [decodeG1_append lemmas valid subgroupCheck la lb, readG1_append lemmas subgroupCheck la lb]

/-! ### G2 -/

/-- The point both decoders yield from four padded field elements whose paddings and values are
    valid. -/
def g2Outcome (subgroupCheck : Bool) (a b c d : List UInt8) : Option G2 :=
  if valueZero a && valueZero b && valueZero c && valueZero d then some G1.zero
  else if onCurveG2 ⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes)⟩
      ⟨fromBendian (c.drop blsFpPadBytes), fromBendian (d.drop blsFpPadBytes)⟩ then
    if subgroupCheck && !G2.inSubgroup
        ⟨⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes)⟩,
          ⟨fromBendian (c.drop blsFpPadBytes), fromBendian (d.drop blsFpPadBytes)⟩, Fp2.one⟩ then
      none
    else some ⟨⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes)⟩,
      ⟨fromBendian (c.drop blsFpPadBytes), fromBendian (d.drop blsFpPadBytes)⟩, Fp2.one⟩
  else none

theorem chunks_four (bytes : List UInt8) :
    chunks blsFpBytes 4 bytes = [bytes.take 64, (bytes.drop 64).take 64,
      ((bytes.drop 64).drop 64).take 64, (((bytes.drop 64).drop 64).drop 64).take 64] := rfl

theorem not_all_zero (lemmas : EthLibLemmas) {a b c d : List UInt8} (va : valueOk a = true)
    (vb : valueOk b = true) (vc : valueOk c = true) (vd : valueOk d = true)
    (finite : (valueZero a && valueZero b && valueZero c && valueZero d) = false) :
    ¬((fromBendian (a.drop blsFpPadBytes)).val = 0 ∧ (fromBendian (b.drop blsFpPadBytes)).val = 0 ∧
      (fromBendian (c.drop blsFpPadBytes)).val = 0 ∧
      (fromBendian (d.drop blsFpPadBytes)).val = 0) := by
  rw [fromBendian_val_zero lemmas va, fromBendian_val_zero lemmas vb,
    fromBendian_val_zero lemmas vc, fromBendian_val_zero lemmas vd]
  intro all
  rw [all.1, all.2.1, all.2.2.1, all.2.2.2] at finite
  cases finite

/-- The slices of four padded field elements. -/
structure Slices4 (a b c d : List UInt8) : Prop where
  x0 : range (a ++ (b ++ (c ++ d))) 16 64 = a.drop blsFpPadBytes
  x1 : range (a ++ (b ++ (c ++ d))) 80 128 = b.drop blsFpPadBytes
  y0 : range (a ++ (b ++ (c ++ d))) 144 192 = c.drop blsFpPadBytes
  y1 : (a ++ (b ++ (c ++ d))).drop 208 = d.drop blsFpPadBytes
  t0 : (a ++ (b ++ (c ++ d))).take 64 = a
  t1 : ((a ++ (b ++ (c ++ d))).drop 64).take 64 = b
  t2 : ((a ++ (b ++ (c ++ d))).drop 128).take 64 = c
  t3 : ((a ++ (b ++ (c ++ d))).drop 192).take 64 = d
  c0 : (a ++ (b ++ (c ++ d))).drop 64 = b ++ (c ++ d)
  c1 : (b ++ (c ++ d)).drop 64 = c ++ d
  c2 : (c ++ d).drop 64 = d

theorem slices4 {a b c d : List UInt8} (la : a.length = blsFpBytes) (lb : b.length = blsFpBytes)
    (lc : c.length = blsFpBytes) (ld : d.length = blsFpBytes) : Slices4 a b c d where
  x0 := by rw [range, take_append_of_length la]
  x1 := by
    rw [range, show (128 : Nat) = a.length + 64 by omega, take_append_add,
      take_append_of_length lb, show (80 : Nat) = a.length + 16 by omega, drop_append_add]
  y0 := by
    rw [range, show (192 : Nat) = a.length + (b.length + 64) by omega, take_append_add,
      take_append_add, take_append_of_length lc,
      show (144 : Nat) = a.length + (b.length + 16) by omega, drop_append_add, drop_append_add]
  y1 := by
    rw [show (208 : Nat) = a.length + (b.length + (c.length + 16)) by omega, drop_append_add,
      drop_append_add, drop_append_add]
  t0 := take_append_of_length la
  t1 := by rw [drop_append_of_length la, take_append_of_length lb]
  t2 := by
    rw [show (128 : Nat) = a.length + 64 by omega, drop_append_add, drop_append_of_length lb,
      take_append_of_length lc]
  t3 := by
    rw [show (192 : Nat) = a.length + (b.length + 64) by omega, drop_append_add, drop_append_add,
      drop_append_of_length lc, take_of_length ld]
  c0 := drop_append_of_length la
  c1 := drop_append_of_length lb
  c2 := drop_append_of_length lc

/-- The C# decoder on four padded field elements. -/
theorem decodeG2_append (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid)
    (subgroupCheck : Bool) {a b c d : List UInt8} (la : a.length = blsFpBytes)
    (lb : b.length = blsFpBytes) (lc : c.length = blsFpBytes) (ld : d.length = blsFpBytes) :
    (decodeG2 blst subgroupCheck (a ++ (b ++ (c ++ d)))).toOption =
      if fpsOk [a, b, c, d] then g2Outcome subgroupCheck a b c d else none := by
  have s := slices4 la lb lc ld
  have points :
      validateRawPoint (a ++ (b ++ (c ++ d))) 4 = validateElements [a, b, c, d] true := by
    unfold validateRawPoint
    rw [ite_eq_right (show ¬(a ++ (b ++ (c ++ d))).length ≠ 4 * blsFpBytes by simp [la, lb, lc, ld]),
      chunks_four, s.t0, s.c0, s.c1, s.c2, take_append_of_length lb, take_append_of_length lc,
      take_of_length ld]
  unfold decodeG2 tryDecodeG2
  rw [points, s.x0, s.x1, s.y0, s.y1]
  cases pa : padOk a
  · simp [fpsOk, validateElements, validRawFp_pad la pa, pa]
  cases va : valueOk a
  · simp [fpsOk, validateElements, validRawFp_value la pa va, pa, va]
  cases pb : padOk b
  · simp [fpsOk, validateElements, validRawFp_ok la pa va, validRawFp_pad lb pb, pa, va, pb]
  cases vb : valueOk b
  · simp [fpsOk, validateElements, validRawFp_ok la pa va, validRawFp_value lb pb vb, pa, va, pb,
      vb]
  cases pc : padOk c
  · simp [fpsOk, validateElements, validRawFp_ok la pa va, validRawFp_ok lb pb vb,
      validRawFp_pad lc pc, pa, va, pb, vb, pc]
  cases vc : valueOk c
  · simp [fpsOk, validateElements, validRawFp_ok la pa va, validRawFp_ok lb pb vb,
      validRawFp_value lc pc vc, pa, va, pb, vb, pc, vc]
  cases pd : padOk d
  · simp [fpsOk, validateElements, validRawFp_ok la pa va, validRawFp_ok lb pb vb,
      validRawFp_ok lc pc vc, validRawFp_pad ld pd, pa, va, pb, vb, pc, vc, pd]
  cases vd : valueOk d
  · simp [fpsOk, validateElements, validRawFp_ok la pa va, validRawFp_ok lb pb vb,
      validRawFp_ok lc pc vc, validRawFp_value ld pd vd, pa, va, pb, vb, pc, vc, pd, vd]
  simp only [fpsOk, validateElements, validRawFp_ok la pa va, validRawFp_ok lb pb vb,
    validRawFp_ok lc pc vc, validRawFp_ok ld pd vd, pa, va, pb, vb, pc, vc, pd, vd, Bool.and_self,
    Bool.true_and, ↓reduceIte]
  by_cases zero : (valueZero a && valueZero b && valueZero c && valueZero d) = true
  · have all : valueZero a = true ∧ valueZero b = true ∧ valueZero c = true ∧
        valueZero d = true := by
      simpa [and_assoc] using zero
    have na : anyNonzero (a.drop blsFpPadBytes) = false := by simpa [valueZero] using all.1
    have nb : anyNonzero (b.drop blsFpPadBytes) = false := by simpa [valueZero] using all.2.1
    have nc : anyNonzero (c.drop blsFpPadBytes) = false := by simpa [valueZero] using all.2.2.1
    have nd : anyNonzero (d.drop blsFpPadBytes) = false := by simpa [valueZero] using all.2.2.2
    simp [g2Outcome, zero, na, nb, nc, nd, valid.g2InGroup_zero]
  · have finite : (valueZero a && valueZero b && valueZero c && valueZero d) = false := by
      simpa using zero
    have nz : (!anyNonzero (a.drop blsFpPadBytes) && !anyNonzero (b.drop blsFpPadBytes) &&
        !anyNonzero (c.drop blsFpPadBytes) && !anyNonzero (d.drop blsFpPadBytes)) = false := by
      simpa [valueZero] using finite
    have curve := valid.g2OnCurve_eq
      ⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes)⟩
      ⟨fromBendian (c.drop blsFpPadBytes), fromBendian (d.drop blsFpPadBytes)⟩
      (not_all_zero lemmas va vb vc vd finite)
    cases oc : onCurveG2 ⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes)⟩
        ⟨fromBendian (c.drop blsFpPadBytes), fromBendian (d.drop blsFpPadBytes)⟩
    · simp [g2Outcome, finite, nz, curve, oc]
    · cases ig : G2.inSubgroup
          ⟨⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes)⟩,
            ⟨fromBendian (c.drop blsFpPadBytes), fromBendian (d.drop blsFpPadBytes)⟩, Fp2.one⟩ <;>
        cases subgroupCheck <;>
        simp [g2Outcome, finite, nz, curve, oc, ig, valid.g2InGroup_eq _ _ oc]

/-- EthLib's decoder on four padded field elements. -/
theorem readG2_append (lemmas : EthLibLemmas) (subgroupCheck : Bool) {a b c d : List UInt8}
    (la : a.length = blsFpBytes) (lb : b.length = blsFpBytes) (lc : c.length = blsFpBytes)
    (ld : d.length = blsFpBytes) :
    (readG2 subgroupCheck (a ++ (b ++ (c ++ d)))).toOption =
      if fpsOk [a, b, c, d] then g2Outcome subgroupCheck a b c d else none := by
  have s := slices4 la lb lc ld
  have wa := value_length la
  have wb := value_length lb
  have wc := value_length lc
  have xs : (a.drop blsFpPadBytes ++ b.drop blsFpPadBytes ++ c.drop blsFpPadBytes ++
      d.drop blsFpPadBytes).take 96 = a.drop blsFpPadBytes ++ b.drop blsFpPadBytes := by
    rw [List.append_assoc, List.append_assoc,
      show (96 : Nat) = (a.drop blsFpPadBytes).length + 48 by omega, take_append_add,
      take_append_of_length wb]
  have ys : (a.drop blsFpPadBytes ++ b.drop blsFpPadBytes ++ c.drop blsFpPadBytes ++
      d.drop blsFpPadBytes).drop 96 = c.drop blsFpPadBytes ++ d.drop blsFpPadBytes := by
    rw [List.append_assoc, List.append_assoc,
      show (96 : Nat) = (a.drop blsFpPadBytes).length + 48 by omega, drop_append_add,
      drop_append_of_length wb]
  unfold readG2 unpadG2
  rw [s.t0, s.t1, s.t2, s.t3]
  cases pa : padOk a
  · simp [fpsOk, unpadFp_pad pa, pa]
  cases pb : padOk b
  · simp [fpsOk, unpadFp_ok la pa, unpadFp_pad pb, pa, pb]
  cases pc : padOk c
  · simp [fpsOk, unpadFp_ok la pa, unpadFp_ok lb pb, unpadFp_pad pc, pa, pb, pc]
  cases pd : padOk d
  · simp [fpsOk, unpadFp_ok la pa, unpadFp_ok lb pb, unpadFp_ok lc pc, unpadFp_pad pd, pa, pb, pc,
      pd]
  simp only [unpadFp_ok la pa, unpadFp_ok lb pb, unpadFp_ok lc pc, unpadFp_ok ld pd, ok_bind,
    pure_ok]
  rw [bytesToG2_toOption, xs, ys, bytesToFq2_toOption, bytesToFq2_toOption,
    take_append_of_length wa, drop_append_of_length wa, take_append_of_length wc,
    drop_append_of_length wc]
  cases va : valueOk a
  · simp [fpsOk, field_value va, pa, pb, pc, pd, va]
  cases vb : valueOk b
  · simp [fpsOk, field_ok va, field_value vb, pa, pb, pc, pd, va, vb]
  cases vc : valueOk c
  · simp [fpsOk, field_ok va, field_ok vb, field_value vc, pa, pb, pc, pd, va, vb, vc]
  cases vd : valueOk d
  · simp [fpsOk, field_ok va, field_ok vb, field_ok vc, field_value vd, pa, pb, pc, pd, va, vb, vc,
      vd]
  rw [field_ok va, toOption_ok, some_bind', field_ok vb, toOption_ok, map_some', some_bind',
    field_ok vc, toOption_ok, some_bind', field_ok vd, toOption_ok, map_some', some_bind']
  have ok : fpsOk [a, b, c, d] = true := by simp [fpsOk, pa, pb, pc, pd, va, vb, vc, vd]
  rw [ite_eq_left ok]
  unfold g2Outcome g2Point
  have za := fromBendian_val_zero lemmas va
  have zb := fromBendian_val_zero lemmas vb
  have zc := fromBendian_val_zero lemmas vc
  have zd := fromBendian_val_zero lemmas vd
  by_cases zero : (valueZero a && valueZero b && valueZero c && valueZero d) = true
  · have all : valueZero a = true ∧ valueZero b = true ∧ valueZero c = true ∧
        valueZero d = true := by
      simpa [and_assoc] using zero
    rw [ite_eq_left (⟨za.mpr all.1, zb.mpr all.2.1, zc.mpr all.2.2.1, zd.mpr all.2.2.2⟩ :
      _ ∧ _ ∧ _ ∧ _), ite_eq_left zero]
  · have finite : (valueZero a && valueZero b && valueZero c && valueZero d) = false := by
      simpa using zero
    rw [ite_eq_right (not_all_zero lemmas va vb vc vd finite), ite_eq_right zero]

/-- 256 bytes are four padded field elements. -/
theorem split_four {raw : List UInt8} (length : raw.length = blsG2Bytes) :
    ∃ a b c d : List UInt8, a.length = blsFpBytes ∧ b.length = blsFpBytes ∧
      c.length = blsFpBytes ∧ d.length = blsFpBytes ∧ raw = a ++ (b ++ (c ++ d)) := by
  refine ⟨raw.take 64, (raw.drop 64).take 64, ((raw.drop 64).drop 64).take 64,
    ((raw.drop 64).drop 64).drop 64, ?_, ?_, ?_, ?_, ?_⟩
  · simp only [List.length_take]
    omega
  · simp only [List.length_take, List.length_drop]
    omega
  · simp only [List.length_take, List.length_drop]
    omega
  · simp only [List.length_drop]
    omega
  · simp only [List.take_append_drop]

/-- The G2 decoder, with or without the subgroup check, accepts exactly the points EthLib reads, and
    yields the same point. -/
theorem decodeG2_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid) (subgroupCheck : Bool)
    {raw : List UInt8} (length : raw.length = blsG2Bytes) :
    (decodeG2 blst subgroupCheck raw).toOption = (readG2 subgroupCheck raw).toOption := by
  obtain ⟨a, b, c, d, la, lb, lc, ld, rfl⟩ := split_four length
  rw [decodeG2_append lemmas valid subgroupCheck la lb lc ld,
    readG2_append lemmas subgroupCheck la lb lc ld]

#print axioms validRawFp_spec
#print axioms referenceBlst_valid
#print axioms decodeG1_eq
#print axioms decodeG2_eq

end Eip2537Proof
