-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Evm.Precompiles.Bls12381
import Nethermind.Evm.Precompiles.Eip2537.Encoding

/-!
# EIP-2537 calls

Transcriptions of the `Run` bodies of the seven BLS12-381 precompiles (the `std/` partials), proved
equal to EthLib's entry points: with the price paid, each returns EthLib's output, or fails where
EthLib fails.
-/

namespace Eip2537Proof
open EthLib.Base EthLib.Execution.Evm.Precompiles.Bls12381
open EthLib.Cryptography (FieldOps)
open EthLib.Cryptography.Bls (Fp Fp2 G1 G2 pairingCheck)

/-! ## Call data and output -/

theorem toOption_bind {ε α β : Type} (x : Except ε α) (f : α → Except ε β) :
    (x >>= f).toOption = x.toOption.bind fun a => (f a).toOption := by
  cases x <;> rfl

theorem size_mk (input : List UInt8) : (⟨input.toArray⟩ : ByteArray).size = input.length := by
  show input.toArray.size = input.length
  simp

theorem data_mk (input : List UInt8) : (⟨input.toArray⟩ : ByteArray).data.toList = input := by
  show input.toArray.toList = input
  simp

/-! ## The point at infinity -/

section
variable {F : Type} [FieldOps F]

theorem double_inf {p : G1 F} (h : p.isInfinity = true) : G1.double p = p := by
  have hz : FieldOps.isZero p.z = true := h
  simp [G1.double, hz]

theorem add_inf_left {p : G1 F} (h : p.isInfinity = true) (q : G1 F) : G1.add p q = q := by
  have hz : FieldOps.isZero p.z = true := h
  simp [G1.add, hz]

theorem add_inf_right {p q : G1 F} (hp : p.isInfinity = false) (hq : q.isInfinity = true) :
    G1.add p q = p := by
  have pz : FieldOps.isZero p.z = false := hp
  have qz : FieldOps.isZero q.z = true := hq
  simp [G1.add, pz, qz]

theorem addDigit_inf {p np : G1 F} (hp : p.isInfinity = true) (hnp : np.isInfinity = true)
    (kc hc : List Nat) (i : Nat) {acc : G1 F} (h : acc.isInfinity = true) :
    (EthLib.Cryptography.ScalarProduct.addDigit G1.add p np kc hc i acc).isInfinity = true := by
  unfold EthLib.Cryptography.ScalarProduct.addDigit
  split
  · rw [add_inf_left h]
    exact hp
  · rw [add_inf_left h]
    exact hnp
  · exact h

