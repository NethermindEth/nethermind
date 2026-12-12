-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Network.P2P.Subprotocols.Reader

/-!
# eth message serializers, transcribed

The deserializers of `Nethermind.Network.P2P.Subprotocols.Eth` written in Lean over EthLib's RLP
items (see `Reader.lean` for the model of `RlpReader`), with each message as a structure of its
C# field types. For each message:

- `*_eq_ok_iff` says exactly which items Nethermind reads as a message: the item Nethermind
  writes, followed by any fields that `ExitSequenceIgnoringRest` skips where the deserializer
  uses it, and within its count limit;
- `serialize_eq` says Nethermind writes EthLib's item of the message;
- `*_of_spec` says Nethermind reads every item EthLib reads as a message whose fields fit the C#
  types (`byte`, `ulong`, `UInt256`), as that message.

LeanCIL cannot extract the serializers yet, so the transcriptions are bound to the C# by reading
and by `Vectors.lean` and `Vectors.cs`.
-/

namespace WireProof
open EthLib.Base EthLib.Serialization.Rlp EthLib.Execution.Network
open EthLib.Networking.Devp2p (ForkId)

/-! ## Constants -/

/-- `NethermindSyncLimits.MaxHashesFetch`: the count limit of NewBlockHashes, GetPooledTransactions
    and GetReceipts. -/
macro "maxHashesFetch" : term => `(16384)

/-- `GetBlockBodiesMessageSerializer.MaxBodyHashesPerRequest`. -/
macro "maxBodyHashesPerRequest" : term => `(1024)

