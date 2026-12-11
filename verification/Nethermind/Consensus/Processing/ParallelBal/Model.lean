-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

/-!
# Parallel execution from a block access list equals sequential execution

A model of `BlockProcessor.ParallelBlockValidationTransactionsExecutor` with
`BlockAccessListManager`. A block runs as `n + 2` steps, one per access index of EIP-7928: the
system calls at 0, transaction `i` at `i + 1`, the withdrawals and requests at `n + 1`.

- **Sequential** (`sequential`): each step runs on the state the step before it left, and
  generates the row of writes at its index.
- **Parallel** (`ParallelAccepts`): step `k` runs on the parent state with the suggested rows
  `0..k-1` applied (`BlockAccessListBasedWorldState` at index `k`), in any order. The block is
  accepted when every step succeeds and generates exactly the suggested row `k`
  (`BlockAccessListManager.IncrementalValidation` and `ValidateBlockAccessList`). The state the
  block leaves is the parent with every suggested row applied (`ApplyBal`), not any step's output.

A step is `Nat → σ → Except ε (σ × ρ)`: from a state, the state it leaves and the row it generated,
or an error. `run` is the step of the specification. `work` is the step a parallel worker runs,
which may fail where `run` succeeds (an access the list does not declare), but never succeeds
differently (`Refines`).

The theorems assume one property of each step, `Records`: applying the row a step generated to the
state it ran on gives the state it left. Here a state is what a list describes (balances, nonces,
code and storage), not a step's whole bookkeeping. The model does not prove `Records` of EthLib's
steps; `Rebuild.lean` proves the whole-block consequence that EthLib gives.
-/

namespace BalParallelProof

variable {σ ρ ε : Type}

/-- Run `count` steps in order from `s`, the first at index 0: the state the last one leaves and the
rows they generated, in order, or the first error. -/
def sequential : (Nat → σ → Except ε (σ × ρ)) → σ → Nat → Except ε (σ × List ρ)
  | _, s, 0 => .ok (s, [])
  | run, s, count + 1 =>
    match run 0 s with
    | .error e => .error e
    | .ok (s', row) =>
      match sequential (fun k => run (k + 1)) s' count with
      | .error e => .error e
      | .ok (final, rows) => .ok (final, row :: rows)

/-- The state a parallel worker sees at index `k`: `base` with the rows before `k` applied. -/
def prefixState (apply : σ → ρ → σ) (base : σ) (bal : List ρ) (k : Nat) : σ :=
  (bal.take k).foldl apply base

/-- The state the parallel path leaves: `base` with every row of the list applied (`ApplyBal`). -/
def parallelState (apply : σ → ρ → σ) (base : σ) (bal : List ρ) : σ :=
  bal.foldl apply base

/-- The parallel path accepts the suggested rows `bal` of a block of `steps` steps from `base`.

The list has a row at each index (pre-execution validation bounds the indices), and step `k`, run
on `base` with the rows before `k` applied, succeeds and generates exactly row `k`. The condition is
a conjunction over the steps, so it holds whatever order the workers run them in. -/
structure ParallelAccepts (work : Nat → σ → Except ε (σ × ρ)) (apply : σ → ρ → σ) (steps : Nat)
    (base : σ) (bal : List ρ) : Prop where
  length : bal.length = steps
  rows : ∀ k (hk : k < bal.length), ∃ s', work k (prefixState apply base bal k) = .ok (s', bal[k])

/-- A step records its writes: the row it generates, applied to the state it ran on, gives the
state it leaves. -/
abbrev Records (run : Nat → σ → Except ε (σ × ρ)) (apply : σ → ρ → σ) : Prop :=
  ∀ k s s' row, run k s = .ok (s', row) → apply s row = s'

/-- A worker's step fails or agrees with the specification's step. -/
abbrev Refines (work run : Nat → σ → Except ε (σ × ρ)) : Prop :=
  ∀ k s result, work k s = .ok result → run k s = .ok result

/-! ## The recursive form of acceptance -/

/-- `ParallelAccepts` without the length, one step at a time. -/
def Accepts (apply : σ → ρ → σ) : (Nat → σ → Except ε (σ × ρ)) → σ → List ρ → Prop
  | _, _, [] => True
  | work, s, row :: rows =>
    (∃ s', work 0 s = .ok (s', row)) ∧ Accepts apply (fun k => work (k + 1)) (apply s row) rows

