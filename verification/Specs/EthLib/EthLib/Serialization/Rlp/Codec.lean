module

public import EthLib.Base.Address
public import EthLib.Base.Fork
public import EthLib.Serialization.Rlp.Scalar

/-!
# `Serialization.Rlp.Codec`

Typed values as RLP items.

Source: Appendix B of the Yellow Paper, Shanghai version, in [`Paper.tex` at `efc5f9a`][paper].

A codec writes a value as an item, and reads an item back as a value.

- An integer is the scalar `BE(n)`, and its type bounds its value.
- A boolean is the scalar 0 or 1.
- A byte string of a fixed length must have exactly that length.
- A list holds the item of each element.
- A structure is a list of its fields, in order, with exactly one item per field.
- A field that appears at a fork has an item only from that fork on.
- An optional value is the empty byte string for none, if no value has that item.
- So the recipient of a transaction is 20 bytes, or the empty byte string for a contract creation.

Decoding a value is strict: it accepts exactly the items that the codec writes.

[paper]: https://github.com/ethereum/yellowpaper/blob/efc5f9a1f356cba376c978eedb63cb0363c2aa85/Paper.tex
-/

@[expose] public section

namespace EthLib.Serialization.Rlp

open EthLib.Base

/-- A type with an RLP form: each value is an item, and some items read back as values. -/
class Codec (α : Type) where
  /-- The item of a value. -/
  toItem : α → Item
  /-- The value of an item, or why the item holds no value of the type. -/
  ofItem : Item → Except RlpError α

namespace Codec

variable {α : Type} [Codec α]

/-- The RLP encoding of a value: the encoding of its item. -/
def encode (x : α) : Except RlpError ByteArray := Rlp.encode (toItem x)

/-- The value that `input` encodes.

It fails unless `input` is exactly the encoding of one item, and that item holds a value. -/
def decode (input : ByteArray) : Except RlpError α := do
  ofItem (← Rlp.decode input)

end Codec

/-- The bytes of a byte string, or an error for a list. -/
def Item.toBytes : Item → Except RlpError ByteArray
  | .bytes data => .ok data
  | .list _ => .error .listAsBytes

/-- The items of a list, or an error for a byte string. -/
def Item.toItems : Item → Except RlpError (List Item)
  | .bytes _ => .error .bytesAsList
  | .list items => .ok items

/-- The fields of a structure with `count` fields: a list of exactly `count` items. -/
def Item.fields (count : Nat) (item : Item) : Except RlpError (List Item) := do
  let items ← item.toItems
  if items.length = count then .ok items else .error (.wrongFieldCount count items.length)

/-- The value of field `index` of a structure, with the index in its error. -/
def Item.field {α : Type} [Codec α] (index : Nat) (item : Item) : Except RlpError α :=
  (Codec.ofItem item).mapError (.inField index)

/-- The field at the front of the remaining items of a structure with `count` fields.

It returns the value and the items after it.

The field's index is `count` minus the number of remaining items.

A decoder checks the count first, so it never reads past the last item. -/
def Item.readField {α : Type} [Codec α] (count : Nat) :
    List Item → Except RlpError (α × List Item)
  -- No item is left, which cannot happen once the count is checked.
  | [] => .error (.wrongFieldCount count count)
  | item :: rest => do return (← Item.field (count - (rest.length + 1)) item, rest)

/-- The items of a field that appears at fork `f`: one item from `f` on, and none before. -/
def Item.ofSince {f fork : Fork} {α : Type} [Codec α] (x : Since f fork α) : List Item :=
  if h : f ≤ fork then [Codec.toItem (x h)] else []

/-- The count of items of a field that appears at fork `f`: 1 from `f` on, and 0 before. -/
def Item.sinceCount (f fork : Fork) : Nat := if f ≤ fork then 1 else 0

/-- A field that appears at fork `f`, in a structure with `count` fields, and the items after it.

From `f` on, the field is read from the first item.

Before `f`, it holds nothing and reads no item. -/
def Item.readSince {f fork : Fork} {α : Type} [Codec α] (count : Nat) (items : List Item) :
    Except RlpError (Since f fork α × List Item) :=
  if h : f ≤ fork then do
    let (x, rest) ← (Item.readField count items : Except RlpError (α × List Item))
    return (fun _ => x, rest)
  else .ok (fun h' => absurd h' h, items)

