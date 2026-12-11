-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Trie.Node.Model
import EthLib.Execution.Trie.Root
import EthLib.Execution.Proofs.Trie.Root
import EthLib.Serialization.Proofs.Rlp.Bound
import EthLib.Serialization.Proofs.Rlp.Canonical

/-!
# Child references against EthLib

EthLib's `encodeChildM` is `n` of Yellow Paper Appendix D: a parent holds a child node in place
when the node's encoding is shorter than 32 bytes, and by the Keccak-256 of that encoding
otherwise. `held_reference` describes the bytes a parent then writes for the child: the empty
string `0x80` for no node, a list shorter than a hash in place, or `0xa0` and the hash. In each case
`canonicalChildLength` of the first byte is the length of those bytes, and `embeddedChild` of the
first byte holds exactly for a node in place. `batchable_iff_hashed` makes `batchable` of the
length of a node's encoding EthLib's choice to hold it by hash, up to `maxBatchableLength` bytes.
-/

namespace TrieNodeProof
open EthLib.Base EthLib.Serialization.Rlp EthLib.Execution.Trie

/-! ## The constants in EthLib's terms -/

/-- `emptyString` is the prefix of an empty byte string. -/
theorem emptyString_eq : (emptyString : Nat) = PayloadKind.bytes.offset := rfl

/-- `hashString` is the prefix of a byte string of `hashSize` bytes. -/
theorem hashString_eq : (hashString : Nat) = PayloadKind.bytes.offset + hashSize := rfl

/-- `listOffset` is the prefix of an empty list. -/
theorem listOffset_eq : (listOffset : Nat) = PayloadKind.list.offset := rfl

/-! ## The prefix byte, as the C# reads it -/

/-- A prefix byte read into an `int`. -/
def asInt (b : UInt8) : BitVec 32 := BitVec.ofNat 32 b.toNat

/-- A prefix byte read into an `nint`. -/
def asNative (b : UInt8) : BitVec 64 := BitVec.ofNat 64 b.toNat

/-- On the first byte of a list shorter than a hash, `canonicalChildLength` is the length of the
    list's encoding and `embeddedChild` holds; the byte is not `hashString`. -/
theorem short_list_prefix : ∀ k, k < hashSize - 1 →
    (canonicalChildLength (asInt (UInt8.ofNat (listOffset + k)))).toNat = k + 1 ∧
    (UInt8.ofNat (listOffset + k)).toNat ≠ hashString ∧
    embeddedChild (asNative (UInt8.ofNat (listOffset + k))) = 1 := by
  decide +kernel

/-- `embeddedChild` holds on a byte exactly when it starts a list shorter than a hash. -/
theorem embeddedChild_byte : ∀ n, n < 256 →
    (embeddedChild (asNative (UInt8.ofNat n)) = 1 ↔ listOffset ≤ n ∧ n < listOffset + hashSize - 1) := by
  decide +kernel

/-- On a length up to `maxBatchableLength`, `batchable` holds exactly from `hashSize` bytes on. -/
theorem batchable_length : ∀ n, n < maxBatchableLength + 1 →
    (batchable (BitVec.ofNat 32 n) = 1 ↔ hashSize ≤ n) := by
  decide +kernel

/-! ## The encodings of child references -/

/-- The empty byte string encodes as `emptyString` alone. -/
theorem encode_empty : encode (.bytes .empty) = .ok ⟨#[emptyString]⟩ := rfl

/-- A list that encodes to fewer bytes than a hash: one prefix byte, `listOffset` plus the length
    of the joined encodings of its items, then those encodings. -/
theorem encode_list_short {items : List Item} {e : ByteArray}
    (h : encode (.list items) = .ok e) (short : e.size < hashSize) :
    ∃ payload : ByteArray, payload.size < hashSize - 1 ∧
      e.data.toList = UInt8.ofNat (listOffset + payload.size) :: payload.data.toList := by
  cases hJoin : joinEncodings items with
  | error err => simp [encode, hJoin, bind, Except.bind] at h
  | ok payload =>
    cases hPre : lengthPrefix .list payload.size with
    | error err => simp [encode, hJoin, hPre, bind, Except.bind] at h
    | ok pre =>
      simp [encode, hJoin, hPre, bind, Except.bind, pure, Except.pure] at h
      subst h
      have one := one_le_lengthPrefix_size _ _ _ hPre
      simp only [ByteArray.size_append] at short
      have small : payload.size < 31 := by omega
      have fits : payload.size < 56 := by omega
      unfold lengthPrefix at hPre
      rw [if_pos fits] at hPre
      cases hPre
      refine ⟨payload, small, ?_⟩
      simp [ByteArray.data_append, PayloadKind.offset]

