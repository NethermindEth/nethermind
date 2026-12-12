-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Network.Message
import EthLib.Execution.Proofs.Network.Status
import EthLib.Serialization.Proofs.Rlp.Codec
import EthLib.Serialization.Proofs.Rlp.RoundTrip

/-!
# The deserializers' reads, at the level of RLP items

The eth and snap deserializers read their input with `FluentRlp.RlpReader` and the extensions in
`Nethermind.Serialization.Rlp.RlpReaderExtensions`. LeanCIL cannot extract them yet, so the
transcriptions in `Eth/Messages.lean` and `Snap/Messages.lean` read EthLib's RLP items instead of
bytes. Each primitive of the reader is modelled by the EthLib codec that accepts the same items:

| C# | Model |
| --- | --- |
| `RlpReader.EnterSequence` | a `.list` item; a byte string is rejected |
| `DecodeByte` | `Codec UInt8`: a canonical scalar of at most one byte |
| `DecodeULong`, `DecodeLong` | `Codec UInt64`: a canonical scalar of at most 8 bytes (`DecodeLong` keeps its bits) |
| `DecodeUInt256()` | `Codec U256`: a canonical scalar of at most 32 bytes |
| `DecodeUInt256(4)` | `Codec (Vector UInt8 4)`: exactly 4 bytes, leading zeros allowed |
| `DecodeKeccak`, `DecodeValueKeccakNonNull` | `Codec Hash32`: exactly 32 bytes |
| `ExitSequence`, `CheckEnd` | no item may follow |
| `ExitSequenceIgnoringRest` | any items may follow; on bytes, only their headers are read |
| `CountItems(limit)` | `listOf`: more than `limit` items are rejected before any is read |

The model rejects with `ReadError`, which stands for the `RlpReaderException` (`rlp`) and
`RlpLimitException` (`limit`) the deserializers throw; which exception and message is not modelled.
-/

namespace WireProof
open EthLib.Base EthLib.Serialization.Rlp EthLib.Execution.Network

/-- Why a deserializer rejects its input: `rlp` for an `RlpReaderException`, `limit` for the
    `RlpLimitException` of `CountItems` when a sequence holds more than `limit` items. -/
inductive ReadError where
  | rlp (error : RlpError)
  | limit (count limit : Nat)
  deriving DecidableEq, Repr

/-! ## Except -/

theorem bind_eq_ok {ε α β : Type} {x : Except ε α} {f : α → Except ε β} {b : β} :
    (x >>= f) = .ok b ↔ ∃ a, x = .ok a ∧ f a = .ok b := by
  cases x <;> simp [bind, Except.bind]

theorem mapError_eq_ok {ε ε' α : Type} {x : Except ε α} {f : ε → ε'} {a : α} :
    x.mapError f = .ok a ↔ x = .ok a := by
  cases x <;> simp [Except.mapError]

/-! ## Sequences with a count limit -/

/-- `RlpReaderExtensions.DecodeNonNullArray` and `DecodeNonNullArrayPoolList` with a limit:
    `EnterSequence`, then `CountItems(limit)`, which throws `RlpLimitException` when the
    sequence holds more than `limit` items, before the array of `count` elements is allocated;
    then each item with `elem`. -/
def listOf {α : Type} (limit : Nat) (elem : Item → Except RlpError α) :
    Item → Except ReadError (List α)
  | .list items =>
    if limit < items.length then .error (.limit items.length limit)
    else (items.mapM elem).mapError .rlp
  | .bytes _ => .error (.rlp .bytesAsList)

/-- An element reader that accepts exactly the items `enc` writes. -/
def Reads {α : Type} (elem : Item → Except RlpError α) (enc : α → Item) : Prop :=
  ∀ item x, elem item = .ok x ↔ item = enc x

theorem mapM_eq_ok_iff_reads {α : Type} {elem : Item → Except RlpError α} {enc : α → Item}
    (helem : Reads elem enc) :
    ∀ (items : List Item) (xs : List α), items.mapM elem = .ok xs ↔ items = xs.map enc
  | [], xs => by cases xs <;> simp [List.mapM_nil, pure, Except.pure]
  | item :: items, xs => by
    simp only [List.mapM_cons, bind_eq_ok]
    constructor
    · rintro ⟨b, hb, bs, hbs, he⟩
      simp only [pure, Except.pure, Except.ok.injEq] at he
      subst he
      rw [(helem _ _).mp hb, (mapM_eq_ok_iff_reads helem items bs).mp hbs]
      rfl
    · intro he
      cases xs with
      | nil => simp at he
      | cons x xs =>
        simp only [List.map_cons, List.cons.injEq] at he
        obtain ⟨rfl, rfl⟩ := he
        exact ⟨x, (helem _ _).mpr rfl, xs, (mapM_eq_ok_iff_reads helem _ xs).mpr rfl, rfl⟩