/-- Every step of a product of points at infinity stays at infinity. -/
theorem jointSteps_inf {p np q nq : G1 F} (hp : p.isInfinity = true) (hnp : np.isInfinity = true)
    (hq : q.isInfinity = true) (hnq : nq.isInfinity = true) (kc hc lc hc' : List Nat) :
    ∀ (n : Nat) (acc : G1 F), acc.isInfinity = true →
      (EthLib.Cryptography.ScalarProduct.jointSteps G1.double G1.add p np q nq kc hc lc hc' n acc).isInfinity = true
  | 0, _, h => h
  | n + 1, acc, h => by
    simp only [EthLib.Cryptography.ScalarProduct.jointSteps]
    apply jointSteps_inf hp hnp hq hnq kc hc lc hc' n
    apply addDigit_inf hq hnq
    apply addDigit_inf hp hnp
    rw [double_inf h]
    exact h

/-- `[0] P` is EthLib's point at infinity. -/
theorem mulNat_zero (p : G1 F) : G1.mulNat p 0 = G1.zero := by
  simp [G1.mulNat, EthLib.Cryptography.ScalarProduct.naf, EthLib.Cryptography.ScalarProduct.joint, EthLib.Cryptography.ScalarProduct.jointSteps, Nat.log2_zero]

/-- `[n] O` is at infinity. -/
theorem mulNat_inf (zero : (G1.zero : G1 F).isInfinity = true) (n : Nat) :
    (G1.mulNat (G1.zero : G1 F) n).isInfinity = true := by
  have negZero : (G1.zero : G1 F).neg.isInfinity = true := zero
  unfold G1.mulNat EthLib.Cryptography.ScalarProduct.naf EthLib.Cryptography.ScalarProduct.joint
  exact jointSteps_inf zero negZero zero zero _ _ _ _ _ _ zero

end

/-- Every point at infinity encodes as 128 zero bytes. -/
theorem g1Encode_inf {p : G1} (h : p.isInfinity = true) : g1Encode p = List.replicate 128 0 := by
  have hz : FieldOps.isZero p.z = true := h
  have affine : G1.toAffine p = (FieldOps.zero, FieldOps.zero) := by
    unfold G1.toAffine
    simp [hz]
  unfold g1Encode g1ToBytes
  rw [affine]
  decide +kernel

/-- Every point at infinity encodes as 256 zero bytes. -/
theorem g2Encode_inf {p : G2} (h : p.isInfinity = true) : g2Encode p = List.replicate 256 0 := by
  have hz : FieldOps.isZero p.z = true := h
  have affine : G1.toAffine p = (FieldOps.zero, FieldOps.zero) := by
    unfold G1.toAffine
    simp [hz]
  unfold g2Encode g2ToBytes
  rw [affine]
  decide +kernel

theorem g1_add_zero_left (q : G1) : G1.add G1.zero q = q := add_inf_left g1Zero_isInfinity q

theorem g2_add_zero_left (q : G2) : G1.add G1.zero q = q := add_inf_left g2Zero_isInfinity q

/-! ## Decoded points -/

/-- 64 bytes with a zero padding and a zero value are zero. -/
theorem fe_zero {fe : List UInt8} (length : fe.length = blsFpBytes) (pad : padOk fe = true)
    (zero : valueZero fe = true) : fe = List.replicate 64 0 := by
  have high : (fe.take blsFpPadBytes).any (· != 0) = false := by
    have h : anyNonzero (fe.take blsFpPadBytes) = false := by simpa [padOk] using pad
    exact h
  have low : (fe.drop blsFpPadBytes).any (· != 0) = false := by
    have h : anyNonzero (fe.drop blsFpPadBytes) = false := by simpa [valueZero] using zero
    exact h
  have all : anyNonzero fe = false := by
    rw [← List.take_append_drop blsFpPadBytes fe]
    unfold anyNonzero
    rw [List.any_append, high, low]
    rfl
  rw [(anyNonzero_eq_false_iff fe).mp all, length]

/-- A padded field element is its 16 zero bytes, then its value. -/
theorem fe_pad {fe : List UInt8} (length : fe.length = blsFpBytes) (pad : padOk fe = true) :
    fe = zeroPad ++ fe.drop blsFpPadBytes := by
  have high : fe.take blsFpPadBytes = zeroPad := pad_zero length pad
  conv => lhs; rw [← List.take_append_drop blsFpPadBytes fe]
  rw [high]

/-- A value below `p` written back on 48 bytes. -/
theorem toBE_val (lemmas : EthLibLemmas) {fe : List UInt8} (length : fe.length = blsFpBytes)
    (value : valueOk fe = true) :
    (ByteOrder.toBE 48 (fromBendian (fe.drop blsFpPadBytes)).val).toList = fe.drop blsFpPadBytes := by
  have below : ByteOrder.ofBE (fe.drop blsFpPadBytes) < Fp.modulus := by
    simpa [valueOk] using value
  rw [fromBendian, lemmas.fp_val_ofNat_of_lt _ below]
  exact ByteOrder.toList_toBE_ofBE_of_length (value_length length)

theorem padG1_two {u v : List UInt8} (lu : u.length = blsFpTrimmedBytes) :
    padG1 (u ++ v) = zeroPad ++ u ++ zeroPad ++ v := by
  unfold padG1
  rw [take_append_of_length lu, drop_append_of_length lu]

theorem padG2_four {u0 u1 u2 u3 : List UInt8} (l0 : u0.length = blsFpTrimmedBytes)
    (l1 : u1.length = blsFpTrimmedBytes) (l2 : u2.length = blsFpTrimmedBytes) :
    padG2 (u0 ++ u1 ++ u2 ++ u3) =
      zeroPad ++ u0 ++ zeroPad ++ u1 ++ zeroPad ++ u2 ++ zeroPad ++ u3 := by
  unfold padG2
  simp only [List.append_assoc]
  rw [take_append_of_length l0, drop_append_of_length l0, take_append_of_length l1,
    show (96 : Nat) = u0.length + 48 by omega, drop_append_add, drop_append_of_length l1,
    take_append_of_length l2, show (144 : Nat) = u0.length + (u1.length + 48) by omega,
    drop_append_add, drop_append_add, drop_append_of_length l2]

/-- A finite G1 point the decoder read encodes as the bytes it was read from. -/
theorem g1Encode_decoded (lemmas : EthLibLemmas) {a b : List UInt8} (la : a.length = blsFpBytes)
    (lb : b.length = blsFpBytes) (pa : padOk a = true) (va : valueOk a = true)
    (pb : padOk b = true) (vb : valueOk b = true) :
    g1Encode ⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes), Fp.one⟩ =
      a ++ b := by
  unfold g1Encode g1ToBytes
  rw [lemmas.g1_toAffine_one]
  show padG1 ((ByteOrder.toBE 48 (fromBendian (a.drop blsFpPadBytes)).val).toList ++
    (ByteOrder.toBE 48 (fromBendian (b.drop blsFpPadBytes)).val).toList) = a ++ b
  rw [toBE_val lemmas la va, toBE_val lemmas lb vb, padG1_two (value_length la)]
  conv => rhs; rw [fe_pad la pa, fe_pad lb pb]
  simp only [List.append_assoc]

/-- A finite G2 point the decoder read encodes as the bytes it was read from. -/
theorem g2Encode_decoded (lemmas : EthLibLemmas) {a b c d : List UInt8}
    (la : a.length = blsFpBytes) (lb : b.length = blsFpBytes) (lc : c.length = blsFpBytes)
    (ld : d.length = blsFpBytes) (pa : padOk a = true) (va : valueOk a = true)
    (pb : padOk b = true) (vb : valueOk b = true) (pc : padOk c = true) (vc : valueOk c = true)
    (pd : padOk d = true) (vd : valueOk d = true) :
    g2Encode ⟨⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes)⟩,
      ⟨fromBendian (c.drop blsFpPadBytes), fromBendian (d.drop blsFpPadBytes)⟩, Fp2.one⟩ =
      a ++ (b ++ (c ++ d)) := by
  unfold g2Encode g2ToBytes
  rw [lemmas.g2_toAffine_one]
  show padG2 ((ByteOrder.toBE 48 (fromBendian (a.drop blsFpPadBytes)).val).toList ++
    (ByteOrder.toBE 48 (fromBendian (b.drop blsFpPadBytes)).val).toList ++
    (ByteOrder.toBE 48 (fromBendian (c.drop blsFpPadBytes)).val).toList ++
    (ByteOrder.toBE 48 (fromBendian (d.drop blsFpPadBytes)).val).toList) = a ++ (b ++ (c ++ d))
  rw [toBE_val lemmas la va, toBE_val lemmas lb vb, toBE_val lemmas lc vc, toBE_val lemmas ld vd,
    padG2_four (value_length la) (value_length lb) (value_length lc)]
  conv => rhs; rw [fe_pad la pa, fe_pad lb pb, fe_pad lc pc, fe_pad ld pd]
  simp only [List.append_assoc]

