#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""Generates EncodingVectors.lean: checks of `encodeG1`/`encodeG2` against EEST vectors and an oracle.

Usage: EncodingVectors.py <execution-specs checkout> > EncodingVectors.lean

The first finite G1 and G2 point outputs of the EIP-2537 vectors in
tests/prague/eip2537_bls_12_381_precompiles/vectors are lifted to Jacobian coordinates with several
z, put in Montgomery form, and must encode back to the expected bytes. EthLib's own suite checks
the encoding of every EIP-2537 vector output, so the rest are not repeated: what these guards add is
the Jacobian and Montgomery lift of `Encoding.lean`. Random coordinates (on the curve or not) are
checked against plain modular arithmetic here, with the G2 inverse taken as a power, not by the
conjugate formula the C# uses.
"""
import json
import pathlib
import random
import subprocess
import sys

P = 0x1A0111EA397FE69A4B1BA7B6434BACD764774B84F38512BF6730D2A0F6B0F6241EABFFFEB153FFFFB9FEFFFFFFFFAAAB
R = 2**384 % P
VECTORS = "tests/prague/eip2537_bls_12_381_precompiles/vectors"


def fp2_mul(a, b):
    return ((a[0] * b[0] - a[1] * b[1]) % P, (a[0] * b[1] + a[1] * b[0]) % P)


def fp2_pow(a, e):
    result = (1, 0)
    while e:
        if e & 1:
            result = fp2_mul(result, a)
        a = fp2_mul(a, a)
        e >>= 1
    return result


def fp2_inverse(a):
    inverse = fp2_pow(a, P * P - 2)
    assert fp2_mul(inverse, a) == (1, 0)
    return inverse


def padded(values):
    return "0x" + "".join("00" * 16 + v.to_bytes(48, "big").hex() for v in values)


def montgomery(v):
    return v * R % P


def g1_case(x, y, z):
    """Jacobian (x z^2, y z^3, z) of the affine (x, y), in Montgomery form."""
    return [montgomery(x * z * z), montgomery(y * z * z * z), montgomery(z)]


def g2_case(x, y, z):
    z2 = fp2_mul(z, z)
    z3 = fp2_mul(z2, z)
    jx, jy = fp2_mul(x, z2), fp2_mul(y, z3)
    return [montgomery(c) for c in (*jx, *jy, *z)]


def g1_oracle(forms):
    x, y, z = (f * pow(R, -1, P) % P for f in forms)
    zi = pow(z, -1, P)
    return padded([x * zi * zi % P, y * zi * zi * zi % P])


def g2_oracle(forms):
    x0, x1, y0, y1, z0, z1 = (f * pow(R, -1, P) % P for f in forms)
    zi = fp2_inverse((z0, z1))
    zi2 = fp2_mul(zi, zi)
    zi3 = fp2_mul(zi2, zi)
    return padded([*fp2_mul((x0, x1), zi2), *fp2_mul((y0, y1), zi3)])


def guard(kind, forms, expected, name):
    arguments = " ".join(hex(f) for f in forms)
    return f'-- {name}\n#guard hexString (encode{kind} {arguments}) == "{expected}"'


def control(kind, forms, expected, name):
    """The guard of a passing vector with its last expected byte flipped, which must fail."""
    altered = expected[:-2] + f"{int(expected[-2:], 16) ^ 1:02x}"
    arguments = " ".join(hex(f) for f in forms)
    return f'-- {name}, last byte flipped\n#guard !(hexString (encode{kind} {arguments}) == "{altered}")'


def main():
    root = pathlib.Path(sys.argv[1])
    commit = subprocess.run(["git", "-C", root, "rev-parse", "HEAD"], capture_output=True, text=True,
                            check=True).stdout.strip()
    rng = random.Random(2537)
    zs = [1, 2, P - 1, rng.randrange(1, P)]
    zs2 = [(1, 0), (0, 1), (P - 1, P - 1), (rng.randrange(P), rng.randrange(1, P))]
    vectors = sorted((root / VECTORS).glob("*.json"))
    assert vectors, f"no EIP-2537 vectors under {root / VECTORS}"
    guards = []
    controls = {}
    for path in vectors:
        if path.name.startswith("fail-") or "pairing" in path.name:
            continue
        for test in json.loads(path.read_text()):
            output = bytes.fromhex(test["Expected"])
            if not any(output):
                continue
            words = [int.from_bytes(output[i + 16:i + 64], "big") for i in range(0, len(output), 64)]
            if ("G1" if len(words) == 2 else "G2") in controls:
                continue
            expected = "0x" + output.hex()
            name = f'{path.name}: {test["Name"]}'
            if len(words) == 2:
                controls.setdefault("G1", control("G1", g1_case(*words, zs[0]), expected, name))
                for z in zs:
                    guards.append(guard("G1", g1_case(*words, z), expected, name))
            else:
                controls.setdefault("G2", control("G2", g2_case(tuple(words[0:2]), tuple(words[2:4]), zs2[0]),
                                                  expected, name))
                for z in zs2:
                    guards.append(guard("G2", g2_case(tuple(words[0:2]), tuple(words[2:4]), z), expected, name))
    for i in range(32):
        forms = [rng.randrange(P) for _ in range(2)] + [rng.randrange(1, P)]
        guards.append(guard("G1", forms, g1_oracle(forms), f"random G1 {i}"))
        forms = [rng.randrange(P) for _ in range(4)] + [rng.randrange(P), rng.randrange(1, P)]
        guards.append(guard("G2", forms, g2_oracle(forms), f"random G2 {i}"))
    for forms in ([0, 0, R], [P - 1, P - 1, P - 1], [0, P - 1, 1]):
        guards.append(guard("G1", forms, g1_oracle(forms), "edge G1"))
    for forms in ([0, 0, 0, 0, R, 0], [P - 1] * 6, [0, 0, 0, 0, 0, 1]):
        guards.append(guard("G2", forms, g2_oracle(forms), "edge G2"))

    print("-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited")
    print("-- SPDX-License-Identifier: LGPL-3.0-only")
    print()
    print("import Nethermind.Evm.Precompiles.Bls12381.Encoding")
    print()
    print(f"/-! Generated by EncodingVectors.py from ethereum/execution-specs at `{commit}`:")
    print("    the first finite G1 and G2 EIP-2537 vector outputs, each lifted to Jacobian form with 4 z, and")
    print("    random and edge coordinates checked against modular arithmetic in Python. EthLib's own")
    print("    suite checks the encoding of every EIP-2537 vector output. -/")
    print()
    print("namespace Bls12381Proof")
    print("open EthLib.Base (hexString)")
    print()
    print("\n".join(guards))
    print()
    print("-- Negative controls: the first G1 and G2 vectors, with one expected byte altered, must not match.")
    print("\n".join(controls.values()))
    print()
    print("end Bls12381Proof")


if __name__ == "__main__":
    main()
