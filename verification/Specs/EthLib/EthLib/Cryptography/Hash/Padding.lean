module

/-!
# Merkle-Damgård padding

SHA-256, SHA-512 ([FIPS 180-4 §5.1][fips]) and MD4 ([RFC 1320 §3.1, §3.2][rfc1320]) pad alike.

They differ in the block size, the size of the length field and its byte order.

So each hash passes its block size, the size of its length and its own length bytes.

RIPEMD-160 takes the padding of MD4.

[fips]: https://nvlpubs.nist.gov/nistpubs/FIPS/NIST.FIPS.180-4.pdf
[rfc1320]: https://www.rfc-editor.org/rfc/rfc1320#section-3.1
-/

@[expose] public section

namespace EthLib.Cryptography.Hash.Padding

/-- The zero bytes between the `0x80` byte and the length, so that the blocks are whole.

They are the fewest that bring the message, that byte, them and the length to whole blocks. -/
def paddingZeros (blockSize lengthSize size : Nat) : Nat :=
  -- FIPS 180-4 §5.1.1 and RFC 1320 §3.1: zeros until the size is 448 bits modulo 512.
  --
  -- FIPS 180-4 §5.1.2: zeros until the size is 896 bits modulo 1024, for SHA-512.
  --
  -- In bytes: the message, the byte `0x80` and the zeros fill all but the length of a block.
  (blockSize - (size + 1 + lengthSize) % blockSize) % blockSize

/-- The padded message: the message, the byte `0x80`, the zeros, then the length bytes.

The length bytes are expected to have `lengthSize` bytes.

The message is whole bytes, so the bit 1 and the seven zero bits after it are the byte `0x80`. -/
def pad (blockSize lengthSize : Nat) (lengthBytes : Nat → ByteArray) (message : ByteArray) :
    ByteArray :=
  message.push 0x80 ++ ⟨Array.replicate (paddingZeros blockSize lengthSize message.size) 0⟩ ++
    lengthBytes message.size

end EthLib.Cryptography.Hash.Padding
