-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Base.Hex
import Nethermind.Network.Rlpx.Model
import Nethermind.Network.Rlpx.Snappy

/-!
# RLPx frame and Snappy block vectors

`Vectors.txt` has 58 vectors, which `Vectors.cs -- --write` builds and writes here as `#guard`
lines:

- 11 frames from one direction's first state, encrypted with Nethermind's `FrameCipher` and
  `FrameMacProcessor` as `ZeroFrameEncoder` writes them: EthLib's `readFrameAt` and the
  transcription `readFrame` with a cap of 64 bytes. They agree except on a frame of size 0 and
  one of 65 bytes, which EthLib reads and the decoder rejects.
- 28 Snappy blocks, from Snappier and by hand: EthLib's `decompressToArray` and the transcription
  `isValid`.
- `Frame.CalculatePadding` and `SnappyDecoder.IsWithinSizeLimit`, gated, on edge values.

`Vectors.cs` runs the same vectors through the compiled decoder (each frame whole and in 16-byte
chunks), `SnappyBlockValidator.IsValid`, `Frame.CalculatePadding` and
`SnappyDecoder.IsWithinSizeLimit`.

The negative controls at the end check that a changed expected value fails.
-/

namespace RlpxProof.Vectors
open EthLib.Base EthLib.Networking.Rlpx EthLib.Networking.Snappy EthLib.Cryptography

/-- The bytes of a hex string, or the empty array if it is not one. -/
def bytes (hex : String) : ByteArray := (hexBytes? hex.toList).getD ByteArray.empty

/-- The AES-256 key of 32 hex bytes. -/
def key (hex : String) : Aes.Key .aes256 :=
  ⟨(Vector.ofFn (n := 32) fun i => (bytes hex).get! i).toArray, by simp [Aes.KeySize.Nk]⟩

/-- The direction of `Vectors.cs`: its keys, the zero counter block, and a MAC that has absorbed
    the seed. -/
def ingress : FrameState :=
  ⟨key "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f", Vector.replicate 16 0,
    key "202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f",
    Hash.Keccak.Hasher256.empty.absorb "nethermind rlpx frame vectors".toUTF8⟩

/-- The name of a frame error in `Vectors.txt`. -/
def specError : FrameError → String
  | .tooShort _ _ => "short"
  | .headerMacMismatch => "headerMac"
  | .frameMacMismatch => "frameMac"
  | .tooLarge _ => "tooLarge"

/-- EthLib on a frame: `ok:` and its data, or the error. -/
def specFrame (input : String) : String :=
  match readFrameAt ingress (bytes input) 0 with
  | .ok (data, _, _) => "ok:" ++ hexString data.data.toList
  | .error e => specError e

/-- The decoder with a cap of 64 bytes on a frame: `ok:` and its payload, or the error. -/
def modelFrame (input : String) : String :=
  match readFrame 64 ingress (bytes input) 0 with
  | .ok (frame, _, _) => "ok:" ++ hexString (payload frame).data.toList
  | .error (.spec e) => specError e
  | .error .emptyFrame => "empty"
  | .error (.frameTooLarge _ _) => "tooLarge"

/-- EthLib decompresses the block to `expected` bytes, and `expected` is within the limit. -/
def specValid (block : String) (expected : Nat) : Bool :=
  decide (expected ≤ maxSnappyLength) &&
    match decompressToArray (bytes block).toList with
    | .ok out => out.size == expected
    | .error _ => false

