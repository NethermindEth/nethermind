import EthLib.Cryptography.Hash.Blake2b

/-! BLAKE2b's F over 64-bit vectors, in the statement order and expression shape of
    `Blake2Compression.ComputeScalar`, and its agreement with EthLib's `Blake2b.compress`. -/

namespace Blake2Proof.Compression
open EthLib.Cryptography.Hash

abbrev Word := BitVec 64
abbrev Work := Vector Word 16

/-- `(x >> n) ^ (x << (64 - n))`: the rotation as `ComputeScalar` writes it. -/
def rotr (x : Word) (n : Nat) : Word := (x >>> n) ^^^ (x <<< (64 - n))

/-- G on `(a, b, c, d)` with message words `x` and `y`, as `ComputeScalar` computes each word:
    it adds `x` to `a` before `b`. -/
def g (a b c d x y : Word) : Word × Word × Word × Word :=
  let a := a + x + b
  let d := rotr (d ^^^ a) 32
  let c := c + d
  let b := rotr (b ^^^ c) 24
  let a := a + y + b
  let d := rotr (d ^^^ a) 16
  let c := c + d
  let b := rotr (b ^^^ c) 63
  (a, b, c, d)

/-- The column step of a round, with message words `x 0 … x 7`: G on each column. The four G
    touch disjoint words, so `ComputeScalar` interleaves them without changing any word. -/
def columns (x : Fin 8 → Word) (v : Work) : Work :=
  let (a0, b0, c0, d0) := g v[0] v[4] v[8] v[12] (x 0) (x 1)
  let (a1, b1, c1, d1) := g v[1] v[5] v[9] v[13] (x 2) (x 3)
  let (a2, b2, c2, d2) := g v[2] v[6] v[10] v[14] (x 4) (x 5)
  let (a3, b3, c3, d3) := g v[3] v[7] v[11] v[15] (x 6) (x 7)
  #v[a0, a1, a2, a3, b0, b1, b2, b3, c0, c1, c2, c3, d0, d1, d2, d3]

/-- The diagonal step of a round, with message words `x 0 … x 7`. -/
def diagonals (x : Fin 8 → Word) (v : Work) : Work :=
  let (a0, b0, c0, d0) := g v[0] v[5] v[10] v[15] (x 0) (x 1)
  let (a1, b1, c1, d1) := g v[1] v[6] v[11] v[12] (x 2) (x 3)
  let (a2, b2, c2, d2) := g v[2] v[7] v[8] v[13] (x 4) (x 5)
  let (a3, b3, c3, d3) := g v[3] v[4] v[9] v[14] (x 6) (x 7)
  #v[a0, a1, a2, a3, b3, b0, b1, b2, c2, c3, c0, c1, d1, d2, d3, d0]

/-- Round `i`: the columns with message words `SIGMA[i mod 10][0..7]`, then the diagonals with
    `SIGMA[i mod 10][8..15]`. -/
def round (m : Work) (i : Nat) (v : Work) : Work :=
  diagonals (fun j => m[Blake2b.SIGMA[i % 10][8 + j.val]])
    (columns (fun j => m[Blake2b.SIGMA[i % 10][j.val]]) v)

/-- The rounds `0 … count - 1`. -/
def rounds (m : Work) : Nat → Work → Work
  | 0, v => v
  | count + 1, v => round m count (rounds m count v)

/-- The final-block word `ComputeScalar` reads from `sh[10]`: all ones for the last block. -/
def flagWord (f : Bool) : Word := if f then BitVec.allOnes 64 else 0

/-- The work vector before the first round: `h`, the IV, and `t0`, `t1` and `f0` xored into
    words 12 to 14. -/
def initial (h : Vector Word 8) (t0 t1 f0 : Word) : Work :=
  let iv := Blake2b.IV.map UInt64.toBitVec
  #v[h[0], h[1], h[2], h[3], h[4], h[5], h[6], h[7], iv[0], iv[1], iv[2], iv[3],
    iv[4] ^^^ t0, iv[5] ^^^ t1, iv[6] ^^^ f0, iv[7]]

/-- F as `ComputeScalar` computes it: the new state `h[i] ^ (v[i] ^ v[i + 8])`. -/
def compress (count : Nat) (h : Vector Word 8) (m : Work) (t0 t1 f0 : Word) : Vector Word 8 :=
  let v := rounds m count (initial h t0 t1 f0)
  Vector.ofFn fun i => h[i] ^^^ (v[i] ^^^ v[i.val + 8])

/-! ## Agreement with EthLib -/

