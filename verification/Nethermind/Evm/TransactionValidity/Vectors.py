# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
"""Generates Vectors.lean: `#guard`s that check EthLib's transaction rules against EELS and the tests.

Usage: python3 Vectors.py <TransactionTests dir> <transaction_tests dir> > Vectors.lean

- <TransactionTests dir> is `TransactionTests/` of ethereum/tests at
  c67e485ff8b5be9abc8ad15345ec21aa22e290d9.
- <transaction_tests dir> is `fixtures/transaction_tests/` of the execution-spec-tests release
  `tests-glamsterdam-devnet@v8.1.0`.

The interpreter must import `ethereum` from execution-specs at
16898000911c1e3caa57be08509536c10ae92d3e, which supplies every expected value: the decoding, the
signature checks before recovery, the intrinsic gas and the least gas limit. The script stops when
EELS disagrees with a fixture on the intrinsic gas of a transaction the fixture accepts.
"""

import dataclasses
import importlib
import json
import random
import sys
from pathlib import Path

from ethereum_rlp import rlp
from ethereum_types.bytes import Bytes, Bytes0, Bytes20, Bytes32
from ethereum_types.numeric import U8, U64, U256, Uint

SEED = 16
RANDOM_TRANSACTIONS = 300
NEGATIVE_CONTROLS = 2
# A larger transaction (the 10 MB and init-code-limit data tests) would swell the file; they are left out.
MAX_TX_BYTES = 4096

SECP256K1N = 0xFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141

# Fixture fork name -> (EELS module, EthLib fork).
FIXTURE_FORKS = {
    "Frontier": ("frontier", "frontier"),
    "Homestead": ("homestead", "homestead"),
    "EIP150": ("tangerine_whistle", "tangerineWhistle"),
    "EIP158": ("spurious_dragon", "spuriousDragon"),
    "Byzantium": ("byzantium", "byzantium"),
    "Constantinople": ("constantinople", "constantinople"),
    "ConstantinopleFix": ("constantinople", "petersburg"),
    "Istanbul": ("istanbul", "istanbul"),
    "Berlin": ("berlin", "berlin"),
    "London": ("london", "london"),
    "Paris": ("paris", "paris"),
    "Shanghai": ("shanghai", "shapella"),
    "Cancun": ("cancun", "dencun"),
    "Prague": ("prague", "pectra"),
    "Osaka": ("osaka", "fusaka"),
    "Amsterdam": ("amsterdam", "glamsterdam"),
}
# Forks the ethereum/tests fixtures predate: EELS alone gives their values.
EELS_ONLY = ["Osaka", "Amsterdam"]

_modules = {}


def fork_module(name):
    if name not in _modules:
        tx = importlib.import_module(f"ethereum.forks.{name}.transactions")
        _modules[name] = tx
    return _modules[name]


# Errors that mean the EELS API changed under the script, not that EELS rejects the transaction.
PROGRAMMING_ERRORS = (AttributeError, ImportError, NameError, TypeError)


def decode(module, data):
    """The transaction that EELS decodes from `data` at the fork, or None."""
    if len(data) == 0:
        return None
    try:
        if data[0] >= 0xC0:
            cls = getattr(module, "LegacyTransaction", None) or module.Transaction
            if data[0] > 0xFE:
                return None
            return rlp.decode_to(cls, Bytes(data))
        if hasattr(module, "decode_transaction"):
            return module.decode_transaction(Bytes(data))
        return None
    except PROGRAMMING_ERRORS:
        raise
    except Exception:
        return None


def decode_bounded(module, data):
    """`decode`, rejecting an integer field of 2^256 or more as EthLib's decoder does.

    EELS decodes `gas` and the fee fields as unbounded `Uint`s and rejects such a transaction later,
    in `check_transaction`; the fixtures reject it too, so both treatments reject the same bytes."""
    tx = decode(module, data)
    if tx is None:
        return None
    for field in dataclasses.fields(tx):
        value = getattr(tx, field.name)
        if isinstance(value, Uint) and int(value) >= 2**256:
            return None
    return tx


def exceeds_u256(data):
    """Whether EELS decodes `data` only with an integer field of 2^256 or more, at some fork."""
    for eels_name, _ in FIXTURE_FORKS.values():
        module = fork_module(eels_name)
        if decode(module, data) is not None and decode_bounded(module, data) is None:
            return True
    return False


