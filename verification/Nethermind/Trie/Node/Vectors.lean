-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Trie.Node.Spec
import EthLib.Base.Hex
import EthLib.Cryptography.Hash.Keccak

/-!
Spec vectors.

- EthLib's `root` with Keccak-256 against the `trieanyorder.json` roots of ethereum/tests at
  `08b5fe38c23c3ea4f88af93e10fbf03b715414f7`, which hold children both in place and by hash.
- The child references EthLib writes for nodes on either side of 32 bytes, against the three
  models.
- EthLib's encodings of byte strings and lists of every payload length to 299 bytes, against the
  two prefix tables.
-/

namespace TrieNodeProof.Vectors
open EthLib.Base EthLib.Serialization.Rlp EthLib.Execution.Trie
open EthLib.Cryptography.Hash.Keccak (keccak256)

/-- The bytes of an ASCII string. -/
def ascii (text : String) : ByteArray := text.toUTF8

/-- EthLib's root of a map, set in the order given, as `0x`-prefixed hex. -/
def rootHex (pairs : List (ByteArray × ByteArray)) : String :=
  match root keccak256 ⟨false, setPairs pairs⟩ with
  | .ok hash => hexString hash.toList
  | .error _ => ""

/-! ## `trieanyorder.json` -/

#guard rootHex [] == "0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421"
#guard rootHex [(ascii "A", ascii "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] ==
  "0xd23786fb4a010da3ce639d66d5e904a11dbc02746d1ce25029e53290cabf28ab"
#guard rootHex [(ascii "doe", ascii "reindeer"), (ascii "dog", ascii "puppy"),
    (ascii "dogglesworth", ascii "cat")] ==
  "0x8aad789dff2f538bca5d8ea56e8abe10f4c7ba3a5dea95fea4cd6e7c3a1168d3"
#guard rootHex [(ascii "do", ascii "verb"), (ascii "horse", ascii "stallion"),
    (ascii "doge", ascii "coin"), (ascii "dog", ascii "puppy")] ==
  "0x5991bb8c6514148a29db676a14ac506cd2cd5775ace63c30a4fe457715e9ac84"
#guard rootHex [(ascii "foo", ascii "bar"), (ascii "food", ascii "bass")] ==
  "0x17beaa1648bafa633cda809c90c04af50fc8aed3cb40d16efbddee6fdf63c4c3"
#guard rootHex [(ascii "be", ascii "e"), (ascii "dog", ascii "puppy"), (ascii "bed", ascii "d")] ==
  "0x3f67c7a47520f79faa29255d2d3c084a7a6df0453116ed7232ff10277a8be68b"
#guard rootHex [(ascii "test", ascii "test"), (ascii "te", ascii "testy")] ==
  "0x8452568af70d8d140f58d941338542f645fcca50094b20f3c3d8c3df49337928"