theorem rotr_toBitVec (x : UInt64) (n : UInt64) (h0 : 0 < n.toNat) (h64 : n.toNat < 64) :
    (Blake2b.rotr x n).toBitVec = rotr x.toBitVec n.toNat := by
  have sub : (64 - n).toNat = 64 - n.toNat := by
    rw [UInt64.toNat_sub_of_le _ _ (by rw [UInt64.le_iff_toNat_le]; simp; omega)]; simp
  simp only [Blake2b.rotr, rotr, UInt64.toBitVec_xor, UInt64.toBitVec_shiftRight,
    UInt64.toBitVec_shiftLeft, BitVec.ushiftRight_eq', BitVec.shiftLeft_eq', BitVec.toNat_umod,
    UInt64.toNat_toBitVec, sub]
  congr 2 <;> simp <;> omega

theorem rotr32 (z : UInt64) : (Blake2b.rotr z 32).toBitVec = rotr z.toBitVec 32 :=
  rotr_toBitVec z 32 (by decide) (by decide)
theorem rotr24 (z : UInt64) : (Blake2b.rotr z 24).toBitVec = rotr z.toBitVec 24 :=
  rotr_toBitVec z 24 (by decide) (by decide)
theorem rotr16 (z : UInt64) : (Blake2b.rotr z 16).toBitVec = rotr z.toBitVec 16 :=
  rotr_toBitVec z 16 (by decide) (by decide)
theorem rotr63 (z : UInt64) : (Blake2b.rotr z 63).toBitVec = rotr z.toBitVec 63 :=
  rotr_toBitVec z 63 (by decide) (by decide)

/-- EthLib's G on four words: the new `(a, b, c, d)`. -/
def gWords (a b c d x y : UInt64) : UInt64 × UInt64 × UInt64 × UInt64 :=
  let a := a + b + x
  let d := Blake2b.rotr (d ^^^ a) 32
  let c := c + d
  let b := Blake2b.rotr (b ^^^ c) 24
  let a := a + b + y
  let d := Blake2b.rotr (d ^^^ a) 16
  let c := c + d
  let b := Blake2b.rotr (b ^^^ c) 63
  (a, b, c, d)

/-- `Blake2b.mix` writes `gWords` of its four words back to them. -/
theorem mix_eq (v : Vector UInt64 16) (a b c d : Fin 16) (x y : UInt64)
    (hab : a.val ≠ b.val) (hac : a.val ≠ c.val) (had : a.val ≠ d.val) (hbc : b.val ≠ c.val)
    (hbd : b.val ≠ d.val) (hcd : c.val ≠ d.val) :
    Blake2b.mix v a b c d x y =
      (((v.set a (gWords v[a] v[b] v[c] v[d] x y).1).set b (gWords v[a] v[b] v[c] v[d] x y).2.1).set c
        (gWords v[a] v[b] v[c] v[d] x y).2.2.1).set d (gWords v[a] v[b] v[c] v[d] x y).2.2.2 := by
  simp only [Blake2b.mix, gWords, Fin.getElem_fin, Vector.getElem_set_self, Vector.getElem_set_ne _ _ hab,
    Vector.getElem_set_ne _ _ hac, Vector.getElem_set_ne _ _ had, Vector.getElem_set_ne _ _ hbc,
    Vector.getElem_set_ne _ _ hbd, Vector.getElem_set_ne _ _ hcd,
    Vector.getElem_set_ne _ _ (Ne.symm hab), Vector.getElem_set_ne _ _ (Ne.symm hac),
    Vector.getElem_set_ne _ _ (Ne.symm had), Vector.getElem_set_ne _ _ (Ne.symm hbc),
    Vector.getElem_set_ne _ _ (Ne.symm hbd), Vector.getElem_set_ne _ _ (Ne.symm hcd)]
  apply Vector.ext
  intro i hi
  simp only [Vector.getElem_set]
  by_cases ha : a.val = i <;> by_cases hb : b.val = i <;> by_cases hc : c.val = i <;>
    by_cases hd : d.val = i <;> simp only [ha, hb, hc, hd, ite_true, ite_false] <;> omega

theorem gWords_toBitVec (a b c d x y : UInt64) :
    ((gWords a b c d x y).1.toBitVec, (gWords a b c d x y).2.1.toBitVec,
      (gWords a b c d x y).2.2.1.toBitVec, (gWords a b c d x y).2.2.2.toBitVec) =
      g a.toBitVec b.toBitVec c.toBitVec d.toBitVec x.toBitVec y.toBitVec := by
  have swap : ∀ p q r : Word, p + q + r = p + r + q := fun p q r => by ac_rfl
  simp only [gWords, g, UInt64.toBitVec_add, UInt64.toBitVec_xor, rotr32, rotr24, rotr16, rotr63]
  rw [swap a.toBitVec b.toBitVec x.toBitVec]
  generalize a.toBitVec + x.toBitVec + b.toBitVec = a1
  generalize rotr (b.toBitVec ^^^ _) 24 = b1
  rw [swap a1 b1 y.toBitVec]

