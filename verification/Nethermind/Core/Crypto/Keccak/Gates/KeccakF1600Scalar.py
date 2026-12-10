#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
"""Writes the support modules of the `KeccakF1600-scalar` gate.

`AbsorbBlocksScalar` keeps the lanes, the temporaries of its unrolled double round and the round
counter in 64 locals. Stepping it needs a `slotN` fact per home and long, regular proof terms (a
snapshot fact per lane, a disjoint-write chain per lane at the exit), so the modules under
`KeccakF1600Scalar/` are generated rather than written by hand:

- `Frame.lean`: the loop frame, its invariant, shared lemmas and the gate's contract;
- `Finish.lean`: the loop exit, which writes the lanes back;
- `Loop.lean`: one double round per iteration, by induction on the round counter;
- `Entry.lean`: the walk from the method entry to the loop header, closing the contract.

Rerun it after changing anything below (`python3 KeccakF1600Scalar.py`); the output is checked
in.
"""

import pathlib

SPDX = """-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

"""

OUT = pathlib.Path(__file__).resolve().parent / "KeccakF1600Scalar"
MODULE = "Nethermind.Core.Crypto.Keccak.Gates.KeccakF1600Scalar"
EXTRACTED = "Extracted.KeccakHash_AbsorbBlocksScalar_c4f4a9f2"

HOME_INDICES = list(range(2, 62)) + [63]
H = " ".join(f"h{i}" for i in HOME_INDICES)
P = f"(memory : Memory) (ptr : ManagedReference) (b : W32) (state output {H} : Reference)"
A = f"memory ptr b state output {H}"
# `cutFrame` does not depend on the block count.
PF = f"(memory : Memory) (ptr : ManagedReference) (state output {H} : Reference)"
AF = f"memory ptr state output {H}"
CUT = f"(cutFrame {AF})"


def numbered(base: str, k: int) -> str:
    return base if k == 0 else f"{base}_{k}"


def kinds() -> str:
    return "[.span 8 true, .reference, " + ", ".join([".word64"] * 59) + ", .word32, .reference, .word32]"


def known_list() -> str:
    lanes = ", ".join(f"some (.i64 v.2[{i}])" for i in range(25))
    return f"[none, none, {lanes}, " + ", ".join(["none"] * 34) + ", some (.i32 v.1), none, some (.i32 b)]"


# Between the two rounds of an iteration, the first round's lanes 0 and 2..24 sit in locals 37..60;
# these are the lanes the second-round steps need from snapshots.
HALF = {37 + k: lane for k, lane in enumerate([0] + list(range(2, 25)))}


def half_list() -> str:
    cells = []
    for index in range(64):
        if index in HALF:
            cells.append(f"some (.i64 x.2[{HALF[index]}])")
        elif index == 61:
            cells.append("some (.i32 x.1)")
        elif index == 63:
            cells.append("some (.i32 b)")
        else:
            cells.append("none")
    return "[" + ", ".join(cells) + "]"


def forget_lemma(name: str, table: str, lanes: dict[int, int], prefix: str) -> str:
    """`knownLocals table` is implied by any chain that holds the listed lanes, round and counter."""
    hyps = " ".join(f"({prefix}{lane} : chain {index} = some (.i64 x.2[{lane}]))"
                    for index, lane in sorted(lanes.items()))
    arms = []
    for index in range(64):
        if index in lanes:
            arms.append(f"  | {index} => simp [{table}] at found; subst found; exact {prefix}{lanes[index]}")
        elif index == 61:
            arms.append(f"  | 61 => simp [{table}] at found; subst found; exact round")
        elif index == 63:
            arms.append(f"  | 63 => simp [{table}] at found; subst found; exact blocks")
        else:
            arms.append(f"  | {index} => simp [{table}] at found")
    arms.append(f"  | _ + 64 => simp [{table}] at found")
    return f"""theorem {name} (b : W32) (x : CIL.W32 × KeccakProof.Round.Lanes) (chain : Nat → Option CIL.Value)
    {hyps}
    (round : chain 61 = some (.i32 x.1)) (blocks : chain 63 = some (.i32 b)) :
    ∀ index value, knownLocals ({table} b x) index = some value → chain index = some value := by
  intro index value found
  simp only [knownLocals] at found
  match index with
""" + "\n".join(arms) + "\n"


def cut_slots() -> str:
    lines = []
    for k in HOME_INDICES:
        kind = ".word32" if k in (61, 63) else ".word64"
        lines.append(f"  have slot{k} : {CUT}.locals[{k}]? = some (.bytes {kind} h{k}) := rfl")
    return "\n".join(lines)


CUT_SLOT_NAMES = ", ".join(f"slot{k}" for k in HOME_INDICES)

HEADER = f"""import {EXTRACTED}
import CIL
import CIL.Verification
import CIL.Safety.LoopScaffold
import CIL.Safety.FrameHomeRenaming
import Nethermind.Core.Crypto.Keccak.Round
import Nethermind.Core.Crypto.Keccak.RoundConstants
"""