/-- A hash encodes as `hashString`, then its bytes. -/
theorem encode_hash (h : Hash32) :
    encode (.bytes ⟨h.toArray⟩) = .ok (⟨#[hashString]⟩ ++ ⟨h.toArray⟩) := by
  have size : (ByteArray.mk h.toArray).size = hashSize := h.size_toArray
  have notSingle : isSingleLowByte ⟨h.toArray⟩ = false := by
    unfold isSingleLowByte
    rw [dif_neg (show ¬(ByteArray.mk h.toArray).size = 1 by rw [size]; decide)]
  have hPre : lengthPrefix .bytes (ByteArray.mk h.toArray).size = .ok ⟨#[hashString]⟩ := by
    rw [size]
    rfl
  exact encode_bytes_of_prefix _ _ notSingle hPre

/-- The node of `unencoded` is a list, unless there is no node. -/
theorem unencoded_list (node : InternalNode) : ∃ items, unencoded (some node) = .list items := by
  cases node <;> exact ⟨_, rfl⟩

/-- The bytes a parent writes for a child it holds by EthLib's `encodeChildM`, starting with
    `lead`:

    - `canonicalChildLength` of `lead` is their length;
    - the child is held by hash exactly when `lead` is `hashString`;
    - otherwise `lead` is `emptyString` (no node) or `embeddedChild` holds of it (a node in place). -/
theorem held_reference (hash : ByteArray → Hash32) (node : Option InternalNode)
    (held : Item × Option ByteArray) (h : (encodeChildM (m := Id) hash node).run = .ok held) :
    ∃ e lead tail, encode held.1 = .ok e ∧ e.data.toList = lead :: tail ∧
      (canonicalChildLength (asInt lead)).toNat = e.size ∧
      (held.2.isSome = true ↔ lead.toNat = hashString) ∧
      (held.2.isNone = true → lead.toNat = emptyString ∨ embeddedChild (asNative lead) = 1) := by
  rw [encodeChild_eq] at h
  cases hEnc : encode (unencoded node) with
  | error err =>
    rw [hEnc] at h
    simp [bind, Bind.bind, Except.bind] at h
  | ok encoded =>
    rw [hEnc] at h
    by_cases small : encoded.size < 32
    · simp [Bind.bind, Except.bind, Pure.pure, Except.pure, small] at h
      subst h
      cases node with
      | none =>
        refine ⟨⟨#[emptyString]⟩, emptyString, [], rfl, rfl, by decide, ?_, fun _ => Or.inl rfl⟩
        exact ⟨fun kept => by simp at kept, fun named => absurd named (by decide)⟩
      | some node =>
        obtain ⟨items, list⟩ := unencoded_list node
        have listEncoded := hEnc
        rw [list] at listEncoded
        obtain ⟨payload, short, bytes⟩ := encode_list_short listEncoded small
        obtain ⟨length, notHash, embedded⟩ := short_list_prefix payload.size short
        have size : encoded.size = payload.size + 1 := by
          have counted := congrArg List.length bytes
          simp only [Array.length_toList, List.length_cons] at counted
          exact counted
        refine ⟨encoded, _, _, hEnc, bytes, by rw [length, size], ?_, fun _ => Or.inr embedded⟩
        exact ⟨fun kept => by simp at kept, fun named => absurd named notHash⟩
    · simp [Bind.bind, Except.bind, Pure.pure, Except.pure, small] at h
      subst h
      have size : (ByteArray.mk (hash encoded).toArray).size = hashSize := (hash encoded).size_toArray
      refine ⟨_, hashString, (hash encoded).toArray.toList, encode_hash (hash encoded), ?_, ?_,
        ⟨fun _ => rfl, fun _ => rfl⟩, fun hashed => by simp at hashed⟩
      · simp [ByteArray.data_append]
      · rw [ByteArray.size_append, size]
        decide

/-- Up to `maxBatchableLength` bytes, `batchable` of the length of a node's encoding holds exactly
    when EthLib's `encodeChildM` holds the node by hash. -/
theorem batchable_iff_hashed (hash : ByteArray → Hash32) (node : Option InternalNode)
    (held : Item × Option ByteArray) (h : (encodeChildM (m := Id) hash node).run = .ok held)
    (e : ByteArray) (hEnc : encode (unencoded node) = .ok e) (fits : e.size ≤ maxBatchableLength) :
    batchable (BitVec.ofNat 32 e.size) = 1 ↔ held.2.isSome = true := by
  rw [batchable_length e.size (by omega)]
  rw [encodeChild_eq, hEnc] at h
  by_cases small : e.size < 32
  · simp [Bind.bind, Except.bind, Pure.pure, Except.pure, small] at h
    subst h
    exact ⟨fun big => absurd big (by omega), fun kept => by simp at kept⟩
  · simp [Bind.bind, Except.bind, Pure.pure, Except.pure, small] at h
    subst h
    exact ⟨fun _ => rfl, fun _ => by omega⟩

/-! ## The preconditions are satisfiable -/

/-- `held_reference` and `batchable_iff_hashed` apply to the empty child. -/
example : (encodeChildM (m := Id) (fun _ => Vector.replicate 32 0) none).run =
    .ok (.bytes .empty, none) := rfl

end TrieNodeProof
