import CIL
import Nethermind.Core.Crypto.Keccak.Round

/-! leanVM's Keccak-256 (`Specs/LeanVm/Keccak.lean`) as one absorb of whole 136-byte blocks: the
    message followed by its padding is a whole number of blocks, and absorbing them all from the
    zero state leaves the digest in lanes 0 to 3. This is the shape `AbsorbBlocksScalar` computes,
    so the sponge's padding and squeeze are stated here once, for every message length.

    `absorbLanes` restates the absorb over 64-bit vectors and the little-endian words the CIL
    model reads (`absorbBlocks_toBitVec`): the `AbsorbBlocksScalar-scalar` gate proves the method
    against it, and states its contract with `absorbBlocks`. -/

namespace KeccakProof.Sponge
open LeanVM.Semantics LeanVM.Protocol LeanVM.Protocol.KeccakHash

/-- leanVM's absorb of one block followed by Keccak-f[1600]. -/
def absorbBlock (state : KeccakState) (block : List UInt8) : KeccakState :=
  Id.run (absorbBlockWith (fun s => pure (keccakF1600 s)) state block)

/-- Absorbs `blocks` whole 136-byte blocks of `data` into `state`, permuting after each. -/
def absorbBlocks : Nat → KeccakState → List UInt8 → KeccakState
  | 0, state, _ => state
  | blocks + 1, state, data => absorbBlocks blocks (absorbBlock state (data.take rate)) (data.drop rate)

/-- The message followed by its Keccak padding (`padBlock` of the bytes after its whole blocks). -/
def pad (data : List UInt8) : List UInt8 :=
  data.take (rate * (data.length / rate)) ++ padBlock (data.drop (rate * (data.length / rate)))

/-- The digest in lanes 0 to 3 of a state. -/
def squeeze (state : KeccakState) : Digest256 :=
  #v[Keccak.lane state 0, Keccak.lane state 1, Keccak.lane state 2, Keccak.lane state 3]

/-- The padded last block is one whole block. -/
theorem padBlock_length (rest : List UInt8) (short : rest.length ≤ rate) :
    (padBlock rest).length = rate := by
  simp [padBlock]
  omega

/-- The padded message is a whole number of blocks, one more than its whole blocks. -/
theorem pad_length (data : List UInt8) : (pad data).length = rate * (data.length / rate + 1) := by
  have hr : rate = 136 := rfl
  have rest : (data.drop (rate * (data.length / rate))).length ≤ rate := by
    simp only [List.length_drop, hr]; omega
  simp only [pad, List.length_append, List.length_take, padBlock_length _ rest]
  simp only [hr]; omega

/-- `absorbWith` over `k` whole blocks and a padded last block is one absorb of `k + 1` blocks of
    the whole blocks followed by the padded last block. -/
theorem absorbWith_eq (k : Nat) (state : KeccakState) (data : List UInt8)
    (low : rate * k ≤ data.length) (high : data.length < rate * (k + 1)) :
    Id.run (absorbWith (fun s => pure (keccakF1600 s)) k state data) =
      absorbBlocks (k + 1) state (data.take (rate * k) ++ padBlock (data.drop (rate * k))) := by
  have hr : rate = 136 := rfl
  induction k generalizing state data with
  | zero =>
    have short : data.length ≤ rate := by rw [hr] at *; omega
    simp only [absorbWith, absorbBlocks, Nat.mul_zero, List.take_zero, List.drop_zero,
      List.nil_append, List.take_of_length_le (Nat.le_of_eq (padBlock_length data short))]
    rfl
  | succ k ih =>
    have fits : rate ≤ (data.take (rate * (k + 1))).length := by
      rw [List.length_take, hr] at *; omega
    have takeFirst : (data.take (rate * (k + 1)) ++ padBlock (data.drop (rate * (k + 1)))).take rate =
        data.take rate := by
      rw [List.take_append_of_le_length fits, List.take_take, Nat.min_eq_left (by rw [hr]; omega)]
    have dropFirst : (data.take (rate * (k + 1)) ++ padBlock (data.drop (rate * (k + 1)))).drop rate =
        (data.drop rate).take (rate * k) ++ padBlock ((data.drop rate).drop (rate * k)) := by
      have shorter : rate * (k + 1) - rate = rate * k := by rw [hr]; omega
      have further : rate * (k + 1) = rate + rate * k := by rw [hr]; omega
      rw [List.drop_append_of_le_length fits, List.drop_take, shorter, List.drop_drop, further]
    simp only [absorbWith]
    rw [absorbBlocks, takeFirst, dropFirst]
    exact ih _ _ (by rw [List.length_drop, hr] at *; omega) (by rw [List.length_drop, hr] at *; omega)

