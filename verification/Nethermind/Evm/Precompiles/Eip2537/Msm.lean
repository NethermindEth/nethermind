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
theorem kept_finite (read : List UInt8 → Option (G1 F)) :
    ∀ l : List (List UInt8 × List UInt8),
      (∀ it ∈ l, ∀ p, read it.1 = some p → anyNonzero it.1 = true → p.isInfinity = false) →
      ∀ ds : List (G1 F × Nat), allSome (item read) (l.filter fun it => anyNonzero it.1) = some ds →
      ∀ d ∈ ds.filter (fun d => d.2 != 0), d.1.isInfinity = false ∧ d.2 ≠ 0
  | [], _, ds, h => by
    simp [allSome] at h
    subst h
    simp
  | it :: rest, finite, ds, h => by
    have finite' : ∀ x ∈ rest, ∀ p, read x.1 = some p → anyNonzero x.1 = true →
        p.isInfinity = false :=
      fun x m => finite x (by simp [m])
    cases kp : anyNonzero it.1
    · simp only [List.filter_cons, kp, Bool.false_eq_true, ↓reduceIte] at h
      exact kept_finite read rest finite' ds h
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
          rw [List.filter_cons] at m
          split at m
          · rename_i nz
            rcases List.mem_cons.mp m with rfl | m
            · exact ⟨finite it (by simp) p hrd kp, by simpa using nz⟩
            · exact kept_finite read rest finite' ds' hr d m
          · exact kept_finite read rest finite' ds' hr d m

end

/-! ## Lists of items -/

theorem allSome_comp {α β γ : Type} (g : β → Option γ) (h : α → β) :
    ∀ l : List α, allSome g (l.map h) = allSome (fun x => g (h x)) l
  | [] => rfl
  | x :: l => by simp only [List.map_cons, allSome, allSome_comp g h l]

theorem option_map_bind {α β γ : Type} (x : Option α) (f : α → Option β) (g : β → γ) :
    (x.bind f).map g = x.bind fun a => (f a).map g := by
  cases x <;> rfl

theorem chunk_length (size n : Nat) : ∀ bytes : List UInt8, n * size ≤ bytes.length →
    ∀ c ∈ chunks size n bytes, c.length = size := by
  induction n with
  | zero =>
    intro bytes _ c m
    simp [chunks] at m
  | succ n ih =>
    intro bytes h c m
    simp only [chunks, List.mem_cons] at m
    rw [Nat.succ_mul] at h
    rcases m with rfl | m
    · rw [List.length_take]
      omega
    · exact ih (bytes.drop size) (by rw [List.length_drop]; omega) c m

/-- The point bytes of every item of a call whose length is a multiple of the item size. -/
theorem items_point_length {itemBytes pointBytes : Nat} {input : List UInt8}
    (within : pointBytes ≤ itemBytes) :
    ∀ it ∈ items itemBytes pointBytes input, it.1.length = pointBytes := by
  intro it m
  simp only [items, List.mem_map] at m
  obtain ⟨c, mc, rfl⟩ := m
  have lc := chunk_length itemBytes (input.length / itemBytes) input
    (Nat.div_mul_le_self input.length itemBytes) c mc
  simp only [List.length_take, lc]
  omega

theorem anyNonzero_ofBE (bytes : List UInt8) : (ByteOrder.ofBE bytes != 0) = anyNonzero bytes := by
  cases h : anyNonzero bytes
  · simp [(anyNonzero_eq_false_iff_ofBE bytes).mp h]
  · have nz : ByteOrder.ofBE bytes ≠ 0 := fun z => by
      rw [(anyNonzero_eq_false_iff_ofBE bytes).mpr z] at h
      cases h
    simp [nz]

/-- The C# drops the zero scalars by their bytes, the proof by their values. -/
theorem filter_scalars {P : Type} : ∀ ds : List (P × List UInt8),
    (ds.filter fun d => anyNonzero d.2).map (fun d => (d.1, ByteOrder.ofBE d.2)) =
      (ds.map fun d => (d.1, ByteOrder.ofBE d.2)).filter fun d => d.2 != 0
  | [] => rfl
  | d :: ds => by
    have ih := filter_scalars ds
    simp only [List.filter_cons, List.map_cons, anyNonzero_ofBE]
    cases anyNonzero d.2 <;> simp [ih]

/-! ## G1MSM -/

/-- EthLib's reading of a G1 point with the subgroup check, as an option. -/
def g1Read (raw : List UInt8) : Option G1 := (readG1 true raw).toOption