theorem length_mapM {α : Type} {f : Item → Except RlpError α} :
    ∀ (items : List Item) (xs : List α), items.mapM f = .ok xs → xs.length = items.length
  | [], xs, h => by
    cases xs with
    | nil => rfl
    | cons x xs => simp [List.mapM_nil, pure, Except.pure] at h
  | item :: items, xs, h => by
    simp only [List.mapM_cons, bind_eq_ok] at h
    obtain ⟨b, -, bs, hbs, he⟩ := h
    simp only [pure, Except.pure, Except.ok.injEq] at he
    subst he
    simp [length_mapM items bs hbs]

/-- A limited sequence reads exactly the lists of at most `limit` items that `enc` writes. -/
theorem listOf_eq_ok_iff {α : Type} {elem : Item → Except RlpError α} {enc : α → Item}
    (helem : Reads elem enc) {limit : Nat} {item : Item} {xs : List α} :
    listOf limit elem item = .ok xs ↔ item = .list (xs.map enc) ∧ xs.length ≤ limit := by
  constructor
  · intro h
    cases item with
    | bytes data => simp [listOf] at h
    | list items =>
      simp only [listOf] at h
      by_cases hl : limit < items.length
      · simp [hl] at h
      · rw [if_neg hl, mapError_eq_ok, mapM_eq_ok_iff_reads helem] at h
        subst h
        exact ⟨rfl, by simpa using Nat.le_of_not_lt hl⟩
  · rintro ⟨rfl, hlen⟩
    have hn : ¬ limit < (xs.map enc).length := by simpa using hlen
    simp only [listOf]
    rw [if_neg hn, (mapM_eq_ok_iff_reads helem _ xs).mpr rfl]
    rfl

/-- The limit is checked before any element is read: a sequence of more than `limit` items is
    rejected whatever its items are, so no element is decoded and no array is allocated. -/
theorem listOf_over_limit {α : Type} {limit : Nat} (elem : Item → Except RlpError α)
    {items : List Item} (h : limit < items.length) :
    listOf limit elem (.list items) = .error (.limit items.length limit) := by
  simp [listOf, h]

/-- Every list `listOf` returns has at most `limit` elements: the size of the array it allocates. -/
theorem length_le_of_listOf {α : Type} {limit : Nat} {elem : Item → Except RlpError α}
    {item : Item} {xs : List α} (h : listOf limit elem item = .ok xs) : xs.length ≤ limit := by
  cases item with
  | bytes data => simp [listOf] at h
  | list items =>
    simp only [listOf] at h
    by_cases hl : limit < items.length
    · simp [hl] at h
    · rw [if_neg hl, mapError_eq_ok] at h
      have hlen : xs.length = items.length := length_mapM items xs h
      omega

/-- A field read by its EthLib codec accepts exactly the items of its values. -/
theorem reads_ofItem (α : Type) [Codec α] [LawfulCodec α] :
    Reads (Codec.ofItem (α := α)) Codec.toItem := fun item x =>
  ⟨fun h => (LawfulCodec.toItem_of_ofItem h).symm,
    fun h => by rw [h]; exact LawfulCodec.ofItem_toItem x⟩

/-- `DecodeKeccak` or `DecodeValueKeccakNonNull` on each item of a limited sequence. -/
def hashList (limit : Nat) : Item → Except ReadError (List Hash32) :=
  listOf limit (Codec.ofItem (α := Hash32))

theorem hashList_eq_ok_iff {limit : Nat} {item : Item} {hashes : List Hash32} :
    hashList limit item = .ok hashes ↔ item = Codec.toItem hashes ∧ hashes.length ≤ limit :=
  listOf_eq_ok_iff (reads_ofItem Hash32)

/-! ## The request envelope of eth/66 -/

/-- `Eth66SerializerBase.Deserialize`, and `Eth66MessageSerializer.Deserialize` with
    `Eth66MessageEnvelope.ReadRequestId`: one sequence whose first item is the request ID, read by
    `DecodeLong`, and whose second is the message that `inner` reads. `ExitSequence` and `CheckEnd`
    reject anything after it. -/
