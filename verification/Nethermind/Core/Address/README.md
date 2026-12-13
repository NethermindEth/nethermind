# Address order

Proofs about `Nethermind.Core.Address.CompareTo(Address)`, the order a received block access list's
accounts must ascend in, against EthLib's `addressKey` (`Execution/Blocks/BlockAccessList`, from the
pinned EthLib dependency).

## Status

Paused: nothing here is built or gated yet. `Compare.lean` (the EthLib-side order) and
`Gates/CompareTo.lean` (the draft gate proof of `AddressProof.CompareTo.correctness`) are kept as
drafts. The gate is not listed in `gates.json` because LeanCIL's `cil_contract_steps` walk does not
yet step `Unsafe.Add` on a read-only reference, and leaves a branch target as an unsplit `if`.

`CompareTo` reads each address as two 8-byte words and one 4-byte word, each loaded unaligned and
byte-reversed to big-endian, and compares them in turn. For two live, non-null addresses whose
objects hold the bytes `a` and `b`, the draft states it returns `addressCompare a b` (`Compare.lean`) and writes
nothing. `addressCompare_eq` relates that to the spec: the result is -1, 0 or 1 as `addressKey a` is
below, equal to or above `addressKey b`, and `addressCompare_eq_one_iff` states the case
`BlockAccessList.check` rejects. `reverse_ofBE` in the gate is the step from the CIL loads to EthLib:
`ReverseEndianness` of a little-endian load is the bytes read big-endian.

An address is described in memory as its object, the `ValueAddress` its `_bytes` field holds and
the 20 bytes there. The draft assumes `Address`'s static constructor has run.

## Not covered

`CompareTo(null)`, which returns 1 before reading anything, is not stated. The other comparisons on
`Address` (`Equals`, the operators and `AddressAsKey`) are not gated.