theorem gWords_a (a b c d x y : UInt64) : (gWords a b c d x y).1.toBitVec =
    (g a.toBitVec b.toBitVec c.toBitVec d.toBitVec x.toBitVec y.toBitVec).1 :=
  congrArg (·.1) (gWords_toBitVec a b c d x y)
theorem gWords_b (a b c d x y : UInt64) : (gWords a b c d x y).2.1.toBitVec =
    (g a.toBitVec b.toBitVec c.toBitVec d.toBitVec x.toBitVec y.toBitVec).2.1 :=
  congrArg (·.2.1) (gWords_toBitVec a b c d x y)
theorem gWords_c (a b c d x y : UInt64) : (gWords a b c d x y).2.2.1.toBitVec =
    (g a.toBitVec b.toBitVec c.toBitVec d.toBitVec x.toBitVec y.toBitVec).2.2.1 :=
  congrArg (·.2.2.1) (gWords_toBitVec a b c d x y)
theorem gWords_d (a b c d x y : UInt64) : (gWords a b c d x y).2.2.2.toBitVec =
    (g a.toBitVec b.toBitVec c.toBitVec d.toBitVec x.toBitVec y.toBitVec).2.2.2 :=
  congrArg (·.2.2.2) (gWords_toBitVec a b c d x y)

/-- The values of the `Fin 16` literals the mixes index with. -/
theorem val16 :
    ((0 : Fin 16) : Nat) = 0 ∧ ((1 : Fin 16) : Nat) = 1 ∧ ((2 : Fin 16) : Nat) = 2 ∧
    ((3 : Fin 16) : Nat) = 3 ∧ ((4 : Fin 16) : Nat) = 4 ∧ ((5 : Fin 16) : Nat) = 5 ∧
    ((6 : Fin 16) : Nat) = 6 ∧ ((7 : Fin 16) : Nat) = 7 ∧ ((8 : Fin 16) : Nat) = 8 ∧
    ((9 : Fin 16) : Nat) = 9 ∧ ((10 : Fin 16) : Nat) = 10 ∧ ((11 : Fin 16) : Nat) = 11 ∧
    ((12 : Fin 16) : Nat) = 12 ∧ ((13 : Fin 16) : Nat) = 13 ∧ ((14 : Fin 16) : Nat) = 14 ∧
    ((15 : Fin 16) : Nat) = 15 := by decide

/-- EthLib's column step: G on each column in turn. -/
def columnMixes (x : Fin 8 → UInt64) (v : Vector UInt64 16) : Vector UInt64 16 :=
  Blake2b.mix (Blake2b.mix (Blake2b.mix (Blake2b.mix v 0 4 8 12 (x 0) (x 1)) 1 5 9 13 (x 2) (x 3))
    2 6 10 14 (x 4) (x 5)) 3 7 11 15 (x 6) (x 7)

/-- EthLib's diagonal step. -/
def diagonalMixes (x : Fin 8 → UInt64) (v : Vector UInt64 16) : Vector UInt64 16 :=
  Blake2b.mix (Blake2b.mix (Blake2b.mix (Blake2b.mix v 0 5 10 15 (x 0) (x 1)) 1 6 11 12 (x 2) (x 3))
    2 7 8 13 (x 4) (x 5)) 3 4 9 14 (x 6) (x 7)

theorem round_eq_mixes (m v : Vector UInt64 16) (i : Nat) :
    Blake2b.round m i v = diagonalMixes (fun j => m[Blake2b.SIGMA[i % 10][8 + j.val]])
      (columnMixes (fun j => m[Blake2b.SIGMA[i % 10][j.val]]) v) := rfl

theorem columns_toBitVec (v : Vector UInt64 16) (x : Fin 8 → UInt64) :
    (columnMixes x v).map UInt64.toBitVec =
      columns (fun j => (x j).toBitVec) (v.map UInt64.toBitVec) := by
  simp (disch := decide) only [columnMixes, mix_eq]
  apply Vector.ext
  intro i hi
  match i, hi with
  | 0, _ | 1, _ | 2, _ | 3, _ | 4, _ | 5, _ | 6, _ | 7, _ | 8, _ | 9, _ | 10, _ | 11, _ | 12, _
  | 13, _ | 14, _ | 15, _ =>
    simp only [Vector.getElem_map, Vector.getElem_set, Fin.getElem_fin, ↓reduceIte, columns,
      Vector.getElem_mk, List.getElem_toArray, List.getElem_cons_zero, List.getElem_cons_succ,
      gWords_a, gWords_b, gWords_c, gWords_d, val16, Nat.reduceEqDiff]
  | n + 16, h => exact absurd h (by omega)

