import Nethermind.Evm.GasPolicy.Model
import Nethermind.Evm.GasPolicy.Words
import CIL.Safety.FixtureMemory

/-! The `EthereumGasPolicy` fields of a by-reference argument, as the gates read them. -/

namespace GasPolicyProof
open CIL.Safety

/-- The size of an `EthereumGasPolicy` in bytes: the six 64-bit counters at offsets 0 to 40, the
    `OutOfGas` and `IndependentStatePool` flags at 48 and 49, and padding to 8-byte alignment. A
    macro rather than a definition, so the terms the gate tactics see keep the literal. -/
macro "policyBytes" : term => `(56)

/-- The offset of the `IndependentStatePool` flag in an `EthereumGasPolicy`. -/
macro "independentStatePoolOffset" : term => `(49)

theorem policyBytes_eq : (policyBytes : Nat) = 6 * 8 + 8 := rfl

theorem independentStatePoolOffset_eq : (independentStatePoolOffset : Nat) = 6 * 8 + 1 := rfl

/-- The fields of the `EthereumGasPolicy` that `view` holds in `memory`. -/
def Gas.of (view : ArgumentView) (memory : Memory) : Gas :=
  ⟨view.word memory 0, view.word memory 8, view.word memory 16, view.word memory 24,
    view.word memory 32, view.word memory 40⟩

/-- The stepper's form of the word at offset 0. -/
theorem word_zero (view : ArgumentView) (memory : Memory) :
    BitVec.ofNat 64 (byteNumber ((view.bytes memory).take 8)) = view.word memory 0 := by
  rw [ArgumentView.word_eq, List.drop_zero]

/-- The stepper's form of the word at a later offset. -/
theorem word_drop (view : ArgumentView) (memory : Memory) (offset : Nat) :
    BitVec.ofNat 64 (byteNumber (((view.bytes memory).drop offset).take 8)) =
      view.word memory offset :=
  (ArgumentView.word_eq _ _ _).symm

/-- The fields after memory kept below a watermark are the fields before. -/
theorem Gas.of_below {watermark : Nat} {before after : Memory}
    (preserved : MemoryBelow watermark before after) (view : ArgumentView)
    (old : view.reference.allocation < watermark) : Gas.of view after = Gas.of view before := by
  simp only [Gas.of, view.word_below preserved old]

/-- After an eight-byte store at an aligned byte `at'` of a view, each of its fields is the stored
    word if the store landed on it and is unchanged otherwise. -/
theorem Gas.words_after_write {memory after : Memory} {view : ArgumentView} {word : CIL.W64}
    {at' : Nat}
    (written : write memory { view.reference with offset := view.reference.offset + at' }
      (numberBytes word.toNat 8) 1 = .ok after)
    (aligned : at' % 8 = 0 := by omega) (wide : 48 ≤ view.width := by simp) :
    view.word after 0 = (if 0 = at' then word else view.word memory 0) ∧
    view.word after 8 = (if 8 = at' then word else view.word memory 8) ∧
    view.word after 16 = (if 16 = at' then word else view.word memory 16) ∧
    view.word after 24 = (if 24 = at' then word else view.word memory 24) ∧
    view.word after 32 = (if 32 = at' then word else view.word memory 32) ∧
    view.word after 40 = (if 40 = at' then word else view.word memory 40) := by
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> exact word_after_write written _ (by omega) (by omega)

/-- An eight-byte store apart from a view leaves each of its fields unchanged. -/
theorem Gas.words_after_write_apart {memory after : Memory} {view : ArgumentView}
    {target : Reference} {word : CIL.W64}
    (written : write memory target (numberBytes word.toNat 8) 1 = .ok after)
    (apart : view.reference.allocation ≠ target.allocation ∨
      view.reference.offset + view.width ≤ target.offset ∨
      target.offset + 8 ≤ view.reference.offset)
    (wide : 48 ≤ view.width := by simp) :
    view.word after 0 = view.word memory 0 ∧ view.word after 8 = view.word memory 8 ∧
    view.word after 16 = view.word memory 16 ∧ view.word after 24 = view.word memory 24 ∧
    view.word after 32 = view.word memory 32 ∧ view.word after 40 = view.word memory 40 := by
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> exact word_after_write_apart written apart _ (by omega)

/-- The stepper names the fields at 32 and 40 by their index among the seven words. -/
theorem offset4 : 8 * ((4 : Fin 7) : Nat) = 32 := rfl
theorem offset5 : 8 * ((5 : Fin 7) : Nat) = 40 := rfl
theorem offset6 : 8 * ((6 : Fin 7) : Nat) = 48 := rfl

/-- Two `EthereumGasPolicy` references that share no byte. -/
def Disjoint56 (p c : CIL.Safety.Reference) : Prop :=
  p.allocation ≠ c.allocation ∨ p.offset + policyBytes ≤ c.offset ∨ c.offset + policyBytes ≤ p.offset

/-- A caller memory holding two zeroed 56-byte policies, as separate allocations. -/
def policies : Memory := fixtureMemory policyBytes [[], []]

/-- The gates' one-policy precondition is satisfiable with the shared state pool:
    `IndependentStatePool` (byte 49) clear. -/
theorem sharedPool_satisfiable :
    ValidCall policies [⟨fixtureRef 0, policyBytes⟩] [⟨fixtureRef 0, policyBytes⟩] ∧
      List.take 1 (List.drop independentStatePoolOffset ((⟨fixtureRef 0, policyBytes⟩ : ArgumentView).bytes policies)) = [0] :=
  ⟨fixtureMemory_validCall policyBytes _ _ _, rfl⟩

/-- The gates' two-policy precondition is satisfiable: a parent and a child in separate frames. -/
theorem disjoint_satisfiable :
    ValidCall policies [⟨fixtureRef 0, policyBytes⟩, ⟨fixtureRef 1, policyBytes⟩] [⟨fixtureRef 0, policyBytes⟩] ∧
      Disjoint56 (fixtureRef 0) (fixtureRef 1) :=
  ⟨fixtureMemory_validCall policyBytes _ _ _, .inl (by decide)⟩

/-- A child policy disjoint from its parent lies apart from each of the parent's words. -/
theorem Disjoint56.apartAt {p c : CIL.Safety.Reference} (apart : Disjoint56 p c) (k : Nat)
    (_ : k + 8 ≤ policyBytes) : c.allocation ≠ p.allocation ∨ c.offset + policyBytes ≤ p.offset + k ∨
      p.offset + k + 8 ≤ c.offset := by
  rcases apart with h | h | h
  · exact Or.inl (Ne.symm h)
  · exact Or.inr (Or.inr (by omega))
  · exact Or.inr (Or.inl (by omega))

end GasPolicyProof
