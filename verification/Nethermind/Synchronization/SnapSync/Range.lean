-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Proofs.Trie.Range
import Nethermind.Synchronization.SnapSync.Model

/-!
# The transcription against EthLib's range check

With no proof, a range must be the whole trie. `wholeRange_iff` shows that the transcription of
`BuildAndVerifyRoot` accepts such a range exactly when EthLib's `verifyRange` does, given that the
tree meets `WholeRootMeets`. The order and start checks of the two agree on every range, with a
proof or without: `ordered_iff` and `startsBefore_rejects`.
-/

namespace SnapRangeProof
open EthLib.Base EthLib.Execution.Trie

/-! ## Byte order and nibble order -/

/-- Splitting two bytes into nibbles keeps their order, then that of what follows. -/
theorem nibblePair_lt_iff (x y : UInt8) (s t : List Nibble) :
    highNibble x :: lowNibble x :: s < highNibble y :: lowNibble y :: t ↔
      x < y ∨ x = y ∧ s < t := by
  have hx : x.toNat < 256 := x.toNat_lt
  have hy : y.toNat < 256 := y.toNat_lt
  simp only [List.cons_lt_cons_iff, Fin.lt_def, ← Fin.val_inj, highNibble, lowNibble,
    UInt8.lt_iff_toNat_lt, ← UInt8.toNat_inj]
  by_cases hst : s < t
  · simp only [hst, and_true]
    omega
  · simp only [hst, and_false, or_false]
    omega

/-- The nibbles of two byte strings of one length are in the order of the bytes. -/
theorem nibbles_lt_iff : ∀ (a b : List UInt8), a.length = b.length →
    ((a.flatMap fun byte => [highNibble byte, lowNibble byte]) <
      (b.flatMap fun byte => [highNibble byte, lowNibble byte]) ↔ a < b)
  | [], [], _ => iff_of_false (List.not_lt_nil _) (List.not_lt_nil _)
  | [], _ :: _, hlength => by simp at hlength
  | _ :: _, [], hlength => by simp at hlength
  | x :: xs, y :: ys, hlength => by
    simp only [List.flatMap_cons, List.cons_append, List.nil_append]
    rw [nibblePair_lt_iff, nibbles_lt_iff xs ys (by simpa using hlength), List.cons_lt_cons_iff]

/-- The path of a hash in the trie is below another's exactly when the hash is: the trie's order of
    keys is `ValueHash256.CompareTo`'s. -/
theorem path_lt_iff (a b : Hash32) :
    bytesToNibbleList ⟨a.toArray⟩ < bytesToNibbleList ⟨b.toArray⟩ ↔ a.toList < b.toList :=
  nibbles_lt_iff a.toList b.toList (by simp)

theorem path_lt_trans {a b c : List Nibble} (h₁ : a < b) (h₂ : b < c) : a < c :=
  List.lex_trans (r := (· < ·)) (fun h₁ h₂ => Fin.lt_trans h₁ h₂) h₁ h₂

/-! ## The order and start checks -/

theorem strictlyIncreasing_cons₂ (x y : List Nibble) (rest : List (List Nibble)) :
    strictlyIncreasing (x :: y :: rest) = (decide (x < y) && strictlyIncreasing (y :: rest)) :=
  rfl

/-- `BuildAndVerifyRoot`'s order check is EthLib's: the paths strictly increase. -/
theorem ordered_iff : ∀ entries : List (Hash32 × ByteArray),
    strictlyIncreasing (entries.map fun entry => bytesToNibbleList ⟨entry.1.toArray⟩) =
      ordered entries
  | [] => rfl
  | [_] => rfl
  | first :: second :: rest => by
    have ih := ordered_iff (second :: rest)
    simp only [List.map_cons] at ih ⊢
    rw [strictlyIncreasing_cons₂, ih]
    simp only [ordered, hashLt]
    congr 1
    exact decide_eq_decide.mpr (path_lt_iff _ _)

