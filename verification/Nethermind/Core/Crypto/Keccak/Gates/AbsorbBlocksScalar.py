#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
"""Writes `AbsorbBlocksScalar/Block.lean`, the block-absorbing walks of the `AbsorbBlocksScalar-scalar`
gate.

The gate reuses the `KeccakF1600-scalar` frame and round loop (`KeccakF1600Scalar/Frame.lean`,
`Loop.lean`, `Finish.lean`): the cut frame there is generic in the input reference (local 62) and
the block count (local 63), and `loop` takes what to do after round 24 as a continuation. This
file adds the walks around the loop, each between two cutpoints and each in continuation-passing
style, so `Absorb.lean` composes them per block without re-stepping any instruction:

- `topEnter`: the block-count test at pc 132, into the first lane;
- `laneStep0` .. `laneStep16`: one lane XOR each (`lane ^= ReadUnaligned<ulong>(input + 8j)`);
- `tailAdvance`, `tailRound`: `input += 136`, then round 0 and the branch to the loop header;
- `next`: after round 24, the block-count decrement and the branch back to pc 132.

It also writes `AbsorbBlocksScalar/Absorb.lean`: `oneBlock` chains those walks into the loop for
one block, `fromTop` inducts on the blocks left, and `absorbHolds` walks from the method entry to
the first block and proves `absorbContract`.

Rerun it after changing anything below (`python3 AbsorbBlocksScalar.py`); the output is checked in.
"""

import os
import sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import KeccakF1600Scalar as G
H, P, A, PF, AF, CUT = G.H, G.P, G.A, G.PF, G.AF, G.CUT
PA = f"(memory : Memory) (p : Reference) (b : W32) (state output {H} : Reference)"
AA = f"memory (.address p) b state output {H}"
CUTA = f"(cutFrame memory (.address p) state output {H})"
SLOTSA = G.cut_slots().replace(CUT, CUTA)
PRELUDE = G.PRELUDE.replace("namespace KeccakProof.KeccakF1600", "open KeccakProof.KeccakF1600\n\nnamespace KeccakProof.Absorb")
FOOTER = G.FOOTER.replace("KeccakProof.KeccakF1600", "KeccakProof.Absorb")

def top_list():
    lanes = ", ".join(f"some (.i64 v[{i}])" for i in range(25))
    return f"[none, none, {lanes}, " + ", ".join(["none"] * 36) + ", some (.i32 b)]"

def top_forget():
    hyps = " ".join(f"(l{i} : chain {2+i} = some (.i64 v[{i}]))" for i in range(25))
    arms = []
    for index in range(64):
        if 2 <= index <= 26:
            arms.append(f"  | {index} => simp [knownTop] at found; subst found; exact l{index-2}")
        elif index == 63:
            arms.append(f"  | 63 => simp [knownTop] at found; subst found; exact blocks")
        else:
            arms.append(f"  | {index} => simp [knownTop] at found")
    arms.append("  | _ + 64 => simp [knownTop] at found")
    return f"""theorem top_forget (b : W32) (v : KeccakProof.Round.Lanes) (chain : Nat → Option CIL.Value)
    {hyps}
    (blocks : chain 63 = some (.i32 b)) :
    ∀ index value, knownLocals (knownTop b v) index = some value → chain index = some value := by
  intro index value found
  simp only [knownLocals] at found
  match index with
""" + "\n".join(arms) + "\n"

NLANES = 17

def lane_cut(k):
    pc = 134 + 7 * k
    pat = ".ldloc _" if k < 17 else ".ldarg 1"
    return f"""bind_cutpoint lane{k} {P} (s : TopState {A}) :=
  Extracted.method0 at {pc} matching (· matches {pat})
  with cutFrame {AF}, [], s.memory
"""

def lane_step(k):
    hyps = " ".join(["rfl"] * 0)
    facts = " ".join([f"(by simp [rememberLocal, knownLocals, knownTop])"] * 25)
    return f"""set_option maxHeartbeats 0 in
theorem laneStep{k} {PA} (args : List Value) (post : Memory → List Value → Prop)
    (s : TopState {AA}) (w : BitVec 64) (inputForm : form s.memory p = .ok p)
    (step : add s.memory p 1 (BitVec.ofInt 64 (0x{8*k:08X}#32 : BitVec 32).toInt) =
      .ok {{ p with offset := p.offset + 1 * (8 * {k}) }})
    (word : read s.memory {{ p with offset := p.offset + 1 * (8 * {k}) }} 8 1 = .ok (numberBytes w.toNat 8))
    (validM : ValidCall s.memory [⟨state, 200⟩] [⟨state, 200⟩])
    (k : ∀ s' : TopState {AA}, s'.values = s.values.set {k} (s.values[{k}] ^^^ w) →
      MemoryBelow memory.nextIdentity s.memory s'.memory →
      ValidCall s'.memory [⟨state, 200⟩] [⟨state, 200⟩] →
      LoopTerminates Extracted.program 0 args post (lane{k+1} {AA} s')) :
    LoopTerminates Extracted.program 0 args post (lane{k} {AA} s) := by
  obtain ⟨v, m, frame⟩ := s
  dsimp only at inputForm validM step word k ⊢
  have frameLength : {CUTA}.locals.length = 64 := rfl
{SLOTSA}
  have slot1 : {CUTA}.locals[1]? = some (.root (some (.address output))) := rfl
  have slot62 : {CUTA}.locals[62]? = some (.root (some (.address p))) := rfl
  have homes := frame.homes
  have snaps := frame.snapshots
  have below := MemoryBelow.refl memory.nextIdentity m
  dsimp only [LoopTerminates, lane{k}, lane{k}.pc]
  unfold LoopState.run
  dsimp only
  cil_contract_steps (snapshots := snaps) 7 [homes, knownTop, knownLocals, {G.CUT_SLOT_NAMES},
    frameLength, slot1, slot62, step, word, formValue_of_form inputForm]
  have formedEnd : storedLocal.WellFormed := localFormed
  have homesEnd : WritableHomes storedLocal memory.nextIdentity Kinds {CUTA}.locals := ‹_›
  have snapsEnd := LocalSnapshots.forget ‹LocalSnapshots storedLocal _ _›
    (top_forget b (v.set {k} (v[{k}] ^^^ w)) _ {facts} rfl)
  have confinedEnd : Confined [(state, 200)] memory storedLocal :=
    Confined.below_after frame.confined below (grows_of_home homesEnd formedEnd slot2)
  obtain ⟨cost, ⟨final, results⟩, ran, posted⟩ :=
    k ⟨v.set {k} (v[{k}] ^^^ w), storedLocal, ⟨confinedEnd, formedEnd, homesEnd, snapsEnd⟩⟩ rfl below
      (by assumption)
  exact ⟨cost, final, results, ran, posted⟩
"""

