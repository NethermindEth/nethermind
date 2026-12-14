-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL.Safety.LoopScaffold
import CIL.Safety.SpanContents
import Nethermind.Serialization.FluentRlp.Gates.LengthOfPrefixed.Contract

/-!
# `RlpCodec.LengthOf(ReadOnlySpan<byte>)`

The size of the encoding of a byte string: one byte below `0x80` is its own encoding, any other
string takes `LengthOfString`'s prefix. `encodeBytes_ok_encodedSize` ties the size to EthLib's
`encodeBytes`.
-/

open CIL.Safety
open CIL (W32)

namespace RlpProof.LengthOfBytes

open RlpProof.LengthOfPrefixed (contract prefixed prefixed_holds)

bind_method lengthOfString lengthOfStringBody :=
  "System.Int32 Nethermind.Serialization.FluentRlp.RlpCodec::LengthOfString(System.Int32)"

@[cil_contract] theorem string_holds : contract.Holds Extracted.program lengthOfString :=
  prefixed_holds.forward (forwarded := contract.args) (loads := [0]) (narrow := none)
    lengthOfString.found prefixed.found
    ⟨rfl, rfl, rfl, rfl, rfl, rfl, rfl, rfl⟩ (fun _ => rfl)
    (fun _ _ _ => plainLoads_unchanged (by decide) _)
    (fun _ _ _ _ member => .inl member)
    (fun _ _ _ => rfl) (fun _ _ _ _ _ => trivial)

bind_entry entry (memory : Memory) (view : SpanView)
    (valid : view.validate memory = .ok ()) (width : view.width = 1)
    (readOnly : view.writable = false) := Extracted.method0
  with [.bufferSpan view] from memory
  simplifying [valid, width, readOnly]

/-- A read-only byte span and the bytes it holds. -/
structure Input where
  view : SpanView
  bytes : List (BitVec 8)

/-- The size of the encoding of the span's bytes.

    The span must hold at most `int.MaxValue - 5` bytes, where `LengthOfString`'s checked sum still
    fits an `int`; the caller's memory must hold the string literal `"length"` that
    `ThrowIfNegative` names. -/
def bytesContract : MethodContract Input W32 where
  args input := [.bufferSpan input.view]
  results size := [.scalar (.i32 size)]
  pre input memory := CheckedSpan memory input.view 1 false input.bytes ∧
    input.bytes.length ≤ maxPayloadLength ∧ ∃ literal : Reference,
      memory.literals.lookup "length" = some literal ∧
      formObject memory (.address literal) = .ok (.object (.address literal))
  footprint _ := []
  post input initial final size := final = initial ∧ size.toNat = encodedSize input.bytes

/-- `LengthOf(ReadOnlySpan<byte>)` returns `encodedSize` of the span's bytes, the size of their
    encoding by `encodeBytes_ok_encodedSize`, for every span of up to `int.MaxValue - 5` bytes. -/
theorem correctness : bytesContract.Holds Extracted.program 0 := by
  rintro ⟨view, bytes⟩ memory ⟨span, small, literal, bound, formed⟩
  dsimp only at span small
  have entered := entry.checked memory view span.valid span.elementWidth span.mode
  have length := span.contents.length
  have kept : entry.memory memory view span.valid span.elementWidth span.mode = memory := by
    first | rfl | simp [entry.memory]
  have loaded := loadLocal_span memory view 1 false span.valid span.elementWidth span.mode
  refine WP.enter (by rfl) (by
    simp [bytesContract, checkedValue, span.valid, checkedAt, Except.mapError, Bind.bind,
      Except.bind, Pure.pure, Except.pure]) entered ?_
  rw [kept]
  cil_contract_steps [entry.frame, loadLocal, span.valid, span.elementWidth, span.mode, length,
    loaded]
  rcases bytes with _ | ⟨b, _ | ⟨c, rest⟩⟩
  · rw [ite_eq_right (by decide)]
    cil_contract_steps [entry.frame, loadLocal, span.valid, span.elementWidth, span.mode, length,
      loaded, literalObject_of_lookup bound, formed]
    case precondition.lengthOfString =>
      dsimp only [contract]
      exact ⟨by decide, literal, bound, formed⟩
    case postcondition =>
      have post := call.post
      dsimp only [contract] at post
      refine MethodContract.Holds.returns (output := output) (Confined.refl _ memory) ⟨rfl, ?_⟩
      rw [post.2]
      rfl
  · rw [ite_eq_left (show BitVec.ofNat 32 [b].length = 1#32 from rfl)]
    obtain ⟨item, -, found, element⟩ := span.head (by decide)
    cil_contract_steps [entry.frame, loadLocal, span.valid, span.elementWidth, span.mode, length,
      loaded, found, element, literalObject_of_lookup bound, formed]
    have byteInt : (BitVec.setWidth 32 b).toInt = (b.toNat : Int) := by
      have fits := b.isLt
      rw [BitVec.toInt_eq_toNat_cond, BitVec.toNat_setWidth, Nat.mod_eq_of_lt (by omega)]
      split <;> omega
    by_cases low : b.toNat < 128
    · rw [ite_eq_left (by omega)]
      cil_contract_steps [entry.frame, loadLocal, span.valid, span.elementWidth, span.mode,
        length, loaded, found, element, literalObject_of_lookup bound, formed]
      exact MethodContract.Holds.returns (output := 1#32) (Confined.refl _ memory)
        ⟨rfl, by show 1 = encodedSize [b]; simp only [encodedSize]; rw [ite_eq_left (by omega)]⟩
    · rw [ite_eq_right (by omega)]
      cil_contract_steps [entry.frame, loadLocal, span.valid, span.elementWidth, span.mode,
        length, loaded, found, element, literalObject_of_lookup bound, formed]
      case precondition.lengthOfString =>
        dsimp only [contract]
        exact ⟨by show 1 ≤ maxPayloadLength; omega, literal, bound, formed⟩
      case postcondition =>
        have post := call.post
        dsimp only [contract] at post
        refine MethodContract.Holds.returns (output := output) (Confined.refl _ memory)
          ⟨rfl, ?_⟩
        rw [post.2]
        show 1 + prefixSize 1 = encodedSize [b]
        simp only [encodedSize]
        rw [ite_eq_right (by omega)]
        omega
  · have fits : (BitVec.ofNat 32 (rest.length + 1 + 1)).toNat = rest.length + 1 + 1 := by
      simp only [List.length_cons] at small
      rw [BitVec.toNat_ofNat]
      exact Nat.mod_eq_of_lt (by omega)
    have long : BitVec.ofNat 32 (b :: c :: rest).length ≠ 1#32 := by
      intro h
      have h' := congrArg BitVec.toNat h
      simp only [List.length_cons] at h'
      rw [fits] at h'
      have one : (1#32).toNat = 1 := rfl
      omega
    rw [ite_eq_right long]
    cil_contract_steps [entry.frame, loadLocal, span.valid, span.elementWidth, span.mode, length,
      loaded, literalObject_of_lookup bound, formed]
    case precondition.lengthOfString =>
      dsimp only [contract]
      refine ⟨?_, literal, bound, formed⟩
      rw [fits]
      simp only [List.length_cons] at small
      omega
    case postcondition =>
      have post := call.post
      dsimp only [contract] at post
      refine MethodContract.Holds.returns (output := output) (Confined.refl _ memory) ⟨rfl, ?_⟩
      rw [post.2, fits]
      show _ = prefixSize (rest.length + 1 + 1) + (rest.length + 1 + 1)
      omega
#print axioms correctness

end RlpProof.LengthOfBytes
