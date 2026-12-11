-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Proofs.Evm.Gas.Memory
import EthLib.Execution.Evm.Call.Create
import EthLib.Execution.Proofs.Evm.Gas.Prices

/-!
# Memory and call gas helpers, as words

The admitted helpers on the memory and call gas paths, written over the words they compute with.
Each gate proves that the compiled method computes the function of the same name here; the
theorems below relate these functions to EthLib's `Execution/Evm/Gas/Memory` and to the gas a
creation passes on.
-/

namespace EvmGasProof
open EthLib.Base EthLib.Execution.Evm

/-! ## Constants -/

/-- `GasCostOf.Memory`, the price of a word of memory. -/
abbrev memoryPerWord : Nat := 3

/-- `memoryPerWord` is EthLib's `MEMORY_PER_WORD`. -/
theorem memoryPerWord_eq : memoryPerWord = GasCosts.MEMORY_PER_WORD := rfl

/-- The divisor of the square term of the memory price, in EthLib's `memoryGasCost`. -/
abbrev quadraticDivisor : Nat := 512

/-- `ExpansionCost` divides by `quadraticDivisor` with a right shift by this many bits. -/
abbrev quadraticShift : Nat := 9

/-- The shift divides by `quadraticDivisor`. -/
theorem quadraticDivisor_eq : quadraticDivisor = 2 ^ quadraticShift := rfl

/-- The word counts below which `ExpansionCost` wraps nowhere: their squares fit a `ulong`. -/
abbrev expansionWordLimit : Nat := 2 ^ 32

/-- `EvmPooledMemory.MaxMemorySize`, `int.MaxValue - 32 + 1`: the largest memory the C# grows to. -/
abbrev maxMemorySize : Nat := 2 ^ 31 - 32

/-- A lower bound on EthLib's price of any memory larger than `maxMemorySize`. -/
abbrev pastMaxMemoryPrice : Nat := 2 ^ 43

/-- `EvmPooledMemory.WordSize`, EthLib's `WORD_BYTES`. -/
abbrev wordSize : Nat := 32

/-- `wordSize` is EthLib's `WORD_BYTES`. -/
theorem wordSize_eq : wordSize = WORD_BYTES := rfl

/-- `ComputeMemoryExpansionCost` converts between bytes and words with shifts by this many bits. -/
abbrev wordShift : Nat := 5

/-- The shift converts by `wordSize`. -/
theorem wordSize_eq_shift : wordSize = 2 ^ wordShift := rfl

/-- The divisor of the 63/64 rule of EIP-150: a call passes on all but one `callGasDivisor`th. -/
abbrev callGasDivisor : Nat := 64

/-- `callGasDivisor` is the divisor of EthLib's `maxMessageCallGas`. -/
theorem maxMessageCallGas_eq (gas : Nat) : maxMessageCallGas gas = gas - gas / callGasDivisor := rfl

/-! ## Memory -/

/-- `EvmPooledMemory.ExpansionCost(ulong, ulong)`: the price of growing a memory from
    `activeWords` to `newActiveWords` words, in `ulong` arithmetic, which wraps. -/
def expansionCost (activeWords newActiveWords : BitVec 64) : BitVec 64 :=
  (newActiveWords - activeWords) * BitVec.ofNat 64 memoryPerWord +
    ((newActiveWords * newActiveWords) >>> quadraticShift) -
    ((activeWords * activeWords) >>> quadraticShift)

/-- EthLib's price of `words` whole words of memory. -/
theorem memoryGasCost_words (words : Nat) :
    memoryGasCost (wordSize * words) =
      memoryPerWord * words + words * words / quadraticDivisor := by
  show memoryGasCost (32 * words) = 3 * words + words * words / 512
  rw [memoryGasCost_eq, wordCount_eq]
  have whole : (32 * words + 31) / 32 = words := by omega
  rw [whole]
  all_goals rfl

/-- The square of a word count whose square fits a `ulong`, shifted right by `quadraticShift`, is
    the square over `quadraticDivisor`. -/
theorem square_shift_toNat (x : BitVec 64) (fits : x.toNat * x.toNat < 2 ^ 64) :
    ((x * x) >>> quadraticShift).toNat = x.toNat * x.toNat / quadraticDivisor := by
  rw [BitVec.toNat_ushiftRight, BitVec.toNat_mul, Nat.mod_eq_of_lt fits, Nat.shiftRight_eq_div_pow]
  all_goals rfl

/-- Growing from `a` to `n` words, below `expansionWordLimit` words, `ExpansionCost` wraps nowhere:
    it is `memoryPerWord (n - a) + n² / quadraticDivisor - a² / quadraticDivisor`. -/
