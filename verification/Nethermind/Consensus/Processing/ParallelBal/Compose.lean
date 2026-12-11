-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Proofs.Blocks.AccessListRebuild
import Nethermind.Consensus.Processing.ParallelBal.Model

/-!
# The model instantiated with EthLib's steps

`Model.lean` proves parallel execution sound for any step that satisfies `Records`. This file
instantiates it with the steps of EthLib's `applyBody` (`Execution/Blocks/Transition`), one per
access index of EIP-7928: the system calls at 0, transaction `i` at `i + 1`, the withdrawals and
requests at `n + 1`.

- A state is a `View`: the balance, nonce, code hash and storage of every account, which is what a
  block access list describes. A row (`Row`) is the change a position records to each of them.
- `Trace` names the body states of EthLib's run at the end of each position. Each of its fields is
  an equation of an EthLib step function, so it is the run itself, not a free choice.
- The row a position generates is what EthLib's `AccessListBuilder` recorded at that index
  (`rowAt`).

`Trace.records` proves `Records` for these steps: a position's row applied to the view it started
from gives the view it left. It needs the hypothesis EthLib's `stateTransition_rebuild` needs, that
every call of the body is `Followable` where `W` allows its storage wipes (`KeepsFollowable`).
`followable_ofBlock` is a witness that `Followable` is satisfiable.

`parallel_eq_stateTransition` composes it with `parallel_sound`: the parallel path accepts the rows
EthLib's run generates, and any rows it accepts are those rows, laid over the parent to give the
state after `stateTransition`.
-/

namespace BalParallelProof

open EthLib.Base
open EthLib.Execution.Evm
open EthLib.Execution.State (BlockState EMPTY_ACCOUNT State TransactionState)
open EthLib.Execution.Transactions
open EthLib.Execution.Blocks
open EthLib.Cryptography.Hash.Keccak (keccak256)

/-! ## A run given by its states and rows -/

section Trace

variable {σ ρ : Type}

open Classical in
/-- The step that, at index `k < steps`, takes the state `states k` to `states (k + 1)` and
generates `rows k`, and fails on any other state. -/
noncomputable def traceRun (steps : Nat) (states : Nat → σ) (rows : Nat → ρ) :
    Nat → σ → Except Unit (σ × ρ) :=
  fun k s => if k < steps ∧ s = states k then .ok (states (k + 1), rows k) else .error ()

theorem traceRun_records {apply : σ → ρ → σ} {steps : Nat} {states : Nat → σ} {rows : Nat → ρ}
    (hchain : ∀ k < steps, apply (states k) (rows k) = states (k + 1)) :
    Records (traceRun steps states rows) apply := by
  intro k s s' row h
  simp only [traceRun] at h
  split at h
  · rename_i hk
    obtain ⟨hk, rfl⟩ := hk
    simp only [Except.ok.injEq, Prod.mk.injEq] at h
    obtain ⟨rfl, rfl⟩ := h
    exact hchain k hk
  · cases h

theorem traceRun_eq {steps : Nat} {states : Nat → σ} {rows : Nat → ρ} {k : Nat}
    (hk : k < steps) : traceRun steps states rows k (states k) = .ok (states (k + 1), rows k) := by
  unfold traceRun
  exact ite_eq_left ⟨hk, rfl⟩

theorem sequential_of_chain {ε : Type} :
    ∀ (count : Nat) (run : Nat → σ → Except ε (σ × ρ)) (states : Nat → σ) (rows : Nat → ρ),
      (∀ k < count, run k (states k) = .ok (states (k + 1), rows k)) →
      sequential run (states 0) count = .ok (states count, (List.range count).map rows)
  | 0, _, _, _, _ => by simp [sequential]
  | count + 1, run, states, rows, h => by
    have h0 : run 0 (states 0) = .ok (states 1, rows 0) := h 0 (Nat.succ_pos count)
    have hrest : sequential (fun k => run (k + 1)) (states 1) count =
        .ok (states (count + 1), (List.range count).map fun k => rows (k + 1)) :=
      sequential_of_chain count (fun k => run (k + 1)) (fun k => states (k + 1))
        (fun k => rows (k + 1)) fun k hk => h (k + 1) (by omega)
    rw [List.range_succ_eq_map, List.map_cons, List.map_map]
    simp only [sequential, h0, hrest]
    all_goals rfl

