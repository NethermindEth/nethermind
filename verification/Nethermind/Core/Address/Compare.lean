import EthLib.Base.Proofs.ByteOrder
import EthLib.Execution.Blocks.BlockAccessList

/-!
# The order of addresses, as words

`Nethermind.Core.Address.CompareTo(Address)` reads each address as three big-endian words (bytes
0-7, 8-15 and 16-19) and compares them in turn. `addressCompare` is that result; the theorems here
relate it to EthLib's `addressKey`, the order `BlockAccessList.check` puts on accounts.
-/

namespace AddressProof

open EthLib.Base
open EthLib.Execution.Blocks.BlockAccessList

/-- `CompareTo` on the words of two addresses: -1, 0 or 1 by the first word that differs. -/
def compareWords (a0 a1 a2 b0 b1 b2 : Nat) : BitVec 32 :=
  if a0 ≠ b0 then (if a0 < b0 then -1 else 1)
  else if a1 ≠ b1 then (if a1 < b1 then -1 else 1)
  else if a2 = b2 then 0 else if a2 < b2 then -1 else 1

/-- The three big-endian words `CompareTo` reads from an address. -/
def words (a : Address) : Nat × Nat × Nat :=
  (ByteOrder.ofBE (a.toList.take 8), ByteOrder.ofBE ((a.toList.drop 8).take 8),
    ByteOrder.ofBE (a.toList.drop 16))

/-- `Address.CompareTo` of `a` and a non-null `b`. -/
def addressCompare (a b : Address) : BitVec 32 :=
  compareWords (words a).1 (words a).2.1 (words a).2.2 (words b).1 (words b).2.1 (words b).2.2

/-- A big-endian number is its first `n` bytes followed by the rest. -/
theorem ofBE_split (bytes : List UInt8) (n : Nat) :
    ByteOrder.ofBE bytes = ByteOrder.ofBE (bytes.take n) * 256 ^ (bytes.drop n).length +
      ByteOrder.ofBE (bytes.drop n) := by
  have joined := ByteOrder.ofBE_append (bytes.take n) (bytes.drop n)
  rwa [List.take_append_drop] at joined

/-- An address's key is its three words, most significant first, with their bounds. -/
theorem addressKey_words (a : Address) :
    addressKey a = (words a).1 * 2 ^ 96 + (words a).2.1 * 2 ^ 32 + (words a).2.2 ∧
      (words a).2.1 < 2 ^ 64 ∧ (words a).2.2 < 2 ^ 32 := by
  have rest : (a.toList.drop 8).length = 12 := by simp
  have last : ((a.toList.drop 8).drop 8).length = 4 := by simp
  have last16 : (a.toList.drop 16).length = 4 := by simp
  have middle : ((a.toList.drop 8).take 8).length = 8 := by
    simp only [List.length_take, rest]
    omega
  have tail : (a.toList.drop 8).drop 8 = a.toList.drop 16 := by simp
  have whole := ofBE_split a.toList 8
  have split := ofBE_split (a.toList.drop 8) 8
  rw [rest] at whole
  rw [last, tail] at split
  have midBound := ByteOrder.ofBE_lt ((a.toList.drop 8).take 8)
  have lastBound := ByteOrder.ofBE_lt (a.toList.drop 16)
  rw [middle] at midBound
  rw [last16] at lastBound
  simp only [addressKey, words]
  simp only [Nat.reducePow] at whole split midBound lastBound ⊢
  omega

/-- `CompareTo` orders addresses as EthLib's `addressKey` does. -/
theorem addressCompare_eq (a b : Address) :
    addressCompare a b =
      if addressKey a < addressKey b then -1 else if addressKey a = addressKey b then 0 else 1 := by
  obtain ⟨ka, a1, a2⟩ := addressKey_words a
  obtain ⟨kb, b1, b2⟩ := addressKey_words b
  rw [ka, kb]
  simp only [addressCompare, compareWords, Nat.reducePow] at *
  repeat' split
  all_goals first | rfl | (exfalso; omega)

/-- `CompareTo` returns 1 exactly when the first address comes after the second, the order
`BlockAccessList.check` requires of consecutive accounts. -/
theorem addressCompare_eq_one_iff (a b : Address) :
    addressCompare a b = 1 ↔ addressKey b < addressKey a := by
  rw [addressCompare_eq]
  repeat' split
  all_goals first
    | (constructor <;> intro h <;> first | rfl | omega | exact absurd h (by decide))
    | omega

end AddressProof