/-- The scalar that an item holds, if it is below `2 ^ bits`. -/
def Item.toScalarBelow (bits : Nat) (item : Item) : Except RlpError Nat := do
  -- `N_x` of the Yellow Paper, section Conventions, is the scalars below `2^x`.
  --
  -- Here `x` is the number of bits.
  --
  -- `BE` writes no leading zero, so a scalar below `2^x` has at most `(x + 7) / 8` bytes.
  --
  -- A longer byte string fails on its length, before its value is read.
  --
  -- One with a leading zero byte is left to the scalar reader, which rejects it for that zero.
  if let .bytes data := item then
    if (bits + 7) / 8 < data.size ∧ data[0]? ≠ some 0 then throw (.scalarTooLong data.size bits)
  let n ← item.toScalar
  if n < 2 ^ bits then .ok n else .error (.scalarTooLarge n bits)

/-- An unbounded integer is a scalar. -/
instance : Codec Nat where
  toItem := Item.scalar
  ofItem := Item.toScalar

/-- A word is a scalar below 2^256, so it has at most 32 bytes. -/
instance : Codec U256 where
  toItem w := .scalar w.toNat
  ofItem item := do return BitVec.ofNat 256 (← item.toScalarBelow 256)

/-- A 64-bit integer is a scalar below 2^64, so it has at most 8 bytes. -/
instance : Codec UInt64 where
  toItem x := .scalar x.toNat
  ofItem item := do return UInt64.ofNat (← item.toScalarBelow 64)

/-- A 32-bit integer is a scalar below 2^32, so it has at most 4 bytes. -/
instance : Codec UInt32 where
  toItem x := .scalar x.toNat
  ofItem item := do return UInt32.ofNat (← item.toScalarBelow 32)

/-- A 16-bit integer, such as a port, is a scalar below 2^16, so it has at most 2 bytes. -/
instance : Codec UInt16 where
  toItem x := .scalar x.toNat
  ofItem item := do return UInt16.ofNat (← item.toScalarBelow 16)

/-- A byte is a scalar below 2^8, so it has at most 1 byte. -/
instance : Codec UInt8 where
  toItem x := .scalar x.toNat
  ofItem item := do return UInt8.ofNat (← item.toScalarBelow 8)

/-- A boolean is the scalar 1 for true and 0 for false, so false is the empty byte string. -/
instance : Codec Bool where
  toItem b := .scalar b.toNat
  -- The scalars below `2^1` are 0 and 1, so every other scalar fails.
  ofItem item := do return (← item.toScalarBelow 1) == 1

/-- A byte string of any length is itself. -/
instance : Codec ByteArray where
  toItem := .bytes
  ofItem := Item.toBytes

/-- A byte string of `n` bytes, such as an address or a 32-byte hash.

Any other length is an error. -/
instance {n : Nat} : Codec (Vector UInt8 n) where
  toItem v := .bytes ⟨v.toArray⟩
  ofItem item := do
    exactBytes n (← item.toBytes) (.wrongLength n)

/-- The item of a structure around one value: the item of that value.

It encodes and decodes as the value inside. -/
@[instance_reducible]
def Codec.wrapper {α β : Type} [Codec β] (mk : β → α) (get : α → β) : Codec α where
  toItem a := Codec.toItem (get a)
  ofItem item := mk <$> Codec.ofItem item

/-- An item is itself, so a structure can hold an item that it does not read. -/
instance : Codec Item where
  toItem := id
  ofItem := .ok

/-- A list is the list of the items of its elements. -/
instance {α : Type} [Codec α] : Codec (List α) where
  toItem xs := .list (xs.map Codec.toItem)
  ofItem item := do (← item.toItems).mapM Codec.ofItem

/-- A type none of whose values has the empty byte string as its item.

Only such a type can use the empty byte string for a missing value. -/
class NeverEmpty (α : Type) [Codec α] : Prop where
  /-- No value is written as the empty byte string. -/
  toItem_ne_empty (x : α) : Codec.toItem x ≠ .bytes .empty

/-- A byte string of a fixed nonzero length is never empty. -/
instance {n : Nat} [NeZero n] : NeverEmpty (Vector UInt8 n) where
  toItem_ne_empty v h := by
    have hSize := congrArg ByteArray.size (Item.bytes.inj h)
    simp [ByteArray.size] at hSize
    exact NeZero.ne n hSize

/-- An optional value: the empty byte string for none, and the item of the value otherwise.

The type must never write a value as the empty byte string, so the two cases do not overlap.

The recipient of a transaction is an example: none is a contract creation.

The Yellow Paper writes the recipient as a member of `B_20`, or of `B_0` for a creation. -/
instance {α : Type} [Codec α] [NeverEmpty α] : Codec (Option α) where
  toItem
    -- None is the empty byte string, the member of `B_0`.
    | none => .bytes .empty
    | some x => Codec.toItem x
  -- The empty byte string is none, since no value of the type is written as it.
  ofItem item := if item = .bytes .empty then .ok none else some <$> Codec.ofItem item

end EthLib.Serialization.Rlp
