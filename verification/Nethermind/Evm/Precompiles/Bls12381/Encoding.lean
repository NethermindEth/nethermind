-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Evm.Precompiles.Bls12381.Encoding

/-! What `Bls12381Affine.TryEncode` must write: EthLib's EIP-2537 encoding of the Jacobian point
    whose coordinates blst holds in Montgomery form. -/

namespace Bls12381Proof
open EthLib.Cryptography.Bls (Fp Fp2 G1 G2)
open EthLib.Execution.Evm.Precompiles.Bls12381 (g1ToBytes g2ToBytes padG1 padG2)

/-- The integer of little-endian 64-bit words, the lowest first: an `Fp` as blst stores it. -/
def wordsValue : List UInt64 → Nat
  | [] => 0
  | word :: rest => word.toNat + 2 ^ 64 * wordsValue rest

/-- `2^-384 mod p`. -/
def radixInverse : Nat :=
  0x14fec701e8fb0ce9ed5e64273c4f538b1797ab1458a88de9343ea97914956dc87fe11274d898fafbf4d38259380b4820

theorem radixInverse_spec : 2 ^ 384 * radixInverse % Fp.modulus = 1 := by decide +kernel

/-- The element whose Montgomery form is `form`: blst holds `a` as `a · 2^384 mod p`. -/
def ofMontgomery (form : Nat) : Fp := Fp.ofNat (form * radixInverse)

/-- The G1 point `(x, y, z)` in Jacobian coordinates, `(x / z^2, y / z^3)` in affine ones. -/
def g1 (x y z : Nat) : G1 := ⟨ofMontgomery x, ofMontgomery y, ofMontgomery z⟩

/-- The G2 point with coordinates `c0 + c1 · u`, in Jacobian coordinates as for `g1`. -/
def g2 (x0 x1 y0 y1 z0 z1 : Nat) : G2 :=
  ⟨⟨ofMontgomery x0, ofMontgomery x1⟩, ⟨ofMontgomery y0, ofMontgomery y1⟩,
    ⟨ofMontgomery z0, ofMontgomery z1⟩⟩

/-- The 128 bytes `TryEncode(G1)` writes for a finite point: `x` then `y`, each 16 zero bytes and
    48 big-endian bytes (EIP-2537, "Encoding of points in G1"). -/
def encodeG1 (x y z : Nat) : List UInt8 := padG1 (g1ToBytes (g1 x y z))

/-- The 256 bytes `TryEncode(G2)` writes for a finite point: `x.c0`, `x.c1`, `y.c0`, `y.c1`
    (EIP-2537, "Encoding of points in G2"). -/
def encodeG2 (x0 x1 y0 y1 z0 z1 : Nat) : List UInt8 :=
  padG2 (g2ToBytes (g2 x0 x1 y0 y1 z0 z1))

end Bls12381Proof