PB = "{ p with offset := p.offset + 136 }"
AB = f"memory (.address {PB}) b state output {H}"
CUTB = f"(cutFrame memory (.address {PB}) state output {H})"
SLOTSB = G.cut_slots().replace(CUT, CUTB)

def tail():
    return f"""set_option maxHeartbeats 0 in
theorem topEnter {PA} (args : List Value) (post : Memory → List Value → Prop)
    (s : TopState {AA}) (nonzero : b ≠ 0)
    (k : LoopTerminates Extracted.program 0 args post (lane0 {AA} s)) :
    LoopTerminates Extracted.program 0 args post (top {AA} s) := by
  obtain ⟨v, m, frame⟩ := s
  have frameLength : {CUTA}.locals.length = 64 := rfl
{SLOTSA}
  have slot1 : {CUTA}.locals[1]? = some (.root (some (.address output))) := rfl
  have slot62 : {CUTA}.locals[62]? = some (.root (some (.address p))) := rfl
  have homes := frame.homes
  have snaps := frame.snapshots
  dsimp only [LoopTerminates, top, top.pc]
  unfold LoopState.run
  dsimp only
  cil_contract_steps (snapshots := snaps) 2 [homes, knownTop, knownLocals, {G.CUT_SLOT_NAMES},
    frameLength, slot1, slot62, nonzero]
  obtain ⟨cost, ⟨final, results⟩, ran, posted⟩ := k
  exact ⟨cost, final, results, ran, posted⟩

bind_cutpoint advanced {P} (s : TopState {A}) :=
  Extracted.method0 at 257 matching (· matches .ldc_i4 _)
  with cutFrame {AF}, [], s.memory

set_option maxHeartbeats 0 in
theorem tailAdvance {PA} (args : List Value) (post : Memory → List Value → Prop)
    (s : TopState {AA}) (inputForm : form s.memory p = .ok p)
    (advance : add s.memory p 1 (BitVec.ofInt 64 (0x00000088#32 : BitVec 32).toInt) = .ok {PB})
    (endForm : form s.memory {PB} = .ok {PB})
    (validM : ValidCall s.memory [⟨state, 200⟩] [⟨state, 200⟩])
    (k : ∀ s' : TopState {AB}, s'.values = s.values → MemoryBelow memory.nextIdentity s.memory s'.memory →
      ValidCall s'.memory [⟨state, 200⟩] [⟨state, 200⟩] →
      LoopTerminates Extracted.program 0 args post (advanced {AB} s')) :
    LoopTerminates Extracted.program 0 args post (lane17 {AA} s) := by
  obtain ⟨v, m, frame⟩ := s
  dsimp only at inputForm advance endForm validM k ⊢
  have frameLength : {CUTA}.locals.length = 64 := rfl
{SLOTSA}
  have slot1 : {CUTA}.locals[1]? = some (.root (some (.address output))) := rfl
  have slot62 : {CUTA}.locals[62]? = some (.root (some (.address p))) := rfl
  have homes := frame.homes
  have snaps := frame.snapshots
  have below := MemoryBelow.refl memory.nextIdentity m
  dsimp only [LoopTerminates, lane17, lane17.pc]
  unfold LoopState.run
  dsimp only
  cil_contract_steps (snapshots := snaps) 4 [homes, knownTop, knownLocals, {G.CUT_SLOT_NAMES},
    frameLength, slot1, slot62, advance, formValue_of_form inputForm, formValue_of_form endForm]
  obtain ⟨cost, ⟨final, results⟩, ran, posted⟩ :=
    k ⟨v, m, ⟨frame.confined, frame.wellFormed, homes_set_root frame.homes 62 (some (.address {PB})) slot62,
      snapshots_set_root frame.snapshots 62 (some (.address {PB})) slot62⟩⟩ rfl below validM
  exact ⟨cost, final, results, ran, posted⟩

set_option maxHeartbeats 0 in
theorem tailRound {PA} (args : List Value) (post : Memory → List Value → Prop)
    (s : TopState {AA}) (validM : ValidCall s.memory [⟨state, 200⟩] [⟨state, 200⟩])
    (k : ∀ s' : State {AA}, s'.values = (0, s.values) → MemoryBelow memory.nextIdentity s.memory s'.memory →
      ValidCall s'.memory [⟨state, 200⟩] [⟨state, 200⟩] → LoopTerminates Extracted.program 0 args post (header {AA} s')) :
    LoopTerminates Extracted.program 0 args post (advanced {AA} s) := by
  obtain ⟨v, m, frame⟩ := s
  dsimp only at k validM ⊢
  have frameLength : {CUTA}.locals.length = 64 := rfl
{SLOTSA}
  have slot1 : {CUTA}.locals[1]? = some (.root (some (.address output))) := rfl
  have slot62 : {CUTA}.locals[62]? = some (.root (some (.address p))) := rfl
  have homes := frame.homes
  have snaps := frame.snapshots
  have below := MemoryBelow.refl memory.nextIdentity m
  dsimp only [LoopTerminates, advanced, advanced.pc]
  unfold LoopState.run
  dsimp only
  cil_contract_steps (snapshots := snaps) 5 [homes, knownTop, knownLocals, {G.CUT_SLOT_NAMES},
    frameLength, slot1, slot62]
  have formedEnd : storedLocal.WellFormed := localFormed
  have homesEnd : WritableHomes storedLocal memory.nextIdentity Kinds {CUTA}.locals := ‹_›
  have snapsEnd := LocalSnapshots.forget ‹LocalSnapshots storedLocal _ _›
    (known_forget b (0, v) _ (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]) (by simp [rememberLocal, knownLocals, knownTop]))
  have confinedEnd : Confined [(state, 200)] memory storedLocal :=
    Confined.below_after frame.confined below (grows_of_home homesEnd formedEnd slot2)
  obtain ⟨cost, ⟨final, results⟩, ran, posted⟩ :=
    k ⟨(0, v), storedLocal, ⟨confinedEnd, formedEnd, homesEnd, snapsEnd⟩⟩ rfl below (by assumption)
  exact ⟨cost, final, results, ran, posted⟩
"""

