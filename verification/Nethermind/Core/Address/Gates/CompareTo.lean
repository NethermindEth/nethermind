import Extracted
import CIL.Verification
import CIL.Safety.MethodContract
import CIL.Safety.SymbolicExecution
import CIL.Safety.ObjectFields
import CIL.Safety.ObjectSteps
import CIL.Safety.LoopScaffold
import CIL.Safety.LocalSnapshotSteps
import Nethermind.Core.Address.Compare

/-!
# `Address.CompareTo(Address)`

`CompareTo` reads each address's 20 bytes through `FirstByte`, a read-only reference to the start
of the `ValueAddress` the object holds, as two 8-byte and one 4-byte unaligned load, reverses each
to big-endian and compares the words in turn. An address is described in memory by the field
storage its object points at and the bytes there; the theorem proves the result is
`addressCompare` of the two addresses, so `CompareTo` orders addresses by EthLib's `addressKey`.
-/

open CIL.Safety
open CIL (W32 W64)
open EthLib.Base

namespace AddressProof.CompareTo

set_option maxRecDepth 100000
set_option pp.deepTerms true
set_option pp.maxSteps 100000000
set_option pp.proofs true

/-- The class identity of `Nethermind.Core.Address`. -/
def addressType : CIL.Extraction.TypeExpr :=
  .object "Nethermind.Core, Version=2.4.0.0, Culture=neutral, PublicKeyToken=null"
    "Nethermind.Core.Address"

/-! ## Byte order -/

/-- One step of `reverseBytes`: the result so far moves up a byte and takes byte `i` of `x`. -/
def reverseStep {w : Nat} (x result : BitVec w) (i : Nat) : BitVec w :=
  (result <<< 8) ||| ((x >>> (8 * i)) &&& 255)

theorem reverseStep_toNat {w : Nat} (x r : BitVec w) (i : Nat) (wide : 8 ≤ w)
    (room : r.toNat * 256 < 2 ^ w) :
    (reverseStep x r i).toNat = r.toNat * 256 + x.toNat / 2 ^ (8 * i) % 256 := by
  have mask : (255 : BitVec w).toNat = 2 ^ 8 - 1 := by
    show (BitVec.ofNat w 255).toNat = 2 ^ 8 - 1
    rw [BitVec.toNat_ofNat]
    have := Nat.pow_le_pow_right (by decide : 0 < 2) wide
    exact Nat.mod_eq_of_lt (by omega)
  have shifted : (r <<< 8).toNat = r.toNat * 256 := by
    rw [BitVec.toNat_shiftLeft, Nat.shiftLeft_eq]
    exact Nat.mod_eq_of_lt room
  have low : ((x >>> (8 * i)) &&& 255).toNat = x.toNat / 2 ^ (8 * i) % 256 := by
    rw [BitVec.toNat_and, BitVec.toNat_ushiftRight, mask, Nat.and_two_pow_sub_one_eq_mod,
      Nat.shiftRight_eq_div_pow]
  have lt : x.toNat / 2 ^ (8 * i) % 256 < 2 ^ 8 := Nat.mod_lt _ (by decide)
  have joined := Nat.shiftLeft_add_eq_or_of_lt lt r.toNat
  rw [Nat.shiftLeft_eq] at joined
  simp only [reverseStep]
  rw [BitVec.toNat_or, shifted, low]
  exact joined.symm

/-- The little-endian number of a byte list is below `256 ^ length`. -/
theorem byteNumber_lt (us : List UInt8) :
    byteNumber (us.map UInt8.toBitVec) < 256 ^ us.length := by
  induction us with
  | nil => simp [byteNumber]
  | cons u rest ih =>
    have digit : u.toBitVec.toNat < 256 := by
      rw [UInt8.toNat_toBitVec]; exact u.toNat_lt
    simp only [List.map_cons, byteNumber, List.foldr_cons] at ih ⊢
    rw [List.length_cons, Nat.pow_succ]
    omega

