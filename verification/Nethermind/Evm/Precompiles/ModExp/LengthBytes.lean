import CIL.Safety.BufferContents

/-!
# `HighLengthBytes`, as words

The word `ModExpPrecompile.HighLengthBytes` returns for the bytes above the low 32 bits of a
32-byte length, and the fact that it is zero exactly when those bytes are.
-/

namespace ModExpProof

open CIL.Safety

/-- The bytes of an EIP-198 32-byte length above its low 32 bits, which `HighLengthBytes` reads
    (`LengthSize - sizeof(uint)` in the C#). A macro rather than a definition, so the terms the
    gate tactics see keep the literal. -/
macro "highLengthBytesCount" : term => `(28)

theorem highLengthBytesCount_eq : (highLengthBytesCount : Nat) = 32 - 4 := rfl

/-- `HighLengthBytes`: the `highLengthBytesCount` bytes from `start` read as three little-endian
    `ulong`s and one `uint`, ORed together. -/
def highLengthBytes (bytes : List (BitVec 8)) (start : Nat) : BitVec 64 :=
  let high := (bytes.drop start).take highLengthBytesCount
  BitVec.ofNat 64 (byteNumber (high.take 8)) ||| BitVec.ofNat 64 (byteNumber ((high.drop 8).take 8)) |||
    BitVec.ofNat 64 (byteNumber ((high.drop 16).take 8)) |||
    (BitVec.ofNat 32 (byteNumber ((high.drop 24).take 4))).setWidth 64

theorem byteNumber_eq_zero {bytes : List (BitVec 8)} : byteNumber bytes = 0 ↔ ∀ b ∈ bytes, b = 0 := by
  induction bytes with
  | nil => simp [byteNumber]
  | cons b bytes ih =>
    rw [byteNumber_cons, List.forall_mem_cons, ← ih, BitVec.toNat_eq, BitVec.ofNat_eq_ofNat,
      BitVec.toNat_ofNat, Nat.zero_mod]
    omega

/-- A word read from at most `k` bytes is zero exactly when those bytes are. -/
theorem ofNat_byteNumber_take_eq_zero (k w : Nat) (fits : 256 ^ k ≤ 2 ^ w) (bytes : List (BitVec 8)) :
    BitVec.ofNat w (byteNumber (bytes.take k)) = 0#w ↔ ∀ b ∈ bytes.take k, b = 0 := by
  have bound := Nat.lt_of_lt_of_le (byteNumber_lt (bytes.take k))
    (Nat.le_trans (Nat.pow_le_pow_right (by decide) (List.length_take_le _ _)) fits)
  rw [← byteNumber_eq_zero, BitVec.toNat_eq, BitVec.toNat_ofNat, BitVec.toNat_ofNat, Nat.zero_mod,
    Nat.mod_eq_of_lt bound]

theorem highLengthBytes_eq_zero {bytes : List (BitVec 8)} {start : Nat}
    (inRange : start + highLengthBytesCount ≤ bytes.length) :
    highLengthBytes bytes start = 0 ↔ ∀ i < highLengthBytesCount, bytes[start + i]? = some 0 := by
  have widen (x : BitVec 32) : x.setWidth 64 = 0#64 ↔ x = 0#32 := by
    simp only [BitVec.toNat_eq, BitVec.toNat_setWidth, BitVec.toNat_ofNat, Nat.zero_mod,
      Nat.mod_eq_of_lt (Nat.lt_trans x.isLt (by decide : 2 ^ 32 < 2 ^ 64))]
  generalize highDef : (bytes.drop start).take highLengthBytesCount = high
  have length : high.length = highLengthBytesCount := by rw [← highDef]; simp; omega
  have split : high = high.take 8 ++ (high.drop 8).take 8 ++ (high.drop 16).take 8 ++
      (high.drop 24).take 4 := by
    rw [List.take_of_length_le (l := high.drop 24) (by simp [length]), List.append_assoc,
      List.append_assoc, show 24 = 16 + 8 from rfl, ← List.drop_drop, List.take_append_drop,
      show 16 = 8 + 8 from rfl, ← List.drop_drop, List.take_append_drop, List.take_append_drop]
  have zeros : highLengthBytes bytes start = 0 ↔ ∀ b ∈ high, b = 0 := by
    rw [split]
    simp only [highLengthBytes, highDef, BitVec.ofNat_eq_ofNat, BitVec.or_eq_zero_iff, widen,
      ofNat_byteNumber_take_eq_zero 8 64 (by decide), ofNat_byteNumber_take_eq_zero 4 32 (by decide),
      List.mem_append, or_imp, forall_and, and_assoc]
  have spelled (i : Nat) (bound : i < highLengthBytesCount) : high[i]? = bytes[start + i]? := by
    rw [← highDef, List.getElem?_take, ite_eq_left bound, List.getElem?_drop]
  rw [zeros]
  constructor
  · intro allZero i bound
    obtain ⟨b, found⟩ : ∃ b, high[i]? = some b := ⟨high[i], List.getElem?_eq_getElem (by omega)⟩
    rw [← spelled i bound, found, allZero b (List.mem_iff_getElem?.mpr ⟨i, found⟩)]
  · intro allZero b mem
    obtain ⟨i, found⟩ := List.mem_iff_getElem?.mp mem
    have bound : i < highLengthBytesCount := length ▸ (List.getElem?_eq_some_iff.mp found).1
    rw [spelled i bound, allZero i bound] at found
    exact (Option.some.inj found).symm

#print axioms highLengthBytes_eq_zero

-- The hypothesis `start + highLengthBytesCount ≤ bytes.length` holds for the three length headers
-- of any input of at least 96 bytes (`start` 0, 32, 64), and the word reads the expected bytes.
#guard highLengthBytes (List.replicate 96 0) 64 == 0
#guard highLengthBytes ((List.replicate 64 0) ++ [1] ++ List.replicate 31 0) 64 == 1
#guard highLengthBytes ((List.replicate 91 0) ++ [1] ++ List.replicate 4 0) 64 == 1 <<< 24
#guard highLengthBytes ((List.replicate 92 0) ++ [1] ++ List.replicate 3 0) 64 == 0

end ModExpProof
