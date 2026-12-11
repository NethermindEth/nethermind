# Trie child references

Proofs about how a trie node holds its children, in place below 32 bytes and by hash from 32 bytes
on, and about the prefix tables that read node RLP, against EthLib's `Execution/Trie/Root` (`encodeChildM`, `n` of Yellow Paper Appendix D) and
`Serialization/Rlp/Encode`, from the pinned `EthLib` dependency.

## What is proved

| Gate | Method | Theorem |
| --- | --- | --- |
| `CanonicalChildRlpLength-scalar` | `TrieNode.TrieNodeDecoder.CanonicalChildRlpLength(int)` | `TrieNodeProof.CanonicalChildRlpLength.correctness` |
| `IsEmbeddedChild-scalar` | `SecuredTrieNodeValidator.IsEmbeddedChild(nint)` | `TrieNodeProof.IsEmbeddedChild.correctness` |
| `IsBatchableBranchRlp-scalar` | `TrieNode.IsBatchableBranchRlp(int)` | `TrieNodeProof.IsBatchableBranchRlp.correctness` |
| `GetPrefixLength-scalar` | `NodeRlpReader.GetPrefixLength(int)` | `TrieNodeProof.PrefixLength.correctness` |
| `GetTotalRlpLength-scalar` | `NodeRlpReader.GetTotalRlpLength(int)` | `TrieNodeProof.TotalRlpLength.correctness` |

From any well-formed memory, each of the first three methods returns, without fault and without
changing memory, the function of the same name in `Model.lean`: `canonicalChildLength`,
`embeddedChild` and `batchable`. From any well-formed memory whose statics are consistent, and for a
prefix byte below 256 (which the C# asserts), the last two read their static table through
`PrefixLengthData` and `TotalRlpLengthData` and return `prefixLength` and `totalRlpLength` of the
byte; each gate also proves that the table bytes in the assembly are that function of every index.
`Spec.lean` relates them to EthLib:

- `held_reference`: for any node, the bytes a parent writes for the child that `encodeChildM`
  returns start with a byte whose `canonicalChildLength` is their length. The child is held by hash
  exactly when that byte is `0xa0`; otherwise it is `0x80` (no node) or a byte on which
  `embeddedChild` holds (a node in place, a list shorter than a hash).
- `embeddedChild_byte`: `embeddedChild` holds on a byte exactly from `0xc0` to `0xde`, the first
  bytes of lists shorter than a hash.
- `batchable_iff_hashed`: for a node whose encoding has at most `maxBatchableLength` (543) bytes,
  `batchable` of that length holds exactly when `encodeChildM` holds the node by hash.
- `prefix_tables`: for any prefix EthLib's `lengthPrefix` writes, of a byte string or a list,
  `prefixLength` of its first byte is its size, and `totalRlpLength` of that byte is the size of
  prefix and payload below `shortPayloadLimit` (56) payload bytes and zero from there on.

`IsBatchableBranchRlp-scalar` assumes that the static constructor of `TrieNode` has completed, as
LeanCIL requires of a method of a type that has one; the method reads no static field. The other
gates assume nothing beyond their preconditions; `NodeRlpReader` has no static constructor.
Axioms: `propext`, `Classical.choice`, `Quot.sound`.

## The spec

EthLib's `root` with Keccak-256 is checked in `Vectors.lean` against the seven roots of
`TrieTests/trieanyorder.json` of ethereum/tests at `08b5fe38c23c3ea4f88af93e10fbf03b715414f7` and
the empty root. Those maps hold children both in place and by hash. The child references of no node,
of leaves whose encodings have 30 to 33 bytes and of an extension are checked against all three
models. Both prefix tables are checked against EthLib's encodings of byte strings and lists with
every payload length up to 299 bytes. Negative controls alter a root, a length, a bound and a table
entry.

## Not covered

- The node encoders `TrieNodeDecoder.EncodeLeaf`, `EncodeExtension`, `RlpEncodeBranch` and
  `WriteChild`, and `TrieNode.GenerateKey` and `ResolvePreparedKey`, which apply the 32-byte rule.
  They read `TrieNode` objects through `object` fields and `INodeData` interface calls, use
  `CappedArray<byte>` and `Hash256` from `Nethermind.Core`, and call `Keccak.Compute`, `Rlp.Encode`
  and the `Metrics` counters. LeanCIL cannot yet extract these.
- The roots of a key/value set: `PatriciaTree`, `TxTrie`, `ReceiptTrie` and `WithdrawalTrie`, which
  build `TrieNode` objects for the same reasons.
- `SecuredTrieNodeValidator.Validate`, `ItemEnd` and `AreItems` (recursion and exceptions), and
  the instance methods of `NodeRlpReader`, which keeps its input in a span field.
- Admitted but not yet proved: `SecuredTrieNodeValidator.TryReadItem`, `IsHash` and
  `SkipHashOrEmpty`, `TrieNode.StartsWithThreeHashes`, and `HexPrefix.ByteLength` and
  `CopyToSpan`. `CopyToSpan`, the leaf and extension key encoder, packs nibbles through
  `Nibbles.PackWords`, a loop of word-wide bit operations that needs its own loop proof.
