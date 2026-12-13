# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""Generates Vectors.txt and Vectors.lean: EELS's ECRECOVER on the execution-specs cases and on edge
inputs.

Usage: python3 Vectors.py <execution-specs checkout> [--nethermind]

EELS must be importable with its dependencies (ethereum_types, spec256k1, pycryptodome). Vectors.txt
holds every vector, for `dotnet run Vectors.cs` to check against the compiled precompile; --nethermind
runs it after generating. Vectors.lean checks a subset with EthLib and the transcription, since
the Lean interpreter recovers keys slowly.
"""

import ast
import random
import subprocess
import sys
from pathlib import Path
from types import SimpleNamespace

EELS_COMMIT = "16898000911c1e3caa57be08509536c10ae92d3e"
SEED = 11
CASES_FILE = "tests/frontier/precompiles/test_ecrecover.py"
# secp256k1's group order n and field prime p.
N = 0xFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141
P = 0xFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEFFFFFC2F
# The vectors with an address that Vectors.lean checks too, beside every one with an empty output.
LEAN_VALID = ["valid_signature_1", "valid_signature_3", "z_eq_N", "s_eq_N_minus_one", "msg_hash_zero",
              "signed", "signed_other_v", "short_127", "long_129", "s_low_byte_zero_cut", "r_1", "s_high"]

checkout = Path(sys.argv[1])
sys.path.insert(0, str(checkout / "src"))
from ethereum_types.bytes import Bytes  # noqa: E402
from ethereum_types.numeric import Uint  # noqa: E402
from ethereum.forks.osaka.vm.precompiled_contracts.ecrecover import ecrecover  # noqa: E402
from ethereum.crypto.hash import keccak256  # noqa: E402
from spec256k1 import PrivateKey  # noqa: E402


def eels(data: bytes) -> bytes:
    """The output of EELS's ECRECOVER on `data`, with the gas it charges."""
    evm = SimpleNamespace(message=SimpleNamespace(data=Bytes(data)), gas_left=Uint(3000), output=b"")
    ecrecover(evm)
    assert evm.gas_left == Uint(0)
    return bytes(evm.output)


def word(n: int) -> bytes:
    return n.to_bytes(32, "big")


def call(msg: bytes, v: int, r: int, s: int) -> bytes:
    return msg + word(v) + word(r) + word(s)


def literal(node: ast.expr) -> bytes:
    """A `bytes.fromhex("...")` or `b"..."` argument of a case."""
    if isinstance(node, ast.Constant) and isinstance(node.value, bytes):
        return node.value
    if isinstance(node, ast.Call) and getattr(node.func, "attr", None) == "fromhex":
        return bytes.fromhex(node.args[0].value)
    raise ValueError(ast.dump(node))


def execution_specs_cases() -> list[tuple[str, bytes]]:
    """The `pytest.param` cases of the execution-specs ECRECOVER test, read without running it."""
    tree = ast.parse((checkout / CASES_FILE).read_text())
    cases = []
    for node in ast.walk(tree):
        if isinstance(node, ast.Call) and getattr(node.func, "attr", None) == "param":
            parts = [literal(arg) for arg in node.args]
            name = next(k.value.value for k in node.keywords if k.arg == "id")
            msg, v, r, s, output = parts
            data = msg + v + r + s
            assert eels(data) == output, name
            cases.append((name, data))
    return cases


def signed(key: int, msg: bytes) -> tuple[int, int, int]:
    """`v`, `r` and `s` of a signature of the hash `msg` with the private key `key`, checked to
    recover the key's address."""
    private = PrivateKey(key.to_bytes(32, "big"))
    signature = private.sign_recoverable(msg)
    v, r, s = 27 + signature[64], int.from_bytes(signature[:32], "big"), int.from_bytes(signature[32:64], "big")
    address = keccak256(private.public_key.format(False)[1:])[12:]
    assert eels(call(msg, v, r, s)) == bytes(12) + address
    return v, r, s