/-- Keccak-256 of any message is the squeeze of absorbing its padded blocks from the zero state. -/
theorem keccak256_eq_absorbBlocks (data : List UInt8) :
    keccak256 data = squeeze (absorbBlocks (data.length / rate + 1) (Vector.replicate 25 0) (pad data)) := by
  have hr : rate = 136 := rfl
  have low : rate * (data.length / rate) ≤ data.length := Nat.mul_div_le _ _
  have high : data.length < rate * (data.length / rate + 1) := by rw [hr]; omega
  simp only [pad]
  rw [← absorbWith_eq _ _ _ low high]
  rfl
#print axioms keccak256_eq_absorbBlocks

/-! ### Lanes and words -/

/-- ORing a byte above the bits already set adds it. -/
theorem or_shift_add (acc : Nat) (b k : Nat) (small : acc < 2 ^ (8 * k)) :
    acc ||| (b <<< (8 * k)) = acc + b * 2 ^ (8 * k) := by
  rw [Nat.or_comm, ← Nat.shiftLeft_add_eq_or_of_lt small, Nat.shiftLeft_eq]
  omega

/-- One step of `littleEndianLane`: byte `k` lands at bits `8k` to `8k + 7`. -/
theorem lane_step (acc : UInt64) (b : UInt8) (k : Nat) (lt : k < 8) (small : acc.toNat < 2 ^ (8 * k)) :
    (acc ||| (b.toUInt64 <<< (8 * k).toUInt64)).toNat = acc.toNat + b.toNat * 2 ^ (8 * k) := by
  have bsmall : b.toNat < 256 := b.toNat_lt
  have shifted : (b.toUInt64 <<< (8 * k).toUInt64).toNat = b.toNat * 2 ^ (8 * k) := by
    rw [UInt64.toNat_shiftLeft]
    have : (8 * k).toUInt64.toNat % 64 = 8 * k := by
      simp [Nat.toUInt64, UInt64.toNat_ofNat]; omega
    rw [this, UInt8.toNat_toUInt64, Nat.shiftLeft_eq]
    apply Nat.mod_eq_of_lt
    have : 2 ^ (8 * k) * 256 ≤ 2 ^ 64 := by
      rw [show (256 : Nat) = 2 ^ 8 from rfl, ← Nat.pow_add]; exact Nat.pow_le_pow_right (by decide) (by omega)
    calc b.toNat * 2 ^ (8 * k) < 256 * 2 ^ (8 * k) := Nat.mul_lt_mul_of_pos_right bsmall (Nat.two_pow_pos _)
      _ ≤ 2 ^ 64 := by rw [Nat.mul_comm]; exact this
  rw [UInt64.toNat_or, shifted, ← Nat.shiftLeft_eq, or_shift_add _ _ _ small, Nat.shiftLeft_eq]


/-- Lane `i` is lane 0 of the bytes from `8 * i`. -/
theorem littleEndianLane_drop (bytes : List UInt8) (i : Nat) :
    littleEndianLane bytes i = littleEndianLane (bytes.drop (8 * i)) 0 := by
  simp only [littleEndianLane, Nat.mul_zero, Nat.zero_add, List.getD_eq_getElem?_getD, List.getElem?_drop]

