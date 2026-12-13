import Extracted
import CIL.Verification
import CIL.MethodIdentity
import CIL.StructuralLabels
import CIL.Safety.MethodContract
import CIL.Safety.SymbolicExecution
import CIL.Safety.ObjectFields
import CIL.Safety.LoopScaffold

/-!
# `AccountChangesDecoder.ContainsStorageChange`

`ContainsStorageChange(slots, key)` binary-searches an array of `ReadOnlySlotChanges`, sorted by
`Key`, for `key`, comparing through `UInt256.CompareTo`. Each element's `Key` is a `UInt256` held in
its own storage; a key is described by its 32 little-endian bytes, and its value is their
`byteNumber`. For a strictly ascending array the method returns 1 exactly when some element's key
equals `key`.
-/

open CIL.Safety
open CIL (W32 W64)

namespace BalProof.ContainsStorageChange

set_option maxRecDepth 100000
set_option pp.deepTerms true
set_option pp.maxSteps 100000000
set_option pp.proofs true

/-- The class identity of `Nethermind.Core.BlockAccessLists.ReadOnlySlotChanges`. -/
def slotChangesType : CIL.Extraction.TypeExpr :=
  .object "Nethermind.Core, Version=2.4.0.0, Culture=neutral, PublicKeyToken=null"
    "Nethermind.Core.BlockAccessLists.ReadOnlySlotChanges"

bind_method containsStorageChange body :=
  "System.Boolean Nethermind.Serialization.Rlp.Eip7928.AccountChangesDecoder::ContainsStorageChange(Nethermind.Core.BlockAccessLists.ReadOnlySlotChanges[],Nethermind.Int256.UInt256&)"
bind_callee compareTo compareBody :=
  "System.Int32 Nethermind.Int256.UInt256::CompareTo(Nethermind.Int256.UInt256&)" from body
bind_call compareSite := compareTo from body

/-! ## Numbers of byte lists -/

theorem byteNumber_append (a b : List (BitVec 8)) :
    byteNumber (a ++ b) = byteNumber a + 256 ^ a.length * byteNumber b := by
  induction a with
  | nil => simp [byteNumber]
  | cons x rest ih =>
    simp only [List.cons_append, List.length_cons, Nat.pow_succ]
    show x.toNat + 256 * byteNumber (rest ++ b) =
      x.toNat + 256 * byteNumber rest + 256 ^ rest.length * 256 * byteNumber b
    rw [ih, Nat.mul_add, Nat.add_assoc, Nat.mul_comm (256 ^ rest.length) 256, Nat.mul_assoc]

theorem byteNumber_lt (bytes : List (BitVec 8)) : byteNumber bytes < 256 ^ bytes.length := by
  induction bytes with
  | nil => simp [byteNumber]
  | cons x rest ih =>
    have digit : x.toNat < 256 := x.isLt
    show x.toNat + 256 * byteNumber rest < 256 ^ (rest.length + 1)
    rw [Nat.pow_succ]
    omega

/-- The four 64-bit words of a 32-byte number, least significant first. -/
def word (bytes : List (BitVec 8)) (i : Nat) : Nat := byteNumber ((bytes.drop (8 * i)).take 8)

theorem byteNumber_words (bytes : List (BitVec 8)) (length : bytes.length = 32) :
    byteNumber bytes = word bytes 0 + 2 ^ 64 * word bytes 1 + 2 ^ 128 * word bytes 2 +
      2 ^ 192 * word bytes 3 ∧ ∀ i, word bytes i < 2 ^ 64 := by
  have split (l : List (BitVec 8)) (n : Nat) (within : n ≤ l.length) :
      byteNumber l = byteNumber (l.take n) + 256 ^ n * byteNumber (l.drop n) := by
    have joined := byteNumber_append (l.take n) (l.drop n)
    rw [List.take_append_drop, List.length_take, Nat.min_eq_left within] at joined
    exact joined
  refine ⟨?_, fun i => ?_⟩
  · have s0 := split bytes 8 (by omega)
    have s1 := split (bytes.drop 8) 8 (by simp; omega)
    have s2 := split ((bytes.drop 8).drop 8) 8 (by simp; omega)
    have last : (((bytes.drop 8).drop 8).drop 8).take 8 = ((bytes.drop 8).drop 8).drop 8 :=
      List.take_of_length_le (by simp; omega)
    simp only [word, List.drop_drop, List.drop_zero, Nat.mul_zero, Nat.mul_one] at *
    rw [last] at *
    simp only [Nat.reducePow, Nat.reduceMul, Nat.reduceAdd] at *
    omega
  · have bound := byteNumber_lt ((bytes.drop (8 * i)).take 8)
    have short : ((bytes.drop (8 * i)).take 8).length ≤ 8 := by simp
    have grows := Nat.pow_le_pow_right (by decide : 0 < 256) short
    simp only [word]
    simp only [Nat.reducePow] at grows ⊢
    omega

