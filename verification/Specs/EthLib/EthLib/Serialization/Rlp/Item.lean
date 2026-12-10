module

public import EthLib.Base.ByteOrder

/-!
# `Serialization.Rlp.Item`

The values that Recursive Length Prefix (RLP) encodes, and the big-endian bytes of a number.

Source: Appendix B of the Yellow Paper, Shanghai version, in [`Paper.tex` at `efc5f9a`][paper].

An item is a byte string or a list of items, so the items form a tree.

For example, `[ "cat", [ "dog" ], [] ]` is a list of three items:

- The byte string `63 61 74`.
- A list that holds the byte string `64 6f 67`.
- The empty list.

The empty byte string and the empty list are different items, with different encodings.

[paper]: https://github.com/ethereum/yellowpaper/blob/efc5f9a1f356cba376c978eedb63cb0363c2aa85/Paper.tex
-/

@[expose] public section

namespace EthLib.Serialization.Rlp

/-- An RLP item: a byte string or a list of items.

The Yellow Paper calls the set of items `T`, its byte strings `B` and its lists `L`. -/
inductive Item where
  /-- A byte string, a leaf of the tree. -/
  | bytes (data : ByteArray)
  /-- A list of items, a branch of the tree. -/
  | list (items : List Item)

mutual

/-- Whether two items are equal.

Two byte strings are compared as lists of bytes, which the kernel does in linear time. -/
def Item.decEq : (a b : Item) → Decidable (a = b)
  | .bytes x, .bytes y =>
    if h : x.data.toList = y.data.toList then
      isTrue (by
        -- Equal lists of bytes make equal byte arrays.
        cases x; cases y
        simp only [Array.toList_inj] at h
        rw [h])
    else
      isFalse (by intro e; cases e; exact h rfl)
  | .list xs, .list ys =>
    match Item.decEqList xs ys with
    | isTrue h => isTrue (by rw [h])
    | isFalse h => isFalse (by intro e; cases e; exact h rfl)
  -- A byte string is never a list.
  | .bytes _, .list _ => isFalse (by intro e; cases e)
  | .list _, .bytes _ => isFalse (by intro e; cases e)

/-- Whether two lists of items are equal, item by item. -/
def Item.decEqList : (a b : List Item) → Decidable (a = b)
  | [], [] => isTrue rfl
  | x :: xs, y :: ys =>
    match Item.decEq x y, Item.decEqList xs ys with
    | isTrue hx, isTrue hxs => isTrue (by rw [hx, hxs])
    | isFalse hx, _ => isFalse (by intro e; cases e; exact hx rfl)
    | _, isFalse hxs => isFalse (by intro e; cases e; exact hxs rfl)
  | [], _ :: _ => isFalse (by intro e; cases e)
  | _ :: _, [] => isFalse (by intro e; cases e)

end

instance : DecidableEq Item := Item.decEq

/-- Why RLP refused its input. -/
inductive RlpError where
  /-- The encoder met a payload of `length` bytes, where `length` is `2^64` or more.

  The payload of a byte string is its bytes.

  The payload of a list is the encodings of its items.

  The Yellow Paper gives such an item no encoding. -/
  | payloadTooLong (length : Nat)
  /-- The input ends `available` bytes in, where `needed` bytes were announced. -/
  | inputTooShort (needed available : Nat)
  /-- A byte below `0x80` written with a prefix, as `0x81` then the byte.

  Such a byte is its own encoding. -/
  | singleByteWithPrefix (byte : UInt8)
  /-- A length below 56 written in the long form.

  Such a length fits in the first byte. -/
  | longFormForShortLength (length : Nat)
  /-- A length written with a leading zero byte. -/
  | leadingZeroInLength
  /-- `count` bytes left after the item. -/
  | trailingBytes (count : Nat)
  /-- A scalar written with a leading zero byte.

  The Yellow Paper asks clients to reject it as non-canonical. -/
  | leadingZeroInScalar
  /-- A list where a scalar was expected. -/
  | listAsScalar
  /-- A list where a byte string was expected. -/
  | listAsBytes
  /-- A byte string where a list was expected. -/
  | bytesAsList
  /-- A byte string of `actual` bytes, where the type has exactly `expected`. -/
  | wrongLength (expected actual : Nat)
  /-- A scalar `value` of `2 ^ bits` or more, where the type holds only smaller values. -/
  | scalarTooLarge (value bits : Nat)
  /-- A byte string of `size` bytes with no leading zero, too long for a scalar below `2 ^ bits`. -/
  | scalarTooLong (size bits : Nat)
  /-- A list of `actual` items, where the structure has exactly `expected` fields. -/
  | wrongFieldCount (expected actual : Nat)
  /-- Field `index` of a structure holds no value, for the reason `error`.

  Fields count from 0. -/
  | inField (index : Nat) (error : RlpError)
  deriving Repr, DecidableEq

/-- The stable code of an error, one per constructor, for the C exports.

The code ignores the arguments of the constructor, which the message carries.

An error inside a field has the code of that wrapper, and its message names the inner error.

A new constructor takes a new code, so that each code keeps its meaning. -/
def RlpError.code : RlpError → UInt32
  | .payloadTooLong _ => 1
  | .inputTooShort .. => 2
  | .singleByteWithPrefix _ => 3
  | .longFormForShortLength _ => 4
  | .leadingZeroInLength => 5
  | .trailingBytes _ => 6
  | .leadingZeroInScalar => 7
  | .listAsScalar => 8
  | .listAsBytes => 9
  | .bytesAsList => 10
  | .wrongLength .. => 11
  | .scalarTooLarge .. => 12
  | .wrongFieldCount .. => 13
  | .inField .. => 14
  | .scalarTooLong .. => 15

/-- `BE` of the Yellow Paper: `n` in base 256, most significant byte first, with no leading zero.

For example, `BE(127)` is the byte `7f`, and `BE(1024)` is the bytes `04 00`.

`BE(0)` is empty, since the Yellow Paper asks for the shortest such byte string. -/
def bigEndian (n : Nat) : ByteArray :=
  -- `BE(n)` of Appendix B: the `k` bytes of `n` in base 256, where `b_0 ≠ 0` fixes `k`.
  ⟨(Base.ByteOrder.toBE (Base.ByteOrder.byteLength n) n).toArray⟩

/-- The item of a scalar `n`: the byte string `BE(n)`, so 0 is the empty byte string. -/
def Item.scalar (n : Nat) : Item :=
  -- `RLP(i) = RLP(BE(i))` for `i` in `N`, the equation of Appendix B for a scalar.
  .bytes (bigEndian n)

end EthLib.Serialization.Rlp