/-- leanVM's little-endian lane of 8 bytes is the `byteNumber` the CIL model reads. -/
theorem littleEndianLane_toBitVec (bytes : List UInt8) (i : Nat) (long : 8 * i + 8 ≤ bytes.length) :
    (littleEndianLane bytes i).toBitVec =
      BitVec.ofNat 64 (CIL.Safety.byteNumber (((bytes.map UInt8.toBitVec).drop (8 * i)).take 8)) := by
  rw [littleEndianLane_drop, ← List.map_drop]
  have rest : 8 ≤ (bytes.drop (8 * i)).length := by simp; omega
  generalize bytes.drop (8 * i) = tail at rest ⊢
  match tail, rest with
  | b0 :: b1 :: b2 :: b3 :: b4 :: b5 :: b6 :: b7 :: tail, _ =>
    have lane : littleEndianLane (b0 :: b1 :: b2 :: b3 :: b4 :: b5 :: b6 :: b7 :: tail) 0 = (((((((((0 : UInt64) ||| (b0.toUInt64 <<< (8 * 0).toUInt64)) ||| (b1.toUInt64 <<< (8 * 1).toUInt64)) ||| (b2.toUInt64 <<< (8 * 2).toUInt64)) ||| (b3.toUInt64 <<< (8 * 3).toUInt64)) ||| (b4.toUInt64 <<< (8 * 4).toUInt64)) ||| (b5.toUInt64 <<< (8 * 5).toUInt64)) ||| (b6.toUInt64 <<< (8 * 6).toUInt64)) ||| (b7.toUInt64 <<< (8 * 7).toUInt64)) := rfl
    rw [lane]
    apply BitVec.eq_of_toNat_eq
    have l0 := b0.toNat_lt
    have l1 := b1.toNat_lt
    have l2 := b2.toNat_lt
    have l3 := b3.toNat_lt
    have l4 := b4.toNat_lt
    have l5 := b5.toNat_lt
    have l6 := b6.toNat_lt
    have l7 := b7.toNat_lt
    have t0 := lane_step (0 : UInt64) b0 0 (by decide) (by simp)
    have t1 := lane_step ((0 : UInt64) ||| (b0.toUInt64 <<< (8 * 0).toUInt64)) b1 1 (by decide) (by rw [t0]; simp only [Nat.reducePow, Nat.reduceMul, UInt64.toNat_zero] at *; omega)
    have t2 := lane_step (((0 : UInt64) ||| (b0.toUInt64 <<< (8 * 0).toUInt64)) ||| (b1.toUInt64 <<< (8 * 1).toUInt64)) b2 2 (by decide) (by rw [t1]; simp only [Nat.reducePow, Nat.reduceMul, UInt64.toNat_zero] at *; omega)
    have t3 := lane_step ((((0 : UInt64) ||| (b0.toUInt64 <<< (8 * 0).toUInt64)) ||| (b1.toUInt64 <<< (8 * 1).toUInt64)) ||| (b2.toUInt64 <<< (8 * 2).toUInt64)) b3 3 (by decide) (by rw [t2]; simp only [Nat.reducePow, Nat.reduceMul, UInt64.toNat_zero] at *; omega)
    have t4 := lane_step (((((0 : UInt64) ||| (b0.toUInt64 <<< (8 * 0).toUInt64)) ||| (b1.toUInt64 <<< (8 * 1).toUInt64)) ||| (b2.toUInt64 <<< (8 * 2).toUInt64)) ||| (b3.toUInt64 <<< (8 * 3).toUInt64)) b4 4 (by decide) (by rw [t3]; simp only [Nat.reducePow, Nat.reduceMul, UInt64.toNat_zero] at *; omega)
    have t5 := lane_step ((((((0 : UInt64) ||| (b0.toUInt64 <<< (8 * 0).toUInt64)) ||| (b1.toUInt64 <<< (8 * 1).toUInt64)) ||| (b2.toUInt64 <<< (8 * 2).toUInt64)) ||| (b3.toUInt64 <<< (8 * 3).toUInt64)) ||| (b4.toUInt64 <<< (8 * 4).toUInt64)) b5 5 (by decide) (by rw [t4]; simp only [Nat.reducePow, Nat.reduceMul, UInt64.toNat_zero] at *; omega)
    have t6 := lane_step (((((((0 : UInt64) ||| (b0.toUInt64 <<< (8 * 0).toUInt64)) ||| (b1.toUInt64 <<< (8 * 1).toUInt64)) ||| (b2.toUInt64 <<< (8 * 2).toUInt64)) ||| (b3.toUInt64 <<< (8 * 3).toUInt64)) ||| (b4.toUInt64 <<< (8 * 4).toUInt64)) ||| (b5.toUInt64 <<< (8 * 5).toUInt64)) b6 6 (by decide) (by rw [t5]; simp only [Nat.reducePow, Nat.reduceMul, UInt64.toNat_zero] at *; omega)
    have t7 := lane_step ((((((((0 : UInt64) ||| (b0.toUInt64 <<< (8 * 0).toUInt64)) ||| (b1.toUInt64 <<< (8 * 1).toUInt64)) ||| (b2.toUInt64 <<< (8 * 2).toUInt64)) ||| (b3.toUInt64 <<< (8 * 3).toUInt64)) ||| (b4.toUInt64 <<< (8 * 4).toUInt64)) ||| (b5.toUInt64 <<< (8 * 5).toUInt64)) ||| (b6.toUInt64 <<< (8 * 6).toUInt64)) b7 7 (by decide) (by rw [t6]; simp only [Nat.reducePow, Nat.reduceMul, UInt64.toNat_zero] at *; omega)
    rw [UInt64.toNat_toBitVec, t7, t6, t5, t4, t3, t2, t1, t0]
    simp only [List.map_cons, List.take_succ_cons, List.take_zero, CIL.Safety.byteNumber, List.foldr,
      BitVec.toNat_ofNat]
    have : b0.toNat * 2 ^ (8 * 0) + b1.toNat * 2 ^ (8 * 1) + b2.toNat * 2 ^ (8 * 2) + b3.toNat * 2 ^ (8 * 3) + b4.toNat * 2 ^ (8 * 4) + b5.toNat * 2 ^ (8 * 5) + b6.toNat * 2 ^ (8 * 6) + b7.toNat * 2 ^ (8 * 7) < 2 ^ 64 := by
      simp only [Nat.reducePow, Nat.reduceMul] at *; omega
    simp only [UInt8.toNat_toBitVec, Nat.reducePow, Nat.reduceMul, UInt64.toNat_zero] at *
    rw [Nat.mod_eq_of_lt (by omega)]
    omega