/-- `UInt256.CompareTo`'s result on two numbers. -/
def compareNat (x y : Nat) : BitVec 32 := if x = y then 0 else if x < y then -1 else 1

/-! ## `UInt256.CompareTo` -/

/-- `x.CompareTo(in y)` of the 32-byte numbers at the starts of two storages. -/
def compareContract : MethodContract (Nat × Nat × List (BitVec 8) × List (BitVec 8)) W32 where
  args := fun (x, y, _, _) => [.reference (.address ⟨x, 0⟩), .reference (.address ⟨y, 0⟩)]
  results := fun result => [.scalar (.i32 result)]
  pre := fun (x, y, a, b) memory => memory.WellFormed ∧ a.length = 32 ∧ b.length = 32 ∧
    read memory ⟨x, 0⟩ 32 1 = .ok a ∧ read memory ⟨y, 0⟩ 32 1 = .ok b
  footprint := fun _ => []
  post := fun (_, _, a, b) _ _ result => result = compareNat (byteNumber a) (byteNumber b)

/-- The word reads `CompareTo` makes of a 32-byte number at `⟨id, 0⟩`. -/
theorem word_reads {memory : Memory} {id : Nat} {bytes : List (BitVec 8)}
    (formed : memory.WellFormed) (loaded : read memory ⟨id, 0⟩ 32 1 = .ok bytes) (i : Nat)
    (inside : i < 4) :
    read memory ⟨id, 8 * i⟩ 8 1 = .ok ((bytes.drop (8 * i)).take 8) := by
  simpa only [Nat.zero_add] using
    read_slice_bytes formed loaded (8 * i) 8 (by decide) (by omega)

theorem compare_holds : compareContract.Holds Extracted.program compareTo := by
  rintro ⟨x, y, a, b⟩ memory ⟨formed, aLength, bLength, aLoaded, bLoaded⟩
  have a0 := word_reads formed aLoaded 0 (by decide)
  have a1 := word_reads formed aLoaded 1 (by decide)
  have a2 := word_reads formed aLoaded 2 (by decide)
  have a3 := word_reads formed aLoaded 3 (by decide)
  have b0 := word_reads formed bLoaded 0 (by decide)
  have b1 := word_reads formed bLoaded 1 (by decide)
  have b2 := word_reads formed bLoaded 2 (by decide)
  have b3 := word_reads formed bLoaded 3 (by decide)
  simp only [Nat.mul_zero, Nat.mul_one, Nat.reduceMul] at a0 a1 a2 a3 b0 b1 b2 b3
  have aForm0 := read_reference_valid _ _ _ _ _ a0
  have aForm1 := read_reference_valid _ _ _ _ _ a1
  have aForm2 := read_reference_valid _ _ _ _ _ a2
  have aForm3 := read_reference_valid _ _ _ _ _ a3
  have bForm0 := read_reference_valid _ _ _ _ _ b0
  have bForm1 := read_reference_valid _ _ _ _ _ b1
  have bForm2 := read_reference_valid _ _ _ _ _ b2
  have bForm3 := read_reference_valid _ _ _ _ _ b3
  cil_contract_steps [a0, a1, a2, a3, b0, b1, b2, b3, aForm0, aForm1, aForm2, aForm3, bForm0,
    bForm1, bForm2, bForm3, CIL.Safety.add]
  iterate 8 (all_goals (try (split <;> cil_contract_steps [])))
  all_goals refine MethodContract.Holds.returns (Confined.refl _ _) ⟨_, rfl, ?_⟩
  all_goals
    obtain ⟨aWords, aBound⟩ := byteNumber_words a aLength
    obtain ⟨bWords, bBound⟩ := byteNumber_words b bLength
    have := aBound 0; have := aBound 1; have := aBound 2; have := aBound 3
    have := bBound 0; have := bBound 1; have := bBound 2; have := bBound 3
    simp only [word, Nat.mul_zero, Nat.mul_one, Nat.reduceMul, List.drop_zero] at *
    simp only [compareNat, aWords, bWords, BitVec.toNat_eq, BitVec.lt_def, BitVec.ult,
      BitVec.toNat_ofNat, decide_eq_true_eq, ne_eq, Nat.reducePow] at *
    simp only [Nat.mod_eq_of_lt (by assumption : _ < 18446744073709551616)] at *
    repeat' split
    all_goals first | rfl | (exfalso; omega) | omega

