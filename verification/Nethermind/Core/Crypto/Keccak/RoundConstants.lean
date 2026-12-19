-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL
import Specs.LeanVm.Keccak

/-! The round-constant table the scalar, Arm and AVX2 permutations read: `RoundConstantsSpan`, a
    span over static data, holds exactly leanVM's Keccak-f[1600] round constants. -/

namespace KeccakProof.RoundConstants
open CIL.Safety

/-- leanVM's 24 round constants, each as its 8 little-endian bytes. -/
def rcBytes : List (BitVec 8) :=
  LeanVM.Parameters.keccakRC.flatMap fun word => numberBytes word.toNat 8

/-- `get_RoundConstantsSpan` returns a span of 24 `ulong`s over static data reading back `rcBytes`,
    keeping the static world. -/
def contract (program : CIL.Program) : MethodContract Unit Reference where
  args _ := []
  results reference := [.span (.address reference) 24]
  pre _ memory := memory.WellFormed ∧ StaticWorldValid (programStaticDescriptors program) memory
  footprint _ := []
  post _ _ final reference := final.WellFormed ∧
    StaticWorldValid (programStaticDescriptors program) final ∧ read final reference 192 1 = .ok rcBytes

/-- `RuntimeHelpers.CreateSpan<T>` over a whole static field spans its bytes in `width`-byte
    elements when the width divides both the field's size and its alignment. -/
theorem createSpan_static {memory : Memory} {descriptor : CIL.StaticDescriptor}
    {reference : Reference} (width : Nat) (rest : List Value)
    (valid : StaticBindingValid memory descriptor reference) (positive : 0 < width)
    (divides : descriptor.bytes.length % width = 0) (aligned : descriptor.alignment % width = 0)
    (count : Nat) (counted : descriptor.bytes.length / width = count) :
    memoryInstruction (.createSpan width) (.reference (.address reference) :: rest) memory =
      .ok (memory, .span (.address reference) count :: rest) := by
  subst counted
  obtain ⟨offset, allocation, present, live, kind, size, alignment, -⟩ := valid
  simp [memoryInstruction, unspecifiedOperands, Value.hasUnspecified, staticSpanInstruction,
    checkedAt, liveAllocation, present, live, kind, size, alignment, offset, positive, divides,
    aligned, staticSpanAligned, Except.mapError, Bind.bind, Except.bind, Pure.pure, Except.pure,
    CIL.MemoryOp.argumentCount]
#print axioms createSpan_static

/-- Binding a static into an empty static registry registers its identity. -/
theorem staticReference_binds {descriptor : CIL.StaticDescriptor} {memory after : Memory}
    {reference : Reference} (empty : memory.staticBindings = [])
    (resolved : staticReference descriptor memory = .ok (after, reference)) :
    ∃ binding ∈ after.staticBindings, binding.1 = descriptor.identity := by
  simp only [staticReference, empty, List.find?_nil] at resolved
  split at resolved
  · cases resolved
  cases allocated : allocate memory ⟨.immutableStatic,
      ⟨descriptor.bytes.length, descriptor.alignment, []⟩, true, [descriptor.bytes.length]⟩ <;>
    simp only [allocated, checkedAt, Except.mapError, Bind.bind, Except.bind,
      Pure.pure, Except.pure] at resolved
  · cases resolved
  · cases resolved
    exact ⟨_, List.mem_cons_self, rfl⟩
#print axioms staticReference_binds

end KeccakProof.RoundConstants
