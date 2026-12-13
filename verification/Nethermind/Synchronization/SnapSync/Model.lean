-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Network.SnapRange
import EthLib.Execution.Proofs.Trie.HexPrefix

/-!
# A transcription of the snap range check

`SnapProviderHelper.BuildAndVerifyRoot` (`Nethermind.Synchronization/SnapSync/SnapProviderHelper.cs`)
decides whether one range of an AccountRange or StorageRanges answer is accepted. This file
transcribes it into Lean, line by line, with the trie it builds left abstract as a `SnapTree`.
`SnapProvider.AddStorageRange`'s checks before any range are transcribed as `storageOutOfBounds`.

LeanCIL does not extract these methods (see README.md), so the results about them are about this
transcription, not about the compiled code.
-/

namespace SnapRangeProof
open EthLib.Base EthLib.Execution.Trie

/-- The bytes of a `ValueHash256`, a path in the state or a storage trie. A macro rather than a
    definition, so that the terms the proofs see keep the literal. -/
macro "hashBytes" : term => `(32)

/-- `hashBytes` is the length of a Keccak-256 digest, the hash of an account address or slot. -/
theorem hashBytes_eq : (hashBytes : Nat) = EthLib.Cryptography.Hash.Keccak.DIGEST_LEN_256 := rfl

/-- The nibbles of a path: two for each byte, as `bytesToNibbleList` splits them. -/
macro "pathNibbles" : term => `(64)

theorem pathNibbles_eq (path : Hash32) :
    (bytesToNibbleList ⟨path.toArray⟩).length = pathNibbles := by
  rw [length_bytesToNibbleList]
  show 2 * path.toArray.size = 64
  rw [path.size_toArray]

/-- `AddRangeResult` (`Nethermind.Synchronization/SnapSync/AddRangeResult.cs`). -/
inductive AddRangeResult where
  | ok
  | missingRootHashInProofs
  | differentRootHash
  | expiredRootHash
  | invalidProofNode
  | invalidOrder
  | outOfBounds
  | emptyRange
  | invalidProof
  deriving DecidableEq, Repr

/-- `ValueHash256.CompareTo(other) < 0`: `BytesComparer.Compare`, a lexicographic comparison of the
    32 bytes as unsigned values. -/
def hashLt (a b : Hash32) : Bool :=
  decide (a.toList < b.toList)

/-- `BuildAndVerifyRoot`'s order check: each path is below the next. -/
def ordered : List (Hash32 × ByteArray) → Bool
  | first :: second :: rest => hashLt first.1 second.1 && ordered (second :: rest)
  | _ => true

/-- `BuildAndVerifyRoot`'s start check: `entries[0].Path < startingHash`. -/
def startsBefore (start : Hash32) : List (Hash32 × ByteArray) → Bool
  | first :: _ => hashLt first.1 start
  | [] => false

/-- What `FillBoundaryTree` and `BulkSetAndUpdateRootHash` read besides the proof: the expected
    root, the start and limit hashes, and the entries, whose first and last paths bound the walk. -/
structure RangeQuery where
  expected : Hash32
  start : Hash32
  limit : Hash32
  entries : List (Hash32 × ByteArray)

/-- The two operations of `ISnapTree` that `BuildAndVerifyRoot` reaches, as functions of the query
    and the proof. `fill` is `FillBoundaryTree` with the `catch` around it: its result, and whether
    the proof shows keys after the range. `rootAfter` is `BulkSetAndUpdateRootHash` on the tree
    that `fill` left, with `none` for a `MissingTrieNodeException`. `keepLeftLeaf`, which differs
    between the state and storage tries, is fixed per tree. -/
structure SnapTree where
  fill : RangeQuery → List ByteArray → AddRangeResult × Bool
  rootAfter : RangeQuery → List ByteArray → Option Hash32

/-- `SnapProviderHelper.BuildAndVerifyRoot`, for a range of `entries` from `start` up to `limit`
    with `proofs`, against the expected root. It returns the result and whether keys follow the
    range. -/
def buildAndVerifyRoot (tree : SnapTree) (expected start limit : Hash32)
    (entries : List (Hash32 × ByteArray)) (proofs : List ByteArray) : AddRangeResult × Bool :=
  if entries.isEmpty && proofs.isEmpty then (.emptyRange, false)
  else if !ordered entries then (.invalidOrder, false)
  else if startsBefore start entries then (.invalidOrder, false)
  else
    let query : RangeQuery := ⟨expected, start, limit, entries⟩
    -- `FillBoundaryTree` returns `(OK, false)` at once when there is no proof.
    let filled := if proofs.isEmpty then (AddRangeResult.ok, false) else tree.fill query proofs
    if filled.1 ≠ .ok then (filled.1, false)
    else
      match tree.rootAfter query proofs with
      | none => (.invalidProof, false)
      -- `tree.RootHash.ValueHash256 != expectedRootHash`, which `Bytes.AreEqual32` decides.
      | some built =>
        if built = expected then (.ok, filled.2 && !entries.isEmpty)
        else (.differentRootHash, false)

/-- The plain trie that holds exactly the entries, keyed by their paths, as EthLib's `verifyRange`
    builds it with no proof. -/
def wholeTrie (entries : List (Hash32 × ByteArray)) : Trie :=
  ⟨false, entries.map fun (key, value) => (⟨key.toArray⟩, value)⟩

/-- What `BulkSetAndUpdateRootHash` must compute with no proof: the root of the trie that holds
    exactly the entries, which must have no empty value. `Trie.root` fails only on an RLP payload of
    `2^64` bytes or more, which no reply holds; the contract maps that failure to `none`. -/
def WholeRootMeets (tree : SnapTree) : Prop :=
  ∀ query : RangeQuery, (∀ entry ∈ query.entries, entry.2.size ≠ 0) →
    tree.rootAfter query [] =
      (root EthLib.Cryptography.Hash.Keccak.keccak256 (wholeTrie query.entries)).toOption

/-- A tree whose root with no proof is EthLib's, which shows `WholeRootMeets` satisfiable. -/
def specTree (fill : RangeQuery → List ByteArray → AddRangeResult × Bool) : SnapTree where
  fill := fill
  rootAfter query _ :=
    (root EthLib.Cryptography.Hash.Keccak.keccak256 (wholeTrie query.entries)).toOption

theorem specTree_meets (fill : RangeQuery → List ByteArray → AddRangeResult × Bool) :
    WholeRootMeets (specTree fill) :=
  fun _ _ => rfl

/-- `SnapProvider.AddStorageRange`'s `OutOfBounds` check, for a reply that is not empty: more slot
    lists than requested accounts, or no requested account at all. -/
def storageOutOfBounds (accounts ranges : Nat) : Bool :=
  ranges > accounts || accounts = 0

end SnapRangeProof
