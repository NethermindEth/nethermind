import ExtractedImports
import Nethermind.Core.Crypto.Keccak.SpongeZkevm

/-! Contracts of `KeccakHash.Sponge`'s leaf callees on the zkEVM guest, with every guest flag off:
    the flag getters, `CanXorin` and `ReadLane`. Work in progress towards the `Sponge` gate; see
    `../../README.md`. -/

open CIL.Safety
open CIL (W32 W64)

namespace KeccakProof.SpongeZkevm.Gate

set_option maxRecDepth 100000
set_option pp.deepTerms true
set_option pp.maxSteps 100000000
set_option pp.proofs true

/-- A formed reference has a native-width offset. -/
theorem form_offset_lt {m : Memory} {r r' : Reference} (formed : form m r = .ok r') :
    r.offset < 2 ^ 64 := by
  unfold CIL.Safety.form at formed
  cases live : liveAllocation m r.allocation with
  | error e => simp [live, Bind.bind, Except.bind] at formed
  | ok a =>
    simp only [live, Bind.bind, Except.bind] at formed
    split at formed
    · rename_i valid
      simp only [validPosition, Bool.and_eq_true, decide_eq_true_eq] at valid
      exact valid.1
    · simp at formed

/-- Byte-pointer arithmetic `r + offset` lands on `r + d` when both ends are formed. -/
theorem add_word {m : Memory} {r : Reference} {d : Nat} {offset : BitVec 64}
    (formed : form m r = .ok r)
    (target : form m { r with offset := r.offset + d } = .ok { r with offset := r.offset + d })
    (value : offset.toNat = d) :
    add m r 1 offset = .ok { r with offset := r.offset + d } := by
  have fits := form_offset_lt target
  have sum : (BitVec.ofNat 64 r.offset + BitVec.ofNat 64 1 * offset).toNat = r.offset + d := by
    simp only at fits
    simp only [BitVec.toNat_add, BitVec.toNat_mul, BitVec.toNat_ofNat, value]
    have : d < 2 ^ 64 := by omega
    rw [Nat.mod_eq_of_lt (by omega : (1 : Nat) < 2 ^ 64), Nat.one_mul, Nat.mod_eq_of_lt this,
      Nat.mod_eq_of_lt (by omega : r.offset < 2 ^ 64), Nat.mod_eq_of_lt fits]
  simp only [add, formed, sum, Bind.bind, Except.bind]
  exact target

