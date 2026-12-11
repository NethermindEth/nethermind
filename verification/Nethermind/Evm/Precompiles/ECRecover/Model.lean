-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Evm.Precompiles.Ecrecover
import EthLib.Base.Proofs.ByteOrder
import EthLib.Base.Proofs.Bytes
import EthLib.Execution.Evm.Words
import Nethermind.Evm.Precompiles.ECRecover.RecoveryId

/-!
# ECRECOVER's managed input handling, transcribed

`ECRecoverPrecompile.Run` (`Nethermind.Evm.Precompiles/ECRecoverPrecompile.cs`) written in Lean,
with its two native calls as parameters: the secp256k1 key recovery behind
`EthereumEcdsa.RecoverAddressRaw` and the Keccak-256 of `KeccakCache.ComputeTo`.
`runInternal_eq_compute` proves the transcription equal to EthLib's `Ecrecover.compute` on every
input, given only that the two natives meet their contracts (`RecoverMeets`, `HashMeets`).

LeanCIL cannot extract `Run` or `RunInternal` yet, so the transcription is checked by reading it
against the C# and by the vectors (`Vectors.lean`, and `Vectors.cs` on the compiled precompile).
Its one managed callee, `Signature.GetRecoveryId`, is bound to the IL by the gate
`GetRecoveryId-scalar`.
-/

namespace ECRecoverProof
open EthLib.Base EthLib.Cryptography EthLib.Cryptography.Secp256k1
open EthLib.Execution.Evm.Precompiles.Ecrecover

/-! ## Constants -/

/-- The bytes of a word of the input: the hash, `v`, `r` and `s` take one each. -/
macro "wordBytes" : term => `(32)

/-- `wordBytes` is EthLib's `WORD_BYTES`. -/
theorem wordBytes_eq : (wordBytes : Nat) = EthLib.Execution.Evm.WORD_BYTES := rfl

/-- `ECRecoverPrecompile.InputLength`: `Run` reads this many bytes, zero-padding a shorter input
    and ignoring the rest of a longer one. -/
macro "inputLength" : term => `(128)

/-- The input is the four words EthLib's `compute` reads. -/
theorem inputLength_eq : (inputLength : Nat) = 4 * wordBytes := rfl

/-- The zero bytes in front of the address in the output, which `RunInternal` clears with
    `Unsafe.InitBlockUnaligned`: the 32-byte hash less the 20-byte address. -/
macro "addressOffset" : term => `(12)

/-- `addressOffset` is EthLib's Keccak-256 digest length less the length of an address. -/
theorem addressOffset_eq : (addressOffset : Nat) = Hash.Keccak.DIGEST_LEN_256 - 20 := rfl

/-- `ECRecoverPrecompile.BaseGasCost`, at every fork; `DataGasCost` is 0. -/
macro "ecrecoverGas" : term => `(3000)

/-- `ecrecoverGas` is EthLib's `GAS_ECRECOVER`. -/
theorem ecrecoverGas_eq : (ecrecoverGas : Nat) = GAS_ECRECOVER := rfl

/-! ## The natives -/

/-- `EthereumEcdsa.RecoverAddressRaw(signature, recoveryId, message, publicKey)`: `some` of the
    64 bytes `x ‖ y` that `RunInternal` hashes when it returns true (the native's output without
    its `0x04` prefix; the zkEVM accelerator writes the 64 bytes alone), `none` when it returns
    false. The 64-byte signature is passed as its halves `r` and `s`, and the `byte` recovery id as
    its value. -/
abbrev Recovery := (message r s : Vector UInt8 32) → (recoveryId : Nat) → Option ByteArray

/-- `KeccakCache.ComputeTo(publicKey, out hash)`. -/
abbrev Hashing := ByteArray → Vector UInt8 Hash.Keccak.DIGEST_LEN_256

/-- EthLib's key recovery, in the form of `Recovery`: the 64 bytes of the recovered point, or
    nothing when recovery fails, including for an `r` or `s` outside `[1, n)`. -/
def recoverKey (message r s : Vector UInt8 32) (recoveryId : Fin 2) : Option ByteArray :=
  match Ecdsa.recover message (ByteOrder.ofBE r.toList) (ByteOrder.ofBE s.toList) recoveryId with
  | .ok (.affine x y) => some (publicKeyBytes x y)
  | _ => none

/-- The assumed contract of the secp256k1 native (libsecp256k1, or the zkVM accelerator): for a
    recovery id of 0 or 1, it returns EthLib's recovered key. It rejects an `r` or `s` outside
    `[1, n)` itself; the managed code does not check them. -/
