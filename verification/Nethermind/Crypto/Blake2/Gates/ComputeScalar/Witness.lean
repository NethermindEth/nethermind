import Nethermind.Crypto.Blake2.Gates.ComputeScalar.Entry

/-! The precondition of `contract` is satisfiable: a caller memory with an 88-byte state and a
    128-byte block meets it. Written by hand, unlike the generated modules beside it. -/

open CIL.Safety

namespace Blake2Proof.ComputeScalar.Witness

/-- Two caller allocations of initialized zeros: an 88-byte state (id 0) and a 128-byte block
    (id 1), both readable and writable. -/
def sample : Memory := {
  allocations := fun id =>
    if id = 0 then some ⟨.callerStack, ⟨88, 1, []⟩, true, [88]⟩
    else if id = 1 then some ⟨.callerStack, ⟨128, 1, []⟩, true, [128]⟩ else none
  cells := fun _ _ => ⟨0, true⟩
  views := [⟨0, 0, 88, true, true⟩, ⟨1, 0, 128, true, true⟩]
  nextIdentity := 2 }

/-- The state `sh`: the whole of allocation 0. -/
def sh : Reference := ⟨0, 0⟩

/-- The block `m`: the whole of allocation 1. -/
def msg : Reference := ⟨1, 0⟩

/-- Well-formed: both views lie inside their allocations. -/
theorem formed : sample.WellFormed := by
  refine {
    allocations := fun id allocation found => ?_
    views := fun view member => ?_
    slots := fun _ _ _ held => nomatch held
    pools := fun _ member => False.elim (List.not_mem_nil member) }
  · by_cases zero : id = 0
    · subst zero
      simp only [sample, ite_true, Option.some.injEq] at found
      subst found
      exact ⟨by decide, (allocation_valid_iff _).mp rfl⟩
    · by_cases one : id = 1
      · subst one
        simp [sample] at found
        subst found
        exact ⟨by decide, (allocation_valid_iff _).mp rfl⟩
      · simp [sample, zero, one] at found
  · simp only [sample, List.mem_cons, List.mem_nil_iff, or_false] at member
    rcases member with rfl | rfl <;> exact ⟨_, rfl, by decide⟩

/-- The caller passes a readable state and block, and a writable `sh[0..8)`. -/
theorem valid : ValidCall sample [⟨sh, 88⟩, ⟨msg, 128⟩] [⟨sh, 64⟩] := by
  refine ⟨formed, fun input member => ?_, fun output member => ?_⟩
  · simp only [List.mem_cons, List.mem_nil_iff, or_false] at member
    rcases member with rfl | rfl <;> exact ⟨_, rfl⟩
  · simp only [List.mem_singleton] at member
    subst member
    rfl

/-- Each of the 11 state words reads as zero. -/
theorem stateZero (i : Nat) (bound : i < 11) :
    read sample (sh.element 8 i) 8 1 = .ok (numberBytes 0 8) := by
  match i, bound with
  | 0, _ => rfl
  | 1, _ => rfl
  | 2, _ => rfl
  | 3, _ => rfl
  | 4, _ => rfl
  | 5, _ => rfl
  | 6, _ => rfl
  | 7, _ => rfl
  | 8, _ => rfl
  | 9, _ => rfl
  | 10, _ => rfl
  | _ + 11, bound => exact absurd bound (by omega)

/-- Each of the 16 block words reads as zero. -/
theorem blockZero (i : Nat) (bound : i < 16) :
    read sample (msg.element 8 i) 8 1 = .ok (numberBytes 0 8) := by
  match i, bound with
  | 0, _ => rfl
  | 1, _ => rfl
  | 2, _ => rfl
  | 3, _ => rfl
  | 4, _ => rfl
  | 5, _ => rfl
  | 6, _ => rfl
  | 7, _ => rfl
  | 8, _ => rfl
  | 9, _ => rfl
  | 10, _ => rfl
  | 11, _ => rfl
  | 12, _ => rfl
  | 13, _ => rfl
  | 14, _ => rfl
  | 15, _ => rfl
  | _ + 16, bound => exact absurd bound (by omega)

/-- The precondition holds: zero state and block, 12 rounds, not the final block. -/
example : contract.pre ⟨sh, msg, 12, Vector.replicate 8 0, Vector.replicate 16 0, 0, 0, false⟩ sample := by
  refine ⟨valid, fun index x found => ?_, fun index x found => ?_⟩
  · have bound : index < 11 := by simpa using (List.getElem?_eq_some_iff.mp found).1
    have zero : x = 0 := by
      have := List.mem_of_getElem? found
      simp [Blake2Proof.Compression.flagWord] at this
      exact this
    subst zero
    exact stateZero index bound
  · have bound : index < 16 := by simpa using (List.getElem?_eq_some_iff.mp found).1
    have zero : x = 0 := by
      have := List.mem_of_getElem? found
      simp at this
      exact this
    subst zero
    exact blockZero index bound

end Blake2Proof.ComputeScalar.Witness
