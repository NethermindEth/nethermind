-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Evm.Precompiles.Eip2537.Msm

/-!
# PAIRING_CHECK

`pairing_eq`: with its price paid, the transcription of `Bls12381PairingCheckPrecompile.Run`
returns EthLib's `bls12Pairing` output, or fails where EthLib does.

EthLib checks every pair and drops those with a point at infinity inside `pairingCheck`; the C# drops
them before the Miller loop, by their bytes.
-/

namespace Eip2537Proof
open EthLib.Base EthLib.Execution.Evm.Precompiles.Bls12381
open EthLib.Cryptography.Bls (Fp Fp2 G1 G2 pairingCheck pairingCheckLines pairingLines)

/-- Both points of a pair are finite. -/
def bothFinite (pq : G1 × G2) : Bool := !pq.1.isInfinity && !pq.2.isInfinity

theorem filterMap_drop {α β : Type} (g : α → Option β) (keep : α → Bool) (l : List α)
    (drop : ∀ a, keep a = false → g a = none) :
    l.filterMap g = (l.filter keep).filterMap g := by
  induction l with
  | nil => rfl
  | cons a l ih =>
    cases hk : keep a
    · simp [List.filter_cons, List.filterMap_cons, hk, drop a hk, ih]
    · simp [List.filter_cons, List.filterMap_cons, hk, ih]

/-- `pairingCheck` ignores the pairs with a point at infinity. -/
theorem pairingCheck_filter (l : List (G1 × G2)) :
    pairingCheck l.toArray = pairingCheck (l.filter bothFinite).toArray := by
  -- Rewritten, never simplified: a simproc would try to evaluate the Miller loop's length.
  rw [pairingCheck, pairingCheck, pairingCheckLines, pairingCheckLines, Array.toList_map,
    Array.toList_map, List.toList_toArray, List.toList_toArray, List.filterMap_map,
    List.filterMap_map, filterMap_drop _ bothFinite l]
  intro pq hk
  obtain ⟨p, q⟩ := pq
  cases hp : p.isInfinity
  · have hq : q.isInfinity = true := by simpa [bothFinite, hp] using hk
    simp [hp, pairingLines, hq]
  · simp [hp]

theorem allSome_bind {α β γ : Type} (U : α → Option β) (D : β → Option γ) :
    ∀ l : List α, (allSome U l).bind (allSome D) = allSome (fun a => (U a).bind D) l
  | [] => rfl
  | a :: l => by
    have ih := allSome_bind U D l
    cases hu : U a with
    | none => simp [allSome, hu]
    | some b =>
      cases hd : D b with
      | none =>
        cases hl : allSome U l <;> simp [allSome, hu, hd, hl]
      | some c =>
        cases hl : allSome U l with
        | none =>
          simp [allSome, hu, hd, hl] at ih ⊢
          simp only [← ih, map_none']
        | some bs =>
          simp [allSome, hu, hd, hl] at ih ⊢
          rw [← ih]

theorem items_second_length {itemBytes pointBytes : Nat} {input : List UInt8} :
    ∀ it ∈ items itemBytes pointBytes input, it.2.length = itemBytes - pointBytes := by
  intro it m
  simp only [items, List.mem_map] at m
  obtain ⟨c, mc, rfl⟩ := m
  have lc := chunk_length itemBytes (input.length / itemBytes) input
    (Nat.div_mul_le_self input.length itemBytes) c mc
  simp only [List.length_drop, lc]

theorem bind_map_map {α β γ δ : Type} (x : Option α) (f : α → Option β) (g : β → γ)
    (h : γ → δ) : (x.bind fun a => (f a).map g).map h = (x.bind f).map fun b => h (g b) := by
  cases x with
  | none => rfl
  | some a =>
    show Option.map h (Option.map g (f a)) = Option.map (fun b => h (g b)) (f a)
    cases f a <;> rfl

theorem toOption_ite {ε α : Type} (c : Prop) [Decidable c] (a b : α) :
    (if c then (.ok a : Except ε α) else .ok b).toOption = some (if c then a else b) := by
  split <;> rfl

theorem g1Read_nonzero (lemmas : EthLibLemmas) {raw : List UInt8}
    (length : raw.length = blsG1Bytes) {p : G1} (read : g1Read raw = some p) :
    anyNonzero raw = !p.isInfinity := by
  cases n : anyNonzero raw
  · rw [g1Read_zero lemmas length n] at read
    cases read
    rw [g1Zero_isInfinity]
    rfl
  · rw [g1Read_finite lemmas length read n]
    rfl

theorem g2Read_nonzero (lemmas : EthLibLemmas) {raw : List UInt8}
    (length : raw.length = blsG2Bytes) {q : G2} (read : g2Read raw = some q) :
    anyNonzero raw = !q.isInfinity := by
  cases n : anyNonzero raw
  · rw [g2Read_zero lemmas length n] at read
    cases read
    rw [g2Zero_isInfinity]
    rfl
  · rw [g2Read_finite lemmas length read n]
    rfl

/-- The points of a pair, as both decoders read them. -/
def pairRead (it : List UInt8 × List UInt8) : Option (G1 × G2) :=
  (g1Read it.1).bind fun p => (g2Read it.2).map fun q => (p, q)

/-- `TryDecodePairToBuffer` succeeds exactly when both points decode with their subgroup checks. -/
theorem decodePair_toOption (blst : Blst) (it : List UInt8 × List UInt8) :
    (decodePair blst it).toOption =
      (decodeG1 blst true it.1).toOption.bind fun p =>
        (decodeG2 blst true it.2).toOption.map fun q =>
          (p, q, anyNonzero it.1 && anyNonzero it.2) := by
  unfold decodePair decodeG1 decodeG2
  cases tryDecodeG1 blst it.1 with
  | error e => rfl
  | ok p =>
    cases tryDecodeG2 blst it.2 with
    | error e => cases g1 : blst.g1InGroup p <;> simp [g1]
    | ok q => cases g1 : blst.g1InGroup p <;> cases g2 : blst.g2InGroup q <;> simp [g1, g2]

/-- The C#'s decoding of a pair: the points, and whether both are finite. -/
theorem decodePair_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid)
    {it : List UInt8 × List UInt8} (l1 : it.1.length = blsG1Bytes)
    (l2 : it.2.length = blsG2Bytes) :
    (decodePair blst it).toOption = (pairRead it).map fun pq => (pq.1, pq.2, bothFinite pq) := by
  rw [decodePair_toOption, decodeG1_eq lemmas valid true l1, decodeG2_eq lemmas valid true l2]
  change ((g1Read it.1).bind fun p => (g2Read it.2).map fun q =>
    (p, q, anyNonzero it.1 && anyNonzero it.2)) = _
  unfold pairRead
  cases h1 : g1Read it.1 with
  | none => rfl
  | some p =>
    cases h2 : g2Read it.2 with
    | none => rfl
    | some q =>
      show some (p, q, anyNonzero it.1 && anyNonzero it.2) = some (p, q, bothFinite (p, q))
      rw [g1Read_nonzero lemmas l1 h1, g2Read_nonzero lemmas l2 h2]
      rfl