theorem g1Read_zero (lemmas : EthLibLemmas) {raw : List UInt8} (length : raw.length = blsG1Bytes)
    (zero : anyNonzero raw = false) : g1Read raw = some G1.zero := by
  have halves : raw = List.replicate 64 0 ++ List.replicate 64 0 := by
    rw [(anyNonzero_eq_false_iff raw).mp zero, length, List.replicate_append_replicate]
  have ok : fpsOk [List.replicate 64 (0 : UInt8), List.replicate 64 0] = true := by decide +kernel
  have both : (valueZero (List.replicate 64 (0 : UInt8)) && valueZero (List.replicate 64 0)) = true :=
    by decide +kernel
  unfold g1Read
  rw [halves, readG1_append lemmas true (List.length_replicate ..) (List.length_replicate ..),
    ite_eq_left ok]
  unfold g1Outcome
  rw [ite_eq_left both]

theorem g1Read_finite (lemmas : EthLibLemmas) {raw : List UInt8} (length : raw.length = blsG1Bytes)
    {p : G1} (read : g1Read raw = some p) (nonzero : anyNonzero raw = true) :
    p.isInfinity = false := by
  obtain ⟨encoded, rfl | ⟨x, y, _, rfl⟩⟩ := readG1_some lemmas length read
  · rw [g1Encode_inf g1Zero_isInfinity] at encoded
    subst encoded
    exact absurd nonzero (by decide)
  · exact g1One_isInfinity x y

/-- Two points the same up to infinity encode the same. -/
theorem g1Encode_same {a b : G1} (h : Same a b) : g1Encode a = g1Encode b := by
  rcases h with ⟨ha, hb⟩ | rfl
  · rw [g1Encode_inf ha, g1Encode_inf hb]
  · rfl

/-- EthLib's sum over decoded pairs, as an option. -/
theorem g1Msm_toOption (pairs : List (List UInt8 × List UInt8)) :
    (EthLib.Execution.Evm.Precompiles.Bls12381.g1Msm pairs).toOption =
      foldOpt (fun acc (pair : List UInt8 × List UInt8) =>
        (bytesToG1 pair.1 true).toOption.map fun p => step acc (p, ByteOrder.ofBE pair.2))
        pairs G1.zero := by
  unfold EthLib.Execution.Evm.Precompiles.Bls12381.g1Msm
  rw [foldlM_toOption]
  congr 1
  funext acc pair
  obtain ⟨raw, scalar⟩ := pair
  dsimp only
  cases bytesToG1 raw true <;> rfl

/-- EthLib's G1MSM, on a call of a valid length with its price paid: the sum over every item. -/
theorem bls12G1Msm_eq (input : List UInt8) {gas : Nat} (nonempty : input.length ≠ 0)
    (multiple : input.length % blsG1ItemBytes = 0)
    (notLess : ¬gas < bls12G1MsmGas (input.length / blsG1ItemBytes)) :
    (bls12G1Msm ⟨input.toArray⟩ gas).toOption.map (·.data.toList) =
      ((allSome (item g1Read) (items blsG1ItemBytes blsG1Bytes input)).map
        (·.foldl step G1.zero)).map g1Encode := by
  have unfolded : bls12G1Msm ⟨input.toArray⟩ gas =
      ((chunks blsG1ItemBytes (input.length / blsG1ItemBytes) input).mapM (fun pair =>
          unpadG1 (pair.take blsG1Bytes) >>= fun u => pure (u, pair.drop blsG1Bytes)) >>=
        fun pairs => EthLib.Execution.Evm.Precompiles.Bls12381.g1Msm pairs >>= fun p =>
          pure (⟨(padG1 (g1ToBytes p)).toArray⟩ : ByteArray)) := by
    unfold bls12G1Msm
    simp only [size_mk, data_mk, LENGTH_PER_PAIR_G1, nonempty, multiple, notLess, ne_eq,
      eq_self_iff_true, not_true_eq_false, not_false_eq_true, or_self, or_false, false_or,
      ↓reduceIte, pure_bind]
    all_goals rfl
  have output : ∀ pairs, ((EthLib.Execution.Evm.Precompiles.Bls12381.g1Msm pairs >>= fun p =>
      pure (⟨(padG1 (g1ToBytes p)).toArray⟩ : ByteArray)).toOption).map (·.data.toList) =
      (foldOpt (fun acc (pair : List UInt8 × List UInt8) =>
        (bytesToG1 pair.1 true).toOption.map fun p => step acc (p, ByteOrder.ofBE pair.2))
        pairs G1.zero).map g1Encode := by
    intro pairs
    rw [toOption_bind, ← g1Msm_toOption]
    cases (EthLib.Execution.Evm.Precompiles.Bls12381.g1Msm pairs).toOption with
    | none => rfl
    | some p =>
      show some ((⟨(padG1 (g1ToBytes p)).toArray⟩ : ByteArray).data.toList) = some (g1Encode p)
      rw [data_mk]
      rfl
  have steps : ∀ (acc : G1) (pair : List UInt8),
      ((unpadG1 (pair.take blsG1Bytes) >>= fun u => pure (u, pair.drop blsG1Bytes)).toOption).bind
        (fun (decoded : List UInt8 × List UInt8) =>
          (bytesToG1 decoded.1 true).toOption.map fun p => step acc (p, ByteOrder.ofBE decoded.2)) =
      (item g1Read (pair.take blsG1Bytes, pair.drop blsG1Bytes)).map (step acc) := by
    intro acc pair
    unfold item g1Read readG1
    cases unpadG1 (pair.take blsG1Bytes) with
    | error e => rfl
    | ok u =>
      show Option.map (fun p => step acc (p, ByteOrder.ofBE (pair.drop blsG1Bytes)))
          (bytesToG1 u true).toOption =
        Option.map (step acc) (Option.map (fun p => (p, ByteOrder.ofBE (pair.drop blsG1Bytes)))
          (bytesToG1 u true).toOption)
      cases bytesToG1 u true <;> rfl
  rw [unfolded, toOption_bind, mapM_toOption, option_map_bind]
  simp only [output]
  rw [← option_map_bind, allSome_foldOpt]
  simp only [steps]
  rw [foldOpt_map, items, allSome_comp]

