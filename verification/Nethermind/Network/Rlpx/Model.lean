-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Networking.Rlpx.Frame
import Nethermind.Network.Rlpx.Frame

/-!
# The RLPx frame decoder, transcribed

`ZeroFrameDecoder` (`Nethermind.Network/Rlpx/ZeroFrameDecoder.cs`) with `FrameDecoder` and
`FrameMacProcessor`, on one frame at offset `pos` of the received bytes, written in Lean:

- `WaitingForHeader`, `WaitingForHeaderMac`: 16 bytes each; `FrameDecoder.ReadHeader` absorbs the
  seed of the header ciphertext into the ingress MAC (`UpdateIngressMac(header, true)`,
  `CheckMac(mac, true)`), compares the MAC, decrypts the header and reads the 24-bit size, which
  must not be 0 or above `maxFrameSize`;
- `WaitingForPayload`: the padded payload, absorbed and decrypted block by block (or in place);
- `WaitingForPayloadMac`: `CheckPayloadMac`, then the decrypted frame is passed on.

The decoder passes on the decrypted header and the decrypted padded payload, in one buffer: here
they are the two parts of the result. `FrameMerger` reads the size from the header and drops the
padding; `readFrame_eq` applies that to the result and gets EthLib's `readFrameAt`.

AES and the Keccak-256 MAC are EthLib's: the transcription states the order of the checks, not the
ciphers, which BouncyCastle and `KeccakHash` compute in the C#.

Where the C# waits for more bytes, the transcription returns EthLib's `tooShort`.
-/

namespace RlpxProof
open EthLib.Networking.Rlpx

/-- Why the decoder rejects a frame: EthLib's reasons, and the two checks of `ReadHeader` on the
    size that EthLib does not make. -/
inductive ReadError where
  /-- EthLib's error. -/
  | spec (error : FrameError)
  /-- `ThrowZeroSizeFrame`: the header gives a size of 0. -/
  | emptyFrame
  /-- `ThrowFrameTooLarge`: the header gives a size above the cap. -/
  | frameTooLarge (size maxFrameSize : Nat)
deriving DecidableEq, Repr

/-- `ZeroFrameDecoder` on the frame at offset `pos` of `input`, with the cap `maxFrameSize`: the
    decrypted header and padded payload, the state after them, and the offset after the frame. -/
def readFrame (maxFrameSize : Nat) (st : FrameState) (input : ByteArray) (pos : Nat) :
    Except ReadError ((ByteArray × ByteArray) × FrameState × Nat) :=
  let left := input.size - pos
  -- `WaitingForHeader` and `WaitingForHeaderMac` read 16 bytes each.
  if left < 2 * BLOCK_SIZE then .error (.spec (.tooShort (2 * BLOCK_SIZE) left))
  else
    let headerCt := (input.extract pos (pos + BLOCK_SIZE)).data.toList
    -- `UpdateIngressMac(header, true)` keeps the ciphertext as the seed; `CheckMac(mac, true)`
    -- absorbs `aes(mac-secret, digest[:16]) ^ seed` and compares the new digest.
    let h1 := macStep st.macKey st.mac headerCt
    if (input.extract (pos + BLOCK_SIZE) (pos + 2 * BLOCK_SIZE)).data.toList ≠
        (macDigest h1).toList then
      .error (.spec .headerMacMismatch)
    else
      let header := crypt st.aesKey st.counter ⟨headerCt.toArray⟩
      -- `plaintext[0] << 16 | plaintext[1] << 8 | plaintext[2]`.
      let size := readSize header.data.toList
      if size = 0 then .error .emptyFrame
      else if maxFrameSize < size then .error (.frameTooLarge size maxFrameSize)
      else
        -- `payloadSize + Frame.CalculatePadding(payloadSize)`.
        let n := size + (blockSize - size % blockSize) % blockSize
        let needed := 2 * BLOCK_SIZE + n + BLOCK_SIZE
        if left < needed then .error (.spec (.tooShort needed left))
        else
          let frameCt := input.extract (pos + 2 * BLOCK_SIZE) (pos + 2 * BLOCK_SIZE + n)
          -- `AbsorbPayload` on every block, then `CheckPayloadMac`.
          let h2 := frameMacStep st.macKey h1 frameCt
          if (input.extract (pos + 2 * BLOCK_SIZE + n) (pos + needed)).data.toList ≠
              (macDigest h2).toList then
            .error (.spec .frameMacMismatch)
          else
            -- One cipher stream decrypts the header, then the payload.
            let counter := advance 1 st.counter
            .ok ((header, crypt st.aesKey counter frameCt),
              { st with counter := advance (n / BLOCK_SIZE) counter, mac := h2 }, pos + needed)