theorem kept_pairs : ∀ pairs : List (G1 × G2),
    (((pairs.map fun pq => (pq.1, pq.2, bothFinite pq)).filter fun d => d.2.2).map
      fun d => (d.1, d.2.1)) = pairs.filter bothFinite
  | [] => rfl
  | pq :: pairs => by
    have ih := kept_pairs pairs
    cases h : bothFinite pq <;> simp [List.filter_cons, h, ih]

/-- PAIRING_CHECK with its price paid returns EthLib's output, or fails where EthLib does. -/
theorem pairing_eq (lemmas : EthLibLemmas) {blst : Blst} (valid : blst.Valid)
    (input : List UInt8) {gas : Nat}
    (enough : pairingBaseGas + pairingDataGas input.length ≤ gas) :
    (pairing blst input).toOption =
      (bls12Pairing ⟨input.toArray⟩ gas).toOption.map (·.data.toList) := by
  have notLess : ¬gas < bls12PairingGas (input.length / LENGTH_PER_PAIRING_PAIR) := by
    rw [← pairingGas_eq]
    omega
  by_cases len : itemsLengthValid blsPairBytes input.length = true
  · have ok := (itemsLengthValid_iff _ _).mp len
    have nonempty : input.length ≠ 0 := fun h => ok (Or.inl h)
    have multiple : input.length % blsPairBytes = 0 :=
      Classical.byContradiction fun h => ok (Or.inr h)
    have l1 := items_point_length (itemBytes := blsPairBytes) (pointBytes := blsG1Bytes)
      (input := input) (by decide)
    have l2 := items_second_length (itemBytes := blsPairBytes) (pointBytes := blsG1Bytes)
      (input := input)
    have unfolded : bls12Pairing ⟨input.toArray⟩ gas =
        ((chunks blsPairBytes (input.length / blsPairBytes) input).mapM (fun pair =>
            unpadG1 (pair.take blsG1Bytes) >>= fun u => unpadG2 (pair.drop blsG1Bytes) >>= fun v =>
              pure (u, v)) >>= fun rawPairs =>
          rawPairs.mapM (fun raw => bytesToG1 raw.1 true >>= fun p => bytesToG2 raw.2 true >>=
            fun q => pure (p, q)) >>= fun pairs =>
            pure (⟨(boolWord (pairingCheck pairs.toArray)).toArray⟩ : ByteArray)) := by
      have notLess' : ¬gas < bls12PairingGas (input.length / 384) := notLess
      unfold bls12Pairing
      simp only [size_mk, data_mk, LENGTH_PER_PAIRING_PAIR, nonempty, multiple, notLess', ne_eq,
        eq_self_iff_true, not_true_eq_false, not_false_eq_true, or_self, or_false, false_or,
        ↓reduceIte, pure_bind]
      all_goals rfl
    have inner : ∀ rawPairs : List (List UInt8 × List UInt8),
        ((rawPairs.mapM (fun raw => bytesToG1 raw.1 true >>= fun p => bytesToG2 raw.2 true >>=
          fun q => pure (p, q)) >>= fun pairs =>
            pure (⟨(boolWord (pairingCheck pairs.toArray)).toArray⟩ : ByteArray)).toOption) =
          (allSome (fun (raw : List UInt8 × List UInt8) => (bytesToG1 raw.1 true >>= fun p =>
            bytesToG2 raw.2 true >>= fun q => pure (p, q)).toOption) rawPairs).map
              fun pairs => (⟨(boolWord (pairingCheck pairs.toArray)).toArray⟩ : ByteArray) := by
      intro rawPairs
      rw [toOption_bind, mapM_toOption]
      cases allSome (fun (raw : List UInt8 × List UInt8) => (bytesToG1 raw.1 true >>= fun p =>
        bytesToG2 raw.2 true >>= fun q => pure (p, q)).toOption) rawPairs <;> rfl
    have perPair : ∀ c : List UInt8,
        ((unpadG1 (c.take blsG1Bytes) >>= fun u => unpadG2 (c.drop blsG1Bytes) >>= fun v =>
            pure (u, v)).toOption).bind
          (fun (raw : List UInt8 × List UInt8) => (bytesToG1 raw.1 true >>= fun p =>
            bytesToG2 raw.2 true >>= fun q => pure (p, q)).toOption) =
          pairRead (c.take blsG1Bytes, c.drop blsG1Bytes) := by
      intro c
      unfold pairRead g1Read g2Read readG1 readG2
      -- Reduces `(a, b).2` to `b`, so the case splits below reach every occurrence.
      dsimp only
      cases unpadG1 (c.take blsG1Bytes) with
      | error e => rfl
      | ok u =>
        cases unpadG2 (c.drop blsG1Bytes) with
        | error e =>
          simp only [ok_bind, error_bind, toOption_error, none_bind', map_none']
          cases (bytesToG1 u true).toOption <;> rfl
        | ok v =>
          simp only [ok_bind, pure_ok, toOption_ok, some_bind']
          cases bytesToG1 u true with
          | error e => rfl
          | ok p => cases bytesToG2 v true <;> rfl
    have ethlib : (bls12Pairing ⟨input.toArray⟩ gas).toOption.map (·.data.toList) =
        (allSome pairRead (items blsPairBytes blsG1Bytes input)).map
          fun pairs => boolWord (pairingCheck pairs.toArray) := by
      rw [unfolded, toOption_bind, mapM_toOption]
      simp only [inner]
      rw [bind_map_map, allSome_bind]
      simp only [perPair, data_mk]
      rw [items, allSome_comp]
    have csharp : (pairing blst input).toOption =
        (allSome pairRead (items blsPairBytes blsG1Bytes input)).map fun pairs =>
          if (pairs.filter bothFinite).isEmpty then pairingTrue
          else if blst.pairing (pairs.filter bothFinite) then pairingTrue
          else List.replicate 32 0 := by
      simp only [pairing, len, Bool.not_true, Bool.false_eq_true, ↓reduceIte]
      rw [toOption_bind, mapM_toOption,
        allSome_congr (fun it m => decodePair_eq lemmas valid (l1 it m) (by rw [l2 it m])),
        ← allSome_map]
      cases allSome pairRead (items blsPairBytes blsG1Bytes input) with
      | none => rfl
      | some pairs => simp only [Option.map, Option.bind, kept_pairs, toOption_ite]
    rw [csharp, ethlib]
    cases allSome pairRead (items blsPairBytes blsG1Bytes input) with
    | none => rfl
    | some pairs =>
      have fin : ∀ pq ∈ pairs.filter bothFinite,
          pq.1.isInfinity = false ∧ pq.2.isInfinity = false := by
        intro pq m
        simpa [bothFinite] using (List.mem_filter.mp m).2
      show some _ = some (boolWord (pairingCheck pairs.toArray))
      -- `show` leaves the C# output as a beta-redex; the case split below needs it reduced.
      beta_reduce
      rw [pairingCheck_filter pairs]
      revert fin
      cases pairs.filter bothFinite with
      | nil =>
        intro _
        rw [lemmas.pairingCheck_empty]
        rfl
      | cons first rest =>
        intro fin
        rw [← valid.pairing_eq (first :: rest) (List.cons_ne_nil first rest) fin]
        cases blst.pairing (first :: rest) <;> rfl
  · have bad : input.length = 0 ∨ input.length % blsPairBytes ≠ 0 := by
      have := mt (itemsLengthValid_iff blsPairBytes input.length).mpr len
      exact Classical.not_not.mp this
    have lenFalse : itemsLengthValid blsPairBytes input.length = false := by simpa using len
    simp only [pairing, lenFalse, Bool.not_false, ↓reduceIte, toOption_error]
    rcases bad with zero | notMultiple
    · simp [bls12Pairing, size_mk, LENGTH_PER_PAIRING_PAIR, zero]
    · simp [bls12Pairing, size_mk, LENGTH_PER_PAIRING_PAIR, notMultiple]

#print axioms pairing_eq

end Eip2537Proof
