# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
"""Generates BalVectors.lean: `#guard`s that check EthLib's block access list against EELS.

Usage: python3 BalVectors.py <EthLib dir> > BalVectors.lean

<EthLib dir> is ethereum/EthLib at c30c67f837a0c6f3d042b68d432ff3afec8b9efd, whose
`tests/execution/blocks/block_access_lists.json` holds the block access list and gas limit of every
Engine API payload of the EIP-7928 tests of `tests@v21.0.3`. The interpreter must import
`ethereum` from ethereum/execution-specs at 16898000911c1e3caa57be08509536c10ae92d3e (the
`forks/amsterdam` branch) and `ethereum_rlp` 0.1.6.

The expected result of each input comes from EELS and from the rules of EIP-7928, not from EthLib:

- EELS's `rlp.decode_to(BlockAccessList, ...)` decides whether the bytes decode; a decoded list must
  also re-encode to the same bytes;
- the order and uniqueness rules are transcribed from the EIP and collected as a set of the rules
  that the list breaks, so the order in which EthLib checks them does not matter;
- EELS's `validate_block_access_list_gas_limit` decides the size rule;
- EELS's `hash_block_access_list` gives the hash of a list that passes;
- the index rule of the EIP (0 to `n + 1` in a block of `n` transactions) is checked on the
  largest index of real lists.
"""

import json
import random
import sys
from pathlib import Path

from ethereum.forks.amsterdam.block_access_lists import (
    BlockAccessList,
    BlockAccessListGasLimitExceededError,
    hash_block_access_list,
    validate_block_access_list_gas_limit,
)
from ethereum_rlp import rlp
from ethereum_rlp.exceptions import DecodingError
from ethereum_types.numeric import Uint

SEED = 7928
VALID_CASES = 150
MUTATIONS = 300
ITEM_COST = 2000

# The codes of EthLib's `BlockAccessList.Error`, one per rule of the EIP.
ACCOUNTS, SLOTS, EMPTY_SLOT, SLOT_INDICES, READS, READ_AND_WRITTEN = 401, 402, 403, 404, 405, 406
BALANCE_INDICES, NONCE_INDICES, CODE_INDICES, TOO_MANY_ITEMS = 407, 408, 409, 410


def ascending(values):
    return all(a < b for a, b in zip(values, values[1:]))


def broken_rules(bal, gas_limit):
    """The rules of EIP-7928 that `bal` breaks, as EthLib's error codes."""
    broken = set()
    if not ascending([bytes(a.address) for a in bal]):
        broken.add(ACCOUNTS)
    for a in bal:
        slots = [s.slot for s in a.storage_changes]
        if not ascending(slots):
            broken.add(SLOTS)
        for s in a.storage_changes:
            if not s.changes:
                broken.add(EMPTY_SLOT)
            if not ascending([c.block_access_index for c in s.changes]):
                broken.add(SLOT_INDICES)
        if not ascending(list(a.storage_reads)):
            broken.add(READS)
        if set(a.storage_reads) & set(slots):
            broken.add(READ_AND_WRITTEN)
        for code, changes in ((BALANCE_INDICES, a.balance_changes), (NONCE_INDICES, a.nonce_changes),
                              (CODE_INDICES, a.code_changes)):
            if not ascending([c.block_access_index for c in changes]):
                broken.add(code)
    try:
        validate_block_access_list_gas_limit(bal, Uint(gas_limit))
    except BlockAccessListGasLimitExceededError:
        broken.add(TOO_MANY_ITEMS)
    return broken


def eels_decode(data):
    """The list that `data` holds, or None when EELS rejects it or it is not canonical."""
    try:
        bal = rlp.decode_to(BlockAccessList, data)
    except (DecodingError, IndexError, ValueError, TypeError):
        return None
    return bal if rlp.encode(bal) == data else None


def max_index(bal):
    """The largest block access index of `bal`, or 0 if it has no change."""
    indices = [0]
    for a in bal:
        for s in a.storage_changes:
            indices += [int(c.block_access_index) for c in s.changes]
        for changes in (a.balance_changes, a.nonce_changes, a.code_changes):
            indices += [int(c.block_access_index) for c in changes]
    return max(indices)


def item_count(bal):
    return sum(1 + len(a.storage_changes) + len(a.storage_reads) for a in bal)


