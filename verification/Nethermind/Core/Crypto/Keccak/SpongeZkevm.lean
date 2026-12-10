import Nethermind.Core.Crypto.Keccak.Sponge

/-! The words the zkEVM guest's `KeccakHash.Sponge` absorbs, against leanVM's padding
    (`Specs/LeanVm/Keccak.lean`). The guest never materialises the padded last block: it XORs the
    tail's whole lanes, then one word holding the tail's last `0` to `7` bytes and the `0x01` pad
    byte (`lastWord`), then `0x80` into the top byte of lane 16. `padBlock_word` says those are the
    padded block's little-endian words, `0x81` collapse included, and `paddedLastWord_eq` that
    the guest's shift trick computes `lastWord` from the word ending the message. -/

namespace KeccakProof.SpongeZkevm
open CIL.Safety (byteNumber byteNumber_append)
open LeanVM.Protocol.KeccakHash (padBlock rate)
open KeccakProof.Sponge (pad wordsOf absorbLanes xorBlock)

/-- The little-endian word of the 8 bytes at `offset`. -/
def wordAt (bytes : List (BitVec 8)) (offset : Nat) : BitVec 64 :=
  BitVec.ofNat 64 (byteNumber ((bytes.drop offset).take 8))

/-- The tail's bytes past its last whole lane, then the `0x01` pad byte, as a lane. -/
def lastWord (tail : List (BitVec 8)) : BitVec 64 :=
  BitVec.ofNat 64 (byteNumber (tail.drop (8 * (tail.length / 8))) + 256 ^ (tail.length % 8))

/-- What the guest XORs into lane `j` for a tail shorter than a block, before lane 16's `0x80`. -/
def tailWord (tail : List (BitVec 8)) (j : Nat) : BitVec 64 :=
  if j < tail.length / 8 then wordAt tail (8 * j)
  else if j = tail.length / 8 then lastWord tail else 0

/-- `0x80` in the top byte: the last pad bit, as the guest XORs it into lane 16. -/
def lastPad : BitVec 64 := 0x8000000000000000#64

/-- The padded message over the bytes the CIL model reads. -/
def padBits (data : List (BitVec 8)) : List (BitVec 8) :=
  (pad (data.map UInt8.ofBitVec)).map UInt8.toBitVec

/-- The padded last block over the bytes the CIL model reads. -/
def padBlockBits (tail : List (BitVec 8)) : List (BitVec 8) :=
  (padBlock (tail.map UInt8.ofBitVec)).map UInt8.toBitVec

theorem map_ofBitVec_toBitVec (bytes : List (BitVec 8)) :
    (bytes.map UInt8.ofBitVec).map UInt8.toBitVec = bytes := by
  induction bytes with
  | nil => rfl
  | cons b bs ih => simp only [List.map_cons, ih]

/-- Modifying past a first part modifies the second. -/
theorem modify_append_right {α : Type} (f : α → α) (xs ys : List α) (i : Nat) (le : xs.length ≤ i) :
    (xs ++ ys).modify i f = xs ++ ys.modify (i - xs.length) f := by
  induction xs generalizing i with
  | nil => simp
  | cons x xs ih =>
    cases i with
    | zero => simp at le
    | succ i =>
      simp only [List.cons_append, List.modify_succ_cons, List.length_cons,
        ih i (by simp at le; omega), Nat.add_sub_add_right]

/-- The padded block spelled out: `0x01`, zeros, `0x80`, or one `0x81` for a 135-byte tail. -/
theorem padBlock_eq (tail : List UInt8) (short : tail.length < rate) :
    padBlock tail = if tail.length + 1 = rate then tail ++ [0x81] else
      tail ++ [0x01] ++ List.replicate (rate - 2 - tail.length) 0 ++ [0x80] := by
  have hr : rate = 136 := rfl
  unfold padBlock
  simp only [LeanVM.Protocol.KeccakHash.padFirst, LeanVM.Protocol.KeccakHash.padLast]
  rw [modify_append_right _ _ _ _ (Nat.le_refl _), Nat.sub_self]
  obtain ⟨k, hk⟩ : ∃ k, rate - tail.length = k + 1 := ⟨rate - tail.length - 1, by omega⟩
  rw [hk, List.replicate_succ, List.modify_zero_cons, modify_append_right _ _ _ _ (by omega),
    show rate - 1 - tail.length = k by omega]
  split
  · have : k = 0 := by omega
    subst this
    rfl
  · obtain ⟨m, rfl⟩ : ∃ m, k = m + 1 := ⟨k - 1, by omega⟩
    rw [List.modify_succ_cons, List.replicate_succ', modify_append_right _ _ _ _ (by simp),
      List.length_replicate, Nat.sub_self, show rate - 2 - tail.length = m by omega]
    simp only [List.modify_zero_cons, List.append_assoc, List.cons_append, List.nil_append]
    rfl