def signature_ok(module, tx):
    """Whether EELS's checks of `r`, `s` and `v` pass, with the curve recovery itself stubbed out."""
    original = module.secp256k1_recover
    module.secp256k1_recover = lambda *args: bytes(64)
    try:
        if hasattr(module, "chain_id"):
            module.chain_id(tx)
        module.recover_sender(tx)
        return True
    except PROGRAMMING_ERRORS:
        raise
    except Exception:
        return False
    finally:
        module.secp256k1_recover = original


def real_sender(module, tx):
    try:
        if hasattr(module, "chain_id"):
            module.chain_id(tx)
        return bytes(module.recover_sender(tx))
    except PROGRAMMING_ERRORS:
        raise
    except Exception:
        return None


def intrinsic(module, name, tx, sender):
    """The intrinsic gas and the least gas limit that EELS gives `tx` from `sender`."""
    if name == "amsterdam":
        cost = module.calculate_intrinsic_cost(tx, sender)
        execution = int(cost.execution)
        return execution, max(execution, int(cost.calldata_floor))
    cost = module.calculate_intrinsic_cost(tx)
    if not hasattr(cost, "calldata_floor"):
        return int(cost), int(cost)
    regular = int(cost.regular)
    return regular, max(regular, int(cost.calldata_floor))


def outcome(eels_name, data, sender):
    module = fork_module(eels_name)
    tx = decode_bounded(module, data)
    if tx is None:
        return ("undecodable",)
    if not signature_ok(module, tx):
        return ("badSignature",)
    return ("gas",) + intrinsic(module, eels_name, tx, Bytes20(sender))


def lean_outcome(o):
    if o[0] == "gas":
        return f"(.gas {o[1]} {o[2]})"
    return f".{o[0]}"


def altered(o):
    if o[0] == "gas":
        return ("gas", o[1] + 1, o[2])
    return ("gas", 21000, 21000)


ZERO_SENDER = bytes(20)


def lean_sender(sender):
    return f'(toAddress "{sender.hex()}")' if sender != ZERO_SENDER else "zeroSender"


def guard(fork, sender, data, o, comment):
    return f'#guard outcome .{fork} {lean_sender(sender)} (hx "{data.hex()}") == {lean_outcome(o)} -- {comment}'


def grouped_guards(cases, comment):
    """One `#guard` per sender and bytes, over the forks of `cases`, a list of (fork, sender, data, outcome)."""
    groups = {}
    for fork, sender, data, o in cases:
        groups.setdefault((sender, data), []).append(f"(.{fork}, {lean_outcome(o)})")
    return [f'#guard agrees {lean_sender(sender)} (hx "{data.hex()}") [{", ".join(expected)}] -- {comment}'
            for (sender, data), expected in groups.items()]


def fixture_cases(path):
    for file in sorted(Path(path).rglob("*.json")):
        for name, case in json.load(open(file)).items():
            data = bytes.fromhex(case["txbytes"][2:])
            yield file, name, data, case["result"]


