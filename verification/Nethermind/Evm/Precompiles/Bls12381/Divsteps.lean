-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

/-! The divstep inverse of `Bls12381Affine.TryInvertPlain`, on integers.

    `PrimeFieldInverse.DivSteps` and the `UpdateFg`/`UpdateDe` pair apply three kinds of move to
    `(f, g)`, and the same moves modulo `p` to `(d, e)`: halving an even `g` (the shifts by the
    trailing zeros of `g`), swapping `(f, g)` to `(g, -f)` once `g` is odd, and adding a multiple
    of `f` to `g` (the low-bit cancellation). Each batch of 62 halvings is applied by dividing by
    `2^62`, with `UpdateDe` adding the multiple of `p` that makes the division exact.

    `Reaches` allows any sequence of legal moves, so the theorems here hold whichever moves
    `DivSteps` picks and however many batches it takes: once `g` is 0 the inverse is right.
    Whether `g` reaches 0 within `MaxBatches = 18` batches is the subject of theorem 11.2 of
    Bernstein and Yang, "Fast constant-time gcd computation and modular inversion" (2019), which is
    relied on, not proved: it bounds the divsteps an input below `2^384` needs by
    `⌊(49 · 384 + 57) / 17⌋ = 1110 ≤ 18 · 62` (`batches_cover_bound`). It decides only how often
    `TryInvertPlain` gives up at the cap, which returns `false`, and so makes `TryEncode` return
    `false` without writing; it does not bear on any value written. `TryInvert` also multiplies
    the inverse back and returns `false` unless the product is one.

    The limb arithmetic that maps a batch onto these moves needs `Int128` and is not extracted at
    the LeanCIL pin this proof uses. -/

namespace Bls12381Proof.Divsteps

/-- The four integers the inverse tracks: `f ≡ d · x` and `g ≡ e · x` modulo `p`. -/
structure State where
  f : Int
  g : Int
  d : Int
  e : Int

/-- `e / 2` modulo the odd `p`, as an integer. -/
def halve (p e : Int) : Int := if e % 2 = 0 then e / 2 else (e + p) / 2

/-- One move of the inverse, legal only in the state its premise names. -/
inductive Move (p : Int) : State → State → Prop
  /-- Halving an even `g`, and `e` modulo `p`. -/
  | halve {f g d e : Int} : g % 2 = 0 → Move p ⟨f, g, d, e⟩ ⟨f, g / 2, d, halve p e⟩
  /-- Swapping `(f, g)` to `(g, -f)` once `g` is odd, and `(d, e)` with them. -/
  | swap {f g d e : Int} : g % 2 = 1 → Move p ⟨f, g, d, e⟩ ⟨g, -f, e, -d⟩
  /-- Adding `w · f` to `g`, and `w · d` to `e`. -/
  | cancel {f g d e : Int} (w : Int) : Move p ⟨f, g, d, e⟩ ⟨f, g + w * f, d, e + w * d⟩

/-- Any number of moves. -/
inductive Reaches (p : Int) : State → State → Prop
  | refl (s : State) : Reaches p s s
  | step {s t u : State} : Move p s t → Reaches p t u → Reaches p s u

/-- Where `TryInvertPlain` starts for an input `x`: `f = p`, `g = x`, `d = 0`, `e = 1`. -/
def start (p x : Int) : State := ⟨p, x, 0, 1⟩

/-- The congruences, `f` odd, and the same common divisors as `p` and `x`. -/
def Invariant (p x : Int) (s : State) : Prop :=
  s.f % 2 = 1 ∧ p ∣ s.f - s.d * x ∧ p ∣ s.g - s.e * x ∧
    ∀ c : Int, (c ∣ s.f ∧ c ∣ s.g) ↔ (c ∣ p ∧ c ∣ x)

/-- What `TryInvertPlain` writes: `±d` by the sign of `f`, reduced modulo `p`. -/
def result (p : Int) (s : State) : Int := if s.f < 0 then (-s.d) % p else s.d % p