/-- Lanes `0` to `16` XORed with a block's little-endian words `w 0` to `w 16`. -/
def xorBlock (v : KeccakProof.Round.Lanes) (w : Nat → BitVec 64) : KeccakProof.Round.Lanes :=
  Vector.ofFn fun i => if i.val < 17 then v[i] ^^^ w i.val else v[i]

/-- Absorbs `blocks` blocks of words `words i j` (block `i`, lane `j`): each block's XOR followed by
    all 24 rounds of Keccak-f[1600]. -/
def absorbLanes : Nat → KeccakProof.Round.Lanes → (Nat → Nat → BitVec 64) → KeccakProof.Round.Lanes
  | 0, v, _ => v
  | blocks + 1, v, words => absorbLanes blocks (KeccakProof.Round.rounds 24 (xorBlock v (words 0)))
      fun i => words (i + 1)

/-- Lane `j` of block `i` of `bytes`: the little-endian word at byte `136 * i + 8 * j`. -/
def wordsOf (bytes : List (BitVec 8)) (i j : Nat) : BitVec 64 :=
  BitVec.ofNat 64 (CIL.Safety.byteNumber ((bytes.drop (136 * i + 8 * j)).take 8))

/-- One leanVM block absorb, over 64-bit vectors: `xorBlock` with the block's words, then 24 rounds. -/
theorem absorbBlock_toBitVec (state : KeccakState) (block : List UInt8) (long : rate ≤ block.length) :
    (absorbBlock state block).map UInt64.toBitVec =
      KeccakProof.Round.rounds 24 (xorBlock (state.map UInt64.toBitVec) (wordsOf (block.map UInt8.toBitVec) 0)) := by
  rw [absorbBlock, absorbBlockWith, Id.run]
  change Vector.map UInt64.toBitVec (keccakF1600 _) = _
  rw [KeccakProof.Round.keccakF1600_toBitVec]
  apply congrArg (KeccakProof.Round.rounds 24)
  apply Vector.ext
  intro i bound
  simp only [Vector.getElem_map, Vector.getElem_ofFn, xorBlock, wordsOf, Nat.mul_zero, Nat.zero_add]
  have lane : Keccak.lane state i = state[i] := by
    simp [Keccak.lane, Array.getD, bound]
  by_cases low : i < 17
  · simp only [low, ↓reduceIte, UInt64.toBitVec_xor, lane]
    rw [littleEndianLane_toBitVec block i (by simp only [rate] at long; omega)]
    simp [Fin.getElem_fin]
  · simp [low, lane, Fin.getElem_fin]

