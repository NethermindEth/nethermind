-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Networking.Enr.Record

/-!
# The ENR size limit, transcribed

`NodeRecordSigner.DeserializeCore` (`Nethermind.Network.Enr/NodeRecordSigner.cs`) rejects a record
when `recordRlpLength > 300`, where `recordRlpLength` is the length of the whole record item,
prefix included, as `RlpReader.EnterSequence` gives it. Only checks that the item fits
(`NextItemFits`), is a list (`IsNextSequence`) and is not empty (`fields.HasNext`) come before; they
only add rejections. `recordTooLarge` is that check on the bytes of the item, and
`decode_tooLarge` and `decode_ok_size` relate it to EthLib's `Enr.decode`.
-/

namespace DiscoveryProof
open EthLib.Networking.Enr

/-- EIP-778's limit on an encoded record, in bytes. -/
macro "maxRecordSize" : term => `(300)

theorem maxRecordSize_eq : maxRecordSize = MAX_RECORD_SIZE := rfl

/-- `recordRlpLength > 300` on the bytes of the record item. -/
def recordTooLarge (record : ByteArray) : Bool := maxRecordSize < record.size

/-- A record that the check rejects, EthLib rejects for its size. -/
theorem decode_tooLarge {record : ByteArray} (rejected : recordTooLarge record = true) :
    decode record = .error (.tooLarge record.size) := by
  have big : MAX_RECORD_SIZE < record.size := by
    unfold recordTooLarge at rejected; unfold MAX_RECORD_SIZE; simpa using rejected
  unfold decode
  try dsimp only
  split
  · rfl
  · contradiction

/-- A record that EthLib decodes passes the check. -/
theorem decode_ok_size {record : ByteArray} {enr : Enr} (decoded : decode record = .ok enr) :
    recordTooLarge record = false := by
  cases rejected : recordTooLarge record
  · rfl
  · rw [decode_tooLarge rejected] at decoded
    cases decoded

end DiscoveryProof