/-- `Same`, through the encoding of each side: the C#'s output for its terms. -/
theorem g1MsmOutput_eq {blst : Blst} (valid : blst.Valid) {x : G1} {terms : List (G1 × Nat)}
    (same : Same x (terms.foldl step G1.zero))
    (finite : ∀ term ∈ terms, term.1.isInfinity = false ∧ term.2 ≠ 0) :
    g1MsmOutput blst terms = g1Encode x := by
  rw [g1Encode_same same]
  match terms, finite with
  | [], _ => exact (g1Encode_inf g1Zero_isInfinity).symm
  | [term], finite =>
    have f := finite term (by simp)
    simp only [g1MsmOutput, List.foldl_cons, List.foldl_nil, step, g1_add_zero_left]
    exact valid.g1Mul_eq _ _ f.1 f.2
  | t1 :: t2 :: rest, finite =>
    show blst.g1Msm (t1 :: t2 :: rest) = _
    rw [valid.g1Msm_eq _ (by simp) finite]
    rfl

/-- `Bls12381G1MsmPrecompile.Msm`: EthLib's sum over every item, encoded. -/
theorem g1MsmMany_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid)
    (its : List (List UInt8 × List UInt8)) (lengths : ∀ it ∈ its, it.1.length = blsG1Bytes) :
    (g1MsmMany blst its).toOption =
      ((allSome (item g1Read) its).map (·.foldl step G1.zero)).map g1Encode := by
  have zeros : ∀ it ∈ its, anyNonzero it.1 = false → g1Read it.1 = some G1.zero :=
    fun it m z => g1Read_zero lemmas (lengths it m) z
  have finiteRead : ∀ it ∈ its, ∀ p, g1Read it.1 = some p → anyNonzero it.1 = true →
      p.isInfinity = false :=
    fun it m _ read nonzero => g1Read_finite lemmas (lengths it m) read nonzero
  have related := sum_related g1Zero_isInfinity g1Read its G1.zero G1.zero zeros (Or.inr rfl)
  have decoded : ∀ kept : List (List UInt8 × List UInt8),
      (∀ it ∈ kept, it.1.length = blsG1Bytes) →
      (kept.mapM (fun item => decodeG1 blst true item.1 >>= fun p => .ok (p, item.2))).toOption =
        allSome (fun it => (g1Read it.1).map fun p => (p, it.2)) kept := by
    intro kept lk
    rw [mapM_toOption]
    apply allSome_congr
    intro it m
    rw [toOption_bind, decodeG1_eq lemmas valid true (lk it m)]
    unfold g1Read
    cases (readG1 true it.1).toOption <;> rfl
  have asItems : ∀ kept : List (List UInt8 × List UInt8),
      allSome (item g1Read) kept =
        (allSome (fun it => (g1Read it.1).map fun p => (p, it.2)) kept).map
          (List.map fun d => (d.1, ByteOrder.ofBE d.2)) := by
    intro kept
    rw [allSome_map]
    apply allSome_congr
    intro it _
    unfold item
    cases g1Read it.1 <;> rfl
  have csharp : (g1MsmMany blst its).toOption =
      (allSome (item g1Read) (its.filter fun it => anyNonzero it.1)).map
        fun ds => g1MsmOutput blst (ds.filter fun d => d.2 != 0) := by
    simp only [g1MsmMany]
    cases hk : its.filter (fun it => anyNonzero it.1) with
    | nil => rfl
    | cons first rest =>
      have lk : ∀ it ∈ first :: rest, it.1.length = blsG1Bytes := by
        rw [← hk]
        exact fun it m => lengths it ((List.mem_filter.mp m).1)
      simp only [List.isEmpty_cons, Bool.false_eq_true, ↓reduceIte]
      rw [toOption_bind, decoded _ lk, asItems]
      cases allSome (fun it => (g1Read it.1).map fun p => (p, it.2)) (first :: rest) with
      | none => rfl
      | some ds =>
        show some (g1MsmOutput blst _) = some (g1MsmOutput blst _)
        rw [filter_scalars]
  rw [csharp]
  revert related
  cases hE : allSome (item g1Read) its with
  | none =>
    cases hK : allSome (item g1Read) (its.filter fun it => anyNonzero it.1) with
    | none => intro _; rfl
    | some ds => intro related; exact False.elim related
  | some all =>
    cases hK : allSome (item g1Read) (its.filter fun it => anyNonzero it.1) with
    | none => intro related; exact False.elim related
    | some ds =>
      intro related
      exact congrArg some (g1MsmOutput_eq valid related (kept_finite g1Read its finiteRead ds hK))

