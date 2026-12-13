-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL.Safety.ByteRoundTrip
import CIL.Safety.ByteEncoding
import CIL.Safety.WordMemory
import EthLib.Serialization.Proofs.Ssz.Codec.Table
import EthLib.Serialization.Proofs.Ssz.Packing

/-!
# SSZ basic types against EthLib

The bytes the converters read, as EthLib's SSZ bytes, and the value EthLib's `deserialize` gives
for them.
-/

namespace SszProof
open CIL.Safety
open EthLib.Base EthLib.Serialization.Ssz

/-! ## Widths -/

/-- `UInt16SszBasicTypeConverter.Length`, the bytes of a `uint16`. A macro rather than a
    definition, so the terms the gate tactics see keep the literal. -/
macro "uint16Bytes" : term => `(2)

/-- `UInt32SszBasicTypeConverter.Length`. -/
macro "uint32Bytes" : term => `(4)

/-- `UInt64SszBasicTypeConverter.Length`. -/
macro "uint64Bytes" : term => `(8)

/-- The widths are the bytes of 16, 32 and 64 bits. -/
theorem uintBytes_eq : (uint16Bytes : Nat) = 16 / 8 ∧ (uint32Bytes : Nat) = 32 / 8 ∧
    (uint64Bytes : Nat) = 64 / 8 := ⟨rfl, rfl, rfl⟩

/-! ## Bytes -/

/-- Bytes in memory, as EthLib's SSZ bytes. -/
def toSsz (bytes : List (BitVec 8)) : Bytes :=
  ⟨(bytes.map UInt8.ofBitVec).toArray⟩

theorem toSsz_numberBytes (value width : Nat) :
    toSsz (numberBytes value width) = uintBytes width value := by
  have same :
      (numberBytes value width).map UInt8.ofBitVec = (ByteOrder.toLE width value).toList := by
    apply List.ext_getElem
    · simp [numberBytes_length]
    · intro i _ _
      simp only [numberBytes, List.getElem_map, List.getElem_range, Vector.getElem_toList,
        ByteOrder.toLE_eq_div, Vector.getElem_ofFn]
      rfl
  simp only [toSsz, uintBytes, same, Vector.toArray_toList]

/-- `n` bytes, the low first, hold numbers below `2 ^ (8 * n)`. -/
theorem byteNumber_fits (bytes : List (BitVec 8)) : byteNumber bytes < 2 ^ (8 * bytes.length) := by
  have bound := byteNumber_lt bytes
  rw [show (256 : Nat) = 2 ^ 8 from rfl, ← Nat.pow_mul] at bound
  exact bound

/-- Loading a field of `bytes.length` readable bytes gives them read little-endian. -/
theorem load_field {memory : Memory} {base : Reference} {bytes : List (BitVec 8)}
    (scalar : ScalarWidth bytes.length) (loaded : read memory base bytes.length 1 = .ok bytes) :
    loadValue memory (.address base) bytes.length =
      .ok (numericOfWidth bytes.length (byteNumber bytes)) := by
  have field : read memory base bytes.length 1 =
      .ok (numberBytes (BitVec.ofNat (8 * bytes.length) (byteNumber bytes)).toNat
        bytes.length) := by
    rw [BitVec.toNat_ofNat, Nat.mod_eq_of_lt (byteNumber_fits bytes), numberBytes_byteNumber]
    exact loaded
  have loadedField := load_scalar_of_read scalar field
  rwa [BitVec.toNat_ofNat, Nat.mod_eq_of_lt (byteNumber_fits bytes)] at loadedField

/-- The bytes of a field, read little-endian, are EthLib's `uintN` of them: the value `FromSpan`
    returns. -/
theorem deserialize_toSsz (bytes : List (BitVec 8)) :
    deserialize (.uint bytes.length) (toSsz bytes) = .ok (.uint (byteNumber bytes)) := by
  have encoded : toSsz bytes = uintBytes bytes.length (byteNumber bytes) := by
    rw [← toSsz_numberBytes, numberBytes_byteNumber]
  rw [encoded]
  simp [deserialize, uintBytes_size, readUint_uintBytes _ _ (byteNumber_fits bytes), Pure.pure,
    Except.pure]

end SszProof