def expected(data, gas_limit):
    bal = eels_decode(data)
    if bal is None:
        return "undecodable", None
    broken = broken_rules(bal, gas_limit)
    if broken:
        return "rejected", sorted(broken)
    return "accepted", bytes(hash_block_access_list(bal)).hex()


def replace(obj, **fields):
    values = {f: getattr(obj, f) for f in obj.__dataclass_fields__}
    values.update(fields)
    return type(obj)(**values)


def mutate_structure(rng, bal):
    """A copy of `bal` that breaks, or may break, one rule of the EIP; None if it has no target."""
    bal = list(bal)
    kind = rng.randrange(9)
    if kind == 0 and len(bal) >= 2:
        i = rng.randrange(len(bal) - 1)
        bal[i], bal[i + 1] = bal[i + 1], bal[i]
        return bal
    if kind == 1 and bal:
        i = rng.randrange(len(bal))
        bal.insert(i, bal[i])
        return bal
    accounts = [i for i, a in enumerate(bal) if a.storage_changes or a.storage_reads or a.balance_changes
                or a.nonce_changes or a.code_changes]
    if not accounts:
        return None
    i = rng.choice(accounts)
    a = bal[i]
    if kind == 2 and len(a.storage_changes) >= 2:
        s = list(a.storage_changes)
        j = rng.randrange(len(s) - 1)
        s[j], s[j + 1] = s[j + 1], s[j]
        bal[i] = replace(a, storage_changes=tuple(s))
    elif kind == 3 and a.storage_changes:
        s = list(a.storage_changes)
        j = rng.randrange(len(s))
        s[j] = replace(s[j], changes=())
        bal[i] = replace(a, storage_changes=tuple(s))
    elif kind == 4 and a.storage_changes:
        s = list(a.storage_changes)
        j = rng.randrange(len(s))
        s[j] = replace(s[j], changes=s[j].changes + s[j].changes[-1:])
        bal[i] = replace(a, storage_changes=tuple(s))
    elif kind == 5 and a.storage_reads:
        r = list(a.storage_reads)
        j = rng.randrange(len(r))
        r.insert(j, r[j])
        bal[i] = replace(a, storage_reads=tuple(r))
    elif kind == 6 and a.storage_changes:
        slot = rng.choice(a.storage_changes).slot
        bal[i] = replace(a, storage_reads=tuple(sorted(a.storage_reads + (slot,))))
    elif kind == 7:
        field = rng.choice(["balance_changes", "nonce_changes", "code_changes"])
        changes = getattr(a, field)
        if not changes:
            return None
        bal[i] = replace(a, **{field: changes + changes[-1:]})
    elif kind == 8:
        for field in ("balance_changes", "nonce_changes", "code_changes"):
            changes = getattr(a, field)
            if len(changes) >= 2:
                c = list(changes)
                c[0], c[1] = c[1], c[0]
                bal[i] = replace(a, **{field: tuple(c)})
                break
        else:
            return None
    else:
        return None
    return bal


def mutate_bytes(rng, data):
    """`data` with one byte-level change: truncated, extended, or one byte changed."""
    kind = rng.randrange(3)
    if kind == 0:
        return data[:rng.randrange(len(data))]
    if kind == 1:
        return data + bytes([rng.randrange(256)])
    i = rng.randrange(len(data))
    return data[:i] + bytes([rng.randrange(256)]) + data[i + 1:]


def scalar_paths(raw):
    """The paths of the scalars of a raw list: storage keys, reads, indices and values."""
    paths = []
    for i, account in enumerate(raw):
        for j, slot in enumerate(account[1]):
            paths.append((i, 1, j, 0))
            for k in range(len(slot[1])):
                paths += [(i, 1, j, 1, k, 0), (i, 1, j, 1, k, 1)]
        paths += [(i, 2, j) for j in range(len(account[2]))]
        for field in (3, 4):
            for j in range(len(account[field])):
                paths += [(i, field, j, 0), (i, field, j, 1)]
        paths += [(i, 5, j, 0) for j in range(len(account[5]))]
    return paths