#guard rootHex [(⟨#[0x00, 0x45]⟩, ⟨#[0x01, 0x23, 0x45, 0x67, 0x89]⟩),
    (⟨#[0x45, 0x00]⟩, ⟨#[0x98, 0x76, 0x54, 0x32, 0x10]⟩)] ==
  "0x285505fcabe84badc8aa310e2aae17eddc7d120aabec8a476902c8184b3a3503"

/-! ## Child references -/

/-- The bytes a parent writes for `node`, and whether it holds the node by hash. -/
def reference (node : Option InternalNode) : Option (ByteArray × Bool) :=
  match (encodeChildM (m := Id) keccak256 node).run with
  | .ok held => match encode held.1 with
    | .ok e => some (e, held.2.isSome)
    | .error _ => none
  | .error _ => none

/-- The length of the encoding of `node` itself. -/
def nodeLength (node : Option InternalNode) : Nat :=
  match encode (unencoded node) with
  | .ok e => e.size
  | .error _ => 0

/-- `held_reference` and `batchable_iff_hashed` on one node. -/
def agrees (node : Option InternalNode) : Bool :=
  match reference node with
  | some (e, hashed) =>
    match e.data.toList with
    | lead :: _ =>
      (canonicalChildLength (asInt lead)).toNat == e.size &&
      (hashed == (lead.toNat == hashString)) &&
      (hashed || lead.toNat == emptyString || embeddedChild (asNative lead) == 1) &&
      ((batchable (BitVec.ofNat 32 (nodeLength node)) == 1) == hashed)
    | [] => false
  | none => false

/-- A leaf with `count` bytes of value. -/
def leaf (count : Nat) : Option InternalNode :=
  some (.leaf [1, 2, 3] ⟨(List.replicate count 0x2a).toArray⟩)

-- No node, leaves whose encodings are 30, 31, 32 and 33 bytes long, and an extension over a leaf.
#guard agrees none
#guard [(leaf 25, 30), (leaf 26, 31), (leaf 27, 32), (leaf 28, 33)].all fun (node, length) =>
  nodeLength node == length
#guard [leaf 0, leaf 25, leaf 26, leaf 27, leaf 28, leaf 100].all agrees
#guard (reference (leaf 26)).map (·.2) == some false
#guard (reference (leaf 27)).map (·.2) == some true
#guard agrees (some (.extension [4, 5] (.list [.bytes ⟨#[0x20]⟩, .bytes ⟨#[0x2a]⟩])))

/-! ## Prefix tables -/

/-- Whether both tables, read at the first byte of EthLib's encoding of `item`, agree with it:
    `prefixLength` is the bytes before the `payload` ones, and `totalRlpLength` all the bytes of a
    short form. -/
def tablesAgree (item : Item) (payload : Nat) : Bool :=
  match encode item with
  | .ok e =>
    match e.data.toList with
    | lead :: _ => prefixLength lead.toNat == e.size - payload &&
        (totalRlpLength lead.toNat == e.size ||
          (totalRlpLength lead.toNat == 0 && shortPayloadLimit ≤ payload))
    | [] => false
  | .error _ => false

#guard (List.range 300).all fun n => tablesAgree (.bytes ⟨(List.replicate n 0x55).toArray⟩) n
#guard (List.range 300).all fun n => tablesAgree (.list (List.replicate n (.bytes ⟨#[0x01]⟩))) n
#guard tablesAgree (.bytes ⟨#[0x80]⟩) 1

/-! ## The models -/

#guard [(0x00, 0), (0x7f, 0), (0x80, 1), (0xb7, 1), (0xb8, 2), (0xbf, 9), (0xc0, 1), (0xf7, 1),
  (0xf8, 2), (0xff, 9)].all fun (b, n) => prefixLength b == n
#guard [(0x00, 1), (0x7f, 1), (0x80, 1), (0x81, 2), (0xb7, 56), (0xb8, 0), (0xbf, 0), (0xc0, 1),
  (0xf7, 56), (0xf8, 0), (0xff, 0)].all fun (b, n) => totalRlpLength b == n

#guard canonicalChildLength 0x80 == 1
#guard canonicalChildLength 0xa0 == 33
#guard canonicalChildLength 0xc1 == 2
#guard canonicalChildLength 0xde == 31
#guard [0xc0, 0xd0, 0xde].all fun b => embeddedChild b == 1
#guard [0x00, 0x80, 0xa0, 0xbf, 0xdf, 0xff, 0x8000000000000000, 0xFFFFFFFFFFFFFFFF].all fun b =>
  embeddedChild b == 0
#guard [32, 33, 532, 543].all fun n => batchable n == 1
#guard [0, 31, 544, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF].all fun n => batchable n == 0

/-! ## Negative controls -/

-- A wrong root, the length of a hash without its prefix, and a hash taken for a node in place.
#guard rootHex [(ascii "foo", ascii "bar"), (ascii "food", ascii "bass")] !=
  "0x17beaa1648bafa633cda809c90c04af50fc8aed3cb40d16efbddee6fdf63c4c4"
#guard canonicalChildLength 0xa0 != 32
#guard embeddedChild 0xdf != 1
#guard batchable 31 != 1
-- A long prefix taken for a short one, and a payload length taken for the whole item.
#guard prefixLength 0xb8 != 1
#guard totalRlpLength 0x81 != 1
#guard !tablesAgree (.bytes ⟨#[0x80]⟩) 0

end TrieNodeProof.Vectors
