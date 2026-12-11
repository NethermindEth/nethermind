import Nethermind.Core.Crypto.Keccak.Gates.SpongeZkevm.AbsorbFixed

/-! The `KeccakHash.Sponge` gate on the zkEVM guest, with every guest flag off, for the message
    lengths it hands to `AbsorbShortFixed`: 20, 32 and 64 bytes. The `Accelerators.KeccakF` call is
    the imported `keccakF` contract, assumed rather than proved (see `../README.md`). -/

open CIL.Safety
open CIL (W32 W64)
open LeanVM.Protocol.KeccakHash (padBlock rate)
open KeccakProof.Sponge (absorbBlocks pad squeeze wordsOf absorbLanes xorBlock)
open KeccakProof.SpongeZkevm (tailWord lastWord wordAt lastPad padBits padBlockBits)

namespace KeccakProof.SpongeZkevm.Gate

set_option maxRecDepth 100000
-- `bind_entry` and `cil_contract_steps` elaborate pretty-printed terms; elided ones would not
-- round-trip.
set_option pp.deepTerms true
set_option pp.maxSteps 100000000
set_option pp.proofs true

/-- The accelerator's permutation is leanVM's, restated verbatim in the interface module. -/
theorem accelerator_keccakF1600 :
    Nethermind.Zkvm.Abstractions.Accelerators.keccakF1600 = LeanVM.Semantics.keccakF1600 := rfl

/-- `shortLane` is the lane the spec XORs in for a message shorter than a block. -/
theorem shortLane_eq (view : ArgumentView) (m : Memory) (j : Nat) (long : 8 ≤ view.width)
    (lane : j ≤ view.width / 8) : shortLane view m j = tailWord (view.bytes m) j := by
  have size : (view.bytes m).length = view.width := ArgumentView.bytes_length view m
  unfold shortLane tailWord
  rw [size]
  by_cases whole : j < view.width / 8
  · simp only [whole, ↓reduceIte, ArgumentView.word_eq, wordAt]
  · have last : j = view.width / 8 := by omega
    subst last
    simp only [whole, ↓reduceIte, lastWordOf, lastWord, size, ArgumentView.word_eq]
    have eight : ((view.bytes m).drop (view.width - 8)).take 8 =
        (view.bytes m).drop (view.width - 8) :=
      List.take_of_length_le (by rw [List.length_drop, size]; omega)
    have same : ((view.bytes m).drop (view.width - 8)).drop (8 - view.width % 8) =
        (view.bytes m).drop (8 * (view.width / 8)) := by
      rw [List.drop_drop]; congr 1; omega
    rw [eight, KeccakProof.SpongeZkevm.paddedLastWord_eq _ (by rw [List.length_drop, size]; omega)
      _ (Nat.mod_lt _ (by decide)), same]

/-- The message bytes as leanVM reads them. -/
def messageOf (view : ArgumentView) (m : Memory) : List UInt8 := (view.bytes m).map UInt8.ofBitVec

/-- The lanes `Sponge` hands the accelerator: `AbsorbShortFixed`'s, `0x80` XORed into lane 16. -/
def spongeLanes (view : ArgumentView) (m : Memory) : List W64 :=
  (shortState view m).set 16 ((shortState view m)[16]! ^^^ lastPad)

theorem spongeLanes_length (view : ArgumentView) (m : Memory) : (spongeLanes view m).length = 25 := by
  simp [spongeLanes, shortState]