#print axioms compare_holds

/-! ## The search -/

/-- Element `i` of the array: the object, its key's storage and its key's bytes. -/
structure Element where
  object : Reference
  field : Reference
  storage : Nat
  bytes : List (BitVec 8)

/-- The array at `⟨array, 0⟩` holds `elements`, each a live `ReadOnlySlotChanges` whose `Key` is
    the 32 bytes at the start of its own storage, with the keys strictly ascending. -/
structure SlotsAt (memory : Memory) (array : Nat) (element : CIL.Extraction.TypeExpr)
    (elements : List Element) : Prop where
  arrayAt : referenceArrayOf memory (.address ⟨array, 0⟩) =
    .ok (⟨array, 0⟩, element, elements.length)
  short : elements.length < 2 ^ 31
  slot : ∀ i (inside : i < elements.length),
    loadSlot memory ⟨array, CIL.objectFieldSlot * i⟩ = .ok (.object (.address elements[i].object))
  live : ∀ i (inside : i < elements.length), LiveObject memory elements[i].object
  fieldAt : ∀ i (inside : i < elements.length),
    objectFieldAddress memory (.address elements[i].object) slotChangesType 0 =
      .ok elements[i].field
  storageAt : ∀ i (inside : i < elements.length),
    fieldStorage memory elements[i].field 32 = .ok ⟨elements[i].storage, 0⟩
  loaded : ∀ i (inside : i < elements.length),
    read memory ⟨elements[i].storage, 0⟩ 32 1 = .ok elements[i].bytes
  length : ∀ i (inside : i < elements.length), elements[i].bytes.length = 32
  sorted : ∀ i j (before : i < j) (inside : j < elements.length),
    byteNumber elements[i].bytes < byteNumber elements[j].bytes

/-- The search's answer: some element's key is `key`. -/
def found (elements : List Element) (key : List (BitVec 8)) : Prop :=
  ∃ i, ∃ inside : i < elements.length, byteNumber elements[i].bytes = byteNumber key

/-- `ContainsStorageChange(slots, key)` of a sorted array and a key at `⟨keyId, 0⟩`. -/
def contract : MethodContract
    (Nat × CIL.Extraction.TypeExpr × List Element × Nat × List (BitVec 8)) W32 where
  args := fun (array, _, _, keyId, _) =>
    [.object (.address ⟨array, 0⟩), .reference (.address ⟨keyId, 0⟩)]
  results := fun result => [.scalar (.i32 result)]
  pre := fun (array, element, elements, keyId, key) memory =>
    memory.WellFormed ∧ SlotsAt memory array element elements ∧ key.length = 32 ∧
      read memory ⟨keyId, 0⟩ 32 1 = .ok key
  footprint := fun _ => []
  post := fun (_, _, elements, _, key) _ _ result =>
    result = if found elements key then 1 else 0

bind_entry entry (initial : Memory) (array keyId : Nat) (formed : initial.WellFormed) :=
  body with [.object (.address ⟨array, 0⟩), .reference (.address ⟨keyId, 0⟩)]
    from initial allocating formed
bind_loop loop := body

/-- `low`, `high`, `mid` and `compare`, held by the frame's four locals. -/
private abbrev State (initial : Memory) (h0 h1 h2 h3 : Reference) :=
  FrameState [] initial [.word32, .word32, .word32, .word32] (W32 × W32 × W32 × W32)
    (fun _ => [.bytes .word32 h0, .bytes .word32 h1, .bytes .word32 h2, .bytes .word32 h3])
    fun values => [some (.i32 values.1), some (.i32 values.2.1), some (.i32 values.2.2.1),
      some (.i32 values.2.2.2)]

