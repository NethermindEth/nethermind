-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL
import Nethermind.Trie.Node.Model

/-! The steps of a lookup in a static `ReadOnlySpan<byte>` table, as `NodeRlpReader` reads its
    prefix tables: the span over the whole static field, its first reference, an in-bounds
    `Unsafe.Add` and the byte load. Each gives the checked memory operation's exact result. -/

namespace TrieNodeProof.StaticTable
open CIL.Safety

/-- The read-only byte view of a table of `count` entries at `reference`. -/
abbrev tableView (reference : Reference) (count : Nat) : SpanView :=
  ⟨.address reference, count, 1, false⟩

/-- `new ReadOnlySpan<byte>(void*, int)`, which LeanCIL runs as a span from a reference, views
    `length` bytes from that reference when they are readable. -/
theorem spanFromReference_table {memory : Memory} {reference : Reference} (rest : List Value)
    (length : BitVec 32) (count : Nat) (counted : length.toNat = count) (fits : ¬length.toInt < 0)
    (valid : (tableView reference count).validate memory = .ok ()) :
    memoryInstruction (.spanFromReference 1 false)
        (.scalar (.i32 length) :: .reference (.address reference) :: rest) memory =
      .ok (memory, .bufferSpan (tableView reference count) :: rest) := by
  subst counted
  simp only [tableView] at valid ⊢
  simp [memoryInstruction, otherMemoryInstruction, unspecifiedOperands, Value.hasUnspecified,
    CIL.Value.hasUnspecified, fits, valid, Nat.mul_one, checkedAt, Except.mapError, Bind.bind,
    Except.bind, Pure.pure, Except.pure, CIL.MemoryOp.argumentCount]
#print axioms spanFromReference_table

/-- `MemoryMarshal.GetReference` of a valid read-only view is a read-only reference to its start. -/
theorem spanReference_table {memory : Memory} {reference : Reference} (rest : List Value)
    (count : Nat) (valid : (tableView reference count).validate memory = .ok ())
    (formed : form memory reference = .ok reference) :
    memoryInstruction .spanReference (.bufferSpan (tableView reference count) :: rest) memory =
      .ok (memory, .readOnlyReference (.address reference) :: rest) := by
  simp only [tableView] at valid ⊢
  simp [memoryInstruction, otherMemoryInstruction, unspecifiedOperands, Value.hasUnspecified,
    valid, formValue, formed, checkedAt, Except.mapError, Bind.bind, Except.bind, Pure.pure,
    Except.pure, CIL.MemoryOp.argumentCount]
#print axioms spanReference_table

/-- What the static getter of a table steps through once the table is loaded: the view over its
    bytes is valid, `new ReadOnlySpan<byte>(void*, 256)` builds that view, the reference forms,
    and the view returns as itself. -/
theorem table_loaded {memory : Memory} {descriptor : CIL.StaticDescriptor} {reference : Reference}
    (formed : memory.WellFormed) (binding : StaticBindingValid memory descriptor reference)
    (sized : descriptor.bytes.length = tableSize) :
    (tableView reference tableSize).validate memory = .ok () ∧
      memoryInstruction (.spanFromReference 1 false)
          [.scalar (.i32 (256 : BitVec 32)), .reference (.address reference)] memory =
        .ok (memory, [.bufferSpan (tableView reference tableSize)]) ∧
      form memory reference = .ok reference ∧
      checkedValue memory (.bufferSpan (tableView reference tableSize)) =
        .ok (.bufferSpan (tableView reference tableSize)) := by
  have valid : (tableView reference tableSize).validate memory = .ok () :=
    binding.spanView_validate_of_length formed sized (by decide)
  exact ⟨valid, spanFromReference_table [] _ _ (by decide) (by decide) valid,
    binding.reference_valid, checkedValue_span memory _ valid⟩
#print axioms table_loaded

