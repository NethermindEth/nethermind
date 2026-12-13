import EthLib.Execution.Proofs.Blocks.BlockAccessList

/-!
# The size rule of a block access list, as words

`Nethermind.Core.Eip7928Constants.ExceedsItemLimit(long itemCount, ulong gasLimit)` over the words
of its arguments. The gate `ExceedsItemLimit` proves that the compiled method computes
`exceedsItemLimit`; the theorems here relate it to the size rule of EthLib's
`BlockAccessList.check`.
-/

namespace BalProof

open EthLib.Execution.Blocks
open EthLib.Execution.Blocks.BlockAccessList

/-- `ExceedsItemLimit`: 1 when `itemCount`, as a `long`, is positive and above `gasLimit / 2000`,
as a `ulong`, else 0. -/
def exceedsItemLimit (itemCount gasLimit : BitVec 64) : BitVec 32 :=
  if (0#64).slt itemCount = true ∧ gasLimit / 2000#64 < itemCount then 1 else 0

/-- `exceedsItemLimit` over numbers, with EthLib's `ITEM_COST`. -/
theorem exceedsItemLimit_eq (itemCount gasLimit : BitVec 64) :
    exceedsItemLimit itemCount gasLimit =
      if 0 < itemCount.toInt ∧ gasLimit.toNat / ITEM_COST < itemCount.toNat then 1 else 0 := by
  unfold exceedsItemLimit ITEM_COST
  simp [BitVec.slt_iff_toInt_lt, BitVec.lt_def, BitVec.toNat_udiv]

/-- A count that is not negative exceeds nothing exactly when it is within EthLib's size rule. -/
theorem exceedsItemLimit_eq_zero_iff {itemCount : BitVec 64} (gasLimit : BitVec 64)
    (nonNegative : 0 ≤ itemCount.toInt) :
    exceedsItemLimit itemCount gasLimit = 0 ↔ itemCount.toNat ≤ gasLimit.toNat / ITEM_COST := by
  rw [exceedsItemLimit_eq]
  unfold ITEM_COST
  have lt := BitVec.isLt itemCount
  have toInt : itemCount.toInt = itemCount.toNat := by
    rw [BitVec.toInt_eq_toNat_cond] at nonNegative ⊢
    split at nonNegative
    · rename_i small
      rw [ite_cond_eq_true _ _ (eq_true small)]
    · rename_i large
      rw [ite_cond_eq_false _ _ (eq_false large)]
      simp only [Nat.reducePow] at lt nonNegative
      omega
  rw [toInt]
  split
  · rename_i over
    constructor
    · intro h
      exact absurd h (by decide)
    · intro h
      omega
  · rename_i within
    constructor
    · intro _
      omega
    · intro _
      rfl

/-- EthLib's checks pass exactly when the order and uniqueness rules pass and `ExceedsItemLimit`
returns 0 on the item count of the list, given as a `long`. -/
theorem check_eq_ok_iff_exceedsItemLimit (bal : BlockAccessList) (gasLimit : BitVec 64)
    (fits : itemCount bal < 2 ^ 63) :
    check bal gasLimit.toNat = .ok () ↔ (∀ a ∈ bal, checkAccount a = .ok ()) ∧
      ascending (bal.map (addressKey ·.address)) = true ∧
      exceedsItemLimit (BitVec.ofNat 64 (itemCount bal)) gasLimit = 0 := by
  have toNat : (BitVec.ofNat 64 (itemCount bal)).toNat = itemCount bal := by
    rw [BitVec.toNat_ofNat]
    exact Nat.mod_eq_of_lt (by simp only [Nat.reducePow] at fits ⊢; omega)
  have small : 2 * itemCount bal < 2 ^ 64 := by
    simp only [Nat.reducePow] at fits ⊢
    omega
  have nonNegative : 0 ≤ (BitVec.ofNat 64 (itemCount bal)).toInt := by
    rw [BitVec.toInt_eq_toNat_cond, toNat, ite_cond_eq_true _ _ (eq_true small)]
    omega
  rw [check_eq_ok_iff, exceedsItemLimit_eq_zero_iff gasLimit nonNegative, toNat]

/-- The bound on the count is satisfiable: the empty list has no item. -/
example : itemCount ([] : BlockAccessList) < 2 ^ 63 := by decide

/-- A count of `gasLimit / 2000` items is within the limit, and one more exceeds it. -/
example : exceedsItemLimit 30000#64 60000000#64 = 0 ∧ exceedsItemLimit 30001#64 60000000#64 = 1 := by
  decide

end BalProof