/-- `byteNumber` of a run of zeros. -/
theorem byteNumber_zeros (count : Nat) : byteNumber (List.replicate count 0) = 0 := by
  induction count with
  | zero => rfl
  | succ count ih => simp only [List.replicate_succ, byteNumber, List.foldr_cons] at *; rw [ih]; rfl

/-- A word that the first part holds whole. -/
theorem wordAt_append_left (xs ys : List (BitVec 8)) (offset : Nat) (inside : offset + 8 ≤ xs.length) :
    wordAt (xs ++ ys) offset = wordAt xs offset := by
  unfold wordAt
  rw [List.drop_append_of_le_length (by omega), List.take_append_of_le_length (by simp; omega)]

/-- A word past a first part of whole lanes. -/
theorem wordAt_append_right (xs ys : List (BitVec 8)) (a j : Nat) (length : xs.length = 8 * a)
    (past : a ≤ j) : wordAt (xs ++ ys) (8 * j) = wordAt ys (8 * (j - a)) := by
  unfold wordAt
  rw [List.drop_append, List.drop_eq_nil_of_le (by omega), List.nil_append, length,
    Nat.mul_sub]

/-- The word of an 8-byte chunk. -/
theorem wordAt_chunk (chunk rest : List (BitVec 8)) (length : chunk.length = 8) :
    wordAt (chunk ++ rest) 0 = BitVec.ofNat 64 (byteNumber chunk) := by
  unfold wordAt
  rw [List.drop_zero, List.take_append_of_le_length (by omega), List.take_of_length_le (by omega)]

/-- Every word of a run of zeros is zero. -/
theorem wordAt_zeros (count offset : Nat) : wordAt (List.replicate count 0) offset = 0 := by
  unfold wordAt
  rw [List.drop_replicate, List.take_replicate, byteNumber_zeros]
  rfl

/-- ORing in a top bit that the word leaves clear adds it. -/
theorem xor_lastPad (x : Nat) (small : x < 2 ^ 63) :
    BitVec.ofNat 64 x ^^^ lastPad = BitVec.ofNat 64 (x + 0x80 * 256 ^ 7) := by
  apply BitVec.eq_of_toNat_eq
  rw [BitVec.toNat_xor, BitVec.toNat_ofNat, BitVec.toNat_ofNat, Nat.mod_eq_of_lt (by omega),
    Nat.mod_eq_of_lt (by omega)]
  have top : (lastPad).toNat = 2 ^ 63 := rfl
  rw [top, show 0x80 * 256 ^ 7 = 2 ^ 63 from rfl]
  apply Nat.eq_of_testBit_eq
  intro i
  rw [Nat.testBit_xor, Nat.testBit_two_pow]
  by_cases at63 : 63 = i
  · subst at63
    rw [Nat.testBit_lt_two_pow small, Nat.add_comm, Nat.testBit_two_pow_add_eq,
      Nat.testBit_lt_two_pow small]
    rfl
  · rw [Nat.add_comm]
    by_cases above : 63 < i
    · rw [Nat.testBit_lt_two_pow (Nat.lt_trans small (Nat.pow_lt_pow_right (by decide) above)),
        Nat.testBit_lt_two_pow (by
          have : 2 ^ 63 + x < 2 ^ 64 := by omega
          exact Nat.lt_of_lt_of_le this (Nat.pow_le_pow_right (by decide) above))]
      simp [at63]
    · rw [Nat.testBit_two_pow_add_gt (by omega)]
      simp [at63]

/-- The padded last block as whole lanes: the tail's whole lanes, the lane holding its last
    bytes and `0x01`, zero lanes, and `0x80` closing lane 16. -/