/-- Byte `k` of the little-endian number of a byte list is the list's `k`-th byte. -/
theorem byteNumber_digit (us : List UInt8) (k : Nat) (inside : k < us.length) :
    byteNumber (us.map UInt8.toBitVec) / 256 ^ k % 256 = us[k].toNat := by
  induction us generalizing k with
  | nil => simp at inside
  | cons u rest ih =>
    have digit : u.toBitVec.toNat < 256 := by
      rw [UInt8.toNat_toBitVec]; exact u.toNat_lt
    have shape : byteNumber ((u :: rest).map UInt8.toBitVec) =
        u.toBitVec.toNat + 256 * byteNumber (rest.map UInt8.toBitVec) := rfl
    rw [shape]
    cases k with
    | zero =>
      simp only [Nat.pow_zero, Nat.div_one, List.getElem_cons_zero]
      rw [← UInt8.toNat_toBitVec]
      omega
    | succ k =>
      simp only [List.getElem_cons_succ]
      rw [Nat.pow_succ, Nat.mul_comm (256 ^ k) 256, ← Nat.div_div_eq_div_mul,
        show (u.toBitVec.toNat + 256 * byteNumber (rest.map UInt8.toBitVec)) / 256 =
          byteNumber (rest.map UInt8.toBitVec) by omega]
      exact ih k (by simp at inside; omega)

theorem two_pow_bytes (n : Nat) : (2 : Nat) ^ (8 * n) = 256 ^ n := by
  rw [Nat.pow_mul]

/-- After `k` steps, `reverseBytes` holds the first `k` bytes read big-endian. -/
theorem reverse_prefix (us : List UInt8) (w : Nat) (width : w = 8 * us.length) :
    ∀ k, k ≤ us.length →
      ((List.range k).foldl (reverseStep (BitVec.ofNat w (byteNumber (us.map UInt8.toBitVec))))
        0).toNat = ByteOrder.ofBE (us.take k)
  | 0, _ => by simp
  | k + 1, within => by
    have previous := reverse_prefix us w width k (by omega)
    have prefixBound : ByteOrder.ofBE (us.take k) < 256 ^ k := by
      have bound := ByteOrder.ofBE_lt (us.take k)
      rwa [List.length_take, Nat.min_eq_left (by omega)] at bound
    have capacity : 256 ^ k * 256 ≤ 2 ^ w := by
      rw [width, two_pow_bytes, ← Nat.pow_succ]
      exact Nat.pow_le_pow_right (by decide) within
    have wide : 8 ≤ w := by omega
    have number : (BitVec.ofNat w (byteNumber (us.map UInt8.toBitVec))).toNat =
        byteNumber (us.map UInt8.toBitVec) := by
      rw [BitVec.toNat_ofNat]
      apply Nat.mod_eq_of_lt
      have bound := byteNumber_lt us
      rw [width, two_pow_bytes]
      exact bound
    have step := reverseStep_toNat (BitVec.ofNat w (byteNumber (us.map UInt8.toBitVec)))
      ((List.range k).foldl (reverseStep (BitVec.ofNat w (byteNumber (us.map UInt8.toBitVec))))
        0) k wide (by rw [previous]; omega)
    rw [previous, number, two_pow_bytes, byteNumber_digit us k (by omega)] at step
    rw [List.range_succ, List.foldl_append, List.foldl_cons, List.foldl_nil, step,
      ← List.take_append_getElem (by omega : k < us.length), ByteOrder.ofBE_append_singleton]
    omega

/-- `ReverseEndianness` of a little-endian load is the bytes read big-endian. -/
theorem reverse_ofBE (us : List UInt8) (w : Nat) (width : w = 8 * us.length) :
    (CIL.reverseBytes (BitVec.ofNat w (byteNumber (us.map UInt8.toBitVec)))).toNat =
      ByteOrder.ofBE us := by
  have whole := reverse_prefix us w width us.length (Nat.le_refl _)
  rw [List.take_length] at whole
  have steps : w / 8 = us.length := by omega
  show ((List.range (w / 8)).foldl
    (reverseStep (BitVec.ofNat w (byteNumber (us.map UInt8.toBitVec)))) 0).toNat = _
  rw [steps]
  exact whole

/-- The first word `CompareTo` reverses, in the form the walk leaves it. -/
theorem word0_ofBE (a : Address) :
    (CIL.reverseBytes (BitVec.ofNat 64
      (byteNumber ((a.toList.map UInt8.toBitVec).take 8)))).toNat =
      ByteOrder.ofBE (a.toList.take 8) := by
  rw [← List.map_take]
  exact reverse_ofBE _ 64 (by simp)

/-- The second word `CompareTo` reverses, in the form the walk leaves it. -/
theorem word1_ofBE (a : Address) :
    (CIL.reverseBytes (BitVec.ofNat 64
      (byteNumber (((a.toList.map UInt8.toBitVec).drop 8).take 8)))).toNat =
      ByteOrder.ofBE ((a.toList.drop 8).take 8) := by
  rw [← List.map_drop, ← List.map_take]
  exact reverse_ofBE _ 64 (by simp)