theorem fpsOk_two (a b : List UInt8) :
    fpsOk [a, b] = true ↔
      padOk a = true ∧ valueOk a = true ∧ padOk b = true ∧ valueOk b = true := by
  simp only [fpsOk, Bool.and_true, Bool.and_eq_true, and_assoc]

theorem fpsOk_four (a b c d : List UInt8) :
    fpsOk [a, b, c, d] = true ↔
      padOk a = true ∧ valueOk a = true ∧ padOk b = true ∧ valueOk b = true ∧
        padOk c = true ∧ valueOk c = true ∧ padOk d = true ∧ valueOk d = true := by
  simp only [fpsOk, Bool.and_true, Bool.and_eq_true, and_assoc]

/-- A G1 point EthLib reads is the point at infinity or a finite point `(x, y, 1)`, and it encodes
    as the bytes it was read from. -/
theorem readG1_some (lemmas : EthLibLemmas) {subgroupCheck : Bool} {raw : List UInt8}
    (length : raw.length = blsG1Bytes) {point : G1}
    (read : (readG1 subgroupCheck raw).toOption = some point) :
    g1Encode point = raw ∧
      (point = G1.zero ∨ ∃ x y : Fp, ¬(x.val = 0 ∧ y.val = 0) ∧ point = ⟨x, y, Fp.one⟩) := by
  obtain ⟨a, b, la, lb, rfl⟩ := split_two length
  rw [readG1_append lemmas subgroupCheck la lb] at read
  by_cases ok : fpsOk [a, b] = true
  · rw [ite_eq_left ok] at read
    obtain ⟨pa, va, pb, vb⟩ := (fpsOk_two a b).mp ok
    unfold g1Outcome at read
    by_cases zero : (valueZero a && valueZero b) = true
    · rw [ite_eq_left zero] at read
      cases read
      have both : valueZero a = true ∧ valueZero b = true := by simpa using zero
      refine ⟨?_, Or.inl rfl⟩
      rw [g1Encode_inf g1Zero_isInfinity, fe_zero la pa both.1, fe_zero lb pb both.2]
      decide +kernel
    · rw [ite_eq_right zero] at read
      have finite : (valueZero a && valueZero b) = false := by simpa using zero
      split at read
      · split at read
        · cases read
        · obtain rfl := Option.some.inj read
          exact ⟨g1Encode_decoded lemmas la lb pa va pb vb,
            Or.inr ⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes),
              not_both_zero lemmas va vb finite, rfl⟩⟩
      · cases read
  · rw [ite_eq_right ok] at read
    cases read

/-- A G2 point EthLib reads is the point at infinity or a finite point `(x, y, 1)`, and it encodes
    as the bytes it was read from. -/
theorem readG2_some (lemmas : EthLibLemmas) {subgroupCheck : Bool} {raw : List UInt8}
    (length : raw.length = blsG2Bytes) {point : G2}
    (read : (readG2 subgroupCheck raw).toOption = some point) :
    g2Encode point = raw ∧
      (point = G1.zero ∨ ∃ x y : Fp2,
        ¬(x.c0.val = 0 ∧ x.c1.val = 0 ∧ y.c0.val = 0 ∧ y.c1.val = 0) ∧ point = ⟨x, y, Fp2.one⟩) := by
  obtain ⟨a, b, c, d, la, lb, lc, ld, rfl⟩ := split_four length
  rw [readG2_append lemmas subgroupCheck la lb lc ld] at read
  by_cases ok : fpsOk [a, b, c, d] = true
  · rw [ite_eq_left ok] at read
    obtain ⟨pa, va, pb, vb, pc, vc, pd, vd⟩ := (fpsOk_four a b c d).mp ok
    unfold g2Outcome at read
    by_cases zero : (valueZero a && valueZero b && valueZero c && valueZero d) = true
    · rw [ite_eq_left zero] at read
      cases read
      have all : valueZero a = true ∧ valueZero b = true ∧ valueZero c = true ∧
          valueZero d = true := by
        simpa [and_assoc] using zero
      refine ⟨?_, Or.inl rfl⟩
      rw [g2Encode_inf g2Zero_isInfinity, fe_zero la pa all.1, fe_zero lb pb all.2.1,
        fe_zero lc pc all.2.2.1, fe_zero ld pd all.2.2.2]
      decide +kernel
    · rw [ite_eq_right zero] at read
      have finite : (valueZero a && valueZero b && valueZero c && valueZero d) = false := by
        simpa using zero
      split at read
      · split at read
        · cases read
        · obtain rfl := Option.some.inj read
          exact ⟨g2Encode_decoded lemmas la lb lc ld pa va pb vb pc vc pd vd,
            Or.inr ⟨⟨fromBendian (a.drop blsFpPadBytes), fromBendian (b.drop blsFpPadBytes)⟩,
              ⟨fromBendian (c.drop blsFpPadBytes), fromBendian (d.drop blsFpPadBytes)⟩,
              not_all_zero lemmas va vb vc vd finite, rfl⟩⟩
      · cases read
  · rw [ite_eq_right ok] at read
    cases read

/-! ## G1ADD and G2ADD -/

/-- `Bls12381G1AddPrecompile.Run`: decode both points without a subgroup check; a point at infinity
    returns the other point's bytes; otherwise blst adds them. -/