PRELUDE = """
open CIL.Safety
open CIL (W32 W64)

namespace KeccakProof.KeccakF1600

set_option maxRecDepth 100000
-- The `bind_*` commands and `cil_contract_steps` elaborate pretty-printed terms; elided subterms
-- (`⋯`) would not round-trip.
set_option pp.deepTerms true
set_option pp.maxSteps 100000000
set_option pp.proofs true
"""

FOOTER = "\nend KeccakProof.KeccakF1600\n"


def frame_module() -> str:
    return HEADER + PRELUDE + f"""
/-! Generated by `../KeccakF1600Scalar.py`; do not edit. The frame of `AbsorbBlocksScalar` at its
    round loop, the loop invariant, and the contract the gate proves. -/

open KeccakProof.RoundConstants (rcBytes createSpan_static)

theorem makeParameterHomes_cons_reference {{activation paramIndex : Nat}}
    {{rest : List (Nat × CIL.LocalKind)}} {{args : List Value}} {{m : Memory}}
    {{reference : ManagedReference}}
    (argAt : args[paramIndex]? = some (.reference reference))
    (formed : formValue m reference = .ok (.reference reference)) :
    makeParameterHomes activation ((paramIndex, .reference) :: rest) args m =
      (do
        let (homes, other, memory) ← makeParameterHomes activation rest args m
        return ((paramIndex, .root (some reference)) :: homes, other, memory)) := by
  simp only [makeParameterHomes, argAt, makeLocal, storeLocal_root m none reference formed,
    Bind.bind, Except.bind, Pure.pure, Except.pure, List.nil_append]

bind_entry entry (memory : Memory) (state : Reference) (wellFormed : memory.WellFormed) :=
  Extracted.method0 with [.reference (.address state), .reference .null, .scalar (.i32 0)]
  from memory allocating wellFormed
  simplifying [makeParameterHomes_cons_reference (activation := memory.nextIdentity) (paramIndex := 1)
    (args := [.reference (.address state), .reference .null, .scalar (.i32 0)]) rfl rfl]

bind_callee rcIndex rcBody := call 0 from Extracted.method0

/-- Every static field of the extracted program is already bound: `KeccakHash` is initialized. -/
def rcLoaded (m : Memory) : Prop :=
  ∀ descriptor ∈ programStaticDescriptors Extracted.program,
    ∃ binding ∈ m.staticBindings, binding.1 = descriptor.identity

/-- A loaded static resolves to its registered binding. -/
theorem staticReference_loaded {{memory after : Memory}} {{descriptor : CIL.StaticDescriptor}}
    {{ref : Reference}} (loaded : rcLoaded memory)
    (selected : descriptor ∈ programStaticDescriptors Extracted.program)
    (resolved : staticReference descriptor memory = .ok (after, ref)) :
    ∃ binding ∈ memory.staticBindings, binding.2 = ref := by
  obtain ⟨b, member, named⟩ := loaded descriptor selected
  cases found : memory.staticBindings.find? (fun binding => binding.1 == descriptor.identity) with
  | none => exact absurd (List.find?_eq_none.mp found b member) (by simp [named])
  | some hit =>
    obtain ⟨-, same, -⟩ := cached_static_reference_checked _ _ _ _ _ _ found resolved
    exact ⟨hit, List.mem_of_find?_eq_some found, same.symm⟩

/-- `RoundConstantsSpan` with `KeccakHash` initialized: the span's reference was bound before the
    call, so it is older than any frame the caller allocates. -/
def rcLoadedContract : MethodContract Unit Reference where
  args _ := []
  results reference := [.span (.address reference) 24]
  pre _ memory := memory.WellFormed ∧
    StaticWorldValid (programStaticDescriptors Extracted.program) memory ∧ rcLoaded memory
  footprint _ := []
  post _ initial final reference := final.WellFormed ∧
    StaticWorldValid (programStaticDescriptors Extracted.program) final ∧
    read final reference 192 1 = .ok rcBytes ∧ ∃ binding ∈ initial.staticBindings, binding.2 = reference

theorem rc_loaded_holds : rcLoadedContract.Holds Extracted.program rcIndex := by
  rintro ⟨⟩ memory ⟨formed, world, loaded⟩
  have sites := program_static_sites_valid Extracted.program rcIndex rcBody rcIndex.found
  have selected := sites _ (List.mem_of_getElem? (i := 0) rfl)
  obtain ⟨after, ref, resolved, nextWorld, binding⟩ := staticReference_valid_result _ _ memory formed
    world selected (by intro h; cases h)
  have cached := staticReference_loaded loaded selected resolved
  have created := createSpan_static 8 [] binding (by decide) (by decide +kernel) (by decide +kernel) 24
    (by decide +kernel)
  have referenceFormed := binding.reference_valid
  cil_contract_steps [rcIndex.found, resolved, created, referenceFormed]
  refine ⟨Confined.ofMemoryBelow (staticReference_preserves_memory_below _ _ _ _ resolved)
      (Nat.le_refl _) (staticReference_nextIdentity_le _ _ _ _ resolved), ref, rfl,
    staticReference_preserves_wellFormed _ _ _ _ formed resolved, nextWorld, ?_, cached⟩
  exact binding.read_of_bytes rfl (by decide +kernel) (by decide +kernel)

theorem spanView_home {{frame : Frame}} {{memory : Memory}} {{index width : Nat}} {{writable : Bool}}
    {{view : Option SpanView}} (slot : frame.locals[index]? = some (.span width writable view)) :
    spanView frame memory (.spanHome index) = loadLocal memory (.span width writable view) := by
  simp [spanView, slot]

theorem state_span_valid {{m : Memory}} {{state : Reference}}
    (valid : ValidCall m [⟨state, 200⟩] [⟨state, 200⟩]) :
    SpanView.validate ⟨.address state, 25, 8, true⟩ m = .ok () :=
  SpanView.validate_of_access (alignment := 1) (writing := true) valid.wellFormed
    (by simpa using valid.writable ⟨state, 200⟩ (by simp)) (by decide) (by decide)

theorem state_span_load {{m : Memory}} {{state : Reference}}
    (valid : ValidCall m [⟨state, 200⟩] [⟨state, 200⟩]) :
    loadLocal m (.span 8 true (some ⟨.address state, 25, 8, true⟩)) =
      .ok (.bufferSpan ⟨.address state, 25, 8, true⟩) :=
  loadLocal_span m _ 8 true (state_span_valid valid) rfl rfl

theorem state_add {{m : Memory}} {{state : Reference}}
    (valid : ValidCall m [⟨state, 200⟩] [⟨state, 200⟩]) (i : Nat) (bound : i < 25) :
    add m state 8 (BitVec.ofNat 64 i) = .ok {{ state with offset := state.offset + 8 * i }} :=
  valid.output_element_add ⟨state, 200⟩ (by simp) 8 i (by decide) (show 8 * i + 8 ≤ 200 by omega)

theorem state_element {{m : Memory}} {{state : Reference}}
    (valid : ValidCall m [⟨state, 200⟩] [⟨state, 200⟩]) (i : Nat) (bound : i < 25) :
    SpanView.element ⟨.address state, 25, 8, true⟩ m i =
      .ok {{ state with offset := state.offset + i * 8 }} := by
  have formed := valid.output_offset_formed ⟨state, 200⟩ (by simp) (i * 8)
    (show i * 8 + 1 ≤ 200 by omega)
  simp only [SpanView.element, state_span_valid valid, bound, formed]
  rfl

abbrev Kinds : List CIL.LocalKind := {kinds()}

/-- The entry frame with the state span in local 0, the round-constant span in local 1 and the
    input reference `ptr` in local 62. -/
abbrev cutFrame {PF} : Frame :=
  {{ entry.frame memory {H} with
    locals := (((entry.frame memory {H}).locals.set 0
      (.span 8 true (some ⟨.address state, 25, 8, true⟩))).set 1 (.root (some (.address output)))).set 62
      (.root (some ptr)) }}

/-- The locals known at the loop header: the lanes, the round counter and the block count `b`. -/
def known (b : W32) (v : CIL.W32 × KeccakProof.Round.Lanes) : List (Option CIL.Value) :=
  {known_list()}

theorem LocalSnapshots.forget {{m : Memory}} {{slots : List LocalSlot}}
    {{known known' : Nat → Option CIL.Value}} (snapshots : LocalSnapshots m slots known)
    (sub : ∀ index value, known' index = some value → known index = some value) :
    LocalSnapshots m slots known' :=
  fun index value found => snapshots index value (sub index value found)

{forget_lemma("known_forget", "known", {2 + i: i for i in range(25)}, "l")}
/-- The locals known between the two rounds of one iteration. -/
def knownHalf (b : W32) (x : CIL.W32 × KeccakProof.Round.Lanes) : List (Option CIL.Value) :=
  {half_list()}

{forget_lemma("half_forget", "knownHalf", HALF, "e")}
theorem Confined.below_after {{footprint : List (Reference × Nat)}} {{first middle last : Memory}}
    (framed : Confined footprint first middle)
    (preserved : MemoryBelow first.nextIdentity middle last)
    (grows : first.nextIdentity ≤ last.nextIdentity) : Confined footprint first last :=
  ⟨grows,
    fun id bound => (preserved.allocations id bound).trans (framed.allocations id bound),
    fun id bound offset outside =>
      (preserved.cells id bound offset).trans (framed.cells id bound offset outside),
    fun id bound offset =>
      (preserved.permissions id bound offset true).trans (framed.writable id bound offset),
    fun id bound offset outside => (preserved.permissions id bound offset false).trans
      (framed.readable id bound offset outside),
    fun id bound offset outside =>
      (preserved.slots id bound offset).trans (framed.slots id bound offset outside)⟩

theorem grows_of_home {{m : Memory}} {{lower : Nat}} {{kinds : List CIL.LocalKind}}
    {{slots : List LocalSlot}} (homes : WritableHomes m lower kinds slots) (formed : m.WellFormed)
    {{index : Nat}} {{kind : CIL.LocalKind}} {{home : Reference}}
    (slot : slots[index]? = some (.bytes kind home)) :
    lower ≤ m.nextIdentity :=
  Nat.le_of_lt (Nat.lt_of_le_of_lt (homes.home_bound index kind home slot)
    (formed.form_bound (access_reference_valid _ _ _ _ _ (homes.writable_at slot))))

abbrev State {P} :=
  FrameState [(state, 200)] memory Kinds (CIL.W32 × KeccakProof.Round.Lanes)
    (fun _ => {CUT}.locals) (known b)

bind_cutpoint header {P} (s : State {A}) :=
  Extracted.method0 matching (· matches .blt _)
  with cutFrame {AF}, [.scalar (.i32 24), .scalar (.i32 s.values.1)], s.memory

def rcWords : List (BitVec (8 * 8)) := LeanVM.Parameters.keccakRC.map UInt64.toBitVec

/-- At round `r` (even, at most 24) the lanes are `r` rounds of the input `a0`. -/
def invariant (a0 : KeccakProof.Round.Lanes) {P} (s : State {A}) : Prop :=
  s.values.2 = KeccakProof.Round.rounds s.values.1.toNat a0 ∧ s.values.1.toNat % 2 = 0 ∧
    s.values.1.toNat ≤ 24 ∧ ValidCall s.memory [⟨state, 200⟩] [⟨state, 200⟩] ∧
    Contents s.memory output 8 rcWords ∧ form s.memory output = .ok output ∧
    output.allocation < memory.nextIdentity

theorem rc_read {{m : Memory}} {{output : Reference}} (contents : Contents m output 8 rcWords)
    (r : Nat) (bound : r < 24) :
    read m (output.element 8 r) 8 1 =
      .ok (numberBytes (LeanVM.Parameters.keccakRC.getD r 0).toNat 8) := by
  have found : rcWords[r]? = some (LeanVM.Parameters.keccakRC.getD r 0).toBitVec := by
    simp [rcWords, List.getElem?_map, List.getD_eq_getElem?_getD,
      List.getElem?_eq_getElem (show r < LeanVM.Parameters.keccakRC.length from bound)]
  simpa using contents r _ found

theorem rc_add {{m : Memory}} {{output : Reference}} (formed : m.WellFormed)
    (contents : Contents m output 8 rcWords) (valid : form m output = .ok output) (r : CIL.W32)
    (bound : r.toNat < 24) :
    add m output 8 (BitVec.ofInt 64 r.toInt) = .ok (output.element 8 r.toNat) :=
  add_int_element formed valid (by omega) (read_access (rc_read contents r.toNat bound))

theorem rcContents {{m : Memory}} {{output : Reference}} (formed : m.WellFormed)
    (loaded : read m output 192 1 = .ok rcBytes) : Contents m output 8 rcWords :=
  Contents.of_read formed (by decide)
    (by simpa [show 8 * rcWords.length = 192 by decide,
      show elementBytes 8 rcWords = rcBytes by decide +kernel] using loaded)

theorem lane_write_confined {{m m' : Memory}} {{state : Reference}} {{i : Nat}} {{x : Nat}}
    (written : write m (state.element 8 i) (numberBytes x 8) 1 = .ok m') (bound : i < 25) :
    Confined [(state, 200)] m m' :=
  Confined.write_within written ⟨(state, 200), List.mem_singleton_self _, rfl,
    by simp [Reference.element], by simp [Reference.element, numberBytes_length]; omega⟩

theorem lane_keep {{m m' : Memory}} {{state : Reference}} {{i j x : Nat}} {{bytes : List (BitVec 8)}}
    (loaded : read m (state.element 8 i) 8 1 = .ok bytes)
    (written : write m (state.element 8 j) (numberBytes x 8) 1 = .ok m') (apart : i ≠ j) :
    read m' (state.element 8 i) 8 1 = .ok bytes :=
  write_preserves_disjoint_read written loaded (by
    simp only [Reference.element, numberBytes_length]
    omega)

/-- The 25 lanes `AbsorbBlocksScalar` loads from the state's bytes. -/
def lanesOf (bytes : List (BitVec 8)) : KeccakProof.Round.Lanes :=
  Vector.ofFn fun i => BitVec.ofNat 64 (byteNumber ((bytes.drop (8 * i.val)).take 8))

theorem lanes_of_contents {{memory : Memory}} {{state : Reference}} {{a : LeanVM.Semantics.KeccakState}}
    (valid : ValidCall memory [⟨state, 200⟩] [⟨state, 200⟩])
    (contents : Contents memory state 8 (a.map UInt64.toBitVec).toList) :
    lanesOf (ArgumentView.bytes ⟨state, 200⟩ memory) = a.map UInt64.toBitVec := by
  apply Vector.ext
  intro i hi
  have loaded := valid.input_word_read ⟨state, 200⟩ (by simp) (8 * i) (by simp; omega)
  have stored := contents i (a.map UInt64.toBitVec)[i] (by simp [hi])
  have same : numberBytes (ArgumentView.word ⟨state, 200⟩ memory (8 * i)).toNat 8 =
      numberBytes (a.map UInt64.toBitVec)[i].toNat 8 := by
    have joined := loaded.symm.trans stored
    simpa using joined
  have numbers := congrArg byteNumber same
  have small : ∀ x : BitVec 64, x.toNat % 256 ^ 8 = x.toNat :=
    fun x => Nat.mod_eq_of_lt (by have := x.isLt; simpa using this)
  rw [byteNumber_numberBytes, byteNumber_numberBytes, small, small, ArgumentView.word_eq] at numbers
  simp only [lanesOf, Vector.getElem_ofFn]
  exact BitVec.eq_of_toNat_eq numbers

/-- `KeccakF1600Scalar`'s call `AbsorbBlocksScalar(ref state, ref null, 0)` applies leanVM's
    Keccak-f[1600] to the 25 little-endian lanes at `state`, writing nothing outside them.

    `KeccakHash` must be initialized (`rcLoaded`): the gate extracts it as initialized, and the
    loop's round-constant span must predate the call's frame. -/
def contract : MethodContract (Reference × LeanVM.Semantics.KeccakState) Unit where
  args input := [.reference (.address input.1), .reference .null, .scalar (.i32 0)]
  results _ := []
  pre input m := ValidCall m [⟨input.1, 200⟩] [⟨input.1, 200⟩] ∧
    Contents m input.1 8 (input.2.map UInt64.toBitVec).toList ∧
    StaticWorldValid (programStaticDescriptors Extracted.program) m ∧ rcLoaded m
  footprint input := [(input.1, 200)]
  post input _ final _ :=
    Contents final input.1 8 ((LeanVM.Semantics.keccakF1600 input.2).map UInt64.toBitVec).toList
""" + FOOTER