/-- `xorBlock` reads only words 0 to 16. -/
theorem xorBlock_congr {v : KeccakProof.Round.Lanes} {w w' : Nat → BitVec 64}
    (same : ∀ j, j < 17 → w j = w' j) : xorBlock v w = xorBlock v w' := by
  apply Vector.ext
  intro i bound
  simp only [xorBlock, Vector.getElem_ofFn]
  by_cases low : i < 17
  · simp only [low, ↓reduceIte, same i low]
  · simp only [low, ↓reduceIte]

/-- leanVM's absorb of `n` whole blocks is `absorbLanes` over the data's little-endian words. -/
theorem absorbBlocks_toBitVec (n : Nat) (state : KeccakState) (data : List UInt8)
    (length : data.length = rate * n) :
    (absorbBlocks n state data).map UInt64.toBitVec =
      absorbLanes n (state.map UInt64.toBitVec) (wordsOf (data.map UInt8.toBitVec)) := by
  induction n generalizing state data with
  | zero => simp only [absorbBlocks, absorbLanes]
  | succ n ih =>
    have hr : rate = 136 := rfl
    have first : xorBlock (state.map UInt64.toBitVec) (wordsOf ((data.take rate).map UInt8.toBitVec) 0) =
        xorBlock (state.map UInt64.toBitVec) (wordsOf (data.map UInt8.toBitVec) 0) := by
      apply xorBlock_congr
      intro j lane
      simp only [wordsOf, Nat.mul_zero, Nat.zero_add, List.map_take, List.drop_take, List.take_take, hr]
      rw [Nat.min_eq_left (by omega)]
    have rest : wordsOf ((data.drop rate).map UInt8.toBitVec) = fun i => wordsOf (data.map UInt8.toBitVec) (i + 1) := by
      funext i j
      simp only [wordsOf, List.map_drop, List.drop_drop, hr]
      rw [show 136 + (136 * i + 8 * j) = 136 * (i + 1) + 8 * j by omega]
    rw [absorbBlocks, absorbLanes, ih _ _ (by rw [List.length_drop, length, hr]; omega),
      absorbBlock_toBitVec _ _ (by rw [List.length_take, length, hr]; omega), first, rest]

/-- Keccak-256 of any message, over 64-bit vectors: digest lane `i` is lane `i` of `absorbLanes` over
    the padded message's words, from the zero state. -/
theorem keccak256_toBitVec (data : List UInt8) (i : Nat) (digest : i < 4) :
    ((keccak256 data)[i]'digest).toBitVec = (absorbLanes (data.length / rate + 1) (Vector.replicate 25 0)
      (wordsOf ((pad data).map UInt8.toBitVec)))[i]'(by omega) := by
  have lanes := absorbBlocks_toBitVec (data.length / rate + 1) (Vector.replicate 25 0) (pad data) (pad_length data)
  have zero : (Vector.replicate 25 (0 : UInt64)).map UInt64.toBitVec = Vector.replicate 25 0 := by
    apply Vector.ext; intro j bound; simp
  rw [zero] at lanes
  rw [keccak256_eq_absorbBlocks, ← lanes]
  generalize absorbBlocks (data.length / rate + 1) (Vector.replicate 25 0) (pad data) = state
  match i, digest with
  | 0, _ | 1, _ | 2, _ | 3, _ => simp [squeeze, Keccak.lane, Array.getD]
#print axioms keccak256_toBitVec

/-! Known-answer checks of the vendored spec, evaluated (not kernel-reduced) by `#guard`. The
    digests are the ones `KeccakHash.ComputeHashBytes` and pycryptodome's `keccak.new(digest_bits=256)`
    both return for the message `i ↦ (7 * i + 3) mod 256` of each length: empty, one byte, one byte
    short of a block, exactly one block, one byte over, exactly two blocks and a third partial block. -/

/-- The test message of length `n`. -/
def message (n : Nat) : List UInt8 := (List.range n).map fun i => (7 * i + 3).toUInt8

def hex (bytes : List UInt8) : String :=
  String.join (bytes.map fun b =>
    let digit := fun (d : UInt8) => if d < 10 then Char.ofNat (48 + d.toNat) else Char.ofNat (87 + d.toNat)
    String.ofList [digit (b / 16), digit (b % 16)])

#guard hex (digestBytes (keccak256 (message 0))) ==
  "c5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470"
#guard hex (digestBytes (keccak256 (message 1))) ==
  "69c322e3248a5dfc29d73c5b0553b0185a35cd5bb6386747517ef7e53b15e287"
#guard hex (digestBytes (keccak256 (message 135))) ==
  "00ef96af9cf4b24c7f269d922294444a197d0a33638c2e56634c57e892103a8f"
#guard hex (digestBytes (keccak256 (message 136))) ==
  "742061bcad767ed4c4f5883b1dcb1aad11afdcc140dc469d953759b127b9f9ed"
#guard hex (digestBytes (keccak256 (message 137))) ==
  "e3371f61e770abf254c34239c3b0099ad90594507415bc81dd0a10b9692bbf2a"
#guard hex (digestBytes (keccak256 (message 272))) ==
  "ac141fd7b0a0ffcd2e967254d508da3ec616596493c36fa304425647d90e6de5"
#guard hex (digestBytes (keccak256 (message 300))) ==
  "fa75f2293be9f9a14dcdeeff53f7b91ff6a2b1331b13886e69077ab1cf8252a9"

-- The padding collapses to the single byte 0x81 when one byte of the block remains.
#guard (padBlock (message 135)).getLast? == some 0x81
#guard (pad (message 135)).length == 136 ∧ (pad (message 136)).length == 272

end KeccakProof.Sponge
