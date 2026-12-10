import Nethermind.Evm.GasPolicy.Model
import Nethermind.Evm.GasPolicy.Words
import CIL.Safety.FixtureMemory

/-! The `EthereumGasPolicy` fields of a by-reference argument, as the gates read them. -/

namespace GasPolicyProof
open CIL.Safety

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

/-- The stepper names the fields at 32 and 40 by their index among the seven words. -/
theorem offset4 : 8 * ((4 : Fin 7) : Nat) = 32 := rfl
theorem offset5 : 8 * ((5 : Fin 7) : Nat) = 40 := rfl
theorem offset6 : 8 * ((6 : Fin 7) : Nat) = 48 := rfl

/-- Two `EthereumGasPolicy` references that share no byte. -/
def Disjoint56 (p c : CIL.Safety.Reference) : Prop :=
  p.allocation ≠ c.allocation ∨ p.offset + 56 ≤ c.offset ∨ c.offset + 56 ≤ p.offset

/-- A caller memory holding two zeroed 56-byte policies, as separate allocations. -/
def policies : Memory := fixtureMemory 56 [[], []]

/-- The gates' one-policy precondition is satisfiable with the shared state pool:
    `IndependentStatePool` (byte 49) clear. -/
theorem sharedPool_satisfiable :
    ValidCall policies [⟨fixtureRef 0, 56⟩] [⟨fixtureRef 0, 56⟩] ∧
      List.take 1 (List.drop 49 ((⟨fixtureRef 0, 56⟩ : ArgumentView).bytes policies)) = [0] :=
  ⟨fixtureMemory_validCall 56 _ _ _, rfl⟩

/-- The gates' two-policy precondition is satisfiable: a parent and a child in separate frames. -/
theorem disjoint_satisfiable :
    ValidCall policies [⟨fixtureRef 0, 56⟩, ⟨fixtureRef 1, 56⟩] [⟨fixtureRef 0, 56⟩] ∧
      Disjoint56 (fixtureRef 0) (fixtureRef 1) :=
  ⟨fixtureMemory_validCall 56 _ _ _, .inl (by decide)⟩

/-- A child policy disjoint from its parent lies apart from each of the parent's words. -/
theorem Disjoint56.apartAt {p c : CIL.Safety.Reference} (apart : Disjoint56 p c) (k : Nat)
    (_ : k + 8 ≤ 56) : c.allocation ≠ p.allocation ∨ c.offset + 56 ≤ p.offset + k ∨
      p.offset + k + 8 ≤ c.offset := by
  rcases apart with h | h | h
  · exact Or.inl (Ne.symm h)
  · exact Or.inr (Or.inr (by omega))
  · exact Or.inr (Or.inl (by omega))

end GasPolicyProof