theorem foldl_of_chain {apply : σ → ρ → σ} :
    ∀ (count : Nat) (states : Nat → σ) (rows : Nat → ρ),
      (∀ k < count, apply (states k) (rows k) = states (k + 1)) →
      ((List.range count).map rows).foldl apply (states 0) = states count
  | 0, _, _, _ => rfl
  | count + 1, states, rows, h => by
    rw [List.range_succ_eq_map, List.map_cons, List.foldl_cons, List.map_map,
      h 0 (Nat.succ_pos count)]
    exact foldl_of_chain count (fun k => states (k + 1)) (fun k => rows (k + 1))
      fun k hk => h (k + 1) (by omega)

/-- Over a run whose steps record their rows, the parallel path accepts exactly the rows the run
generates, and then leaves the state the run leaves. -/
theorem parallel_of_trace {apply : σ → ρ → σ} {steps : Nat} {states : Nat → σ} {rows : Nat → ρ}
    (hchain : ∀ k < steps, apply (states k) (rows k) = states (k + 1)) :
    ParallelAccepts (traceRun steps states rows) apply steps (states 0)
        ((List.range steps).map rows) ∧
      ∀ bal, ParallelAccepts (traceRun steps states rows) apply steps (states 0) bal →
        bal = (List.range steps).map rows ∧ parallelState apply (states 0) bal = states steps := by
  have hseq := sequential_of_chain steps (traceRun steps states rows) states rows
    fun _ hk => traceRun_eq hk
  refine ⟨(parallel_iff_sequential (traceRun_records hchain)).mpr ?_, fun bal h => ?_⟩
  · rw [hseq, parallelState, foldl_of_chain steps states rows hchain]
  · rw [parallel_sound (traceRun_records hchain) (fun _ _ _ hw => hw) h] at hseq
    simp only [Except.ok.injEq, Prod.mk.injEq] at hseq
    exact ⟨hseq.2, hseq.1⟩

end Trace

/-! ## States and rows -/

/-- What a block access list describes of a state: each balance, nonce, code hash and word. -/
@[ext] structure View where
  balance : Address → U256
  nonce : Address → Nat
  codeHash : Address → Hash32
  storage : Address → Bytes32 → U256

/-- The view of a block state. An account it does not hold reads as the empty account. -/
def blockView (block : BlockState) : View :=
  ⟨fun a => ((TransactionState.ofBlock block).getAccount a).balance,
    fun a => ((TransactionState.ofBlock block).getAccount a).nonce,
    fun a => ((TransactionState.ofBlock block).getAccount a).codeHash,
    fun a key => (TransactionState.ofBlock block).getStorage a key⟩

/-- The view of a state. An account it does not hold reads as the empty account. -/
def stateView (state : State) : View :=
  ⟨fun a => ((state.getAccountOptional a).getD EMPTY_ACCOUNT).balance,
    fun a => ((state.getAccountOptional a).getD EMPTY_ACCOUNT).nonce,
    fun a => ((state.getAccountOptional a).getD EMPTY_ACCOUNT).codeHash,
    fun a key => state.getStorage a key⟩

/-- The changes one access index records: the new value of each field it changed. -/
structure Row where
  balance : Address → Option U256
  nonce : Address → Option Nat
  code : Address → Option ByteArray
  storage : Address → Bytes32 → Option U256

/-- Lay a row over a view: each changed field takes its new value (`ApplyBal`, one index). -/
def applyRow (v : View) (r : Row) : View :=
  ⟨fun a => (r.balance a).getD (v.balance a),
    fun a => (r.nonce a).getD (v.nonce a),
    fun a => ((r.code a).map keccak256).getD (v.codeHash a),
    fun a key => (r.storage a key).getD (v.storage a key)⟩

/-- The row the builder recorded at an index. -/
def rowAt (b : AccessListBuilder) (index : UInt32) : Row :=
  ⟨fun a => (b.balances a)[index]?, fun a => (b.nonces a)[index]?,
    fun a => (b.codes a)[index]?, fun a key => (b.slotChanges a key)[index]?⟩

/-! ## `Records` at one index -/