/-- Lane `i` of `spongeLanes` is the zero state XORed with lane `i` of the padded message. -/
theorem spongeLanes_getElem (view : ArgumentView) (m : Memory) (long : 8 ≤ view.width)
    (short : view.width < rate) (i : Nat) (lane : i < 25) :
    (spongeLanes view m)[i]'(by rw [spongeLanes_length]; exact lane) =
      if i < 17 then tailWord (view.bytes m) i ^^^ (if i = 16 then lastPad else 0) else 0 := by
  have high : view.width / 8 ≤ 16 := by simp only [rate] at short; omega
  have tail : ∀ j, view.width / 8 < j → tailWord (view.bytes m) j = 0 := fun j past => by
    simp only [tailWord, ArgumentView.bytes_length]
    rw [if_neg (by omega), if_neg (by omega)]
  have entry : ∀ j (bound : j < 25), (shortState view m)[j]'(by simp [shortState]; exact bound) =
      tailWord (view.bytes m) j := fun j bound => by
    simp only [shortState, List.getElem_map, List.getElem_range]
    by_cases within : j ≤ view.width / 8
    · rw [if_pos within, shortLane_eq view m j long within]
    · rw [if_neg within, tail j (by omega)]
  by_cases sixteen : i = 16
  · subst sixteen
    simp only [spongeLanes, List.getElem_set_self]
    rw [List.getElem!_eq_getElem?_getD, List.getElem?_eq_getElem (by simp [shortState]),
      Option.getD_some, entry 16 (by decide)]
    simp
  · simp only [spongeLanes, List.getElem_set_ne (Ne.symm sixteen), sixteen, ↓reduceIte,
      BitVec.xor_zero]
    rw [entry i lane]
    by_cases low : i < 17
    · rw [if_pos low]
      exact BitVec.xor_zero.symm
    · rw [if_neg low, tail i (by omega)]