abbrev RecoverMeets (recover : Recovery) : Prop :=
  ∀ (message r s : Vector UInt8 32) (recoveryId : Fin 2),
    recover message r s recoveryId.val = recoverKey message r s recoveryId

/-- The contract of the address hash: EthLib's Keccak-256. -/
abbrev HashMeets (hash : Hashing) : Prop := ∀ data, hash data = Hash.Keccak.keccak256 data

/-- A native that meets `RecoverMeets`: EthLib's recovery itself. -/
def specRecover : Recovery := fun message r s recoveryId =>
  if valid : recoveryId < 2 then recoverKey message r s ⟨recoveryId, valid⟩ else none

/-- `RecoverMeets` is satisfiable. -/
theorem specRecover_meets : RecoverMeets specRecover := fun _ _ _ recoveryId =>
  dite_eq_left recoveryId.isLt

/-- `HashMeets` is satisfiable. -/
theorem keccak_meets : HashMeets Hash.Keccak.keccak256 := fun _ => rfl

/-! ## The transcription -/

/-- `count` bytes of the 128 that `RunInternal(ReadOnlySpan<byte>)` reads, from `start`. `Run`
    cuts a longer input to its first 128 bytes, and `RunInternal(ReadOnlyMemory<byte>)` copies a
    shorter one into 128 zeroed bytes, so byte `i < 128` is the input's, or zero past its end. -/
def bytesAt (input : ByteArray) (start count : Nat) : Vector UInt8 count :=
  Vector.ofFn fun i => byteAtOrZero input (start + i.val)

/-- `RunInternal(ReadOnlySpan<byte>)` on the four words of its input: the hash `message`, `vWord`,
    `r` and `s`. -/
def runWords (recover : Recovery) (hash : Hashing) (message vWord r s : Vector UInt8 32) :
    ByteArray :=
  -- `Bytes.AreEqual(_zero31, vBytes[..31])`.
  if vWord.toList.take 31 = List.replicate 31 0 then
    -- `v != 27 && v != 28`, on `byte v = vBytes[31]`.
    if vWord[31].toNat = 27 ∨ vWord[31].toNat = 28 then
      -- `Signature.GetRecoveryId(v)`, then
      -- `RecoverAddressRaw(signature, recoveryId, message, publicKey)`.
      match recover message r s (getRecoveryId (BitVec.ofNat 64 vWord[31].toNat)).toNat with
      -- The hash of the key into the 32-byte result, with its first `addressOffset` bytes cleared.
      | some publicKey =>
        ⟨(List.replicate addressOffset 0 ++ (hash publicKey).toList.drop addressOffset).toArray⟩
      | none => ByteArray.empty
    else ByteArray.empty
  else ByteArray.empty

/-- `ECRecoverPrecompile.Run(input, spec)`. Its per-thread cache returns the result computed before
    for the same 128 bytes, so it is not part of the function, given that no caller writes to the
    returned array, which a hit returns again. -/
def run (recover : Recovery) (hash : Hashing) (input : ByteArray) : ByteArray :=
  runWords recover hash (bytesAt input 0 wordBytes) (bytesAt input wordBytes wordBytes)
    (bytesAt input (2 * wordBytes) wordBytes) (bytesAt input (3 * wordBytes) wordBytes)

/-- The bytes without their trailing zeros: `span[..(span.LastIndexOfAnyExcept(0) + 1)]`, or none
    when all are zero. -/
def stripZeros (bytes : List UInt8) : List UInt8 := (bytes.reverse.dropWhile (· == 0)).reverse

/-- `ECRecoverPrecompile.NormalizeInput`, the key of the precompile result cache: the first
    `inputLength` bytes, without their trailing zeros. -/
def normalize (input : ByteArray) : ByteArray :=
  ⟨(stripZeros (input.data.toList.take inputLength)).toArray⟩

/-! ## The cache key -/

/-- Zeros after a list do not change its bytes, read with zero past the end. -/
theorem getD_append_zeros (bytes zeros : List UInt8) (allZero : ∀ x ∈ zeros, x = 0) (i : Nat) :
    (bytes ++ zeros).getD i 0 = bytes.getD i 0 := by
  induction bytes generalizing i with
  | nil =>
    simp only [List.nil_append, List.getD_eq_getElem?_getD, List.getElem?_nil, Option.getD_none]
    cases found : zeros[i]? with
    | none => rfl
    | some x => exact allZero x (List.mem_of_getElem? found)
  | cons b bytes ih =>
    cases i with
    | zero => rfl
    | succ i => simpa only [List.cons_append, List.getD_cons_succ] using ih i

