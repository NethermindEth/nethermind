-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Networking.Discv4.Exchange

/-!
# The discv4 packet layout and expiration, transcribed

Two checks that every received discv4 packet passes before its handler sees it, written in Lean:

- `acceptsLayout`: the size check of `DiscoveryConnectionsPool` on each datagram
  (`receivedBytes is 0 or > MaxPacketSize`), then
  `DiscoveryMsgSerializerBase.PrepareForDeserialization`, which needs the 32-byte hash, the
  65-byte signature and the type byte, and compares the hash with Keccak-256 of the bytes after
  it;
- `acceptsExpiry`: `DiscoveryHandler.ValidateMsg` on the expiration of every packet but
  ENRResponse, `ExpirationTime - now` in `long` arithmetic, which must be neither negative nor
  above `MaxFutureExpirationOffset`.

`decode_ok_layout` and `layout_accepts` relate the first to EthLib's `Discv4.decode`, and
`acceptsExpiry_spec` the second to EthLib's `Packet.expired`.
-/

namespace DiscoveryProof
open EthLib.Networking.Discv4

/-- `DiscoveryConnectionsPool.MaxPacketSize`: the largest datagram that is read. -/
macro "maxPacketSize" : term => `(1280)

/-- `DiscoveryMsgSerializerBase.DataOffset`: the hash, the signature and the type byte. -/
macro "dataOffset" : term => `(98)

