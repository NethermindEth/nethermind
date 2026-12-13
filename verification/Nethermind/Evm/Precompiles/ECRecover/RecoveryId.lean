-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

/-!
# `Signature.GetRecoveryId`, as words

`Nethermind.Core.Crypto.Signature.GetRecoveryId(ulong v)` over the word of `v`. The gate
`GetRecoveryId-scalar` proves that the compiled method computes `getRecoveryId`. ECRECOVER calls it
only with a `v` of 27 or 28, where it is `v - 27` (`getRecoveryId_toNat`).

This module imports no spec, so the gate builds without EthLib.
-/

namespace ECRecoverProof

/-- `Signature.VOffset`: a `v` of 27 or 28 is the recovery id plus this. -/
macro "vOffset" : term => `(27)

/-- `Signature.GetRecoveryId(ulong v)`: `v - vOffset` when `v ≤ vOffset + 1`, else the EIP-155
    parity `1 - v % 2`, in `ulong` arithmetic, which wraps, then cut to a byte (`conv.u1`). -/
def getRecoveryId (v : BitVec 64) : BitVec 32 :=
  if v ≤ BitVec.ofNat 64 (vOffset + 1) then
    ((v - BitVec.ofNat 64 vOffset).setWidth 8).zeroExtend 32
  else ((1#64 - v % 2#64).setWidth 8).zeroExtend 32

/-- A `v` of 27 or 28 gives the recovery id `v - 27`. -/
theorem getRecoveryId_toNat {v : Nat} (accepted : v = 27 ∨ v = 28) :
    (getRecoveryId (BitVec.ofNat 64 v)).toNat = v - 27 := by
  rcases accepted with rfl | rfl <;> first | rfl | decide

end ECRecoverProof