theorem expansionCost_toNat {a n : BitVec 64} (grows : a ≤ n) (small : n.toNat < expansionWordLimit) :
    (expansionCost a n).toNat =
      memoryPerWord * (n.toNat - a.toNat) + n.toNat * n.toNat / quadraticDivisor -
        a.toNat * a.toNat / quadraticDivisor := by
  simp only [memoryPerWord, quadraticDivisor, expansionWordLimit] at small ⊢
  have le : a.toNat ≤ n.toNat := grows
  have nn : n.toNat * n.toNat < 2 ^ 64 :=
    Nat.lt_of_le_of_lt (Nat.mul_le_mul (by omega : n.toNat ≤ 2 ^ 32 - 1)
      (by omega : n.toNat ≤ 2 ^ 32 - 1)) (by decide)
  have aa : a.toNat * a.toNat ≤ n.toNat * n.toNat := Nat.mul_le_mul le le
  have hn := square_shift_toNat n nn
  have ha := square_shift_toNat a (Nat.lt_of_le_of_lt aa nn)
  simp only [quadraticDivisor] at hn ha
  have three : (BitVec.ofNat 64 memoryPerWord).toNat = 3 := rfl
  have linear : ((n - a) * BitVec.ofNat 64 memoryPerWord).toNat = 3 * (n.toNat - a.toNat) := by
    rw [BitVec.toNat_mul, BitVec.toNat_sub_of_le grows, three]
    omega
  have squares := Nat.div_le_div_right (c := 512) aa
  unfold expansionCost
  generalize n.toNat * n.toNat = p at *
  generalize a.toNat * a.toNat = q at *
  have sum : ((n - a) * BitVec.ofNat 64 memoryPerWord + ((n * n) >>> quadraticShift)).toNat =
      3 * (n.toNat - a.toNat) + p / 512 := by
    rw [BitVec.toNat_add, linear, hn]
    omega
  have covered : (a * a) >>> quadraticShift ≤
      (n - a) * BitVec.ofNat 64 memoryPerWord + ((n * n) >>> quadraticShift) := by
    rw [BitVec.le_def, sum, ha]
    omega
  rw [BitVec.toNat_sub_of_le covered, sum, ha]

/-- Growing from `a` to `n` words, below `expansionWordLimit` words, `ExpansionCost` is EthLib's
    price of the new memory less the price of the old one. -/
theorem expansionCost_eq {a n : BitVec 64} (grows : a ≤ n) (small : n.toNat < expansionWordLimit) :
    (expansionCost a n).toNat =
      memoryGasCost (wordSize * n.toNat) - memoryGasCost (wordSize * a.toNat) := by
  have le : a.toNat ≤ n.toNat := grows
  have squares := Nat.div_le_div_right (c := 512) (Nat.mul_le_mul le le)
  rw [expansionCost_toNat grows small, memoryGasCost_words, memoryGasCost_words]
  simp only [memoryPerWord, quadraticDivisor]
  generalize n.toNat * n.toNat = p at *
  generalize a.toNat * a.toNat = q at *
  omega