/-- `DiscoveryHandler.MaxFutureExpirationOffset`, one hour, in seconds. -/
macro "maxFutureExpiration" : term => `(3600)

theorem maxPacketSize_eq : maxPacketSize = MAX_PACKET_SIZE := rfl

theorem dataOffset_eq : dataOffset = HEADER_SIZE + 1 := rfl

/-- Whether a received datagram reaches the decoding of its packet type. -/
def acceptsLayout (packet : List UInt8) : Bool :=
  if packet.length = 0 ∨ maxPacketSize < packet.length then false
  -- `msg.Length < DataOffset` throws.
  else if packet.length < dataOffset then false
  -- `mdc != ValueKeccak.Compute(msg[32..])` throws.
  else packet.take 32 == (keccak (packet.drop 32)).toList

/-- A datagram that the layout check rejects, EthLib rejects too. -/
theorem layout_rejects {packet : ByteArray} (rejected : acceptsLayout packet.data.toList = false) :
    ∃ e, decode packet = .error e := by
  unfold acceptsLayout at rejected
  unfold decode
  dsimp only
  by_cases big : MAX_PACKET_SIZE < packet.data.toList.length
  · rw [if_pos big]; exact ⟨_, rfl⟩
  · rw [if_neg big]
    by_cases short : packet.data.toList.length < HEADER_SIZE + 1
    · rw [List.drop_eq_nil_of_le (as := packet.data.toList) (i := HEADER_SIZE) (by omega)]
      exact ⟨_, rfl⟩
    · unfold MAX_PACKET_SIZE at big
      unfold HEADER_SIZE at short
      have fits : ¬ (packet.data.toList.length = 0 ∨ 1280 < packet.data.toList.length) := by omega
      have long : ¬ packet.data.toList.length < 98 := by omega
      simp only [fits, long, ↓reduceIte, beq_eq_false_iff_ne, ne_eq] at rejected
      cases packet.data.toList.drop HEADER_SIZE with
      | nil => exact ⟨_, rfl⟩
      | cons type data => dsimp only; rw [if_neg rejected]; exact ⟨_, rfl⟩

/-- A packet that EthLib decodes passes the layout check. -/
theorem decode_ok_layout {packet : ByteArray} {received : Received}
    (decoded : decode packet = .ok received) : acceptsLayout packet.data.toList = true := by
  cases layout : acceptsLayout packet.data.toList
  · obtain ⟨e, rejected⟩ := layout_rejects layout
    rw [rejected] at decoded
    cases decoded
  · rfl

/-- After the layout check, EthLib reads the body from the same hash, signature, type and data
    as `PrepareForDeserialization`: the hash of the bytes after byte 32, the 65 bytes from there,
    the byte at 97 and the bytes after it. -/
theorem layout_accepts {packet : ByteArray} (accepted : acceptsLayout packet.data.toList = true) :
    ∃ type data, packet.data.toList.drop HEADER_SIZE = type :: data ∧
      decode packet = readBody (keccak (packet.data.toList.drop 32))
        (signatureOf packet.data.toList) type data := by
  unfold acceptsLayout at accepted
  by_cases fits : packet.data.toList.length = 0 ∨ 1280 < packet.data.toList.length
  · rw [if_pos fits] at accepted; cases accepted
  by_cases long : packet.data.toList.length < 98
  · rw [if_neg fits, if_pos long] at accepted; cases accepted
  simp only [fits, long, ↓reduceIte, beq_iff_eq] at accepted
  obtain ⟨type, data, split⟩ : ∃ type data, packet.data.toList.drop HEADER_SIZE = type :: data := by
    cases rest : packet.data.toList.drop HEADER_SIZE with
    | nil =>
      have := congrArg List.length rest
      simp only [List.length_drop, List.length_nil, HEADER_SIZE] at this
      omega
    | cons type data => exact ⟨type, data, rfl⟩
  refine ⟨type, data, split, ?_⟩
  unfold decode
  dsimp only
  have small : ¬ MAX_PACKET_SIZE < packet.data.toList.length := by unfold MAX_PACKET_SIZE; omega
  rw [if_neg small, split]
  dsimp only
  rw [if_pos accepted]

/-- `a - b` on `long`s: the difference, wrapped into the 64-bit two's-complement range. -/
def wrapSub (a b : Int) : Int := (a - b).bmod 18446744073709551616

/-- `ValidateMsg` on the expiration: `ExpirationTime - now` is not negative and not above
    `MaxFutureExpirationOffset`. -/
def acceptsExpiry (expiration now : Int) : Prop :=
  ¬ wrapSub expiration now < 0 ∧ ¬ maxFutureExpiration < wrapSub expiration now

instance (expiration now : Int) : Decidable (acceptsExpiry expiration now) := by
  unfold acceptsExpiry; infer_instance

/-- For an expiration in the `long` range, and a clock before 2^62 seconds, `ValidateMsg` takes
    the expirations from now to an hour from now. The wrap of the subtraction only ever makes
    the difference large, which the far-future check rejects. -/
theorem acceptsExpiry_iff {expiration now : Int}
    (range : -9223372036854775808 ≤ expiration ∧ expiration < 9223372036854775808)
    (clock : 0 ≤ now ∧ now < 4611686018427387904) :
    acceptsExpiry expiration now ↔ now ≤ expiration ∧ expiration ≤ now + maxFutureExpiration := by
  unfold acceptsExpiry wrapSub
  rw [Int.bmod_def]
  split <;> (constructor <;> intro h <;> omega)

/-- For the expiration of a packet below 2^63, `ValidateMsg` takes it when EthLib's
    `Packet.expired` is false and it is at most an hour from now. -/
theorem acceptsExpiry_spec {p : Packet} {expiration now : Nat}
    (stamp : p.expiration? = some expiration) (range : expiration < 9223372036854775808)
    (clock : now < 4611686018427387904) :
    acceptsExpiry expiration now ↔ p.expired now = false ∧ expiration ≤ now + maxFutureExpiration := by
  rw [acceptsExpiry_iff (expiration := expiration) (now := now) (by omega) (by omega)]
  unfold Packet.expired
  rw [stamp]
  dsimp only
  simp only [decide_eq_false_iff_not]
  constructor <;> intro h <;> omega

/-- `DecodeLong`'s unchecked `(long)` cast of an 8-byte expiration. -/
def asLong (expiration : Nat) : Int := (expiration : Int).bmod 18446744073709551616

/-- On any expiration a packet can carry, read as `DecodeLong` reads it, `ValidateMsg` takes it
    when EthLib's `Packet.expired` is false and it is at most an hour from now. From 2^63 the cast
    makes the expiration negative, which `ValidateMsg` rejects as expired and EthLib as too far
    ahead. -/
theorem acceptsExpiry_wire {p : Packet} {expiration now : Nat}
    (stamp : p.expiration? = some expiration) (range : expiration < 18446744073709551616)
    (clock : now < 4611686018427387904) :
    acceptsExpiry (asLong expiration) now ↔
      p.expired now = false ∧ expiration ≤ now + maxFutureExpiration := by
  by_cases low : expiration < 9223372036854775808
  · have same : asLong expiration = expiration := by
      unfold asLong
      rw [Int.bmod_def]
      split <;> omega
    rw [same]
    exact acceptsExpiry_spec stamp low clock
  · have wrapped : asLong expiration = (expiration : Int) - 18446744073709551616 := by
      unfold asLong
      rw [Int.bmod_def]
      split <;> omega
    rw [wrapped, acceptsExpiry_iff (expiration := (expiration : Int) - 18446744073709551616)
      (now := now) (by omega) (by omega)]
    unfold Packet.expired
    rw [stamp]
    dsimp only
    simp only [decide_eq_false_iff_not]
    constructor <;> intro h <;> omega

end DiscoveryProof
