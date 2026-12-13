# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""Generates Vectors.lean and Vectors.txt: EELS's seven EIP-2537 precompiles on edge and random inputs.

Usage: python3 Vectors.py <execution-specs directory>

EELS must be importable with its dependencies (ethereum_types, py_ecc). Vectors.txt holds every
vector, for `dotnet run Vectors.cs` to check against the compiled code; Vectors.lean checks the
transcriptions on the vectors whose arithmetic the Lean interpreter runs quickly. A line is
`<precompile> <input hex or -> <gas> <output hex or fail>`.

It is Python, not a C# file-based app, because it calls EELS and py_ecc directly; `Vectors.cs` then
checks its output against the C#.
"""

import importlib
import random
import sys
import types
from pathlib import Path

EELS_COMMIT = "16898000911c1e3caa57be08509536c10ae92d3e"
SEED = 2537
ROOT = sys.argv[1]
HERE = Path(__file__).parent
sys.path.insert(0, ROOT + "/src")
sys.modules.setdefault("spec256k1", types.ModuleType("spec256k1"))
from ethereum_types.numeric import Uint  # noqa: E402
import py_ecc.optimized_bls12_381 as bls  # noqa: E402
from py_ecc.bls.hash_to_curve import map_to_curve_G1, map_to_curve_G2  # noqa: E402

P = bls.field_modulus
R = bls.curve_order
MODULES = {
    "g1add": ("bls12_381_g1", "bls12_g1_add"),
    "g1msm": ("bls12_381_g1", "bls12_g1_msm"),
    "g2add": ("bls12_381_g2", "bls12_g2_add"),
    "g2msm": ("bls12_381_g2", "bls12_g2_msm"),
    "pairing": ("bls12_381_pairing", "bls12_pairing"),
    "mapg1": ("bls12_381_g1", "bls12_map_fp_to_g1"),
    "mapg2": ("bls12_381_g2", "bls12_map_fp2_to_g2"),
}
# The vectors Vectors.lean checks: the interpreter runs EthLib's pairing and maps slowly.
LEAN = {"g1add", "g1msm", "g2add", "g2msm"}


class Message:
    def __init__(self, data):
        self.data = data


class FakeEvm:
    def __init__(self, data):
        self.message = Message(data)
        self.gas_left = Uint(10**12)
        self.output = b""


def run(name, data):
    """Gas used and output of EELS's precompile; a failure consumes all gas."""
    module, func = MODULES[name]
    m = importlib.import_module(f"ethereum.forks.osaka.vm.precompiled_contracts.bls12_381.{module}")
    evm = FakeEvm(data)
    before = int(evm.gas_left)
    try:
        getattr(m, func)(evm)
    except Exception:  # noqa: BLE001 - every precompile failure is an exception in EELS
        return before - int(evm.gas_left), "fail"
    return before - int(evm.gas_left), bytes(evm.output).hex()


def fp(n):
    return bytes(16) + (n % 2**384).to_bytes(48, "big")


def g1(pt):
    if pt is None or bls.is_inf(pt):
        return bytes(128)
    x, y = bls.normalize(pt)
    return fp(int(x)) + fp(int(y))


def g2(pt):
    if pt is None or bls.is_inf(pt):
        return bytes(256)
    x, y = bls.normalize(pt)
    return fp(int(x.coeffs[0])) + fp(int(x.coeffs[1])) + fp(int(y.coeffs[0])) + fp(int(y.coeffs[1]))


def scalar(n):
    return n.to_bytes(32, "big")


def rand_g1(rng):
    return bls.multiply(bls.G1, rng.randrange(1, R))


def rand_g2(rng):
    return bls.multiply(bls.G2, rng.randrange(1, R))


def outside_g1(rng):
    """A point on the curve outside the subgroup: the SWU image before the cofactor is cleared."""
    while True:
        pt = map_to_curve_G1(bls.FQ(rng.randrange(P)))
        if not bls.is_inf(bls.multiply(pt, R)):
            return pt


def outside_g2(rng):
    while True:
        pt = map_to_curve_G2(bls.FQ2([rng.randrange(P), rng.randrange(P)]))
        if not bls.is_inf(bls.multiply(pt, R)):
            return pt


def off_curve_g1(rng):
    return fp(rng.randrange(P)) + fp(rng.randrange(P))