def lane_final(i: int) -> str:
    if i == 0:
        return "readback_24"
    expr = numbered("readback", 24 - i)
    for j in range(i - 1, -1, -1):
        expr = f"(lane_keep (i := {i}) (j := {j}) {expr} {numbered('written', 24 - j)} (by decide))"
    return expr


def confined_chain() -> str:
    expr = ("Confined.below_after frame.confined walkBelow "
            "((write_nextIdentity localWrite).symm ▸ frame.confined.grows)")
    for k in range(25):
        expr = f"({expr}).trans (lane_write_confined (i := {24 - k}) {numbered('written', k)} (by decide))"
    return f"({expr}).after_leaveFrame owned"


def finish_module() -> str:
    write_step = f"""  have callNow := ‹ValidCall _ [⟨state, 200⟩] [⟨state, 200⟩]›
  cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) 5 [homes, known, knownLocals, {CUT_SLOT_NAMES},
    frameLength, slot1, slot0, state_span_load callNow, state_add callNow, state_element callNow, stateOld]
"""
    lanes = "\n".join(f"    | {i}, _ => exact {lane_final(i)}" for i in range(25))
    return f"""import {MODULE}.Frame
""" + PRELUDE + f"""
/-! Generated by `../KeccakF1600Scalar.py`; do not edit. -/

set_option maxHeartbeats 0 in
/-- At round 24 of the last block the loop exits, stores the 25 lanes back into the state and
    returns. -/
theorem finish {P} (args : List Value) (v : KeccakProof.Round.Lanes) (m : Memory)
    (frame : LoopFrame [(state, 200)] memory m Kinds {CUT}.locals
      (knownLocals (known b (24, v))))
    (last : ¬ (0 : Int) < (b - 1#32 : BitVec 32).toInt)
    (validM : ValidCall m [⟨state, 200⟩] [⟨state, 200⟩])
    (stateOld : state.allocation < memory.nextIdentity)
    (owned : ∀ id ∈ {CUT}.owned, memory.nextIdentity ≤ id) :
    LoopTerminates Extracted.program 0 args
      (fun final results => results = [] ∧ Contents final state 8 v.toList ∧
        Confined [(state, 200)] memory final)
      (header {A} ⟨(24, v), m, frame⟩) := by
  have frameLength : {CUT}.locals.length = 64 := rfl
{cut_slots()}
  have slot1 : {CUT}.locals[1]? = some (.root (some (.address output))) := rfl
  have slot0 : {CUT}.locals[0]? =
      some (.span 8 true (some ⟨.address state, 25, 8, true⟩)) := rfl
  have homes := frame.homes
  have snaps := frame.snapshots
  have stays : ¬ (24 : Int) < 24 := by decide
  dsimp only [LoopTerminates, header, LoopState.run]
  cil_contract_steps (snapshots := snaps) 8 [homes, known, knownLocals, {CUT_SLOT_NAMES},
    frameLength, slot1, slot0, stays, last, spanView_home]
{write_step * 25}  cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) 1 [homes, known, knownLocals, {CUT_SLOT_NAMES},
    frameLength, slot1, slot0]
  have lanesFinal : ∀ i (bound : i < 25),
      read stored_24 (state.element 8 i) 8 1 = .ok (numberBytes v[i].toNat 8) := by
    intro i bound
    match i, bound with
{lanes}
    | _ + 25, h => exact absurd h (by omega)
  have leaving := leaveFrame_preserves_memory_below {CUT} stored_24 _ owned
  refine ⟨rfl, fun index x found => ?_,
    {confined_chain()}⟩
  have bound : index < 25 := by
    have := (List.getElem?_eq_some_iff.mp found).1
    simpa using this
  have same : v[index] = x := by
    simpa [Vector.getElem?_toList, bound] using found
  subst same
  exact (leaving.read (state.element 8 index) (by simpa using stateOld) 8 1).trans
    (lanesFinal index bound)
""" + FOOTER