/-- A field the builder follows ends at its change at the index, or where the index began. -/
theorem fieldTracks_records {α β : Type} {view : α → β} {changes : Std.ExtTreeMap UInt32 α}
    {index : UInt32} {base start now : β}
    (h : AccessListBuilder.FieldTracks view changes index base start now) :
    (changes[index]?.map view).getD start = now := by
  cases hat : changes[index]? with
  | none =>
    refine Classical.byContradiction fun hne => ?_
    have hview := h.changed fun heq => hne heq.symm
    rw [hat] at hview
    simp at hview
  | some v =>
    have hne : now ≠ start := fun heq => by
      have := h.unchanged heq
      rw [hat] at this
      cases this
    have hview := h.changed hne
    rw [hat] at hview
    exact Option.some.inj hview

/-- A builder that follows the block state `now` recorded, at its index, the row that takes the
view where the index began to the view of `now`. -/
theorem records_of_tracks {b : AccessListBuilder} {base now : BlockState} (h : b.Tracks base now) :
    applyRow (blockView b.start) (rowAt b b.index) = blockView now := by
  refine View.ext (funext fun a => ?_) (funext fun a => ?_) (funext fun a => ?_)
    (funext fun a => funext fun key => ?_)
  · have := fieldTracks_records (h.balance a)
    rw [Option.map_id_apply] at this
    exact this
  · have := fieldTracks_records (h.nonce a)
    rw [Option.map_id_apply] at this
    exact this
  · exact fieldTracks_records (h.code a)
  · have := fieldTracks_records (h.storage a key)
    rw [Option.map_id_apply] at this
    exact this

/-- **Witness**: a call that writes nothing is `Followable`. -/
theorem followable_ofBlock (block : BlockState) :
    Followable block (TransactionState.ofBlock block) :=
  ⟨rfl, fun _ _ _ => rfl, fun _ _ _ h _ => absurd h (by simp [TransactionState.ofBlock])⟩

/-! ## The calls of one position -/

/-- `W` holds at each address whose storage the block state wiped. -/
def WipesAllowed (W : Address → Prop) (block : BlockState) : Prop :=
  ∀ address ∈ block.storageClears, W address