/-- The loop test `low <= high`, with both on the stack. -/
bind_cutpoint header (initial : Memory) (array keyId : Nat) (h0 h1 h2 h3 : Reference)
    (state : State initial h0 h1 h2 h3) :=
  body at loop.latch matching (· matches .ble _)
  with entry.frame initial array keyId h0 h1 h2 h3,
    [.scalar (.i32 state.values.2.1), .scalar (.i32 state.values.1)], state.memory

/-- The search window `[low, high]`: every key left of it is below `key`, every key right of it
    above. -/
private def invariant (elements : List Element) (key : List (BitVec 8))
    {initial : Memory} {h0 h1 h2 h3 : Reference} (state : State initial h0 h1 h2 h3) : Prop :=
  0 ≤ state.values.1.toInt ∧ state.values.1.toInt ≤ state.values.2.1.toInt + 1 ∧
    state.values.2.1.toInt < elements.length ∧
    (∀ i (inside : i < elements.length), (i : Int) < state.values.1.toInt →
      byteNumber elements[i].bytes < byteNumber key) ∧
    (∀ i (inside : i < elements.length), state.values.2.1.toInt < i →
      byteNumber key < byteNumber elements[i].bytes)

/-- The window's size, which each iteration shrinks. -/
private def measure {initial : Memory} {h0 h1 h2 h3 : Reference}
    (state : State initial h0 h1 h2 h3) : Nat :=
  (state.values.2.1.toInt + 1 - state.values.1.toInt).toNat

/-! ## Arithmetic of the window -/

theorem toInt_of_small {x : W32} (small : 2 * x.toNat < 2 ^ 32) : x.toInt = x.toNat := by
  rw [BitVec.toInt_eq_toNat_cond, if_pos small]

theorem small_of_toInt_nonneg {x : W32} (nonneg : 0 ≤ x.toInt) : 2 * x.toNat < 2 ^ 32 := by
  rcases Nat.lt_or_ge (2 * x.toNat) (2 ^ 32) with small | large
  · exact small
  · rw [BitVec.toInt_eq_toNat_cond, if_neg (by omega)] at nonneg
    have := x.isLt
    omega

/-- `low + ((high - low) >> 1)` is the midpoint, with no overflow, inside a nonempty window. -/
theorem midpoint (low high : W32) (nonneg : 0 ≤ low.toInt) (ordered : low.toInt ≤ high.toInt) :
    (low + (high - low).sshiftRight 1).toNat = low.toNat + (high.toNat - low.toNat) / 2 ∧
      (low + (high - low).sshiftRight 1).toInt = low.toInt + (high.toInt - low.toInt) / 2 := by
  have lowSmall := small_of_toInt_nonneg nonneg
  have highSmall := small_of_toInt_nonneg (Int.le_trans nonneg ordered)
  rw [toInt_of_small lowSmall, toInt_of_small highSmall] at ordered ⊢
  have ordered' : low.toNat ≤ high.toNat := by omega
  have gap : (high - low).toNat = high.toNat - low.toNat := by
    rw [BitVec.toNat_sub]
    omega
  have positive : (high - low).msb = false :=
    BitVec.msb_eq_false_iff_two_mul_lt.mpr (by rw [gap]; omega)
  have value : (low + (high - low).sshiftRight 1).toNat =
      low.toNat + (high.toNat - low.toNat) / 2 := by
    rw [BitVec.sshiftRight_eq_of_msb_false positive, BitVec.toNat_add, BitVec.toNat_ushiftRight,
      Nat.shiftRight_eq_div_pow, gap]
    omega
  refine ⟨value, ?_⟩
  rw [toInt_of_small (by rw [value]; omega), value]
  omega

/-! ## Caller facts in later memory -/

theorem read_old {m : Memory} {r : Reference} {width alignment : Nat} {bytes : List (BitVec 8)}
    (formed : m.WellFormed) (loaded : read m r width alignment = .ok bytes) :
    r.allocation < m.nextIdentity := by
  obtain ⟨allocation, ready⟩ := access_requirements (read_access loaded)
  exact (formed.allocations _ _ ready.present).1