def main():
    tests_dir, eest_dir = sys.argv[1], sys.argv[2]
    rng = random.Random(SEED)
    lines = []
    controls = []
    skipped = []
    counts = {"tests": 0, "eest": 0, "random": 0, "boundary": 0}

    def check(fixture_fork, data, result, sender_hint, comment, key, kept=True):
        eels_name, ethlib = FIXTURE_FORKS[fixture_fork]
        sender = ZERO_SENDER
        if ethlib == "glamsterdam":
            module = fork_module(eels_name)
            tx = decode(module, data)
            recovered = real_sender(module, tx) if tx is not None else None
            sender = recovered or sender_hint or ZERO_SENDER
        o = outcome(eels_name, data, sender)
        if result is not None and "exception" not in result:
            # The fixture accepts the transaction: EELS must too, with the same intrinsic gas.
            if o[0] != "gas":
                sys.exit(f"EELS rejects {comment} at {fixture_fork}, which the fixture accepts")
            expected = int(result["intrinsicGas"], 16)
            if expected != o[1]:
                sys.exit(f"intrinsic gas of {comment} at {fixture_fork}: EELS {o[1]}, fixture {expected}")
        counts[key] += 1
        if kept and len(controls) < NEGATIVE_CONTROLS and o[0] == "gas" and rng.random() < 0.05:
            controls.append((ethlib, sender, data, o, comment))
        return ethlib, sender, data, o

    lines.append("")
    lines.append("-- ethereum/tests `TransactionTests` at c67e485 at Osaka and Amsterdam, with EELS alone, and at")
    lines.append("-- every fork of the fixture for the tests with an integer of 2^256 or more.")
    for file, name, data, result in fixture_cases(tests_dir):
        group = file.parent.name
        if len(data) > MAX_TX_BYTES:
            skipped.append(f"{group}/{name}")
            continue
        hint = None
        cases = []
        overflow = exceeds_u256(data)
        for fixture_fork, r in result.items():
            if fixture_fork not in FIXTURE_FORKS:
                continue
            if "sender" in r:
                hint = bytes.fromhex(r["sender"][2:])
            # EthLib's own tests run these results at Frontier to Prague; the check still runs here.
            case = check(fixture_fork, data, r, hint, f"{group}/{name}", "tests", kept=overflow)
            if overflow:
                cases.append(case)
        for fixture_fork in EELS_ONLY:
            cases.append(check(fixture_fork, data, None, hint, f"{group}/{name}", "tests"))
        lines.extend(grouped_guards(cases, f"{group}/{name}"))

    lines.append("")
    lines.append("-- execution-spec-tests `transaction_tests`, tests-glamsterdam-devnet@v8.1.0.")
    for file, name, data, result in fixture_cases(eest_dir):
        short = name.split("::")[-1]
        cases = [check(fixture_fork, data, r, None, short, "eest")
                 for fixture_fork, r in result.items() if fixture_fork in FIXTURE_FORKS]
        lines.extend(grouped_guards(cases, short))

    lines.append("")
    lines.append(f"-- Random transactions of every type (seed {SEED}), expected values from EELS.")
    for i in range(RANDOM_TRANSACTIONS):
        fixture_fork = rng.choice(["Berlin", "London", "Shanghai", "Cancun", "Prague", "Osaka", "Amsterdam",
                                   "Amsterdam", "Amsterdam", "Prague", "Osaka"])
        eels_name, ethlib = FIXTURE_FORKS[fixture_fork]
        data, sender = random_transaction(rng, fork_module(eels_name), sender_needed=(ethlib == "glamsterdam"))
        o = outcome(eels_name, data, sender)
        if o[0] != "gas":
            sys.exit(f"EELS rejects random transaction {i} at {fixture_fork}")
        counts["random"] += 1
        lines.append(guard(ethlib, sender, data, o, f"random {i} @ {fixture_fork}"))

    lines.append("")
    lines.append("-- The type byte of the envelope, and the rule `0 < s <= n / 2` at its bounds.")
    boundary_forks = ["Frontier", "Homestead", "Berlin", "London", "Cancun", "Prague", "Amsterdam"]
    for first in [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x7F, 0x80, 0xBF]:
        data = bytes([first]) + bytes.fromhex("c0")
        cases = []
        for fixture_fork in boundary_forks:
            eels_name, ethlib = FIXTURE_FORKS[fixture_fork]
            counts["boundary"] += 1
            cases.append((ethlib, ZERO_SENDER, data, outcome(eels_name, data, ZERO_SENDER)))
        lines.extend(grouped_guards(cases, f"type byte {first:#04x}"))
    for s in [0, 1, SECP256K1N // 2 - 1, SECP256K1N // 2, SECP256K1N // 2 + 1, SECP256K1N - 1, SECP256K1N,
              2**256 - 1]:
        cases = []
        for fixture_fork in boundary_forks:
            eels_name, ethlib = FIXTURE_FORKS[fixture_fork]
            data = legacy_bytes(fork_module(eels_name), s)
            counts["boundary"] += 1
            cases.append((ethlib, ZERO_SENDER, data, outcome(eels_name, data, ZERO_SENDER)))
        lines.extend(grouped_guards(cases, f"s = {s:#x}"))

    header = [
        "-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited",
        "-- SPDX-License-Identifier: LGPL-3.0-only",
        "",
        "-- Generated by Vectors.py; do not edit.",
        "-- cspell:ignore Shouldnt",
        "import EthLib.Execution.Transactions.Validity",
        "",
        "/-!",
        "# Transaction vectors",
        "",
        "EthLib's decoding, signature checks before recovery, intrinsic gas and least gas limit against",
        "EELS (execution-specs `16898000911c1e3caa57be08509536c10ae92d3e`) on:",
        "",
        "- the transaction tests of ethereum/tests at `c67e485`, at Osaka and Amsterdam, and at every",
        "  fork of the fixture for the tests with an integer of 2^256 or more, which EthLib rejects when",
        "  decoding and EELS later. EthLib's own tests run the other fixture results, Frontier to Prague,",
        "  at `c30c67f`. EELS must reproduce the fixture's intrinsic gas wherever the fixture accepts a",
        f"  transaction. The tests of more than {MAX_TX_BYTES} bytes are left out ({', '.join(skipped)});",
        f"- the transaction tests of `tests-glamsterdam-devnet@v8.1.0` ({counts['eest']} cases);",
        f"- {counts['random']} random transactions of every type (seed {SEED});",
        f"- the type byte of the envelope and `s` at the bounds of `0 < s <= n / 2` ({counts['boundary']} cases).",
        "",
        "The negative controls at the end check that a changed expected value fails.",
        "-/",
        "",
        "namespace TxValidityProof.Vectors",
        "open EthLib.Base EthLib.Execution.Transactions EthLib.Cryptography.Secp256k1",
        "",
        "/-- The bytes that a run of hex digits holds, or none for a malformed run. -/",
        "def hx (digits : String) : ByteArray := (hexBytes? digits.toList).getD .empty",
        "",
        "/-- The address that 40 hex digits hold. -/",
        "def toAddress (digits : String) : Address := Vector.ofFn fun i => (hx digits).data.getD i.val 0",
        "",
        "def zeroSender : Address := Vector.replicate 20 0",
        "",
        "/-- What a transaction gives at a fork, before its sender is recovered. -/",
        "inductive Outcome where",
        "  /-- The bytes decode to no transaction of the fork. -/",
        "  | undecodable",
        "  /-- `r`, `s` or the recovery id fails its rule. -/",
        "  | badSignature",
        "  /-- The intrinsic gas and the least gas limit. -/",
        "  | gas (intrinsic minimum : Nat)",
        "  deriving DecidableEq",
        "",
        "/-- Whether the recovery id of a transaction is valid at `fork`. -/",
        "def recoveryOk (fork : Fork) : Transaction → Bool",
        "  | .legacy tx => match legacyRecovery fork tx.v with | .ok _ => true | .error _ => false",
        "  | .accessList tx => match parityRecovery tx.yParity with | .ok _ => true | .error _ => false",
        "  | .feeMarket tx => match parityRecovery tx.yParity with | .ok _ => true | .error _ => false",
        "  | .blob tx => match parityRecovery tx.yParity with | .ok _ => true | .error _ => false",
        "  | .setCode tx => match parityRecovery tx.yParity with | .ok _ => true | .error _ => false",
        "",
        "/-- The checks of `recoverSender` before the curve recovery: `r`, `s` and the recovery id. -/",
        "def signatureOk (fork : Fork) (tx : Transaction) : Bool :=",
        "  0 < tx.r.toNat && tx.r.toNat < Fn.modulus && validS fork tx.s.toNat && recoveryOk fork tx",
        "",
        "/-- The outcome of `bytes` at `fork`, with `sender` as the sender. -/",
        "def outcome (fork : Fork) (sender : Address) (bytes : ByteArray) : Outcome :=",
        "  match decodeTransaction fork bytes with",
        "  | .error _ => .undecodable",
        "  | .ok tx =>",
        "    if signatureOk fork tx then .gas (intrinsicGas fork sender tx) (minimumGas fork sender tx)",
        "    else .badSignature",
        "",
        "/-- Each fork in `expected` gives its outcome to `bytes` from `sender`. -/",
        "def agrees (sender : Address) (bytes : ByteArray) (expected : List (Fork × Outcome)) : Bool :=",
        "  expected.all fun (fork, o) => decide (outcome fork sender bytes = o)",
    ]
    footer = ["", "-- Negative controls: one changed expected value makes the check fail."]
    for ethlib, sender, data, o, comment in controls:
        footer.append(f'#guard outcome .{ethlib} {lean_sender(sender)} (hx "{data.hex()}") != {lean_outcome(altered(o))} -- {comment}')
    footer += ["", "end TxValidityProof.Vectors"]
    print("\n".join(header + lines + footer))


