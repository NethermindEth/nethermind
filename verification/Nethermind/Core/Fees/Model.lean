-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Base.Proofs.Uint64
import EthLib.Base.GasLimit
import EthLib.Execution.Transactions.BlobGas

/-!
# Fee helpers, as words

The admitted helpers on the fee paths, written over the words they compute with. Each gate proves
that the compiled method computes the function of the same name here; the theorems below relate
these functions to EthLib.
-/

namespace FeesProof
open EthLib.Base EthLib.Execution.Fees.BlobBaseFee

/-- `UInt64Extensions.SaturatingSub(ulong, ulong)`: `a - b` when `a > b`, otherwise 0. -/
def saturatingSub (a b : BitVec 64) : BitVec 64 := if b < a then a - b else 0#64

/-- `BlobGasCalculator.CalculateBlobGas(ulong)`: the blob count times `GAS_PER_BLOB`, as `ulong`
    multiplication, which wraps. -/
def calculateBlobGas (blobCount : BitVec 64) : BitVec 64 := blobCount * 131072#64

/-- `BlobGasCalculator.CalculateBlobGas(int)`: the count sign-extended to `ulong`, then
    `CalculateBlobGas(ulong)`. -/
def calculateBlobGasInt (blobCount : BitVec 32) : BitVec 64 := calculateBlobGas (blobCount.signExtend 64)

/-- `SaturatingSub` is the difference on `Nat`, which stops at 0. -/
theorem saturatingSub_toNat (a b : BitVec 64) : (saturatingSub a b).toNat = a.toNat - b.toNat := by
  unfold saturatingSub
  split <;> bv_omega

/-- `SaturatingSub` is EthLib's `Uint64.saturatingSub`. -/
theorem saturatingSub_eq (a b : BitVec 64) :
    (saturatingSub a b).toNat = (Uint64.saturatingSub (UInt64.ofBitVec a) (UInt64.ofBitVec b)).toNat := by
  rw [saturatingSub_toNat, Uint64.toNat_saturatingSub, UInt64.toNat_ofBitVec, UInt64.toNat_ofBitVec]

/-- The step of the gas limit toward a target that `TargetAdjustedGasLimitCalculator` takes,
    `(parent / 1024).SaturatingSub(1)`, is the step of EthLib's `gasLimitToward`. -/
theorem saturatingSub_step (parentGasLimit : BitVec 64) :
    (saturatingSub (parentGasLimit / 1024#64) 1#64).toNat = parentGasLimit.toNat / 1024 - 1 := by
  rw [saturatingSub_toNat, BitVec.toNat_udiv]
  have divisor : (1024#64).toNat = 1024 := rfl
  have one : (1#64).toNat = 1 := rfl
  rw [divisor, one]

/-- `CalculateBlobGas(ulong)` is `GAS_PER_BLOB` times the count, modulo 2^64. -/
theorem calculateBlobGas_toNat (blobCount : BitVec 64) :
    (calculateBlobGas blobCount).toNat = GAS_PER_BLOB * blobCount.toNat % 2 ^ 64 := by
  unfold calculateBlobGas GAS_PER_BLOB
  have factor : (131072#64).toNat = 131072 := rfl
  rw [BitVec.toNat_mul, factor]
  omega

/-- Below 2^47 blobs, `CalculateBlobGas(ulong)` is EthLib's blob gas of a blob transaction with
    that many versioned hashes. -/
theorem calculateBlobGas_blob (tx : EthLib.Execution.Transactions.BlobTransaction)
    (few : tx.blobVersionedHashes.length < 2 ^ 47) :
    (calculateBlobGas (BitVec.ofNat 64 tx.blobVersionedHashes.length)).toNat =
      calculateTotalBlobGas (.blob tx) := by
  rw [calculateBlobGas_toNat, BitVec.toNat_ofNat]
  show GAS_PER_BLOB * (tx.blobVersionedHashes.length % 2 ^ 64) % 2 ^ 64 =
    GAS_PER_BLOB * tx.blobVersionedHashes.length
  unfold GAS_PER_BLOB
  omega

/-- A count that is not negative is sign-extended to itself. -/
theorem signExtend_toNat {blobCount : BitVec 32} (nonnegative : blobCount.msb = false) :
    (blobCount.signExtend 64).toNat = blobCount.toNat := by
  rw [BitVec.signExtend_eq_setWidth_of_msb_false nonnegative, BitVec.toNat_setWidth]
  have := blobCount.isLt
  omega

/-- For a count that is not negative, `CalculateBlobGas(int)` is `GAS_PER_BLOB` times the count,
    which no `int` makes wrap. -/
theorem calculateBlobGasInt_toNat {blobCount : BitVec 32} (nonnegative : blobCount.msb = false) :
    (calculateBlobGasInt blobCount).toNat = GAS_PER_BLOB * blobCount.toNat := by
  unfold calculateBlobGasInt
  rw [calculateBlobGas_toNat, signExtend_toNat nonnegative]
  have := blobCount.isLt
  unfold GAS_PER_BLOB
  omega

/-- `calculateBlobGas_blob` holds for a count of 6 blobs. -/
example : (6 : Nat) < 2 ^ 47 := by decide

/-- `calculateBlobGasInt_toNat` holds for a count of 6 blobs. -/
example : (6#32).msb = false := by decide

end FeesProof