/-- The last word `CompareTo` reverses, in the form the walk leaves it. -/
theorem word2_ofBE (a : Address) :
    (CIL.reverseBytes (BitVec.ofNat 32
      (byteNumber ((a.toList.map UInt8.toBitVec).drop 16)))).toNat =
      ByteOrder.ofBE (a.toList.drop 16) := by
  rw [← List.map_drop]
  exact reverse_ofBE _ 32 (by simp)

/-! ## Memory facts -/

/-- A read names an allocation already issued. -/
theorem read_old {m : Memory} {r : Reference} {width alignment : Nat} {bytes : List (BitVec 8)}
    (formed : m.WellFormed) (loaded : read m r width alignment = .ok bytes) :
    r.allocation < m.nextIdentity := by
  obtain ⟨allocation, ready⟩ := access_requirements (read_access loaded)
  exact (formed.allocations _ _ ready.present).1

theorem objectFieldAddress_below {watermark : Nat} {before after : Memory}
    (kept : MemoryBelow watermark before after) {object : Reference}
    (old : object.allocation < watermark) (owner : CIL.Extraction.TypeExpr) (offset : Nat) :
    objectFieldAddress after (.address object) owner offset =
      objectFieldAddress before (.address object) owner offset := by
  simp only [objectFieldAddress, liveAllocation, add, form, kept.allocations _ old]

theorem fieldStorage_below {before after : Memory} (formed : before.WellFormed)
    (kept : MemoryBelow before.nextIdentity before after) {field : Reference}
    (old : field.allocation < before.nextIdentity) (size : Nat) :
    fieldStorage after field size = fieldStorage before field size := by
  simp only [fieldStorage, kept.access field old, kept.slots _ old]
  split
  · rename_i storage stored
    have storageOld := formed.slots _ _ _ stored
    simp only [liveAllocation, form, kept.allocations _ storageOld]
  · rfl

/-- A struct-typed class field that yields its storage is readable at its slot. -/
theorem fieldStorage_access {memory : Memory} {field storage : Reference} {size : Nat}
    (found : fieldStorage memory field size = .ok storage) :
    access memory field CIL.objectFieldSlot ordinaryAccessAlignment false = .ok () := by
  unfold fieldStorage at found
  cases checked : checkedAt (.address field) CIL.objectFieldSlot
      (access memory field CIL.objectFieldSlot ordinaryAccessAlignment false) with
  | error fault => simp [checked, Bind.bind, Except.bind] at found
  | ok unit =>
    cases unit
    exact checkedAt_ok checked

/-- `address`'s object holds its 20 bytes in a `ValueAddress` of its own, at `storage`. -/
structure AddressAt (memory : Memory) (object : Reference) (address : Address)
    (field : Reference) (storage : Nat) : Prop where
  live : LiveObject memory object
  fieldAt : objectFieldAddress memory (.address object) addressType 0 = .ok field
  storageAt : fieldStorage memory field 20 = .ok ⟨storage, 0⟩
  loaded : read memory ⟨storage, 0⟩ 20 1 = .ok (address.toList.map UInt8.toBitVec)

theorem AddressAt.below {memory after : Memory} {object : Reference} {address : Address}
    {field : Reference} {storage : Nat} (formed : memory.WellFormed)
    (at_ : AddressAt memory object address field storage)
    (kept : MemoryBelow memory.nextIdentity memory after)
    (grows : memory.nextIdentity ≤ after.nextIdentity) :
    AddressAt after object address field storage := by
  have fieldOld : field.allocation < memory.nextIdentity := by
    obtain ⟨allocation, ready⟩ := access_requirements (fieldStorage_access at_.storageAt)
    exact (formed.allocations _ _ ready.present).1
  exact {
    live := at_.live.after_below kept at_.live.old grows
    fieldAt := by rw [objectFieldAddress_below kept at_.live.old]; exact at_.fieldAt
    storageAt := by rw [fieldStorage_below formed kept fieldOld]; exact at_.storageAt
    loaded := by
      rw [kept.read _ (read_old formed at_.loaded)]; exact at_.loaded }

/-! ## `FirstByte` -/

/-- `FirstByte` of `address`'s object returns a read-only reference to the start of its bytes and
    changes nothing. -/
