# Trie child references

Proofs about how a trie node holds its children, in place below 32 bytes and by hash from 32 bytes
on, against EthLib's `Execution/Trie/Root` (`encodeChildM`, `n` of Yellow Paper Appendix D) and
`Serialization/Rlp/Encode`, from the pinned `EthLib` dependency.

## What is proved

| Gate | Method | Theorem |
| --- | --- | --- |
| `CanonicalChildRlpLength-scalar` | `TrieNode.TrieNodeDecoder.CanonicalChildRlpLength(int)` | `TrieNodeProof.CanonicalChildRlpLength.correctness` |
| `IsEmbeddedChild-scalar` | `SecuredTrieNodeValidator.IsEmbeddedChild(nint)` | `TrieNodeProof.IsEmbeddedChild.correctness` |
| `IsBatchableBranchRlp-scalar` | `TrieNode.IsBatchableBranchRlp(int)` | `TrieNodeProof.IsBatchableBranchRlp.correctness` |

From any well-formed memory, each method returns, without fault and without changing memory, the
function of the same name in `Model.lean`: `canonicalChildLength`, `embeddedChild` and `batchable`.
`Spec.lean` relates them to EthLib:

- `held_reference`: for any node, the bytes a parent writes for the child that `encodeChildM`
  returns start with a byte whose `canonicalChildLength` is their length. The child is held by hash
  exactly when that byte is `0xa0`; otherwise it is `0x80` (no node) or a byte on which
  `embeddedChild` holds (a node in place, a list shorter than a hash).
- `embeddedChild_byte`: `embeddedChild` holds on a byte exactly from `0xc0` to `0xde`, the first
  bytes of lists shorter than a hash.
- `batchable_iff_hashed`: for a node whose encoding has at most `maxBatchableLength` (543) bytes,
  `batchable` of that length holds exactly when `encodeChildM` holds the node by hash.

`IsBatchableBranchRlp-scalar` assumes that the static constructor of `TrieNode` has completed, as
LeanCIL requires of a method of a type that has one; the method reads no static field. The other two
gates assume nothing.
Axioms: `propext`, `Classical.choice`, `Quot.sound`.

## The spec

EthLib's `root` with Keccak-256 is checked in `Vectors.lean` against the seven roots of
`TrieTests/trieanyorder.json` of ethereum/tests at `08b5fe38c23c3ea4f88af93e10fbf03b715414f7` and
the empty root. Those maps hold children both in place and by hash. The child references of no node,
of leaves whose encodings have 30 to 33 bytes and of an extension are checked against all three
models. Negative controls alter a root, a length and a bound.

## Not covered

- The node encoders `TrieNodeDecoder.EncodeLeaf`, `EncodeExtension`, `RlpEncodeBranch` and
  `WriteChild`, and `TrieNode.GenerateKey` and `ResolvePreparedKey`, which apply the 32-byte rule.
  They read `TrieNode` objects through `object` fields and `INodeData` interface calls, use
  `CappedArray<byte>` and `Hash256` from `Nethermind.Core`, and call `Keccak.Compute`, `Rlp.Encode`
  and the `Metrics` counters. LeanCIL cannot yet extract these.
- The roots of a key/value set: `PatriciaTree`, `TxTrie`, `ReceiptTrie` and `WithdrawalTrie`, which
  build `TrieNode` objects for the same reasons.
- `SecuredTrieNodeValidator.Validate`, `ItemEnd` and `AreItems` (recursion and exceptions), and
  `NodeRlpReader`, which keeps its input in a span field.
- Admitted but not yet proved: `SecuredTrieNodeValidator.TryReadItem`, `IsHash` and
  `SkipHashOrEmpty`, `NodeRlpReader.GetPrefixLength` and `GetTotalRlpLength`, and
  `TrieNode.StartsWithThreeHashes`.
