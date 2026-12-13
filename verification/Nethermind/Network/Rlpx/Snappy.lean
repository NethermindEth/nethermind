-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Networking.Snappy.Block
import EthLib.Networking.Proofs.Snappy.Block
import Nethermind.Network.Rlpx.Frame

/-!
# The Snappy block check before decompression, transcribed

`SnappyBlockValidator.IsValid(ReadOnlySpan<byte> input, int expectedLength)`
(`Nethermind.Network/Rlpx/SnappyBlockValidator.cs`) written in Lean over the bytes of the span,
with its helpers `TryReadUncompressedLength`, `TryReadLiteral` and `TryApplyCopy`.
`isValid_iff` proves that it accepts exactly the blocks that EthLib's
`Snappy.decompressToArray` decompresses to `expectedLength` bytes, when that length is at most
`maxSnappyLength`.

`SnappyDecoder.TryGetUncompressedLength` calls it on every compressed packet before Snappier
decompresses it, with the length that Snappier reads from the preamble. So a packet that reaches
decompression is a valid block, and its output is the length it declares, at most 16 MiB
(`accepted_bounded`), whatever Snappier itself checks.

The C# reads the span at an index; the transcription reads the bytes after that index, as a list.
-/

namespace RlpxProof
open EthLib.Networking.Snappy
open EthLib.Networking.Encoding.Varint (continuation groupSize payloadBits valueOf)

/-- `MaxSnappyLength` is 16 MiB, within the 2^32 - 1 bytes that EthLib lets a block declare. -/
theorem maxSnappyLength_le : maxSnappyLength = 2 ^ 24 ∧ maxSnappyLength ≤ maxUncompressedLength := by
  decide

/-- A little-endian integer: `BinaryPrimitives.ReadUInt16LittleEndian` and
    `ReadUInt32LittleEndian` on 2 and 4 bytes, the byte itself on 1, and the 3-byte read of
    `TryReadLiteral`, in the form EthLib reads them. -/
abbrev readLE (bytes : List UInt8) : Nat := EthLib.Base.ByteOrder.ofLE bytes.toArray.toVector

/-- `TryReadUncompressedLength`, from the byte at shift `shift`: seven bits from each of at most
    `fuel` bytes, little-endian, until a byte below `0x80`. At the shift of 28, the fifth byte,
    a byte with any of its upper four bits set fails (`current & 0xf0`). The `|=` of the C# is a
    sum here, since each group lands on bits that are still clear. -/
def readLength (acc shift : Nat) : Nat → List UInt8 → Option (Nat × List UInt8)
  | 0, _ => none
  | _ + 1, [] => none
  | fuel + 1, b :: rest =>
      if shift = 28 ∧ b.toNat / 16 ≠ 0 then none
      else
        let acc := acc + b.toNat % 128 * 2 ^ shift
        if b.toNat < 128 then some (acc, rest) else readLength acc (shift + 7) fuel rest

/-- `TryReadLiteral` after the tag byte `tag` of a literal, with `remaining` bytes of output left
    to write: the literal's length and the input after it. A length code from 60 to 63 reads
    `code - 59` more bytes of `length - 1`. -/
def readLiteral (tag : UInt8) (remaining : Nat) (rest : List UInt8) : Option (Nat × List UInt8) :=
  let code := tag.toNat / 4
  if code < 60 then
    let length := code + 1
    if remaining < length ∨ rest.length < length then none else some (length, rest.drop length)
  else
    let lengthBytes := code - 59
    if rest.length < lengthBytes then none
    else
      let lengthMinusOne := readLE (rest.take lengthBytes)
      let rest := rest.drop lengthBytes
      if remaining ≤ lengthMinusOne then none
      else
        let length := lengthMinusOne + 1
        if remaining < length ∨ rest.length < length then none else some (length, rest.drop length)

/-- `TryApplyCopy(length, offset, expectedLength, ref written)`: the output written after the copy,
    or nothing when the offset is zero or reaches before the start, or the copy would pass
    `expectedLength`. -/
def applyCopy (length offset expected written : Nat) : Option Nat :=
  if offset = 0 ∨ written < offset ∨ expected - written < length then none else some (written + length)