/-- `Bls12381G1MsmPrecompile.Mul`, on one item: EthLib's sum over it, encoded. -/
theorem g1MsmOne_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid)
    (it : List UInt8 × List UInt8) (length : it.1.length = blsG1Bytes) :
    (g1MsmOne blst it).toOption =
      ((allSome (item g1Read) [it]).map (·.foldl step G1.zero)).map g1Encode := by
  have read : ∀ q, g1Read it.1 = q → (readG1 true it.1).toOption = q := fun _ h => h
  unfold g1MsmOne
  rw [toOption_bind, decodeG1_eq lemmas valid true length]
  cases hr : g1Read it.1 with
  | none =>
    rw [read none hr]
    simp only [allSome, item, hr, Option.map, Option.bind]
  | some p =>
    have rhs : ((allSome (item g1Read) [it]).map (·.foldl step G1.zero)).map g1Encode =
        some (g1Encode (G1.mulNat p (ByteOrder.ofBE it.2))) := by
      simp only [allSome, item, hr, Option.map, Option.bind, List.foldl, step, g1_add_zero_left]
    rw [read (some p) hr, rhs]
    simp only [Option.bind]
    obtain ⟨_, form⟩ := readG1_some lemmas length (read (some p) hr)
    cases s : anyNonzero it.2
    · rw [(anyNonzero_eq_false_iff_ofBE _).mp s, mulNat_zero, g1Encode_inf g1Zero_isInfinity]
      simp only [Bool.not_false, Bool.true_or, ↓reduceIte, toOption_ok]
    · rcases form with rfl | ⟨x, y, nonzero, rfl⟩
      · rw [valid.g1IsInf_zero, g1Encode_inf (mulNat_inf g1Zero_isInfinity _)]
        simp only [Bool.not_true, Bool.false_or, ↓reduceIte, toOption_ok]
      · have nz : ByteOrder.ofBE it.2 ≠ 0 := fun z => by
          rw [(anyNonzero_eq_false_iff_ofBE _).mpr z] at s
          cases s
        rw [valid.g1IsInf_one x y nonzero, valid.g1Mul_eq _ _ (g1One_isInfinity x y) nz]
        simp only [Bool.not_true, Bool.false_or, Bool.false_eq_true, ↓reduceIte, toOption_ok]