/-- `expansionCost_eq` holds for a memory growing from nothing to one word. -/
example : (0#64 ≤ 1#64) ∧ (1#64).toNat < expansionWordLimit := by decide

/-- The 56 bytes of `EthereumGasPolicy` as seven words, in layout order. This is the layout of the
    Release build that the gates extract; a `ZK_EVM` build has no `UnspentGasBeforeHalt` field. -/
structure Policy where
  /-- `Value`: the execution gas left, a `ulong`. -/
  value : BitVec 64
  /-- `StateReservoir`, a `long`. -/
  reservoir : BitVec 64
  /-- `StateGasUsed`, a `long`. -/
  used : BitVec 64
  /-- `StateGasSpill`, a `long`. -/
  spill : BitVec 64
  /-- `StateGasSpillRefunded`, a `long`. -/
  spillRefunded : BitVec 64
  /-- `UnspentGasBeforeHalt`, a `ulong`. -/
  unspent : BitVec 64
  /-- Bytes 48 to 55: `OutOfGas`, `IndependentStatePool` and padding. -/
  tail : BitVec 64
  deriving DecidableEq, Repr

/-- `EthereumGasPolicy.UpdateGas` and `TryReserveChildGas(ref, ulong)`: take `cost` from `Value`
    when it covers it; otherwise keep `Value` in `UnspentGasBeforeHalt`, clear `Value` and fail. -/
def Policy.charge (g : Policy) (cost : BitVec 64) : Bool × Policy :=
  if g.value < cost then (false, { g with unspent := g.value, value := 0#64 })
  else (true, { g with value := g.value - cost })

/-- The cap of the 63/64 rule in `ulong` arithmetic: all but one `callGasDivisor`th of
    `available`. -/
def callGasCap (available : BitVec 64) : BitVec 64 :=
  available - available / BitVec.ofNat 64 callGasDivisor

/-- `callGasCap` with its quotient as the compiled code computes it. -/
theorem callGasCap_eq (available : BitVec 64) :
    callGasCap available = available - BitVec.ofNat 64 (available.toNat / callGasDivisor) := by
  unfold callGasCap
  congr 1
  apply BitVec.eq_of_toNat_eq
  have := available.isLt
  simp only [BitVec.toNat_udiv, BitVec.toNat_ofNat, callGasDivisor, Nat.reducePow, Nat.reduceMod]
  try rw [Nat.mod_eq_of_lt (show 64 < 2 ^ 64 by decide)]
  all_goals omega

/-- The gas that `TryReserveChildGasCore(ref, bool, out ulong)` passes on: `callGasCap` of
    `available` under the 63/64 rule, and all of it otherwise. -/
def childGas (use63Over64 : Bool) (available : BitVec 64) : BitVec 64 :=
  if use63Over64 then callGasCap available else available

/-- `EthereumGasPolicy.TryReserveChildGasCore(ref, bool, out ulong)`: the gas it passes on in
    `childGas`, then `charge` of that gas. -/
def tryReserveChildGasCore (use63Over64 : Bool) (g : Policy) : BitVec 64 × Bool × Policy :=
  (childGas use63Over64 g.value, g.charge (childGas use63Over64 g.value))

/-- `callGasCap` is EthLib's `maxMessageCallGas`. -/
theorem cap_toNat (available : BitVec 64) :
    (callGasCap available).toNat = maxMessageCallGas available.toNat := by
  unfold callGasCap
  have quotient : (available / BitVec.ofNat 64 callGasDivisor).toNat = available.toNat / 64 := by
    simp only [BitVec.toNat_udiv, BitVec.toNat_ofNat, callGasDivisor, Nat.reducePow, Nat.reduceMod]
    try rw [Nat.mod_eq_of_lt (show 64 < 2 ^ 64 by decide)]
    all_goals omega
  have below : available / BitVec.ofNat 64 callGasDivisor ≤ available := by
    rw [BitVec.le_def, quotient]
    omega
  rw [maxMessageCallGas_eq, BitVec.toNat_sub_of_le below, quotient]

/-- The gas `TryReserveChildGasCore` passes on is EthLib's `createMessageGas` of `Value`, with the
    63/64 rule from Tangerine Whistle. -/
theorem childGas_toNat (fork : Fork) (available : BitVec 64) :
    (childGas (decide (fork ≥ .tangerineWhistle)) available).toNat =
      createMessageGas fork available.toNat := by
  unfold childGas createMessageGas
  by_cases rule : fork ≥ .tangerineWhistle
  · rw [if_pos (decide_eq_true rule), if_pos rule]
    exact cap_toNat available
  · rw [if_neg (fun chosen => rule (of_decide_eq_true chosen)), if_neg rule]

/-- The gas passed on never exceeds `Value`. -/
theorem childGas_le (use63Over64 : Bool) (available : BitVec 64) :
    childGas use63Over64 available ≤ available := by
  unfold childGas
  split
  · rw [BitVec.le_def, cap_toNat]
    exact maxMessageCallGas_le _
  · exact BitVec.le_refl _

/-- `TryReserveChildGasCore` always succeeds: it passes on EthLib's `createMessageGas` of `Value`
    and leaves the rest in `Value`; no other byte of the policy changes. -/
theorem tryReserveChildGasCore_eq (fork : Fork) (g : Policy) :
    (tryReserveChildGasCore (decide (fork ≥ .tangerineWhistle)) g).1.toNat =
        createMessageGas fork g.value.toNat ∧
      (tryReserveChildGasCore (decide (fork ≥ .tangerineWhistle)) g).2 =
        (true, { g with value := g.value - childGas (decide (fork ≥ .tangerineWhistle)) g.value }) := by
  refine ⟨childGas_toNat fork g.value, ?_⟩
  have covered := childGas_le (decide (fork ≥ .tangerineWhistle)) g.value
  show g.charge (childGas _ g.value) = _
  unfold Policy.charge
  rw [if_neg (by rw [BitVec.lt_def]; rw [BitVec.le_def] at covered; omega)]

end EvmGasProof
