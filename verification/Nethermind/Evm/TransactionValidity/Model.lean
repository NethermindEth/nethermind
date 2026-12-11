-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Transactions.Validity

/-!
# Transaction validity helpers, as words

The admitted helpers on the path to a transaction's intrinsic gas and signature check, written over
the words they compute with. Each gate proves that the compiled method computes the function of the
same name here; the theorems below relate these functions to EthLib.
-/

namespace TxValidityProof
open EthLib.Base EthLib.Execution.Evm EthLib.Execution.Evm.GasCosts EthLib.Execution.Transactions

/-- `Signature.GetRecoveryId(ulong)`: `v - 27` for `v ≤ 28`, otherwise `1 - v % 2`, as a byte
    zero-extended to the evaluation stack's 32 bits. -/
def recoveryId (v : BitVec 64) : BitVec 32 :=
  if v ≤ 28#64 then ((v - 27#64).setWidth 8).zeroExtend 32
  else ((1#64 - BitVec.ofNat 64 (v.toNat % 2)).setWidth 8).zeroExtend 32

/-- `EvmCalculations.Div32Ceiling(ulong, out bool)` before its bound: the bytes rounded up to words. -/
def div32CeilingWords (x : BitVec 64) : BitVec 64 :=
  if x &&& 31#64 ≤ 0#64 then x >>> 5 else (x >>> 5) + 1#64

/-- `EvmCalculations.Div32Ceiling(ulong, out bool)`: the words, or zero with the out-of-gas flag
    when they exceed `uint.MaxValue`. -/
def div32Ceiling (x : BitVec 64) : BitVec 64 × Bool :=
  if div32CeilingWords x ≤ 0xFFFFFFFF#64 then (div32CeilingWords x, false) else (0#64, true)

/-- The recovery id Nethermind derives from a legacy `v` is the one EthLib's `legacyRecovery`
    accepts, at every fork. -/
theorem recoveryId_legacy (fork : Fork) (v : BitVec 64) {chain : Option U256} {id : Fin 2}
    (recovered : legacyRecovery fork (v.setWidth 256) = .ok (chain, id)) :
    (recoveryId v).toNat = id.val := by
  have wide : (v.setWidth 256).toNat = v.toNat := by
    rw [BitVec.toNat_setWidth]
    exact Nat.mod_eq_of_lt (Nat.lt_of_lt_of_le v.isLt (Nat.pow_le_pow_right (by decide) (by decide)))
  unfold legacyRecovery at recovered
  rw [wide] at recovered
  unfold recoveryId
  by_cases h27 : v.toNat = 27
  · simp [h27] at recovered
    obtain ⟨-, rfl⟩ := recovered
    rw [ite_eq_left (by bv_omega)]
    change _ = 0
    bv_omega
  by_cases h28 : v.toNat = 28
  · simp [h28] at recovered
    obtain ⟨-, rfl⟩ := recovered
    rw [ite_eq_left (by bv_omega)]
    change _ = 1
    bv_omega
  by_cases fork155 : fork ≥ .spuriousDragon
  · by_cases range : 35 ≤ v.toNat ∧ (v.toNat - 35) / 2 < 2 ^ 64
    · simp [h27, h28, fork155, range] at recovered
      obtain ⟨-, rfl⟩ := recovered
      rw [ite_eq_right (by bv_omega)]
      simp only [Fin.val_ofNat]
      simp only [BitVec.toNat_setWidth, BitVec.toNat_sub, BitVec.toNat_ofNat,
        Nat.reducePow, Nat.reduceMod]
      have parity : v.toNat % 2 < 2 := Nat.mod_lt _ (by decide)
      have := range.1
      omega
    · simp [h27, h28, fork155, range] at recovered
  · simp [h27, h28, fork155] at recovered

/-- A typed transaction's `yParity` is stored as `v = yParity + 27`, from which Nethermind's
    recovery id is EthLib's `parityRecovery`. -/
theorem recoveryId_parity (yParity : U256) {id : Fin 2}
    (recovered : parityRecovery yParity = .ok id) :
    (recoveryId (BitVec.ofNat 64 (yParity.toNat + 27))).toNat = id.val := by
  unfold parityRecovery at recovered
  by_cases h0 : yParity.toNat = 0
  · simp [h0] at recovered
    subst recovered
    rw [h0]
    decide
  by_cases h1 : yParity.toNat = 1
  · simp [h0, h1] at recovered
    subst recovered
    rw [h1]
    decide
  simp [h0, h1] at recovered

/-- The words `Div32Ceiling` counts are EthLib's `wordCount`. -/
theorem div32CeilingWords_toNat (x : BitVec 64) :
    (div32CeilingWords x).toNat = wordCount x.toNat := by
  have shifted : (x >>> 5).toNat = x.toNat / 32 := by
    rw [BitVec.toNat_ushiftRight, Nat.shiftRight_eq_div_pow]
  have low : (x &&& 31#64).toNat = x.toNat % 32 := by
    rw [BitVec.toNat_and, show (31#64).toNat = 2 ^ 5 - 1 from rfl, Nat.and_two_pow_sub_one_eq_mod]
  have bound := x.isLt
  unfold div32CeilingWords wordCount ceil32 WORD_BYTES
  by_cases r : x &&& 31#64 ≤ 0#64
  · have zero : x.toNat % 32 = 0 := by
      rw [BitVec.le_def, low] at r
      simpa using r
    rw [ite_eq_left r, shifted, ite_eq_left zero]
  · have nonzero : x.toNat % 32 ≠ 0 := by
      rw [BitVec.le_def, low] at r
      simpa using r
    rw [ite_eq_right r, BitVec.toNat_add, shifted, ite_eq_right nonzero]
    simp only [BitVec.toNat_ofNat]
    omega

/-- `Div32Ceiling` returns EthLib's `wordCount` and clears its flag exactly when the count fits a
    `uint`, and returns zero with the flag set otherwise. -/
theorem div32Ceiling_eq (x : BitVec 64) :
    div32Ceiling x =
      if wordCount x.toNat ≤ 0xFFFFFFFF then (BitVec.ofNat 64 (wordCount x.toNat), false)
      else (0#64, true) := by
  have words := div32CeilingWords_toNat x
  unfold div32Ceiling
  by_cases small : wordCount x.toNat ≤ 0xFFFFFFFF
  · rw [ite_eq_left (by rw [BitVec.le_def, words]; simp only [BitVec.toNat_ofNat]; omega), ite_eq_left small]
    congr 1
    apply BitVec.eq_of_toNat_eq
    rw [words, BitVec.toNat_ofNat, Nat.mod_eq_of_lt (by omega)]
  · rw [ite_eq_right (by rw [BitVec.le_def, words]; simp only [BitVec.toNat_ofNat]; omega), ite_eq_right small]

/-- EIP-3860's init code charge is twice `Div32Ceiling`'s words whenever its flag is clear. -/
theorem initCodeCost_div32Ceiling (x : BitVec 64) (fits : (div32Ceiling x).2 = false) :
    initCodeCost x.toNat = CODE_INIT_PER_WORD * (div32Ceiling x).1.toNat := by
  have words := div32CeilingWords_toNat x
  unfold div32Ceiling at fits ⊢
  unfold initCodeCost
  by_cases small : div32CeilingWords x ≤ 0xFFFFFFFF#64
  · simp only [ite_eq_left small, words]
  · simp [small] at fits

/-- EIP-7623: the least gas limit is the larger of the intrinsic gas and the floor, which is what
    `EthereumIntrinsicGas` stores as `MinimalGas` from the two. -/
theorem minimumGas_pectra (fork : Fork) (sender : Address) (tx : Transaction)
    (pectra : fork ≥ .pectra) :
    minimumGas fork sender tx = max (intrinsicGas fork sender tx) (calldataFloor fork sender tx) := by
  unfold minimumGas
  rw [ite_eq_left pectra]

end TxValidityProof