/-- Dropping trailing zeros does not change the bytes, read with zero past the end. -/
theorem getD_stripZeros (bytes : List UInt8) (i : Nat) :
    (stripZeros bytes).getD i 0 = bytes.getD i 0 := by
  have split : bytes = stripZeros bytes ++ (bytes.reverse.takeWhile (· == 0)).reverse := by
    have back := congrArg List.reverse
      (List.takeWhile_append_dropWhile (p := (· == 0)) (l := bytes.reverse))
    rw [List.reverse_append, List.reverse_reverse] at back
    exact back.symm
  have allZero : ∀ x ∈ (bytes.reverse.takeWhile (· == 0)).reverse, x = 0 := by
    intro x mem
    rw [List.mem_reverse] at mem
    simpa using List.all_eq_true.mp List.all_takeWhile x mem
  have appended := getD_append_zeros (stripZeros bytes) _ allZero i
  rw [← split] at appended
  exact appended.symm

/-- The cache key reads as the input on the bytes `Run` reads. -/
theorem byteAtOrZero_normalize (input : ByteArray) {i : Nat} (inside : i < inputLength) :
    byteAtOrZero (normalize input) i = byteAtOrZero input i := by
  rw [normalize, byteAtOrZero_mk, getD_stripZeros, byteAtOrZero_eq_getD]
  simp [List.getD_eq_getElem?_getD, inside, Array.getD_eq_getD_getElem?]

/-- `Run` on the cache key of an input is `Run` on the input, so the result cache keyed on
    `NormalizeInput` returns the result of the input it is asked about. -/
theorem run_normalize (recover : Recovery) (hash : Hashing) (input : ByteArray) :
    run recover hash (normalize input) = run recover hash input := by
  have same : ∀ start, start + wordBytes ≤ inputLength →
      bytesAt (normalize input) start wordBytes = bytesAt input start wordBytes := by
    intro start fits
    unfold bytesAt
    congr 1
    funext i
    have := i.isLt
    exact byteAtOrZero_normalize input (by omega)
  unfold run
  rw [same 0 (by decide), same wordBytes (by decide), same (2 * wordBytes) (by decide),
    same (3 * wordBytes) (by decide)]

/-! ## `v` -/

/-- `n` zero bytes read as 0. -/
theorem ofBE_replicate_zero : ∀ n : Nat, ByteOrder.ofBE (List.replicate n (0 : UInt8)) = 0
  | 0 => rfl
  | n + 1 => by
    rw [List.replicate_succ, ByteOrder.ofBE_cons, ofBE_replicate_zero n, UInt8.toNat_zero,
      Nat.zero_mul, Nat.add_zero]

/-- Bytes that read as 0 are all zero. -/
theorem eq_replicate_of_ofBE_eq_zero {l : List UInt8} (zero : ByteOrder.ofBE l = 0) :
    l = List.replicate l.length 0 := by
  have back := ByteOrder.toList_toBE_ofBE_of_length (bytes := l) (n := l.length) rfl
  rw [zero, ByteOrder.toList_toBE_zero_right] at back
  exact back.symm

/-- A word is its first 31 bytes, then its last. -/
theorem toList_split (w : Vector UInt8 32) : w.toList = w.toList.take 31 ++ [w[31]] := by
  have whole := (List.take_append_drop 31 w.toList).symm
  rw [List.drop_eq_getElem_cons (i := 31) (l := w.toList) (by simp),
    List.drop_of_length_le (i := 31 + 1) (l := w.toList) (by simp)] at whole
  simp only [Vector.getElem_toList] at whole
  exact whole

/-- A word reads as its first 31 bytes, shifted by a byte, plus its last byte. -/
theorem ofBE_word (w : Vector UInt8 32) :
    ByteOrder.ofBE w.toList = 256 * ByteOrder.ofBE (w.toList.take 31) + w[31].toNat := by
  rw [← ByteOrder.ofBE_append_singleton, ← toList_split w]

/-- A word whose first 31 bytes are zero reads as its last byte. -/
theorem ofBE_of_high_zero (w : Vector UInt8 32) (high : w.toList.take 31 = List.replicate 31 0) :
    ByteOrder.ofBE w.toList = w[31].toNat := by
  rw [ofBE_word, high, ofBE_replicate_zero, Nat.mul_zero, Nat.zero_add]