/-- A non-negative `int` index converts to the same native offset. -/
theorem ofInt_index (index : BitVec 32) (small : index.toNat < tableSize) :
    BitVec.ofInt 64 index.toInt = BitVec.ofNat 64 index.toNat := by
  rw [BitVec.toInt_eq_toNat_of_lt (by simp only [Nat.reducePow]; omega)]
  exact BitVec.ofInt_natCast 64 index.toNat
#print axioms ofInt_index

/-- `Unsafe.Add` of a byte reference into a readable table by an index inside it. -/
theorem element_add {memory : Memory} {reference : Reference} {table : List (BitVec 8)}
    (formed : memory.WellFormed) (loaded : read memory reference tableSize 1 = .ok table)
    (index : BitVec 32) (bound : index.toNat < tableSize) :
    add memory reference 1 (BitVec.ofInt 64 index.toInt) =
      .ok { reference with offset := reference.offset + 1 * index.toNat } := by
  rw [ofInt_index index bound]
  exact add_slice_of_read formed loaded 1 index.toNat (by decide) (by omega)
#print axioms element_add

/-- The `int`-indexed `Unsafe.Add` step on a read-only table reference. -/
theorem element_reference {memory : Memory} {reference : Reference} {table : List (BitVec 8)}
    (rest : List Value) (formed : memory.WellFormed)
    (loaded : read memory reference tableSize 1 = .ok table) (index : BitVec 32)
    (bound : index.toNat < tableSize) :
    memoryInstruction (.add 1 true)
        (.scalar (.i32 index) :: .readOnlyReference (.address reference) :: rest) memory =
      .ok (memory, .readOnlyReference
        (.address { reference with offset := reference.offset + 1 * index.toNat }) :: rest) := by
  simp [memoryInstruction, unspecifiedOperands, Value.hasUnspecified, CIL.Value.hasUnspecified,
    referenceAddInstruction, CIL.offsetValue, displaceReference, referenceAt,
    element_add formed loaded index bound, checkedAt, Except.mapError, Bind.bind, Except.bind,
    Pure.pure, Except.pure, CIL.MemoryOp.argumentCount]
#print axioms element_reference

/-- The byte load of table entry `index`, given the number its byte denotes. -/
theorem entry_load {memory : Memory} {reference : Reference} {table : List (BitVec 8)}
    (formed : memory.WellFormed) (loaded : read memory reference tableSize 1 = .ok table)
    (index : Nat) (bound : index < tableSize) (value : Nat)
    (entry : byteNumber ((table.drop index).take 1) = value) :
    loadValue memory (.address { reference with offset := reference.offset + 1 * index }) 1 =
      .ok (.i32 (BitVec.ofNat 32 value)) := by
  rw [Nat.one_mul, ← entry]
  exact loadValue_of_read (Or.inl rfl)
    (read_slice_bytes formed loaded index 1 (by decide) (by omega))
#print axioms entry_load

/-- Each byte of `PrefixLengthData` denotes `prefixLength` of its index. -/
theorem prefixLength_entries : ∀ index, index < tableSize →
    byteNumber (((table prefixLength).drop index).take 1) = prefixLength index := by
  decide +kernel

/-- Each byte of `TotalRlpLengthData` denotes `totalRlpLength` of its index. -/
theorem totalRlpLength_entries : ∀ index, index < tableSize →
    byteNumber (((table totalRlpLength).drop index).take 1) = totalRlpLength index := by
  decide +kernel

/-- A `byte` return keeps an entry below `tableSize`. -/
theorem extend_entry (n : Nat) (small : n < tableSize) :
    CIL.NarrowKind.unsigned8.extend (BitVec.ofNat 32 n) = BitVec.ofNat 32 n := by
  apply BitVec.eq_of_toNat_eq
  simp only [CIL.NarrowKind.extend, BitVec.zeroExtend_eq_setWidth, BitVec.toNat_setWidth,
    BitVec.toNat_ofNat, Nat.reducePow]
  omega
#print axioms extend_entry

end TrieNodeProof.StaticTable