theorem padBlockBits_lanes (tail : List (BitVec 8)) (short : tail.length < rate) :
    padBlockBits tail =
      if tail.length / 8 < 16 then
        tail.take (8 * (tail.length / 8)) ++
          ((tail.drop (8 * (tail.length / 8)) ++ [1] ++ List.replicate (7 - tail.length % 8) 0) ++
          (List.replicate (8 * (15 - tail.length / 8)) 0 ++ (List.replicate 7 0 ++ [0x80])))
      else if tail.length = 135 then
        tail.take 128 ++ (tail.drop 128 ++ [0x81])
      else
        tail.take 128 ++ (tail.drop 128 ++ [1] ++ List.replicate (6 - tail.length % 8) 0 ++ [0x80]) := by
  have hr : rate = 136 := rfl
  have length : (tail.map UInt8.ofBitVec).length = tail.length := List.length_map ..
  have split : ∀ n (rest : List (BitVec 8)), tail ++ rest = tail.take n ++ (tail.drop n ++ rest) :=
    fun n rest => by rw [← List.append_assoc, List.take_append_drop]
  unfold padBlockBits
  rw [padBlock_eq _ (by rw [length]; exact short), length]
  split
  · rename_i last
    rw [if_neg (by omega), if_pos (by omega)]
    simp only [List.map_append, map_ofBitVec_toBitVec, List.map_cons, List.map_nil]
    rw [split 128]
    rfl
  · rename_i notLast
    simp only [List.map_append, map_ofBitVec_toBitVec, List.map_cons, List.map_nil,
      List.map_replicate, List.append_assoc]
    split
    · rename_i inner
      have zeros : rate - 2 - tail.length =
          (7 - tail.length % 8) + (8 * (15 - tail.length / 8) + 7) := by omega
      rw [zeros, ← List.replicate_append_replicate, ← List.replicate_append_replicate,
        split (8 * (tail.length / 8))]
      simp only [List.append_assoc, List.cons_append, List.nil_append]
      rfl
    · rename_i outer
      rw [if_neg (by omega), show rate - 2 - tail.length = 6 - tail.length % 8 by omega, split 128]
      simp only [List.append_assoc, List.cons_append, List.nil_append]
      rfl

/-- A chunk of the tail's last bytes, `0x01`, then `pad`. -/
theorem byteNumber_last (last pad : List (BitVec 8)) :
    byteNumber (last ++ [1] ++ pad) =
      byteNumber last + 256 ^ last.length + 256 ^ (last.length + 1) * byteNumber pad := by
  rw [byteNumber_append, byteNumber_append]
  simp only [List.length_append, List.length_cons, List.length_nil, Nat.zero_add]
  have one : byteNumber [1] = 1 := rfl
  rw [one, Nat.mul_one]

/-- `byteNumber` of a byte and the bytes above it. -/
theorem byteNumber_cons_eq (b : BitVec 8) (bs : List (BitVec 8)) :
    byteNumber (b :: bs) = b.toNat + 256 * byteNumber bs := rfl

/-- `byteNumber` of one byte. -/
theorem byteNumber_single (b : BitVec 8) : byteNumber [b] = b.toNat := by
  simp [byteNumber]

/-- `256 ^ p * 256 ^ q` as one power. -/
theorem pow_mul_pow (p q n : Nat) (sum : p + q = n) : 256 ^ p * 256 ^ q = 256 ^ n := by
  rw [← Nat.pow_add, sum]

set_option maxRecDepth 100000 in
/-- The padded last block's lane `j` is what the guest XORs in: `tailWord`, and `lastPad` in
    lane 16. -/