/-- A word that reads below 256 has its first 31 bytes zero. -/
theorem high_zero_of_small (w : Vector UInt8 32) (small : ByteOrder.ofBE w.toList < 256) :
    w.toList.take 31 = List.replicate 31 0 := by
  rw [ofBE_word] at small
  have zero : ByteOrder.ofBE (w.toList.take 31) = 0 := by omega
  exact (eq_replicate_of_ofBE_eq_zero zero).trans (by simp)

/-! ## The output -/

/-- The address of a key is the last 20 bytes of its Keccak-256 hash. -/
theorem address_toList (x y : Fp) :
    (address x y).toList =
      (Hash.Keccak.keccak256 (publicKeyBytes x y)).toList.drop addressOffset := by
  apply List.ext_getElem
  · simp only [Vector.length_toList, List.length_drop]
    rfl
  · intro i _ _
    simp [address]

/-- A `v` other than 27 or 28 gives the empty output. EthLib proves this as `output_of_bad_v`, in a
    module whose imports need Mathlib, which the pinned EthLib does not require. -/
theorem output_of_bad_v (message : Vector UInt8 32) {v : Nat} (r s : Nat)
    (bad : ¬(v = 27 ∨ v = 28)) : output message v r s = ByteArray.empty := by
  rw [output, dite_eq_right bad]

/-- The recovery id `RunInternal` passes for a `v` of 27 or 28 is `v - 27`. -/
theorem recoveryId_eq {v : UInt8} (accepted : v.toNat = 27 ∨ v.toNat = 28) :
    (getRecoveryId (BitVec.ofNat 64 v.toNat)).toNat =
      Fin.val (⟨v.toNat - 27, by omega⟩ : Fin 2) :=
  getRecoveryId_toNat accepted

/-- `RunInternal` on the four words is EthLib's `output` of the hash and of `v`, `r` and `s` read
    big-endian, given the contracts of its natives. -/
theorem runWords_eq {recover : Recovery} {hash : Hashing} (meets : RecoverMeets recover)
    (hashes : HashMeets hash) (message w r s : Vector UInt8 32) :
    runWords recover hash message w r s =
      output message (ByteOrder.ofBE w.toList) (ByteOrder.ofBE r.toList)
        (ByteOrder.ofBE s.toList) := by
  unfold runWords
  by_cases high : w.toList.take 31 = List.replicate 31 0
  · rw [ite_eq_left high, ofBE_of_high_zero w high]
    by_cases low : w[31].toNat = 27 ∨ w[31].toNat = 28
    · rw [ite_eq_left low, recoveryId_eq low, meets]
      unfold recoverKey output
      rw [dite_eq_left low]
      cases recovered : Ecdsa.recover message (ByteOrder.ofBE r.toList) (ByteOrder.ofBE s.toList)
          ⟨w[31].toNat - 27, by omega⟩ with
      | error e => rfl
      | ok point =>
        cases point with
        | infinity => rfl
        | affine x y =>
          show ByteArray.mk (List.replicate addressOffset 0 ++
              (hash (publicKeyBytes x y)).toList.drop addressOffset).toArray =
            ByteArray.mk (List.replicate 12 0 ++ (address x y).toList).toArray
          rw [hashes, address_toList]
    · rw [ite_eq_right low, output_of_bad_v _ _ _ low]
  · rw [ite_eq_right high, output_of_bad_v]
    intro accepted
    exact high (high_zero_of_small w (by omega))

/-- `ECRecoverPrecompile.Run` is EthLib's `compute` on every input, given the contracts of its
    natives: the output is empty unless `v` is 27 or 28, `r` and `s` are in `[1, n)` and the key
    recovers, and is then the address left-padded to 32 bytes. -/
theorem run_eq_compute {recover : Recovery} {hash : Hashing} (meets : RecoverMeets recover)
    (hashes : HashMeets hash) (input : ByteArray) : run recover hash input = compute input :=
  runWords_eq meets hashes _ _ _ _

/-- ECRECOVER in full: the call fails, out of gas, exactly when the gas given is below
    `ecrecoverGas`, as Nethermind charges `BaseGasCost` and no `DataGasCost`; otherwise it returns
    `run`, whose output is never an error. -/
theorem ecrecover_eq_run {recover : Recovery} {hash : Hashing} (meets : RecoverMeets recover)
    (hashes : HashMeets hash) (input : ByteArray) (gas : Nat) :
    ecrecover input gas =
      if gas < ecrecoverGas then .error (.outOfGas GAS_ECRECOVER gas)
      else .ok (run recover hash input) := by
  rw [run_eq_compute meets hashes]
  rfl

end ECRecoverProof