theorem accepts_iff (apply : σ → ρ → σ) :
    ∀ (bal : List ρ) (work : Nat → σ → Except ε (σ × ρ)) (s : σ),
      Accepts apply work s bal ↔
        ∀ k (hk : k < bal.length), ∃ s', work k (prefixState apply s bal k) = .ok (s', bal[k])
  | [], _, _ => by
    constructor
    · intro _ k hk
      exact absurd hk (Nat.not_lt_zero k)
    · intro _
      trivial
  | row :: rows, work, s => by
    simp only [Accepts]
    rw [accepts_iff apply rows]
    constructor
    · rintro ⟨first, rest⟩ k hk
      cases k with
      | zero => simpa [prefixState] using first
      | succ j =>
        have := rest j (by simpa using hk)
        simpa [prefixState] using this
    · intro h
      have h0 := h 0 (by simp)
      simp only [prefixState, List.take_zero, List.foldl_nil, List.getElem_cons_zero] at h0
      refine ⟨h0, fun j hj => ?_⟩
      have := h (j + 1) (by simp [hj])
      simpa [prefixState] using this

theorem length_of_sequential :
    ∀ (count : Nat) (run : Nat → σ → Except ε (σ × ρ)) (s final : σ) (rows : List ρ),
      sequential run s count = .ok (final, rows) → rows.length = count
  | 0, _, _, _, _, h => by
    simp only [sequential] at h
    cases h
    rfl
  | count + 1, run, s, final, rows, h => by
    simp only [sequential] at h
    cases hrun : run 0 s with
    | error e => simp [hrun] at h
    | ok out =>
      obtain ⟨s', row⟩ := out
      cases hrest : sequential (fun k => run (k + 1)) s' count with
      | error e => simp [hrun, hrest] at h
      | ok out' =>
        obtain ⟨final', rows'⟩ := out'
        simp only [hrun, hrest] at h
        cases h
        rw [List.length_cons, length_of_sequential count _ _ _ _ hrest]