LANES = "\n".join(lane_cut(k) for k in range(18)) + "\n" + "\n".join(lane_step(k) for k in range(NLANES)) + "\n" + tail()

out = f"""import Nethermind.Core.Crypto.Keccak.Gates.KeccakF1600Scalar.Frame
""" + PRELUDE + f"""
/-! Generated by `../AbsorbBlocksScalar.py`; do not edit. -/
/-- The locals known at the top of a block: the lanes and the block count `b`. -/
def knownTop (b : W32) (v : KeccakProof.Round.Lanes) : List (Option CIL.Value) :=
  {top_list()}

{top_forget()}
abbrev TopState {P} :=
  FrameState [(state, 200)] memory Kinds KeccakProof.Round.Lanes (fun _ => {CUT}.locals) (knownTop b)

bind_cutpoint top {P} (s : TopState {A}) :=
  Extracted.method0 at 132 matching (· matches .ldarg 2)
  with cutFrame {AF}, [], s.memory

set_option maxHeartbeats 0 in
theorem next {P} (args : List Value) (post : Memory → List Value → Prop)
    (v : KeccakProof.Round.Lanes) (m : Memory)
    (frame : LoopFrame [(state, 200)] memory m Kinds {CUT}.locals (knownLocals (known b (24, v))))
    (more : (0 : Int) < (b - 1#32 : BitVec 32).toInt)
    (k : ∀ s : TopState memory ptr (b - 1#32) state output {H}, s.values = v →
      MemoryBelow memory.nextIdentity m s.memory → ValidCall s.memory [⟨state, 200⟩] [⟨state, 200⟩] →
      LoopTerminates Extracted.program 0 args post (top memory ptr (b - 1#32) state output {H} s))
    (validM : ValidCall m [⟨state, 200⟩] [⟨state, 200⟩]) :
    LoopTerminates Extracted.program 0 args post (header {A} ⟨(24, v), m, frame⟩) := by
  have frameLength : {CUT}.locals.length = 64 := rfl
{G.cut_slots()}
  have slot1 : {CUT}.locals[1]? = some (.root (some (.address output))) := rfl
  have homes := frame.homes
  have snaps := frame.snapshots
  have stays : ¬ (24 : Int) < 24 := by decide
  dsimp only [LoopTerminates, header, LoopState.run]
  cil_contract_steps (snapshots := snaps) 8 [homes, known, knownLocals, {G.CUT_SLOT_NAMES},
    frameLength, slot1, stays, more]
  have formedEnd : storedLocal.WellFormed := localFormed
  have homesEnd : WritableHomes storedLocal memory.nextIdentity Kinds {CUT}.locals := ‹_›
  have snapsEnd := LocalSnapshots.forget ‹LocalSnapshots storedLocal _ _›
    (top_forget (b - 1#32) v _ {" ".join(["rfl"] * 26)})
  have confinedEnd : Confined [(state, 200)] memory storedLocal :=
    Confined.below_after frame.confined walkBelow (grows_of_home homesEnd formedEnd slot2)
  obtain ⟨cost, ⟨final, results⟩, ran, posted⟩ :=
    k ⟨v, storedLocal, ⟨confinedEnd, formedEnd, homesEnd, snapsEnd⟩⟩ rfl walkBelow ‹ValidCall storedLocal _ _›
  exact ⟨cost, final, results, ran, posted⟩

theorem formValue_of_form {{m : Memory}} {{p : Reference}} (formed : form m p = .ok p) :
    formValue m (.address p) = .ok (.reference (.address p)) := by
  simp [formValue_address, formed, checkedAt, Except.mapError, Bind.bind, Except.bind, Pure.pure,
    Except.pure]

/-- Retargeting a byref root local keeps the frame's homes. -/
theorem homes_set_root {{memory : Memory}} {{lower : Nat}} {{kinds : List CIL.LocalKind}}
    {{slots : List LocalSlot}} (homes : WritableHomes memory lower kinds slots) (index : Nat)
    {{old : Option ManagedReference}} (new : Option ManagedReference)
    (found : slots[index]? = some (.root old)) :
    WritableHomes memory lower kinds (slots.set index (.root new)) := by
  induction homes generalizing index with
  | nil => simp at found
  | cons reference kind fresh writable tail ih =>
    cases index with
    | zero => simp at found
    | succ i => exact WritableHomes.cons reference kind fresh writable (ih i (by simpa using found))
  | skip notHome tail ih =>
    cases index with
    | zero => exact WritableHomes.skip (fun _ _ h => by cases h) tail
    | succ i => exact WritableHomes.skip notHome (ih i (by simpa using found))

/-- Retargeting a byref root local keeps every remembered local. -/
theorem snapshots_set_root {{memory : Memory}} {{slots : List LocalSlot}}
    {{known : Nat → Option CIL.Value}} (snapshots : LocalSnapshots memory slots known) (index : Nat)
    {{old : Option ManagedReference}} (new : Option ManagedReference)
    (found : slots[index]? = some (.root old)) :
    LocalSnapshots memory (slots.set index (.root new)) known := by
  intro i value remembered
  obtain ⟨kind, home, stored, number, slot, rest⟩ := snapshots i value remembered
  refine ⟨kind, home, stored, number, ?_, rest⟩
  by_cases same : index = i
  · subst same; rw [found] at slot; cases slot
  · rw [List.getElem?_set_ne same]; exact slot

{LANES}""" + FOOTER
HERE = os.path.dirname(os.path.abspath(__file__))
with open(os.path.join(HERE, 'AbsorbBlocksScalar', 'Block.lean'), 'w', encoding='utf-8', newline='\n') as f:
    f.write(G.SPDX + out)