/-- G1MSM with its price paid returns EthLib's output, or fails where EthLib does. -/
theorem g1MsmCall_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid)
    (input : List UInt8) {gas : Nat} (enough : g1MsmGas (input.length / blsG1ItemBytes) ≤ gas) :
    (g1MsmCall blst input).toOption =
      (bls12G1Msm ⟨input.toArray⟩ gas).toOption.map (·.data.toList) := by
  by_cases len : itemsLengthValid blsG1ItemBytes input.length = true
  · have ok := (itemsLengthValid_iff _ _).mp len
    have nonempty : input.length ≠ 0 := fun h => ok (Or.inl h)
    have multiple : input.length % blsG1ItemBytes = 0 :=
      Classical.byContradiction fun h => ok (Or.inr h)
    have notLess : ¬gas < bls12G1MsmGas (input.length / blsG1ItemBytes) := by
      rw [← g1MsmGas_eq]
      omega
    have lengths := items_point_length (itemBytes := blsG1ItemBytes) (pointBytes := blsG1Bytes)
      (input := input) (by decide)
    rw [bls12G1Msm_eq input nonempty multiple notLess]
    simp only [g1MsmCall, len, Bool.not_true, Bool.false_eq_true, ↓reduceIte]
    obtain ⟨its, hits⟩ : ∃ its, items blsG1ItemBytes blsG1Bytes input = its := ⟨_, rfl⟩
    rw [hits] at lengths ⊢
    rcases its with _ | ⟨it, _ | ⟨it2, rest⟩⟩
    · exact g1MsmMany_eq lemmas valid [] lengths
    · exact g1MsmOne_eq lemmas valid it (lengths it (by simp))
    · exact g1MsmMany_eq lemmas valid _ lengths
  · have bad : input.length = 0 ∨ input.length % blsG1ItemBytes ≠ 0 := by
      have := mt (itemsLengthValid_iff blsG1ItemBytes input.length).mpr len
      exact Classical.not_not.mp this
    have lenFalse : itemsLengthValid blsG1ItemBytes input.length = false := by simpa using len
    simp only [g1MsmCall, lenFalse, Bool.not_false, ↓reduceIte, toOption_error]
    rcases bad with zero | notMultiple
    · simp [bls12G1Msm, size_mk, LENGTH_PER_PAIR_G1, zero]
    · simp [bls12G1Msm, size_mk, LENGTH_PER_PAIR_G1, notMultiple]

/-! ## G2MSM -/

/-- EthLib's reading of a G2 point with the subgroup check, as an option. -/
def g2Read (raw : List UInt8) : Option G2 := (readG2 true raw).toOption

theorem g2Read_zero (lemmas : EthLibLemmas) {raw : List UInt8} (length : raw.length = blsG2Bytes)
    (zero : anyNonzero raw = false) : g2Read raw = some G1.zero := by
  have quarters : raw = List.replicate 64 0 ++ (List.replicate 64 0 ++
      (List.replicate 64 0 ++ List.replicate 64 0)) := by
    rw [(anyNonzero_eq_false_iff raw).mp zero, length, List.replicate_append_replicate,
      List.replicate_append_replicate, List.replicate_append_replicate]
  have ok : fpsOk [List.replicate 64 (0 : UInt8), List.replicate 64 0, List.replicate 64 0,
      List.replicate 64 0] = true := by decide +kernel
  have all : (valueZero (List.replicate 64 (0 : UInt8)) && valueZero (List.replicate 64 0) &&
      valueZero (List.replicate 64 0) && valueZero (List.replicate 64 0)) = true := by
    decide +kernel
  unfold g2Read
  rw [quarters, readG2_append lemmas true (List.length_replicate ..) (List.length_replicate ..)
      (List.length_replicate ..) (List.length_replicate ..), ite_eq_left ok]
  unfold g2Outcome
  rw [ite_eq_left all]

theorem g2Read_finite (lemmas : EthLibLemmas) {raw : List UInt8} (length : raw.length = blsG2Bytes)
    {p : G2} (read : g2Read raw = some p) (nonzero : anyNonzero raw = true) :
    p.isInfinity = false := by
  obtain ⟨encoded, rfl | ⟨x, y, _, rfl⟩⟩ := readG2_some lemmas length read
  · rw [g2Encode_inf g2Zero_isInfinity] at encoded
    subst encoded
    have zero : anyNonzero (List.replicate 256 (0 : UInt8)) = false :=
      (anyNonzero_eq_false_iff _).mpr (by rw [List.length_replicate])
    rw [zero] at nonzero
    cases nonzero
  · exact g2One_isInfinity x y

/-- Two points the same up to infinity encode the same. -/
theorem g2Encode_same {a b : G2} (h : Same a b) : g2Encode a = g2Encode b := by
  rcases h with ⟨ha, hb⟩ | rfl
  · rw [g2Encode_inf ha, g2Encode_inf hb]
  · rfl