/-- The loop of `IsValid` over the elements after the preamble, with `written` bytes of output so
    far: the output length at the end of the input. `fuel` bounds the elements, each of which
    takes at least its tag byte. -/
def elements (expected : Nat) : List UInt8 → Nat → Nat → Option Nat
  | [], written, _ => some written
  | _ :: _, _, 0 => none
  | tag :: rest, written, fuel + 1 =>
      let t := tag.toNat % 4
      let upper := tag.toNat / 4
      if t == 0 then
        match readLiteral tag (expected - written) rest with
        | none => none
        | some (length, rest) => elements expected rest (written + length) fuel
      else
        -- The offset of a copy takes 1, 2 or 4 bytes after the tag.
        let width := if t == 1 then 1 else if t == 2 then 2 else 4
        -- `4 + ((tag >> 2) & 0x07)` for a 1-byte offset, else `1 + (tag >> 2)`.
        let length := if t == 1 then 4 + upper % 8 else upper + 1
        if rest.length < width then none
        else
          -- `((tag & 0xe0) << 3) | input[position]` for a 1-byte offset.
          let offset :=
            if t == 1 then upper / 8 * 256 + readLE (rest.take 1) else readLE (rest.take width)
          match applyCopy length offset expected written with
          | none => none
          | some written => elements expected (rest.drop width) written fuel

/-- `SnappyBlockValidator.IsValid(input, expectedLength)` for an `expectedLength` that is not
    negative: a negative one is above `MaxSnappyLength` as a `uint`, and fails. -/
def isValid (input : List UInt8) (expected : Nat) : Bool :=
  if maxSnappyLength < expected then false
  else
    match readLength 0 0 preambleMaxLength input with
    | none => false
    | some (declared, rest) =>
        declared == expected && elements expected rest 0 rest.length == some expected

/-! ## The preamble -/

/-- Closes a case of `readLength_eq` once both readers have run: the lengths agree, and a
    length of at most four bytes is in range. -/
