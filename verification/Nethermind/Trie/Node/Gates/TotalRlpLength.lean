-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL
import CIL.Verification
import Nethermind.Trie.Node.StaticTable
open CIL.Safety
open TrieNodeProof TrieNodeProof.StaticTable

set_option maxRecDepth 100000

namespace TrieNodeProof.TotalRlpLength

bind_entry entry (initial : Memory) (byte : BitVec 32) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i32 byte)] from initial allocating formed

bind_callee dataIndex dataBody := call 0 from Extracted.method0

/-- `NodeRlpReader.TotalRlpLengthData`: a span over the static table, which reads back
    `table totalRlpLength`. -/
def dataContract : MethodContract Unit Reference where
  args _ := []
  results reference := [.bufferSpan (tableView reference tableSize)]
  pre _ memory := memory.WellFormed ∧
    StaticWorldValid (programStaticDescriptors Extracted.program) memory
  footprint _ := []
  post _ _ final reference := final.WellFormed ∧
    StaticWorldValid (programStaticDescriptors Extracted.program) final ∧
    read final reference tableSize 1 = .ok (table totalRlpLength) ∧
    (tableView reference tableSize).validate final = .ok ()

theorem data_holds : dataContract.Holds Extracted.program dataIndex := by
  rintro ⟨⟩ memory ⟨formed, world⟩
  have sites := program_static_sites_valid Extracted.program dataIndex dataBody dataIndex.found
  obtain ⟨after, ref, resolved, nextWorld, binding⟩ := staticReference_valid_result _ _ memory formed
    world (sites _ (List.mem_of_getElem? (i := 0) rfl)) (by intro h; cases h)
  have afterFormed := staticReference_preserves_wellFormed _ _ _ _ formed resolved
  have valid : (tableView ref tableSize).validate after = .ok () :=
    binding.spanView_validate_of_length afterFormed (by decide +kernel) (by decide)
  have spanned := spanFromReference_table [] (BitVec.ofInt 32 tableSize) tableSize
    (by decide +kernel) (by decide +kernel) valid
  have spanned' := spanFromReference_table [] (256#32) tableSize
    (by decide +kernel) (by decide +kernel) valid
  have spanned'' := spanFromReference_table [] (256 : BitVec 32) tableSize
    (by decide +kernel) (by decide +kernel) valid
  have referenceFormed := binding.reference_valid
  have valid' : SpanView.validate ⟨.address ref, 256, 1, false⟩ after = .ok () := valid
  cil_contract_steps [dataIndex.found, resolved, spanned, spanned', spanned'', referenceFormed,
    valid, valid', afterFormed, checkedValue_span after _ valid, checkedValue_span after _ valid']
  first
    | (refine ⟨Confined.ofMemoryBelow (staticReference_preserves_memory_below _ _ _ _ resolved)
          (Nat.le_refl _) (staticReference_nextIdentity_le _ _ _ _ resolved), ref, rfl,
        afterFormed, nextWorld, ?_, valid⟩
       exact binding.read_of_bytes rfl (by decide +kernel) (by decide +kernel))
    | done
#print axioms data_holds

/-- `NodeRlpReader.GetTotalRlpLength(int)`: for a prefix byte, the entry `prefix_tables` makes the
    size of a short-form item it starts, prefix included, or zero for a long form. -/
def contract : MethodContract (BitVec 32) (BitVec 32) where
  args byte := [.scalar (.i32 byte)]
  results length := [.scalar (.i32 length)]
  pre byte memory := memory.WellFormed ∧
    StaticWorldValid (programStaticDescriptors Extracted.program) memory ∧ byte.toNat < tableSize
  footprint _ := []
  post byte _ _ length := length = BitVec.ofNat 32 (totalRlpLength byte.toNat)

/-- The precondition is satisfiable: an empty caller memory, with no static bound yet. -/
example : contract.pre 0x80 (fixtureMemory 0 []) :=
  ⟨fixtureMemory_wellFormed 0 [], fixtureMemory_staticWorld_compatible 0 [] _, by decide⟩

theorem correctness : contract.Holds Extracted.program 0 := by
  rintro byte memory ⟨formed, world, bound⟩
  obtain ⟨_, enter⟩ := entry.checked memory byte formed
  have frame := enter.frame []
  have worldE := enter.staticWorld _ formed world
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, data_holds, worldE]
  have tableFormed := lastCall.post.1
  have tableRead := lastCall.post.2.2.1
  have spanned := spanReference_table [] tableSize lastCall.post.2.2.2
    (read_reference_valid _ _ _ _ _ tableRead)
  have moved := element_reference [] tableFormed tableRead byte bound
  have added := element_add tableFormed tableRead byte bound
  have loaded := entry_load tableFormed tableRead byte.toNat bound _
    (totalRlpLength_entries byte.toNat bound)
  have extended := extend_entry (totalRlpLength byte.toNat)
    (by unfold totalRlpLength; (repeat' split) <;> omega)
  cil_contract_steps (snapshots := LocalSnapshots.empty _ _) [spanned, moved, added, loaded, extended]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals try dsimp only [contract]
  all_goals first
    | rfl
    | exact extended
    | exact extended.symm
    | exact lastCall.framed
    | exact frameConfined
    | exact Confined.refl _ _
#print axioms correctness

end TrieNodeProof.TotalRlpLength