theorem odd_dvd_double {c a : Int} (odd : c % 2 = 1) (h : c ∣ 2 * a) : c ∣ a := by
  have split := Int.emod_add_mul_ediv c 2
  have identity : a = (c / 2 + 1) * (2 * a) - c * a := by grind
  rw [identity]
  exact Int.dvd_sub (Int.dvd_trans h (Int.dvd_mul_left _ _)) (Int.dvd_mul_right c a)

theorem odd_of_dvd_odd {c f : Int} (odd : f % 2 = 1) (h : c ∣ f) : c % 2 = 1 := by
  have : ¬ (2 : Int) ∣ c := fun two => by
    have := Int.emod_emod_of_dvd f (Int.dvd_trans two h)
    have := Int.emod_eq_zero_of_dvd (Int.dvd_trans two h)
    omega
  have := Int.emod_two_eq c
  rcases this with zero | one
  · exact absurd (Int.dvd_of_emod_eq_zero zero) ‹_›
  · exact one

theorem double_halve (p e : Int) (odd : p % 2 = 1) :
    2 * halve p e = e ∨ 2 * halve p e = e + p := by
  unfold halve
  split <;> omega

theorem move_invariant {p x : Int} (oddP : p % 2 = 1) {s t : State} (move : Move p s t)
    (inv : Invariant p x s) : Invariant p x t := by
  obtain ⟨oddF, congF, congG, common⟩ := inv
  cases move with
  | halve even =>
    rename_i f g d e
    refine ⟨oddF, congF, ?_, fun c => ?_⟩
    · apply odd_dvd_double oddP
      have doubled : 2 * (g / 2 - halve p e * x) = (g - e * x) - (2 * halve p e - e) * x := by
        have := Int.emod_add_mul_ediv g 2
        grind
      rw [doubled]
      rcases double_halve p e oddP with same | plus
      · rw [same, Int.sub_self, Int.zero_mul, Int.sub_zero]; exact congG
      · rw [plus, show e + p - e = p by omega]
        exact Int.dvd_sub congG (Int.dvd_mul_right p x)
    · rw [← common c]
      have twice : g = 2 * (g / 2) := by have := Int.emod_add_mul_ediv g 2; omega
      constructor
      · rintro ⟨cf, ch⟩
        exact ⟨cf, twice ▸ Int.dvd_trans ch (Int.dvd_mul_left _ _)⟩
      · rintro ⟨cf, cg⟩
        exact ⟨cf, odd_dvd_double (odd_of_dvd_odd oddF cf) (twice ▸ cg)⟩
  | swap odd =>
    rename_i f g d e
    refine ⟨odd, congG, ?_, fun c => ?_⟩
    · have : -f - -d * x = -(f - d * x) := by grind
      rw [this]; exact (Int.dvd_neg).mpr congF
    · rw [← common c, Int.dvd_neg]
      exact ⟨fun ⟨a, b⟩ => ⟨b, a⟩, fun ⟨a, b⟩ => ⟨b, a⟩⟩
  | cancel w =>
    rename_i f g d e
    refine ⟨oddF, congF, ?_, fun c => ?_⟩
    · have : g + w * f - (e + w * d) * x = (g - e * x) + w * (f - d * x) := by grind
      rw [this]; exact Int.dvd_add congG (Int.dvd_mul_of_dvd_right congF)
    · rw [← common c]
      constructor
      · rintro ⟨cf, cg⟩
        have : g = g + w * f - w * f := by omega
        exact ⟨cf, this ▸ Int.dvd_sub cg (Int.dvd_mul_of_dvd_right cf)⟩
      · rintro ⟨cf, cg⟩
        exact ⟨cf, Int.dvd_add cg (Int.dvd_mul_of_dvd_right cf)⟩

theorem reaches_invariant {p x : Int} (oddP : p % 2 = 1) {s t : State} (reaches : Reaches p s t)
    (inv : Invariant p x s) : Invariant p x t := by
  induction reaches with
  | refl => exact inv
  | step move _ ih => exact ih (move_invariant oddP move inv)

