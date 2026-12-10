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

end Eip7928