macro "preamble_close" : tactic => `(tactic| first
  | rfl
  | omega
  | (split <;> first
      | (exfalso; omega)
      | rfl
      | (simp only [Option.some.injEq, Prod.mk.injEq, and_true]; omega)
      | (simp_all; done)))

/-- The preamble is EthLib's, bytes and length alike. -/
theorem readLength_eq (bs : List UInt8) :
    readLength 0 0 preambleMaxLength bs = (readPreamble bs).toOption := by
  have byte : ∀ b : UInt8, b.toNat < 256 := fun b => Nat.lt_of_lt_of_le b.toNat_lt (by decide)
  match bs with
  | [] => simp (disch := omega) [if_pos, if_neg, readLength, readPreamble, preambleMaxLength, Except.toOption]
  | b0 :: rest0 =>
    have h0 := byte b0
    by_cases c0 : b0.toNat < 128
    · simp (disch := omega) [if_pos, if_neg, readLength, readPreamble, preambleMaxLength, List.findIdx_cons, valueOf, continuation,
        groupSize, payloadBits, maxUncompressedLength, Except.toOption, c0] <;> preamble_close
    · match rest0 with
      | [] =>
        simp (disch := omega) [if_pos, if_neg, readLength, readPreamble, preambleMaxLength, List.findIdx_cons, continuation,
          groupSize, payloadBits, Except.toOption, c0]
      | b1 :: rest1 =>
        have h1 := byte b1
        by_cases c1 : b1.toNat < 128
        · simp (disch := omega) [if_pos, if_neg, readLength, readPreamble, preambleMaxLength, List.findIdx_cons, valueOf,
            continuation, groupSize, payloadBits, maxUncompressedLength, Except.toOption, c0, c1] <;> preamble_close
        · match rest1 with
          | [] =>
            simp (disch := omega) [if_pos, if_neg, readLength, readPreamble, preambleMaxLength, List.findIdx_cons, continuation,
              groupSize, payloadBits, Except.toOption, c0, c1]
          | b2 :: rest2 =>
            have h2 := byte b2
            by_cases c2 : b2.toNat < 128
            · simp (disch := omega) [if_pos, if_neg, readLength, readPreamble, preambleMaxLength, List.findIdx_cons, valueOf,
                continuation, groupSize, payloadBits, maxUncompressedLength, Except.toOption, c0,
                c1, c2] <;> preamble_close
            · match rest2 with
              | [] =>
                simp (disch := omega) [if_pos, if_neg, readLength, readPreamble, preambleMaxLength, List.findIdx_cons,
                  continuation, groupSize, payloadBits, Except.toOption, c0, c1, c2]
              | b3 :: rest3 =>
                have h3 := byte b3
                by_cases c3 : b3.toNat < 128
                · simp (disch := omega) [if_pos, if_neg, readLength, readPreamble, preambleMaxLength, List.findIdx_cons, valueOf,
                    continuation, groupSize, payloadBits, maxUncompressedLength,
                    Except.toOption, c0, c1, c2, c3] <;> preamble_close
                · match rest3 with
                  | [] =>
                    simp (disch := omega) [if_pos, if_neg, readLength, readPreamble, preambleMaxLength, List.findIdx_cons,
                      continuation, groupSize, payloadBits, Except.toOption, c0, c1, c2, c3]
                  | b4 :: rest4 =>
                    have h4 := byte b4
                    by_cases c4 : b4.toNat < 128
                    · -- The fifth byte ends the preamble; its upper four bits decide the range.
                      by_cases high : b4.toNat / 16 = 0
                      · simp (disch := omega) [if_pos, if_neg, readLength, readPreamble, preambleMaxLength, List.findIdx_cons,
                          valueOf, continuation, groupSize, payloadBits, maxUncompressedLength,
                          Except.toOption, c0, c1, c2, c3, c4, high] <;> preamble_close
                      · simp (disch := omega) [if_pos, if_neg, readLength, readPreamble, preambleMaxLength, List.findIdx_cons,
                          valueOf, continuation, groupSize, payloadBits, maxUncompressedLength,
                          Except.toOption, c0, c1, c2, c3, c4, high] <;> preamble_close
                    · -- No last byte among five: the fifth has its top bit, which `0xf0` catches.
                      have high : b4.toNat / 16 ≠ 0 := by omega
                      by_cases more : 0 < rest4.length <;>
                        simp [readLength, readPreamble, preambleMaxLength, List.findIdx_cons,
                          continuation, groupSize, payloadBits, Except.toOption, c0, c1, c2, c3,
                          c4, high, more]

/-! ## The elements -/

/-- A copy that reaches no further back than the output succeeds and lengthens it by its length. -/
theorem copyBytes_ok {offset : Nat} (positive : 0 < offset) :
    ∀ (length : Nat) (out : ByteArray), offset ≤ out.size →
      ∃ out', copyBytes out offset length = .ok out' ∧ out'.size = out.size + length := by
  intro length
  induction length with
  | zero => intro out _; exact ⟨out, rfl, rfl⟩
  | succ length ih =>
    intro out reach
    have within : max offset 1 ≤ out.size := by omega
    obtain ⟨out', copied, size⟩ :=
      ih (out.push (out[out.size - max offset 1]'(by omega)))
        (by simp only [ByteArray.size_push]; omega)
    refine ⟨out', ?_, ?_⟩
    · rw [copyBytes, dif_pos within]; exact copied
    · simp only [ByteArray.size_push] at size; omega

/-- A copy of at least one byte that reaches before the output fails. -/
theorem copyBytes_short {out : ByteArray} {offset length : Nat} (positive : 0 < length)
    (reach : out.size < offset) :
    copyBytes out offset length = .error (.copyOffsetTooLarge offset out.size) := by
  obtain ⟨k, rfl⟩ : ∃ k, length = k + 1 := ⟨length - 1, by omega⟩
  exact EthLib.Networking.Proofs.Snappy.Block.copyBytes_tooLarge reach

/-- The output of a copy, when it succeeds. -/
def copyOut (out : ByteArray) (offset length : Nat) : ByteArray :=
  match copyBytes out offset length with
  | .ok out => out
  | .error _ => out

theorem copyBytes_eq_ok {out : ByteArray} {offset length : Nat} (positive : 0 < offset)
    (reach : offset ≤ out.size) : copyBytes out offset length = .ok (copyOut out offset length) := by
  obtain ⟨out', copied, _⟩ := copyBytes_ok positive length out reach
  unfold copyOut
  rw [copied]

theorem copyOut_size {out : ByteArray} {offset length : Nat} (positive : 0 < offset)
    (reach : offset ≤ out.size) : (copyOut out offset length).size = out.size + length := by
  obtain ⟨out', copied, size⟩ := copyBytes_ok positive length out reach
  unfold copyOut
  rw [copied]
  exact size

/-- `ofLE` of a list, outside the vector's length index, so that `simp` can rewrite the list. -/
def ofLEList (bytes : List UInt8) : Nat := EthLib.Base.ByteOrder.ofLE bytes.toArray.toVector

theorem ofLE_toVector (bytes : List UInt8) :
    EthLib.Base.ByteOrder.ofLE bytes.toArray.toVector = ofLEList bytes := rfl

/-- The unfolding lemmas and the simprocs that evaluate the tag tests. -/
macro "elements_simp" : tactic => `(tactic|
  simp only [elements, decompressElements, readLiteral, applyCopy, readLE, Nat.reduceBEq,
    beq_self_eq_true, Bool.false_eq_true, ↓reduceIte])

