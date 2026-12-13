# Snap range check

Results about how `Nethermind.Synchronization` checks a range of an AccountRange or StorageRanges
answer, against EthLib's `Execution/Trie/Range` and `Execution/Network/SnapRange`.

LeanCIL does not extract `SnapProviderHelper` or `SnapProvider` (see "LeanCIL blockers"), so these
results are about a Lean transcription of the C#, not the compiled code. The vectors check the
transcription and EthLib against the compiled code on concrete answers. The one gated method on this
path is `Bytes.AreEqual32`, the root comparison
([Core/Extensions/Bytes](../../Core/Extensions/Bytes/README.md)).

## What is proved, of the transcription

`Model.lean` transcribes `SnapProviderHelper.BuildAndVerifyRoot` as `buildAndVerifyRoot`, with the
tree it builds left abstract (`SnapTree`: `FillBoundaryTree` with its `catch`, and
`BulkSetAndUpdateRootHash`). `Range.lean` proves:

- `wholeRange_iff`: with no proof, a nonempty range with no empty value is accepted (`OK`, nothing
  to the right) exactly when EthLib's `verifyRange keccak256` returns `.ok false`. Account values
  are account encodings, which are never empty.
- `ordered_iff`: the order check, `CompareTo` on the 32-byte paths, is EthLib's
  `strictlyIncreasing` on their nibble paths. `nibbles_lt_iff` and `path_lt_iff` carry the byte
  order to the nibble order.
- `ordered_rejects` and `startsBefore_rejects`: a range that fails the order or start check is
  rejected by EthLib too, with a proof or without.
- `storageOutOfBounds_iff`: `AddStorageRange`'s `OutOfBounds` check is EthLib's `tooManyRanges`
  condition, a proof with no slot list counting as one range.
- `storage_empty_reply` and `account_empty_reply`: no entry and no proof is EthLib's `noState`.

Axioms: `propext`, `Classical.choice`, `Quot.sound` (`#print axioms` at the end of `Range.lean`).

## Assumed contracts

`WholeRootMeets tree`: with no proof and no empty value, `BulkSetAndUpdateRootHash` yields the root
of the plain trie holding exactly the entries (`Trie.root keccak256 (wholeTrie entries)`), and fails
only where that root does. `specTree_meets` is its satisfiability witness, and the vectors check the
compiled `PatriciaSnapTree` against it on concrete ranges.

## Spec pin

EthLib `2310d949ab9dd76a0ae4c6500843a1a6d90c4624` (the Lake dependency in `lakefile.toml`):
`Execution/Trie/Range.lean`, `Execution/Network/SnapRange.lean`, and the proof module
`Execution/Proofs/Trie/HexPrefix.lean`. `verifyRange_whole_eq` restates EthLib's `verifyRange_eq`
with its proof, because `Execution/Proofs/Trie/Range.lean` imports `Execution/Proofs/Trie/Root.lean`,
which does not build on Lean 4.35 at this pin. EthLib's range check follows devp2p
[`caps/snap.md`](https://github.com/ethereum/devp2p/blob/277ceb399c15df86efb17d51eb58200c26879784/caps/snap.md),
sections AccountRange and StorageRanges.

## Vectors

`Vectors.cs` builds a state trie of 8 accounts and runs the compiled
`SnapProviderHelper.VerifyAccountRange` on 22 ranges cut from it: whole and partial ranges, with and
without boundary proofs, proofs of absence, and ranges with a path swapped, repeated, missing,
tampered, below the start, or checked against a wrong root or a proof missing its root node. Each
`#guard agrees` in `Vectors.lean` checks that EthLib's `verifyRange` accepts exactly the ranges the
compiled code returns `OK` for, and, for ranges with no proof, that `buildAndVerifyRoot` returns the
compiled code's result itself. Three negative controls change an expected result and must fail.
`dotnet run Vectors.cs` checks that `Vectors.lean` still matches the compiled code;
`dotnet run Vectors.cs -- --write` regenerates it. CI does not run it: `lake build` checks the
recorded vectors, so rerun the script after changing `SnapProviderHelper` or the trie code it uses.
A malformed hex string in a vector fails its check.

## Design differences from EthLib

- StorageRanges: `AddStorageRange` checks and commits each range on its own and returns the last
  range's result. EthLib checks every range and rejects the answer if any fails.
- `CreateProofDict` decodes every proof node, so a malformed node the walk never reaches rejects the
  range. EthLib ignores such nodes.
- Account bodies arrive in slim form and are converted to full form by the message decoder, outside
  this check. EthLib's `verifyAccountRange` rejects a body that is not the slim form of itself.

## LeanCIL blockers

`leancil blockers` (LeanCIL `244bba01`) admits nothing on the snap path besides
`ValueHash256.op_Equality`, `op_Inequality` and `Bytes.AreEqual32`. It rejects:

- `SnapProviderHelper`: calls through `ISnapTree<T>`, `ISnapTrieFactory`, `IByteArrayList`,
  `IReadOnlyList<T>` and `IDisposable` (interface dispatch); `Dictionary<ValueHash256, int>`,
  `Stack<int>` and `List<SnapProofNode>`; `Nullable<ValueHash256>` and `ValueTuple` returns;
  `ValueKeccak.Compute`; `Interlocked.Add` on the metrics; `BuildAndVerifyRoot<T>` and
  `FillBoundaryTree<T>` are not checked, since a closed generic entry needs primitive or
  same-assembly type arguments.
- `SnapProvider`: the above, plus `ILogger` interpolated handlers, `ConcurrentQueue` and
  `ConcurrentDictionary` in `ProgressTracker`, and its static constructor.
- `ValueHash256.CompareTo` and `op_LessThan`: `MemoryExtensions.SequenceCompareTo<byte>`, a
  framework call LeanCIL has no contract for.
- `NodeRlpReader`: a span field; its static helpers throw through `RlpReaderException` and build
  messages with `DefaultInterpolatedStringHandler`. `TreePath`: a `ValueHash256` field and
  `BytesComparer.Compare`.

## Todo

- Ranges with a boundary proof: a transcription of `FillBoundaryTree` against EthLib's
  `checkSubtree`.
- StorageRanges as a whole, against `verifyStorageRanges`.
- `ValueHash256.op_Equality` and `op_Inequality` as gates on top of `AreEqual32`.