def chain_lemma():
    vs = ["v"] + [f"v{j}" for j in range(1, 18)]
    hyps = " ".join(f"(e{j} : v{j} = {vs[j-1]}.set {j-1} ({vs[j-1]}[{j-1}] ^^^ w {j-1}))" for j in range(1, 18))
    term = "(xorPrefix_zero v w)"
    for j in range(17):
        term = f"(xorPrefix_step {j} (by decide) {term} e{j+1})"
    return f"""/-- After `j` lane XORs, lanes below `j` hold `v ^^^ w` and the rest still hold `v`. -/
def XorPrefix (v : Lanes) (w : Nat → BitVec 64) (j : Nat) (u : Lanes) : Prop :=
  ∀ i (bound : i < 25), u[i] = if i < j then v[i] ^^^ w i else v[i]

theorem xorPrefix_zero (v : Lanes) (w : Nat → BitVec 64) : XorPrefix v w 0 v := by
  intro i bound; simp

theorem xorPrefix_step {{v u u' : Lanes}} {{w : Nat → BitVec 64}} (j : Nat) (lane : j < 25)
    (done : XorPrefix v w j u) (stored : u' = u.set j (u[j] ^^^ w j)) : XorPrefix v w (j + 1) u' := by
  intro i bound
  subst stored
  have here := done j lane
  have there := done i bound
  simp only [Vector.getElem_set]
  by_cases same : j = i
  · subst same; simp [here]
  · simp only [same, ↓reduceIte, there]
    by_cases below : i < j
    · simp [below, show i < j + 1 by omega]
    · simp [below, show ¬ i < j + 1 by omega]

theorem xorPrefix_done {{v u : Lanes}} {{w : Nat → BitVec 64}} (done : XorPrefix v w 17 u) :
    u = xorBlock v w := by
  apply Vector.ext
  intro i bound
  rw [done i bound]
  simp [xorBlock]

/-- The 17 lane XORs, one `Vector.set` at a time, are `xorBlock`. -/
theorem xor_chain {{v {' '.join(vs[1:])} : Lanes}} {{w : Nat → BitVec 64}}
    {hyps} :
    v17 = xorBlock v w :=
  xorPrefix_done {term}
"""

def below_chain():
    t = 'below1'
    for j in range(2, 18):
        t = f'({t}.trans below{j})'
    return f'({t}.trans belowA).trans belowR'

def one_block():
    BELOW = below_chain()
    A = f"memory (blockAt input i) b state output {H}"
    A1 = f"memory (blockAt input (i + 1)) b state output {H}"
    lines = []
    lines.append(f"""set_option maxHeartbeats 0 in
/-- Block `i`: the block-count test, the 17 lane XORs, the input advance and round 0, then the round
    loop from `xorBlock` of the lanes, ending in `exit`. -/
theorem oneBlock (memory : Memory) (input : Reference) (n : Nat) (state output {H} : Reference)
    (args : List Value) (post : Memory → List Value → Prop)
    (wf : memory.WellFormed) (inV : ValidCall memory [⟨input, 136 * n⟩] [])
    (endForm : form memory (blockAt input n) = .ok (blockAt input n))
    (apart : Apart input (136 * n) (state, 200)) (rcOld : output.allocation < memory.nextIdentity)
    (i : Nat) (inside : i < n) (b : W32) (nonzero : b ≠ 0)
    (s : TopState memory (.address (blockAt input i)) b state output {H})
    (validS : ValidCall s.memory [⟨state, 200⟩] [⟨state, 200⟩])
    (rcS : Contents s.memory output 8 rcWords) (rcFormS : form s.memory output = .ok output)
    (exit : LoopExit (xorBlock s.values (blockWords memory input n i)) memory
      (.address (blockAt input (i + 1))) b state output {H} args post) :
    LoopTerminates Extracted.program 0 args post (top memory (.address (blockAt input i)) b state output {H} s) := by
  have blockForm := block_form inV endForm i (Nat.le_of_lt inside)
  apply topEnter {A} args post s nonzero""")
    prev = "s"
    belows = []
    for j in range(17):
        lines.append(f"""  apply laneStep{j} {A} args post {prev} (blockWords memory input n i {j})
    (Confined.form {prev}.frame.confined wf blockForm)
    (add_confined {prev}.frame.confined wf (lane_add inV i {j} inside (by decide) 0x{8*j:08X}#32 (by decide)))
    (Confined.read_apart {prev}.frame.confined wf (lane_read inV i {j} inside (by decide)) (lane_apart apart i {j} inside (by decide)))
    {"validS" if j == 0 else f"valid{j}"}
  intro s{j+1} e{j+1} below{j+1} valid{j+1}""")
        prev = f"s{j+1}"
        belows.append(f"below{j+1}")
    lines.append(f"""  apply tailAdvance {A} args post s17 (Confined.form s17.frame.confined wf blockForm)
    (add_confined s17.frame.confined wf (block_advance inV endForm i inside))
    (Confined.form s17.frame.confined wf (block_form inV endForm (i + 1) inside)) valid17
  intro sA eA belowA validA
  apply tailRound {A1} args post sA validA
  intro sR eR belowR validR
  have lanes : s17.values = xorBlock s.values (blockWords memory input n i) :=
    xor_chain {' '.join(f'e{j}' for j in range(1, 18))}
  have below := {BELOW}
  refine loop (xorBlock s.values (blockWords memory input n i)) memory (.address (blockAt input (i + 1))) b state output {H} args post exit sR
    ⟨?_, ?_, ?_, validR, contents_below below rcOld rcS, (below.form output rcOld).trans rcFormS, rcOld⟩
  · rw [eR, eA, lanes]; rfl
  · rw [eR]; simp
  · rw [eR]; simp
""")
    return "\n".join(lines)