def off_curve_g2(rng):
    return b"".join(fp(rng.randrange(P)) for _ in range(4))


def corrupt(data, rng):
    """The input with one field element's padding set, or one value at or above p."""
    out = bytearray(data)
    element = rng.randrange(len(data) // 64) * 64
    if rng.random() < 0.5:
        out[element + rng.randrange(16)] = rng.randrange(1, 256)
    else:
        out[element + 16:element + 64] = (P + rng.randrange(2**384 - P)).to_bytes(48, "big")
    return bytes(out)


def inputs(rng):
    for name in MODULES:
        yield name, b""
    for name, size in (("g1add", 256), ("g2add", 512), ("mapg1", 64), ("mapg2", 128), ("g1msm", 160),
                       ("g2msm", 288), ("pairing", 384)):
        yield name, bytes(size - 1)
        yield name, bytes(size + 1)
        yield name, bytes(size)
    for _ in range(4):
        p, q = rand_g1(rng), rand_g1(rng)
        yield "g1add", g1(p) + g1(q)
        yield "g1add", g1(p) + g1(p)
        yield "g1add", g1(p) + g1(bls.neg(p))
        yield "g1add", g1(p) + bytes(128)
        yield "g1add", bytes(128) + g1(q)
        yield "g1add", g1(outside_g1(rng)) + g1(q)
        yield "g1add", off_curve_g1(rng) + g1(q)
        yield "g1add", corrupt(g1(p) + g1(q), rng)
        p2, q2 = rand_g2(rng), rand_g2(rng)
        yield "g2add", g2(p2) + g2(q2)
        yield "g2add", g2(p2) + g2(p2)
        yield "g2add", g2(p2) + g2(bls.neg(p2))
        yield "g2add", g2(p2) + bytes(256)
        yield "g2add", bytes(256) + g2(q2)
        yield "g2add", g2(outside_g2(rng)) + g2(q2)
        yield "g2add", off_curve_g2(rng) + g2(q2)
        yield "g2add", corrupt(g2(p2) + g2(q2), rng)
    for _ in range(3):
        s = [rng.randrange(1, 2**256) for _ in range(3)]
        pts = [rand_g1(rng) for _ in range(3)]
        yield "g1msm", g1(pts[0]) + scalar(s[0])
        yield "g1msm", g1(pts[0]) + scalar(0)
        yield "g1msm", bytes(128) + scalar(s[0])
        yield "g1msm", g1(pts[0]) + scalar(R)
        yield "g1msm", g1(outside_g1(rng)) + scalar(s[0])
        yield "g1msm", g1(outside_g1(rng)) + scalar(0)
        yield "g1msm", b"".join(g1(p) + scalar(k) for p, k in zip(pts, s))
        yield "g1msm", g1(pts[0]) + scalar(s[0]) + g1(pts[1]) + scalar(0)
        yield "g1msm", g1(pts[0]) + scalar(s[0]) + bytes(128) + scalar(s[1]) + g1(pts[2]) + scalar(s[2])
        yield "g1msm", g1(pts[0]) + scalar(0) + g1(pts[1]) + scalar(0)
        yield "g1msm", bytes(128) + scalar(s[0]) + bytes(128) + scalar(0)
        yield "g1msm", g1(pts[0]) + scalar(s[0]) + g1(outside_g1(rng)) + scalar(0)
        yield "g1msm", g1(pts[0]) + scalar(s[0]) + off_curve_g1(rng) + scalar(s[1])
        yield "g1msm", corrupt(g1(pts[0]) + g1(pts[1]), rng)[:128] + scalar(s[0]) + g1(pts[1]) + scalar(s[1])
        pts2 = [rand_g2(rng) for _ in range(3)]
        yield "g2msm", g2(pts2[0]) + scalar(s[0])
        yield "g2msm", g2(pts2[0]) + scalar(0)
        yield "g2msm", bytes(256) + scalar(s[0])
        yield "g2msm", g2(outside_g2(rng)) + scalar(s[0])
        yield "g2msm", b"".join(g2(p) + scalar(k) for p, k in zip(pts2, s))
        yield "g2msm", g2(pts2[0]) + scalar(s[0]) + g2(pts2[1]) + scalar(0)
        yield "g2msm", g2(pts2[0]) + scalar(s[0]) + bytes(256) + scalar(s[1]) + g2(pts2[2]) + scalar(s[2])
        yield "g2msm", g2(pts2[0]) + scalar(s[0]) + g2(outside_g2(rng)) + scalar(0)
        yield "g2msm", corrupt(g2(pts2[0]), rng) + scalar(s[0]) + g2(pts2[1]) + scalar(s[1])
    for _ in range(3):
        a, b = rng.randrange(1, R), rng.randrange(1, R)
        p, q = bls.multiply(bls.G1, a), bls.multiply(bls.G2, b)
        yield "pairing", g1(p) + g2(q) + g1(bls.neg(p)) + g2(q)
        yield "pairing", g1(p) + g2(q)
        yield "pairing", g1(p) + g2(q) + bytes(128) + g2(q)
        yield "pairing", bytes(128) + g2(q)
        yield "pairing", g1(p) + bytes(256) + g1(outside_g1(rng)) + g2(q)
        yield "pairing", g1(p) + g2(outside_g2(rng))
        yield "pairing", bytes(128) + g2(outside_g2(rng))
        yield "pairing", off_curve_g1(rng) + bytes(256)
        yield "pairing", corrupt(g1(p) + g2(q), rng)
    for _ in range(6):
        yield "mapg1", fp(rng.randrange(P))
        yield "mapg1", corrupt(fp(rng.randrange(P)), rng)
        yield "mapg2", fp(rng.randrange(P)) + fp(rng.randrange(P))
        yield "mapg2", corrupt(fp(rng.randrange(P)) + fp(rng.randrange(P)), rng)
    yield "mapg1", fp(0)
    yield "mapg1", fp(P - 1)
    yield "mapg1", fp(P)
    yield "mapg2", fp(0) + fp(0)
    yield "mapg2", fp(P - 1) + fp(P)


def lean_string(data):
    return '"' + data + '"'


def main():
    rng = random.Random(SEED)
    rows = []
    for name, data in inputs(rng):
        gas, out = run(name, data)
        rows.append((name, data.hex(), gas, out))
    with open(HERE / "Vectors.txt", "w") as f:
        for name, data, gas, out in rows:
            f.write(f"{name} {data or '-'} {gas} {out}\n")
    counts = {}
    lean = [r for r in rows if r[0] in LEAN]
    for r in lean:
        counts[r[0]] = counts.get(r[0], 0) + 1
    with open(HERE / "Vectors.lean", "w") as f:
        f.write("-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited\n")
        f.write("-- SPDX-License-Identifier: LGPL-3.0-only\n\n")
        f.write("-- Generated by Vectors.py; do not edit.\n")
        f.write("import Nethermind.Evm.Precompiles.Eip2537.Checks\n\n")
        f.write("/-!\n# EIP-2537 vectors\n\n")
        f.write(f"The transcriptions, with `referenceBlst`, against EELS (execution-specs `{EELS_COMMIT}`) on "
                f"edge and random inputs (seed {SEED}): ")
        f.write(", ".join(f"{v} {k}" for k, v in counts.items()))
        f.write(".\n\nThe negative controls at the end check that a changed expected value fails.\n-/\n\n")
        f.write("namespace Eip2537Proof.Vectors\n\n")
        for name, data, gas, out in lean:
            f.write(f"#guard agrees .{name} {lean_string(data)} {gas} {lean_string(out)}\n")
        f.write("\n/-! Negative controls. -/\n\n")
        controls = [r for r in lean if r[3] != "fail"][:4]
        for name, data, gas, out in controls:
            flipped = ("01" if out[-2:] != "01" else "02")
            f.write(f"#guard !agrees .{name} {lean_string(data)} {gas} {lean_string(out[:-2] + flipped)}\n")
            f.write(f"#guard !agrees .{name} {lean_string(data)} {gas + 1} {lean_string(out)}\n")
            f.write(f"#guard !agrees .{name} {lean_string(data)} {gas} \"fail\"\n")
        fails = [r for r in lean if r[3] == "fail"][:2]
        for name, data, gas, out in fails:
            f.write(f"#guard !agrees .{name} {lean_string(data)} {gas} {lean_string('00' * 128)}\n")
        f.write("\nend Eip2537Proof.Vectors\n")
    print(f"{len(rows)} vectors, {len(lean)} in Lean")


if __name__ == "__main__":
    main()