/-- Past both checks, no entry lies below the start, as EthLib requires. -/
theorem start_le_of_checks {start : Hash32} {entries : List (Hash32 × ByteArray)}
    (hordered : ordered entries = true) (hstart : startsBefore start entries = false) :
    ∀ entry ∈ entries, bytesToNibbleList ⟨start.toArray⟩ ≤ bytesToNibbleList ⟨entry.1.toArray⟩ := by
  cases entries with
  | nil => intro _ hmem; cases hmem
  | cons first rest =>
    have hle : bytesToNibbleList ⟨start.toArray⟩ ≤ bytesToNibbleList ⟨first.1.toArray⟩ :=
      List.not_lt.mp fun hlt => by
        simp only [startsBefore, hashLt, decide_eq_false_iff_not] at hstart
        exact hstart ((path_lt_iff _ _).mp hlt)
    have hpair := (strictlyIncreasing_iff_pairwise _).mp ((ordered_iff _).trans hordered)
    rw [List.map_cons] at hpair
    intro entry hmem
    rcases List.mem_cons.mp hmem with rfl | hrest
    · exact hle
    · have hlt := List.rel_of_pairwise_cons hpair (List.mem_map_of_mem hrest)
      exact List.not_lt.mp fun hback => (List.not_lt.mpr hle) (path_lt_trans hlt hback)

