-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Evm.Precompiles.Eip2537.Calls

/-!
# Sums of decoded items

The MSMs and the pairing check decode a list of items and skip those at infinity. These lemmas
relate EthLib's loops, which decode every item, to the C#'s, which decodes the items whose bytes are
not all zero and drops the items whose scalar is zero.
-/

namespace Eip2537Proof
open EthLib.Base EthLib.Execution.Evm.Precompiles.Bls12381
open EthLib.Cryptography (FieldOps)
open EthLib.Cryptography.Bls (Fp Fp2 G1 G2)

/-! ## Loops as options -/

/-- Each element mapped, or none if any maps to none. -/
def allSome {α β : Type} (f : α → Option β) : List α → Option (List β)
  | [] => some []
  | a :: l => (f a).bind fun b => (allSome f l).map (b :: ·)

/-- A left fold that stops at the first none. -/
def foldOpt {α β : Type} (g : β → α → Option β) : List α → β → Option β
  | [], acc => some acc
  | a :: l, acc => (g acc a).bind (foldOpt g l)

theorem mapM_toOption {ε α β : Type} (f : α → Except ε β) :
    ∀ l : List α, (l.mapM f).toOption = allSome (fun a => (f a).toOption) l
  | [] => rfl
  | a :: l => by
    rw [List.mapM_cons, toOption_bind]
    simp only [allSome]
    cases f a with
    | error e => rfl
    | ok b =>
      show (l.mapM f >>= fun bs => pure (b :: bs)).toOption =
        (allSome (fun a => (f a).toOption) l).map (b :: ·)
      rw [toOption_bind, mapM_toOption f l]
      cases allSome (fun a => (f a).toOption) l <;> rfl

theorem foldlM_toOption {ε α β : Type} (g : β → α → Except ε β) :
    ∀ (l : List α) (acc : β), (l.foldlM g acc).toOption = foldOpt (fun acc a => (g acc a).toOption) l acc
  | [], _ => rfl
  | a :: l, acc => by
    rw [List.foldlM_cons, toOption_bind]
    simp only [foldOpt]
    cases g acc a with
    | error e => rfl
    | ok b => exact foldlM_toOption g l b

/-- Mapping every element first, then folding, is folding the mapped elements. -/
theorem allSome_foldOpt {α β γ : Type} (U : α → Option γ) (S : β → γ → Option β) :
    ∀ (l : List α) (acc : β),
      (allSome U l).bind (fun ps => foldOpt S ps acc) = foldOpt (fun acc x => (U x).bind (S acc)) l acc
  | [], _ => rfl
  | x :: l, acc => by
    cases hx : U x with
    | none => simp [allSome, foldOpt, hx]
    | some p =>
      cases hs : S acc p with
      | none => cases hl : allSome U l <;> simp [allSome, foldOpt, hx, hs, hl]
      | some acc' =>
        have ih := allSome_foldOpt U S l acc'
        cases hl : allSome U l <;> simp [allSome, foldOpt, hx, hs, hl] at ih ⊢ <;> exact ih

/-- A fold whose steps fail only where the element does is the fold of the mapped list. -/
theorem foldOpt_map {α β γ : Type} (g : α → Option γ) (f : β → γ → β) :
    ∀ (l : List α) (acc : β),
      foldOpt (fun acc x => (g x).map (f acc)) l acc = (allSome g l).map (·.foldl f acc)
  | [], _ => rfl
  | x :: l, acc => by
    cases hx : g x with
    | none => simp [foldOpt, allSome, hx]
    | some c =>
      have ih := foldOpt_map g f l (f acc c)
      simp [foldOpt, allSome, hx, ih, Function.comp_def]

theorem allSome_map {α β γ : Type} (g : α → Option β) (h : β → γ) :
    ∀ l : List α, (allSome g l).map (List.map h) = allSome (fun x => (g x).map h) l
  | [] => rfl
  | x :: l => by
    have ih := allSome_map g h l
    cases hx : g x with
    | none => simp [allSome, hx]
    | some b =>
      cases hl : allSome g l <;> simp [allSome, hx, hl] at ih ⊢ <;> simp [← ih]

theorem allSome_congr {α β : Type} {f g : α → Option β} :
    ∀ {l : List α}, (∀ x ∈ l, f x = g x) → allSome f l = allSome g l
  | [], _ => rfl
  | x :: l, same => by
    simp only [allSome]
    rw [same x (by simp), allSome_congr (fun y m => same y (by simp [m]))]

/-! ## Sums up to the point at infinity -/

section
variable {F : Type} [FieldOps F]

/-- Two points both at infinity, or equal. -/
def Same (a b : G1 F) : Prop := (a.isInfinity = true ∧ b.isInfinity = true) ∨ a = b

theorem same_add_inf {a b q : G1 F} (h : Same a b) (hq : q.isInfinity = true) :
    Same (G1.add a q) b := by
  cases ha : a.isInfinity
  · rw [add_inf_right ha hq]
    exact h
  · rw [add_inf_left ha]
    rcases h with ⟨_, hb⟩ | rfl
    · exact Or.inl ⟨hq, hb⟩
    · exact Or.inl ⟨hq, ha⟩

