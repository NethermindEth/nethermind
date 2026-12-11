-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Proofs.Fees.BlobBaseFee

/-!
# The EIP-4844 blob base fee

`FakeExponentialOverflow`, the local function of `BlobGasCalculator.CalculateFeePerBlobGas`,
transcribed over `Nat` with the overflow checks of its `UInt256` operations. LeanCIL cannot extract
it (see README.md), so the transcription is checked by reading it against the C#, and by
`Vectors.lean`; the theorems below prove it of EthLib's `fakeExponential`.

The C# loop has no bound. The transcription takes `fuel` steps at most and gives no result when it
runs out, so a result it gives is the C#'s, for some `fuel`.
-/

namespace FeesProof.BlobBaseFee
open EthLib.Base EthLib.Execution.Fees.BlobBaseFee

/-- 2^256, the bound of every `UInt256` that `FakeExponentialOverflow` computes. -/
abbrev WORD : Nat := 2 ^ 256

/-- The loop of `FakeExponentialOverflow` from step `i`: `none` when an addition or product
    reaches 2^256, as `UInt256.AddOverflow` and `MultiplyOverflow` report, or when `fuel` runs out;
    otherwise the sum of the accumulators. -/
def overflowLoop (numerator denominator : Nat) : Nat → Nat → Nat → Nat → Option Nat
  | 0, _, _, _ => none
  | fuel + 1, i, accumulator, output =>
    if accumulator = 0 then some output
    else if WORD ≤ output + accumulator then none
    else if WORD ≤ accumulator * numerator then none
    else if WORD ≤ i * denominator then none
    else overflowLoop numerator denominator fuel (i + 1)
      (if i * denominator = 0 then 0 else accumulator * numerator / (i * denominator))
      (output + accumulator)

/-- `FakeExponentialOverflow(factor, num, denominator)`: `none` where the C# reports an overflow,
    otherwise the fee per blob gas it outputs. -/
def fakeExponentialOverflow (factor numerator denominator fuel : Nat) : Option Nat :=
  if factor ≠ 1 ∧ WORD ≤ factor * denominator then none
  else
    (overflowLoop numerator denominator fuel 1 (if factor = 1 then denominator else factor * denominator) 0).map
      fun output => if denominator = 0 then 0 else output / denominator

/-- `x / 0 = 0`, so the C#'s guard against a zero divisor changes nothing. -/
theorem guarded_div (x d : Nat) : (if d = 0 then 0 else x / d) = x / d := by
  split
  · rename_i zero
    rw [zero, Nat.div_zero]
  · rfl

/-- A sum that the loop returns from step `k + 1`, started on EthLib's accumulator and partial sum
    of step `k`, is a partial sum that EthLib's accumulators have stopped growing at. -/
theorem overflowLoop_partialSum (factor numerator denominator : Nat) :
    ∀ fuel k output, overflowLoop numerator denominator fuel (k + 1) (accum factor numerator denominator k)
        (partialSum factor numerator denominator k) = some output →
      ∃ m, accum factor numerator denominator m = 0 ∧ output = partialSum factor numerator denominator m
  | 0, _, _, returned => by simp [overflowLoop] at returned
  | fuel + 1, k, output, returned => by
    simp only [overflowLoop] at returned
    by_cases stopped : accum factor numerator denominator k = 0
    · rw [ite_eq_left stopped] at returned
      exact ⟨k, stopped, (Option.some.inj returned).symm⟩
    rw [ite_eq_right stopped] at returned
    by_cases sum : WORD ≤ partialSum factor numerator denominator k + accum factor numerator denominator k
    · rw [ite_eq_left sum] at returned
      simp at returned
    rw [ite_eq_right sum] at returned
    by_cases product : WORD ≤ accum factor numerator denominator k * numerator
    · rw [ite_eq_left product] at returned
      simp at returned
    rw [ite_eq_right product] at returned
    by_cases divisor : WORD ≤ (k + 1) * denominator
    · rw [ite_eq_left divisor] at returned
      simp at returned
    have nextAccum : accum factor numerator denominator (k + 1) =
        accum factor numerator denominator k * numerator / (denominator * (k + 1)) := by
      first | rfl | simp only [accum]
    have nextSum : partialSum factor numerator denominator (k + 1) =
        partialSum factor numerator denominator k + accum factor numerator denominator k := by
      first | rfl | simp only [partialSum]
    rw [ite_eq_right divisor, guarded_div, Nat.mul_comm (k + 1) denominator, ← nextAccum, ← nextSum] at returned
    exact overflowLoop_partialSum factor numerator denominator fuel (k + 1) output returned

/-- A fee per blob gas that `FakeExponentialOverflow` outputs without an overflow is EthLib's
    `fakeExponential`. -/
theorem fakeExponentialOverflow_eq {factor numerator denominator fuel output : Nat}
    (returned : fakeExponentialOverflow factor numerator denominator fuel = some output) :
    output = fakeExponential factor numerator denominator := by
  unfold fakeExponentialOverflow at returned
  by_cases overflow : factor ≠ 1 ∧ WORD ≤ factor * denominator
  · rw [ite_eq_left overflow] at returned
    simp at returned
  rw [ite_eq_right overflow] at returned
  have start : (if factor = 1 then denominator else factor * denominator) =
      accum factor numerator denominator 0 := by
    split
    · rename_i one
      rw [one]
      exact (Nat.one_mul denominator).symm
    · rfl
  rw [start] at returned
  obtain ⟨sum, looped, rfl⟩ := Option.map_eq_some_iff.mp returned
  obtain ⟨m, stops, rfl⟩ := overflowLoop_partialSum factor numerator denominator fuel 0 sum looped
  rw [guarded_div, fakeExponential_eq_partialSum stops]

/-- A fee per blob gas that `CalculateFeePerBlobGas` outputs without an overflow, with
    `MinBlobGasPrice` 1 and the schedule's update fraction, is EthLib's `getBaseFeePerBlobGas`. -/
theorem calculateFeePerBlobGas_eq (schedule : BlobSchedule) {excessBlobGas fuel fee : Nat}
    (returned : fakeExponentialOverflow 1 excessBlobGas schedule.baseFeeUpdateFraction fuel = some fee) :
    fee = getBaseFeePerBlobGas schedule excessBlobGas := by
  rw [fakeExponentialOverflow_eq returned]
  rfl

/-- The precondition of `calculateFeePerBlobGas_eq` holds at an excess of one update fraction of
    Pectra, where the fee per blob gas is 2. -/
example : fakeExponentialOverflow 1 5007716 5007716 64 = some 2 := by decide +kernel

end FeesProof.BlobBaseFee