def loop_module() -> str:
    rfls26 = " ".join(["rfl"] * 26)
    rfls27 = " ".join(["rfl"] * 27)
    return f"""import {MODULE}.Finish
""" + PRELUDE + f"""
/-! Generated by `../KeccakF1600Scalar.py`; do not edit. -/

/-- What follows the round loop once one block's 24 rounds are done: from the loop header at
    round 24 with lanes `rounds 24 a0`, the method terminates satisfying `post`. -/
def LoopExit (a0 : KeccakProof.Round.Lanes) {P} (args : List Value)
    (post : Memory → List Value → Prop) : Prop :=
  ∀ m (frame : LoopFrame [(state, 200)] memory m Kinds {CUT}.locals
      (knownLocals (known b (24, KeccakProof.Round.rounds 24 a0)))),
    ValidCall m [⟨state, 200⟩] [⟨state, 200⟩] → Contents m output 8 rcWords →
    form m output = .ok output →
    LoopTerminates Extracted.program 0 args post
      (header {A} ⟨(24, KeccakProof.Round.rounds 24 a0), m, frame⟩)

set_option maxHeartbeats 0 in
/-- From the loop header with the invariant, the round loop reaches round 24 with lanes
    `rounds 24 a0`, after which `exit` takes over. Each iteration runs the unrolled double round. -/
theorem loop (a0 : KeccakProof.Round.Lanes) {P} (args : List Value)
    (post : Memory → List Value → Prop) (exit : LoopExit a0 {A} args post)
    (s : State {A}) (valid : invariant a0 {A} s) :
    LoopTerminates Extracted.program 0 args post (header {A} s) := by
  apply loop_terminates_induction Extracted.program 0 args (header {A})
    (invariant a0 {A}) (fun s => 24 - s.values.1.toNat) _ ?_ s valid
  rintro ⟨⟨r, v⟩, m, frame⟩ ⟨lanes, even, atMost, validM, rcM, rcForm, rcOld⟩ recurse
  dsimp only at lanes even atMost validM rcM rcForm
  by_cases done : r.toNat = 24
  · obtain rfl : r = 24 := BitVec.eq_of_toNat_eq (by simpa using done)
    rw [done] at lanes
    subst lanes
    exact exit m frame validM rcM rcForm
  have small : r.toNat + 2 ≤ 24 := by omega
  have below : r.toInt < (24#32 : BitVec 32).toInt := by
    rw [BitVec.toInt_eq_toNat_of_lt (by omega), BitVec.toInt_eq_toNat_of_lt (by decide)]
    have h24 : (24#32 : BitVec 32).toNat = 24 := rfl
    omega
  have rOne : (r + 1).toNat = r.toNat + 1 := by rw [BitVec.toNat_add]; simp; omega
  have rTwo : (r + 2).toNat = r.toNat + 2 := by rw [BitVec.toNat_add]; simp; omega
  have frameLength : {CUT}.locals.length = 64 := rfl
{cut_slots()}
  have slot1 : {CUT}.locals[1]? = some (.root (some (.address output))) := rfl
  have homes := frame.homes
  have snaps := frame.snapshots
  dsimp only [LoopTerminates, header, LoopState.run]
  cil_contract_steps (snapshots := snaps) [homes, below, known, knownLocals, {CUT_SLOT_NAMES},
    frameLength, slot1, rcForm, rcOld]
  have below1 := walkBelow
  have rcAdd := rc_add ‹(_ : Memory).WellFormed› ‹Contents _ output 8 rcWords› ‹form _ output = _› r
    (by omega)
  have rcLoad := rc_read ‹Contents _ output 8 rcWords› r.toNat (by omega)
  cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) 306 [homes, below, known, knownLocals,
    {CUT_SLOT_NAMES}, frameLength, slot1, rcForm, rcOld, rcAdd, rcLoad]
  have below2 := walkBelow
  let c0 := (LeanVM.Parameters.keccakRC[r.toNat]?.getD 0).toBitVec
  have halfSnaps := LocalSnapshots.forget ‹LocalSnapshots _ _ _›
    (half_forget b (r, KeccakProof.Round.round v c0) _ {rfls26})
  cil_contract_steps (snapshots := halfSnaps) [homes, below, knownHalf, knownLocals, {CUT_SLOT_NAMES},
    frameLength, slot1, rcForm, rcOld]
  have below3 := walkBelow
  have rcAdd2 := rc_add ‹(_ : Memory).WellFormed› ‹Contents _ output 8 rcWords› ‹form _ output = _›
    (r + 1) (by omega)
  have rcLoad2 := rc_read ‹Contents _ output 8 rcWords› (r + 1).toNat (by omega)
  cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) 309 [homes, below, knownHalf, knownLocals,
    {CUT_SLOT_NAMES}, frameLength, slot1, rcForm, rcOld, rcAdd2, rcLoad2]
  have below4 := walkBelow
  let c1 := (LeanVM.Parameters.keccakRC[(r + 1).toNat]?.getD 0).toBitVec
  have formedEnd : lastLocalMemory.WellFormed := ‹_›
  have homesEnd : WritableHomes lastLocalMemory memory.nextIdentity Kinds {CUT}.locals :=
    ‹_›
  have snapsEnd := LocalSnapshots.forget ‹LocalSnapshots lastLocalMemory _ _›
    (known_forget b (r + 2, KeccakProof.Round.round (KeccakProof.Round.round v c0) c1) _ {rfls27})
  have confinedEnd : Confined [(state, 200)] memory lastLocalMemory :=
    Confined.below_after frame.confined below1 (grows_of_home homesEnd formedEnd slot2)
  have lanesEnd : KeccakProof.Round.round (KeccakProof.Round.round v c0) c1 =
      KeccakProof.Round.rounds (r + 2).toNat a0 := by
    rw [rTwo, KeccakProof.Round.rounds_add_two _ _ small, ← lanes, ← rOne]
    rfl
  obtain ⟨cost, ⟨final, results⟩, ran, posted⟩ := recurse
    ⟨(r + 2, KeccakProof.Round.round (KeccakProof.Round.round v c0) c1), lastLocalMemory,
      ⟨confinedEnd, formedEnd, homesEnd, snapsEnd⟩⟩
    ⟨lanesEnd, by dsimp only; omega, by dsimp only; omega,
      ‹ValidCall lastLocalMemory _ _›, ‹Contents lastLocalMemory output 8 rcWords›,
      ‹form lastLocalMemory output = _›, rcOld⟩
    (by dsimp only; omega)
  exact ⟨cost, final, results, ran, posted⟩
""" + FOOTER


