-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Proofs.Fees.BaseFee

/-!
# The EIP-1559 base fee

`DefaultBaseFeeCalculator.TryCalculate`, transcribed over `Nat` with the 256-bit semantics of
`UInt256`, for a spec with EIP-1559 enabled, a block other than the transition block and no minimum
base fee. LeanCIL cannot extract the method (see README.md), so the transcription is checked by
reading it against the C#, and by `Vectors.lean`; the theorem below proves it of EthLib.
-/

namespace FeesProof.BaseFee
open EthLib.Execution.Fees.BaseFee

/-- 2^256, the modulus of `UInt256` arithmetic. -/
abbrev WORD : Nat := 2 ^ 256

/-- `ScaleByGasRatio`: `baseFee * gasDelta / gasTarget / denominator` over unbounded integers,
    saturating at `UInt256.MaxValue`, as its documentation states. -/
def scaleByGasRatio (baseFee gasDelta gasTarget denominator : Nat) : Nat :=
  min (baseFee * gasDelta / gasTarget / denominator) (WORD - 1)

/-- `UInt256.AddOverflow`: the sum and `true` when it fits, otherwise `MaxValue` and `false`, as
    `TryCalculate` sets them. -/
def addOrSaturate (a b : Nat) : Bool × Nat :=
  if a + b < WORD then (true, a + b) else (false, WORD - 1)

/-- `UInt256` subtraction, which wraps around 2^256. -/
def subtractWrapping (a b : Nat) : Nat := (a + WORD - b) % WORD

/-- `DefaultBaseFeeCalculator.TryCalculate`: whether the base fee fits, and the base fee, from the
    parent's gas limit, gas used and base fee. `UInt256.Max(x, 0)` is the identity, so it is left
    out. -/
def tryCalculate (elasticity denominator gasLimit gasUsed baseFee : Nat) : Bool × Nat :=
  if gasUsed = gasLimit / elasticity then (true, baseFee)
  else if gasLimit / elasticity = 0 ∨ denominator = 0 then (true, baseFee)
  else if gasUsed > gasLimit / elasticity then
    addOrSaturate baseFee
      (max (scaleByGasRatio baseFee (gasUsed - gasLimit / elasticity) (gasLimit / elasticity)
        denominator) 1)
  else
    (true, subtractWrapping baseFee
      (scaleByGasRatio baseFee (gasLimit / elasticity - gasUsed) (gasLimit / elasticity) denominator))

/-- The fall below the target is at most the base fee, so the `UInt256` subtraction never wraps. -/
theorem scale_le (baseFee gasDelta gasTarget denominator : Nat) (below : gasDelta ≤ gasTarget) :
    baseFee * gasDelta / gasTarget / denominator ≤ baseFee :=
  Nat.le_trans (Nat.div_le_self _ _)
    (Nat.div_le_of_le_mul (by rw [Nat.mul_comm gasTarget baseFee]; exact Nat.mul_le_mul_left baseFee below))

/-- With EIP-1559's elasticity of 2 and denominator of 8, `TryCalculate` reports that the base fee
    fits exactly when EthLib's base fee is below 2^256, and then returns it; otherwise it returns
    `UInt256.MaxValue`. It needs a parent base fee that is a `UInt256` and a parent gas target above
    0, which every parent whose gas limit passed the EIP's minimum of 5000 has. -/
theorem tryCalculate_eq {gasLimit gasUsed baseFee : Nat} (fee : baseFee < WORD)
    (target : 0 < gasLimit / 2) :
    tryCalculate 2 8 gasLimit gasUsed baseFee =
      if calculateBaseFeePerGas gasLimit gasUsed baseFee < WORD then
        (true, calculateBaseFeePerGas gasLimit gasUsed baseFee)
      else (false, WORD - 1) := by
  have positive : ¬(gasLimit / 2 = 0 ∨ (8 : Nat) = 0) := by omega
  rcases Nat.lt_trichotomy gasUsed (gasLimit / 2) with below | equal | above
  · have unequal : gasUsed ≠ gasLimit / 2 := Nat.ne_of_lt below
    have notAbove : ¬gasUsed > gasLimit / 2 := Nat.not_lt.mpr (Nat.le_of_lt below)
    have fall := scale_le baseFee (gasLimit / 2 - gasUsed) (gasLimit / 2) 8 (Nat.sub_le _ _)
    rw [calculateBaseFeePerGas_of_lt (parentGasLimit := gasLimit) (parentGasUsed := gasUsed) baseFee below]
    unfold tryCalculate subtractWrapping scaleByGasRatio ELASTICITY_MULTIPLIER
      BASE_FEE_MAX_CHANGE_DENOMINATOR
    rw [ite_eq_right unequal, ite_eq_right positive, ite_eq_right notAbove]
    generalize baseFee * (gasLimit / 2 - gasUsed) / (gasLimit / 2) / 8 = drop at fall ⊢
    rw [Nat.min_eq_left (show drop ≤ WORD - 1 by omega), ite_eq_left (show baseFee - drop < WORD by omega),
      show baseFee + WORD - drop = baseFee - drop + WORD by omega, Nat.add_mod_right,
      Nat.mod_eq_of_lt (show baseFee - drop < WORD by omega)]
  · rw [calculateBaseFeePerGas_of_eq (parentGasLimit := gasLimit) (parentGasUsed := gasUsed) baseFee equal]
    unfold tryCalculate
    rw [ite_eq_left equal, ite_eq_left fee]
  · have unequal : gasUsed ≠ gasLimit / 2 := Nat.ne_of_gt above
    have rises : gasUsed > gasLimit / 2 := above
    have zero : baseFee = 0 → baseFee * (gasUsed - gasLimit / 2) / (gasLimit / 2) / 8 = 0 := by
      intro noFee
      rw [noFee, Nat.zero_mul, Nat.zero_div, Nat.zero_div]
    rw [calculateBaseFeePerGas_of_gt (parentGasLimit := gasLimit) (parentGasUsed := gasUsed) baseFee above]
    unfold tryCalculate addOrSaturate scaleByGasRatio ELASTICITY_MULTIPLIER
      BASE_FEE_MAX_CHANGE_DENOMINATOR
    rw [ite_eq_right unequal, ite_eq_right positive, ite_eq_left rises]
    generalize baseFee * (gasUsed - gasLimit / 2) / (gasLimit / 2) / 8 = rise at zero ⊢
    by_cases fits : baseFee + max rise 1 < WORD
    · rw [Nat.min_eq_left (show rise ≤ WORD - 1 by omega), ite_eq_left fits]
    · rw [ite_eq_right fits, ite_eq_right (show ¬baseFee + max (min rise (WORD - 1)) 1 < WORD by omega)]

/-- The precondition of `tryCalculate_eq` holds for a mainnet-sized parent. -/
example : (10 ^ 9 : Nat) < WORD ∧ 0 < 30000000 / 2 := by decide

end FeesProof.BaseFee