def mutate_raw(rng, data):
    """`data` with one field out of form: a scalar with a leading zero byte, an address of 19 or 21
    bytes, or an account with a field too many or too few; None if it has no target."""
    raw = rlp.decode(data)
    if not raw:
        return None
    kind = rng.randrange(4)
    account = rng.randrange(len(raw))
    if kind == 0:
        paths = scalar_paths(raw)
        if not paths:
            return None
        *parents, last = rng.choice(paths)
        node = raw
        for p in parents:
            node = node[p]
        node[last] = b"\x00" + node[last]
    elif kind == 1:
        raw[account][0] = raw[account][0][:19] if rng.random() < 0.5 else raw[account][0] + b"\x00"
    elif kind == 2:
        raw[account].append([])
    else:
        raw[account].pop()
    return rlp.encode(raw)


def lean_case(name, data, gas_limit, outcome, detail):
    data = data.hex()
    if outcome == "undecodable":
        return f'#guard undecodable "{data}" -- {name}'
    if outcome == "rejected":
        codes = ", ".join(str(c) for c in detail)
        return f'#guard rejects "{data}" {gas_limit} [{codes}] -- {name}'
    return f'#guard accepts "{data}" {gas_limit} "{detail}" -- {name}'


def main():
    cases = json.loads((Path(sys.argv[1]) / "tests/execution/blocks/block_access_lists.json").read_text())
    rng = random.Random(SEED)

    # Every valid payload passes; check that before trusting the oracle on the rest.
    for c in cases:
        data = bytes.fromhex(c["bal"])
        if c["error"] is None:
            outcome, detail = expected(data, c["gasLimit"])
            if (outcome, detail) != ("accepted", c["hash"]):
                sys.exit(f"EELS does not accept the valid payload {c['test']} #{c['payload']}")

    valid = [c for c in cases if c["error"] is None]
    invalid = [c for c in cases if c["error"] is not None]
    chosen = sorted(rng.sample(range(len(valid)), VALID_CASES))
    largest = max(range(len(valid)), key=lambda i: len(valid[i]["bal"]))
    if largest not in chosen:
        chosen.append(largest)

    lines = []

    def add(name, data, gas_limit):
        outcome, detail = expected(data, gas_limit)
        lines.append(lean_case(name, data, gas_limit, outcome, detail))
        return outcome

    seen = set()
    for i in chosen:
        c = valid[i]
        seen.add(c["bal"])
        add(f"valid: {c['test'].split('::')[-1]} #{c['payload']}", bytes.fromhex(c["bal"]), c["gasLimit"])
    for c in invalid:
        add(f"{c['error']}: {c['test'].split('::')[-1]} #{c['payload']}", bytes.fromhex(c["bal"]), c["gasLimit"])

    # The size rule at its boundary: exactly `items * 2000` passes and one less fails.
    for i in chosen[:10]:
        c = valid[i]
        data = bytes.fromhex(c["bal"])
        items = item_count(eels_decode(data))
        add(f"size boundary, {items} items", data, items * ITEM_COST)
        if items > 0:
            add(f"size boundary, {items} items, 1 gas short", data, items * ITEM_COST - 1)

    # The index rule of EIP-7928 on real lists: the largest index `m` is within a block of `m - 1`
    # transactions and, when `m >= 2`, out of range for a block of `m - 2`.
    for i in chosen[:20]:
        data = bytes.fromhex(valid[i]["bal"])
        m = max_index(eels_decode(data))
        lines.append(f'#guard withinBounds "{data.hex()}" {max(m - 1, 0)} -- largest index {m}')
        if m >= 2:
            lines.append(f'#guard outOfBounds "{data.hex()}" {m - 2} -- largest index {m}')

    # Negative controls: one changed expected value makes each predicate false.
    c = next(valid[i] for i in chosen if max_index(eels_decode(bytes.fromhex(valid[i]["bal"]))) >= 2)
    data = bytes.fromhex(c["bal"])
    items = item_count(eels_decode(data))
    wrong_hash = ("0" if c["hash"][0] != "0" else "1") + c["hash"][1:]
    lines.append(f'#guard !accepts "{data.hex()}" {c["gasLimit"]} "{wrong_hash}" -- negative control: changed hash')
    lines.append(f'#guard !accepts "{data.hex()}" {items * ITEM_COST - 1} "{c["hash"]}" -- negative control: 1 gas short')
    lines.append(f'#guard !undecodable "{data.hex()}" -- negative control: valid bytes')
    lines.append(f'#guard !rejects "{data.hex()}" {items * ITEM_COST - 1} [{ACCOUNTS}] -- negative control: wrong rule')
    m = max_index(eels_decode(data))
    lines.append(f'#guard !withinBounds "{data.hex()}" {m - 2} -- negative control: one transaction short')

    made = 0
    while made < MUTATIONS:
        c = valid[rng.choice(chosen)]
        bal = eels_decode(bytes.fromhex(c["bal"]))
        roll = rng.random()
        if roll < 0.5:
            mutated = mutate_structure(rng, bal)
            if mutated is None:
                continue
            data = rlp.encode(mutated)
            name = "structure mutation"
        elif roll < 0.75:
            data = mutate_raw(rng, bytes.fromhex(c["bal"]))
            if data is None:
                continue
            name = "form mutation"
        else:
            data = mutate_bytes(rng, bytes.fromhex(c["bal"]))
            name = "byte mutation"
        if data.hex() in seen:
            continue
        seen.add(data.hex())
        add(name, data, c["gasLimit"])
        made += 1

    print(HEADER.strip())
    print()
    print("\n".join(lines))
    print()
    print("end BalProof.Vectors")