/-- EthLib's sum over decoded pairs, as an option. -/
theorem g2Msm_toOption (pairs : List (List UInt8 × List UInt8)) :
    (EthLib.Execution.Evm.Precompiles.Bls12381.g2Msm pairs).toOption =
      foldOpt (fun acc (pair : List UInt8 × List UInt8) =>
        (bytesToG2 pair.1 true).toOption.map fun p => step acc (p, ByteOrder.ofBE pair.2))
        pairs G1.zero := by
  unfold EthLib.Execution.Evm.Precompiles.Bls12381.g2Msm
  rw [foldlM_toOption]
  congr 1
  funext acc pair
  obtain ⟨raw, scalar⟩ := pair
  dsimp only
  cases bytesToG2 raw true <;> rfl

/-- EthLib's G2MSM, on a call of a valid length with its price paid: the sum over every item. -/
theorem bls12G2Msm_eq (input : List UInt8) {gas : Nat} (nonempty : input.length ≠ 0)
    (multiple : input.length % blsG2ItemBytes = 0)
    (notLess : ¬gas < bls12G2MsmGas (input.length / blsG2ItemBytes)) :
    (bls12G2Msm ⟨input.toArray⟩ gas).toOption.map (·.data.toList) =
      ((allSome (item g2Read) (items blsG2ItemBytes blsG2Bytes input)).map
        (·.foldl step G1.zero)).map g2Encode := by
  have unfolded : bls12G2Msm ⟨input.toArray⟩ gas =
      ((chunks blsG2ItemBytes (input.length / blsG2ItemBytes) input).mapM (fun pair =>
          unpadG2 (pair.take blsG2Bytes) >>= fun u => pure (u, pair.drop blsG2Bytes)) >>=
        fun pairs => EthLib.Execution.Evm.Precompiles.Bls12381.g2Msm pairs >>= fun p =>
          pure (⟨(padG2 (g2ToBytes p)).toArray⟩ : ByteArray)) := by
    unfold bls12G2Msm
    simp only [size_mk, data_mk, LENGTH_PER_PAIR_G2, nonempty, multiple, notLess, ne_eq,
      eq_self_iff_true, not_true_eq_false, not_false_eq_true, or_self, or_false, false_or,
      ↓reduceIte, pure_bind]
    all_goals rfl
  have output : ∀ pairs, ((EthLib.Execution.Evm.Precompiles.Bls12381.g2Msm pairs >>= fun p =>
      pure (⟨(padG2 (g2ToBytes p)).toArray⟩ : ByteArray)).toOption).map (·.data.toList) =
      (foldOpt (fun acc (pair : List UInt8 × List UInt8) =>
        (bytesToG2 pair.1 true).toOption.map fun p => step acc (p, ByteOrder.ofBE pair.2))
        pairs G1.zero).map g2Encode := by
    intro pairs
    rw [toOption_bind, ← g2Msm_toOption]
    cases (EthLib.Execution.Evm.Precompiles.Bls12381.g2Msm pairs).toOption with
    | none => rfl
    | some p =>
      show some ((⟨(padG2 (g2ToBytes p)).toArray⟩ : ByteArray).data.toList) = some (g2Encode p)
      rw [data_mk]
      rfl
  have steps : ∀ (acc : G2) (pair : List UInt8),
      ((unpadG2 (pair.take blsG2Bytes) >>= fun u => pure (u, pair.drop blsG2Bytes)).toOption).bind
        (fun (decoded : List UInt8 × List UInt8) =>
          (bytesToG2 decoded.1 true).toOption.map fun p => step acc (p, ByteOrder.ofBE decoded.2)) =
      (item g2Read (pair.take blsG2Bytes, pair.drop blsG2Bytes)).map (step acc) := by
    intro acc pair
    unfold item g2Read readG2
    cases unpadG2 (pair.take blsG2Bytes) with
    | error e => rfl
    | ok u =>
      show Option.map (fun p => step acc (p, ByteOrder.ofBE (pair.drop blsG2Bytes)))
          (bytesToG2 u true).toOption =
        Option.map (step acc) (Option.map (fun p => (p, ByteOrder.ofBE (pair.drop blsG2Bytes)))
          (bytesToG2 u true).toOption)
      cases bytesToG2 u true <;> rfl
  rw [unfolded, toOption_bind, mapM_toOption, option_map_bind]
  simp only [output]
  rw [← option_map_bind, allSome_foldOpt]
  simp only [steps]
  rw [foldOpt_map, items, allSome_comp]

