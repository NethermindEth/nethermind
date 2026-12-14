# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""Generates Vectors.lean: EELS's memory, call and create gas on random and edge inputs.

Usage: python3 Vectors.py <execution-specs src directory> [--nethermind]

EELS must be importable with its dependencies (ethereum_types). The same vectors go to Vectors.txt,
in the C#'s terms, for `dotnet run Vectors.cs` to check against the compiled code; --nethermind runs
it after generating.
"""

import random
import subprocess
import sys
from pathlib import Path

EELS_COMMIT = "16898000911c1e3caa57be08509536c10ae92d3e"
SEED = 17
WORD = 2**256
ULONG = 2**64
# `EvmPooledMemory.MaxMemorySize`, `int.MaxValue - 32 + 1`.
MAX_MEMORY = 2**31 - 32

sys.path.insert(0, sys.argv[1])
from ethereum_types.numeric import U256, Uint  # noqa: E402
from ethereum.forks.frontier.vm import gas as frontier_gas  # noqa: E402
from ethereum.forks.osaka.vm import gas as osaka_gas  # noqa: E402


class Memory:
    """A memory of `size` bytes, which is all `calculate_gas_extend_memory` reads of it."""

    def __init__(self, size: int):
        self.size = size

    def __len__(self) -> int:
        return self.size


def extend(size: int, start: int, length: int) -> tuple[int, int]:
    extended = osaka_gas.calculate_gas_extend_memory(Memory(size), [(U256(start), U256(length))])
    return int(extended.cost), int(extended.expand_by)


# Frontier prices a call by the callee's existence; the vectors take a callee that exists, so its
# extra price is the call and the value transfer.
frontier_gas.account_exists = lambda state, address: True


def frontier_call(gas: int, value: int) -> tuple[int, int, int]:
    """The extra price, cost and callee gas of a Frontier call: the request is passed on whole."""
    call = frontier_gas.calculate_message_call_gas(None, Uint(gas), None, U256(value))
    return int(call.cost) - gas, int(call.cost), int(call.sub_call)


def osaka_call(gas: int, gas_left: int, memory_cost: int, extra: int, value: int) -> tuple[int, int]:
    call = osaka_gas.calculate_message_call_gas(U256(value), Uint(gas), Uint(gas_left), Uint(memory_cost),
                                                Uint(extra))
    return int(call.cost), int(call.sub_call)


rnd = random.Random(SEED)

memory_cases = []
for _ in range(150):
    size = 32 * rnd.choice([0, 1, rnd.randrange(0, 64), rnd.randrange(0, 2**15), rnd.randrange(0, 2**21),
                            MAX_MEMORY // 32, MAX_MEMORY // 32 - 1])
    start = rnd.choice([0, 1, 31, 32, size, size - 1 if size else 0, rnd.randrange(0, 2**16),
                        rnd.randrange(0, MAX_MEMORY), rnd.randrange(0, ULONG), rnd.randrange(0, WORD), WORD - 1])
    length = rnd.choice([0, 1, 31, 32, 33, rnd.randrange(0, 2**12), rnd.randrange(0, MAX_MEMORY),
                         MAX_MEMORY, MAX_MEMORY + 1, rnd.randrange(0, ULONG), rnd.randrange(0, WORD), WORD - 1])
    memory_cases.append((size, start, length))
# A range that ends at `MaxMemorySize` and one byte past it; a start just past a `ulong`.
memory_cases += [(0, 0, MAX_MEMORY), (0, 0, MAX_MEMORY + 1), (0, MAX_MEMORY - 1, 1), (0, MAX_MEMORY, 1),
                 (MAX_MEMORY, MAX_MEMORY - 32, 32), (MAX_MEMORY, MAX_MEMORY - 31, 32), (64, ULONG, 1),
                 (64, ULONG - 1, 1), (0, ULONG, 0), (96, 95, 1), (96, 96, 1)]

call_cases = []
for _ in range(120):
    rule = rnd.random() < 0.75
    value = rnd.choice([0, 0, 1, rnd.randrange(0, WORD)])
    gas = rnd.choice([0, 1, rnd.randrange(0, 10**6), rnd.randrange(0, 10**9), rnd.randrange(0, ULONG),
                      ULONG - 1, ULONG, rnd.randrange(ULONG, WORD), WORD - 1])
    memory_cost = rnd.choice([0, 3, rnd.randrange(0, 10**5)])
    if rule:
        extra = rnd.choice([100, 2600, 2600 + 9000, 2600 + 9000 + 25000, rnd.randrange(0, 10**5)])
    else:
        extra, _, _ = frontier_call(0, value)
    left = rnd.choice([0, 1, 63, 64, 65, rnd.randrange(0, 10**7), rnd.randrange(0, ULONG - 2**20), ULONG - 1 - 2**20])
    gas_left = extra + memory_cost + left
    if rnd.random() < 0.5:
        # A request that is the cap exactly, or one more.
        gas = left - left // 64 + rnd.choice([0, 1])
    call_cases.append((rule, gas_left, memory_cost, extra, gas, value))
call_cases += [(False, 40 + 100, 0, 40, ULONG, 0), (False, 40 + ULONG - 1, 0, 40, ULONG - 1, 0),
               (False, 40 + 99, 0, 40, 100, 0), (True, 2600 + ULONG - 1, 0, 2600, WORD - 1, 0)]

create_cases = [(rnd.random() < 0.75, rnd.choice([0, 1, 63, 64, 65, rnd.randrange(0, 10**8), rnd.randrange(0, ULONG),
                                                    ULONG - 1])) for _ in range(40)]
create_cases += [(True, ULONG - 1), (False, ULONG - 1), (True, 0), (False, 0)]

memory_rows = []
for size, start, length in memory_cases:
    cost, expand = extend(size, start, length)
    # `CalculateMemoryCost` reports out of gas for a range that ends past `MaxMemorySize`.
    flagged = length != 0 and start + length > MAX_MEMORY
    memory_rows.append((size, start, length, cost, expand, flagged))

call_rows = []
for rule, gas_left, memory_cost, extra, gas, value in call_cases:
    if rule:
        cost, sub_call = osaka_call(gas, gas_left, memory_cost, extra, value)
    else:
        extra_now, cost, sub_call = frontier_call(gas, value)
        assert extra_now == extra
    call_rows.append((rule, gas_left, memory_cost, extra, gas, value, cost, sub_call))

create_rows = []
for rule, gas_left in create_cases:
    grant = int(osaka_gas.max_message_call_gas(Uint(gas_left))) if rule else gas_left
    create_rows.append((rule, gas_left, grant))

here = Path(__file__).resolve().parent
lines = []
for size, start, length, cost, expand, flagged in memory_rows:
    lines.append(f"memory {size} {start} {length} " + ("1" if flagged else f"0:{cost}:{size + expand}"))
for rule, gas_left, memory_cost, extra, gas, value, cost, sub_call in call_rows:
    pays = cost + memory_cost <= gas_left
    outcome = f"1:{cost - extra}:{gas_left - memory_cost - cost}" if pays else "0"
    lines.append(f"call {int(rule)} {gas_left - memory_cost - extra} {gas} {outcome}")
for rule, gas_left, grant in create_rows:
    lines.append(f"create {int(rule)} {gas_left} {grant}:{gas_left - grant}")
(here / "Vectors.txt").write_text("\n".join(lines) + "\n")

if "--nethermind" in sys.argv:
    subprocess.run(["dotnet", "run", "Vectors.cs"], cwd=here, check=True)


def b(x: bool) -> str:
    return "true" if x else "false"


def fork(rule: bool) -> str:
    return ".fusaka" if rule else ".frontier"


flagged_count = sum(1 for row in memory_rows if row[5])
out = [
    "-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited",
    "-- SPDX-License-Identifier: LGPL-3.0-only",
    "",
    "-- Generated by Vectors.py; do not edit.",
    "import Nethermind.Evm.Gas.Memory",
    "import Nethermind.Evm.Gas.CallGas",
    "",
    "/-!",
    "# Memory, call and create gas vectors",
    "",
    "EthLib's memory, call and create gas and the transcriptions of the C# against EELS",
    f"(execution-specs `{EELS_COMMIT}`) on random and edge inputs (seed {SEED}). EthLib's own",
    "tests check a handful of values worked by hand, all of them small.",
    "",
    f"- {len(memory_rows)} memory growths, from empty memories to `MaxMemorySize` (2^31 - 32 bytes) and",
    "  ranges whose start and length reach 2^256 - 1. The",
    f"  {flagged_count} that end past `MaxMemorySize` are out of gas in the C#; EthLib prices them at",
    "  `pastMaxMemoryPrice` (2^43) gas or more;",
    f"- {len(call_rows)} CALL reservations at Frontier and at Osaka, with requests up to 2^256 - 1, at",
    "  the cap of all but one 64th and one past it;",
    f"- {len(create_rows)} CREATE reservations at both forks.",
    "",
    "The negative controls at the end check that a changed expected value fails.",
    "-/",
    "",
    "namespace EvmGasProof.Vectors",
    "open EthLib.Base EthLib.Execution.Evm EvmGasProof",
    "",
    "/-- EthLib's growth of a memory of `size` bytes for the range is `cost` and `expandBy`, and",
    "    `CalculateMemoryCost` is out of gas for it, at a price of `pastMaxMemoryPrice` or more, or",
    "    charges `cost` and grows `Size` by `expandBy`. -/",
    "def memoryAgrees (size start length cost expandBy : Nat) (flagged : Bool) : Bool :=",
    "  let range := (BitVec.ofNat 256 start, BitVec.ofNat 256 length)",
    "  let charged := Memory.calculateMemoryCost (BitVec.ofNat 64 size) range.1 range.2",
    "  extendMemory size [range] == ⟨cost, expandBy⟩ &&",
    "    charged.2.1 == flagged &&",
    "    if flagged then decide (pastMaxMemoryPrice ≤ memoryGasCost (start + length))",
    "    else charged.1.toNat == cost && charged.2.2.toNat == size + expandBy",
    "",
    "/-- EthLib's CALL gas is `cost` and `subCall`, and the C#'s reservation, with `Value` what is",
    "    left after memory and the extra price, succeeds exactly when the frame can pay `cost`, passing",
    "    on `cost` less the extra price and leaving `gasLeft` less memory and `cost` in `Value`. -/",
    "def callAgrees (fork : Fork) (gasLeft memoryCost extraGas gas value cost subCall : Nat) : Bool :=",
    "  let policy : Policy := ⟨BitVec.ofNat 64 (gasLeft - memoryCost - extraGas), 0, 0, 0, 0, 0, 0⟩",
    "  let reserved := CallGas.tryReserveCallGas (decide (fork ≥ .tangerineWhistle)) policy",
    "    (BitVec.ofNat 256 gas)",
    "  messageCallGas fork (BitVec.ofNat 256 value) gas gasLeft memoryCost extraGas == ⟨cost, subCall⟩ &&",
    "    reserved.2.1 == decide (cost + memoryCost ≤ gasLeft) &&",
    "    if reserved.2.1 then reserved.1.toNat + extraGas == cost &&",
    "      reserved.2.2.value.toNat == gasLeft - memoryCost - cost",
    "    else true",
    "",
    "/-- EthLib's CREATE gas is `grant`, and `TryReserveChildGasCore` passes it on and keeps the rest. -/",
    "def createAgrees (fork : Fork) (gasLeft grant : Nat) : Bool :=",
    "  let reserved := tryReserveChildGasCore (decide (fork ≥ .tangerineWhistle))",
    "    ⟨BitVec.ofNat 64 gasLeft, 0, 0, 0, 0, 0, 0⟩",
    "  createMessageGas fork gasLeft == grant && reserved.1.toNat == grant && reserved.2.1 &&",
    "    reserved.2.2.value.toNat == gasLeft - grant",
    "",
]
out += [f"#guard memoryAgrees {s} {st} {ln} {c} {e} {b(f)}" for s, st, ln, c, e, f in memory_rows]
out.append("")
out += [f"#guard callAgrees {fork(r)} {gl} {mc} {ex} {g} {v} {c} {sc}" for r, gl, mc, ex, g, v, c, sc in call_rows]
out.append("")
out += [f"#guard createAgrees {fork(r)} {gl} {gr}" for r, gl, gr in create_rows]
s, st, ln, c, e, f = next(row for row in memory_rows if not row[5] and row[3] > 0)
r, gl, mc, ex, g, v, c2, sc = call_rows[0]
rr, cgl, cgr = create_rows[0]
out += [
    "",
    "-- Negative controls: one changed expected value makes the check fail.",
    f"#guard !memoryAgrees {s} {st} {ln} {c + 1} {e} {b(f)}",
    f"#guard !memoryAgrees {s} {st} {ln} {c} {e} {b(not f)}",
    f"#guard !callAgrees {fork(r)} {gl} {mc} {ex} {g} {v} {c2 + 1} {sc}",
    f"#guard !createAgrees {fork(rr)} {cgl} {cgr + 1}",
    "",
    "end EvmGasProof.Vectors",
    "",
]
Path(__file__).with_name("Vectors.lean").write_text("\n".join(out))