def firstByteContract : MethodContract (Reference × Address × Reference × Nat) where
  args := fun (object, _, _, _) => [.object (.address object)]
  pre := fun (object, address, field, storage) memory =>
    memory.WellFormed ∧ AddressAt memory object address field storage
  footprint := fun _ => []
  post := fun (_, _, _, storage) initial final values =>
    final = initial ∧ values = [.readOnlyReference (.address ⟨storage, 0⟩)]

theorem firstByte_holds : firstByteContract.Holds Extracted.program 1 := by
  rintro ⟨object, address, field, storage⟩ memory ⟨formed, at_⟩
  have storageFormed : form memory ⟨storage, 0⟩ = .ok ⟨storage, 0⟩ :=
    read_reference_valid _ _ _ _ _ at_.loaded
  have start : add memory ⟨storage, 0⟩ 1 (BitVec.ofNat 64 0) = .ok ⟨storage, 0⟩ := by
    simp [add, storageFormed, Bind.bind, Except.bind]
  have viewed : SpanView.validate ⟨.address ⟨storage, 0⟩, 20, 1, false⟩ memory = .ok () :=
    SpanView.validate_of_read (length := 20) (width := 1) (alignment := 1) formed
      (by simpa only [Nat.mul_one] using at_.loaded) (by decide) (by decide)
  have objectFormed := at_.live.formed
  have fieldAt := at_.fieldAt
  have storageAt := at_.storageAt
  have structAt : classStructAddress addressType 0 20 [.object (.address object)] memory =
      .ok (memory, [.reference (.address ⟨storage, 0⟩)]) := by
    simp [classStructAddress, fieldAt, storageAt, Bind.bind, Except.bind, Pure.pure,
      Except.pure]
  have stepField : ∀ (pc : Nat) (args : List Value) (frame : Frame) (rest : List Value),
      step Extracted.method1 (.ldflda Extracted.fieldRef0) pc args frame
        (.object (.address object) :: rest) memory =
        .ok (.next (pc + 1) (.reference (.address ⟨storage, 0⟩) :: rest) frame memory) := by
    intro pc args frame rest
    have own : Extracted.fieldRef0.owner = addressType := rfl
    have fieldOwner : objectFieldAddress memory (.address object) Extracted.fieldRef0.owner 0 =
        .ok field := fieldAt
    first
      | (rw [step_ldflda_struct_class_eq (body := Extracted.method1) (pc := pc) (args := args)
            (frame := frame) (memory := memory) Extracted.fieldRef0 0 20
            (by first | (simp only [cil_code]; done) | (simp [cil_code]; done) | rfl | decide)
            (.address object) rest, own]
         simp [classStructAddress, fieldAt, storageAt, Bind.bind, Except.bind, Pure.pure,
           Except.pure])
      | (simp [step_ldflda_eq, unspecifiedOperands, Value.hasUnspecified, fieldReference,
            cil_code, classStructAddress, fieldOwner, storageAt, Bind.bind, Except.bind,
            Pure.pure, Except.pure])
      | (simp [step_ldflda_eq, unspecifiedOperands, Value.hasUnspecified, fieldReference,
            cil_code, own, classStructAddress, fieldAt, storageAt, Bind.bind, Except.bind,
            Pure.pure, Except.pure])
  cil_contract_steps [objectFormed, fieldAt, storageAt, structAt, storageFormed, start, viewed,
    addressType]
  all_goals first
    | exact MethodContract.Holds.returns (c := firstByteContract) (Confined.refl _ _) ⟨rfl, rfl⟩
    | (refine run_next_exists (fun result returned => Confined [] memory result ∧
          firstByteContract.Returns (object, address, field, storage) memory result returned)
          Extracted.program_method1 Extracted.method1_instruction1 (stepField _ _ _ _) ?_
       dsimp only
       cil_contract_steps [objectFormed, fieldAt, storageAt, structAt, storageFormed, start,
         viewed, addressType]
       all_goals
         exact MethodContract.Holds.returns (c := firstByteContract)
           (Confined.refl _ _) ⟨rfl, rfl⟩)

#print axioms firstByte_holds