/-- `Same`, through the encoding of each side: the C#'s output for its terms. -/
theorem g2MsmOutput_eq {blst : Blst} (valid : blst.Valid) {x : G2} {terms : List (G2 × Nat)}
    (same : Same x (terms.foldl step G1.zero))
    (finite : ∀ term ∈ terms, term.1.isInfinity = false ∧ term.2 ≠ 0) :
    g2MsmOutput blst terms = g2Encode x := by
  rw [g2Encode_same same]
  match terms, finite with
  | [], _ => exact (g2Encode_inf g2Zero_isInfinity).symm
  | [term], finite =>
    have f := finite term (by simp)
    simp only [g2MsmOutput, List.foldl_cons, List.foldl_nil, step, g2_add_zero_left]
    exact valid.g2Mul_eq _ _ f.1 f.2
  | t1 :: t2 :: rest, finite =>
    show blst.g2Msm (t1 :: t2 :: rest) = _
    rw [valid.g2Msm_eq _ (by simp) finite]
    rfl

/-- `Bls12381G2MsmPrecompile.Msm`: EthLib's sum over every item, encoded. -/
theorem g2MsmMany_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid)
    (its : List (List UInt8 × List UInt8)) (lengths : ∀ it ∈ its, it.1.length = blsG2Bytes) :
    (g2MsmMany blst its).toOption =
      ((allSome (item g2Read) its).map (·.foldl step G1.zero)).map g2Encode := by
  have zeros : ∀ it ∈ its, anyNonzero it.1 = false → g2Read it.1 = some G1.zero :=
    fun it m z => g2Read_zero lemmas (lengths it m) z
  have finiteRead : ∀ it ∈ its, ∀ p, g2Read it.1 = some p → anyNonzero it.1 = true →
      p.isInfinity = false :=
    fun it m _ read nonzero => g2Read_finite lemmas (lengths it m) read nonzero
  have related := sum_related g2Zero_isInfinity g2Read its G1.zero G1.zero zeros (Or.inr rfl)
  have decoded : ∀ kept : List (List UInt8 × List UInt8),
      (∀ it ∈ kept, it.1.length = blsG2Bytes) →
      (kept.mapM (fun item => decodeG2 blst true item.1 >>= fun p => .ok (p, item.2))).toOption =
        allSome (fun it => (g2Read it.1).map fun p => (p, it.2)) kept := by
    intro kept lk
    rw [mapM_toOption]
    apply allSome_congr
    intro it m
    rw [toOption_bind, decodeG2_eq lemmas valid true (lk it m)]
    unfold g2Read
    cases (readG2 true it.1).toOption <;> rfl
  have asItems : ∀ kept : List (List UInt8 × List UInt8),
      allSome (item g2Read) kept =
        (allSome (fun it => (g2Read it.1).map fun p => (p, it.2)) kept).map
          (List.map fun d => (d.1, ByteOrder.ofBE d.2)) := by
    intro kept
    rw [allSome_map]
    apply allSome_congr
    intro it _
    unfold item
    cases g2Read it.1 <;> rfl
  have csharp : (g2MsmMany blst its).toOption =
      (allSome (item g2Read) (its.filter fun it => anyNonzero it.1)).map
        fun ds => g2MsmOutput blst (ds.filter fun d => d.2 != 0) := by
    simp only [g2MsmMany]
    cases hk : its.filter (fun it => anyNonzero it.1) with
    | nil => rfl
    | cons first rest =>
      have lk : ∀ it ∈ first :: rest, it.1.length = blsG2Bytes := by
        rw [← hk]
        exact fun it m => lengths it ((List.mem_filter.mp m).1)
      simp only [List.isEmpty_cons, Bool.false_eq_true, ↓reduceIte]
      rw [toOption_bind, decoded _ lk, asItems]
      cases allSome (fun it => (g2Read it.1).map fun p => (p, it.2)) (first :: rest) with
      | none => rfl
      | some ds =>
        show some (g2MsmOutput blst _) = some (g2MsmOutput blst _)
        rw [filter_scalars]
  rw [csharp]
  revert related
  cases hE : allSome (item g2Read) its with
  | none =>
    cases hK : allSome (item g2Read) (its.filter fun it => anyNonzero it.1) with
    | none => intro _; rfl
    | some ds => intro related; exact False.elim related
  | some all =>
    cases hK : allSome (item g2Read) (its.filter fun it => anyNonzero it.1) with
    | none => intro related; exact False.elim related
    | some ds =>
      intro related
      exact congrArg some (g2MsmOutput_eq valid related (kept_finite g2Read its finiteRead ds hK))