set_option hygiene false in
/-- Closes one case of `elements_eq` once its tests are decided: each `if` of both loops is
    decided by `omega` from the case, and a step that goes on in both meets the induction. -/
macro "elements_leaf_core" : tactic => `(tactic| (
  try simp only [List.length_drop, List.length_take, List.drop_drop, List.drop_one] at *
  try simp (disch := omega) only [t, Nat.reduceBEq, beq_self_eq_true, if_pos, if_neg, beq_iff_eq,
    copyBytes_eq_ok, copyBytes_short, Bool.false_eq_true, ↓reduceIte]
  first
    | rfl
    | (apply ih
       all_goals first
         | omega
         | (simp (disch := omega) only [copyOut_size, ByteArray.size_append, List.size_toByteArray,
             List.length_take, List.length_drop]; omega)
         | (simp (disch := omega) only [copyOut_size, ByteArray.size_append, List.size_toByteArray,
             List.length_take, List.length_drop]; done))))

set_option hygiene false in
/-- `elements_leaf_core`, and failing that, the same after reading each offset through `ofLEList`:
    an `ofLE` in a vector's length index blocks the rewrite of the copy width's test. -/
macro "elements_leaf" : tactic => `(tactic|
  first
    | elements_leaf_core
    | (try simp only [List.length_drop, List.length_take, List.drop_drop, List.drop_one] at *
       try simp only [ofLE_toVector] at *
       elements_leaf_core))

/-- The loop of `IsValid` follows EthLib's element loop: it ends with the output length exactly
    when EthLib's ends with an output, of that length. -/