/-- `FirstByte` of `address`'s object, as an invocation that leaves memory as it was. -/
theorem firstByte_invoke {memory : Memory} {object : Reference} {address : Address}
    {field : Reference} {storage : Nat} (formed : memory.WellFormed)
    (at_ : AddressAt memory object address field storage) :
    ∃ fuel, invoke Extracted.program fuel 1 [.object (.address object)] memory =
      .ok (memory, [.readOnlyReference (.address ⟨storage, 0⟩)]) := by
  obtain ⟨final, values, call⟩ :=
    firstByte_holds.result (object, address, field, storage) ⟨formed, at_⟩
  obtain ⟨same, rfl⟩ := call.post
  subst same
  exact call.invoked

/-! ## `CompareTo` -/

/-- `CompareTo` of two live addresses. -/
def contract : MethodContract
    (Reference × Reference × Address × Address × Reference × Nat × Reference × Nat) W32 where
  args := fun (self, other, _) => [.object (.address self), .object (.address other)]
  results := fun result => [.scalar (.i32 result)]
  pre := fun (self, other, a, b, selfField, selfStorage, otherField, otherStorage) memory =>
    memory.WellFormed ∧ AddressAt memory self a selfField selfStorage ∧
      AddressAt memory other b otherField otherStorage
  footprint := fun _ => []
  post := fun (_, _, a, b, _) _ _ result => result = addressCompare a b

bind_entry entry (initial : Memory) (subject other : Reference) (formed : initial.WellFormed) :=
  Extracted.method0 with [.object (.address subject), .object (.address other)]
    from initial allocating formed

/-- The words `CompareTo` loads from an address's bytes at `storage`. -/
theorem words_loaded {memory : Memory} {object : Reference} {address : Address}
    {field : Reference} {storage : Nat} (formed : memory.WellFormed)
    (at_ : AddressAt memory object address field storage) :
    read memory ⟨storage, 0⟩ 8 1 = .ok ((address.toList.take 8).map UInt8.toBitVec) ∧
      read memory ⟨storage, 8⟩ 8 1 =
        .ok (((address.toList.drop 8).take 8).map UInt8.toBitVec) ∧
      read memory ⟨storage, 16⟩ 4 1 = .ok ((address.toList.drop 16).map UInt8.toBitVec) := by
  refine ⟨?_, ?_, ?_⟩
  · rw [List.map_take]
    simpa only [List.drop_zero, Nat.add_zero] using
      read_slice_bytes formed at_.loaded 0 8 (by decide) (by decide)
  · rw [List.map_take, List.map_drop]
    simpa only [Nat.zero_add] using
      read_slice_bytes formed at_.loaded 8 8 (by decide) (by decide)
  · have third := read_slice_bytes formed at_.loaded 16 4 (by decide) (by decide)
    rw [List.take_of_length_le (by simp)] at third
    rw [List.map_drop]
    simpa only [Nat.zero_add] using third

/-- `Unsafe.Add` of `k` bytes from the start of a storage allocation, when both ends are formed. -/
theorem add_of_formed {memory : Memory} {storage k : Nat}
    (zero : form memory ⟨storage, 0⟩ = .ok ⟨storage, 0⟩)
    (target : form memory ⟨storage, k⟩ = .ok ⟨storage, k⟩) (offset : BitVec 32)
    (lands : (BitVec.ofNat 64 0 + BitVec.ofNat 64 1 * BitVec.ofInt 64 offset.toInt).toNat = k) :
    add memory ⟨storage, 0⟩ 1 (BitVec.ofInt 64 offset.toInt) = .ok ⟨storage, k⟩ := by
  unfold add
  rw [zero]
  show form memory ⟨storage,
    (BitVec.ofNat 64 0 + BitVec.ofNat 64 1 * BitVec.ofInt 64 offset.toInt).toNat⟩ = _
  rw [lands]
  exact target