def request {α : Type} (inner : Item → Except ReadError α) : Item → Except ReadError (UInt64 × α)
  | .list [i, payload] => do
    let requestId ← (i.field (α := UInt64) 0).mapError .rlp
    let x ← inner payload
    return (requestId, x)
  | .list items => .error (.rlp (.wrongFieldCount 2 items.length))
  | .bytes _ => .error (.rlp .bytesAsList)

/-! EthLib proves the next two in `EthLib.Execution.Proofs.Network.Message`, which does not build at
    the pinned EthLib on Lean 4.35, so they are proved again here. -/

/-- EthLib's envelope reads back as its request ID and payload. -/
theorem envelope_readEnvelope {α : Type} [Codec α] [LawfulCodec α] (i : UInt64) (x : α) :
    Message.readEnvelope (Message.envelope i (Codec.toItem x)) = .ok (i, x) := by
  simp [Message.readEnvelope, Message.envelope, Item.fields, Item.toItems, Item.field_toItem, bind,
    Except.bind, pure, Except.pure]

/-- EthLib reads a request ID and payload exactly from their envelope. -/
theorem readEnvelope_eq_ok_iff {α : Type} [Codec α] [LawfulCodec α] {item : Item} {i : UInt64}
    {x : α} :
    Message.readEnvelope item = .ok (i, x) ↔ item = Message.envelope i (Codec.toItem x) := by
  constructor
  · intro h
    obtain ⟨items, rfl, hlen, hrest⟩ := Item.fields_bind_eq_ok.mp h
    rcases items with _ | ⟨a, _ | ⟨b, _ | ⟨_, _⟩⟩⟩ <;> simp at hlen
    obtain ⟨y, rfl, h₁⟩ := Item.field_bind_eq_ok.mp hrest
    obtain ⟨z, rfl, h₂⟩ := Item.field_bind_eq_ok.mp h₁
    cases h₂
    rfl
  · rintro rfl
    exact envelope_readEnvelope i x

theorem request_eq_ok_iff {α : Type} {inner : Item → Except ReadError α} {item : Item}
    {i : UInt64} {x : α} :
    request inner item = .ok (i, x) ↔
      ∃ payload, item = .list [Codec.toItem i, payload] ∧ inner payload = .ok x := by
  constructor
  · intro h
    rcases item with data | items
    · simp [request] at h
    rcases items with _ | ⟨a, _ | ⟨b, _ | ⟨c, rest⟩⟩⟩
    · simp [request] at h
    · simp [request] at h
    · simp only [request, bind_eq_ok, mapError_eq_ok] at h
      obtain ⟨r, hr, y, hy, he⟩ := h
      have ha : Codec.toItem r = a := LawfulCodec.toItem_of_ofItem (Item.field_eq_ok.mp hr)
      simp only [pure, Except.pure, Except.ok.injEq, Prod.mk.injEq] at he
      obtain ⟨rfl, rfl⟩ := he
      exact ⟨b, by rw [ha], hy⟩
    · simp [request] at h
  · rintro ⟨payload, rfl, hp⟩
    simp only [request, Item.field_toItem, hp]
    rfl

/-! ## Bytes -/

/-- A deserializer on the bytes of a message: `new RlpReader(data)` reads one item, which
    `read` reads; `CheckEnd` rejects any byte after it.

    EthLib's `decode` checks every level of the item, but `ExitSequenceIgnoringRest` reads only
    the header of each item it skips. So the C# also accepts a skipped item whose payload is not
    RLP, such as `c28101`, which `deserialize` rejects; `deserialize_of_encode` holds only in the
    one direction. -/
def deserialize {α : Type} (read : Item → Except ReadError α) (data : ByteArray) :
    Except ReadError α := do
  read (← (EthLib.Serialization.Rlp.decode data).mapError .rlp)

/-- The bytes of an item that `read` reads as `x` deserialize as `x`. -/
theorem deserialize_of_encode {α : Type} {read : Item → Except ReadError α} {item : Item}
    {x : α} {data : ByteArray} (he : EthLib.Serialization.Rlp.encode item = .ok data)
    (hr : read item = .ok x) : deserialize read data = .ok x := by
  simp [deserialize, EthLib.Serialization.Rlp.decode_encode _ _ he, Except.mapError, bind,
    Except.bind, hr]

end WireProof