def g1Add (blst : Blst) (input : List UInt8) : Except Failure (List UInt8) :=
  if !g1AddLengthValid input.length then .error .invalidInputLength
  else
    decodeG1 blst false (input.take blsG1Bytes) >>= fun p =>
      decodeG1 blst false (input.drop blsG1Bytes) >>= fun q =>
        if blst.g1IsInf p then .ok (input.drop blsG1Bytes)
        else if blst.g1IsInf q then .ok (input.take blsG1Bytes)
        else .ok (blst.g1Add p q)

/-- `Bls12381G2AddPrecompile.Run`. -/
def g2Add (blst : Blst) (input : List UInt8) : Except Failure (List UInt8) :=
  if !g2AddLengthValid input.length then .error .invalidInputLength
  else
    decodeG2 blst false (input.take blsG2Bytes) >>= fun p =>
      decodeG2 blst false (input.drop blsG2Bytes) >>= fun q =>
        if blst.g2IsInf p then .ok (input.drop blsG2Bytes)
        else if blst.g2IsInf q then .ok (input.take blsG2Bytes)
        else .ok (blst.g2Add p q)

/-- G1ADD with its price paid returns EthLib's output, or fails where EthLib does. -/
theorem g1Add_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid) (input : List UInt8)
    {gas : Nat} (enough : GAS_G1ADD ≤ gas) :
    (g1Add blst input).toOption =
      (bls12G1Add ⟨input.toArray⟩ gas).toOption.map (·.data.toList) := by
  have notLess : ¬gas < GAS_G1ADD := Nat.not_lt.mpr enough
  by_cases len : input.length = 256
  · have lengthOk : g1AddLengthValid input.length = true := by simp [g1AddLengthValid, len]
    have lx : (input.take 128).length = blsG1Bytes := by rw [List.length_take]; omega
    have ly : (input.drop 128).length = blsG1Bytes := by rw [List.length_drop]; omega
    simp only [g1Add, lengthOk, Bool.not_true, Bool.false_eq_true, ↓reduceIte, toOption_bind]
    rw [decodeG1_eq lemmas valid false lx, decodeG1_eq lemmas valid false ly]
    cases ux : unpadG1 (input.take 128) with
    | error e => simp [readG1, ux, bls12G1Add, size_mk, data_mk, len, notLess]
    | ok f =>
      cases dp : bytesToG1 f false with
      | error e =>
        cases uy : unpadG1 (input.drop 128) <;>
          simp [readG1, ux, uy, dp, bls12G1Add, size_mk, data_mk, len, notLess]
      | ok p =>
        cases uy : unpadG1 (input.drop 128) with
        | error e => simp [readG1, ux, uy, dp, bls12G1Add, size_mk, data_mk, len, notLess]
        | ok s =>
          cases dq : bytesToG1 s false with
          | error e => simp [readG1, ux, uy, dp, dq, bls12G1Add, size_mk, data_mk, len, notLess]
          | ok q =>
            have rp : (readG1 false (input.take 128)).toOption = some p := by simp [readG1, ux, dp]
            have rq : (readG1 false (input.drop 128)).toOption = some q := by simp [readG1, uy, dq]
            obtain ⟨ep, fp⟩ := readG1_some lemmas lx rp
            obtain ⟨eq, fq⟩ := readG1_some lemmas ly rq
            have ep' : padG1 (g1ToBytes p) = input.take 128 := ep
            have eq' : padG1 (g1ToBytes q) = input.drop 128 := eq
            rw [rp, rq]
            rcases fp with rfl | ⟨px, py, np, rfl⟩
            · simp [bls12G1Add, size_mk, data_mk, len, notLess, ux, uy, dp, dq, valid.g1IsInf_zero,
                g1_add_zero_left, eq']
            · rcases fq with rfl | ⟨qx, qy, nq, rfl⟩
              · simp [bls12G1Add, size_mk, data_mk, len, notLess, ux, uy, dp, dq,
                  valid.g1IsInf_one _ _ np, valid.g1IsInf_zero,
                  ep']
                exact ep'.symm.trans (congrArg (fun r => padG1 (g1ToBytes r))
                  (add_inf_right (g1One_isInfinity px py) g1Zero_isInfinity)).symm
              · simp [bls12G1Add, size_mk, data_mk, len, notLess, ux, uy, dp, dq,
                  valid.g1IsInf_one _ _ np, valid.g1IsInf_one _ _ nq,
                  valid.g1Add_eq _ _ (g1One_isInfinity px py) (g1One_isInfinity qx qy), g1Encode]
  · have lengthBad : g1AddLengthValid input.length = false := by simp [g1AddLengthValid, len]
    simp [g1Add, lengthBad, bls12G1Add, size_mk, len]

/-- G2ADD with its price paid returns EthLib's output, or fails where EthLib does. -/
theorem g2Add_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid) (input : List UInt8)
    {gas : Nat} (enough : GAS_G2ADD ≤ gas) :
    (g2Add blst input).toOption =
      (bls12G2Add ⟨input.toArray⟩ gas).toOption.map (·.data.toList) := by
  have notLess : ¬gas < GAS_G2ADD := Nat.not_lt.mpr enough
  by_cases len : input.length = 512
  · have lengthOk : g2AddLengthValid input.length = true := by simp [g2AddLengthValid, len]
    have lx : (input.take 256).length = blsG2Bytes := by rw [List.length_take]; omega
    have ly : (input.drop 256).length = blsG2Bytes := by rw [List.length_drop]; omega
    simp only [g2Add, lengthOk, Bool.not_true, Bool.false_eq_true, ↓reduceIte, toOption_bind]
    rw [decodeG2_eq lemmas valid false lx, decodeG2_eq lemmas valid false ly]
    cases ux : unpadG2 (input.take 256) with
    | error e => simp [readG2, ux, bls12G2Add, size_mk, data_mk, len, notLess]
    | ok f =>
      cases dp : bytesToG2 f false with
      | error e =>
        cases uy : unpadG2 (input.drop 256) <;>
          simp [readG2, ux, uy, dp, bls12G2Add, size_mk, data_mk, len, notLess]
      | ok p =>
        cases uy : unpadG2 (input.drop 256) with
        | error e => simp [readG2, ux, uy, dp, bls12G2Add, size_mk, data_mk, len, notLess]
        | ok s =>
          cases dq : bytesToG2 s false with
          | error e => simp [readG2, ux, uy, dp, dq, bls12G2Add, size_mk, data_mk, len, notLess]
          | ok q =>
            have rp : (readG2 false (input.take 256)).toOption = some p := by simp [readG2, ux, dp]
            have rq : (readG2 false (input.drop 256)).toOption = some q := by simp [readG2, uy, dq]
            obtain ⟨ep, fp⟩ := readG2_some lemmas lx rp
            obtain ⟨eq, fq⟩ := readG2_some lemmas ly rq
            have ep' : padG2 (g2ToBytes p) = input.take 256 := ep
            have eq' : padG2 (g2ToBytes q) = input.drop 256 := eq
            rw [rp, rq]
            rcases fp with rfl | ⟨px, py, np, rfl⟩
            · simp [bls12G2Add, size_mk, data_mk, len, notLess, ux, uy, dp, dq, valid.g2IsInf_zero,
                g2_add_zero_left, eq']
            · rcases fq with rfl | ⟨qx, qy, nq, rfl⟩
              · simp [bls12G2Add, size_mk, data_mk, len, notLess, ux, uy, dp, dq,
                  valid.g2IsInf_one _ _ np, valid.g2IsInf_zero,
                  ep']
                exact ep'.symm.trans (congrArg (fun r => padG2 (g2ToBytes r))
                  (add_inf_right (g2One_isInfinity px py) g2Zero_isInfinity)).symm
              · simp [bls12G2Add, size_mk, data_mk, len, notLess, ux, uy, dp, dq,
                  valid.g2IsInf_one _ _ np, valid.g2IsInf_one _ _ nq,
                  valid.g2Add_eq _ _ (g2One_isInfinity px py) (g2One_isInfinity qx qy), g2Encode]
  · have lengthBad : g2AddLengthValid input.length = false := by simp [g2AddLengthValid, len]
    simp [g2Add, lengthBad, bls12G2Add, size_mk, len]

/-! ## MAP_FP_TO_G1 and MAP_FP2_TO_G2 -/

/-- `Bls12381FpToG1Precompile.Run`: `ValidRawFp`, then blst maps `input[16..64]`. -/
def mapFpToG1 (blst : Blst) (input : List UInt8) : Except Failure (List UInt8) :=
  if !mapFpLengthValid input.length then .error .invalidInputLength
  else
    validRawFp input >>= fun () =>
      .ok (blst.mapG1 (fromBendian (range input blsFpPadBytes blsFpBytes)))

/-- `Bls12381Fp2ToG2Precompile.Run`: `ValidRawFp` on each half, then blst maps `input[16..64]` and
    `input[80..]`, `c0` first. -/
def mapFp2ToG2 (blst : Blst) (input : List UInt8) : Except Failure (List UInt8) :=
  if !mapFp2LengthValid input.length then .error .invalidInputLength
  else
    validRawFp (input.take blsFpBytes) >>= fun () =>
      validRawFp (input.drop blsFpBytes) >>= fun () =>
        .ok (blst.mapG2 ⟨fromBendian (range input blsFpPadBytes blsFpBytes),
          fromBendian (input.drop (blsFpBytes + blsFpPadBytes))⟩)

/-- EthLib's MAP_FP_TO_G1 on 64 bytes with its price paid, past its length and gas checks. -/
theorem bls12MapFpToG1_entry {input : List UInt8} {gas : Nat} (len : input.length = 64)
    (notLess : ¬gas < GAS_G1MAP) :
    bls12MapFpToG1 ⟨input.toArray⟩ gas =
      (unpadFp input >>= fun raw => bytesToFieldElement raw >>= fun u =>
        (EthLib.Cryptography.Bls.MapToCurve.mapToG1 u).mapError (fun _ => .notASquare) >>=
          fun point => pure (⟨(padG1 (g1ToBytes point)).toArray⟩ : ByteArray)) := by
  unfold bls12MapFpToG1
  simp only [size_mk, data_mk, len, notLess, ne_eq, not_true_eq_false, ↓reduceIte, pure_bind]
  all_goals rfl

/-- EthLib's MAP_FP2_TO_G2 on 128 bytes with its price paid, past its length and gas checks. -/
theorem bls12MapFp2ToG2_entry {input : List UInt8} {gas : Nat} (len : input.length = 128)
    (notLess : ¬gas < GAS_G2MAP) :
    bls12MapFp2ToG2 ⟨input.toArray⟩ gas =
      (unpadFp (input.take 64) >>= fun c0 => unpadFp (input.drop 64) >>= fun c1 =>
        bytesToFq2 (c0 ++ c1) >>= fun u =>
          (EthLib.Cryptography.Bls.MapToCurve.mapToG2 u).mapError (fun _ => .notASquare) >>=
            fun point => pure (⟨(padG2 (g2ToBytes point)).toArray⟩ : ByteArray)) := by
  unfold bls12MapFp2ToG2
  simp only [size_mk, data_mk, len, notLess, ne_eq, not_true_eq_false, ↓reduceIte, pure_bind]
  all_goals rfl

section MapFpToG1

variable {blst : Blst} {input : List UInt8} {gas : Nat}

theorem mapFpToG1_slice (len : input.length = 64) :
    range input blsFpPadBytes blsFpBytes = input.drop blsFpPadBytes := by
  rw [range, take_of_length len]

theorem mapFpToG1_lengthOk (len : input.length = 64) : mapFpLengthValid input.length = true := by
  simp [mapFpLengthValid, len]

-- Each step below is rewritten, never reduced, so the kernel never evaluates the map.

theorem mapFpToG1_padBad (len : input.length = 64) (notLess : ¬gas < GAS_G1MAP)
    (pad : padOk input = false) :
    (mapFpToG1 blst input).toOption =
      (bls12MapFpToG1 ⟨input.toArray⟩ gas).toOption.map (·.data.toList) := by
  simp only [mapFpToG1, mapFpToG1_lengthOk len, Bool.not_true, Bool.false_eq_true, ↓reduceIte]
  rw [bls12MapFpToG1_entry len notLess]
  simp only [validRawFp_pad len pad, unpadFp_pad pad, error_bind, toOption_error, map_none']

theorem mapFpToG1_valueBad (len : input.length = 64) (notLess : ¬gas < GAS_G1MAP)
    (pad : padOk input = true) (value : valueOk input = false) :
    (mapFpToG1 blst input).toOption =
      (bls12MapFpToG1 ⟨input.toArray⟩ gas).toOption.map (·.data.toList) := by
  simp only [mapFpToG1, mapFpToG1_lengthOk len, Bool.not_true, Bool.false_eq_true, ↓reduceIte]
  rw [bls12MapFpToG1_entry len notLess]
  simp only [validRawFp_value len pad value, unpadFp_ok len pad, field_value value, ok_bind,
    error_bind, toOption_error, map_none']

theorem mapFpToG1_csharp (valid : blst.Valid) (len : input.length = 64)
    (pad : padOk input = true) (value : valueOk input = true) {point : G1}
    (mapped : EthLib.Cryptography.Bls.MapToCurve.mapToG1 (fromBendian (input.drop blsFpPadBytes)) =
      .ok point) :
    (mapFpToG1 blst input).toOption = some (g1Encode point) := by
  simp only [mapFpToG1, mapFpToG1_lengthOk len, Bool.not_true, Bool.false_eq_true, ↓reduceIte,
    mapFpToG1_slice len, validRawFp_ok len pad value, ok_bind, toOption_ok]
  rw [valid.mapG1_eq _ _ mapped]

theorem mapFpToG1_ethlib (len : input.length = 64) (notLess : ¬gas < GAS_G1MAP)
    (pad : padOk input = true) (value : valueOk input = true) {point : G1}
    (mapped : EthLib.Cryptography.Bls.MapToCurve.mapToG1 (fromBendian (input.drop blsFpPadBytes)) =
      .ok point) :
    (bls12MapFpToG1 ⟨input.toArray⟩ gas).toOption.map (·.data.toList) = some (g1Encode point) := by
  rw [bls12MapFpToG1_entry len notLess, unpadFp_ok len pad, ok_bind, field_ok value, ok_bind]
  generalize EthLib.Cryptography.Bls.MapToCurve.mapToG1 (fromBendian (input.drop blsFpPadBytes)) =
    m at mapped ⊢
  subst mapped
  simp only [Except.mapError, ok_bind, pure_ok, toOption_ok, map_some', data_mk, g1Encode]

theorem mapFpToG1_mapped (valid : blst.Valid) (len : input.length = 64)
    (notLess : ¬gas < GAS_G1MAP) (pad : padOk input = true) (value : valueOk input = true)
    {point : G1}
    (mapped : EthLib.Cryptography.Bls.MapToCurve.mapToG1 (fromBendian (input.drop blsFpPadBytes)) =
      .ok point) :
    (mapFpToG1 blst input).toOption =
      (bls12MapFpToG1 ⟨input.toArray⟩ gas).toOption.map (·.data.toList) := by
  rw [mapFpToG1_csharp valid len pad value mapped, mapFpToG1_ethlib len notLess pad value mapped]

theorem mapFpToG1_lengthBad (len : ¬input.length = 64) :
    (mapFpToG1 blst input).toOption =
      (bls12MapFpToG1 ⟨input.toArray⟩ gas).toOption.map (·.data.toList) := by
  have lengthBad : mapFpLengthValid input.length = false := by simp [mapFpLengthValid, len]
  have size : (⟨input.toArray⟩ : ByteArray).size ≠ 64 := by rw [size_mk]; exact len
  simp only [mapFpToG1, lengthBad, Bool.not_false, ↓reduceIte, toOption_error]
  unfold bls12MapFpToG1
  simp only [size, ne_eq, not_false_eq_true, ↓reduceIte, throw_error, error_bind, toOption_error,
    map_none']

end MapFpToG1

/-- MAP_FP_TO_G1 with its price paid returns EthLib's output, or fails where EthLib does. -/
theorem mapFpToG1_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid)
    (input : List UInt8) {gas : Nat} (enough : GAS_G1MAP ≤ gas) :
    (mapFpToG1 blst input).toOption =
      (bls12MapFpToG1 ⟨input.toArray⟩ gas).toOption.map (·.data.toList) := by
  have notLess : ¬gas < GAS_G1MAP := Nat.not_lt.mpr enough
  by_cases len : input.length = 64
  · cases pad : padOk input
    · exact mapFpToG1_padBad len notLess pad
    cases value : valueOk input
    · exact mapFpToG1_valueBad len notLess pad value
    obtain ⟨_, mapped⟩ := lemmas.mapToG1_ok (fromBendian (input.drop blsFpPadBytes))
    exact mapFpToG1_mapped valid len notLess pad value mapped
  · exact mapFpToG1_lengthBad len

/-- MAP_FP2_TO_G2 with its price paid returns EthLib's output, or fails where EthLib does. -/
theorem mapFp2ToG2_eq {blst : Blst} (valid : blst.Valid) (input : List UInt8) {gas : Nat}
    (enough : GAS_G2MAP ≤ gas) :
    (mapFp2ToG2 blst input).toOption =
      (bls12MapFp2ToG2 ⟨input.toArray⟩ gas).toOption.map (·.data.toList) := by
  have notLess : ¬gas < GAS_G2MAP := Nat.not_lt.mpr enough
  by_cases len : input.length = 128
  · have lengthOk : mapFp2LengthValid input.length = true := by simp [mapFp2LengthValid, len]
    have la : (input.take 64).length = blsFpBytes := by rw [List.length_take]; omega
    have lb : (input.drop 64).length = blsFpBytes := by rw [List.length_drop]; omega
    have sx : range input blsFpPadBytes blsFpBytes = (input.take 64).drop blsFpPadBytes := rfl
    have sy : input.drop (blsFpBytes + blsFpPadBytes) = (input.drop 64).drop blsFpPadBytes := by
      simp [List.drop_drop]
    have join : ((input.take 64).drop blsFpPadBytes ++ (input.drop 64).drop blsFpPadBytes).take 48 =
        (input.take 64).drop blsFpPadBytes := take_append_of_length (value_length la)
    have join' : ((input.take 64).drop blsFpPadBytes ++ (input.drop 64).drop blsFpPadBytes).drop 48 =
        (input.drop 64).drop blsFpPadBytes := drop_append_of_length (value_length la)
    simp only [mapFp2ToG2, lengthOk, Bool.not_true, Bool.false_eq_true, ↓reduceIte, sx, sy]
    rw [bls12MapFp2ToG2_entry len notLess]
    -- Each step is rewritten, never reduced, so the kernel never evaluates the map.
    cases pa : padOk (input.take 64)
    · simp only [validRawFp_pad la pa, unpadFp_pad pa, error_bind, toOption_error, map_none']
    cases pb : padOk (input.drop 64)
    · cases va : valueOk (input.take 64)
      · simp only [validRawFp_value la pa va, unpadFp_ok la pa, unpadFp_pad pb, ok_bind,
          error_bind, toOption_error, map_none']
      · simp only [validRawFp_ok la pa va, validRawFp_pad lb pb, unpadFp_ok la pa, unpadFp_pad pb,
          ok_bind, error_bind, toOption_error, map_none']
    cases va : valueOk (input.take 64)
    · simp only [validRawFp_value la pa va, unpadFp_ok la pa, unpadFp_ok lb pb, bytesToFq2, join,
        join', field_value va, ok_bind, error_bind, toOption_error, map_none']
    cases vb : valueOk (input.drop 64)
    · simp only [validRawFp_ok la pa va, validRawFp_value lb pb vb, unpadFp_ok la pa,
        unpadFp_ok lb pb, bytesToFq2, join, join', field_ok va, field_value vb, ok_bind, error_bind,
        toOption_error, map_none']
    obtain ⟨point, toG2⟩ : ∃ point, EthLib.Cryptography.Bls.MapToCurve.mapToG2
        (⟨fromBendian ((input.take 64).drop blsFpPadBytes),
          fromBendian ((input.drop 64).drop blsFpPadBytes)⟩ : Fp2) = .ok point := ⟨_, rfl⟩
    simp only [validRawFp_ok la pa va, validRawFp_ok lb pb vb, unpadFp_ok la pa, unpadFp_ok lb pb,
      bytesToFq2, join, join', field_ok va, field_ok vb, ok_bind, pure_ok, toG2, Except.mapError,
      toOption_ok, map_some', data_mk]
    rw [valid.mapG2_eq _ _ toG2]
    rfl
  · have lengthBad : mapFp2LengthValid input.length = false := by simp [mapFp2LengthValid, len]
    simp [mapFp2ToG2, lengthBad, bls12MapFp2ToG2, size_mk, len]

/-! ## G1MSM and G2MSM -/

/-- The point and scalar bytes of each item of an MSM or pairing call: `count` items of
    `itemBytes`, the first `pointBytes` of each the point. -/
def items (itemBytes pointBytes : Nat) (input : List UInt8) : List (List UInt8 × List UInt8) :=
  (chunks itemBytes (input.length / itemBytes) input).map fun item =>
    (item.take pointBytes, item.drop pointBytes)

/-- `Bls12381G1MsmPrecompile.Mul`, the call of one item: decode the point with `InGroup()`; a zero
    scalar or the point at infinity gives `G1Infinity`; otherwise blst multiplies. -/
def g1MsmOne (blst : Blst) (item : List UInt8 × List UInt8) : Except Failure (List UInt8) :=
  decodeG1 blst true item.1 >>= fun p =>
    if !anyNonzero item.2 || blst.g1IsInf p then .ok (List.replicate blsG1Bytes 0)
    else .ok (blst.g1Mul p (ByteOrder.ofBE item.2))

/-- The output of `Bls12381G1MsmPrecompile.Msm` for the terms it multiplies: none gives
    `G1Infinity`, one `Mult`, more `MultiMultAffine`. -/
def g1MsmOutput (blst : Blst) : List (G1 × Nat) → List UInt8
  | [] => List.replicate blsG1Bytes 0
  | [term] => blst.g1Mul term.1 term.2
  | terms => blst.g1Msm terms

/-- `Bls12381G1MsmPrecompile.Msm`: an item whose point bytes are all zero is skipped; the others are
    decoded, with `InGroup()`, in order (`DecodeAll` reports the failure of the lowest index); the
    items with a nonzero scalar, in order, are multiplied and summed: none gives `G1Infinity`, one
    `Mult`, more `MultiMultAffine`. -/
def g1MsmMany (blst : Blst) (items : List (List UInt8 × List UInt8)) : Except Failure (List UInt8) :=
  let kept := items.filter fun item => anyNonzero item.1
  if kept.isEmpty then .ok (List.replicate blsG1Bytes 0)
  else
    kept.mapM (fun item => decodeG1 blst true item.1 >>= fun p => .ok (p, item.2)) >>= fun decoded =>
      .ok (g1MsmOutput blst ((decoded.filter fun d => anyNonzero d.2).map fun d =>
        (d.1, ByteOrder.ofBE d.2)))

/-- `Bls12381G1MsmPrecompile.Run`: one item takes `Mul`, more `Msm`. -/
def g1MsmCall (blst : Blst) (input : List UInt8) : Except Failure (List UInt8) :=
  if !itemsLengthValid blsG1ItemBytes input.length then .error .invalidInputLength
  else
    match items blsG1ItemBytes blsG1Bytes input with
    | [item] => g1MsmOne blst item
    | all => g1MsmMany blst all

/-- `Bls12381G2MsmPrecompile.Mul`. -/
def g2MsmOne (blst : Blst) (item : List UInt8 × List UInt8) : Except Failure (List UInt8) :=
  decodeG2 blst true item.1 >>= fun p =>
    if !anyNonzero item.2 || blst.g2IsInf p then .ok (List.replicate blsG2Bytes 0)
    else .ok (blst.g2Mul p (ByteOrder.ofBE item.2))

/-- The output of `Bls12381G2MsmPrecompile.Msm` for the terms it multiplies: none gives
    `G2Infinity`, one `Mult`, more `MultiMultAffine`. -/
def g2MsmOutput (blst : Blst) : List (G2 × Nat) → List UInt8
  | [] => List.replicate blsG2Bytes 0
  | [term] => blst.g2Mul term.1 term.2
  | terms => blst.g2Msm terms

/-- `Bls12381G2MsmPrecompile.Msm`. -/
def g2MsmMany (blst : Blst) (items : List (List UInt8 × List UInt8)) : Except Failure (List UInt8) :=
  let kept := items.filter fun item => anyNonzero item.1
  if kept.isEmpty then .ok (List.replicate blsG2Bytes 0)
  else
    kept.mapM (fun item => decodeG2 blst true item.1 >>= fun p => .ok (p, item.2)) >>= fun decoded =>
      .ok (g2MsmOutput blst ((decoded.filter fun d => anyNonzero d.2).map fun d =>
        (d.1, ByteOrder.ofBE d.2)))

/-- `Bls12381G2MsmPrecompile.Run`. -/
def g2MsmCall (blst : Blst) (input : List UInt8) : Except Failure (List UInt8) :=
  if !itemsLengthValid blsG2ItemBytes input.length then .error .invalidInputLength
  else
    match items blsG2ItemBytes blsG2Bytes input with
    | [item] => g2MsmOne blst item
    | all => g2MsmMany blst all

/-! ## PAIRING_CHECK -/

/-- `Bls12381PairingCheckPrecompile._successResult`: 1 as a 32-byte word. -/
def pairingTrue : List UInt8 := List.replicate 31 0 ++ [1]

theorem pairingTrue_eq : pairingTrue = boolWord true := rfl

theorem pairingFalse_eq : List.replicate 32 0 = boolWord false := rfl

/-- `TryDecodePairToBuffer`: both points decoded, then `InGroup()` on the G1 point, then on the G2
    point. The flag says whether the pair enters the Miller loop: both points' bytes nonzero. -/
def decodePair (blst : Blst) (pair : List UInt8 × List UInt8) : Except Failure (G1 × G2 × Bool) :=
  tryDecodeG1 blst pair.1 >>= fun p =>
    tryDecodeG2 blst pair.2 >>= fun q =>
      if !blst.g1InGroup p then .error .g1PointSubgroup
      else if !blst.g2InGroup q then .error .g2PointSubgroup
      else .ok (p, q, anyNonzero pair.1 && anyNonzero pair.2)

/-- `Bls12381PairingCheckPrecompile.Run`: every pair decoded in order; the pairs with no point at
    infinity enter `MillerLoopN`; none gives `_successResult`. -/
def pairing (blst : Blst) (input : List UInt8) : Except Failure (List UInt8) :=
  if !itemsLengthValid blsPairBytes input.length then .error .invalidInputLength
  else
    (items blsPairBytes blsG1Bytes input).mapM (decodePair blst) >>= fun decoded =>
      let kept := (decoded.filter fun d => d.2.2).map fun d => (d.1, d.2.1)
      if kept.isEmpty then .ok pairingTrue
      else .ok (if blst.pairing kept then pairingTrue else List.replicate 32 0)

#print axioms mulNat_zero
#print axioms mulNat_inf
#print axioms g1Add_eq
#print axioms g2Add_eq
#print axioms mapFpToG1_eq
#print axioms mapFp2ToG2_eq

end Eip2537Proof