theorem fieldStorage_old {memory : Memory} {field storage : Reference} {size : Nat}
    (formed : memory.WellFormed) (found : fieldStorage memory field size = .ok storage) :
    field.allocation < memory.nextIdentity := by
  unfold fieldStorage at found
  cases checked : checkedAt (.address field) CIL.objectFieldSlot
      (access memory field CIL.objectFieldSlot ordinaryAccessAlignment false) with
  | error fault => simp [checked, Bind.bind, Except.bind] at found
  | ok unit =>
    obtain ⟨allocation, ready⟩ := access_requirements (checkedAt_ok checked)
    exact (formed.allocations _ _ ready.present).1

theorem referenceArrayOf_old {memory : Memory} {array : Nat}
    {found : Reference × CIL.Extraction.TypeExpr × Nat} (formed : memory.WellFormed)
    (located : referenceArrayOf memory (.address ⟨array, 0⟩) = .ok found) :
    array < memory.nextIdentity := by
  cases present : memory.allocations array with
  | none => simp [referenceArrayOf, liveAllocation, present, checkedAt, Except.mapError,
      Bind.bind, Except.bind] at located
  | some allocation => exact (formed.allocations _ _ present).1

theorem referenceArrayOf_below {watermark : Nat} {before after : Memory}
    (kept : MemoryBelow watermark before after) {array : Nat} (old : array < watermark) :
    referenceArrayOf after (.address ⟨array, 0⟩) =
      referenceArrayOf before (.address ⟨array, 0⟩) := by
  simp only [referenceArrayOf, liveAllocation, kept.allocations _ old]

theorem loadSlot_below {before after : Memory} (formed : before.WellFormed)
    (kept : MemoryBelow before.nextIdentity before after) {field : Reference}
    (old : field.allocation < before.nextIdentity) :
    loadSlot after field = loadSlot before field := by
  simp only [loadSlot, kept.access field old, kept.slots _ old]
  cases stored : before.slots field.allocation field.offset with
  | null => rfl
  | address target =>
    have targetOld := formed.slots _ _ _ stored
    simp only [formObject, liveAllocation, kept.allocations _ targetOld]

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