ENTRY_SLOT_INDICES = list(range(2, 62))


def entry_snapshot_facts() -> str:
    """The `known_forget` premises at the loop header, one per remembered local.

    The loads remember lane `k` as `BitVec.ofNat 64 (byteNumber (List.take 8 (List.drop (8 * k) _)))`;
    `simp` matches that with `lanesOf` directly, where a bare `rfl` would make the unifier unfold
    the state's bytes. The block count (local 63) is the entry's own known value.
    """
    select = "rememberLocal, Nat.reduceEqDiff, ↓reduceIte"
    lanes = "lanesOf, Vector.getElem_ofFn, Nat.reduceMul"
    facts = [f"(by simp only [{select}, {lanes}, List.drop_zero])"]
    facts += [f"(by simp only [{select}, {lanes}])"] * 24
    facts += ["(by simp only [rememberLocal, ↓reduceIte])", f"(by simp only [{select}]; rfl)"]
    return "\n".join(f"      {fact}" for fact in facts)


def entry_module() -> str:
    frame = f"(entry.frame memory {H})"
    slots = "\n".join(
        f"  have slot{k} : {frame}.locals[{k}]? = some (.bytes {'.word32' if k == 61 else '.word64'} h{k}) := rfl"
        for k in ENTRY_SLOT_INDICES)
    slot_names = ", ".join(f"slot{k}" for k in [1] + ENTRY_SLOT_INDICES)
    lane = """  have laneValid := (‹ValidCall _ [⟨state, 200⟩] [⟨state, 200⟩]› : ValidCall _ _ _)
  cil_contract_steps (snapshots := {snaps}) 5 [homesSet, state_span_load laneValid, state_add laneValid,
    state_element laneValid, stateOld, {slots}, List.getElem?_set, List.length_set, frameLength,
    spanView_home]
"""
    lanes = "".join(lane.format(snaps="snapshotsSet" if i == 0 else "‹LocalSnapshots _ _ _›", slots=slot_names)
                    for i in range(25))
    homes_list = ", ".join(H.split())
    cut = f"(cutFrame memory .null state output {H})"
    instance = f"memory .null 0 state output {H}"
    return f"""import {MODULE}.Loop
""" + PRELUDE + f"""
/-! Generated by `../KeccakF1600Scalar.py`; do not edit. -/

set_option maxHeartbeats 0 in
/-- The walk from the method entry through the `RoundConstantsSpan` call and the 25 lane loads to
    the loop header, closed by `loop`. -/
theorem holds : contract.Holds Extracted.program 0 := by
  rintro ⟨state, a⟩ memory ⟨valid, lanes, world, loaded⟩
  dsimp only at valid lanes
  have enter := entry.checked memory state valid.wellFormed
  obtain ⟨{homes_list}, entered, enter⟩ := enter
  have frameLength : {frame}.locals.length = 64 := rfl
{slots}
  have slot1 : {frame}.locals[1]? = some (.root (some .null)) := rfl
  have frame := enter.frame [(state, 200)]
  have spanValid : SpanView.validate ⟨.address state, 25, 8, true⟩ memory = .ok () :=
    SpanView.validate_of_access (alignment := 1) (writing := true) valid.wellFormed
      (by simpa using valid.writable ⟨state, 200⟩ (by simp)) (by decide) (by decide)
  have spanEntered := SpanView.validate_below _ spanValid valid.wellFormed enter.entryMemory.kept
  have worldE := enter.staticWorld _ valid.wellFormed world
  have stateOld : state.allocation < memory.nextIdentity :=
    valid.output_bound (output := ⟨state, 200⟩) (by simp)
  have loadedE : rcLoaded entered := by
    rw [rcLoaded, (enterFrame_setup _ _ _ _ _ enter.setup).registry]
    exact loaded
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, spanEntered, rc_loaded_holds, stateOld,
    loadedE, worldE]
  have rcRead := lastCall.post.2.2.1
  have rcOld : output.allocation < memory.nextIdentity := by
    obtain ⟨binding, member, rfl⟩ := lastCall.post.2.2.2
    rw [(enterFrame_setup _ _ _ _ _ enter.setup).registry] at member
    exact StaticRegistryValid.bounded world.2.2.1 valid.wellFormed binding member
  have rcForm := read_reference_valid _ _ _ _ _ rcRead
  have rcFormValue : formValue called (.address output) = .ok (.reference (.address output)) := by
    simp [formValue_address, rcForm, checkedAt, Except.mapError, Bind.bind, Except.bind, Pure.pure,
      Except.pure]
  have rcStored := storeLocal_root called (some .null) (.address output) rcFormValue
  have validCalled := valid.after_memoryBelow walkBelow lastCall.post.1
  have stateSpan := loadLocal_span called _ 8 true spanEntered rfl rfl
  cil_contract_steps (snapshots := localSnapshots) 2 [rcForm, rcRead, rcFormValue, rcStored, stateOld,
    slot1, step_stloc_root_address, List.getElem?_set, List.length_set, frameLength]
  have snapshotsSet := ((‹LocalSnapshots called _ _› : LocalSnapshots called _ _).set_slot (index := 0)
    (.span 8 true (some ⟨.address state, 25, 8, true⟩)) rfl).set_slot (index := 1)
    (.root (some (.address output))) rfl
  have homesSet := ((‹WritableHomes called _ _ _› : WritableHomes called _ _ _).set_slot 0
    (slot := .span 8 true (some ⟨.address state, 25, 8, true⟩)) (by intro _ _ e; cases e)).set_slot 1
    (slot := .root (some (.address output))) (by intro _ _ e; cases e)
{lanes}  cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) 7 [homesSet, {slot_names},
    List.getElem?_set, List.length_set, frameLength]
  have formedH : storedLocal_25.WellFormed := localFormed_25
  have homesH : WritableHomes storedLocal_25 memory.nextIdentity Kinds {cut}.locals := homesSet
  have grows : memory.nextIdentity ≤ storedLocal_25.nextIdentity :=
    grows_of_home homesH formedH (index := 2) (kind := .word64) (home := h2) rfl
  have snaps := LocalSnapshots.forget localSnapshots_25
    (known_forget 0 (0, lanesOf (ArgumentView.bytes ⟨state, 200⟩ memory)) _
{entry_snapshot_facts()})
  have owned : ∀ id ∈ {cut}.owned, memory.nextIdentity ≤ id :=
    fun id member => ((enterFrame_setup _ _ _ _ _ enter.setup).fresh.2 id member).1
  obtain ⟨cost, ⟨final, results⟩, ran, posted⟩ := loop (lanesOf (ArgumentView.bytes ⟨state, 200⟩ memory))
    {instance} _ _
    (fun m frame validM _ _ => finish {instance} _ _ m frame (by decide) validM stateOld owned)
    ⟨(0, lanesOf (ArgumentView.bytes ⟨state, 200⟩ memory)), storedLocal_25,
      ⟨Confined.ofMemoryBelow walkBelow (Nat.le_refl _) grows, formedH, homesH, snaps⟩⟩
    ⟨rfl, by dsimp only; decide, by dsimp only; decide, ‹ValidCall storedLocal_25 _ _›, rcContents formedH rcRead, rcForm, rcOld⟩
  refine ⟨cost, final, results, ran, posted.2.2, (), posted.1, ?_⟩
  show Contents final state 8 ((LeanVM.Semantics.keccakF1600 a).map UInt64.toBitVec).toList
  rw [KeccakProof.Round.keccakF1600_toBitVec, ← lanes_of_contents valid lanes]
  exact posted.2.1
""" + FOOTER


def main() -> None:
    OUT.mkdir(exist_ok=True)
    for name, text in [("Frame", frame_module()), ("Finish", finish_module()), ("Loop", loop_module()),
                       ("Entry", entry_module())]:
        with open(OUT / f"{name}.lean", "w", encoding="utf-8", newline="\n") as f:
            f.write(SPDX + text)


if __name__ == "__main__":
    main()