theorem same_add {a b : G1 F} (h : Same a b) (q : G1 F) : Same (G1.add a q) (G1.add b q) := by
  rcases h with ⟨ha, hb⟩ | rfl
  · rw [add_inf_left ha, add_inf_left hb]
    exact Or.inr rfl
  · exact Or.inr rfl

/-- One term of a sum: `acc + [n] P`. -/
def step (acc : G1 F) (term : G1 F × Nat) : G1 F := G1.add acc (G1.mulNat term.1 term.2)

/-- Two optional points: both none, or both some and the same up to infinity. -/
def Related : Option (G1 F) → Option (G1 F) → Prop
  | some x, some y => Same x y
  | none, none => True
  | _, _ => False

/-- An item decoded by `read`: the point, and the scalar's big-endian value. -/
def item (read : List UInt8 → Option (G1 F)) (it : List UInt8 × List UInt8) : Option (G1 F × Nat) :=
  (read it.1).map fun p => (p, ByteOrder.ofBE it.2)

/-- EthLib's sum over every item, against the C#'s over the items whose point bytes are not all zero
    and whose scalar is not zero: an item whose point bytes are all zero reads as the point at
    infinity, and a zero scalar gives it too, so both add nothing. -/
theorem sum_related (zero : (G1.zero : G1 F).isInfinity = true)
    (read : List UInt8 → Option (G1 F)) :
    ∀ (l : List (List UInt8 × List UInt8)) (a b : G1 F),
      (∀ it ∈ l, anyNonzero it.1 = false → read it.1 = some G1.zero) → Same a b →
      Related ((allSome (item read) l).map (·.foldl step a))
        ((allSome (item read) (l.filter fun it => anyNonzero it.1)).map
          fun ds => (ds.filter fun d => d.2 != 0).foldl step b)
  | [], _, _, _, h => h
  | it :: rest, a, b, hz, h => by
    have hz' : ∀ x ∈ rest, anyNonzero x.1 = false → read x.1 = some G1.zero :=
      fun x m => hz x (by simp [m])
    cases kp : anyNonzero it.1
    · have r : read it.1 = some G1.zero := hz it (by simp) kp
      have ih := sum_related zero read rest (step a (G1.zero, ByteOrder.ofBE it.2)) b hz'
        (same_add_inf h (mulNat_inf zero _))
      revert ih
      cases hr : allSome (item read) rest <;>
        cases hk : allSome (item read) (rest.filter fun it => anyNonzero it.1) <;>
        simp [allSome, item, Related, r, hr, hk, kp, List.filter_cons]
    · cases hrd : read it.1 with
      | none => simp [allSome, item, Related, hrd, kp, List.filter_cons]
      | some p =>
        by_cases hn : ByteOrder.ofBE it.2 = 0
        · have ih := sum_related zero read rest (step a (p, ByteOrder.ofBE it.2)) b hz'
            (by rw [step, hn, mulNat_zero]; exact same_add_inf h zero)
          revert ih
          cases hr : allSome (item read) rest <;>
            cases hk : allSome (item read) (rest.filter fun it => anyNonzero it.1) <;>
            simp [allSome, item, Related, hrd, hr, hk, kp, hn, List.filter_cons]
        · have ih := sum_related zero read rest (step a (p, ByteOrder.ofBE it.2))
            (step b (p, ByteOrder.ofBE it.2)) hz' (same_add h _)
          revert ih
          cases hr : allSome (item read) rest <;>
            cases hk : allSome (item read) (rest.filter fun it => anyNonzero it.1) <;>
            simp [allSome, item, Related, hrd, hr, hk, kp, hn, List.filter_cons]

/-- The C#'s sum is over items whose points are finite and whose scalars are not zero. -/
theorem kept_finite (read : List UInt8 → Option (G1 F))
    (finite : ∀ raw p, read raw = some p → anyNonzero raw = true → p.isInfinity = false) :
    ∀ (l : List (List UInt8 × List UInt8)) (ds : List (G1 F × Nat)),
      allSome (item read) (l.filter fun it => anyNonzero it.1) = some ds →
      ∀ d ∈ ds.filter (fun d => d.2 != 0), d.1.isInfinity = false ∧ d.2 ≠ 0
  | [], ds, h => by
    simp [allSome] at h
    subst h
    simp
  | it :: rest, ds, h => by
    cases kp : anyNonzero it.1
    · simp only [List.filter_cons, kp, Bool.false_eq_true, ↓reduceIte] at h
      exact kept_finite read finite rest ds h
    · simp only [List.filter_cons, kp, ↓reduceIte, allSome] at h
      cases hrd : read it.1 with
      | none => simp [item, hrd] at h
      | some p =>
        cases hr : allSome (item read) (rest.filter fun it => anyNonzero it.1) with
        | none => simp [item, hrd, hr] at h
        | some ds' =>
          simp [item, hrd, hr] at h
          subst h
          intro d m
          simp only [List.filter_cons, List.mem_cons] at m
          split at m
          · rcases m with rfl | m
            · exact ⟨finite _ _ hrd kp, by simpa using (by assumption : (ByteOrder.ofBE it.2 != 0) = true)⟩
            · exact kept_finite read finite rest ds' hr d m
          · exact kept_finite read finite rest ds' hr d m

end

end Eip2537Proof