def from_top():
    return f"""set_option maxHeartbeats 0 in
/-- From the block-count test before block `i`, with `k + 1` blocks left, the method absorbs them
    all and returns with the absorbed lanes in the state. -/
theorem fromTop (memory : Memory) (input : Reference) (n : Nat) (state output {H} : Reference)
    (args : List Value)
    (wf : memory.WellFormed) (inV : ValidCall memory [⟨input, 136 * n⟩] [])
    (endForm : form memory (blockAt input n) = .ok (blockAt input n))
    (apart : Apart input (136 * n) (state, 200)) (rcOld : output.allocation < memory.nextIdentity)
    (stateOld : state.allocation < memory.nextIdentity)
    (owned : ∀ id ∈ (cutFrame memory .null state output {H}).owned, memory.nextIdentity ≤ id)
    (fits : n < 2 ^ 31) (k : Nat) :
    ∀ (i : Nat) (b : W32) (s : TopState memory (.address (blockAt input i)) b state output {H}),
      i + k + 1 = n → b.toNat = k + 1 →
      ValidCall s.memory [⟨state, 200⟩] [⟨state, 200⟩] → Contents s.memory output 8 rcWords →
      form s.memory output = .ok output →
      LoopTerminates Extracted.program 0 args
        (absorbPost memory state (absorbLanes (k + 1) s.values (fun a => blockWords memory input n (i + a))))
        (top memory (.address (blockAt input i)) b state output {H} s) := by
  induction k with
  | zero =>
    intro i b s count bits validS rcS rcFormS
    have last : ¬ (0 : Int) < (b - 1#32 : BitVec 32).toInt := by
      have one : b = 1#32 := by apply BitVec.eq_of_toNat_eq; simpa using bits
      subst one; decide
    exact oneBlock memory input n state output {H} args _ wf inV endForm apart rcOld i (by omega) b
      (by intro zero; subst zero; simp at bits) s validS rcS rcFormS
      (fun m frame validM _ _ => finish memory (.address (blockAt input (i + 1))) b state output {H} args _ m
        frame last validM stateOld owned)
  | succ k ih =>
    intro i b s count bits validS rcS rcFormS
    have lower : (b - 1#32).toNat = k + 1 := by
      rw [BitVec.toNat_sub]; simp; omega
    have more : (0 : Int) < (b - 1#32 : BitVec 32).toInt := by
      rw [BitVec.toInt_eq_toNat_cond]; split <;> omega
    have shift : (fun a => blockWords memory input n (i + (a + 1))) =
        fun a => blockWords memory input n (i + 1 + a) := by
      funext a; congr 1; omega
    show LoopTerminates Extracted.program 0 args
      (absorbPost memory state (absorbLanes (k + 1)
        (KeccakProof.Round.rounds 24 (xorBlock s.values (blockWords memory input n (i + 0))))
        (fun a => blockWords memory input n (i + (a + 1))))) _
    rw [shift]
    exact oneBlock memory input n state output {H} args _ wf inV endForm apart rcOld i (by omega) b
      (by intro zero; subst zero; simp at bits) s validS rcS rcFormS
      (fun m frame validM rcM rcFormM => next memory (.address (blockAt input (i + 1))) b state output {H}
        args _ _ m frame more
        (fun s' values below validS' => values ▸ ih (i + 1) (b - 1#32) s' (by omega) lower validS'
          (contents_below below rcOld rcM) ((below.form output rcOld).trans rcFormM))
        validM)
"""


SWAP = r"""
/-- `AbsorbBlocksScalar`'s byref and block-count parameters live in locals 62 and 63. -/
theorem method0_parameterHomes :
    Extracted.method0.parameterHomes = [(1, .reference), (2, .word32)] := by decide +kernel

/-- Entering with a formed `input` in place of the null byref enters the same frame with local 62
    holding `input`, over the same memory. -/
theorem enterFrame_input {memory entered : Memory} {state input : Reference} {n : W32}
    {frame : Frame}
    (setup : enterFrame Extracted.method0
      [.reference (.address state), .reference .null, .scalar (.i32 n)] memory = .ok (frame, entered))
    (length : frame.locals.length = 64)
    (formed : form memory input = .ok input) (old : input.allocation < memory.nextIdentity) :
    enterFrame Extracted.method0
        [.reference (.address state), .reference (.address input), .scalar (.i32 n)] memory =
      .ok ({ frame with locals := frame.locals.set 62 (.root (some (.address input))) }, entered) := by
  simp only [enterFrame, method0_parameterHomes] at setup ⊢
  cases made : makeSelectedLocals memory.nextIdentity Extracted.method0.opaqueVectorLocals
      Extracted.method0.localKinds Extracted.method0.locals memory with
  | error fault => simp [made, Bind.bind, Except.bind] at setup
  | ok triple =>
    obtain ⟨locals, owned, after⟩ := triple
    have below := (makeSelectedLocals_setup _ _ _ _ _ _ _ _ made).below
    have formedAfter : formValue after (.address input) = .ok (.reference (.address input)) := by
      simp [formValue, checkedAt, below.form input old, formed, Bind.bind, Except.bind, Pure.pure,
        Except.pure, Except.mapError]
    have rootMade : makeLocal memory.nextIdentity .reference .unmodeled after = .ok (.root none, [], after) := rfl
    simp only [made, makeParameterHomes, rootMade, storeLocal_root after none .null rfl,
      storeLocal_root after none (.address input) formedAfter, Bind.bind, Except.bind, Pure.pure,
      Except.pure, List.getElem?_cons_succ, List.getElem?_cons_zero] at setup ⊢
    revert setup
    cases makeLocal memory.nextIdentity CIL.LocalKind.word32 CIL.Value.unmodeled after with
    | error e => simp
    | ok t =>
      obtain ⟨slot, ids, mem⟩ := t
      simp only
      cases storeLocal mem slot (.scalar (.i32 n)) with
      | error e => simp
      | ok u =>
        obtain ⟨slot', mem'⟩ := u
        simp only [Except.ok.injEq, Prod.mk.injEq, and_imp]
        intro same rfl
        subst same
        refine ⟨?_, rfl⟩
        simp at length
        simp [List.set_append_right _ _ (by omega : locals.length ≤ 62), show 62 - locals.length = 0 by omega]
"""