/-- `spongeLanes` as the accelerator's input vector. -/
def spongeVector (view : ArgumentView) (m : Memory) : Vector UInt64 25 :=
  Vector.ofFn fun i => UInt64.ofBitVec
    ((spongeLanes view m)[i.val]'(by rw [spongeLanes_length]; exact i.isLt))

theorem spongeVector_toList (view : ArgumentView) (m : Memory) :
    ((spongeVector view m).map UInt64.toBitVec).toList = spongeLanes view m := by
  apply List.ext_getElem (by simp [spongeLanes_length])
  intro i bound _
  simp [spongeVector]

/-- Permuting `spongeLanes` leaves the state of absorbing the padded short message from zero. -/
theorem keccakF1600_spongeVector (view : ArgumentView) (m : Memory) (long : 8 ≤ view.width)
    (short : view.width < rate) :
    (LeanVM.Semantics.keccakF1600 (spongeVector view m)).map UInt64.toBitVec =
      (absorbBlocks 1 (Vector.replicate 25 0) (pad (messageOf view m))).map UInt64.toBitVec := by
  have size : (messageOf view m).length = view.width := by simp [messageOf]
  have blocks : (messageOf view m).length / rate = 0 := by rw [size]; exact Nat.div_eq_of_lt short
  have once := KeccakProof.Sponge.absorbBlocks_toBitVec 1 (Vector.replicate 25 0)
    (pad (messageOf view m)) (by rw [KeccakProof.Sponge.pad_length, blocks])
  rw [once, KeccakProof.Round.keccakF1600_toBitVec]
  simp only [absorbLanes]
  apply congrArg (KeccakProof.Round.rounds 24)
  apply Vector.ext
  intro i bound
  simp only [spongeVector, Vector.getElem_map, Vector.getElem_ofFn, UInt64.toBitVec_ofBitVec,
    xorBlock, Vector.getElem_replicate, UInt64.toBitVec_zero]
  rw [spongeLanes_getElem view m long short i bound]
  by_cases low : i < 17
  · simp only [low, ↓reduceIte, BitVec.zero_xor]
    have last := KeccakProof.SpongeZkevm.padBits_last (view.bytes m) i
    rw [ArgumentView.bytes_length, Nat.div_eq_of_lt (by simp only [rate] at short; omega),
      Nat.mul_zero, List.drop_zero, KeccakProof.SpongeZkevm.padBlock_word _
        (by rw [ArgumentView.bytes_length]; exact short) i low] at last
    rw [← last]
    simp [padBits, messageOf]
  · simp [low]

/-- Input: state, data, length. `Sponge` for the lengths it hands to `AbsorbShortFixed`. -/
def spongeFixedContract : MethodContract (Reference × Reference × Nat) where
  args x := [.reference (.address x.1), .reference (.address x.2.1),
    .scalar (.i64 (BitVec.ofNat 64 x.2.2))]
  pre x m := (x.2.2 = 20 ∨ x.2.2 = 32 ∨ x.2.2 = 64) ∧ ValidCall m [⟨x.2.1, x.2.2⟩] [⟨x.1, 200⟩] ∧
    (∀ entry ∈ [(x.1, 200)], Apart x.2.1 x.2.2 entry) ∧
    form m { x.2.1 with offset := x.2.1.offset + x.2.2 } =
      .ok { x.2.1 with offset := x.2.1.offset + x.2.2 }
  footprint x := [(x.1, 200)]
  post x initial final values := values = [] ∧
    Contents final x.1 8 ((absorbBlocks 1 (Vector.replicate 25 0)
      (pad (messageOf ⟨x.2.1, x.2.2⟩ initial))).map UInt64.toBitVec).toList

/-- A state readable as its own input, as the accelerator's contract asks. -/
theorem valid_state_input {m : Memory} {state : Reference} {xs : List W64}
    {inputs : List ArgumentView} (valid : ValidCall m inputs [⟨state, 200⟩])
    (contents : Contents m state 8 xs) (sized : xs.length = 25) :
    ValidCall m [⟨state, 200⟩] [⟨state, 200⟩] := by
  have covered := valid.writable _ (List.mem_singleton_self _)
  refine ⟨valid.wellFormed, fun input member => ?_, fun output member => ?_⟩
  · simp only [List.mem_singleton] at member
    subst member
    have loaded := contents.read (writing := true) valid.wellFormed (by decide)
      (by rw [sized]; exact covered)
    rw [sized] at loaded
    exact ⟨_, loaded⟩
  · simp only [List.mem_singleton] at member
    subst member
    exact covered

/-- Storing lane 16 XORed with `0x80` over `AbsorbShortFixed`'s lanes leaves the accelerator's input. -/
theorem pad_contents {m stored initial : Memory} {state : Reference} {view : ArgumentView}
    (contents : Contents m state 8 (shortState view initial))
    (written : write m ⟨state.allocation, state.offset + 128⟩
      (numberBytes ((shortState view initial)[16]'(by simp [shortState]) ^^^
        0x8000000000000000#64).toNat 8) 1 = .ok stored) :
    Contents stored state 8 ((spongeVector view initial).map UInt64.toBitVec).toList := by
  rw [spongeVector_toList]
  have padded := contents.write_element (index := 16) written
  unfold spongeLanes
  rw [List.getElem!_eq_getElem?_getD, List.getElem?_eq_getElem (by simp [shortState]),
    Option.getD_some]
  exact padded

bind_method sponge spongeBody :=
  "System.Void Nethermind.Core.Crypto.KeccakHash::Sponge(System.UInt64&,System.Byte*,System.UIntPtr)"

@[cil_code] def keccakF : Nat := importIndex Extracted.program 0

/-- `data` is reassigned in the long-message loop, so it has a parameter home: a by-reference home
    holds the formed argument and allocates nothing. -/
theorem makeParameterHomes_cons_reference {activation paramIndex : Nat}
    {rest : List (Nat × CIL.LocalKind)} {args : List Value} {m : Memory}
    {reference : ManagedReference}
    (argAt : args[paramIndex]? = some (.reference reference))
    (formed : formValue m reference = .ok (.reference reference)) :
    makeParameterHomes activation ((paramIndex, .reference) :: rest) args m =
      (do
        let (homes, other, memory) ← makeParameterHomes activation rest args m
        return ((paramIndex, .root (some reference)) :: homes, other, memory)) := by
  simp only [makeParameterHomes, argAt, makeLocal, storeLocal_root m none reference formed,
    Bind.bind, Except.bind, Pure.pure, Except.pure, List.nil_append]

theorem formValue_of_form {m : Memory} {r : Reference} (formed : form m r = .ok r) :
    formValue m (.address r) = .ok (.reference (.address r)) := by
  rw [formValue_address, formed]
  rfl

bind_entry spongeEntry (memory : Memory) (state data : Reference) (length : Nat)
    (dataForm : form memory data = .ok data) :=
  spongeBody with [.reference (.address state), .reference (.address data),
    .scalar (.i64 (BitVec.ofNat 64 length))]
  from memory
  simplifying [makeParameterHomes_cons_reference (activation := memory.nextIdentity)
    (paramIndex := 1) (args := [.reference (.address state), .reference (.address data),
      .scalar (.i64 (BitVec.ofNat 64 length))]) rfl (formValue_of_form dataForm)]

set_option hygiene false in
/-- From the lane-16 store to the return: the accelerator call on the padded state. -/
local macro "sponge_pad_call " n:num : tactic => `(tactic| (
  have lanes := pad_contents shortContents written
  have validLanes := valid_state_input storedCall lanes (by simp)
  cil_contract_call keccakHolds (state, spongeVector ⟨data, $n⟩ memory) [validLanes, lanes] with called_2 output_2 call_2
  try exact ⟨validLanes, lanes⟩
  cil_contract_steps []
  have framedPad := confined_state_write framedShort written rfl (by dsimp only; omega) (by simp only [numberBytes_length]; omega)
  have permuted : Contents called_2 state 8 ((LeanVM.Semantics.keccakF1600 (spongeVector ⟨data, $n⟩ memory)).map UInt64.toBitVec).toList := call_2.post
  rw [keccakF1600_spongeVector ⟨data, $n⟩ memory (by show 8 ≤ $n; decide) (by show $n < rate; decide)] at permuted
  refine ⟨framedPad.trans call_2.framed, ?_⟩
  dsimp only [MethodContract.Returns, spongeFixedContract]
  exact ⟨[], rfl, rfl, permuted⟩))

/-- **`Sponge` computes Keccak-256 for 20, 32 and 64-byte messages.** For a message of one of
    those lengths at `data`, apart from the 200-byte state and followed by a formable end
    reference, `Sponge(ref state, data, length)` returns without fault, writes only the state, and
    leaves there leanVM's sponge state after absorbing the padded message into the zero state: its
    first four lanes are the digest (`spongeFixed_digest`). It holds in every program that links
    the extraction to an accelerator meeting its imported `keccakF` contract. -/
theorem sponge_fixed_holds : HoldsGiven Extracted.program Extracted.ImportsHold
    (fun linked => spongeFixedContract.Holds linked sponge) := by
  rintro linked ⟨rest, rfl⟩ imported ⟨state, data, length⟩ memory ⟨fixed, valid, apart, endForm⟩
  have keccakHolds :
      Nethermind.Zkvm.Abstractions.Accelerators.keccakF.Holds (Extracted.program ++ rest) keccakF :=
    imported
  have shortHolds := absorbShortFixed_holds.extend ⟨rest, rfl⟩
  have airbenderHolds := airbender_holds.extend ⟨rest, rfl⟩
  have found : (Extracted.program ++ rest)[sponge]? = some spongeBody := by
    rw [List.getElem?_append_left (List.getElem?_eq_some_iff.mp sponge.found).1]
    exact sponge.found
  generalize Extracted.program ++ rest = program at keccakHolds shortHolds airbenderHolds found ⊢
  generalize sponge = index at found ⊢
  dsimp only at fixed valid apart endForm ⊢
  rcases fixed with rfl | rfl | rfl
  all_goals
    have stateForm : form memory state = .ok state :=
      valid.output_formed _ (List.mem_singleton_self _)
    have dataForm : form memory data = .ok data := valid.input_formed _ (List.mem_singleton_self _)
    cil_unfold_contracts
    apply CIL.Safety.WP.adequate.mpr
    cil_strict refine CIL.Safety.invoke_exists_of_run found
      (by cil_checked_side [stateForm, dataForm]) (spongeEntry.checked memory state data _ dataForm) ?_
    try cil_normalize_frame
    try simp only [spongeEntry.frame, spongeEntry.memory, spongeEntry.result]
    have dataValue := formValue_of_form dataForm
    cil_contract_steps [found, stateForm, dataForm, dataValue, airbenderHolds, flagOff, shortHolds,
      absorbShortFixedContract, valid, apart, endForm]
    obtain ⟨-, validShort, shortContents⟩ := call_1.post
    have framedShort : Confined [(state, 200)] memory called_1 := call_1.framed
    have lane16 := shortContents.load_word (index := 16)
      (List.getElem?_eq_getElem (by simp [shortState]))
    have padLoad : loadValue called_1 (.address ⟨state.allocation, state.offset + 128⟩) 8 =
        .ok (.i64 _) := lane16
    cil_contract_steps [validShort, shortContents, padLoad]
  · sponge_pad_call 20
    done
  · sponge_pad_call 32
    done
  · sponge_pad_call 64
    done
/-- info: 'KeccakProof.SpongeZkevm.Gate.sponge_fixed_holds' depends on axioms: [propext, Classical.choice, Quot.sound] -/
#guard_msgs in
#print axioms sponge_fixed_holds

/-- The digest `Sponge` leaves in lanes 0 to 3 is leanVM's Keccak-256 of the message. -/
theorem spongeFixed_digest (view : ArgumentView) (m : Memory) (short : view.width < rate) :
    squeeze (absorbBlocks 1 (Vector.replicate 25 0) (pad (messageOf view m))) =
      LeanVM.Protocol.KeccakHash.keccak256 (messageOf view m) := by
  rw [KeccakProof.Sponge.keccak256_eq_absorbBlocks]
  have size : (messageOf view m).length = view.width := by simp [messageOf]
  rw [size, Nat.div_eq_of_lt short]

/-! Satisfiability of the precondition: one caller allocation holding the state at offset 0 and the
    message right after it, with a sentinel one past the message so that its end reference forms.
    The precondition excludes every other length, a message overlapping the state, and a message
    whose end reference does not form: one ending its allocation where the runtime records no
    sentinel. -/

/-- A `200 + length`-byte caller allocation of zeros with a sentinel at its end. -/
def sample (length : Nat) : Memory := {
  allocations := fun id =>
    if id = 0 then some ⟨.callerStack, ⟨200 + length, 1, []⟩, true, [200 + length]⟩ else none
  cells := fun _ _ => ⟨0, true⟩
  views := [⟨0, 0, 200 + length, true, true⟩]
  nextIdentity := 1 }

theorem sample_formed (length : Nat) (fixed : length = 20 ∨ length = 32 ∨ length = 64) :
    (sample length).WellFormed := by
  rcases fixed with rfl | rfl | rfl
  all_goals
    refine {
      allocations := fun id allocation found => ?_
      views := fun view member => ?_
      slots := fun _ _ _ held => nomatch held
      pools := fun _ member => False.elim (List.not_mem_nil member) }
    · by_cases zero : id = 0
      · subst zero
        simp only [sample, ite_true, Option.some.injEq] at found
        subst found
        exact ⟨Nat.zero_lt_one, (allocation_valid_iff _).mp (by decide)⟩
      · simp [sample, zero] at found
    · simp only [sample, List.mem_singleton] at member
      subst member
      exact ⟨_, rfl, by decide⟩

/-- Each of the three lengths meets the precondition. -/
theorem sample_pre (length : Nat) (fixed : length = 20 ∨ length = 32 ∨ length = 64) :
    spongeFixedContract.pre (⟨0, 0⟩, ⟨0, 200⟩, length) (sample length) := by
  rcases fixed with rfl | rfl | rfl
  all_goals
    refine ⟨by decide, ⟨sample_formed _ (by decide), fun input member => ?_,
      fun output member => ?_⟩, fun entry member => ?_, ?_⟩
    · simp only [List.mem_singleton] at member
      subst member
      exact ⟨_, rfl⟩
    · simp only [List.mem_singleton] at member
      subst member
      rfl
    · simp only [List.mem_singleton] at member
      subst member
      exact Or.inr (Or.inr (by decide))
    · rfl

/-- The lanes a guest that forgot lane 16's `0x80` would permute, for a short message `bytes`. -/
def unpaddedVector (bytes : List (BitVec 8)) : Vector UInt64 25 :=
  Vector.ofFn fun i => UInt64.ofBitVec (if i.val < 17 then tailWord bytes i.val else 0)

/-- Negative control: omitting the final `0x80` pad bit changes the state, here for the 32-byte
    test message, so the post rules out a sponge that forgets it. -/
theorem unpadded_refuted :
    LeanVM.Semantics.keccakF1600 (unpaddedVector ((KeccakProof.Sponge.message 32).map UInt8.toBitVec)) ≠
      absorbBlocks 1 (Vector.replicate 25 0) (pad (KeccakProof.Sponge.message 32)) := by
  decide +kernel
#print axioms unpadded_refuted

end KeccakProof.SpongeZkevm.Gate