theorem sequential_of_accepts (apply : σ → ρ → σ) :
    ∀ (bal : List ρ) (work run : Nat → σ → Except ε (σ × ρ)) (s : σ),
      Records run apply → Refines work run → Accepts apply work s bal →
        sequential run s bal.length = .ok (bal.foldl apply s, bal)
  | [], _, _, _, _, _, _ => by simp [sequential]
  | row :: rows, work, run, s, hrec, hwork, hacc => by
    simp only [Accepts] at hacc
    obtain ⟨⟨s', first⟩, rest⟩ := hacc
    have hrun := hwork 0 s (s', row) first
    have hs := hrec 0 s s' row hrun
    subst hs
    have ih := sequential_of_accepts apply rows (fun k => work (k + 1)) (fun k => run (k + 1))
      (apply s row) (fun k => hrec (k + 1)) (fun k => hwork (k + 1)) rest
    simp [sequential, hrun, ih]

theorem accepts_of_sequential (apply : σ → ρ → σ) :
    ∀ (bal : List ρ) (run : Nat → σ → Except ε (σ × ρ)) (s final : σ),
      Records run apply → sequential run s bal.length = .ok (final, bal) → Accepts apply run s bal
  | [], _, _, _, _, _ => trivial
  | row :: rows, run, s, final, hrec, hseq => by
    simp only [List.length_cons, sequential] at hseq
    cases hrun : run 0 s with
    | error e => simp [hrun] at hseq
    | ok out =>
      obtain ⟨s', row'⟩ := out
      cases hrest : sequential (fun k => run (k + 1)) s' rows.length with
      | error e => simp [hrun, hrest] at hseq
      | ok out' =>
        obtain ⟨final', rows'⟩ := out'
        simp only [hrun, hrest, Except.ok.injEq, Prod.mk.injEq, List.cons.injEq] at hseq
        obtain ⟨-, hrow, hrows⟩ := hseq
        rw [hrows] at hrest
        subst hrow
        have hs := hrec 0 s s' row' hrun
        subst hs
        simp only [Accepts]
        exact ⟨⟨_, hrun⟩, accepts_of_sequential apply rows (fun k => run (k + 1)) _ final'
          (fun k => hrec (k + 1)) hrest⟩

/-! ## The theorems -/

/-- **Parallel execution equals sequential execution.** If the parallel path accepts a block's
suggested rows, then the sequential run of the block succeeds, generates exactly those rows, and
leaves the state the parallel path writes. -/
theorem parallel_sound {work run : Nat → σ → Except ε (σ × ρ)} {apply : σ → ρ → σ} {steps : Nat}
    {base : σ} {bal : List ρ} (hrec : Records run apply) (hwork : Refines work run)
    (h : ParallelAccepts work apply steps base bal) :
    sequential run base steps = .ok (parallelState apply base bal, bal) := by
  obtain ⟨hlen, hrows⟩ := h
  subst hlen
  exact sequential_of_accepts apply bal work run base hrec hwork
    ((accepts_iff apply bal work base).mpr hrows)

/-- **A block access list that differs from the executed one is rejected.** If the sequential run
generates rows other than the suggested ones, the parallel path does not accept them. -/
theorem parallel_rejects_mismatch {work run : Nat → σ → Except ε (σ × ρ)} {apply : σ → ρ → σ}
    {steps : Nat} {base final : σ} {bal rows : List ρ} (hrec : Records run apply)
    (hwork : Refines work run) (hseq : sequential run base steps = .ok (final, rows))
    (hne : rows ≠ bal) : ¬ ParallelAccepts work apply steps base bal := by
  intro h
  rw [parallel_sound hrec hwork h] at hseq
  simp only [Except.ok.injEq, Prod.mk.injEq] at hseq
  exact hne hseq.2.symm

/-- A block whose sequential run fails is rejected by the parallel path too. -/
theorem parallel_rejects_failure {work run : Nat → σ → Except ε (σ × ρ)} {apply : σ → ρ → σ}
    {steps : Nat} {base : σ} {bal : List ρ} {e : ε} (hrec : Records run apply)
    (hwork : Refines work run) (hseq : sequential run base steps = .error e) :
    ¬ ParallelAccepts work apply steps base bal := by
  intro h
  rw [parallel_sound hrec hwork h] at hseq
  cases hseq

/-- When the workers run the specification's steps unguarded, the parallel path accepts exactly the
rows the sequential run generates, and then leaves its state. -/
theorem parallel_iff_sequential {run : Nat → σ → Except ε (σ × ρ)} {apply : σ → ρ → σ}
    {steps : Nat} {base : σ} {bal : List ρ} (hrec : Records run apply) :
    ParallelAccepts run apply steps base bal ↔
      sequential run base steps = .ok (parallelState apply base bal, bal) := by
  constructor
  · exact parallel_sound hrec (fun _ _ _ h => h)
  · intro hseq
    have hlen := length_of_sequential steps run base _ bal hseq
    subst hlen
    exact ⟨rfl, (accepts_iff apply bal run base).mp
      (accepts_of_sequential apply bal run base _ hrec hseq)⟩

/-! ## Witnesses

The hypotheses are satisfiable, and acceptance is not vacuous: a state is a number, a row is the
amount a step adds, and step `k` adds `k + 1`. -/

/-- The witness steps: step `k` adds `k + 1` and generates that amount as its row. -/
def addStep (k : Nat) (s : Nat) : Except Unit (Nat × Nat) := .ok (s + (k + 1), k + 1)

theorem addStep_records : Records addStep (· + ·) := by
  intro k s s' row h
  simp only [addStep, Except.ok.injEq, Prod.mk.injEq] at h
  obtain ⟨h₁, h₂⟩ := h
  show s + row = s'
  omega

example : Refines addStep addStep := fun _ _ _ h => h

example : sequential addStep 10 3 = .ok (16, [1, 2, 3]) := rfl

example : parallelState (· + ·) 10 [1, 2, 3] = 16 := rfl

/-- The rows of a three-step block are accepted from 10, and leave 16 as the sequential run does. -/
example : ParallelAccepts addStep (· + ·) 3 10 [1, 2, 3] :=
  (parallel_iff_sequential addStep_records).mpr rfl

/-- Negative control: a changed row is rejected. -/
example : ¬ ParallelAccepts addStep (· + ·) 3 10 [1, 2, 4] :=
  parallel_rejects_mismatch (steps := 3) (base := 10) (rows := [1, 2, 3]) (final := 16)
    addStep_records (fun _ _ _ h => h) rfl (by decide)

end BalParallelProof