def entry_proof():
    t = G.entry_module()
    body = t[t.index("set_option maxHeartbeats 0 in"):t.index("  cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) 7")]
    head_old = body[:body.index("  have frameLength")]
    head_new = """set_option maxHeartbeats 0 in
/-- The walk from the method entry through the `RoundConstantsSpan` call and the 25 lane loads to
    the block-count test, closed by `fromTop`. -/
theorem absorbHolds : absorbContract.Holds Extracted.program 0 := by
  rintro ⟨state, input, n, a⟩ memory ⟨positive, fits, valid, lanes, inV, apart, endForm, world, loaded⟩
  dsimp only at positive fits valid lanes inV apart endForm
  have enter := entryN.checked memory state (BitVec.ofNat 32 n) valid.wellFormed
  obtain ⟨HOMES, entered, enter⟩ := enter
""".replace("HOMES", ", ".join(H.split()))
    body = head_new + body[len(head_old):]
    body = body.replace("(entry.frame memory", "(entryN.frame memory")
    body = body.replace("(entryN.frame memory " + H + ").locals[", "((entryN.frame memory " + H + ").locals.set 62 (.root (some (.address input))))[")
    body = body.replace("(entryN.frame memory " + H + ").locals.length", "((entryN.frame memory " + H + ").locals.set 62 (.root (some (.address input)))).length")
    L62 = "((entryN.frame memory " + H + ").locals.set 62 (.root (some (.address input))))"
    body = body.replace("(‹WritableHomes called _ _ _› : WritableHomes called _ _ _)", "(homes_set_root (‹WritableHomes called _ _ (entryN.frame memory " + H + ").locals›) 62 (some (.address input)) slot62)")
    body = body.replace("(‹LocalSnapshots called _ _› : LocalSnapshots called _ _)", "(‹LocalSnapshots called " + L62 + " _› : LocalSnapshots called _ _)")
    body = body.replace("  have frame := enter.frame [(state, 200)]\n", """  have slot62 : (entryN.frame memory HS).locals[62]? = some (.root (some .null)) := rfl
  have inputOld : input.allocation < memory.nextIdentity := inV.input_bound (input := ⟨input, 136 * n⟩) (by simp)
  have inputForm : form memory input = .ok input := by
    simpa using inV.input_offset_formed ⟨input, 136 * n⟩ (by simp) 0 (by simp only; omega)
  have setup := enterFrame_input enter.setup rfl inputForm inputOld
  have slot0 : ((entryN.frame memory HS).locals.set 62 (.root (some (.address input))))[0]? =
      some (.span 8 true (some ⟨.null, 0, 8, true⟩)) := rfl
  have entryFrame := enter.frame [(state, 200)]
  have frame : LoopFrame [(state, 200)] memory entered Kinds
      ((entryN.frame memory HS).locals.set 62 (.root (some (.address input)))) _ :=
    ⟨entryFrame.confined, entryFrame.wellFormed,
      homes_set_root entryFrame.homes 62 (some (.address input)) slot62,
      snapshots_set_root entryFrame.snapshots 62 (some (.address input)) slot62⟩
""".replace("HS", H))
    body = body.replace("cil_contract_steps (snapshots := frame.snapshots) [enter.setup,", "cil_contract_steps (snapshots := frame.snapshots) [setup, frame.homes, slot0, slot1, frameLength,")
    facts = ["(by simp only [rememberLocal, ↓reduceIte, lanesOf, Vector.getElem_ofFn, Nat.reduceMul, List.drop_zero])"]
    facts += ["(by simp only [rememberLocal, Nat.reduceEqDiff, ↓reduceIte, lanesOf, Vector.getElem_ofFn, Nat.reduceMul])"] * 24
    facts += ["(by simp only [rememberLocal]; rfl)"]
    facts = "\n".join("      " + f for f in facts)
    cut = f"(cutFrame memory (.address input) state output {H})"
    facts25 = "\n".join(facts.split("\n")[:25])
    blocks_fact = facts.split("\n")[25]
    tail = f"""  have formedH : storedLocal_24.WellFormed := localFormed_24
  have homesH : WritableHomes storedLocal_24 memory.nextIdentity Kinds {cut}.locals := homesSet
  have grows : memory.nextIdentity ≤ storedLocal_24.nextIdentity :=
    grows_of_home homesH formedH (index := 2) (kind := .word64) (home := h2) rfl
  have snaps := LocalSnapshots.forget localSnapshots_24
    (top_forget (BitVec.ofNat 32 n) (lanesOf (ArgumentView.bytes ⟨state, 200⟩ memory)) _
{facts25}
{blocks_fact})
  have owned : ∀ id ∈ (cutFrame memory .null state output {H}).owned, memory.nextIdentity ≤ id :=
    fun id member => ((enterFrame_setup _ _ _ _ _ enter.setup).fresh.2 id member).1
  obtain ⟨cost, ⟨final, results⟩, ran, posted⟩ := fromTop memory input n state output {H} _
    valid.wellFormed inV endForm apart rcOld stateOld owned fits (n - 1) 0 (BitVec.ofNat 32 n)
    ⟨lanesOf (ArgumentView.bytes ⟨state, 200⟩ memory), storedLocal_24,
      ⟨Confined.ofMemoryBelow walkBelow (Nat.le_refl _) grows, formedH, homesH, snaps⟩⟩
    (by omega) (by simp; omega) ‹ValidCall storedLocal_24 _ _› (rcContents formedH rcRead) rcForm
  refine ⟨cost, final, results, ran, posted.2.2, (), posted.1, ?_⟩
  show Contents final state 8 ((KeccakProof.Sponge.absorbBlocks n a
    ((ArgumentView.bytes ⟨input, 136 * n⟩ memory).map UInt8.ofBitVec)).map UInt64.toBitVec).toList
  have roundTrip : ((ArgumentView.bytes ⟨input, 136 * n⟩ memory).map UInt8.ofBitVec).map UInt8.toBitVec =
      ArgumentView.bytes ⟨input, 136 * n⟩ memory := by
    simp [List.map_map, Function.comp_def]
  rw [KeccakProof.Sponge.absorbBlocks_toBitVec n a _ (by simp [LeanVM.Protocol.KeccakHash.rate]),
    roundTrip, ← blockWords_eq, ← lanes_of_contents valid lanes]
  have count : n - 1 + 1 = n := by omega
  have words : (fun i => blockWords memory input n (0 + i)) = blockWords memory input n := by
    funext i; rw [Nat.zero_add]
  have stored := posted.2.1
  rw [count, words] at stored
  exact stored
"""
    return body + tail