/-- The word `ReadLane` loads, as a pointer sum and an 8-byte read. -/
theorem lane_facts {memory : Memory} {data : Reference} {length index : Nat}
    (valid : ValidCall memory [⟨data, length⟩] []) (inside : 8 * index + 8 ≤ length) :
    add memory data 1 (BitVec.ofInt 64 (BitVec.ofNat 64 index * 8#64).toInt) =
      .ok { data with offset := data.offset + 8 * index } ∧
    read memory { data with offset := data.offset + 8 * index } 8 1 =
      .ok (numberBytes (ArgumentView.word ⟨data, length⟩ memory (8 * index)).toNat 8) := by
  have target := valid.input_offset_formed ⟨data, length⟩ (by simp) (8 * index) (by simp only; omega)
  have formed := valid.input_offset_formed ⟨data, length⟩ (by simp) 0 (by simp only; omega)
  simp only [Nat.add_zero] at formed target
  have fits := form_offset_lt target
  rw [BitVec.ofInt_toInt]
  refine ⟨add_word formed target ?_, valid.input_word_read ⟨data, length⟩ (by simp) (8 * index) inside⟩
  simp only [BitVec.toNat_mul, BitVec.toNat_ofNat]
  simp only at fits
  rw [Nat.mod_eq_of_lt (by omega : index < 2 ^ 64)]
  omega

#print axioms add_word
#print axioms lane_facts

bind_method strictAlignment strictAlignmentBody :=
  "System.Boolean Nethermind.Core.Extensions.StrictAlignmentFlag::get_IsActive()"

/-- A guest flag that is off: returns `false`, writes nothing. -/
def flagOff : MethodContract Unit where
  args _ := []
  pre _ _ := True
  footprint _ := []
  post _ initial final values := final = initial ∧ values = [.scalar (.i32 0)]

theorem strictAlignment_holds : flagOff.Holds Extracted.program strictAlignment := by
  rintro ⟨⟩ memory -
  cil_contract_steps []
  exact ⟨Confined.refl _ _, _, rfl, rfl, rfl⟩
#print axioms strictAlignment_holds

bind_method airbender airbenderBody := "System.Boolean Nethermind.Core.AirbenderFlag::get_IsActive()"

theorem airbender_holds : flagOff.Holds Extracted.program airbender := by
  rintro ⟨⟩ memory -
  cil_contract_steps []
  exact ⟨Confined.refl _ _, _, rfl, rfl, rfl⟩
#print axioms airbender_holds

bind_method readLane readLaneBody :=
  "System.UInt64 Nethermind.Core.Crypto.KeccakHash::ReadLane(System.Byte*,System.UIntPtr)"

/-- `ReadLane(data, index)`: the little-endian word at byte `8 * index` of the `length` readable
    bytes at `data`. -/
def readLaneContract : MethodContract (Reference × Nat × Nat) where
  args x := [.reference (.address x.1), .scalar (.i64 (BitVec.ofNat 64 x.2.2))]
  pre x m := 8 * x.2.2 + 8 ≤ x.2.1 ∧ ValidCall m [⟨x.1, x.2.1⟩] []
  footprint _ := []
  post x initial final values := final = initial ∧
    values = [.scalar (.i64 (ArgumentView.word ⟨x.1, x.2.1⟩ initial (8 * x.2.2)))]

theorem readLane_holds : readLaneContract.Holds Extracted.program readLane := by
  rintro ⟨data, length, index⟩ memory ⟨inside, valid⟩
  dsimp only at inside valid
  obtain ⟨added, loaded⟩ := lane_facts valid inside
  cil_contract_steps [strictAlignment_holds, airbender_holds, flagOff, added, loaded]
  exact ⟨Confined.refl _ _, _, rfl, rfl, rfl⟩
#print axioms readLane_holds

bind_method openVm openVmBody := "System.Boolean Nethermind.Core.OpenVmFlag::get_IsActive()"
bind_method sp1 sp1Body := "System.Boolean Nethermind.Core.Sp1Flag::get_IsActive()"
bind_method zisk ziskBody := "System.Boolean Nethermind.Core.ZiskFlag::get_IsActive()"

theorem openVm_holds : flagOff.Holds Extracted.program openVm := by
  rintro ⟨⟩ memory -
  cil_contract_steps []
  exact ⟨Confined.refl _ _, _, rfl, rfl, rfl⟩
#print axioms openVm_holds

theorem sp1_holds : flagOff.Holds Extracted.program sp1 := by
  rintro ⟨⟩ memory -
  cil_contract_steps []
  exact ⟨Confined.refl _ _, _, rfl, rfl, rfl⟩
#print axioms sp1_holds

theorem zisk_holds : flagOff.Holds Extracted.program zisk := by
  rintro ⟨⟩ memory -
  cil_contract_steps []
  exact ⟨Confined.refl _ _, _, rfl, rfl, rfl⟩
#print axioms zisk_holds

bind_method canXorin canXorinBody :=
  "System.Boolean Nethermind.Core.Crypto.KeccakHash::CanXorin(System.Byte*)"

/-- `CanXorin(data)` is `false` with OpenVM off, whatever `data` is. -/
def canXorinContract : MethodContract Reference where
  args data := [.reference (.address data)]
  pre data m := form m data = .ok data
  footprint _ := []
  post _ initial final values := final = initial ∧ values = [.scalar (.i32 0)]

theorem canXorin_holds : canXorinContract.Holds Extracted.program canXorin := by
  rintro data memory formed
  dsimp only [canXorinContract] at formed ⊢
  cil_contract_steps [openVm_holds, flagOff, formed]
  exact ⟨Confined.refl _ _, _, rfl, rfl, rfl⟩
#print axioms canXorin_holds

/-- The 25 lanes `xs` at `state`, each writable. -/
def LaneState (m : Memory) (state : Reference) (xs : List (BitVec 64)) : Prop :=
  xs.length = 25 ∧ Contents m state 8 xs ∧ Writable m state 8 0 25

/-- The state's first lane forms. -/
theorem LaneState.form {m : Memory} {state : Reference} {xs : List (BitVec 64)}
    (lanes : LaneState m state xs) : CIL.Safety.form m state = .ok state := by
  have ready := lanes.2.2 0 (by decide)
  simp only [Reference.element, Nat.mul_zero, Nat.add_zero] at ready
  exact access_reference_valid _ _ _ _ _ ready

end KeccakProof.SpongeZkevm.Gate