-- Vectors from Vectors.txt.
#guard specFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282e" == "ok:0x726c7078206672616d652064617461" -- padded
#guard modelFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282e" == "ok:0x726c7078206672616d652064617461" -- padded
#guard specFrame "f2902074aac99fd0a9f39a6add2e77800396bf1cdef8b3e88625147310914e3d84351fdc3ec0b291d199bb5331b6534e2ed3d3fed35ee2d06d88cd546c4db0b8c9268170ac5dc904108d4d16e15fcb41" == "ok:0x7468697274792d74776f206279746573206f66206672616d6520646174612121" -- whole_blocks
#guard modelFrame "f2902074aac99fd0a9f39a6add2e77800396bf1cdef8b3e88625147310914e3d84351fdc3ec0b291d199bb5331b6534e2ed3d3fed35ee2d06d88cd546c4db0b8c9268170ac5dc904108d4d16e15fcb41" == "ok:0x7468697274792d74776f206279746573206f66206672616d6520646174612121" -- whole_blocks
#guard specFrame "f2904074aac99fd0a9f39a6add2e7780a0b7dd247fa83e9e8ae8a6dbad3c88f7f05d76ae4ab99fe5a6f69b3148c2363d0ebcb5deb52c83bd08a8a935182c9199d24356532881602f809eb383c5ff5d564e5fe6bc2af2b80633c371f5c1ce694ed874039ea9158b03ce376829250f98b3" == "ok:0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000" -- at_cap
#guard modelFrame "f2904074aac99fd0a9f39a6add2e7780a0b7dd247fa83e9e8ae8a6dbad3c88f7f05d76ae4ab99fe5a6f69b3148c2363d0ebcb5deb52c83bd08a8a935182c9199d24356532881602f809eb383c5ff5d564e5fe6bc2af2b80633c371f5c1ce694ed874039ea9158b03ce376829250f98b3" == "ok:0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000" -- at_cap
#guard specFrame "f2900f74aac99fd0a9f39a6add2e778037575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282e" == "headerMac" -- header_mac
#guard modelFrame "f2900f74aac99fd0a9f39a6add2e778037575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282e" == "headerMac" -- header_mac
#guard specFrame "f3900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282e" == "headerMac" -- header_ciphertext
#guard modelFrame "f3900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282e" == "headerMac" -- header_ciphertext
#guard specFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282f" == "frameMac" -- frame_mac
#guard modelFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282f" == "frameMac" -- frame_mac
#guard specFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283833106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282e" == "frameMac" -- frame_ciphertext
#guard modelFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283833106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282e" == "frameMac" -- frame_ciphertext
#guard specFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba728" == "short" -- truncated
#guard modelFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba728" == "short" -- truncated
#guard specFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283" == "short" -- header_only
#guard modelFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283" == "short" -- header_only
#guard specFrame "f2900074aac99fd0a9f39a6add2e7780e6d551a09f82379f2e0593b74b4299ed42940c1486afcac2105edf33b415580f" == "ok:0x" -- empty
#guard modelFrame "f2900074aac99fd0a9f39a6add2e7780e6d551a09f82379f2e0593b74b4299ed42940c1486afcac2105edf33b415580f" == "empty" -- empty
#guard specFrame "f2904174aac99fd0a9f39a6add2e77803c786c0a311b39bec7db5ed383df1ff6f05d76ae4ab99fe5a6f69b3148c2363d0ebcb5deb52c83bd08a8a935182c9199d24356532881602f809eb383c5ff5d564e5fe6bc2af2b80633c371f5c1ce694ea90741e6797146a550b63f264a604ee459d842671c45504af14b708589263496" == "ok:0x0000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000" -- over_cap
#guard modelFrame "f2904174aac99fd0a9f39a6add2e77803c786c0a311b39bec7db5ed383df1ff6f05d76ae4ab99fe5a6f69b3148c2363d0ebcb5deb52c83bd08a8a935182c9199d24356532881602f809eb383c5ff5d564e5fe6bc2af2b80633c371f5c1ce694ea90741e6797146a550b63f264a604ee459d842671c45504af14b708589263496" == "tooLarge" -- over_cap
#guard specValid "9c0130736e6170707920626c6f636b20fe0d00fe0d003a0d00" 156 == true -- repeated
#guard isValid (bytes "9c0130736e6170707920626c6f636b20fe0d00fe0d003a0d00").toList 156 == true -- repeated
#guard specValid "ac02f0fd00070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8eff6020910171e252c333a41484f565d646b727980878e959ca3aab1b8bfc6cdd4dbe2e9f0f7030a11181f262d343b424950575e656c737a81888f969da4abb2b9c0c7ced5dce3eaf1f8040b121920272e353c434a51585f666d747b828990979ea5acb3bac1c8cfd6dde4ebf2f9050c131a21282f363d444b525960676e757c838a91989fa6adb4bbc2c9d0d7dee5ecf3fa060d141b222930373e454c535a61686f767d848b9299a0a7aeb5bcc3cad1d8dfe6edf400070eb6fb00" 300 == true -- mixed
#guard isValid (bytes "ac02f0fd00070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8eff6020910171e252c333a41484f565d646b727980878e959ca3aab1b8bfc6cdd4dbe2e9f0f7030a11181f262d343b424950575e656c737a81888f969da4abb2b9c0c7ced5dce3eaf1f8040b121920272e353c434a51585f666d747b828990979ea5acb3bac1c8cfd6dde4ebf2f9050c131a21282f363d444b525960676e757c838a91989fa6adb4bbc2c9d0d7dee5ecf3fa060d141b222930373e454c535a61686f767d848b9299a0a7aeb5bcc3cad1d8dfe6edf400070eb6fb00").toList 300 == true -- mixed
#guard specValid "640000fe01008a0100" 100 == true -- zeros
#guard isValid (bytes "640000fe01008a0100").toList 100 == true -- zeros
#guard specValid "00" 0 == true -- empty
#guard isValid (bytes "00").toList 0 == true -- empty
#guard specValid "46f04500070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8" 70 == true -- long_literal
#guard isValid (bytes "46f04500070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8").toList 70 == true -- long_literal
#guard specValid "46f4450000070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8" 70 == true -- literal_length2
#guard isValid (bytes "46f4450000070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8").toList 70 == true -- literal_length2
#guard specValid "46f845000000070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8" 70 == true -- literal_length3
#guard isValid (bytes "46f845000000070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8").toList 70 == true -- literal_length3
#guard specValid "46fc4500000000070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8" 70 == true -- literal_length4
#guard isValid (bytes "46fc4500000000070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8").toList 70 == true -- literal_length4
#guard specValid "8802f4030100070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8eff6020910171e252c333a41484f565d646b727980878e959ca3aab1b8bfc6cdd4dbe2e9f0f7030a11181f262d343b424950575e656c737a81888f969da4abb2b9c0c7ced5dce3eaf1f8040b121920272e353c434a51585f666d747b828990979ea5acb3bac1c8cfd6dde4ebf2f9050c131a21282f363d444b525960676e757c838a91989fa6adb4bbc2c9d0d7dee5ecf3fa060d141b222930373e454c535a61686f767d848b9299a0a7aeb5bcc3cad1d8dfe6edf400070e151c232a31382104" 264 == true -- copy1_high
#guard isValid (bytes "8802f4030100070e151c232a31383f464d545b626970777e858c939aa1a8afb6bdc4cbd2d9e0e7eef501080f161d242b323940474e555c636a71787f868d949ba2a9b0b7bec5ccd3dae1e8eff6020910171e252c333a41484f565d646b727980878e959ca3aab1b8bfc6cdd4dbe2e9f0f7030a11181f262d343b424950575e656c737a81888f969da4abb2b9c0c7ced5dce3eaf1f8040b121920272e353c434a51585f666d747b828990979ea5acb3bac1c8cfd6dde4ebf2f9050c131a21282f363d444b525960676e757c838a91989fa6adb4bbc2c9d0d7dee5ecf3fa060d141b222930373e454c535a61686f767d848b9299a0a7aeb5bcc3cad1d8dfe6edf400070e151c232a31382104").toList 264 == true -- copy1_high
#guard specValid "080c616263640104" 8 == true -- copy1
#guard isValid (bytes "080c616263640104").toList 8 == true -- copy1
#guard specValid "080c616263640e0400" 8 == true -- copy2
#guard isValid (bytes "080c616263640e0400").toList 8 == true -- copy2
#guard specValid "080c616263640f04000000" 8 == true -- copy4
#guard isValid (bytes "080c616263640f04000000").toList 8 == true -- copy4
#guard specValid "9c0130736e6170707920626c6f636b20fe0d00fe0d003a0d" 156 == false -- truncated
#guard isValid (bytes "9c0130736e6170707920626c6f636b20fe0d00fe0d003a0d").toList 156 == false -- truncated
#guard specValid "9c0130736e6170707920626c6f636b20fe0d00fe0d003a0d0000" 156 == false -- trailing
#guard isValid (bytes "9c0130736e6170707920626c6f636b20fe0d00fe0d003a0d0000").toList 156 == false -- trailing
#guard specValid "9c0130736e6170707920626c6f636b20fe0d00fe0d003a0d00" 157 == false -- other_length
#guard isValid (bytes "9c0130736e6170707920626c6f636b20fe0d00fe0d003a0d00").toList 157 == false -- other_length
#guard specValid "0a0c61626364" 10 == false -- short_output
#guard isValid (bytes "0a0c61626364").toList 10 == false -- short_output
#guard specValid "030c61626364" 3 == false -- literal_past_declared
#guard isValid (bytes "030c61626364").toList 3 == false -- literal_past_declared
#guard specValid "080c616263" 8 == false -- literal_past_end
#guard isValid (bytes "080c616263").toList 8 == false -- literal_past_end
#guard specValid "080c616263640100" 8 == false -- copy_offset_zero
#guard isValid (bytes "080c616263640100").toList 8 == false -- copy_offset_zero
#guard specValid "080c616263640105" 8 == false -- copy_before_start
#guard isValid (bytes "080c616263640105").toList 8 == false -- copy_before_start
#guard specValid "080c616263642104" 8 == false -- copy1_high_before_start
#guard isValid (bytes "080c616263642104").toList 8 == false -- copy1_high_before_start
#guard specValid "070c616263640104" 7 == false -- copy_past_declared
#guard isValid (bytes "070c616263640104").toList 7 == false -- copy_past_declared
#guard specValid "080c6162636401" 8 == false -- copy_past_end
#guard isValid (bytes "080c6162636401").toList 8 == false -- copy_past_end
#guard specValid "" 0 == false -- no_preamble
#guard isValid (bytes "").toList 0 == false -- no_preamble
#guard specValid "80" 0 == false -- preamble_unfinished
#guard isValid (bytes "80").toList 0 == false -- preamble_unfinished
#guard specValid "8080808010" 0 == false -- preamble_fifth_high
#guard isValid (bytes "8080808010").toList 0 == false -- preamble_fifth_high
#guard specValid "81808008" 16777217 == false -- over_limit
#guard isValid (bytes "81808008").toList 16777217 == false -- over_limit
#guard specValid "80808008" 16777216 == false -- at_limit_empty
#guard isValid (bytes "80808008").toList 16777216 == false -- at_limit_empty
#guard (calculatePadding (BitVec.ofNat 32 0)).toNat == 0 && paddedSize 0 - 0 == 0
#guard (calculatePadding (BitVec.ofNat 32 1)).toNat == 15 && paddedSize 1 - 1 == 15
#guard (calculatePadding (BitVec.ofNat 32 15)).toNat == 1 && paddedSize 15 - 15 == 1
#guard (calculatePadding (BitVec.ofNat 32 16)).toNat == 0 && paddedSize 16 - 16 == 0
#guard (calculatePadding (BitVec.ofNat 32 17)).toNat == 15 && paddedSize 17 - 17 == 15
#guard (calculatePadding (BitVec.ofNat 32 31)).toNat == 1 && paddedSize 31 - 31 == 1
#guard (calculatePadding (BitVec.ofNat 32 32)).toNat == 0 && paddedSize 32 - 32 == 0
#guard (calculatePadding (BitVec.ofNat 32 33)).toNat == 15 && paddedSize 33 - 33 == 15
#guard (calculatePadding (BitVec.ofNat 32 12582912)).toNat == 0 && paddedSize 12582912 - 12582912 == 0
#guard (calculatePadding (BitVec.ofNat 32 16777215)).toNat == 1 && paddedSize 16777215 - 16777215 == 1
#guard (calculatePadding (BitVec.ofNat 32 2147483647)).toNat == 1 && paddedSize 2147483647 - 2147483647 == 1
#guard isWithinSizeLimit (BitVec.ofInt 32 (-2147483648)) == 1#32
#guard isWithinSizeLimit (BitVec.ofInt 32 (-1)) == 1#32
#guard isWithinSizeLimit (BitVec.ofInt 32 (0)) == 1#32
#guard isWithinSizeLimit (BitVec.ofInt 32 (1)) == 1#32
#guard isWithinSizeLimit (BitVec.ofInt 32 (16777215)) == 1#32
#guard isWithinSizeLimit (BitVec.ofInt 32 (16777216)) == 1#32
#guard isWithinSizeLimit (BitVec.ofInt 32 (16777217)) == 0#32
#guard isWithinSizeLimit (BitVec.ofInt 32 (2147483647)) == 0#32

-- Negative controls: a changed expected value, or a changed input, makes the check fail.
#guard specFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282e" != "ok:0x726c7078206672616d652064617460"
#guard modelFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282e" != "ok:0x726c7078206672616d652064617460"
#guard modelFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282e" != modelFrame "f2900f74aac99fd0a9f39a6add2e778036575b5ffc5cdd6f67d03cd4d305d283823106d66adfed84cb93bb5529b6573d919516dc8d5281a1900a18862ba7282f"
#guard modelFrame "f2900074aac99fd0a9f39a6add2e7780e6d551a09f82379f2e0593b74b4299ed42940c1486afcac2105edf33b415580f" != specFrame "f2900074aac99fd0a9f39a6add2e7780e6d551a09f82379f2e0593b74b4299ed42940c1486afcac2105edf33b415580f"
#guard !specValid "080c616263640104" 9
#guard !isValid (bytes "080c616263640104").toList 9
#guard !isValid (bytes "080c616263640105").toList 8
#guard (calculatePadding (BitVec.ofNat 32 17)).toNat != 14
#guard isWithinSizeLimit (BitVec.ofInt 32 16777217) != 1#32

end RlpxProof.Vectors