HELPERS = r"""
/-- The input reference advanced by `i` whole 136-byte blocks, one `+= 136` at a time as the method
    advances it. -/
def blockAt (input : Reference) : Nat → Reference
  | 0 => input
  | i + 1 => { blockAt input i with offset := (blockAt input i).offset + 136 }

/-- `blockAt` in closed form. -/
theorem blockAt_eq (input : Reference) (i : Nat) :
    blockAt input i = { input with offset := input.offset + 136 * i } := by
  induction i with
  | zero => rfl
  | succ i ih => rw [blockAt, ih]; simp only [Reference.mk.injEq, true_and]; omega

/-- Lane `j` of input block `i`: the little-endian word at byte `136 * i + 8 * j` of the input. -/
def blockWords (memory : Memory) (input : Reference) (n : Nat) (i j : Nat) : BitVec 64 :=
  ArgumentView.word ⟨input, 136 * n⟩ memory (136 * i + 8 * j)

/-- What the method guarantees on return: no results, the lanes `v` in the state, nothing written
    outside it. -/
def absorbPost (memory : Memory) (state : Reference) (v : Lanes) : Memory → List Value → Prop :=
  fun final results => results = [] ∧ Contents final state 8 v.toList ∧
    Confined [(state, 200)] memory final

/-- The input's words are `Sponge.wordsOf` its bytes. -/
theorem blockWords_eq (memory : Memory) (input : Reference) (n : Nat) :
    blockWords memory input n = wordsOf (ArgumentView.bytes ⟨input, 136 * n⟩ memory) := by
  funext i j
  rw [blockWords, ArgumentView.word_eq]
  rfl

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

/-- `Unsafe.Add(ref r, c)` over bytes lands on `r + d` when both ends are formed. -/
theorem add_of_forms {m : Memory} {r : Reference} {d : Nat} {c : W32}
    (formed : form m r = .ok r)
    (target : form m { r with offset := r.offset + d } = .ok { r with offset := r.offset + d })
    (constant : BitVec.ofInt 64 c.toInt = BitVec.ofNat 64 d) :
    add m r 1 (BitVec.ofInt 64 c.toInt) = .ok { r with offset := r.offset + d } := by
  have fits := form_offset_lt target
  have small : d < 2 ^ 64 := by simp only at fits; omega
  have sum : (BitVec.ofNat 64 r.offset + BitVec.ofNat 64 1 * BitVec.ofNat 64 d).toNat = r.offset + d := by
    simp only at fits
    simp [BitVec.toNat_add, BitVec.toNat_ofNat, Nat.mod_eq_of_lt small]
    omega
  simp only [add, formed, constant, sum, Bind.bind, Except.bind]
  exact target

/-- `form` returns the reference it checks. -/
theorem form_self {m : Memory} {r r' : Reference} (formed : form m r = .ok r') : r' = r := by
  unfold CIL.Safety.form at formed
  cases live : liveAllocation m r.allocation with
  | error e => simp [live, Bind.bind, Except.bind] at formed
  | ok a =>
    simp only [live, Bind.bind, Except.bind] at formed
    split at formed
    · simp [Pure.pure, Except.pure] at formed; exact formed.symm
    · simp at formed

/-- Address arithmetic outside the footprint reads the same allocations after a confined walk. -/
theorem add_confined {footprint : List (Reference × Nat)} {before after : Memory} {r r' : Reference}
    {size : Nat} {offset : BitVec 64} (framed : Confined footprint before after)
    (formed : before.WellFormed) (added : add before r size offset = .ok r') :
    add after r size offset = .ok r' := by
  simp only [add, Bind.bind, Except.bind] at added ⊢
  cases first : form before r with
  | error e => simp [first] at added
  | ok r0 =>
    have same := form_self first
    subst same
    rw [first] at added
    simp only at added
    rw [Confined.form framed formed first]
    have result := form_self added
    subst result
    exact Confined.form framed formed added

/-- `Contents` of an allocation below the watermark survive a walk that keeps it. -/
theorem contents_below {watermark : Nat} {m m' : Memory} {base : Reference} {width : Nat}
    {xs : List (BitVec (8 * width))} (below : MemoryBelow watermark m m')
    (old : base.allocation < watermark) (contents : Contents m base width xs) :
    Contents m' base width xs :=
  fun index x found => (below.read (base.element width index) old width 1).trans (contents index x found)

/-- The start of every block, and the end of the last, is formed. -/
theorem block_form {memory : Memory} {input : Reference} {n : Nat}
    (inV : ValidCall memory [⟨input, 136 * n⟩] [])
    (endForm : form memory (blockAt input n) = .ok (blockAt input n)) (i : Nat) (le : i ≤ n) :
    form memory (blockAt input i) = .ok (blockAt input i) := by
  by_cases last : i = n
  · subst last; exact endForm
  · rw [blockAt_eq]
    exact inV.input_offset_formed ⟨input, 136 * n⟩ (by simp) (136 * i) (by simp only; omega)

/-- Lane `j` of block `i`, as the method addresses it. -/
theorem lane_ref (input : Reference) (i j : Nat) :
    { blockAt input i with offset := (blockAt input i).offset + 1 * (8 * j) } =
      { input with offset := input.offset + (136 * i + 8 * j) } := by
  rw [blockAt_eq]; simp only [Reference.mk.injEq, true_and]; omega

/-- Lane `j` of block `i` reads back its little-endian word. -/
theorem lane_read {memory : Memory} {input : Reference} {n : Nat}
    (inV : ValidCall memory [⟨input, 136 * n⟩] []) (i j : Nat) (inside : i < n) (lane : j < 17) :
    read memory { blockAt input i with offset := (blockAt input i).offset + 1 * (8 * j) } 8 1 =
      .ok (numberBytes (blockWords memory input n i j).toNat 8) := by
  rw [lane_ref]
  exact inV.input_word_read ⟨input, 136 * n⟩ (by simp) (136 * i + 8 * j) (by simp only; omega)

/-- `Unsafe.Add(ref block, 8 * j)` lands on lane `j`. -/
theorem lane_add {memory : Memory} {input : Reference} {n : Nat}
    (inV : ValidCall memory [⟨input, 136 * n⟩] []) (i j : Nat) (inside : i < n) (lane : j < 17)
    (c : W32) (constant : BitVec.ofInt 64 c.toInt = BitVec.ofNat 64 (1 * (8 * j))) :
    add memory (blockAt input i) 1 (BitVec.ofInt 64 c.toInt) =
      .ok { blockAt input i with offset := (blockAt input i).offset + 1 * (8 * j) } := by
  apply add_of_forms _ _ constant
  · rw [blockAt_eq]
    exact inV.input_offset_formed ⟨input, 136 * n⟩ (by simp) (136 * i) (by simp only; omega)
  · rw [lane_ref]
    exact inV.input_offset_formed ⟨input, 136 * n⟩ (by simp) (136 * i + 8 * j) (by simp only; omega)

/-- Every lane of every block lies outside the state. -/
theorem lane_apart {input state : Reference} {n : Nat} (apart : Apart input (136 * n) (state, 200))
    (i j : Nat) (inside : i < n) (lane : j < 17) :
    ∀ entry ∈ [(state, 200)],
      Apart { blockAt input i with offset := (blockAt input i).offset + 1 * (8 * j) } 8 entry := by
  intro entry member
  simp only [List.mem_singleton] at member
  subst member
  rw [lane_ref]
  unfold Apart at apart ⊢
  simp only at apart ⊢
  rcases apart with differ | before | after
  · exact Or.inl differ
  · exact Or.inr (Or.inl (by omega))
  · exact Or.inr (Or.inr (by omega))

/-- `input += 136` lands on the next block, or on the end after the last. -/
theorem block_advance {memory : Memory} {input : Reference} {n : Nat}
    (inV : ValidCall memory [⟨input, 136 * n⟩] [])
    (endForm : form memory (blockAt input n) = .ok (blockAt input n)) (i : Nat) (inside : i < n) :
    add memory (blockAt input i) 1 (BitVec.ofInt 64 (0x00000088#32 : BitVec 32).toInt) =
      .ok { blockAt input i with offset := (blockAt input i).offset + 136 } :=
  add_of_forms (block_form inV endForm i (Nat.le_of_lt inside))
    (block_form inV endForm (i + 1) inside) (by decide)
"""