/-- A range that EthLib accepts passes its order and start checks. -/
theorem verifyRange_ok_checks {hash : ByteArray → Hash32} {root' start : Hash32}
    {entries : List (Hash32 × ByteArray)} {proof : List ByteArray} {more : Bool}
    (hverify : verifyRange hash root' start entries proof = .ok more) :
    strictlyIncreasing (entries.map fun entry => bytesToNibbleList ⟨entry.1.toArray⟩) = true ∧
      ∀ entry ∈ entries,
        bytesToNibbleList ⟨start.toArray⟩ ≤ bytesToNibbleList ⟨entry.1.toArray⟩ := by
  unfold verifyRange at hverify
  simp only [Bind.bind, Except.bind] at hverify
  generalize hobj : List.map (fun x : Hash32 × ByteArray =>
    (bytesToNibbleList ⟨x.fst.toArray⟩, x.snd)) entries = obj at hverify
  by_cases hsorted : strictlyIncreasing (obj.map Prod.fst) = true
  · by_cases hbefore : (obj.any fun x => decide (x.fst < bytesToNibbleList ⟨start.toArray⟩)) = true
    · simp [hsorted, hbefore, throw, throwThe, MonadExcept.throw, MonadExceptOf.throw] at hverify
    · subst hobj
      refine ⟨by rwa [List.map_map] at hsorted, fun entry hmem => List.not_lt.mp fun hlt => ?_⟩
      exact hbefore (List.any_eq_true.mpr ⟨_, List.mem_map_of_mem hmem, by simpa using hlt⟩)
  · simp [hsorted, throw, throwThe, MonadExcept.throw, MonadExceptOf.throw] at hverify

/-- Where `BuildAndVerifyRoot` finds the paths out of order, EthLib rejects the range too. -/
theorem ordered_rejects {hash : ByteArray → Hash32} {root' start : Hash32}
    {entries : List (Hash32 × ByteArray)} {proof : List ByteArray} {more : Bool}
    (hordered : ordered entries = false) :
    verifyRange hash root' start entries proof ≠ .ok more := fun hverify => by
  have := (verifyRange_ok_checks hverify).1
  rw [ordered_iff, hordered] at this
  cases this

/-- Where `BuildAndVerifyRoot` finds the first entry below the start, EthLib rejects the range too. -/
theorem startsBefore_rejects {hash : ByteArray → Hash32} {root' start : Hash32}
    {entries : List (Hash32 × ByteArray)} {proof : List ByteArray} {more : Bool}
    (hstart : startsBefore start entries = true) :
    verifyRange hash root' start entries proof ≠ .ok more := fun hverify => by
  cases entries with
  | nil => cases hstart
  | cons first rest =>
    have hle := (verifyRange_ok_checks hverify).2 first (by simp)
    simp only [startsBefore, hashLt, decide_eq_true_eq] at hstart
    exact (List.not_lt.mpr hle) ((path_lt_iff _ _).mpr hstart)

/-! ## The whole trie -/

/-- EthLib's check of a whole trie, past the order, start and value checks: the entries must build
    the expected root. -/
theorem verifyRange_whole_eq (expected start : Hash32) (entries : List (Hash32 × ByteArray))
    (hsorted : strictlyIncreasing (entries.map fun entry =>
      bytesToNibbleList ⟨entry.1.toArray⟩) = true)
    (hstart : ∀ entry ∈ entries,
      bytesToNibbleList ⟨start.toArray⟩ ≤ bytesToNibbleList ⟨entry.1.toArray⟩)
    (hfull : ∀ entry ∈ entries, entry.2.size ≠ 0) :
    verifyRange EthLib.Cryptography.Hash.Keccak.keccak256 expected start entries [] =
      match root EthLib.Cryptography.Hash.Keccak.keccak256 (wholeTrie entries) with
      | .ok built => if built = expected then .ok false else .error .mismatch
      | .error (.rlp error) => .error (.rlp error)
      | .error .emptyValue => .error (.emptyValue entries.length) := by
  rw [verifyRange_eq _ _ _ _ _ hsorted hstart hfull]
  rfl

/-- With no proof and no empty value, the transcription of `BuildAndVerifyRoot` accepts a range
    exactly when EthLib's `verifyRange` does, and both then report no key after it. Account values
    are account encodings, never empty. An empty range with no proof is the empty reply, which
    both handle before the range check. -/
theorem wholeRange_iff (tree : SnapTree) (meets : WholeRootMeets tree) (expected start : Hash32)
    (entries : List (Hash32 × ByteArray)) (hentries : entries ≠ [])
    (hfull : ∀ entry ∈ entries, entry.2.size ≠ 0) :
    buildAndVerifyRoot tree expected start entries [] = (.ok, false) ↔
      verifyRange EthLib.Cryptography.Hash.Keccak.keccak256 expected start entries [] =
        .ok false := by
  have hnonempty : entries.isEmpty = false := by
    cases entries with
    | nil => exact absurd rfl hentries
    | cons _ _ => rfl
  cases hordered : ordered entries with
  | false =>
    simp [buildAndVerifyRoot, hnonempty, hordered]
    exact ordered_rejects hordered
  | true =>
    cases hstart : startsBefore start entries with
    | true =>
      simp [buildAndVerifyRoot, hnonempty, hordered, hstart]
      exact startsBefore_rejects hstart
    | false =>
      rw [verifyRange_whole_eq _ _ _ ((ordered_iff entries).trans hordered)
        (start_le_of_checks hordered hstart) hfull]
      simp only [buildAndVerifyRoot, meets entries hfull]
      cases root EthLib.Cryptography.Hash.Keccak.keccak256 (wholeTrie entries) with
      | error error =>
        cases error <;> simp [Except.toOption, hnonempty, hordered, hstart]
      | ok built =>
        by_cases hsame : built = expected <;>
          simp [Except.toOption, hnonempty, hordered, hstart, hsame]

/-! ## StorageRanges -/

/-- `SnapProvider.AddStorageRange` reports `OutOfBounds` exactly when EthLib's
    `verifyStorageRanges` finds more ranges than requested accounts, a proof with no range counting
    as one. -/
theorem storageOutOfBounds_iff (roots : List Hash32)
    (slots : List (List (EthLib.Execution.Network.RangeEntry ByteArray))) :
    storageOutOfBounds roots.length slots.length = true ↔
      roots.length < (if slots.isEmpty then [[]] else slots).length := by
  rcases slots with _ | ⟨_, rest⟩
  all_goals simp [storageOutOfBounds]
  all_goals omega

/-- No slot list and no proof is the empty reply, which `SnapProvider.AddStorageRange` reports as
    `ExpiredRootHash` before any other check. -/
theorem storage_empty_reply (roots : List Hash32) (start : Hash32) :
    EthLib.Execution.Network.verifyStorageRanges roots start [] [] = .ok .noState :=
  rfl

/-- The same holds of an AccountRange reply with no account and no proof. -/
theorem account_empty_reply (root' start : Hash32) :
    EthLib.Execution.Network.verifyAccountRange root' start [] [] = .ok .noState :=
  rfl

#print axioms nibbles_lt_iff
#print axioms ordered_iff
#print axioms ordered_rejects
#print axioms startsBefore_rejects
#print axioms wholeRange_iff
#print axioms storageOutOfBounds_iff

end SnapRangeProof