theorem terminates (holds : compareContract.Holds Extracted.program compareTo)
    (initial : Memory) (array keyId : Nat) (element : CIL.Extraction.TypeExpr)
    (elements : List Element) (key : List (BitVec 8)) (formed : initial.WellFormed)
    (slots : SlotsAt initial array element elements) (keyLength : key.length = 32)
    (keyLoaded : read initial ⟨keyId, 0⟩ 32 1 = .ok key)
    (args : List Value) {h0 h1 h2 h3 : Reference} (state : State initial h0 h1 h2 h3)
    (valid : invariant elements key state) :
    LoopTerminates Extracted.program containsStorageChange args
      (fun final values => Confined [] initial final ∧
        values = [.scalar (.i32 (if found elements key then 1 else 0))])
      (header initial array keyId h0 h1 h2 h3 state) := by
  apply loop_terminates_induction Extracted.program containsStorageChange args
    (header initial array keyId h0 h1 h2 h3) (invariant elements key) measure _ ?_ state valid
  rintro ⟨⟨low, high, mid, compare⟩, m, frame⟩
    ⟨lowNonneg, window, highBound, left, right⟩
    recurse
  dsimp only at lowNonneg window highBound left right
  have kept : MemoryBelow initial.nextIdentity initial m :=
    Confined.memoryBelow_of_above frame.confined (Nat.le_refl _) (by simp)
  by_cases stop : high.toInt < low.toInt
  · -- The window is empty: no key equals `key`.
    have absent : ¬ found elements key := by
      rintro ⟨i, inside, same⟩
      by_cases below : (i : Int) < low.toInt
      · have := left i inside below; omega
      · have := right i inside (by omega); omega
    have test : ¬ low.toInt ≤ high.toInt := by omega
    simp only [absent, ite_false]
    cil_loop_finish [test]
  · have test : low.toInt ≤ high.toInt := by omega
    obtain ⟨midNat, midInt⟩ := midpoint low high lowNonneg test
    have lowSmall := small_of_toInt_nonneg lowNonneg
    have highSmall := small_of_toInt_nonneg (Int.le_trans lowNonneg test)
    have lowInt := toInt_of_small lowSmall
    have highInt := toInt_of_small highSmall
    obtain ⟨j, jDef⟩ : ∃ j, j = low.toNat + (high.toNat - low.toNat) / 2 := ⟨_, rfl⟩
    rw [← jDef] at midNat
    have jInside : j < elements.length := by omega
    have grows : initial.nextIdentity ≤ m.nextIdentity := frame.confined.grows
    have arrayOld : array < initial.nextIdentity := referenceArrayOf_old formed slots.arrayAt
    have live := slots.live j jInside
    have fieldOld := fieldStorage_old formed (slots.storageAt j jInside)
    have storageOld := read_old formed (slots.loaded j jInside)
    have keyOld := read_old formed keyLoaded
    have arrayAt := (referenceArrayOf_below kept arrayOld).trans slots.arrayAt
    have slotAt := (loadSlot_below formed kept arrayOld).trans (slots.slot j jInside)
    have objectFormed := (live.after_below kept live.old grows).formed
    have fieldAt := (objectFieldAddress_below kept live.old _ _).trans (slots.fieldAt j jInside)
    have storageAt := (fieldStorage_below formed kept fieldOld 32).trans (slots.storageAt j jInside)
    have elementRead := (kept.read _ storageOld 32 1).trans (slots.loaded j jInside)
    have keyRead := (kept.read _ keyOld 32 1).trans keyLoaded
    have pre : compareContract.pre ((elements[j]'jInside).storage, keyId,
        (elements[j]'jInside).bytes, key) m :=
      ⟨frame.wellFormed, slots.length j jInside, keyLength, elementRead, keyRead⟩
    cil_loop_advance [test, midNat, arrayAt, slotAt, objectFormed, fieldAt, storageAt,
      slotChangesType]
    cil_loop_call holds ((elements[j]'jInside).storage, keyId, (elements[j]'jInside).bytes, key)
      at compareSite [pre]
    have short := slots.short
    by_cases same : byteNumber (elements[j]'jInside).bytes = byteNumber key
    · have present : found elements key := ⟨j, jInside, same⟩
      have zero : compareNat (byteNumber (elements[j]'jInside).bytes) (byteNumber key) = 0 := by
        simp [compareNat, same]
      simp only [present, ite_true]
      cil_loop_finish [zero]
    · by_cases below : byteNumber (elements[j]'jInside).bytes < byteNumber key
      · have negative : compareNat (byteNumber (elements[j]'jInside).bytes) (byteNumber key) =
            -1 := by simp [compareNat, same, below]
        cil_loop_recurse recurse
          (low + (high - low).sshiftRight 1 + 1, high, low + (high - low).sshiftRight 1, -1)
          [negative]
        case invariant =>
          have next : (low + (high - low).sshiftRight 1 + 1).toInt = j + 1 := by
            rw [toInt_of_small (by rw [BitVec.toNat_add, midNat]; simp; omega),
              BitVec.toNat_add, midNat]
            simp
            omega
          refine ⟨by omega, by omega, highBound, fun i inside before => ?_, right⟩
          rw [next] at before
          by_cases outside : (i : Int) < low.toInt
          · exact left i inside outside
          · rcases Nat.lt_or_ge i j with earlier | atMid
            · exact Nat.lt_trans (slots.sorted i j earlier jInside) below
            · have : i = j := by omega
              subst this
              exact below
        case measure =>
          show (high.toInt + 1 - (low + (high - low).sshiftRight 1 + 1).toInt).toNat <
            (high.toInt + 1 - low.toInt).toNat
          rw [toInt_of_small (by rw [BitVec.toNat_add, midNat]; simp; omega),
            BitVec.toNat_add, midNat]
          simp
          omega
      · have positive : compareNat (byteNumber (elements[j]'jInside).bytes) (byteNumber key) =
            1 := by simp [compareNat, same, below]
        cil_loop_recurse recurse
          (low, low + (high - low).sshiftRight 1 - 1, low + (high - low).sshiftRight 1, 1)
          [positive]
        case invariant =>
          have next : (low + (high - low).sshiftRight 1 - 1).toInt = (j : Int) - 1 := by
            rw [BitVec.toInt_eq_toNat_cond, BitVec.toNat_sub, midNat]
            split <;> simp <;> omega
          refine ⟨lowNonneg, by omega, by omega, left, fun i inside after => ?_⟩
          rw [next] at after
          have above : byteNumber key < byteNumber (elements[j]'jInside).bytes := by omega
          by_cases outside : high.toInt < (i : Int)
          · exact right i inside outside
          · rcases Nat.lt_or_ge j i with later | atMid
            · exact Nat.lt_trans above (slots.sorted j i later inside)
            · have : i = j := by omega
              subst this
              exact above
        case measure =>
          show ((low + (high - low).sshiftRight 1 - 1).toInt + 1 - low.toInt).toNat <
            (high.toInt + 1 - low.toInt).toNat
          rw [BitVec.toInt_eq_toNat_cond, BitVec.toNat_sub, midNat]
          split <;> simp <;> omega

/-- From the entry, the loop starts with the window `[0, length - 1]`. -/
theorem searches (compare : compareContract.Holds Extracted.program compareTo)
    (input : Nat × CIL.Extraction.TypeExpr × List Element × Nat × List (BitVec 8)) :
    CIL.Safety.Ensures Extracted.program containsStorageChange
      (fun args initial => args = contract.args input ∧ contract.pre input initial)
      (fun _ initial final values => Confined [] initial final ∧
        values = [.scalar (.i32 (if found input.2.2.1 input.2.2.2.2 then 1 else 0))]) := by
  obtain ⟨array, element, elements, keyId, key⟩ := input
  apply ensures_of_loop
  rintro args initial ⟨rfl, formed, slots, keyLength, keyLoaded⟩
  obtain ⟨h0, h1, h2, h3, entered, enter⟩ := entry.checked initial array keyId formed
  have short := slots.short
  have arrayForm : formObject initial (.address ⟨array, 0⟩) =
      .ok (.object (.address ⟨array, 0⟩)) := by
    cases present : initial.allocations array with
    | none =>
      have := slots.arrayAt
      simp [referenceArrayOf, liveAllocation, present, checkedAt, Except.mapError, Bind.bind,
        Except.bind] at this
    | some allocation =>
      have := slots.arrayAt
      simp only [referenceArrayOf, liveAllocation, present] at this
      simp only [formObject, liveAllocation, present]
      split at this <;> simp_all [checkedAt, Except.mapError, Bind.bind, Except.bind]
  have keyForm := read_reference_valid _ _ _ _ _ keyLoaded
  have started : LoopTerminates Extracted.program containsStorageChange
      (contract.args (array, element, elements, keyId, key))
      (fun final values => Confined [] initial final ∧
        values = [.scalar (.i32 (if found elements key then 1 else 0))])
      ⟨0, entry.frame initial array keyId h0 h1 h2 h3, [], entered⟩ := by
    cil_loop_recurse
      (terminates compare initial array keyId element elements key formed slots keyLength
        keyLoaded (contract.args (array, element, elements, keyId, key)))
      (0, BitVec.ofNat 32 elements.length - 1, 0, 0)
    case invariant =>
      refine ⟨by simp, ?_, ?_, fun i _ before => by simp at before; omega,
        fun i inside after => ?_⟩
      all_goals
        rw [BitVec.toInt_eq_toNat_cond, BitVec.toNat_sub]
        simp only [BitVec.toNat_ofNat]
        split <;> simp <;> omega
  exact ⟨body, entry.frame initial array keyId h0 h1 h2 h3, entered, containsStorageChange.found,
    by simp [contract, checkedValue, arrayForm, keyForm, List.mapM_cons, Bind.bind, Except.bind,
      Pure.pure, Except.pure], enter.setup, started⟩

theorem holds (compare : compareContract.Holds Extracted.program compareTo) :
    contract.Holds Extracted.program containsStorageChange := by
  rintro input initial pre
  obtain ⟨fuel, final, values, ran, framed, returned⟩ :=
    searches compare input _ _ ⟨rfl, pre⟩
  exact ⟨fuel, (final, values), ran, framed, _, returned, rfl⟩

theorem correctness : contract.Holds Extracted.program containsStorageChange :=
  holds compare_holds

#print axioms correctness

end BalProof.ContainsStorageChange
