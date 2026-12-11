"""Emit `#guard` vectors that run EthLib's EIP-8037 gas meter against execution-specs.

Each vector is a random program of meter operations over a stack of frames. The script runs it
on the `GasMeter` functions of execution-specs (`ethereum.forks.amsterdam.vm.gas`, with
`incorporate_child` from `vm/__init__.py`), and prints a `#guard` that runs the same program on
EthLib's `StateGasMeter` and expects the same meters, or out of gas at the same step.

Usage: python3 StateGasVectors.py <execution-specs src dir> > StateGasVectors.lean
"""
import random
import sys
from types import SimpleNamespace

sys.path.insert(0, sys.argv[1])
from ethereum_types.numeric import Uint  # noqa: E402
from ethereum.forks.amsterdam.vm import gas as G  # noqa: E402
from ethereum.forks.amsterdam.vm import incorporate_child  # noqa: E402
from ethereum.forks.amsterdam.vm.exceptions import OutOfGasError  # noqa: E402
from ethereum.forks.amsterdam.fork_types import ExecutionGas, StateGas  # noqa: E402

SEED = 8037
CASES = 400


def meter(gas, reservoir):
    return G.GasMeter(gas_left=ExecutionGas(Uint(gas)), state_gas_left=StateGas(Uint(reservoir)),
                      state_gas_baseline=StateGas(Uint(reservoir)))


def frame(m, grant):
    return SimpleNamespace(gas_meter=m, error=None, logs=(), accounts_to_delete=set(),
                           accessed_addresses=set(), accessed_storage_keys=set(), grant=grant)


def snapshot(f):
    m = f.gas_meter
    return (int(m.gas_left), int(m.state_gas_left), int(m.state_gas_baseline),
            int(m.state_gas_spilled), int(m.state_gas_committed_spill), f.grant)


def lean_meter(s):
    return "⟨%d, %d, %d, %d, %d, %d⟩" % s


def run_case(rng):
    """One random program. Returns (start, ops, outcome) with outcome a snapshot or 'oog'."""
    gas, reservoir = rng.choice([0, 1, 5, 100, 1000, 50000]), rng.choice([0, 1, 7, 64, 900, 40000])
    stack = [frame(meter(gas, reservoir), reservoir)]
    start = snapshot(stack[0])
    ops = []
    committed_top = False
    for _ in range(rng.randint(1, 14)):
        top = stack[-1]
        m = top.gas_meter
        choice = rng.random()
        try:
            if choice < 0.22:
                # Mostly affordable, sometimes just past the reservoir and gas left together.
                amount = rng.randint(1, (int(m.state_gas_left) + int(m.gas_left)) * 21 // 20 + 1)
                ops.append(".state %d" % amount)
                G.charge_state_gas_from_meter(m, StateGas(Uint(amount)))
            elif choice < 0.34:
                amount = rng.randint(0, int(m.gas_left) * 21 // 20 + 1)
                ops.append(".exec %d" % amount)
                G.charge_gas_from_meter(m, ExecutionGas(Uint(amount)))
            elif choice < 0.48:
                amount = rng.choice([1, 3, 64, 500, 2000, 30000])
                ops.append(".refill %d" % amount)
                G.credit_state_gas_refund(m, StateGas(Uint(amount)))
            elif (choice < 0.52 and len(stack) == 1 and not committed_top
                  and m.state_gas_left <= m.state_gas_baseline):
                # Only the top frame commits, once, for the delegations before its code.
                ops.append(".commit")
                G.commit_state_gas(m)
                committed_top = True
            elif choice < 0.70 and len(stack) < 5:
                give = rng.randint(0, int(m.gas_left))
                ops.append(".enter %d" % give)
                G.charge_gas_from_meter(m, ExecutionGas(Uint(give)))
                child_reservoir = G.drain_state_gas_reservoir(m)
                stack.append(frame(meter(give, int(child_reservoir)), int(child_reservoir)))
            elif choice < 0.74 and len(stack) < 5:
                give = rng.randint(0, int(m.gas_left))
                ops.append(".cancel %d" % give)
                G.charge_gas_from_meter(m, ExecutionGas(Uint(give)))
                child_reservoir = G.drain_state_gas_reservoir(m)
                G.restore_child_gas(m, ExecutionGas(Uint(give)), child_reservoir)
            elif len(stack) > 1:
                child = stack.pop()
                parent = stack[-1]
                cm = child.gas_meter
                kind = rng.choice(["ok", "revert", "halt"])
                ops.append(".exit .%s" % kind)
                if kind == "revert":
                    G.restore_state_gas(cm)
                    child.error = True
                elif kind == "halt":
                    G.restore_state_gas(cm)
                    G.forfeit_remaining_gas(cm)
                    child.error = True
                incorporate_child(parent, child)
            else:
                ops.append(".repay")
                G.repay_state_gas_spill(m)
        except OutOfGasError:
            return start, ops, "oog", None
    used = G.tx_state_gas_used(stack[0].gas_meter, StateGas(Uint(stack[0].grant)))
    return start, ops, [snapshot(f) for f in stack], int(used)


def expected_of(outcome, used):
    if outcome == "oog":
        return "none"
    return "(some ([" + ", ".join(lean_meter(s) for s in outcome) + "], %d))" % used


def main():
    rng = random.Random(SEED)
    out = sys.stdout
    out.write("import Nethermind.Evm.GasPolicy.StateGasVectorRunner\n\n")
    out.write("/-! Generated by `StateGasVectors.py`; do not edit. -/\n\n")
    out.write("namespace GasPolicyProof.Vectors\nopen EthLib.Execution.Evm\n\n")
    control = None
    for _ in range(CASES):
        start, ops, outcome, used = run_case(rng)
        program = "[" + ", ".join(ops) + "]"
        if control is None and outcome != "oog":
            control = (start, program, outcome, used)
        out.write("#guard agrees (runVector %s %s) %s\n" % (lean_meter(start), program,
                                                            expected_of(outcome, used)))
    # Negative controls: the first vector that does not run out of gas, with one expected value off
    # by one, must not agree.
    start, program, outcome, used = control
    first = (outcome[0][0] + 1,) + outcome[0][1:]
    out.write("\n/-! Negative controls: the first passing vector with one expected value off by one. -/\n")
    for expected in [expected_of(outcome, used + 1), expected_of([first] + outcome[1:], used)]:
        out.write("#guard !agrees (runVector %s %s) %s\n" % (lean_meter(start), program, expected))
    out.write("\nend GasPolicyProof.Vectors\n")


main()