theorem padBlock_word (tail : List (BitVec 8)) (short : tail.length < rate) (j : Nat) (lane : j < 17) :
    wordAt (padBlockBits tail) (8 * j) = tailWord tail j ^^^ (if j = 16 then lastPad else 0) := by
  have hr : rate = 136 := rfl
  have wholeLength : (tail.take (8 * (tail.length / 8))).length = 8 * (tail.length / 8) := by
    simp only [List.length_take]; omega
  have lastLength : (tail.drop (8 * (tail.length / 8))).length = tail.length % 8 := by
    simp only [List.length_drop]; omega
  have lastSmall : byteNumber (tail.drop (8 * (tail.length / 8))) < 256 ^ (tail.length % 8) := by
    have := CIL.Safety.byteNumber_lt (tail.drop (8 * (tail.length / 8)))
    rwa [lastLength] at this
  have p8 : tail.length % 8 < 8 := Nat.mod_lt _ (by decide)
  have lowWord : ∀ n rest, n = 8 * (tail.length / 8) → j < tail.length / 8 →
      wordAt (tail.take n ++ rest) (8 * j) = wordAt tail (8 * j) := by
    intro n rest hn low
    subst hn
    rw [wordAt_append_left _ _ _ (by omega)]
    conv => rhs; rw [← List.take_append_drop (8 * (tail.length / 8)) tail]
    rw [wordAt_append_left _ _ _ (by omega)]
  have xorZero : ∀ x : BitVec 64, x ^^^ 0 = x := fun x => BitVec.xor_zero
  unfold tailWord
  rw [padBlockBits_lanes tail short]
  by_cases low : j < tail.length / 8
  · have not16 : j ≠ 16 := by omega
    rw [if_pos low, if_neg not16, xorZero]
    split
    · exact lowWord _ _ rfl low
    · split
      · exact lowWord _ _ (by omega) low
      · exact lowWord _ _ (by omega) low
  · rw [if_neg low]
    split
    · rename_i inner
      rw [wordAt_append_right _ _ (tail.length / 8) j wholeLength (by omega)]
      by_cases first : j = tail.length / 8
      · have not16 : j ≠ 16 := by omega
        rw [if_pos first, if_neg not16, xorZero, first, Nat.sub_self, Nat.mul_zero,
          wordAt_chunk _ _ (by simp only [List.length_append, List.length_cons, List.length_nil,
            List.length_replicate, lastLength]; omega),
          byteNumber_last, byteNumber_zeros, Nat.mul_zero, Nat.add_zero, lastLength]
        rfl
      · rw [if_neg first]
        have chunk : (tail.drop (8 * (tail.length / 8)) ++ [1] ++
            List.replicate (7 - tail.length % 8) 0).length = 8 * 1 := by
          simp only [List.length_append, List.length_cons, List.length_nil, List.length_replicate,
            lastLength]; omega
        rw [show 8 * (j - tail.length / 8) = 8 * (j - tail.length / 8) from rfl,
          wordAt_append_right _ _ 1 (j - tail.length / 8) chunk (by omega)]
        by_cases top : j = 16
        · subst top
          rw [if_pos rfl, wordAt_append_right _ _ (15 - tail.length / 8) (16 - tail.length / 8 - 1)
              (by simp) (by omega),
            show 16 - tail.length / 8 - 1 - (15 - tail.length / 8) = 0 by omega, Nat.mul_zero,
            ← List.append_nil (List.replicate 7 0 ++ [0x80]), wordAt_chunk _ _ (by simp),
            byteNumber_append, byteNumber_zeros, byteNumber_single,
            show (0 : BitVec 64) = BitVec.ofNat 64 0 from rfl, xor_lastPad 0 (by decide)]
          simp only [List.length_replicate]
          rw [show BitVec.toNat (128 : BitVec 8) = 128 from rfl, Nat.mul_comm]
        · rw [if_neg top, xorZero, wordAt_append_left _ _ _ (by simp; omega), wordAt_zeros]
    · rename_i outer
      have j16 : j = 16 := by omega
      have q16 : tail.length / 8 = 16 := by omega
      subst j16
      rw [if_pos q16.symm, if_pos rfl]
      unfold lastWord
      rw [q16, show 8 * 16 = 128 from rfl]
      have takeLength : (tail.take 128).length = 8 * 16 := by simp; omega
      have lastLength : (tail.drop 128).length = tail.length % 8 := by simp; omega
      have lastSmall : byteNumber (tail.drop 128) < 256 ^ (tail.length % 8) := by
        have := CIL.Safety.byteNumber_lt (tail.drop 128); rwa [lastLength] at this
      have shift : ∀ rest, wordAt (tail.take 128 ++ rest) 128 = wordAt rest 0 := by
        intro rest
        have := wordAt_append_right (tail.take 128) rest 16 16 takeLength (Nat.le_refl _)
        simpa using this
      split
      · rename_i full
        have p7 : tail.length % 8 = 7 := by omega
        rw [shift, ← List.append_nil (tail.drop 128 ++ [0x81]), wordAt_chunk _ _ (by simp; omega),
          byteNumber_append, byteNumber_single, lastLength, p7,
          xor_lastPad _ (by rw [p7] at lastSmall; have : 256 ^ 7 = 2 ^ 56 := rfl; omega)]
        apply congrArg (BitVec.ofNat 64)
        have byte : BitVec.toNat (129 : BitVec 8) = 129 := rfl
        omega
      · rename_i notFull
        have p6 : tail.length % 8 ≤ 6 := by omega
        rw [shift,
          ← List.append_nil (tail.drop 128 ++ [1] ++ List.replicate (6 - tail.length % 8) 0 ++ [0x80]),
          wordAt_chunk _ _ (by simp; omega), List.append_assoc (tail.drop 128 ++ [1]),
          byteNumber_last, byteNumber_append, byteNumber_zeros, byteNumber_single, lastLength,
          xor_lastPad _ (by
            have : 256 ^ (tail.length % 8) ≤ 256 ^ 6 := Nat.pow_le_pow_right (by decide) p6
            have : 256 ^ 6 = 2 ^ 48 := rfl
            omega)]
        simp only [List.length_replicate, Nat.zero_add]
        apply congrArg (BitVec.ofNat 64)
        have byte : BitVec.toNat (128 : BitVec 8) = 128 := rfl
        have power := pow_mul_pow (tail.length % 8 + 1) (6 - tail.length % 8) 7 (by omega)
        rw [← Nat.mul_assoc, power, byte, Nat.mul_comm (256 ^ 7) 128]