set_option hygiene false in
/-- One walk of `CompareTo` from the current pc with the facts `correctness` names. -/
local macro "compare_walk" : tactic => `(tactic| (
  have selfAdd8 := add_of_formed selfFormed0 selfFormed8 8 offset8
  have selfAdd16 := add_of_formed selfFormed0 selfFormed16 16 offset16
  have otherAdd8 := add_of_formed otherFormed0 otherFormed8 8 offset8
  have otherAdd16 := add_of_formed otherFormed0 otherFormed16 16 offset16
  first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›)
      [enter.setup, selfObject, otherObject, selfObjectEntered, otherObjectEntered, selfCall,
      otherCall, offset8, offset16, selfWord0, selfWord1, selfWord2, otherWord0, otherWord1,
      otherWord2, selfFormed0, selfFormed8, selfFormed16, otherFormed0, otherFormed8,
      otherFormed16, selfAdd8, selfAdd16, otherAdd8, otherAdd16, CIL.Safety.add]
    | cil_contract_steps (snapshots := frame.snapshots)
      [enter.setup, selfObject, otherObject, selfObjectEntered, otherObjectEntered, selfCall,
      otherCall, offset8, offset16, selfWord0, selfWord1, selfWord2, otherWord0, otherWord1,
      otherWord2, selfFormed0, selfFormed8, selfFormed16, otherFormed0, otherFormed8,
      otherFormed16, selfAdd8, selfAdd16, otherAdd8, otherAdd16, CIL.Safety.add]))

theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨self, other, a, b, selfField, selfStorage, otherField, otherStorage⟩ memory
    ⟨formed, selfAt, otherAt⟩
  obtain ⟨h2, h3, h4, h5, entered, enter⟩ := entry.checked memory self other formed
  have frame := enter.frame []
  have kept := enter.entryMemory.kept
  have grown := enter.entryMemory.grown
  have enteredFormed := enter.entryMemory.wellFormed
  have selfEntered := selfAt.below formed kept grown
  have otherEntered := otherAt.below formed kept grown
  have selfCall := firstByte_invoke enteredFormed selfEntered
  have otherCall := firstByte_invoke enteredFormed otherEntered
  obtain ⟨selfWord0, selfWord1, selfWord2⟩ := words_loaded enteredFormed selfEntered
  obtain ⟨otherWord0, otherWord1, otherWord2⟩ := words_loaded enteredFormed otherEntered
  have selfOld : selfStorage < memory.nextIdentity := read_old formed selfAt.loaded
  have otherOld : otherStorage < memory.nextIdentity := read_old formed otherAt.loaded
  have selfFormed0 := read_reference_valid _ _ _ _ _ selfWord0
  have selfFormed8 := read_reference_valid _ _ _ _ _ selfWord1
  have selfFormed16 := read_reference_valid _ _ _ _ _ selfWord2
  have otherFormed0 := read_reference_valid _ _ _ _ _ otherWord0
  have otherFormed8 := read_reference_valid _ _ _ _ _ otherWord1
  have otherFormed16 := read_reference_valid _ _ _ _ _ otherWord2
  have offset8 : (BitVec.ofNat 64 0 + BitVec.ofNat 64 1 *
      BitVec.ofInt 64 (8 : BitVec 32).toInt).toNat = 8 := by decide
  have offset16 : (BitVec.ofNat 64 0 + BitVec.ofNat 64 1 *
      BitVec.ofInt 64 (16 : BitVec 32).toInt).toNat = 16 := by decide
  have selfObject := selfAt.live.formed
  have otherObject := otherAt.live.formed
  have selfObjectEntered := selfEntered.live.formed
  have otherObjectEntered := otherEntered.live.formed
  dsimp only [contract]
  cil_contract_steps (snapshots := frame.snapshots)
    [enter.setup, selfObject, otherObject, selfObjectEntered, otherObjectEntered, selfCall,
      otherCall, offset8, offset16, selfWord0, selfWord1, selfWord2, otherWord0, otherWord1,
      otherWord2, selfFormed0, selfFormed8,
      selfFormed16, otherFormed0, otherFormed8, otherFormed16, CIL.Safety.add]
  all_goals (repeat (first
    | (show Exists _
       compare_walk)
    | (split <;> (show Exists _; compare_walk))))
  all_goals first
    | (try dsimp only
       try simp only [addressCompare, compareWords, words]
       try simp only [BitVec.toNat_eq, BitVec.lt_def, ne_eq, word0_ofBE, word1_ofBE, word2_ofBE]
         at *
       repeat' split
       all_goals first | rfl | decide | (exfalso; omega) | omega
       done)
    | (show Exists _
       have selfAdd8 := add_of_formed selfFormed0 selfFormed8 8 offset8
       have otherAdd8 := add_of_formed otherFormed0 otherFormed8 8 offset8
       cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›)
         [enter.setup, selfObject, otherObject, selfObjectEntered, otherObjectEntered, offset8,
           offset16, selfWord0, selfWord1, selfWord2, otherWord0, otherWord1, otherWord2,
           selfFormed0, selfFormed8, selfFormed16, otherFormed0, otherFormed8, otherFormed16,
           selfAdd8, otherAdd8, CIL.Safety.add])

#print axioms correctness

end AddressProof.CompareTo
