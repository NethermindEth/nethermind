module

public import EthLib.Cryptography.Hash.Sha256
public import EthLib.Cryptography.Hash.Sha512

/-!
# HMAC

HMAC over an iterated hash, as [RFC 2104 §2][rfc2104] defines it.

HMAC-SHA-256 and HMAC-SHA-512 are its two instances.

The key is secret, and EthLib makes no constant-time claim (SOUNDNESS.md A3).

[rfc2104]: https://www.rfc-editor.org/rfc/rfc2104#section-2
-/

@[expose] public section

namespace EthLib.Cryptography.Hash.Hmac

/-- An iterated hash `H` that HMAC keys, with the sizes of RFC 2104 §2. -/
structure HashFunction where
  /-- The size `B` of a block of the hash, in bytes. -/
  blockSize : Nat
  /-- The size `L` of the output of the hash, in bytes. -/
  digestSize : Nat
  /-- The inputs that the hash admits have fewer bytes than this bound. -/
  inputBound : Nat
  /-- The hash itself. -/
  hash : ByteArray → Vector UInt8 digestSize
  /-- The output fits in a block, as RFC 2104 §2 assumes. -/
  fits : digestSize ≤ blockSize
  /-- A block followed by an output is an input that the hash admits. -/
  admitsPads : blockSize + digestSize < inputBound

/-- SHA-256, FIPS 180-4 §1: blocks of 64 bytes, outputs of 32 bytes, inputs below 2^61 bytes. -/
def SHA256 : HashFunction :=
  ⟨Sha256.BLOCK_SIZE_BYTES, Sha256.DIGEST_SIZE_BYTES, 2 ^ 61, Sha256.hash32, by decide, by decide⟩

/-- SHA-512, FIPS 180-4 §1: blocks of 128 bytes, outputs of 64 bytes, inputs below 2^125 bytes. -/
def SHA512 : HashFunction :=
  ⟨Sha512.BLOCK_SIZE_BYTES, Sha512.DIGEST_SIZE_BYTES, 2 ^ 125, Sha512.hash64, by decide, by decide⟩

/-- The inner pad byte `ipad`. -/
def IPAD : UInt8 := 0x36

/-- The outer pad byte `opad`. -/
def OPAD : UInt8 := 0x5c

/-- The key as one block of `B` bytes. -/
def blockKey (H : HashFunction) (key : ByteArray) : ByteArray :=
  -- A key longer than `B` bytes is first hashed with `H`, to `L` bytes.
  let short := if key.size > H.blockSize then ⟨(H.hash key).toArray⟩ else key
  -- Step (1): append zeros to the end of `K` to create a `B` byte string.
  short ++ ⟨Array.replicate (H.blockSize - short.size) 0⟩

/-- Each byte of a block XORed with one pad byte. -/
def xorPad (block : ByteArray) (pad : UInt8) : ByteArray :=
  ⟨block.data.map (· ^^^ pad)⟩

/--
HMAC of a message under a secret key: `H(K XOR opad, H(K XOR ipad, text))`.

The key is secret, and this function makes no constant-time claim.
-/
def mac (H : HashFunction) (key message : ByteArray) : Vector UInt8 H.digestSize :=
  -- Step (1): `K` as a `B` byte string.
  let k := blockKey H key
  -- Steps (2) to (4): `H(K XOR ipad, text)`, the inner hash.
  let inner := H.hash (xorPad k IPAD ++ message)
  -- Steps (5) to (7): `H(K XOR opad, ...)` of the inner hash, the output.
  H.hash (xorPad k OPAD ++ ⟨inner.toArray⟩)

/--
HMAC-SHA-256 of a message under a secret key, as its 32 bytes.

The key is secret, and this function makes no constant-time claim.
-/
def hmac32 (key message : ByteArray) : Vector UInt8 32 := mac SHA256 key message

/--
HMAC-SHA-256 of a message under a secret key: `H(K XOR opad, H(K XOR ipad, text))`.

The key is secret, and this function makes no constant-time claim.
-/
def hmac (key message : ByteArray) : ByteArray := ⟨(hmac32 key message).toArray⟩

/--
HMAC-SHA-512 of a message under a secret key, as its 64 bytes.

The key is secret, and this function makes no constant-time claim.
-/
def hmacSha512 (key message : ByteArray) : Vector UInt8 64 := mac SHA512 key message

end EthLib.Cryptography.Hash.Hmac
