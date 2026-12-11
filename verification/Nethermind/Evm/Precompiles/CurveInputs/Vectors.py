# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""Generates Vectors.lean and Vectors.txt: EELS's BN254 add, mul and pairing check, point evaluation
and P256VERIFY on edge and random inputs.

Usage: python3 Vectors.py <execution-specs directory>

EELS must be importable with its dependencies (ethereum_types, py_ecc). Vectors.txt holds the same
vectors in the C#'s terms, for `dotnet run Vectors.cs` to check against the compiled code. A line is
`<precompile> <fork> <input hex or -> <gas> <output hex, - for empty, or fail>`.
"""

import glob
import hashlib
import importlib
import json
import random
import sys
import types
from pathlib import Path

EELS_COMMIT = "16898000911c1e3caa57be08509536c10ae92d3e"
SEED = 197
RANDOM_BN254_CASES = 60
ROOT = sys.argv[1]
HERE = Path(__file__).parent
sys.path.insert(0, ROOT + "/src")
# EELS imports secp256k1 bindings that none of these precompiles uses.
sys.modules.setdefault("spec256k1", types.ModuleType("spec256k1"))
from ethereum_types.numeric import Uint  # noqa: E402
from py_ecc.optimized_bn128 import optimized_curve as bn  # noqa: E402
from py_ecc import bn128 as bnplain  # noqa: E402

P = bn.field_modulus
R = bn.curve_order
SECP256R1N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551
SECP256R1P = 0xFFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF
BLS_MODULUS = 52435875175126190479447740508185965837690552500527637822603658699938581184513


class Message:
    def __init__(self, data):
        self.data = data


class FakeEvm:
    def __init__(self, data):
        self.message = Message(data)
        self.gas_left = Uint(10**12)
        self.output = b""


def run(fork, module, func, data):
    """Gas used and output of EELS's precompile at `fork`; a failure consumes all gas."""
    m = importlib.import_module(f"ethereum.forks.{fork}.vm.precompiled_contracts.{module}")
    evm = FakeEvm(data)
    before = int(evm.gas_left)
    try:
        getattr(m, func)(evm)
    except Exception as e:  # noqa: BLE001 - every precompile failure is an exception in EELS
        return before - int(evm.gas_left), "fail", type(e).__name__
    return before - int(evm.gas_left), (bytes(evm.output).hex() or "-"), None


def be(n, k=32):
    return (n % 2**(8 * k)).to_bytes(k, "big")


def g1_bytes(pt):
    if pt is None:
        return bytes(64)
    x, y = pt
    return be(int(x)) + be(int(y))


def g2_bytes(pt):
    if pt is None:
        return bytes(128)
    x, y = pt
    return be(x.coeffs[1].n if hasattr(x.coeffs[1], "n") else int(x.coeffs[1])) + be(int(x.coeffs[0])) + \
        be(int(y.coeffs[1])) + be(int(y.coeffs[0]))


def rand_g1(rng):
    return bnplain.multiply(bnplain.G1, rng.randrange(1, R))


def rand_g2(rng):
    return bnplain.multiply(bnplain.G2, rng.randrange(1, R))


def off_curve_g1(rng):
    while True:
        x, y = rng.randrange(P), rng.randrange(P)
        if (y * y - x * x * x - 3) % P != 0:
            return be(x) + be(y)


def twist_not_subgroup(rng):
    """A point on the twist outside G2: random x until x^3 + b2 has a square root y in Fp2."""
    from py_ecc.fields import bn128_FQ2 as FQ2
    b2 = bnplain.b2
    while True:
        x = FQ2([rng.randrange(P), rng.randrange(P)])
        rhs = x ** 3 + b2
        y = fp2_sqrt(rhs)
        if y is None:
            continue
        pt = (x, y)
        if bnplain.is_on_curve(pt, b2) and bnplain.multiply(pt, R) is not None:
            return pt


