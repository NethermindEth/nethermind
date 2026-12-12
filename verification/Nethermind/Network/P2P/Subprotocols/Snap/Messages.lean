-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Network.P2P.Subprotocols.Reader

/-!
# The snap account range request, transcribed

`GetAccountRangeMessageSerializer` (snap/1 and snap/2, message 0x00) written in Lean over EthLib's
RLP items, as `Eth/Messages.lean` does for eth.
-/

namespace WireProof
open EthLib.Base EthLib.Serialization.Rlp EthLib.Execution.Network

/-! ## Constants -/

/-- `Keccak.MaxValue`: the limit `Serialize` writes for a range without one. -/
macro "maxHash" : term => `(Vector.replicate 32 (0xff : UInt8))

/-- The response budget `Serialize` writes for a `ResponseBytes` of 0. -/
macro "defaultResponseBytes" : term => `(1000000)

/-- The message ID of GetAccountRange, EthLib's `SnapMessage.id` of the request. -/
macro "getAccountRangeId" : term => `(0x00)

/-! ## GetAccountRange -/

/-- `GetAccountRangeMessage`, with its C# field types: `RequestId` and `ResponseBytes` are `long`,
    modelled by their 64 bits as `DecodeLong` and `Encode(long)` read and write them, and
    `AccountRange` holds the three hashes, its `LimitHash` optional. -/
structure GetAccountRangeMessage where
  requestId : UInt64
  rootHash : Hash32
  startingHash : Hash32
  limitHash : Option Hash32
  responseBytes : UInt64
  deriving DecidableEq, Repr

namespace GetAccountRangeMessage

/-- `LimitHash ?? Keccak.MaxValue`, the limit `Serialize` writes. -/
def wireLimit (m : GetAccountRangeMessage) : Hash32 := m.limitHash.getD maxHash

/-- `ResponseBytes == 0 ? 1_000_000 : ResponseBytes`, the budget `Serialize` writes. -/
def wireBytes (m : GetAccountRangeMessage) : UInt64 :=
  if m.responseBytes = 0 then defaultResponseBytes else m.responseBytes

/-- The items Nethermind reads as a message with the limit `limit` and the budget `bytes`: the five
    fields, then `extra`. -/
def fieldsWith (requestId : UInt64) (root start limit : Hash32) (bytes : UInt64)
    (extra : List Item) : Item :=
  .list ([Codec.toItem requestId, Codec.toItem root, Codec.toItem start, Codec.toItem limit,
    Codec.toItem bytes] ++ extra)

/-- `GetAccountRangeMessageSerializer.Serialize`, within `SnapSerializerBase.Serialize`. -/
def serialize (m : GetAccountRangeMessage) : Item :=
  fieldsWith m.requestId m.rootHash m.startingHash m.wireLimit m.wireBytes []

/-- The message `Serialize` writes, as EthLib's request. -/
def toSpec (m : GetAccountRangeMessage) : SnapMessage :=
  .getAccountRange m.requestId m.rootHash m.startingHash m.wireLimit m.wireBytes.toNat

/-- Nethermind writes EthLib's item of the request. -/
theorem serialize_eq (m : GetAccountRangeMessage) : m.serialize = m.toSpec.toItem := rfl

/-- The message `Deserialize` reads back from `Serialize`: the two defaults written out. -/
def normalize (m : GetAccountRangeMessage) : GetAccountRangeMessage :=
  { m with limitHash := some m.wireLimit, responseBytes := m.wireBytes }

end GetAccountRangeMessage

/-- `GetAccountRangeMessageSerializer.Deserialize(ref RlpReader)`, within
    `SnapSerializerBase.Deserialize`; `ExitSequenceIgnoringRest` skips anything after the five
    fields. -/
def getAccountRange : Item → Except RlpError GetAccountRangeMessage
  | .list (i :: r :: s :: l :: b :: _) => do
    return ⟨← i.field 0, ← r.field 1, ← s.field 2, some (← l.field 3), ← b.field 4⟩
  | .list items => .error (.wrongFieldCount 5 items.length)
  | .bytes _ => .error .bytesAsList

theorem getAccountRange_fieldsWith (i : UInt64) (r s l : Hash32) (b : UInt64)
    (extra : List Item) :
    getAccountRange (GetAccountRangeMessage.fieldsWith i r s l b extra) =
      .ok ⟨i, r, s, some l, b⟩ := by
  simp [GetAccountRangeMessage.fieldsWith, getAccountRange, Item.field_toItem, bind, Except.bind,
    pure, Except.pure]

/-- Nethermind reads `m` from exactly the items of its five fields with any later fields; it always
    reads a limit. -/
theorem getAccountRange_eq_ok_iff {item : Item} {m : GetAccountRangeMessage} :
    getAccountRange item = .ok m ↔
      ∃ l extra, m.limitHash = some l ∧
        item = GetAccountRangeMessage.fieldsWith m.requestId m.rootHash m.startingHash l
          m.responseBytes extra := by
  constructor
  · intro h
    rcases item with data | items
    · simp [getAccountRange] at h
    rcases items with _ | ⟨i, _ | ⟨r, _ | ⟨s, _ | ⟨l, _ | ⟨b, extra⟩⟩⟩⟩⟩ <;>
      first | (simp [getAccountRange] at h; done) | skip
    simp only [getAccountRange] at h
    obtain ⟨i', rfl, h1⟩ := Item.field_bind_eq_ok.mp h
    obtain ⟨r', rfl, h2⟩ := Item.field_bind_eq_ok.mp h1
    obtain ⟨s', rfl, h3⟩ := Item.field_bind_eq_ok.mp h2
    obtain ⟨l', rfl, h4⟩ := Item.field_bind_eq_ok.mp h3
    obtain ⟨b', rfl, h5⟩ := Item.field_bind_eq_ok.mp h4
    cases h5
    exact ⟨l', extra, rfl, rfl⟩
  · rintro ⟨l, extra, hl, rfl⟩
    rcases m with ⟨i, r, s, _ | l', b⟩
    · simp at hl
    · simp only [Option.some.injEq] at hl
      subst hl
      exact getAccountRange_fieldsWith _ _ _ _ _ extra

/-- What Nethermind writes, it reads back with the defaults written out. -/
theorem getAccountRange_serialize (m : GetAccountRangeMessage) :
    getAccountRange m.serialize = .ok m.normalize :=
  getAccountRange_fieldsWith _ _ _ _ _ []

/-- EthLib reads its item of a GetAccountRange back on either snap version. EthLib proves this as
    `SnapMessage.ofItem_toItem`, in a module that does not build at the pinned EthLib on Lean 4.35. -/
theorem ofItem_getAccountRange (version : SnapVersion) (i : UInt64) (r s l : Hash32) (b : Nat)
    (data : ByteArray) :
    SnapMessage.ofItem version getAccountRangeId (SnapMessage.getAccountRange i r s l b).toItem
      data = .ok (.getAccountRange i r s l b) := by
  cases version <;>
    simp [SnapMessage.ofItem, SnapMessage.usesId, SnapMessage.toItem, Item.toItems,
      Item.field_toItem, bind, Except.bind, pure, Except.pure, Except.mapError]

/-- A request Nethermind writes, EthLib reads on either snap version as the same request. -/
theorem spec_getAccountRange (version : SnapVersion) (m : GetAccountRangeMessage)
    (data : ByteArray) :
    SnapMessage.ofItem version getAccountRangeId m.serialize data = .ok m.toSpec := by
  rw [GetAccountRangeMessage.serialize_eq]
  exact ofItem_getAccountRange version m.requestId m.rootHash m.startingHash m.wireLimit
    m.wireBytes.toNat data

/-- Nethermind reads the item of every GetAccountRange of EthLib whose budget fits 64 bits, as the
    same request. EthLib's `SnapMessage.ofItem_eq_ok_iff`, that this item is the only one it reads
    as the request, is in `EthLib.Execution.Proofs.Network.Snap`, which does not build at the pinned
    EthLib on Lean 4.35. -/
theorem getAccountRange_spec_toItem (i : UInt64) (r s l : Hash32) (b : UInt64) :
    getAccountRange (SnapMessage.getAccountRange i r s l b.toNat).toItem =
      .ok ⟨i, r, s, some l, b⟩ :=
  getAccountRange_fieldsWith i r s l b []

end WireProof
