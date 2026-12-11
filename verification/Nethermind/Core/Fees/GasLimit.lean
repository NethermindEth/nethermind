-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Proofs.Fees.GasLimit
import Nethermind.Core.Fees.Model

/-!
# The gas limit bounds

`HeaderValidator.ValidateGasLimitRange`, `Eip1559GasLimitAdjuster.AdjustGasLimit` and
`TargetAdjustedGasLimitCalculator.GetGasLimit`, transcribed over `Nat` with the 64-bit semantics of
`ulong`. LeanCIL cannot extract them (see README.md), so the transcriptions are checked by reading
them against the C#, and by `Vectors.lean`; the theorems below prove them of EthLib's
`checkGasLimitAcross` and `gasLimitToward`. `GetGasLimit`'s step calls `saturatingSub`, the
function the `SaturatingSub` gate proves the compiled method computes.
-/

namespace FeesProof.GasLimit
open EthLib.Base EthLib.Execution.Fees.GasLimit

/-- `ulong.MaxValue`, 2^64 - 1. -/
abbrev ULONG_MAX : Nat := 2 ^ 64 - 1

/-- `Eip1559GasLimitAdjuster.AdjustGasLimit`: the gas limit times the elasticity multiplier at the
    EIP-1559 transition block, as `ulong` multiplication, which wraps. -/
def adjustGasLimit (transition : Bool) (elasticity gasLimit : Nat) : Nat :=
  if transition then gasLimit * elasticity % 2 ^ 64 else gasLimit

/-- The checks of `ValidateGasLimitRange` on the adjusted parent gas limit. The sum is taken as
    `ulong` addition, and a sum that overflows accepts every gas limit as not too high. -/
def checkRange (divisor minGasLimit gasLimit adjusted : Nat) : Bool :=
  (decide (ULONG_MAX - adjusted / divisor < adjusted) ||
      decide (gasLimit < (adjusted + adjusted / divisor) % 2 ^ 64)) &&
    (decide (adjusted - adjusted / divisor < gasLimit) && decide (minGasLimit ≤ gasLimit))

/-- `HeaderValidator.ValidateGasLimitRange`: whether a header's gas limit may follow its parent's. -/
def validateGasLimitRange (transition : Bool) (elasticity divisor minGasLimit gasLimit
    parentGasLimit : Nat) : Bool :=
  checkRange divisor minGasLimit gasLimit (adjustGasLimit transition elasticity parentGasLimit)

/-- `TargetAdjustedGasLimitCalculator.GetGasLimit`: the gas limit of a block built on a parent,
    moved toward `target` by at most `(parent / divisor).SaturatingSub(1)` with `ulong` addition,
    adjusted at the transition block and raised to the minimum. -/
