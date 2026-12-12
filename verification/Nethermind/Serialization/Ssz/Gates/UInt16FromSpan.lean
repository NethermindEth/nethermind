-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import CIL.Safety.EntryBinding
import CIL.Safety.CallingFields
import CIL.Safety.CallingTransport
import CIL.Safety.LocalSnapshotSteps
import CIL.Safety.BufferContents
import CIL.Safety.WordMemory
import CIL.Safety.ByteRoundTrip
import CIL.Safety.SpanContents
import CIL.Safety.FixtureMemory
import Nethermind.Serialization.Ssz.Spec
open CIL.Safety
open SszProof

namespace SszProof.UInt16FromSpan

bind_entry entry (memory : Memory) (view : SpanView)
    (wellFormed : memory.WellFormed) (valid : view.validate memory = .ok ()) (width : view.width = 1)
    (readOnly : view.writable = false) := Extracted.method0
  with [.bufferSpan view] from memory allocating wellFormed
  simplifying [valid, width, readOnly]

/-- The span `FromSpan` receives: the caller's bytes, read-only. -/
def view (base : Reference) (bytes : List (BitVec 8)) : SpanView :=
  ⟨.address base, bytes.length, 1, false⟩

/-- `UInt16SszBasicTypeConverter.FromSpan(ReadOnlySpan<byte>)` on the `uint16Bytes` bytes of a field. -/
def contract : MethodContract (Reference × List (BitVec 8)) (BitVec 32) where
  args x := [.bufferSpan (view x.1 x.2)]
  results r := [.scalar (.i32 r)]
  pre x memory := memory.WellFormed ∧ read memory x.1 x.2.length 1 = .ok x.2 ∧ x.2.length = uint16Bytes
  footprint _ := []
  post x _ _ r := r = BitVec.ofNat 32 (byteNumber x.2)

/-- The precondition is satisfiable: the `uint16Bytes` bytes of one field. -/
example : contract.pre (fixtureRef 0, List.replicate uint16Bytes 0) (fixtureMemory uint16Bytes [List.replicate uint16Bytes 0]) :=
  ⟨fixtureMemory_wellFormed _ _, fixtureMemory_read_exact _ _ 0 _ rfl rfl, rfl⟩

/-- `FromSpan` returns the field's bytes read little-endian, which `deserialize_toSsz` makes
    EthLib's `uint16` of them. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨base, bytes⟩ memory ⟨wellFormed, loaded, sized⟩
  dsimp only [contract, view] at loaded sized ⊢
  have small : bytes.length < 2 ^ 31 := by rw [sized]; decide
  have valid : SpanView.validate ⟨.address base, bytes.length, 1, false⟩ memory = .ok () :=
    SpanView.validate_of_read wellFormed (by simpa using loaded) (by decide) small
  obtain ⟨entered, enter⟩ := entry.checked memory _ wellFormed valid rfl rfl
  have frame := enter.frame []
  have old := SpanView.allocation_below valid wellFormed rfl
  have kept := enter.entryMemory.kept
  have validEntered : SpanView.validate ⟨.address base, bytes.length, 1, false⟩ entered = .ok () := by
    rw [kept.spanView_validate old]; exact valid
  have readEntered : read entered base bytes.length 1 = .ok bytes := by
    rw [kept.read base old]; exact loaded
  have readField : read entered base uint16Bytes 1 = .ok bytes := by
    have h := readEntered
    rwa [sized] at h
  have bound := byteNumber_lt bytes
  rw [sized] at bound
  have fits : byteNumber bytes < 2 ^ (8 * uint16Bytes) := Nat.lt_of_lt_of_le bound (by decide)
  have encoded : numberBytes (byteNumber bytes) uint16Bytes = bytes := by
    have back := numberBytes_byteNumber bytes
    rwa [sized] at back
  have field : read entered base uint16Bytes 1 =
      .ok (numberBytes (BitVec.ofNat (8 * uint16Bytes) (byteNumber bytes)).toNat uint16Bytes) := by
    rw [BitVec.toNat_ofNat, Nat.mod_eq_of_lt fits, encoded]
    exact readField
  have loadedField := load_scalar_of_read (by decide : ScalarWidth uint16Bytes) field
  rw [BitVec.toNat_ofNat, Nat.mod_eq_of_lt fits] at loadedField
  have fitsWord : byteNumber bytes < 65536 := by simpa using fits
  have wide : BitVec.setWidth 32 (BitVec.ofNat 16 (byteNumber bytes)) =
      BitVec.ofNat 32 (byteNumber bytes) := by
    apply BitVec.eq_of_toNat_eq
    simp [BitVec.toNat_setWidth] <;> omega
  have extended : CIL.NarrowKind.unsigned16.extend (BitVec.ofNat 32 (byteNumber bytes)) =
      BitVec.ofNat 32 (byteNumber bytes) := by
    apply BitVec.eq_of_toNat_eq
    simp [CIL.NarrowKind.extend, BitVec.toNat_setWidth] <;> omega
  have transfer (rest : List Value) :
      memoryInstruction (.binaryRead uint16Bytes false false false)
        (.bufferSpan ⟨.address base, bytes.length, 1, false⟩ :: rest) entered =
      .ok (entered, .scalar (.i32 (BitVec.ofNat 32 (byteNumber bytes))) :: rest) := by
    simp only [memoryInstruction, binaryTransferInstruction, loadTransfer]
    simp [unspecifiedOperands, CIL.MemoryOp.argumentCount, CIL.Safety.Value.hasUnspecified,
      CIL.Value.hasUnspecified, validEntered, checkedAt, loadedField, numericOfWidth, endianValue,
      Except.mapError, Bind.bind, Except.bind, Pure.pure, Except.pure, wide, extended] <;>
      simp [sized]
  cil_contract_steps [enter.setup, valid, validEntered, readEntered, readField, small,
    loadedField, transfer, wide, extended]
  all_goals refine ⟨.ofMemoryBelow kept (Nat.le_refl _) enter.entryMemory.grown, _, rfl, ?_⟩
  all_goals first
    | rfl
    | (apply BitVec.eq_of_toNat_eq
       simp only [BitVec.toNat_setWidth, BitVec.toNat_ofNat]
       omega)
#print axioms correctness

end SszProof.UInt16FromSpan
