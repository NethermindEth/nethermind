import EthLib.Execution.Blocks.BlockAccessList

/-!
# EIP-7928: the range of a block access index

EthLib builds the block access list of a block from its execution, so it never checks the range of
an index. A received list must be checked: in a block of `n` transactions, an index is 0 before
the transactions, `i + 1` after the transaction `i`, and `n + 1` after the last one.

Transcribed from [EIP-7928][eip7928] at `edba685d7f9a99910c0b5bb5d8c99ffd58e9f56d` ("`BlockAccessIndex`
values MUST be assigned as follows") and the post-execution rule
`block_access_index = len(transactions) + 1`.

[eip7928]: https://github.com/ethereum/EIPs/blob/edba685d7f9a99910c0b5bb5d8c99ffd58e9f56d/EIPS/eip-7928.md#blockaccessindex-assignment
-/

namespace Eip7928

open EthLib.Execution.Blocks

/-- The block access index of every change of a list: storage, balance, nonce and code. -/
def indices (bal : BlockAccessList) : List Nat :=
  bal.flatMap fun a =>
    (a.storageChanges.flatMap fun s => s.changes.map (·.index.toNat)) ++
      a.balanceChanges.map (·.index.toNat) ++ a.nonceChanges.map (·.index.toNat) ++
      a.codeChanges.map (·.index.toNat)

/-- Whether each index of a list is in range for a block of `txCount` transactions: at most
`txCount + 1`. -/
def indicesWithin (bal : BlockAccessList) (txCount : Nat) : Bool :=
  (indices bal).all (· ≤ txCount + 1)

/-- The largest block access index of a list, 0 when it has none. -/
def maxIndex (bal : BlockAccessList) : Nat :=
  (indices bal).foldl max 0

theorem foldl_max_le_iff (l : List Nat) (acc bound : Nat) :
    l.foldl max acc ≤ bound ↔ acc ≤ bound ∧ ∀ x ∈ l, x ≤ bound := by
  induction l generalizing acc with
  | nil => simp
  | cons x xs ih =>
    simp only [List.foldl_cons, ih, Nat.max_le, List.forall_mem_cons]
    tauto

/-- Every index is in range exactly when the largest one is: the form Nethermind checks, after
the decoder has recorded the largest index. -/
theorem indicesWithin_iff_maxIndex_le (bal : BlockAccessList) (txCount : Nat) :
    indicesWithin bal txCount = true ↔ maxIndex bal ≤ txCount + 1 := by
  simp [indicesWithin, maxIndex, foldl_max_le_iff]

example : maxIndex [] = 0 := rfl

end Eip7928