CONTRACT = """
bind_entry entryN (memory : Memory) (state : Reference) (n : W32) (wellFormed : memory.WellFormed) :=
  Extracted.method0 with [.reference (.address state), .reference .null, .scalar (.i32 n)]
  from memory allocating wellFormed
  simplifying [makeParameterHomes_cons_reference (activation := memory.nextIdentity) (paramIndex := 1)
    (args := [.reference (.address state), .reference .null, .scalar (.i32 n)]) rfl rfl]

/-- `AbsorbBlocksScalar(ref state, ref input, n)` for `0 < n < 2^31` input blocks of 136 bytes
    (`input` apart from the state, and its end formable): absorbs the blocks into the 25 lanes,
    permuting after each, without fault and without writing outside the state. -/
def absorbContract : MethodContract (Reference × Reference × Nat × LeanVM.Semantics.KeccakState) Unit where
  args x := [.reference (.address x.1), .reference (.address x.2.1), .scalar (.i32 (BitVec.ofNat 32 x.2.2.1))]
  results _ := []
  pre x m := 0 < x.2.2.1 ∧ x.2.2.1 < 2 ^ 31 ∧ ValidCall m [⟨x.1, 200⟩] [⟨x.1, 200⟩] ∧
    Contents m x.1 8 (x.2.2.2.map UInt64.toBitVec).toList ∧
    ValidCall m [⟨x.2.1, 136 * x.2.2.1⟩] [] ∧ Apart x.2.1 (136 * x.2.2.1) (x.1, 200) ∧
    form m (blockAt x.2.1 x.2.2.1) = .ok (blockAt x.2.1 x.2.2.1) ∧
    StaticWorldValid (programStaticDescriptors Extracted.program) m ∧ rcLoaded m
  footprint x := [(x.1, 200)]
  post x initial final _ := Contents final x.1 8
    ((KeccakProof.Sponge.absorbBlocks x.2.2.1 x.2.2.2
      ((ArgumentView.bytes ⟨x.2.1, 136 * x.2.2.1⟩ initial).map UInt8.ofBitVec)).map UInt64.toBitVec).toList
"""

out = f"""import Nethermind.Core.Crypto.Keccak.Gates.AbsorbBlocksScalar.Block
import Nethermind.Core.Crypto.Keccak.Gates.KeccakF1600Scalar.Loop
import Nethermind.Core.Crypto.Keccak.Gates.KeccakF1600Scalar.Finish
import Nethermind.Core.Crypto.Keccak.Sponge
""" + PRELUDE + """
/-! Generated by `../AbsorbBlocksScalar.py`; do not edit. -/

open KeccakProof.Round (Lanes)
open KeccakProof.Sponge (xorBlock absorbLanes wordsOf)
""" + HELPERS + "\n" + SWAP + "\n" + chain_lemma() + "\n" + one_block() + "\n" + from_top() + CONTRACT + "\n" + entry_proof() + FOOTER
with open(os.path.join(HERE, 'AbsorbBlocksScalar', 'Absorb.lean'), 'w', encoding='utf-8', newline='\n') as f:
    f.write(G.SPDX + out)