/-- `GethSyncLimits.MaxBodyFetch`: the count limit of GetBlockAccessLists. -/
macro "gethMaxBodyFetch" : term => `(128)

/-! ## Fork id -/

/-- `StatusMessageSerializer69.DecodeForkId`, and the fork id of `StatusMessageSerializer`:
    `[forkHash, next]`, and `ExitSequenceIgnoringRest` skips any further items. The C# `uint`
    fork hash is read with `DecodeUInt256(4)` and written as its 4 big-endian bytes, so it is
    modelled by those bytes. -/
def readForkId : Item → Except RlpError ForkId
  | .list (hash :: next :: _) => do return ⟨← hash.field 0, ← next.field 1⟩
  | .list items => .error (.wrongFieldCount 2 items.length)
  | .bytes _ => .error .bytesAsList

/-- The fork id's item with `extra` after its two fields. -/
def forkIdWith (id : ForkId) (extra : List Item) : Item :=
  .list ([Codec.toItem id.hash, Codec.toItem id.next] ++ extra)

theorem forkIdWith_nil (id : ForkId) : forkIdWith id [] = Codec.toItem id := rfl

theorem readForkId_forkIdWith (id : ForkId) (extra : List Item) :
    readForkId (forkIdWith id extra) = .ok id := by
  rcases id with ⟨hash, next⟩
  simp [forkIdWith, readForkId, Item.field_toItem, bind, Except.bind, pure, Except.pure]

theorem readForkId_sound {item : Item} {id : ForkId} (h : readForkId item = .ok id) :
    ∃ extra, item = forkIdWith id extra := by
  rcases item with data | items
  · simp [readForkId] at h
  rcases items with _ | ⟨a, _ | ⟨b, extra⟩⟩
  · simp [readForkId] at h
  · simp [readForkId] at h
  · simp only [readForkId] at h
    obtain ⟨x, rfl, h1⟩ := Item.field_bind_eq_ok.mp h
    obtain ⟨y, rfl, h2⟩ := Item.field_bind_eq_ok.mp h1
    cases h2
    exact ⟨extra, rfl⟩

/-! ## Status, eth/64 to eth/68 -/

/-- `StatusMessage` of `StatusMessageSerializer`, with its C# field types. -/
structure StatusMessage where
  protocolVersion : UInt8
  networkId : UInt64
  totalDifficulty : U256
  bestHash : Hash32
  genesisHash : Hash32
  forkId : Option ForkId
  deriving DecidableEq, Repr

namespace StatusMessage

/-- The items Nethermind reads as `m`: its fields, then the fork id when it has one, with
    `forkExtra` after the fork id's two fields and `extra` after it. -/
def serializeWith (m : StatusMessage) (forkExtra extra : List Item) : Item :=
  .list ([Codec.toItem m.protocolVersion, Codec.toItem m.networkId,
    Codec.toItem m.totalDifficulty, Codec.toItem m.bestHash, Codec.toItem m.genesisHash] ++
    match m.forkId with
    | none => []
    | some id => forkIdWith id forkExtra :: extra)

/-- `StatusMessageSerializer.Serialize`. -/
def serialize (m : StatusMessage) : Item := m.serializeWith [] []

/-- The message as EthLib's eth/68 Status, which needs the fork id. -/
def toSpec (m : StatusMessage) : Option Status :=
  m.forkId.map fun id => .eth68 m.protocolVersion.toNat m.networkId.toNat
    m.totalDifficulty.toNat m.bestHash m.genesisHash id

/-- Nethermind writes EthLib's item of a Status with a fork id. -/
theorem serialize_eq {m : StatusMessage} {s : Status} (h : m.toSpec = some s) :
    m.serialize = s.toItem := by
  rcases m with ⟨v, n, td, b, g, _ | id⟩
  · simp [toSpec] at h
  · simp [toSpec] at h
    subst h
    rfl

end StatusMessage

/-- `StatusMessageSerializer.Deserialize(ref RlpReader)`: five fields, then the fork id if
    `ctx.HasNext`; `ExitSequenceIgnoringRest` skips anything after it. -/
def status : Item → Except RlpError StatusMessage
  | .list [v, n, td, b, g] => do
    return ⟨← v.field 0, ← n.field 1, ← td.field 2, ← b.field 3, ← g.field 4, none⟩
  | .list (v :: n :: td :: b :: g :: f :: _) => do
    return ⟨← v.field 0, ← n.field 1, ← td.field 2, ← b.field 3, ← g.field 4,
      some (← readForkId f)⟩
  | .list items => .error (.wrongFieldCount 6 items.length)
  | .bytes _ => .error .bytesAsList

theorem status_serializeWith (m : StatusMessage) (forkExtra extra : List Item) :
    status (m.serializeWith forkExtra extra) = .ok m := by
  rcases m with ⟨v, n, td, b, g, _ | id⟩ <;>
    simp [StatusMessage.serializeWith, status, readForkId_forkIdWith, Item.field_toItem, bind,
      Except.bind, pure, Except.pure]

theorem status_sound {item : Item} {m : StatusMessage} (h : status item = .ok m) :
    ∃ forkExtra extra, item = m.serializeWith forkExtra extra := by
  rcases item with data | items
  · simp [status] at h
  rcases items with _ | ⟨v, _ | ⟨n, _ | ⟨td, _ | ⟨b, _ | ⟨g, _ | ⟨f, extra⟩⟩⟩⟩⟩⟩ <;>
    first | (simp [status] at h; done) | skip
  · simp only [status] at h
    obtain ⟨v', rfl, h1⟩ := Item.field_bind_eq_ok.mp h
    obtain ⟨n', rfl, h2⟩ := Item.field_bind_eq_ok.mp h1
    obtain ⟨td', rfl, h3⟩ := Item.field_bind_eq_ok.mp h2
    obtain ⟨b', rfl, h4⟩ := Item.field_bind_eq_ok.mp h3
    obtain ⟨g', rfl, h5⟩ := Item.field_bind_eq_ok.mp h4
    cases h5
    exact ⟨[], [], rfl⟩
  · simp only [status] at h
    obtain ⟨v', rfl, h1⟩ := Item.field_bind_eq_ok.mp h
    obtain ⟨n', rfl, h2⟩ := Item.field_bind_eq_ok.mp h1
    obtain ⟨td', rfl, h3⟩ := Item.field_bind_eq_ok.mp h2
    obtain ⟨b', rfl, h4⟩ := Item.field_bind_eq_ok.mp h3
    obtain ⟨g', rfl, h5⟩ := Item.field_bind_eq_ok.mp h4
    obtain ⟨id, hf, h6⟩ := bind_eq_ok.mp h5
    cases h6
    obtain ⟨forkExtra, rfl⟩ := readForkId_sound hf
    exact ⟨forkExtra, extra, rfl⟩

/-- Nethermind reads `m` from exactly the items it writes for `m`, with any later fields after
    the fork id's two and after the Status's six. Without a fork id it reads exactly five fields. -/
theorem status_eq_ok_iff {item : Item} {m : StatusMessage} :
    status item = .ok m ↔ ∃ forkExtra extra, item = m.serializeWith forkExtra extra :=
  ⟨status_sound, fun ⟨fe, ex, h⟩ => by rw [h]; exact status_serializeWith m fe ex⟩

/-- A Status with a fork id that Nethermind writes, EthLib reads on eth/68 as the same Status. -/
theorem spec_status {m : StatusMessage} {s : Status} (h : m.toSpec = some s) :
    Status.ofItem .eth68 m.serialize = .ok s := by
  rw [StatusMessage.serialize_eq h]
  rcases m with ⟨v, n, td, b, g, _ | id⟩
  · simp [StatusMessage.toSpec] at h
  · simp [StatusMessage.toSpec] at h
    subst h
    exact Status.ofItem_eth68 _ _ _ _ _ _

/-- Every Status EthLib reads on eth/68 whose fields fit the C# types, Nethermind reads too. -/
theorem status_of_spec {item : Item} {m : StatusMessage} {s : Status} (hs : m.toSpec = some s)
    (h : Status.ofItem .eth68 item = .ok s) : status item = .ok m := by
  obtain ⟨rfl, -⟩ := Status.ofItem_eq_ok_iff.mp h
  rw [← StatusMessage.serialize_eq hs]
  exact status_serializeWith m [] []

/-! ## Status, eth/69 on -/

/-- `StatusMessage69`, with its C# field types. -/
structure StatusMessage69 where
  protocolVersion : UInt8
  networkId : UInt64
  genesisHash : Hash32
  forkId : ForkId
  earliestBlock : UInt64
  latestBlock : UInt64
  latestBlockHash : Hash32
  deriving DecidableEq, Repr

namespace StatusMessage69

/-- The items Nethermind reads as `m`: its seven fields, with `forkExtra` after the fork id's two
    and `extra` after the seven. -/
def serializeWith (m : StatusMessage69) (forkExtra extra : List Item) : Item :=
  .list ([Codec.toItem m.protocolVersion, Codec.toItem m.networkId, Codec.toItem m.genesisHash,
    forkIdWith m.forkId forkExtra, Codec.toItem m.earliestBlock, Codec.toItem m.latestBlock,
    Codec.toItem m.latestBlockHash] ++ extra)

/-- `StatusMessageSerializer69.Serialize`. -/
def serialize (m : StatusMessage69) : Item := m.serializeWith [] []

/-- The message as EthLib's eth/69 Status. -/
def toSpec (m : StatusMessage69) : Status :=
  .eth69 m.protocolVersion.toNat m.networkId.toNat m.genesisHash m.forkId
    ⟨m.earliestBlock.toNat, m.latestBlock.toNat, m.latestBlockHash⟩

/-- Nethermind writes EthLib's item of the Status. -/
theorem serialize_eq (m : StatusMessage69) : m.serialize = m.toSpec.toItem := rfl

end StatusMessage69

/-- `StatusMessageSerializer69.Deserialize(ref RlpReader)`; `ExitSequenceIgnoringRest` skips
    anything after the seven fields. -/
def status69 : Item → Except RlpError StatusMessage69
  | .list (v :: n :: g :: f :: e :: l :: h :: _) => do
    return ⟨← v.field 0, ← n.field 1, ← g.field 2, ← readForkId f, ← e.field 4, ← l.field 5,
      ← h.field 6⟩
  | .list items => .error (.wrongFieldCount 7 items.length)
  | .bytes _ => .error .bytesAsList

theorem status69_serializeWith (m : StatusMessage69) (forkExtra extra : List Item) :
    status69 (m.serializeWith forkExtra extra) = .ok m := by
  rcases m with ⟨v, n, g, id, e, l, h⟩
  simp [StatusMessage69.serializeWith, status69, readForkId_forkIdWith, Item.field_toItem, bind,
    Except.bind, pure, Except.pure]

theorem status69_sound {item : Item} {m : StatusMessage69} (h : status69 item = .ok m) :
    ∃ forkExtra extra, item = m.serializeWith forkExtra extra := by
  rcases item with data | items
  · simp [status69] at h
  rcases items with _ | ⟨v, _ | ⟨n, _ | ⟨g, _ | ⟨f, _ | ⟨e, _ | ⟨l, _ | ⟨lh, extra⟩⟩⟩⟩⟩⟩⟩ <;>
    first | (simp [status69] at h; done) | skip
  simp only [status69] at h
  obtain ⟨v', rfl, h1⟩ := Item.field_bind_eq_ok.mp h
  obtain ⟨n', rfl, h2⟩ := Item.field_bind_eq_ok.mp h1
  obtain ⟨g', rfl, h3⟩ := Item.field_bind_eq_ok.mp h2
  obtain ⟨id, hf, h4⟩ := bind_eq_ok.mp h3
  obtain ⟨e', rfl, h5⟩ := Item.field_bind_eq_ok.mp h4
  obtain ⟨l', rfl, h6⟩ := Item.field_bind_eq_ok.mp h5
  obtain ⟨lh', rfl, h7⟩ := Item.field_bind_eq_ok.mp h6
  cases h7
  obtain ⟨forkExtra, rfl⟩ := readForkId_sound hf
  exact ⟨forkExtra, extra, rfl⟩

/-- Nethermind reads `m` from exactly the items it writes for `m`, with any later fields after
    the fork id's two and after the Status's seven. -/
theorem status69_eq_ok_iff {item : Item} {m : StatusMessage69} :
    status69 item = .ok m ↔ ∃ forkExtra extra, item = m.serializeWith forkExtra extra :=
  ⟨status69_sound, fun ⟨fe, ex, h⟩ => by rw [h]; exact status69_serializeWith m fe ex⟩

/-- A Status Nethermind writes, EthLib reads from eth/69 on as the same Status. -/
theorem spec_status69 {version : EthVersion} (hv : version ≠ .eth68) (m : StatusMessage69) :
    Status.ofItem version m.serialize = .ok m.toSpec := by
  rw [StatusMessage69.serialize_eq]
  exact Status.ofItem_eth69 hv _ _ _ _ _

/-- Every Status EthLib reads from eth/69 on whose fields fit the C# types, Nethermind reads too. -/
theorem status69_of_spec {version : EthVersion} {item : Item} {m : StatusMessage69}
    (h : Status.ofItem version item = .ok m.toSpec) : status69 item = .ok m := by
  obtain ⟨rfl, -⟩ := Status.ofItem_eq_ok_iff.mp h
  rw [← StatusMessage69.serialize_eq]
  exact status69_serializeWith m [] []

/-! ## BlockRangeUpdate -/

/-- `BlockRangeUpdateMessage`, with its C# field types. -/
structure BlockRangeUpdateMessage where
  earliestBlock : UInt64
  latestBlock : UInt64
  latestBlockHash : Hash32
  deriving DecidableEq, Repr

namespace BlockRangeUpdateMessage

/-- The items Nethermind reads as `m`: its three fields, then `extra`. -/
def serializeWith (m : BlockRangeUpdateMessage) (extra : List Item) : Item :=
  .list ([Codec.toItem m.earliestBlock, Codec.toItem m.latestBlock,
    Codec.toItem m.latestBlockHash] ++ extra)

/-- `BlockRangeUpdateMessageSerializer.Serialize`. -/
def serialize (m : BlockRangeUpdateMessage) : Item := m.serializeWith []

/-- The message as EthLib's range. -/
def toSpec (m : BlockRangeUpdateMessage) : BlockRange :=
  ⟨m.earliestBlock.toNat, m.latestBlock.toNat, m.latestBlockHash⟩

/-- Nethermind writes EthLib's item of the range. -/
theorem serialize_eq (m : BlockRangeUpdateMessage) : m.serialize = Codec.toItem m.toSpec := rfl

end BlockRangeUpdateMessage

/-- `BlockRangeUpdateMessageSerializer.Deserialize(ref RlpReader)`; `ExitSequenceIgnoringRest`
    skips anything after the three fields. -/
def blockRangeUpdate : Item → Except RlpError BlockRangeUpdateMessage
  | .list (e :: l :: h :: _) => do return ⟨← e.field 0, ← l.field 1, ← h.field 2⟩
  | .list items => .error (.wrongFieldCount 3 items.length)
  | .bytes _ => .error .bytesAsList

theorem blockRangeUpdate_serializeWith (m : BlockRangeUpdateMessage) (extra : List Item) :
    blockRangeUpdate (m.serializeWith extra) = .ok m := by
  rcases m with ⟨e, l, h⟩
  simp [BlockRangeUpdateMessage.serializeWith, blockRangeUpdate, Item.field_toItem, bind,
    Except.bind, pure, Except.pure]

/-- Nethermind reads `m` from exactly the items it writes for `m`, with any later fields. -/
theorem blockRangeUpdate_eq_ok_iff {item : Item} {m : BlockRangeUpdateMessage} :
    blockRangeUpdate item = .ok m ↔ ∃ extra, item = m.serializeWith extra := by
  constructor
  · intro h
    rcases item with data | items
    · simp [blockRangeUpdate] at h
    rcases items with _ | ⟨e, _ | ⟨l, _ | ⟨lh, extra⟩⟩⟩ <;>
      first | (simp [blockRangeUpdate] at h; done) | skip
    simp only [blockRangeUpdate] at h
    obtain ⟨e', rfl, h1⟩ := Item.field_bind_eq_ok.mp h
    obtain ⟨l', rfl, h2⟩ := Item.field_bind_eq_ok.mp h1
    obtain ⟨lh', rfl, h3⟩ := Item.field_bind_eq_ok.mp h2
    cases h3
    exact ⟨extra, rfl⟩
  · rintro ⟨extra, rfl⟩
    exact blockRangeUpdate_serializeWith m extra

/-- Every range EthLib reads whose block numbers fit a `ulong`, Nethermind reads too. -/
theorem blockRangeUpdate_of_spec {item : Item} {m : BlockRangeUpdateMessage}
    (h : Codec.ofItem item = .ok m.toSpec) : blockRangeUpdate item = .ok m := by
  have he : Codec.toItem m.toSpec = item := Codec.ofItem_eq_ok_iff.mp h
  rw [← he, ← BlockRangeUpdateMessage.serialize_eq]
  exact blockRangeUpdate_serializeWith m []

/-! ## NewBlockHashes -/

/-- An entry of `NewBlockHashesMessageSerializer.Deserialize`: `EnterSequence`, `DecodeKeccak`,
    `DecodeULong`, `ExitSequence`. -/
def readAnnouncement : Item → Except RlpError (Hash32 × UInt64)
  | .list [h, n] => do return (← h.field 0, ← n.field 1)
  | .list items => .error (.wrongFieldCount 2 items.length)
  | .bytes _ => .error .bytesAsList

/-- The item `NewBlockHashesMessageSerializer.Serialize` writes for an entry. -/
def announcementItem (a : Hash32 × UInt64) : Item := .list [Codec.toItem a.1, Codec.toItem a.2]

theorem reads_announcement : Reads readAnnouncement announcementItem := by
  intro item x
  constructor
  · intro h
    rcases item with data | items
    · simp [readAnnouncement] at h
    rcases items with _ | ⟨a, _ | ⟨b, _ | ⟨c, rest⟩⟩⟩
    · simp [readAnnouncement] at h
    · simp [readAnnouncement] at h
    · simp only [readAnnouncement] at h
      obtain ⟨hh, rfl, h1⟩ := Item.field_bind_eq_ok.mp h
      obtain ⟨nn, rfl, h2⟩ := Item.field_bind_eq_ok.mp h1
      cases h2
      rfl
    · simp [readAnnouncement] at h
  · rintro rfl
    rcases x with ⟨hh, nn⟩
    simp [announcementItem, readAnnouncement, Item.field_toItem, bind, Except.bind, pure,
      Except.pure]

/-- `NewBlockHashesMessageSerializer.Deserialize(ref RlpReader)`: `DecodeNonNullArray` with the
    limit `MaxHashesFetch`. -/
def newBlockHashes : Item → Except ReadError (List (Hash32 × UInt64)) :=
  listOf maxHashesFetch readAnnouncement

/-- EthLib's codec of an announcement is lawful. EthLib proves it in
    `EthLib.Execution.Proofs.Network.Blocks`, which does not build at the pinned EthLib on Lean 4.35. -/
instance : LawfulCodec BlockAnnouncement where
  ofItem_toItem a := by
    show BlockAnnouncement.ofItem (BlockAnnouncement.toItem a) = _
    simp_fixed_list_roundtrip BlockAnnouncement.ofItem BlockAnnouncement.toItem
  toItem_of_ofItem {item a} h := by
    change BlockAnnouncement.ofItem item = .ok a at h
    obtain ⟨items, rfl, hlen, hrest⟩ := Item.fields_bind_eq_ok.mp h
    rcases items with _ | ⟨x, _ | ⟨y, _ | ⟨_, _⟩⟩⟩ <;> simp at hlen
    obtain ⟨u, rfl, h1⟩ := Item.field_bind_eq_ok.mp hrest
    obtain ⟨v, rfl, h2⟩ := Item.field_bind_eq_ok.mp h1
    cases h2
    rfl

/-- An entry as EthLib's announcement. -/
def toAnnouncement (a : Hash32 × UInt64) : BlockAnnouncement := ⟨a.1, a.2.toNat⟩

/-- Nethermind writes EthLib's item of the announcements. -/
theorem announcements_eq (xs : List (Hash32 × UInt64)) :
    Codec.toItem (xs.map toAnnouncement) = Item.list (xs.map announcementItem) := by
  show Item.list ((xs.map toAnnouncement).map Codec.toItem) = _
  rw [List.map_map]
  rfl

/-- Nethermind reads exactly EthLib's NewBlockHashes data whose block numbers fit a `ulong`, with
    at most `MaxHashesFetch` entries. -/
theorem newBlockHashes_eq_ok_iff {item : Item} {xs : List (Hash32 × UInt64)} :
    newBlockHashes item = .ok xs ↔
      Codec.ofItem item = .ok (xs.map toAnnouncement) ∧ xs.length ≤ maxHashesFetch := by
  rw [Codec.ofItem_eq_ok_iff, announcements_eq]
  constructor
  · intro h
    obtain ⟨h1, h2⟩ := (listOf_eq_ok_iff reads_announcement).mp h
    exact ⟨h1.symm, h2⟩
  · rintro ⟨h1, h2⟩
    exact (listOf_eq_ok_iff reads_announcement).mpr ⟨h1.symm, h2⟩

/-! ## Requests of hashes, in the envelope of eth/66 -/

/-- A request of eth/66 on: the envelope `[request-id, [hash, ...]]`, read by
    `Eth66MessageSerializer` or `Eth66SerializerBase`, with at most `limit` hashes. -/
theorem request_hashList_eq_ok_iff {limit : Nat} {item : Item} {i : UInt64}
    {hashes : List Hash32} :
    request (hashList limit) item = .ok (i, hashes) ↔
      Message.readEnvelope item = .ok (i, hashes) ∧ hashes.length ≤ limit := by
  rw [request_eq_ok_iff, readEnvelope_eq_ok_iff]
  simp only [hashList_eq_ok_iff, Message.envelope]
  constructor
  · rintro ⟨p, rfl, rfl, hl⟩
    exact ⟨rfl, hl⟩
  · rintro ⟨rfl, hl⟩
    exact ⟨_, rfl, rfl, hl⟩

/-- A request with more than `limit` hashes is rejected by the count, before any hash is read. -/
theorem request_hashList_over_limit {limit : Nat} (i : Item) {items : List Item}
    (h : limit < items.length) (x : UInt64 × List Hash32) :
    request (hashList limit) (.list [i, .list items]) ≠ .ok x := by
  intro hx
  rcases x with ⟨r, hashes⟩
  obtain ⟨p, hp, hh⟩ := request_eq_ok_iff.mp hx
  simp only [Item.list.injEq, List.cons.injEq, and_true] at hp
  obtain ⟨-, rfl⟩ := hp
  unfold hashList at hh
  rw [listOf_over_limit _ h] at hh
  cases hh

/-- `GetBlockBodiesMessageSerializer` of eth/66 (0x05). -/
def getBlockBodies : Item → Except ReadError (UInt64 × List Hash32) :=
  request (hashList maxBodyHashesPerRequest)

/-- `GetPooledTransactionsMessageSerializer` of eth/66 (0x09). -/
def getPooledTransactions : Item → Except ReadError (UInt64 × List Hash32) :=
  request (hashList maxHashesFetch)

/-- `GetReceiptsMessageSerializer` of eth/66 (0x0f), as eth/66 to eth/69 send it. -/
def getReceipts : Item → Except ReadError (UInt64 × List Hash32) :=
  request (hashList maxHashesFetch)

/-- `GetBlockAccessListsMessageSerializer` of eth/71 (0x12). -/
def getBlockAccessLists : Item → Except ReadError (UInt64 × List Hash32) :=
  request (hashList gethMaxBodyFetch)

theorem getBlockBodies_eq_ok_iff {item : Item} {i : UInt64} {hashes : List Hash32} :
    getBlockBodies item = .ok (i, hashes) ↔
      Message.readEnvelope item = .ok (i, hashes) ∧ hashes.length ≤ maxBodyHashesPerRequest :=
  request_hashList_eq_ok_iff

theorem getPooledTransactions_eq_ok_iff {item : Item} {i : UInt64} {hashes : List Hash32} :
    getPooledTransactions item = .ok (i, hashes) ↔
      Message.readEnvelope item = .ok (i, hashes) ∧ hashes.length ≤ maxHashesFetch :=
  request_hashList_eq_ok_iff

theorem getReceipts_eq_ok_iff {item : Item} {i : UInt64} {hashes : List Hash32} :
    getReceipts item = .ok (i, hashes) ↔
      Message.readEnvelope item = .ok (i, hashes) ∧ hashes.length ≤ maxHashesFetch :=
  request_hashList_eq_ok_iff

theorem getBlockAccessLists_eq_ok_iff {item : Item} {i : UInt64} {hashes : List Hash32} :
    getBlockAccessLists item = .ok (i, hashes) ↔
      Message.readEnvelope item = .ok (i, hashes) ∧ hashes.length ≤ gethMaxBodyFetch :=
  request_hashList_eq_ok_iff

/-- The item the eth/66 serializers write for a request of hashes: EthLib's envelope. -/
def serializeRequest (i : UInt64) (hashes : List Hash32) : Item :=
  .list [Codec.toItem i, Codec.toItem hashes]

theorem serializeRequest_eq (i : UInt64) (hashes : List Hash32) :
    serializeRequest i hashes = Message.envelope i (Codec.toItem hashes) := rfl

/-- A request Nethermind writes with at most `limit` hashes, it reads back. -/
theorem request_hashList_serialize {limit : Nat} (i : UInt64) {hashes : List Hash32}
    (h : hashes.length ≤ limit) :
    request (hashList limit) (serializeRequest i hashes) = .ok (i, hashes) :=
  request_hashList_eq_ok_iff.mpr ⟨envelope_readEnvelope i hashes, h⟩

end WireProof
