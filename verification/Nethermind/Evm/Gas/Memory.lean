-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Evm.Gas.Model

/-!
# `EvmPooledMemory.CalculateMemoryCost`

`CalculateMemoryCost` and the `CheckMemoryAccessViolation` it calls take `UInt256` arguments, which
LeanCIL cannot extract yet (see README.md), so their bodies are transcribed here and proved of
EthLib's `extendMemory`. The transcription calls `expansionCost`, which the `ExpansionCost` gate
binds to the compiled `EvmPooledMemory.ExpansionCost`.
-/

namespace EvmGasProof.Memory
open EthLib.Base EthLib.Execution.Evm EvmGasProof

/-- `EvmPooledMemory.CalculateMemoryCost`, both overloads, on a memory of `Size` bytes: the cost,
    the out-of-gas flag, and `Size` after.

    A length of zero costs nothing. `CheckMemoryAccessViolation` flags a range whose length passes
    `MaxMemorySize`, whose start does not fit a `ulong`, or that ends past `MaxMemorySize`; the C#
    tests these in two branches, which are one disjunction here. Otherwise a range that ends past
    `Size` grows it to the rounded end through `ComputeMemoryExpansionCost`. -/
def calculateMemoryCost (size : BitVec 64) (location length : U256) : BitVec 64 × Bool × BitVec 64 :=
  if length = 0 then (0#64, false, size)
  else if maxMemorySize < length.toNat ∨ 2 ^ 64 ≤ location.toNat ∨
      maxMemorySize - length.toNat < location.toNat then (0#64, true, size)
  else if size.toNat < location.toNat + length.toNat then
    (expansionCost (size >>> wordShift)
        ((BitVec.ofNat 64 (location.toNat + length.toNat) + BitVec.ofNat 64 (wordSize - 1)) >>> wordShift),
      false,
      ((BitVec.ofNat 64 (location.toNat + length.toNat) + BitVec.ofNat 64 (wordSize - 1)) >>> wordShift) <<<
        wordShift)
  else (0#64, false, size)

/-- The memories `CalculateMemoryCost` sees: whole words of at most `MaxMemorySize` bytes. Every
    writer of `Size` (`UpdateSize`, `ComputeMemoryExpansionCost`, `CommitWordOverwrite` and the
    `ZK_EVM` partial) rounds it up to whole words, after the bounds check. -/
structure Sized (size : BitVec 64) : Prop where
  whole : size.toNat % wordSize = 0
  bounded : size.toNat ≤ maxMemorySize

/-- An empty memory is `Sized`. -/
example : Sized 0#64 := ⟨by decide, by decide⟩

/-- `ceil32` in closed form. -/
theorem ceil32_eq (value : Nat) : ceil32 value = 32 * ((value + 31) / 32) := by
  unfold ceil32 WORD_BYTES
  split <;> omega

/-- EthLib's growth for one range that is not empty, on a memory of whole words. -/
theorem extendMemory_single {current : Nat} (whole : current % wordSize = 0) (start size : U256)
    (nonzero : size ≠ 0) :
    extendMemory current [(start, size)] =
      if ceil32 (start.toNat + size.toNat) ≤ current then ⟨0, 0⟩
      else ⟨memoryGasCost (ceil32 (start.toNat + size.toNat)) - memoryGasCost current,
        ceil32 (start.toNat + size.toNat) - current⟩ := by
  simp [extendMemory, ceil32_of_mod whole]
  all_goals (try (intro zero; exact absurd zero nonzero))

/-- When `CalculateMemoryCost` does not run out of gas, its cost is EthLib's price of the growth for
    the range, and `Size` after it is the size EthLib grows memory to. -/
theorem calculateMemoryCost_eq {size : BitVec 64} (sized : Sized size) (location length : U256)
    (fits : (calculateMemoryCost size location length).2.1 = false) :
    (calculateMemoryCost size location length).1.toNat =
        (extendMemory size.toNat [(location, length)]).cost ∧
      (calculateMemoryCost size location length).2.2.toNat =
        size.toNat + (extendMemory size.toNat [(location, length)]).expandBy := by
  have whole : size.toNat % 32 = 0 := sized.whole
  have bounded : size.toNat ≤ 2 ^ 31 - 32 := sized.bounded
  by_cases empty : length = 0
  · subst empty
    simp [calculateMemoryCost, extendMemory]
  rw [extendMemory_single whole location length empty]
  unfold calculateMemoryCost at fits ⊢
  simp only [wordShift, wordSize] at fits ⊢
  rw [if_neg empty] at fits ⊢
  by_cases violation : maxMemorySize < length.toNat ∨ 2 ^ 64 ≤ location.toNat ∨
      maxMemorySize - length.toNat < location.toNat
  · rw [if_pos violation] at fits
    exact absurd fits (by simp)
  rw [if_neg violation]
  unfold maxMemorySize at violation
  generalize ends : location.toNat + length.toNat = finish at *
  have small : finish ≤ 2 ^ 31 - 32 := by omega
  have rounded := ceil32_eq finish
  by_cases grows : size.toNat < finish
  · rw [if_pos grows, if_neg (by have := le_ceil32 finish; omega)]
    dsimp only
    have words : ((BitVec.ofNat 64 finish + 31#64) >>> 5).toNat = (finish + 31) / 32 := by
      simp only [BitVec.toNat_ushiftRight, BitVec.toNat_add, BitVec.toNat_ofNat,
        Nat.shiftRight_eq_div_pow]
      all_goals omega
    have active : (size >>> 5).toNat = size.toNat / 32 := by
      simp only [BitVec.toNat_ushiftRight, Nat.shiftRight_eq_div_pow]
      all_goals omega
    have order : size >>> 5 ≤ (BitVec.ofNat 64 finish + 31#64) >>> 5 := by
      rw [BitVec.le_def, words, active]
      omega
    have cost := expansionCost_eq order (by rw [words]; show (finish + 31) / 32 < 2 ^ 32; omega)
    simp only [wordSize] at cost
    rw [words, active, show 32 * (size.toNat / 32) = size.toNat by omega, ← rounded] at cost
    refine ⟨cost, ?_⟩
    rw [BitVec.toNat_shiftLeft, words, Nat.shiftLeft_eq]
    have := le_ceil32 finish
    omega
  · rw [if_neg grows, if_pos (ceil32_le whole (by omega))]
    exact ⟨rfl, by simp⟩

/-- When `CalculateMemoryCost` runs out of gas, the range is not empty and EthLib prices a memory
    that covers it at `pastMaxMemoryPrice` gas or more. -/
theorem calculateMemoryCost_outOfGas (size : BitVec 64) (location length : U256)
    (halts : (calculateMemoryCost size location length).2.1 = true) :
    length ≠ 0 ∧ pastMaxMemoryPrice ≤ memoryGasCost (location.toNat + length.toNat) := by
  unfold calculateMemoryCost at halts
  by_cases empty : length = 0
  · rw [if_pos empty] at halts
    exact absurd halts (by simp)
  rw [if_neg empty] at halts
  refine ⟨empty, ?_⟩
  by_cases violation : maxMemorySize < length.toNat ∨ 2 ^ 64 ≤ location.toNat ∨
      maxMemorySize - length.toNat < location.toNat
  · have past : maxMemorySize + 1 ≤ location.toNat + length.toNat := by
      unfold maxMemorySize at violation ⊢
      omega
    exact Nat.le_trans (by first | decide | decide +kernel) (memoryGasCost_mono past)
  · rw [if_neg violation] at halts
    split at halts <;> exact absurd halts (by simp)

end EvmGasProof.Memory