HEADER = """
-- Generated by BalVectors.py; do not edit.
import EthLib.Execution.Blocks.BlockAccessList
import Specs.Eip7928.IndexBounds

/-!
# Block access list vectors

EthLib's decoding, checks and hash of a block access list against EELS (execution-specs at
`16898000911c1e3caa57be08509536c10ae92d3e`, `ethereum_rlp` 0.1.6) and the rules of EIP-7928, on the
Engine API payloads of the EIP-7928 tests of `tests@v21.0.3` (from EthLib's
`tests/execution/blocks/block_access_lists.json`), on the size rule at its boundary, and on random
mutations of valid lists (seed 7928). `Specs.Eip7928.IndexBounds` against the largest index of
real lists. The negative controls check that one changed expected value makes a predicate false.
-/

namespace BalProof.Vectors

open EthLib.Execution.Blocks
open EthLib.Serialization.Rlp

/-- The value of a lowercase hex digit. -/
def hexDigit (c : Char) : UInt8 :=
  if c.isDigit then (c.toNat - '0'.toNat).toUInt8 else (c.toNat - 'a'.toNat + 10).toUInt8

/-- The bytes that a string of lowercase hex digits spells, two digits per byte. -/
def hexBytes (s : String) : ByteArray := Id.run do
  let digits := s.toList.toArray
  let mut out := ByteArray.empty
  for i in [0:digits.size / 2] do
    out := out.push (hexDigit digits[2 * i]! * 16 + hexDigit digits[2 * i + 1]!)
  return out

/-- The list that `input` decodes to. -/
def decodeBal (input : String) : Except RlpError BlockAccessList := Codec.decode (hexBytes input)

/-- `input` does not decode as a block access list. -/
def undecodable (input : String) : Bool :=
  match decodeBal input with
  | .ok _ => false
  | .error _ => true

/-- `input` decodes to a list that encodes back to `input`, passes the checks at `gasLimit`, and
hashes to `hash`. -/
def accepts (input : String) (gasLimit : Nat) (hash : String) : Bool :=
  match decodeBal input with
  | .error _ => false
  | .ok bal =>
    (match Codec.encode bal with
      | .ok bytes => bytes.data == (hexBytes input).data
      | .error _ => false) &&
    (match BlockAccessList.check bal gasLimit with
      | .ok () => true
      | .error _ => false) &&
    (match BlockAccessList.hash bal with
      | .ok h => h.toList == (hexBytes hash).data.toList
      | .error _ => false)

/-- `input` decodes, and the checks at `gasLimit` reject it for one of the rules `codes`. -/
def rejects (input : String) (gasLimit : Nat) (codes : List UInt32) : Bool :=
  match decodeBal input with
  | .error _ => false
  | .ok bal =>
    match BlockAccessList.check bal gasLimit with
    | .ok () => false
    | .error e => codes.contains e.code

/-- `input` decodes, and each of its indices is within a block of `txCount` transactions. -/
def withinBounds (input : String) (txCount : Nat) : Bool :=
  match decodeBal input with
  | .ok bal => Eip7928.indicesWithin bal txCount
  | .error _ => false

/-- `input` decodes, and one of its indices is out of range for a block of `txCount` transactions. -/
def outOfBounds (input : String) (txCount : Nat) : Bool :=
  match decodeBal input with
  | .ok bal => !Eip7928.indicesWithin bal txCount
  | .error _ => false
"""


if __name__ == "__main__":
    main()
