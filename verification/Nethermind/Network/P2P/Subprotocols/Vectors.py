# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""Generates Vectors.txt and Vectors.lean: eth and snap messages, valid and malformed, with what
Nethermind and EthLib each read from them.

Usage: python3 Vectors.py [--nethermind]

Each vector is `name kind data nethermind ethlib`: the message's bytes, then the bytes each side
writes back for the message it reads, or `-` where it rejects the input. They differ where
Nethermind skips trailing fields, applies a count limit, or writes a default. `dotnet run Vectors.cs`
checks the Nethermind column against the compiled serializers; --nethermind runs it after
generating. Vectors.lean checks both columns against the transcription and EthLib.
"""

import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent


def scalar(n: int) -> bytes:
    """The minimal big-endian bytes of a scalar, empty for 0."""
    return n.to_bytes((n.bit_length() + 7) // 8, "big")


def rlp(x) -> bytes:
    """The RLP encoding of bytes, an int (as a scalar) or a list."""
    if isinstance(x, int):
        x = scalar(x)
    if isinstance(x, bytes):
        if len(x) == 1 and x[0] < 0x80:
            return x
        return length_prefix(len(x), 0x80) + x
    payload = b"".join(rlp(item) for item in x)
    return length_prefix(len(payload), 0xC0) + payload


def length_prefix(length: int, offset: int) -> bytes:
    if length < 56:
        return bytes([offset + length])
    size = scalar(length)
    return bytes([offset + 55 + len(size)]) + size


def list_with_raw_tail(items: list, tail: bytes) -> bytes:
    """A list of `items` with `tail` appended to its payload as is."""
    payload = b"".join(rlp(item) for item in items) + tail
    return length_prefix(len(payload), 0xC0) + payload


def h(byte: int, length: int = 32) -> bytes:
    return bytes([byte]) * length


FORK = [bytes.fromhex("fc64ec04"), 1150000]
STATUS68 = [68, 1, 0x0400000000, h(1), h(2), FORK]
STATUS69 = [69, 1, h(2), FORK, 0, 22000000, h(3)]
RANGE = [0, 22000000, h(3)]
ANNOUNCEMENTS = [[h(4), 21999999], [h(5), 22000000]]
ACCOUNT_RANGE = [7, h(1), h(0), h(0xFF), 524288]

# (name, kind, message, Nethermind's message or None, EthLib's message or None[, the
# transcription's message or None, where it differs from Nethermind's]). A message is the item to
# encode, or bytes taken as its encoding.
CASES = [
    ("status68", "status68", STATUS68, STATUS68, STATUS68),
    ("status68_fork_hash_leading_zero", "status68",
     STATUS68[:5] + [[bytes.fromhex("00000001"), 0]], STATUS68[:5] + [[bytes.fromhex("00000001"), 0]],
     STATUS68[:5] + [[bytes.fromhex("00000001"), 0]]),
    ("status68_no_fork_id", "status68", STATUS68[:5], STATUS68[:5], None),
    ("status68_trailing_field", "status68", STATUS68 + [1], STATUS68, None),
    ("status68_fork_trailing_field", "status68", STATUS68[:5] + [FORK + [1]], STATUS68, None),
    ("status68_fork_hash_3_bytes", "status68", STATUS68[:5] + [[bytes.fromhex("fc64ec"), 1150000]],
     None, None),
    ("status68_fork_one_field", "status68", STATUS68[:5] + [[bytes.fromhex("fc64ec04")]], None, None),
    ("status68_td_leading_zero", "status68", STATUS68[:2] + [b"\x00\x01"] + STATUS68[3:], None, None),
    ("status68_version_leading_zero", "status68", [b"\x00\x44"] + STATUS68[1:], None, None),
    ("status68_best_hash_31_bytes", "status68", STATUS68[:3] + [h(1, 31)] + STATUS68[4:], None, None),
    ("status68_four_fields", "status68", STATUS68[:4], None, None),
    ("status68_bytes", "status68", b"\x44", None, None),
    ("status68_trailing_byte", "status68", rlp(STATUS68) + b"\x00", None, None),
    ("status69", "status69", STATUS69, STATUS69, STATUS69),
    ("status69_trailing_field", "status69", STATUS69 + [1], STATUS69, None),
    # ExitSequenceIgnoringRest reads only the header of a skipped item, so the C# accepts a skipped
    # item whose payload is not RLP; the transcription decodes every byte first and rejects it.
    ("status69_trailing_invalid_payload", "status69", list_with_raw_tail(STATUS69, bytes.fromhex("c28101")),
     STATUS69, None, None),
    ("status69_six_fields", "status69", STATUS69[:6], None, None),
    ("block_range_update", "blockRangeUpdate", RANGE, RANGE, RANGE),
    ("block_range_update_trailing_field", "blockRangeUpdate", RANGE + [h(4)], RANGE, None),
    ("block_range_update_two_fields", "blockRangeUpdate", RANGE[:2], None, None),
    ("block_range_update_leading_zero", "blockRangeUpdate", [b"\x00"] + RANGE[1:], None, None),
    ("new_block_hashes", "newBlockHashes", ANNOUNCEMENTS, ANNOUNCEMENTS, ANNOUNCEMENTS),
    ("new_block_hashes_empty", "newBlockHashes", [], [], []),
    ("new_block_hashes_entry_trailing_field", "newBlockHashes", [ANNOUNCEMENTS[0] + [1]], None, None),
    ("new_block_hashes_entry_hash_33_bytes", "newBlockHashes", [[h(4, 33), 1]], None, None),
    ("new_block_hashes_entry_bytes", "newBlockHashes", [h(4)], None, None),
    ("get_block_bodies", "getBlockBodies", [9, [h(1), h(2)]], [9, [h(1), h(2)]], [9, [h(1), h(2)]]),
    ("get_block_bodies_empty", "getBlockBodies", [9, []], [9, []], [9, []]),
    ("get_block_bodies_max_request_id", "getBlockBodies", [(1 << 64) - 1, [h(1)]],
     [(1 << 64) - 1, [h(1)]], [(1 << 64) - 1, [h(1)]]),
    ("get_block_bodies_request_id_9_bytes", "getBlockBodies", [1 << 64, [h(1)]], None, None),
    ("get_block_bodies_request_id_leading_zero", "getBlockBodies", [b"\x00\x09", [h(1)]], None, None),
    ("get_block_bodies_hash_31_bytes", "getBlockBodies", [9, [h(1, 31)]], None, None),
    ("get_block_bodies_hash_list", "getBlockBodies", [9, [[h(1)]]], None, None),
    ("get_block_bodies_envelope_trailing_field", "getBlockBodies", [9, [h(1)], 1], None, None),
    ("get_block_bodies_no_hashes", "getBlockBodies", [9], None, None),
    ("get_block_bodies_hashes_as_bytes", "getBlockBodies", [9, h(1)], None, None),
    ("get_pooled_transactions", "getPooledTransactions", [3, [h(6)]], [3, [h(6)]], [3, [h(6)]]),
    ("get_pooled_transactions_hash_33_bytes", "getPooledTransactions", [3, [h(6, 33)]], None, None),
    ("get_receipts", "getReceipts", [4, [h(7), h(8)]], [4, [h(7), h(8)]], [4, [h(7), h(8)]]),
    ("get_receipts_envelope_trailing_field", "getReceipts", [4, [h(7)], []], None, None),
    ("get_block_access_lists_128", "getBlockAccessLists", [2, [h(9)] * 128], [2, [h(9)] * 128],
     [2, [h(9)] * 128]),
    ("get_block_access_lists_129", "getBlockAccessLists", [2, [h(9)] * 129], None, [2, [h(9)] * 129]),
    ("get_account_range", "getAccountRange", ACCOUNT_RANGE, ACCOUNT_RANGE, ACCOUNT_RANGE),
    ("get_account_range_zero_bytes", "getAccountRange", ACCOUNT_RANGE[:4] + [0],
     ACCOUNT_RANGE[:4] + [1000000], ACCOUNT_RANGE[:4] + [0]),
    ("get_account_range_trailing_field", "getAccountRange", ACCOUNT_RANGE + [1], ACCOUNT_RANGE, None),
    ("get_account_range_four_fields", "getAccountRange", ACCOUNT_RANGE[:4], None, None),
    ("get_account_range_limit_31_bytes", "getAccountRange", ACCOUNT_RANGE[:3] + [h(0xFF, 31), 524288],
     None, None),
]

# Vectors.lean checks each of these with an expected column changed, and expects a difference.
CONTROLS = ["status68_trailing_field", "get_block_access_lists_129", "get_account_range_zero_bytes"]

LEAN_HEADER = '''-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

-- Generated by Vectors.py; do not edit.
import Nethermind.Network.P2P.Subprotocols.Eth.Messages
import Nethermind.Network.P2P.Subprotocols.Snap.Messages

/-!
# eth and snap message vectors

Each vector is a message's bytes, with the bytes that Nethermind and EthLib each write back for
the message they read from it, or a rejection. Nethermind's column is the transcription here and
the compiled serializers in `Vectors.cs`; EthLib's is `Message.decode` and `SnapMessage.decode`.
The two differ where Nethermind skips trailing fields, applies a count limit, or writes a default.

The limits are checked at their bounds below on items, and the negative controls at the end check
that a changed expected value fails.
-/

namespace WireProof.Vectors
open EthLib.Base EthLib.Serialization.Rlp EthLib.Execution.Network

/-- The bytes of a hex string, or none if it is not one. -/
def bytes (hex : String) : ByteArray := (hexBytes? hex.toList).getD ByteArray.empty

/-- The bytes written back for what `read` reads from `data`, or none if it rejects them. -/
def reencode {α : Type} (read : Item → Except ReadError α) (write : α → Item)
    (data : ByteArray) : Option ByteArray :=
  match deserialize read data with
  | .ok x => (EthLib.Serialization.Rlp.encode (write x)).toOption
  | .error _ => none

/-- A reader of an RLP error as a reader of a `ReadError`. -/
def rlpReader {α : Type} (read : Item → Except RlpError α) (item : Item) : Except ReadError α :=
  (read item).mapError .rlp

/-- The transcription of Nethermind's serializer for `kind`. -/
def nethermind (kind : String) (data : ByteArray) : Option ByteArray :=
  match kind with
  | "status68" => reencode (rlpReader status) StatusMessage.serialize data
  | "status69" => reencode (rlpReader status69) StatusMessage69.serialize data
  | "blockRangeUpdate" =>
    reencode (rlpReader blockRangeUpdate) BlockRangeUpdateMessage.serialize data
  | "newBlockHashes" => reencode newBlockHashes (fun xs => .list (xs.map announcementItem)) data
  | "getBlockBodies" => reencode getBlockBodies (fun r => serializeRequest r.1 r.2) data
  | "getPooledTransactions" =>
    reencode getPooledTransactions (fun r => serializeRequest r.1 r.2) data
  | "getReceipts" => reencode getReceipts (fun r => serializeRequest r.1 r.2) data
  | "getBlockAccessLists" => reencode getBlockAccessLists (fun r => serializeRequest r.1 r.2) data
  | "getAccountRange" => reencode (rlpReader getAccountRange) GetAccountRangeMessage.serialize data
  | _ => none

/-- EthLib's message of the eth version and ID, written back. -/
def eth (version : EthVersion) (id : Nat) (data : ByteArray) : Option ByteArray :=
  match Message.decode version id data with
  | .ok m => (EthLib.Serialization.Rlp.encode m.toItem).toOption
  | .error _ => none

/-- EthLib's message for `kind`, on the earliest version that has its form. -/
def ethLib (kind : String) (data : ByteArray) : Option ByteArray :=
  match kind with
  | "status68" => eth .eth68 0x00 data
  | "status69" => eth .eth69 0x00 data
  | "blockRangeUpdate" => eth .eth69 0x11 data
  | "newBlockHashes" => eth .eth68 0x01 data
  | "getBlockBodies" => eth .eth68 0x05 data
  | "getPooledTransactions" => eth .eth68 0x09 data
  | "getReceipts" => eth .eth69 0x0f data
  | "getBlockAccessLists" => eth .eth71 0x12 data
  | "getAccountRange" =>
    match SnapMessage.decode .snap1 getAccountRangeId data with
    | .ok m => (EthLib.Serialization.Rlp.encode m.toItem).toOption
    | .error _ => none
  | _ => none

/-- The expected bytes of a column: none for `-`. -/
def expected (hex : String) : Option (Array UInt8) :=
  if hex = "-" then none else some (bytes hex).data

/-- Nethermind and EthLib write back the expected bytes for `data`. -/
def agrees (kind data nm spec : String) : Bool :=
  (nethermind kind (bytes data)).map (·.data) == expected nm &&
    (ethLib kind (bytes data)).map (·.data) == expected spec

/-! ## Limits -/

/-- A request with `count` copies of one hash. -/
def requestOf (count : Nat) : Item :=
  .list [Codec.toItem (1 : UInt64),
    Codec.toItem (List.replicate count (Vector.replicate 32 (7 : UInt8)))]

/-- Whether `read` accepts the request with `count` hashes. -/
def acceptsRequest (read : Item → Except ReadError (UInt64 × List Hash32)) (count : Nat) : Bool :=
  match read (requestOf count) with
  | .ok _ => true
  | .error _ => false

#guard acceptsRequest getBlockBodies maxBodyHashesPerRequest
#guard !acceptsRequest getBlockBodies (maxBodyHashesPerRequest + 1)
#guard acceptsRequest getPooledTransactions maxHashesFetch
#guard !acceptsRequest getPooledTransactions (maxHashesFetch + 1)
#guard acceptsRequest getReceipts maxHashesFetch
#guard !acceptsRequest getReceipts (maxHashesFetch + 1)
#guard acceptsRequest getBlockAccessLists gethMaxBodyFetch
#guard !acceptsRequest getBlockAccessLists (gethMaxBodyFetch + 1)

/-- NewBlockHashes with `count` copies of one entry. -/
def announcementsOf (count : Nat) : Item :=
  .list (List.replicate count (announcementItem (Vector.replicate 32 (7 : UInt8), 1)))

/-- Whether NewBlockHashes with `count` entries is accepted. -/
def acceptsAnnouncements (count : Nat) : Bool :=
  match newBlockHashes (announcementsOf count) with
  | .ok _ => true
  | .error _ => false

#guard acceptsAnnouncements maxHashesFetch
#guard !acceptsAnnouncements (maxHashesFetch + 1)

/-! ## Messages -/

'''


def as_bytes(message) -> bytes:
    return message if isinstance(message, bytes) else rlp(message)


def column(message) -> str:
    return "-" if message is None else as_bytes(message).hex()


def main() -> None:
    rows = [(name, kind, as_bytes(data).hex(), column(nm), column(spec))
            for name, kind, data, nm, spec, *_ in CASES]
    (HERE / "Vectors.txt").write_text("".join(" ".join(row) + "\n" for row in rows))

    lines = [LEAN_HEADER]
    for (name, kind, data, nm, spec), case in zip(rows, CASES):
        if len(case) > 5:
            nm = column(case[5])
            name += ", where the transcription is stricter than the C# (see `deserialize`)"
        lines.append(f'#guard agrees "{kind}" "{data}" "{nm}" "{spec}" -- {name}\n')
    lines.append("\n/-! ## Negative controls -/\n\n")
    for name, kind, data, nm, spec in rows:
        if name in CONTROLS:
            wrong = "-" if nm != "-" else spec
            lines.append(f'#guard !agrees "{kind}" "{data}" "{wrong}" "{spec}" -- {name}, Nethermind\n')
            wrong = "-" if spec != "-" else nm
            lines.append(f'#guard !agrees "{kind}" "{data}" "{nm}" "{wrong}" -- {name}, EthLib\n')
    lines.append("\nend WireProof.Vectors\n")
    (HERE / "Vectors.lean").write_text("".join(lines))

    if "--nethermind" in sys.argv[1:]:
        subprocess.run(["dotnet", "run", "Vectors.cs"], cwd=HERE, check=True)


if __name__ == "__main__":
    main()