#print axioms padBlock_word

/-- The guest's `PaddedLastWord`: drop the low byte of the word ending the message, set the pad
    byte above the rest and shift the lot down by `7 - partial` bytes. -/
theorem paddedLastWord_eq (eight : List (BitVec 8)) (length : eight.length = 8) (p : Nat) (small : p < 8) :
    ((BitVec.ofNat 64 (byteNumber eight) >>> 8) ||| 0x0100000000000000#64) >>> (8 * (7 - p)) =
      BitVec.ofNat 64 (byteNumber (eight.drop (8 - p)) + 256 ^ p) := by
  have takeLength : (eight.take (8 - p)).length = 8 - p := by simp; omega
  obtain ⟨a0, rest, first⟩ := List.exists_cons_of_length_pos (l := eight.take (8 - p)) (by omega)
  have restLength : rest.length = 7 - p := by
    have := congrArg List.length first; simp only [List.length_cons] at this; omega
  have tailLength : (eight.drop (8 - p)).length = p := by simp; omega
  generalize hb : eight.drop (8 - p) = b at tailLength ⊢
  have number : byteNumber eight = a0.toNat + 256 * (byteNumber rest + 256 ^ (7 - p) * byteNumber b) := by
    conv => lhs; rw [← List.take_append_drop (8 - p) eight, first, hb]
    rw [List.cons_append, byteNumber_cons_eq, byteNumber_append, restLength]
  have a0small : a0.toNat < 256 := a0.isLt
  have restSmall : byteNumber rest < 256 ^ (7 - p) := restLength ▸ CIL.Safety.byteNumber_lt rest
  have bSmall : byteNumber b < 256 ^ p := tailLength ▸ CIL.Safety.byteNumber_lt b
  have whole : 256 ^ (7 - p) * 256 ^ p = 2 ^ 56 := pow_mul_pow _ _ 7 (by omega)
  have bound : 256 ^ (7 - p) * byteNumber b + 256 ^ (7 - p) ≤ 2 ^ 56 := by
    rw [← whole, ← Nat.mul_add_one]
    exact Nat.mul_le_mul_left _ bSmall
  have pBound : 256 ^ p ≤ 2 ^ 56 := by
    have : 0 < 256 ^ (7 - p) := Nat.pow_pos (by decide)
    rw [← whole]; exact Nat.le_mul_of_pos_left _ this
  have eightSmall : byteNumber eight < 2 ^ 64 := by
    have := CIL.Safety.byteNumber_lt eight; rwa [length] at this
  apply BitVec.eq_of_toNat_eq
  simp only [BitVec.toNat_ushiftRight, BitVec.toNat_or, BitVec.toNat_ofNat, Nat.shiftRight_eq_div_pow]
  rw [Nat.mod_eq_of_lt eightSmall, Nat.mod_eq_of_lt (by omega)]
  have low : byteNumber eight / 2 ^ 8 = byteNumber rest + 256 ^ (7 - p) * byteNumber b := by
    rw [number, show (2 : Nat) ^ 8 = 256 from rfl, Nat.add_mul_div_left _ _ (by decide),
      Nat.div_eq_of_lt a0small, Nat.zero_add]
  rw [low, show (72057594037927936 : Nat) = 2 ^ 56 * 1 from rfl, Nat.or_comm,
    ← Nat.two_pow_add_eq_or_of_lt (by omega), Nat.mul_one,
    show (2 : Nat) ^ (8 * (7 - p)) = 256 ^ (7 - p) by rw [Nat.pow_mul],
    ← whole, show 256 ^ (7 - p) * 256 ^ p + (byteNumber rest + 256 ^ (7 - p) * byteNumber b) =
      byteNumber rest + 256 ^ (7 - p) * (byteNumber b + 256 ^ p) by rw [Nat.mul_add]; omega,
    Nat.add_mul_div_left _ _ (Nat.pow_pos (by decide)), Nat.div_eq_of_lt restSmall,
    Nat.zero_add]
  exact (Nat.mod_eq_of_lt (by omega)).symm
#print axioms paddedLastWord_eq

/-- A word wholly past a first part. -/
theorem wordAt_append_past (xs ys : List (BitVec 8)) (offset : Nat) (past : xs.length ≤ offset) :
    wordAt (xs ++ ys) offset = wordAt ys (offset - xs.length) := by
  unfold wordAt
  rw [List.drop_append, List.drop_eq_nil_of_le past, List.nil_append]

/-- The padded message: the whole blocks, then the padded last block. -/
theorem padBits_eq (data : List (BitVec 8)) :
    padBits data = data.take (136 * (data.length / 136)) ++
      padBlockBits (data.drop (136 * (data.length / 136))) := by
  unfold padBits padBlockBits pad
  simp only [List.length_map, List.map_append, List.map_take, List.map_drop, map_ofBitVec_toBitVec]
  rfl

/-- Lane `j` of whole block `i` of the padded message is the message's own word. -/
theorem padBits_whole (data : List (BitVec 8)) (i j : Nat) (whole : i < data.length / 136)
    (lane : j < 17) : wordsOf (padBits data) i j = wordAt data (136 * i + 8 * j) := by
  have inside : 136 * i + 8 * j + 8 ≤ 136 * (data.length / 136) := by omega
  show wordAt (padBits data) (136 * i + 8 * j) = _
  rw [padBits_eq, wordAt_append_left _ _ _ (by simp; omega)]
  conv => rhs; rw [← List.take_append_drop (136 * (data.length / 136)) data]
  rw [wordAt_append_left _ _ _ (by simp; omega)]
#print axioms padBits_whole

/-- Lane `j` of the last block of the padded message is the padded tail's. -/
theorem padBits_last (data : List (BitVec 8)) (j : Nat) :
    wordsOf (padBits data) (data.length / 136) j =
      wordAt (padBlockBits (data.drop (136 * (data.length / 136)))) (8 * j) := by
  show wordAt (padBits data) (136 * (data.length / 136) + 8 * j) = _
  have length : (data.take (136 * (data.length / 136))).length = 136 * (data.length / 136) := by
    simp; omega
  rw [padBits_eq, wordAt_append_past _ _ _ (by omega), length]
  congr 1
  omega
#print axioms padBits_last

/-- One more block of `absorbLanes`: XOR the next block's words in, then the 24 rounds. -/
theorem absorbLanes_succ (k : Nat) (v : KeccakProof.Round.Lanes) (words : Nat → Nat → BitVec 64) :
    absorbLanes (k + 1) v words = KeccakProof.Round.rounds 24 (xorBlock (absorbLanes k v words) (words k)) := by
  induction k generalizing v words with
  | zero => rfl
  | succ k ih =>
    rw [absorbLanes, ih]
    rfl
#print axioms absorbLanes_succ

/-! Known-answer checks: the guest's words against the padded block, for each tail length. -/

/-- The test tail of length `n`. -/
def testTail (n : Nat) : List (BitVec 8) := (List.range n).map fun i => BitVec.ofNat 8 (7 * i + 3)

#guard (List.range 136).all fun n => (List.range 17).all fun j =>
  wordAt (padBlockBits (testTail n)) (8 * j) ==
    tailWord (testTail n) j ^^^ (if j = 16 then lastPad else 0)
#guard (List.range 8).all fun p =>
  ((BitVec.ofNat 64 (byteNumber (testTail 8)) >>> 8) ||| 0x0100000000000000#64) >>> (8 * (7 - p)) ==
    BitVec.ofNat 64 (byteNumber ((testTail 8).drop (8 - p)) + 256 ^ p)

end KeccakProof.SpongeZkevm