/-- `Bls12381G2MsmPrecompile.Mul`, on one item: EthLib's sum over it, encoded. -/
theorem g2MsmOne_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid)
    (it : List UInt8 × List UInt8) (length : it.1.length = blsG2Bytes) :
    (g2MsmOne blst it).toOption =
      ((allSome (item g2Read) [it]).map (·.foldl step G1.zero)).map g2Encode := by
  have read : ∀ q, g2Read it.1 = q → (readG2 true it.1).toOption = q := fun _ h => h
  unfold g2MsmOne
  rw [toOption_bind, decodeG2_eq lemmas valid true length]
  cases hr : g2Read it.1 with
  | none =>
    rw [read none hr]
    simp only [allSome, item, hr, Option.map, Option.bind]
  | some p =>
    have rhs : ((allSome (item g2Read) [it]).map (·.foldl step G1.zero)).map g2Encode =
        some (g2Encode (G1.mulNat p (ByteOrder.ofBE it.2))) := by
      simp only [allSome, item, hr, Option.map, Option.bind, List.foldl, step, g2_add_zero_left]
    rw [read (some p) hr, rhs]
    simp only [Option.bind]
    obtain ⟨_, form⟩ := readG2_some lemmas length (read (some p) hr)
    cases s : anyNonzero it.2
    · rw [(anyNonzero_eq_false_iff_ofBE _).mp s, mulNat_zero, g2Encode_inf g2Zero_isInfinity]
      simp only [Bool.not_false, Bool.true_or, ↓reduceIte, toOption_ok]
    · rcases form with rfl | ⟨x, y, nonzero, rfl⟩
      · rw [valid.g2IsInf_zero, g2Encode_inf (mulNat_inf g2Zero_isInfinity _)]
        simp only [Bool.not_true, Bool.false_or, ↓reduceIte, toOption_ok]
      · have nz : ByteOrder.ofBE it.2 ≠ 0 := fun z => by
          rw [(anyNonzero_eq_false_iff_ofBE _).mpr z] at s
          cases s
        rw [valid.g2IsInf_one x y nonzero, valid.g2Mul_eq _ _ (g2One_isInfinity x y) nz]
        simp only [Bool.not_true, Bool.false_or, Bool.false_eq_true, ↓reduceIte, toOption_ok]

/-- G2MSM with its price paid returns EthLib's output, or fails where EthLib does. -/
theorem g2MsmCall_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid)
    (input : List UInt8) {gas : Nat} (enough : g2MsmGas (input.length / blsG2ItemBytes) ≤ gas) :
    (g2MsmCall blst input).toOption =
      (bls12G2Msm ⟨input.toArray⟩ gas).toOption.map (·.data.toList) := by
  by_cases len : itemsLengthValid blsG2ItemBytes input.length = true
  · have ok := (itemsLengthValid_iff _ _).mp len
    have nonempty : input.length ≠ 0 := fun h => ok (Or.inl h)
    have multiple : input.length % blsG2ItemBytes = 0 :=
      Classical.byContradiction fun h => ok (Or.inr h)
    have notLess : ¬gas < bls12G2MsmGas (input.length / blsG2ItemBytes) := by
      rw [← g2MsmGas_eq]
      omega
    have lengths := items_point_length (itemBytes := blsG2ItemBytes) (pointBytes := blsG2Bytes)
      (input := input) (by decide)
    rw [bls12G2Msm_eq input nonempty multiple notLess]
    simp only [g2MsmCall, len, Bool.not_true, Bool.false_eq_true, ↓reduceIte]
    obtain ⟨its, hits⟩ : ∃ its, items blsG2ItemBytes blsG2Bytes input = its := ⟨_, rfl⟩
    rw [hits] at lengths ⊢
    rcases its with _ | ⟨it, _ | ⟨it2, rest⟩⟩
    · exact g2MsmMany_eq lemmas valid [] lengths
    · exact g2MsmOne_eq lemmas valid it (lengths it (by simp))
    · exact g2MsmMany_eq lemmas valid _ lengths
  · have bad : input.length = 0 ∨ input.length % blsG2ItemBytes ≠ 0 := by
      have := mt (itemsLengthValid_iff blsG2ItemBytes input.length).mpr len
      exact Classical.not_not.mp this
    have lenFalse : itemsLengthValid blsG2ItemBytes input.length = false := by simpa using len
    simp only [g2MsmCall, lenFalse, Bool.not_false, ↓reduceIte, toOption_error]
    rcases bad with zero | notMultiple
    · simp [bls12G2Msm, size_mk, LENGTH_PER_PAIR_G2, zero]
    · simp [bls12G2Msm, size_mk, LENGTH_PER_PAIR_G2, notMultiple]

end Eip2537Proof