theorem elements_eq (expected : Nat) :
    ∀ (fuel : Nat) (rest : List UInt8) (out : ByteArray) (written : Nat), written = out.size →
      written ≤ expected →
        elements expected rest written fuel =
          (decompressElements expected rest out fuel).toOption.map ByteArray.size := by
  intro fuel
  induction fuel with
  | zero =>
    intro rest out written same _
    subst same
    cases rest <;> simp [elements, decompressElements, Except.toOption]
  | succ fuel ih =>
    intro rest out written same within
    subst same
    match rest with
    | [] => simp [elements, decompressElements, Except.toOption]
    | tag :: rest =>
      have tagLt : tag.toNat < 256 := Nat.lt_of_lt_of_le tag.toNat_lt (by decide)
      have kinds : tag.toNat % 4 = 0 ∨ tag.toNat % 4 = 1 ∨ tag.toNat % 4 = 2 ∨
          tag.toNat % 4 = 3 := by omega
      rcases kinds with t | t | t | t
      · -- A literal: its length in the tag, or in 1 to 4 bytes after it.
        elements_simp
        simp only [t, Nat.reduceBEq, beq_self_eq_true, ↓reduceIte]
        by_cases short : tag.toNat / 4 < 60
        · by_cases pastEnd : rest.length < tag.toNat / 4 + 1 <;>
            by_cases pastDeclared : expected < out.size + (tag.toNat / 4 + 1) <;> elements_leaf
        · by_cases lengthPastEnd : rest.length < tag.toNat / 4 - 59
          · elements_leaf
          · by_cases pastEnd : rest.length - (tag.toNat / 4 - 59) <
                EthLib.Base.ByteOrder.ofLE (rest.take (tag.toNat / 4 - 59)).toArray.toVector + 1 <;>
              by_cases pastDeclared : expected < out.size +
                (EthLib.Base.ByteOrder.ofLE (rest.take (tag.toNat / 4 - 59)).toArray.toVector + 1) <;>
              elements_leaf
      all_goals
        -- A copy, with an offset of 1, 2 or 4 bytes after the tag.
        elements_simp
        simp only [t, Nat.reduceBEq, beq_self_eq_true, Bool.false_eq_true, ↓reduceIte]
      · by_cases pastEnd : rest.length < 1 <;>
          by_cases zero : tag.toNat / 4 / 8 * 256 +
            EthLib.Base.ByteOrder.ofLE (rest.take 1).toArray.toVector = 0 <;>
          by_cases reach : out.size < tag.toNat / 4 / 8 * 256 +
            EthLib.Base.ByteOrder.ofLE (rest.take 1).toArray.toVector <;>
          by_cases pastDeclared : expected < out.size + (4 + tag.toNat / 4 % 8) <;>
          elements_leaf
      · by_cases pastEnd : rest.length < 2 <;>
          by_cases zero : EthLib.Base.ByteOrder.ofLE (rest.take 2).toArray.toVector = 0 <;>
          by_cases reach : out.size < EthLib.Base.ByteOrder.ofLE (rest.take 2).toArray.toVector <;>
          by_cases pastDeclared : expected < out.size + (tag.toNat / 4 + 1) <;>
          elements_leaf
      · by_cases pastEnd : rest.length < 4 <;>
          by_cases zero : EthLib.Base.ByteOrder.ofLE (rest.take 4).toArray.toVector = 0 <;>
          by_cases reach : out.size < EthLib.Base.ByteOrder.ofLE (rest.take 4).toArray.toVector <;>
          by_cases pastDeclared : expected < out.size + (tag.toNat / 4 + 1) <;>
          elements_leaf

/-! ## The block -/

/-- `IsValid` accepts exactly the blocks that EthLib decompresses to `expected` bytes, for an
    `expected` of at most `maxSnappyLength`. -/
theorem isValid_iff (input : List UInt8) (expected : Nat) :
    isValid input expected = true ↔
      expected ≤ maxSnappyLength ∧ ∃ out, decompressToArray input = .ok out ∧ out.size = expected := by
  unfold isValid decompressToArray
  rw [readLength_eq]
  by_cases over : maxSnappyLength < expected
  · simp only [over, ↓reduceIte, Bool.false_eq_true, false_iff, not_and]
    intro within
    exact absurd within (by omega)
  simp only [over, ↓reduceIte]
  cases preamble : readPreamble input with
  | error e => simp [Except.toOption]
  | ok declaredRest =>
    obtain ⟨declared, rest⟩ := declaredRest
    simp only [Except.toOption]
    have loop := elements_eq expected rest.length rest ByteArray.empty 0 (by simp) (by omega)
    rw [loop]
    by_cases same : declared = expected
    · rw [same]
      cases decoded : decompressElements expected rest ByteArray.empty rest.length with
      | error e => simp [Except.toOption]
      | ok out =>
        by_cases size : out.size = expected
        · simp [Except.toOption, size] <;> omega
        · simp [Except.toOption, size]
    · have notSame : (declared == expected) = false := by simp [same]
      simp only [notSame, Bool.false_and, Bool.false_eq_true, false_iff, not_and, not_exists]
      intro _ out decoded size
      split at decoded
      · simp at decoded
      · split at decoded
        · rename_i sizeEq
          simp only [Except.ok.injEq] at decoded
          subst decoded
          simp only [beq_iff_eq] at sizeEq
          omega
        · simp at decoded

/-- What `TryGetUncompressedLength` lets through to decompression: a block that EthLib
    decompresses, to the length it declares, at most `maxSnappyLength`. -/
theorem accepted_bounded {input : ByteArray} {declared : Nat}
    (accepted : isValid input.toList declared = true) :
    ∃ out, decompress input = .ok out ∧ out.size = declared ∧ declared ≤ maxSnappyLength := by
  obtain ⟨within, out, decoded, size⟩ := (isValid_iff input.toList declared).mp accepted
  exact ⟨out, decoded, size, within⟩

end RlpxProof