/-- EthLib's frame size at offset `pos`, when the header is there and its MAC matches. -/
def headerSize (st : FrameState) (input : ByteArray) (pos : Nat) : Option Nat :=
  if input.size - pos < 2 * BLOCK_SIZE then none
  else
    let headerCt := (input.extract pos (pos + BLOCK_SIZE)).data.toList
    if (input.extract (pos + BLOCK_SIZE) (pos + 2 * BLOCK_SIZE)).data.toList ≠
        (macDigest (macStep st.macKey st.mac headerCt)).toList then none
    else some (readSize (crypt st.aesKey st.counter ⟨headerCt.toArray⟩).data.toList)

/-- What `FrameMerger` keeps of a decrypted frame: the payload without its padding. -/
def payload (frame : ByteArray × ByteArray) : ByteArray :=
  ⟨(frame.2.data.toList.take (readSize frame.1.data.toList)).toArray⟩

/-- `Frame.BlockSize` is EthLib's `BLOCK_SIZE`. -/
theorem blockSize_eq : blockSize = BLOCK_SIZE := rfl

/-- The default cap is below the largest 24-bit size, so it rejects sizes that EthLib reads. -/
theorem defaultMaxInboundFrameSize_lt : defaultMaxInboundFrameSize < 2 ^ 24 := by decide

/-- `Frame.CalculatePadding` on top of a size is EthLib's `paddedSize`. -/
theorem padded_eq (size : Nat) :
    size + (blockSize - size % blockSize) % blockSize = paddedSize size := by
  unfold paddedSize; omega

/-- The decoder is EthLib's `readFrameAt`, except that it rejects a header that gives a size of 0
    or above `maxFrameSize`, after the header MAC matches and before it reads the payload. -/
theorem readFrame_eq (maxFrameSize : Nat) (st : FrameState) (input : ByteArray) (pos : Nat) :
    (readFrame maxFrameSize st input pos).map (fun r => (payload r.1, r.2)) =
      match headerSize st input pos with
      | some size =>
        if size = 0 then .error .emptyFrame
        else if maxFrameSize < size then .error (.frameTooLarge size maxFrameSize)
        else (readFrameAt st input pos).mapError .spec
      | none => (readFrameAt st input pos).mapError .spec := by
  unfold readFrame headerSize readFrameAt payload
  dsimp only
  simp only [padded_eq]
  repeat' split
  all_goals first
    | (simp_all [Except.map, Except.mapError]; done)
    | (simp_all [Except.map, Except.mapError]; omega)

/-- A frame that the decoder passes on has a size from 1 to `maxFrameSize`. -/
theorem readFrame_size {maxFrameSize : Nat} {st : FrameState} {input : ByteArray} {pos : Nat}
    {frame : ByteArray × ByteArray} {after : FrameState × Nat}
    (accepted : readFrame maxFrameSize st input pos = .ok (frame, after)) :
    0 < readSize frame.1.data.toList ∧ readSize frame.1.data.toList ≤ maxFrameSize := by
  revert accepted
  unfold readFrame
  dsimp only
  repeat' split
  all_goals intro accepted
  all_goals first
    | (cases accepted; done)
    | (cases accepted; dsimp only at *; omega)
    | (simp_all; done)

/-- A frame that the decoder passes on is one that EthLib reads, with the same payload, state and
    offset, and a size from 1 to `maxFrameSize`. -/
theorem readFrame_ok {maxFrameSize : Nat} {st : FrameState} {input : ByteArray} {pos : Nat}
    {frame : ByteArray × ByteArray} {after : FrameState × Nat}
    (accepted : readFrame maxFrameSize st input pos = .ok (frame, after)) :
    readFrameAt st input pos = .ok (payload frame, after) ∧
      0 < readSize frame.1.data.toList ∧ readSize frame.1.data.toList ≤ maxFrameSize := by
  refine ⟨?_, readFrame_size accepted⟩
  have same := readFrame_eq maxFrameSize st input pos
  rw [accepted] at same
  simp only [Except.map] at same
  split at same
  · split at same
    · cases same
    · split at same
      · cases same
      · cases h : readFrameAt st input pos <;> simp_all [Except.mapError]
  · cases h : readFrameAt st input pos <;> simp_all [Except.mapError]

/-- The bound that `ReadHeader` adds: a header that gives a size above `maxFrameSize` is rejected
    before any of the payload is read. -/
theorem readFrame_tooLarge {maxFrameSize : Nat} {st : FrameState} {input : ByteArray} {pos : Nat}
    {size : Nat} (header : headerSize st input pos = some size) (over : maxFrameSize < size) :
    readFrame maxFrameSize st input pos = .error (.frameTooLarge size maxFrameSize) := by
  revert header
  unfold readFrame headerSize
  dsimp only
  repeat' split
  all_goals first
    | (intro header; simp_all; done)
    | (intro header; simp_all; omega)

end RlpxProof