def legacy_bytes(module, s):
    cls = getattr(module, "LegacyTransaction", None) or module.Transaction
    tx = cls(
        nonce=U256(0), gas_price=U256(1), gas=Uint(21000), to=Bytes20(b"\x11" * 20), value=U256(0),
        data=Bytes(b""), v=U256(27), r=U256(1), s=U256(s),
    )
    return rlp.encode(tx)


def random_data(rng):
    size = rng.choice([0, 0, 1, 31, 32, 33, rng.randrange(0, 700)])
    zero_share = rng.random()
    return bytes(0 if rng.random() < zero_share else rng.randrange(1, 256) for _ in range(size))


def random_access_list(rng, module):
    access = module.Access if hasattr(module, "Access") else None
    entries = []
    for _ in range(rng.choice([0, 0, 1, 2, 4])):
        account = Bytes20(rng.randbytes(20))
        slots = tuple(Bytes32(rng.randbytes(32)) for _ in range(rng.choice([0, 1, 2, 5])))
        entries.append(access(account=account, slots=slots))
    return tuple(entries)


def random_transaction(rng, module, sender_needed):
    sender = rng.randbytes(20) if sender_needed else ZERO_SENDER
    types = ["legacy"]
    if hasattr(module, "AccessListTransaction"):
        types.append("accessList")
    if hasattr(module, "FeeMarketTransaction"):
        types.append("feeMarket")
    if hasattr(module, "BlobTransaction"):
        types.append("blob")
    if hasattr(module, "SetCodeTransaction"):
        types += ["setCode", "setCode"]
    kind = rng.choice(types)
    roll = rng.random()
    to_kind = "create" if roll < 0.2 and kind in ("legacy", "accessList", "feeMarket") else (
        "self" if roll < 0.45 and sender_needed else "other")
    to = Bytes0(b"") if to_kind == "create" else Bytes20(sender if to_kind == "self" else rng.randbytes(20))
    value = U256(0) if rng.random() < 0.5 else U256(rng.randrange(1, 2**64))
    data = Bytes(random_data(rng))
    gas = Uint(rng.randrange(21000, 2**24))
    common = dict(nonce=U256(rng.randrange(0, 2**20)), gas=gas, to=to, value=value, data=data,
                  r=U256(1), s=U256(1))
    if kind == "legacy":
        cls = getattr(module, "LegacyTransaction", None) or module.Transaction
        return rlp.encode(cls(gas_price=U256(7), v=U256(27), **common)), sender
    chain = U64(1)
    access_list = random_access_list(rng, module)
    if kind == "accessList":
        tx = module.AccessListTransaction(chain_id=chain, gas_price=U256(7), access_list=access_list,
                                          y_parity=U256(0), **common)
        return b"\x01" + rlp.encode(tx), sender
    fees = dict(max_priority_fee_per_gas=U256(1), max_fee_per_gas=U256(9))
    if kind == "feeMarket":
        tx = module.FeeMarketTransaction(chain_id=chain, access_list=access_list, y_parity=U256(0), **fees,
                                         **common)
        return b"\x02" + rlp.encode(tx), sender
    if isinstance(to, Bytes0):
        to = Bytes20(rng.randbytes(20))
    common["to"] = to
    if kind == "blob":
        hashes = tuple(Bytes32(b"\x01" + rng.randbytes(31)) for _ in range(rng.randrange(1, 7)))
        tx = module.BlobTransaction(chain_id=chain, access_list=access_list, max_fee_per_blob_gas=U256(1),
                                    blob_versioned_hashes=hashes, y_parity=U256(0), **fees, **common)
        return b"\x03" + rlp.encode(tx), sender
    authorization = importlib.import_module(module.__name__.rsplit(".", 1)[0] + ".fork_types").Authorization
    auths = tuple(
        authorization(chain_id=U256(rng.choice([0, 1])), address=Bytes20(rng.randbytes(20)),
                      nonce=U64(rng.randrange(0, 100)), y_parity=U8(0), r=U256(1), s=U256(1))
        for _ in range(rng.randrange(1, 4)))
    common["nonce"] = U64(int(common["nonce"]))
    tx = module.SetCodeTransaction(chain_id=chain, access_list=access_list, authorizations=auths,
                                   y_parity=U256(0), **fees, **common)
    return b"\x04" + rlp.encode(tx), sender


if __name__ == "__main__":
    main()