theorem diagonals_toBitVec (v : Vector UInt64 16) (x : Fin 8 → UInt64) :
    (diagonalMixes x v).map UInt64.toBitVec =
      diagonals (fun j => (x j).toBitVec) (v.map UInt64.toBitVec) := by
  simp (disch := decide) only [diagonalMixes, mix_eq]
  apply Vector.ext
  intro i hi
  match i, hi with
  | 0, _ | 1, _ | 2, _ | 3, _ | 4, _ | 5, _ | 6, _ | 7, _ | 8, _ | 9, _ | 10, _ | 11, _ | 12, _
  | 13, _ | 14, _ | 15, _ =>
    simp only [Vector.getElem_map, Vector.getElem_set, Fin.getElem_fin, ↓reduceIte, diagonals,
      Vector.getElem_mk, List.getElem_toArray, List.getElem_cons_zero, List.getElem_cons_succ,
      gWords_a, gWords_b, gWords_c, gWords_d, val16, Nat.reduceEqDiff]
  | n + 16, h => exact absurd h (by omega)

theorem round_toBitVec (m v : Vector UInt64 16) (i : Nat) :
    (Blake2b.round m i v).map UInt64.toBitVec =
      round (m.map UInt64.toBitVec) i (v.map UInt64.toBitVec) := by
  rw [round_eq_mixes, diagonals_toBitVec, columns_toBitVec]
  simp only [round, Fin.getElem_fin, Vector.getElem_map]

theorem roundsFrom_succ (m : Vector UInt64 16) (start count : Nat) (v : Vector UInt64 16) :
    Blake2b.roundsFrom m start (count + 1) v =
      Blake2b.round m (start + count) (Blake2b.roundsFrom m start count v) := by
  induction count generalizing start v with
  | zero => rfl
  | succ count ih =>
    rw [Blake2b.roundsFrom, ih, Blake2b.roundsFrom]
    congr 1; omega

theorem roundsFrom_toBitVec (m v : Vector UInt64 16) (count : Nat) :
    (Blake2b.roundsFrom m 0 count v).map UInt64.toBitVec =
      rounds (m.map UInt64.toBitVec) count (v.map UInt64.toBitVec) := by
  induction count with
  | zero => rfl
  | succ count ih => rw [roundsFrom_succ, round_toBitVec, ih, Nat.zero_add]; rfl

/-- EthLib's work vector before the first round. -/
def ethInitial (h : Vector UInt64 8) (t0 t1 : UInt64) (f : Bool) : Vector UInt64 16 :=
  let v : Vector UInt64 16 := h ++ Blake2b.IV
  let v := v.set 12 (v[12] ^^^ t0)
  let v := v.set 13 (v[13] ^^^ t1)
  if f then v.set 14 (v[14] ^^^ 0xFFFFFFFFFFFFFFFF) else v

theorem ethInitial_toBitVec (h : Vector UInt64 8) (t0 t1 : UInt64) (f : Bool) :
    (ethInitial h t0 t1 f).map UInt64.toBitVec =
      initial (h.map UInt64.toBitVec) t0.toBitVec t1.toBitVec (flagWord f) := by
  apply Vector.ext
  intro i hi
  cases f <;>
  match i, hi with
  | 0, _ | 1, _ | 2, _ | 3, _ | 4, _ | 5, _ | 6, _ | 7, _ | 8, _ | 9, _ | 10, _ | 11, _ | 12, _
  | 13, _ | 14, _ | 15, _ =>
    simp [ethInitial, initial, flagWord]
    all_goals first
      | rw [Vector.getElem_append_left (by omega)]
      | (rw [Vector.getElem_append_right]; all_goals first | rfl | omega)
  | n + 16, h => exact absurd h (by omega)

/-- `compress` is EthLib's F, read through `UInt64.toBitVec`, with `f0 = flagWord f`. -/
theorem compress_eq (count : Nat) (h : Vector UInt64 8) (m : Vector UInt64 16) (t0 t1 : UInt64)
    (f : Bool) :
    (Blake2b.compress count h m t0 t1 f).map UInt64.toBitVec =
      compress count (h.map UInt64.toBitVec) (m.map UInt64.toBitVec) t0.toBitVec t1.toBitVec
        (flagWord f) := by
  have unfold : Blake2b.compress count h m t0 t1 f =
      Vector.ofFn fun i => h[i] ^^^ (Blake2b.roundsFrom m 0 count (ethInitial h t0 t1 f))[i] ^^^
        (Blake2b.roundsFrom m 0 count (ethInitial h t0 t1 f))[i.val + 8] := rfl
  rw [unfold, compress, ← ethInitial_toBitVec, ← roundsFrom_toBitVec]
  apply Vector.ext
  intro i hi
  simp only [Vector.getElem_map, Vector.getElem_ofFn, UInt64.toBitVec_xor, BitVec.xor_assoc,
    Fin.getElem_fin]

end Blake2Proof.Compression