def getGasLimit (transition : Bool) (elasticity divisor minGasLimit parentGasLimit : Nat)
    (target : Option Nat) : Nat :=
  let step := (saturatingSub (BitVec.ofNat 64 (parentGasLimit / divisor)) 1#64).toNat
  let gasLimit := match target with
    | none => parentGasLimit
    | some target =>
      if target > parentGasLimit then (parentGasLimit + min (target - parentGasLimit) step) % 2 ^ 64
      else parentGasLimit - min (parentGasLimit - target) step
  max (adjustGasLimit transition elasticity gasLimit) minGasLimit

/-- With the mainnet divisor of 1024 and minimum of 5000, the checks of `ValidateGasLimitRange` on
    any `ulong` parent gas limit are EthLib's `checkGasLimit`, an overflowing sum included. -/
theorem checkRange_eq {gasLimit adjusted : Nat} (header : gasLimit < 2 ^ 64) (parent : adjusted < 2 ^ 64) :
    checkRange 1024 5000 gasLimit adjusted = checkGasLimit gasLimit adjusted := by
  rw [Bool.eq_iff_iff, checkGasLimit_iff]
  unfold checkRange
  simp only [Bool.and_eq_true, Bool.or_eq_true, decide_eq_true_eq, ULONG_MAX]
  omega

/-- `ValidateGasLimitRange` is EthLib's `checkGasLimitAcross`, with the EIP-1559 transition block
    the first London block. The parent's gas limit must be below 2^63 there, as every header
    Nethermind accepts has (`HeaderValidator.ValidateFieldLimit`). -/
theorem validateGasLimitRange_eq (parentFork fork : Fork) {gasLimit parentGasLimit : Nat}
    (header : gasLimit < 2 ^ 64) (parent : parentGasLimit < 2 ^ 64)
    (limited : parentFork < .london ∧ .london ≤ fork → parentGasLimit < 2 ^ 63) :
    validateGasLimitRange (decide (parentFork < .london ∧ .london ≤ fork)) 2 1024 5000 gasLimit
        parentGasLimit =
      checkGasLimitAcross parentFork fork gasLimit parentGasLimit := by
  unfold checkGasLimitAcross parentGasLimitForCheck
  by_cases transition : parentFork < .london ∧ .london ≤ fork
  · have small := limited transition
    have adjusted : validateGasLimitRange true 2 1024 5000 gasLimit parentGasLimit =
        checkRange 1024 5000 gasLimit (parentGasLimit * 2) := by
      show checkRange 1024 5000 gasLimit (parentGasLimit * 2 % 2 ^ 64) = _
      rw [Nat.mod_eq_of_lt (show parentGasLimit * 2 < 2 ^ 64 by omega)]
    rw [decide_eq_true transition, ite_eq_left transition, adjusted, checkRange_eq header (by omega)]
    all_goals rfl
  · have plain : validateGasLimitRange false 2 1024 5000 gasLimit parentGasLimit =
        checkRange 1024 5000 gasLimit parentGasLimit := rfl
    rw [decide_eq_false transition, ite_eq_right transition, plain]
    exact checkRange_eq header parent

/-- With the mainnet divisor and minimum, away from the transition block, `GetGasLimit` toward a
    target is EthLib's `gasLimitToward`, for a parent and target of at least 5000 and a parent below
    2^63. -/
theorem getGasLimit_eq {parentGasLimit target : Nat} (parentLow : 5000 ≤ parentGasLimit)
    (parentHigh : parentGasLimit < 2 ^ 63) (targetLow : 5000 ≤ target) :
    getGasLimit false 2 1024 5000 parentGasLimit (some target) = gasLimitToward parentGasLimit target := by
  have step : (saturatingSub (BitVec.ofNat 64 (parentGasLimit / 1024)) 1#64).toNat =
      parentGasLimit / 1024 - 1 := by
    rw [saturatingSub_toNat]
    simp only [BitVec.toNat_ofNat]
    omega
  unfold getGasLimit
  rw [step]
  simp only [adjustGasLimit, gasLimitToward, Bool.false_eq_true, ↓reduceIte]
  split <;> split <;> (try split) <;> omega

/-- Without a target, `GetGasLimit` keeps the parent's gas limit, away from the transition block. -/
theorem getGasLimit_none {parentGasLimit : Nat} (parentLow : 5000 ≤ parentGasLimit) :
    getGasLimit false 2 1024 5000 parentGasLimit none = parentGasLimit := by
  simp only [getGasLimit, adjustGasLimit, Bool.false_eq_true, ↓reduceIte]
  omega

/-- A gas limit that `GetGasLimit` builds passes `ValidateGasLimitRange`. -/
theorem validateGasLimitRange_getGasLimit {parentGasLimit target : Nat} (parentLow : 5000 ≤ parentGasLimit)
    (parentHigh : parentGasLimit < 2 ^ 63) (targetLow : 5000 ≤ target) :
    validateGasLimitRange false 2 1024 5000 (getGasLimit false 2 1024 5000 parentGasLimit (some target))
      parentGasLimit = true := by
  have bounds := gasLimitToward_bounds parentGasLimit target
  rw [getGasLimit_eq parentLow parentHigh targetLow]
  show checkRange 1024 5000 (gasLimitToward parentGasLimit target) parentGasLimit = true
  rw [checkRange_eq (by omega) (by omega)]
  exact checkGasLimit_gasLimitToward parentLow targetLow

/-- The preconditions hold for a mainnet parent of 36,000,000 gas and a target of 45,000,000. -/
example : 5000 ≤ 36000000 ∧ 36000000 < 2 ^ 63 ∧ 5000 ≤ 45000000 := by decide

end FeesProof.GasLimit