def edge_cases() -> list[tuple[str, bytes]]:
    rng = random.Random(SEED)
    msg = bytes(range(1, 33))
    key = 0x2E1A5D3B6C7F08192A3B4C5D6E7F8091A2B3C4D5E6F708192A3B4C5D6E7F8091
    v, r, s = signed(key, msg)
    good = call(msg, v, r, s)
    cases = [("signed", good), ("signed_other_v", call(msg, 55 - v, r, s))]
    # Input shorter than 128 bytes is zero-padded on the right; longer input is cut at 128 bytes.
    cases += [(f"short_{n}", good[:n]) for n in (0, 1, 31, 32, 33, 63, 64, 95, 96, 127)]
    cases += [(f"long_{n}", good + bytes(rng.randrange(256) for _ in range(n - 128)))
              for n in (129, 160, 256)]
    # A signature whose s ends in zero bytes still recovers once the input is cut there.
    nonce = 0
    while True:
        tail_msg = keccak256(nonce.to_bytes(8, "big"))
        tv, tr, ts = signed(key, tail_msg)
        if ts % 256 == 0:
            break
        nonce += 1
    tail = call(tail_msg, tv, tr, ts)
    cases += [("s_low_byte_zero_cut", tail[:127]), ("s_low_byte_zero", tail)]
    # v: only 27 and 28, with the top 31 bytes zero.
    for name, bad_v in [("v_0", 0), ("v_1", 1), ("v_26", 26), ("v_29", 29), ("v_255", 255),
                        ("v_27_plus_256", 27 + 256), ("v_28_plus_2_248", 28 + 2**248),
                        ("v_27_plus_2_255", 27 + 2**255), ("v_max", 2**256 - 1)]:
        cases.append((name, call(msg, bad_v, r, s)))
    # r and s: only [1, n).
    for name, rr, ss in [("r_0", 0, s), ("r_n", N, s), ("r_n_plus_1", N + 1, s), ("r_p", P, s),
                         ("r_max", 2**256 - 1, s), ("s_0", r, 0), ("s_n", r, N),
                         ("s_n_plus_1", r, N + 1), ("s_max", r, 2**256 - 1),
                         ("r_1", 1, s), ("s_1", r, 1), ("r_n_minus_1", N - 1, s),
                         ("s_n_minus_1", r, N - 1), ("s_high", r, N - s)]:
        cases.append((name, call(msg, v, rr, ss)))
    cases.append(("all_zero", bytes(128)))
    # Random keys and messages.
    for i in range(16):
        rmsg = bytes(rng.randrange(256) for _ in range(32))
        rv, rr, rs = signed(rng.randrange(1, N), rmsg)
        cases.append((f"random_{i}", call(rmsg, rv, rr, rs)))
    # Random r and s in range, most of which recover some key, and random bytes.
    for i in range(8):
        cases.append((f"random_rs_{i}", call(bytes(rng.randrange(256) for _ in range(32)),
                                             27 + rng.randrange(2), rng.randrange(1, N),
                                             rng.randrange(1, N))))
    cases += [(f"random_bytes_{i}", bytes(rng.randrange(256) for _ in range(128))) for i in range(4)]
    return cases


def main() -> None:
    here = Path(__file__).resolve().parent
    cases = execution_specs_cases()
    vectors = [(name, data, eels(data)) for name, data in cases + edge_cases()]
    names = [name for name, _, _ in vectors]
    assert len(set(names)) == len(names), "repeated vector names"

    with open(here / "Vectors.txt", "w") as out:
        for name, data, output in vectors:
            out.write(f"{name} {data.hex() or '-'} {output.hex() or '-'}\n")

    valid = [v for v in vectors if v[2]]
    lean = [v for v in vectors if not v[2] or v[0] in LEAN_VALID]
    assert len(lean) - sum(1 for v in vectors if not v[2]) == len(LEAN_VALID)
    empty = sum(1 for v in vectors if not v[2])
    with open(here / "Vectors.lean", "w") as out:
        out.write(LEAN_HEADER.format(commit=EELS_COMMIT, total=len(vectors), cases=len(cases),
                                     empty=empty, valid=len(valid), lean=len(lean),
                                     leanValid=len(lean) - empty, seed=SEED))
        for name, data, output in lean:
            out.write(f'#guard agrees "{data.hex()}" "{output.hex()}" -- {name}\n')
        first_valid = next(v for v in lean if v[2])
        changed = bytearray(first_valid[2])
        changed[-1] ^= 1
        out.write(LEAN_FOOTER.format(data=first_valid[1].hex(), output=first_valid[2].hex(),
                                     changed=changed.hex()))
    print(f"{len(vectors)} vectors, {len(lean)} in Lean")

    if "--nethermind" in sys.argv:
        sys.exit(subprocess.run(["dotnet", "run", "Vectors.cs"], cwd=here).returncode)


LEAN_HEADER = """-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

-- Generated by Vectors.py; do not edit.
import Nethermind.Evm.Precompiles.ECRecover.Model

/-!
# ECRECOVER vectors

EthLib's `compute` and the transcription of `ECRecoverPrecompile`, with EthLib's secp256k1
recovery and Keccak-256 as the natives, against EELS's osaka `ecrecover` (execution-specs
`{commit}`).

`Vectors.txt` has all {total}: the {cases} execution-specs cases, and edge inputs on input length,
`v`, `r` and `s` (seed {seed}, signed with spec256k1). {empty} of them give the empty output and
{valid} an address. Here are the {lean} that Lean interprets in reasonable time: every empty
output and {leanValid} addresses.

The negative controls at the end check that a changed expected value fails.
-/

namespace ECRecoverProof.Vectors
open EthLib.Base EthLib.Cryptography EthLib.Execution.Evm.Precompiles.Ecrecover

/-- The bytes of a hex string, or none if it is not one. -/
def bytes (hex : String) : ByteArray := (hexBytes? hex.toList).getD ByteArray.empty

/-- EthLib's ECRECOVER and the transcription both give `output` on `data`. -/
def agrees (data output : String) : Bool :=
  (compute (bytes data)).data == (bytes output).data &&
    (run specRecover Hash.Keccak.keccak256 (bytes data)).data == (bytes output).data

"""

LEAN_FOOTER = """
-- Negative controls: a changed expected output, or a changed input, makes the check fail.
#guard !agrees "{data}" "{changed}"
#guard !agrees "{data}" ""
#guard !agrees "" "{output}"

end ECRecoverProof.Vectors
"""

if __name__ == "__main__":
    main()