theorem start_invariant {p x : Int} (oddP : p % 2 = 1) : Invariant p x (start p x) := by
  refine ⟨oddP, by simp [start], by simp [start], fun c => Iff.rfl⟩

/-- Once `g` is 0, `f` is `±1` and `result` is the inverse of `x` modulo `p`, for any `x` that
    shares no factor with `p` (every `x` in `[1, p)`, as `p` is prime). Whatever moves led there. -/
theorem correct {p x : Int} (oddP : p % 2 = 1) (large : 1 < p)
    (coprime : ∀ c : Int, c ∣ p → c ∣ x → c ∣ 1) {s : State} (reaches : Reaches p (start p x) s)
    (finished : s.g = 0) :
    (s.f = 1 ∨ s.f = -1) ∧ 0 ≤ result p s ∧ result p s < p ∧ result p s * x % p = 1 := by
  obtain ⟨_, congF, _, common⟩ := reaches_invariant oddP reaches (start_invariant oddP)
  obtain ⟨fp, fx⟩ := (common s.f).mp ⟨Int.dvd_refl _, finished ▸ Int.dvd_zero _⟩
  have unit : s.f.natAbs = 1 := Nat.dvd_one.mp (Int.natAbs_dvd_natAbs.mpr (coprime _ fp fx))
  have sign : s.f = 1 ∨ s.f = -1 := by
    rcases Int.natAbs_eq s.f with h | h <;> rw [unit] at h <;> simp [h]
  refine ⟨sign, ?_, ?_, ?_⟩
  · unfold result; split <;> exact Int.emod_nonneg _ (by omega)
  · unfold result; split <;> exact Int.emod_lt_of_pos _ (by omega)
  · have product : ∀ r : Int, p ∣ 1 - r * x → r % p * x % p = 1 := fun r h => by
      obtain ⟨k, hk⟩ := h
      have reduced : r % p * x % p = r * x % p := by
        rw [Int.mul_emod, Int.emod_emod_of_dvd _ (Int.dvd_refl p), ← Int.mul_emod]
      have : r * x = 1 + p * (-k) := by rw [Int.mul_neg]; omega
      rw [reduced, this, Int.add_mul_emod_self_left]
      exact Int.emod_eq_of_lt (by omega) large
    unfold result
    rcases sign with one | minus
    · simp only [show ¬ s.f < 0 by omega, ite_false]
      exact product s.d (by rw [one] at congF; exact congF)
    · simp only [show s.f < 0 by omega, ite_true]
      exact product (-s.d) (by
        rw [minus] at congF
        have : 1 - -s.d * x = -(-1 - s.d * x) := by grind
        rw [this]; exact Int.dvd_neg.mpr congF)

/-- Theorem 11.2's bound for inputs below `2^384` fits in `MaxBatches = 18` batches of 62. -/
theorem batches_cover_bound : (49 * 384 + 57) / 17 ≤ 18 * 62 := by decide

/-! A witness that `correct`'s hypotheses hold together: a legal run for `x = 3` modulo `p = 7`
    that ends with `g = 0` and yields `5`, the inverse of `3`. -/

theorem sample_coprime : ∀ c : Int, c ∣ 7 → c ∣ 3 → c ∣ 1 := fun _ seven three => by
  have common := Int.dvd_sub seven (Int.dvd_trans three (Int.dvd_mul_left 2 3))
  simpa using common

theorem sample_reaches : Reaches 7 (start 7 3) ⟨1, 0, 5, 14⟩ :=
  .step (.swap (by decide)) <| .step (.cancel 3) <| .step (.halve (by decide)) <|
    .step (.swap (by decide)) <| .step (.cancel 3) (.refl _)

example : result 7 ⟨1, 0, 5, 14⟩ = 5 ∧ result 7 ⟨1, 0, 5, 14⟩ * 3 % 7 = 1 :=
  ⟨by decide, (correct (by decide) (by decide) sample_coprime sample_reaches rfl).2.2.2⟩

end Bls12381Proof.Divsteps