def fp2_sqrt(a):
    from py_ecc.fields import bn128_FQ2 as FQ2
    """A square root in Fp2, or None: Algorithm 9 of eprint 2012/685, for p = 3 mod 4."""
    a1 = a ** ((P - 3) // 4)
    alpha = a1 * a1 * a
    x0 = a1 * a
    if alpha == FQ2([P - 1, 0]):
        return FQ2([0, 1]) * x0
    b = (FQ2([1, 0]) + alpha) ** ((P - 1) // 2)
    y = b * x0
    return y if y * y == a else None


def bn_cases(rng, count):
    out = []
    g = rand_g1(rng)
    h = rand_g1(rng)
    fixed_add = [
        b"", bytes(128), bytes(200), g1_bytes(g) + g1_bytes(h), g1_bytes(g) + g1_bytes(bnplain.neg(g)),
        g1_bytes(g) + bytes(64), (g1_bytes(g) + g1_bytes(h))[:100], g1_bytes(g) + g1_bytes(h) + b"\x01" * 9,
        be(P) + be(0) + bytes(64), be(0) + be(P) + bytes(64), be(1) + be(2) + bytes(64), be(1) + be(2),
        be(P + 1) + be(2) + bytes(64), be(1) + be(P + 2) + bytes(64), be(2**256 - 1) * 2 + bytes(64),
        off_curve_g1(rng) + bytes(64), bytes(64) + off_curve_g1(rng), bytes(64) + be(P) + be(0),
        be(0) + be(1) + bytes(64), be(1) + be(0) + bytes(64), bytes(127) + b"\x01",
    ]
    for d in fixed_add:
        out.append(("add", d))
    fixed_mul = [
        b"", bytes(96), g1_bytes(g) + be(0), g1_bytes(g) + be(1), g1_bytes(g) + be(R), g1_bytes(g) + be(R + 1),
        g1_bytes(g) + be(2**256 - 1), bytes(64) + be(5), be(P) + be(0) + be(1), off_curve_g1(rng) + be(3),
        off_curve_g1(rng) + be(0), g1_bytes(g)[:40], g1_bytes(g) + be(7)[:10], g1_bytes(g) + be(7) + b"\xff" * 5,
        be(1) + be(2) + be(R - 1), be(1) + be(P + 2) + be(1),
    ]
    for d in fixed_mul:
        out.append(("mul", d))
    q = rand_g2(rng)
    bad = twist_not_subgroup(rng)
    gq = g1_bytes(g) + g2_bytes(q)
    pair_cases = [
        b"", bytes(192), bytes(191), bytes(193), gq, gq + g1_bytes(bnplain.neg(g)) + g2_bytes(q), gq[:191],
        bytes(64) + g2_bytes(bad), g1_bytes(g) + g2_bytes(bad), bytes(64) + be(P) + bytes(96),
        g1_bytes(g) + bytes(128), off_curve_g1(rng) + bytes(128), bytes(64) + be(1) * 4,
        be(P) + be(0) + bytes(128), g1_bytes(g) + bytes(32) + be(P) + bytes(64),
        bytes(64) + g2_bytes(q), gq + bytes(192), bytes(384), gq + gq[:100],
    ]
    for d in pair_cases:
        out.append(("pairing", d))
    for _ in range(count):
        kind = rng.choice(["add", "mul", "pairing"])
        if kind == "add":
            pts = [rng.choice([g1_bytes(rand_g1(rng)), bytes(64), off_curve_g1(rng), be(rng.randrange(P, 2**256)) + be(rng.randrange(P))])
                   for _ in range(2)]
            d = pts[0] + pts[1]
            d = d[:rng.randint(0, 128)] if rng.random() < 0.3 else d + bytes(rng.randrange(256) for _ in range(rng.randint(0, 20)))
        elif kind == "mul":
            d = rng.choice([g1_bytes(rand_g1(rng)), bytes(64), off_curve_g1(rng)]) + be(rng.choice([0, 1, R, R - 1, rng.randrange(2**256)]))
            d = d[:rng.randint(0, 96)] if rng.random() < 0.3 else d
        else:
            n = rng.randint(1, 2)
            d = b""
            for _ in range(n):
                d += rng.choice([g1_bytes(rand_g1(rng)), bytes(64), off_curve_g1(rng)]) + \
                    rng.choice([g2_bytes(rand_g2(rng)), bytes(128), g2_bytes(bad)])
            if rng.random() < 0.2:
                d = d[:-rng.randint(1, 50)]
        out.append((kind, d))
    return out


def kzg_cases(rng):
    from hashlib import sha256
    vectors = json.load(open(ROOT + "/tests/cancun/eip4844_blobs/point_evaluation_vectors/go_kzg_4844_verify_kzg_proof.json"))
    out = []
    for v in vectors[:40]:
        i = v["input"]
        try:
            c = bytes.fromhex(i["commitment"][2:])
            z = bytes.fromhex(i["z"][2:])
            y = bytes.fromhex(i["y"][2:])
            p = bytes.fromhex(i["proof"][2:])
        except ValueError:
            continue
        if len(c) != 48 or len(p) != 48 or len(z) != 32 or len(y) != 32:
            continue
        vh = b"\x01" + sha256(c).digest()[1:]
        out.append(vh + z + y + c + p)
    base = out[0]
    vh, z, y, c, p = base[:32], base[32:64], base[64:96], base[96:144], base[144:]
    out += [
        b"\x02" + vh[1:] + z + y + c + p, vh[:31] + bytes([vh[31] ^ 1]) + z + y + c + p,
        vh + be(BLS_MODULUS) + y + c + p, vh + z + be(BLS_MODULUS) + c + p,
        vh + be(BLS_MODULUS - 1) + y + c + p, vh + z + be(2**256 - 1) + c + p, base[:191], base + b"\x00", b"", bytes(192),
    ]
    return [("kzg", d) for d in out]


def p256_cases(rng):
    out = []
    for f in sorted(glob.glob(ROOT + "/tests/osaka/eip7951_p256verify_precompiles/vectors/*.json")):
        for v in json.load(open(f))[:10]:
            out.append(bytes.fromhex(v["Input"]))
    base = out[0]
    h, r, s, x, y = base[:32], base[32:64], base[64:96], base[96:128], base[128:]
    gx = 0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296
    gy = 0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5
    out += [
        h + be(0) + s + x + y, h + r + be(0) + x + y, h + be(SECP256R1N) + s + x + y, h + r + be(SECP256R1N) + x + y,
        h + be(SECP256R1N + int.from_bytes(r, "big")) + s + x + y, h + r + s + be(SECP256R1P) + y,
        h + r + s + x + be(SECP256R1P), h + r + s + be(0) + be(0), h + r + s + x + be((int.from_bytes(y, "big") + 1) % SECP256R1P),
        h + r + s + be(int.from_bytes(x, "big") + SECP256R1P) + y, h + r + s + x + be(SECP256R1P - int.from_bytes(y, "big")),
        h + r + s + be(gx) + be(gy), base[:159], base + b"\x00", b"", bytes(160), h + be(SECP256R1N - 1) + be(SECP256R1N - 1) + x + y,
        h + be(1) + be(1) + x + y,
    ]
    return [("p256", d) for d in out]



FUNCS = {"add": ("alt_bn128", "alt_bn128_add"), "mul": ("alt_bn128", "alt_bn128_mul"),
         "pairing": ("alt_bn128", "alt_bn128_pairing_check"), "kzg": ("point_evaluation", "point_evaluation"),
         "p256": ("p256verify", "p256verify")}

LEAN_HEADER = """-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

-- Generated by Vectors.py; do not edit.
import Nethermind.Evm.Precompiles.CurveInputs.Checks

/-!
# BN254, point evaluation and P256VERIFY vectors

The transcriptions against EELS (execution-specs `{commit}`) on edge and random inputs (seed {seed}):
{counts}.

The negative controls at the end check that a changed expected value fails.
-/

namespace CurveInputsProof.Vectors
"""


def lean_outcome(outcome):
    return "fail" if outcome == "fail" else "0x" + ("" if outcome == "-" else outcome)


def kzg_flags(data):
    if len(data) != 192:
        return "false false false"
    hashed = b"\x01" + hashlib.sha256(data[96:144]).digest()[1:]
    flags = (hashed == data[:32], int.from_bytes(data[32:64], "big") < BLS_MODULUS,
             int.from_bytes(data[64:96], "big") < BLS_MODULUS)
    return " ".join("true" if f else "false" for f in flags)


def guard(name, fork, data, gas, outcome):
    eip1108 = "true" if fork == "osaka" else "false"
    hexed = '"' + data.hex() + '"'
    expected = '"' + lean_outcome(outcome) + '"'
    if name == "add":
        return f"#guard addAgrees {eip1108} {hexed} {gas} {expected}"
    if name == "mul":
        return f"#guard mulAgrees {eip1108} {hexed} {gas} {expected}"
    if name == "pairing":
        return f"#guard pairingAgrees {eip1108} {hexed} {gas} {expected}"
    if name == "kzg":
        # A call a managed check rejects never reaches blst, so its verdict is set to accept: the failure
        # must then come from `run`'s own checks.
        flags = kzg_flags(data)
        accepted = "true" if outcome != "fail" or flags != "true true true" else "false"
        return f"#guard pointEvaluationAgrees {hexed} {gas} {expected} {flags} {accepted}"
    return f"#guard p256Agrees {hexed} {gas} {expected}"


def main():
    rng = random.Random(SEED)
    cases = bn_cases(rng, RANDOM_BN254_CASES) + kzg_cases(rng) + p256_cases(rng)
    lines, guards, counts = [], [], {}
    for name, data in cases:
        forks = ["byzantium", "osaka"] if name in ("add", "mul", "pairing") else ["osaka"]
        for fork in forks:
            module, func = FUNCS[name]
            gas, outcome, _ = run(fork, module, func, data)
            lines.append(f"{name} {fork} {data.hex() or '-'} {gas} {outcome}")
            guards.append(guard(name, fork, data, gas, outcome))
            counts[name] = counts.get(name, 0) + 1
    described = ", ".join(f"{counts[k]} {label}" for k, label in [
        ("add", "ECADD"), ("mul", "ECMUL"), ("pairing", "pairing checks"), ("kzg", "point evaluations"),
        ("p256", "P256VERIFY calls")])
    # Each control changes one expected value of a vector above.
    controls = [
        next(g for g in guards if g.startswith("#guard addAgrees") and not g.endswith('"fail"')).replace(
            "#guard ", "#guard !").rsplit(" ", 1)[0] + ' "fail"',
        next(g for g in guards if g.startswith("#guard mulAgrees true") and '"fail"' not in g).replace(
            "#guard ", "#guard !").replace(" 6000 ", " 6001 "),
        next(g for g in guards if g.startswith("#guard pairingAgrees true") and '"fail"' not in g).replace(
            "#guard ", "#guard !").replace("#guard !pairingAgrees true", "#guard !pairingAgrees false"),
        next(g for g in guards if g.startswith("#guard pointEvaluationAgrees") and g.endswith("true true true true")
             ).replace("#guard ", "#guard !")[:-len("true true true true")] + "false true true true",
        next(g for g in guards if g.startswith("#guard p256Agrees") and g.endswith('"0x"')).replace(
            "#guard ", "#guard !")[:-len('"0x"')] + '"0x' + "00" * 31 + '01"',
    ]
    (HERE / "Vectors.txt").write_text("\n".join(lines) + "\n")
    lean = LEAN_HEADER.format(commit=EELS_COMMIT, seed=SEED, counts=described)
    lean += "\n" + "\n".join(guards) + "\n\n-- Negative controls: one changed expected value makes the check fail.\n"
    lean += "\n".join(controls) + "\n\nend CurveInputsProof.Vectors\n"
    (HERE / "Vectors.lean").write_text(lean)


main()