/-- The second block state keeps each wipe of the first. -/
def ClearsKept (block block' : BlockState) : Prop :=
  ∀ address ∈ block.storageClears, address ∈ block'.storageClears

theorem ClearsKept.trans {a b c : BlockState} (hab : ClearsKept a b)
    (hbc : ClearsKept b c) : ClearsKept a c :=
  fun address h => hbc address (hab address h)

private theorem mem_clears {tx : TransactionState} {address : Address} :
    address ∈ tx.incorporateTxIntoBlock.parent.storageClears ↔
      address ∈ tx.storageClears ∨ address ∈ tx.parent.storageClears :=
  EthLib.Execution.State.mem_foldl_insert _ _ _

/-- The calls from `body` to `body'`, at one position, keep `P` and the wipes, keep the builder's
index and start, and keep it following the block when `W` allows the wipes at `body'`. -/
private structure Keeps (P : BlockState → Prop) (W : Address → Prop) (base : BlockState)
    (body body' : BodyState) : Prop where
  keeps : P body'.block
  clears : ClearsKept body.block body'.block
  tracks : WipesAllowed W body'.block → body.builder.Tracks base body.block →
    body'.builder.Tracks base body'.block
  index : body'.builder.index = body.builder.index
  start : body'.builder.start = body.builder.start

private theorem Keeps.refl {P : BlockState → Prop} {W : Address → Prop} {base : BlockState}
    {body : BodyState} (hP : P body.block) : Keeps P W base body body :=
  ⟨hP, fun _ h => h, fun _ h => h, rfl, rfl⟩

private theorem Keeps.trans {P : BlockState → Prop} {W : Address → Prop} {base : BlockState}
    {body mid body' : BodyState} (h₁ : Keeps P W base body mid) (h₂ : Keeps P W base mid body') :
    Keeps P W base body body' :=
  ⟨h₂.keeps, h₁.clears.trans h₂.clears,
    fun hw ht => h₂.tracks hw (h₁.tracks (fun a hmem => hw a (h₂.clears a hmem)) ht),
    h₂.index.trans h₁.index, h₂.start.trans h₁.start⟩

private theorem Keeps.join {P : BlockState → Prop} {W : Address → Prop} {base : BlockState}
    {body body' : BodyState} {tx : TransactionState} (hstep : KeepsIf P W body.block tx)
    (hjoin : body.join tx = .ok body') : Keeps P W base body body' := by
  obtain ⟨builder, hrecord, rfl⟩ := BodyState.join_eq_ok hjoin
  have hidx := AccessListBuilder.recordTransaction_index hrecord
  refine ⟨hstep.keeps, fun address hmem => ?_, fun hwipes h => ?_, hidx.1, hidx.2⟩
  · rw [← hstep.parent] at hmem
    exact mem_clears.mpr (.inr hmem)
  · exact h.recordTransaction (hstep.follows fun address hmem =>
      hwipes address (mem_clears.mpr (.inl hmem))) hrecord

variable {fork : Fork}

private theorem startSystemCalls_keeps {env : BlockEnvironment fork} {P : BlockState → Prop}
    {W : Address → Prop} {base : BlockState} {parentHash : Hash32} {body body' : BodyState}
    (hkeep : KeepsFollowable env P W) (hP : P body.block)
    (h : startSystemCalls env parentHash body = .ok body') : Keeps P W base body body' := by
  obtain ⟨mid, hFirst, hNoFirst, hSecond, hNoSecond⟩ := startSystemCalls_eq_ok h
  have hmid : Keeps P W base body mid := by
    by_cases hDencun : .dencun ≤ fork
    · obtain ⟨out, hOut, hJoin⟩ := hFirst hDencun
      exact Keeps.join (hkeep.systemCall _ _ _ _ hP hOut) hJoin
    · obtain rfl := hNoFirst hDencun
      exact Keeps.refl hP
  by_cases hPectra : .pectra ≤ fork
  · obtain ⟨out, hOut, hJoin⟩ := hSecond hPectra
    exact hmid.trans (Keeps.join (hkeep.systemCall _ _ _ _ hmid.keeps hOut) hJoin)
  · rw [hNoSecond hPectra]
    exact hmid

private theorem applyTransaction_keeps {env : BlockEnvironment fork} {P : BlockState → Prop}
    {W : Address → Prop} {base : BlockState} {index : Nat} {before after : BodyOutput fork}
    {tx : Transaction} (hkeep : KeepsFollowable env P W) (hP : P before.body.block)
    (h : applyTransaction env index before tx = .ok after) :
    Keeps P W base (before.body.beginIndex (index + 1)) after.body := by
  obtain ⟨included, run, hIncluded, hRun, -, -, hJoin⟩ := applyTransaction_eq_ok h
  exact Keeps.join (body := before.body.beginIndex (index + 1))
    (hkeep.transaction _ _ _ _ _ hP hIncluded hRun) hJoin

private theorem blockRequests_keeps {env : BlockEnvironment fork} {P : BlockState → Prop}
    {W : Address → Prop} {base : BlockState} {depositContract : Address} {logs : List Log}
    {body body' : BodyState} {requests : List ByteArray} (hkeep : KeepsFollowable env P W)
    (hP : P body.block) (h : blockRequests depositContract env body logs = .ok (body', requests)) :
    Keeps P W base body body' := by
  obtain ⟨hNoPectra, hPectra⟩ := blockRequests_eq_ok h
  by_cases hp : .pectra ≤ fork
  · obtain ⟨_, read, -, hRead, hResult⟩ := hPectra hp
    rw [(Prod.mk.inj hResult).1]
    exact foldlM_ok_invariant (fun s : BodyState × List ByteArray => Keeps P W base body s.1)
      (fun s _ s' hs hs' => by
        obtain ⟨out, hOut, hJoin, -⟩ := readRequest_eq_ok hs'
        exact hs.trans
          (Keeps.join (hkeep.systemCall _ _ _ _ hs.keeps (checkedSystemCall_ok hOut).2.1) hJoin))
      (Keeps.refl hP) hRead
  · rw [(Prod.mk.inj (hNoPectra hp)).1]
    exact Keeps.refl hP

/-! ## The positions of a body -/

/-- The body states of EthLib's `applyBody` run from `start` after the DAO transfer, from Paris on:
`outs i` is the output before transaction `i`, `bodies k` the body at the end of position `k`.
Each field is an equation of an EthLib step function, so they determine the run. -/
structure Trace (config : ChainConfig) (env : BlockEnvironment fork)
    (block : Block fork Transaction) (start : BlockState) (outs : Nat → BodyOutput fork)
    (bodies : Nat → BodyState) : Prop where
  /-- Position 0: the system calls, from a new body. -/
  started : startSystemCalls env block.header.parentHash (.init start) = .ok (bodies 0)
  first : outs 0 = ⟨bodies 0, .zero, 0, [], [], []⟩
  /-- Position `i + 1`: transaction `i`. -/
  txs : ∀ i (hi : i < block.transactions.length),
    applyTransaction env i (outs i) block.transactions[i] = .ok (outs (i + 1))
  body_eq : ∀ i ≤ block.transactions.length, (outs i).body = bodies i
  /-- Position `n + 1`: the withdrawals, then the requests. -/
  last : ∃ withdrawn requests,
    (∀ shapella : .shapella ≤ fork, ∃ tx,
      withdrawalState fork (bodies block.transactions.length).block
        (block.withdrawals shapella) = .ok tx ∧
      ((bodies block.transactions.length).beginIndex (block.transactions.length + 1)).join tx =
        .ok withdrawn) ∧
    (¬.shapella ≤ fork →
      withdrawn = (bodies block.transactions.length).beginIndex (block.transactions.length + 1)) ∧
    blockRequests config.depositContractAddress env withdrawn
      (outs block.transactions.length).logs = .ok (bodies (block.transactions.length + 1), requests)

/-- The body as position `k` begins: new at 0, else the body that position `k - 1` left. -/
def entry (start : BlockState) (bodies : Nat → BodyState) : Nat → BodyState
  | 0 => .init start
  | k + 1 => (bodies k).beginIndex (k + 1)

/-- **`Records` holds for EthLib's steps.** Along a trace whose calls keep `P` and are
`Followable` where `W` allows their wipes, position `k`'s row, applied to the view of the block
state it began from, gives the view of the block state it left. -/
theorem Trace.records {config : ChainConfig} {env : BlockEnvironment fork}
    {block : Block fork Transaction} {start : BlockState} {outs : Nat → BodyOutput fork}
    {bodies : Nat → BodyState} {P : BlockState → Prop} {W : Address → Prop}
    (hkeep : KeepsFollowable env P W) (hstart : P start)
    (hlength : block.transactions.length < 2 ^ 32 - 1)
    (htrace : Trace config env block start outs bodies)
    (hwipes : ∀ address ∈ (bodies (block.transactions.length + 1)).block.storageClears,
      W address) :
    ∀ k ≤ block.transactions.length + 1,
      applyRow (blockView (entry start bodies k).block) (rowAt (bodies k).builder (UInt32.ofNat k)) =
        blockView (entry start bodies (k + 1)).block := by
  have hpos : ∀ k, k ≤ block.transactions.length + 1 →
      Keeps P W start (entry start bodies k) (bodies k) := by
    intro k
    induction k with
    | zero => intro _; exact startSystemCalls_keeps hkeep hstart htrace.started
    | succ k ih =>
      intro hk
      have hP : P (bodies k).block := (ih (by omega)).keeps
      by_cases hkn : k < block.transactions.length
      · have hbefore := htrace.body_eq k (by omega)
        have := applyTransaction_keeps (base := start) hkeep (by rw [hbefore]; exact hP)
          (htrace.txs k hkn)
        rw [hbefore, htrace.body_eq (k + 1) (by omega)] at this
        exact this
      · obtain rfl : k = block.transactions.length := by omega
        obtain ⟨withdrawn, requests, hW, hNoW, hR⟩ := htrace.last
        have hw : Keeps P W start
            ((bodies block.transactions.length).beginIndex (block.transactions.length + 1))
            withdrawn := by
          by_cases hShapella : .shapella ≤ fork
          · obtain ⟨tx, hTx, hJoin⟩ := hW hShapella
            exact Keeps.join (hkeep.withdrawals _ _ _ hP hTx) hJoin
          · rw [hNoW hShapella]
            exact Keeps.refl hP
        exact hw.trans (blockRequests_keeps hkeep hw.keeps hR)
  -- Each block state of the body has its wipes among those at the end, which `W` allows.
  have hclear : ∀ d k, k + d = block.transactions.length + 1 →
      ClearsKept (bodies k).block (bodies (block.transactions.length + 1)).block := by
    intro d
    induction d with
    | zero =>
      intro k hk
      obtain rfl : k = block.transactions.length + 1 := by omega
      exact fun _ h => h
    | succ d ih =>
      intro k hk
      exact ClearsKept.trans (hpos (k + 1) (by omega)).clears (ih (k + 1) (by omega))
  have hwipesAt : ∀ k, k ≤ block.transactions.length + 1 → WipesAllowed W (bodies k).block :=
    fun k hk a hmem =>
      hwipes a (hclear (block.transactions.length + 1 - k) k (by omega) a hmem)
  have htracks : ∀ k, k ≤ block.transactions.length + 1 →
      (bodies k).builder.Tracks start (bodies k).block ∧
        (bodies k).builder.index = UInt32.ofNat k := by
    intro k
    induction k with
    | zero =>
      intro hk
      exact ⟨(hpos 0 hk).tracks (hwipesAt 0 hk) (AccessListBuilder.Tracks.init start),
        (hpos 0 hk).index⟩
    | succ k ih =>
      intro hk
      obtain ⟨ht, hi⟩ := ih (by omega)
      have hlt : (bodies k).builder.index < UInt32.ofNat (k + 1) := by
        rw [hi, UInt32.lt_iff_toNat_lt, UInt32.toNat_ofNat_of_lt' (show k < 2 ^ 32 by omega),
          UInt32.toNat_ofNat_of_lt' (show k + 1 < 2 ^ 32 by omega)]
        omega
      exact ⟨(hpos (k + 1) hk).tracks (hwipesAt (k + 1) hk) (ht.beginIndex hlt),
        (hpos (k + 1) hk).index⟩
  intro k hk
  obtain ⟨ht, hi⟩ := htracks k hk
  have hr := records_of_tracks ht
  have hs : (entry start bodies k).builder.start = (entry start bodies k).block := by
    cases k <;> rfl
  rw [hi, (hpos k hk).start, hs] at hr
  exact hr

/-! ## EthLib's run is a trace -/

/-- The bodies of a trace: the outputs' bodies up to `n`, then `last`. -/
def joinBodies (outs : Nat → BodyOutput fork) (n : Nat) (last : BodyState) (k : Nat) :
    BodyState :=
  if k ≤ n then (outs k).body else last

private theorem joinBodies_of_le {outs : Nat → BodyOutput fork} {n k : Nat} {last : BodyState}
    (h : k ≤ n) : joinBodies outs n last k = (outs k).body :=
  ite_eq_left h

private theorem joinBodies_succ {outs : Nat → BodyOutput fork} {n : Nat} {last : BodyState} :
    joinBodies outs n last (n + 1) = last :=
  ite_eq_right (by omega)

/-- A fold over a list with indices passes through one value per element. -/
private theorem zipIdx_foldlM_chain {α β ε : Type} (f : β → α × Nat → Except ε β) :
    ∀ (l : List α) (m : Nat) (before out : β), (l.zipIdx m).foldlM f before = .ok out →
      ∃ outs : Nat → β, outs 0 = before ∧
        (∀ i (hi : i < l.length), f (outs i) (l[i], m + i) = .ok (outs (i + 1))) ∧
        outs l.length = out
  | [], _, before, _, h => by
    simp only [List.zipIdx_nil, List.foldlM_nil, pure, Except.pure, Except.ok.injEq] at h
    exact ⟨fun _ => before, rfl, fun i hi => absurd hi (Nat.not_lt_zero i), h⟩
  | x :: l, m, before, out, h => by
    rw [List.zipIdx_cons, List.foldlM_cons, bind_ok_iff] at h
    obtain ⟨next, hnext, hrest⟩ := h
    obtain ⟨outs, h0, hstep, hlast⟩ := zipIdx_foldlM_chain f l (m + 1) next out hrest
    refine ⟨fun | 0 => before | i + 1 => outs i, rfl, fun i hi => ?_, hlast⟩
    cases i with
    | zero =>
      show f before (x, m + 0) = .ok (outs 0)
      rw [Nat.add_zero, h0]
      exact hnext
    | succ i =>
      have hi' : i < l.length := by simpa using hi
      show f (outs i) (l[i], m + (i + 1)) = .ok (outs (i + 1))
      rw [show m + (i + 1) = m + 1 + i by omega]
      exact hstep i hi'

/-- A block that EthLib's transition accepts, from Paris, runs a trace from the state before it,
whose last body keeps its wipes in the output and has the view of the state after the block. -/
theorem exists_trace {chain : BlockChain} {block : Block fork Transaction} {checkSeal : Bool}
    {post : State} (hParis : .paris ≤ fork) (h : stateTransition chain block checkSeal = .ok post) :
    ∃ hashes output outs bodies,
      recentHashes chain.recent = .ok hashes ∧
      applyBody chain.config (blockEnvironment chain.config hashes block.header) block
        ⟨chain.state, ∅, ∅, ∅, ∅⟩ = .ok output ∧
      Trace chain.config (blockEnvironment chain.config hashes block.header) block
        ⟨chain.state, ∅, ∅, ∅, ∅⟩ outs bodies ∧
      ClearsKept (bodies (block.transactions.length + 1)).block output.block ∧
      blockView (bodies (block.transactions.length + 1)).block = stateView post := by
  obtain ⟨run, rfl⟩ := stateTransition_steps h
  obtain ⟨hashes, hHashes, hOutput, -⟩ := runBody_eq_ok.mp run.bodyOk
  dsimp only [StateTransitionRun.result, BodyResult.post]
  generalize run.body.output = output at hOutput ⊢
  obtain ⟨brun, rfl⟩ := applyBody_steps hOutput
  -- From Paris the DAO transfer keeps the block state at the start.
  have hState : brun.transferred = ⟨chain.state, ∅, ∅, ∅, ∅⟩ :=
    (Except.ok.inj ((daoTransfer_of_paris_le hParis).symm.trans brun.transferredOk)).symm
  have hStarted := brun.startedOk
  rw [hState] at hStarted
  obtain ⟨outs, h0, hstep, hlast⟩ := zipIdx_foldlM_chain
    (fun (before : BodyOutput fork) ((tx, index) : Transaction × Nat) =>
      applyTransaction (blockEnvironment chain.config hashes block.header) index before tx)
    block.transactions 0 _ _ brun.txsOk
  -- From Paris the rewards write nothing.
  have hRewards := brun.rewardedOk
  simp only [payRewards_of_paris_le hParis] at hRewards
  obtain ⟨tx, htx, hrew⟩ := onBlock_eq_ok hRewards
  cases htx
  have hA : ∀ a, (brun.result.block.applyChanges.getAccountOptional a).getD EMPTY_ACCOUNT =
      (TransactionState.ofBlock brun.requested.block).getAccount a := fun a => by
    rw [EthLib.Execution.State.BlockState.getAccountOptional_applyChanges]
    show (TransactionState.ofBlock brun.rewarded).getAccount a = _
    rw [hrew]
    exact EthLib.Execution.State.TransactionState.getAccount_ofBlock_incorporateTxIntoBlock _ _
  have hS : ∀ a key, brun.result.block.applyChanges.getStorage a key =
      (TransactionState.ofBlock brun.requested.block).getStorage a key := fun a key => by
    rw [EthLib.Execution.State.BlockState.getStorage_applyChanges]
    show (TransactionState.ofBlock brun.rewarded).getStorage a key = _
    rw [hrew]
    exact EthLib.Execution.State.TransactionState.getStorage_incorporateTxIntoBlock _ _ _
  refine ⟨hashes, _, outs, joinBodies outs block.transactions.length brun.requested, hHashes,
    hOutput, ⟨?_, ?_, fun i hi => ?_, fun i hi => (joinBodies_of_le hi).symm, ?_⟩, ?_, ?_⟩
  · rw [joinBodies_of_le (Nat.zero_le _), h0]
    exact hStarted
  · rw [joinBodies_of_le (Nat.zero_le _), h0]
  · have := hstep i hi
    rw [Nat.zero_add] at this
    exact this
  · refine ⟨brun.withdrawn, brun.requests, ?_, ?_, ?_⟩
    · rw [joinBodies_of_le (Nat.le_refl _), hlast]
      exact brun.withdrawnOk
    · rw [joinBodies_of_le (Nat.le_refl _), hlast]
      exact brun.withdrawnBefore
    · rw [joinBodies_succ, hlast]
      exact brun.requestedOk
  · rw [joinBodies_succ]
    intro address hmem
    show address ∈ brun.rewarded.storageClears
    rw [hrew]
    exact mem_clears.mpr (.inr hmem)
  · rw [joinBodies_succ]
    refine View.ext (funext fun a => ?_) (funext fun a => ?_) (funext fun a => ?_)
      (funext fun a => funext fun key => ?_)
    · show _ = ((brun.result.block.applyChanges.getAccountOptional a).getD EMPTY_ACCOUNT).balance
      rw [hA]
      rfl
    · show _ = ((brun.result.block.applyChanges.getAccountOptional a).getD EMPTY_ACCOUNT).nonce
      rw [hA]
      rfl
    · show _ = ((brun.result.block.applyChanges.getAccountOptional a).getD EMPTY_ACCOUNT).codeHash
      rw [hA]
      rfl
    · show _ = brun.result.block.applyChanges.getStorage a key
      rw [hS]
      rfl

/-! ## The composition -/

/-- EthLib's step at index `k`, over views: from the view of the block state position `k` began
from, the view it left and the row it recorded; on any other view it fails. That loses nothing for
the model: up to the first row a list gets wrong, each prefix state is the view the run reaches. -/
noncomputable def ethStep (start : BlockState) (bodies : Nat → BodyState) (n : Nat) :
    Nat → View → Except Unit (View × Row) :=
  traceRun (n + 2) (fun k => blockView (entry start bodies k).block)
    (fun k => rowAt (bodies k).builder (UInt32.ofNat k))

/-- The rows EthLib's run records, one per access index. -/
def ethRows (bodies : Nat → BodyState) (n : Nat) : List Row :=
  (List.range (n + 2)).map fun k => rowAt (bodies k).builder (UInt32.ofNat k)

/-- **Parallel execution gives EthLib's state after the block.** From Glamsterdam, take a block
that EthLib's transition accepts, under the hypotheses of `stateTransition_rebuild`. Its run is a
trace on which the parallel path, each step run on the parent with the suggested rows before it
applied, accepts EthLib's rows; and any rows it accepts are those rows, whose application to the
parent is the state `stateTransition` gives. -/
theorem parallel_eq_stateTransition {chain : BlockChain} {block : Block fork Transaction}
    {checkSeal : Bool} {post : State} {P : BlockState → Prop} {W : Address → Prop}
    (hFork : .glamsterdam ≤ fork)
    (hkeep : ∀ hashes, recentHashes chain.recent = .ok hashes →
      KeepsFollowable (blockEnvironment chain.config hashes block.header) P W)
    (hstart : P ⟨chain.state, ∅, ∅, ∅, ∅⟩) (hlength : block.transactions.length < 2 ^ 32 - 1)
    (hwipes : ∀ hashes output, recentHashes chain.recent = .ok hashes →
      applyBody chain.config (blockEnvironment chain.config hashes block.header) block
        ⟨chain.state, ∅, ∅, ∅, ∅⟩ = .ok output →
      ∀ address ∈ output.block.storageClears, W address)
    (h : stateTransition chain block checkSeal = .ok post) :
    ∃ hashes outs bodies,
      recentHashes chain.recent = .ok hashes ∧
      Trace chain.config (blockEnvironment chain.config hashes block.header) block
        ⟨chain.state, ∅, ∅, ∅, ∅⟩ outs bodies ∧
      ParallelAccepts (ethStep ⟨chain.state, ∅, ∅, ∅, ∅⟩ bodies block.transactions.length) applyRow
        (block.transactions.length + 2) (blockView ⟨chain.state, ∅, ∅, ∅, ∅⟩)
        (ethRows bodies block.transactions.length) ∧
      ∀ bal, ParallelAccepts (ethStep ⟨chain.state, ∅, ∅, ∅, ∅⟩ bodies block.transactions.length)
          applyRow (block.transactions.length + 2) (blockView ⟨chain.state, ∅, ∅, ∅, ∅⟩) bal →
        bal = ethRows bodies block.transactions.length ∧
          parallelState applyRow (blockView ⟨chain.state, ∅, ∅, ∅, ∅⟩) bal = stateView post := by
  have hParis : Fork.paris ≤ fork := Nat.le_trans (by decide) hFork
  obtain ⟨hashes, output, outs, bodies, hHashes, hOutput, htrace, hclears, hview⟩ :=
    exists_trace hParis h
  have hrec := htrace.records (hkeep hashes hHashes) hstart hlength
    fun a hmem => hwipes hashes output hHashes hOutput a (hclears a hmem)
  obtain ⟨haccept, hsound⟩ := parallel_of_trace (apply := applyRow)
    (steps := block.transactions.length + 2)
    (states := fun k => blockView (entry ⟨chain.state, ∅, ∅, ∅, ∅⟩ bodies k).block)
    (rows := fun k => rowAt (bodies k).builder (UInt32.ofNat k))
    fun k hk => hrec k (by omega)
  refine ⟨hashes, outs, bodies, hHashes, htrace, haccept, fun bal hbal => ?_⟩
  obtain ⟨hrows, hstate⟩ := hsound bal hbal
  exact ⟨hrows, hstate.trans hview⟩

end BalParallelProof
