# Trie nibble paths

Proofs about the word-at-a-time nibble helpers of `Nethermind.Trie.Nibbles` against EthLib's
hex-prefix module (`EthLib.Execution.Trie.HexPrefix`).

## What is proved

| Gate | Method | Theorem |
| --- | --- | --- |
| `NibblesSpread-scalar` | `Nibbles::Spread(uint)` | `NibblesProof.Spread.correctness` |
| `NibblesFold-scalar` | `Nibbles::Fold(ulong)` | `NibblesProof.Fold.correctness` |

From any well-formed memory, each method returns, without fault and without changing memory,
`spread` or `fold` of its argument (`Model.lean`, the IL's shifts and masks). `Spec.lean` proves:

- `spread_nibbles`: the eight bytes of `spread v` are EthLib's `bytesToNibbleList` of the four
  little-endian bytes of `v`, one nibble per byte, high nibble first.
- `fold_spread`: `fold (spread v) = v`.
- `spread_fold`: `spread (fold p) = p` when every byte of `p` is a nibble, so on eight nibble
  bytes `fold` gives the four bytes they pack to.

`Vectors.lean` checks these on fixed words, with negative controls. Axioms: `propext`,
`Classical.choice`, `Quot.sound`.

## Not covered

- The zkEVM build (`Nibbles.zkevm.cs`): its `Spread(ulong, ulong, ulong, ulong)` takes the masks
  as arguments and has its own pack path; the gates cover the `Nibbles.std.cs` build only.
- The callers `ExpandNibbles`/`PackNibbles` (`ExpandLong`, `PackLong`, `ExpandPair`, `PackPair` and
  the Vector128/256 paths), which read and write through `ref byte`.
- `HexPrefix.ByteLength(byte[])` and `Nibbles.ToByte(Nibble, Nibble)`: both extract with
  `Nethermind.Trie.HexPrefix` assumed initialized, but no gate here yet takes an array reference or
  a struct by value, the arguments they need.
- `HexPrefix.CopyToSpan`: taken up on #16867.
- `HexPrefix.ReadHeader`/`FromBytes`, `CompactToHexEncode` and `CommonPrefixLength`, which LeanCIL
  does not extract yet.
