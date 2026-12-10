module

public import EthLib.Cryptography.Hash.Padding

/-!
# SHA-512

SHA-512, as [FIPS 180-4][fips] defines it, for messages of whole bytes.

Each step of the standard is one definition, from the padding of §5.1.2 to the hash of §6.4.

HMAC-SHA-512 in PBKDF2 turns a BIP-39 mnemonic sentence into a seed.

Its inputs can be secret, and EthLib makes no constant-time claim (SOUNDNESS.md A3).

[fips]: https://nvlpubs.nist.gov/nistpubs/FIPS/NIST.FIPS.180-4.pdf
-/

@[expose] public section

namespace EthLib.Cryptography.Hash.Sha512

/-! ## Words -/

/-- The size `w` of a word, in bits, FIPS 180-4 §1 and §2.2.1. -/
def WORD_BITS : UInt64 := 64

/-- Rotation right by `n` bits, ROTR of FIPS 180-4 §3.2. -/
@[inline] def rotr (x : UInt64) (n : UInt64) : UInt64 :=
  -- The word moved down by `n` bits, which drops its low `n` bits.
  (x >>> n) |||
  -- Those low `n` bits, moved up to the top of the word.
  (x <<< (WORD_BITS - n))

/-- Shift right by `n` bits, SHR of FIPS 180-4 §3.2. -/
@[inline] def shr (x : UInt64) (n : UInt64) : UInt64 := x >>> n

/-- Ch of FIPS 180-4 §4.1.3 (4.8): each bit of `y` where `x` is set, and of `z` where it is not. -/
@[inline] def ch (x y z : UInt64) : UInt64 := (x &&& y) ^^^ ((~~~x) &&& z)

/-- Maj of FIPS 180-4 §4.1.3 (4.9): each bit that at least two of the three words share. -/
@[inline] def maj (x y z : UInt64) : UInt64 := (x &&& y) ^^^ (x &&& z) ^^^ (y &&& z)

/-- Σ_0^{512} of FIPS 180-4 §4.1.3 (4.10). -/
@[inline] def bigSigma0 (x : UInt64) : UInt64 := rotr x 28 ^^^ rotr x 34 ^^^ rotr x 39

/-- Σ_1^{512} of FIPS 180-4 §4.1.3 (4.11). -/
@[inline] def bigSigma1 (x : UInt64) : UInt64 := rotr x 14 ^^^ rotr x 18 ^^^ rotr x 41

/-- σ_0^{512} of FIPS 180-4 §4.1.3 (4.12). -/
@[inline] def smallSigma0 (x : UInt64) : UInt64 := rotr x 1 ^^^ rotr x 8 ^^^ shr x 7

/-- σ_1^{512} of FIPS 180-4 §4.1.3 (4.13). -/
@[inline] def smallSigma1 (x : UInt64) : UInt64 := rotr x 19 ^^^ rotr x 61 ^^^ shr x 6

/-! ## Constants -/

/--
The round constants K_0^{512} to K_79^{512}, FIPS 180-4 §4.2.3.

Each is the first 64 bits of the fractional part of the cube root of one of the first 80 primes.
-/
def K : Vector UInt64 80 := #v[
  0x428a2f98d728ae22, 0x7137449123ef65cd, 0xb5c0fbcfec4d3b2f, 0xe9b5dba58189dbbc,
  0x3956c25bf348b538, 0x59f111f1b605d019, 0x923f82a4af194f9b, 0xab1c5ed5da6d8118,
  0xd807aa98a3030242, 0x12835b0145706fbe, 0x243185be4ee4b28c, 0x550c7dc3d5ffb4e2,
  0x72be5d74f27b896f, 0x80deb1fe3b1696b1, 0x9bdc06a725c71235, 0xc19bf174cf692694,
  0xe49b69c19ef14ad2, 0xefbe4786384f25e3, 0x0fc19dc68b8cd5b5, 0x240ca1cc77ac9c65,
  0x2de92c6f592b0275, 0x4a7484aa6ea6e483, 0x5cb0a9dcbd41fbd4, 0x76f988da831153b5,
  0x983e5152ee66dfab, 0xa831c66d2db43210, 0xb00327c898fb213f, 0xbf597fc7beef0ee4,
  0xc6e00bf33da88fc2, 0xd5a79147930aa725, 0x06ca6351e003826f, 0x142929670a0e6e70,
  0x27b70a8546d22ffc, 0x2e1b21385c26c926, 0x4d2c6dfc5ac42aed, 0x53380d139d95b3df,
  0x650a73548baf63de, 0x766a0abb3c77b2a8, 0x81c2c92e47edaee6, 0x92722c851482353b,
  0xa2bfe8a14cf10364, 0xa81a664bbc423001, 0xc24b8b70d0f89791, 0xc76c51a30654be30,
  0xd192e819d6ef5218, 0xd69906245565a910, 0xf40e35855771202a, 0x106aa07032bbd1b8,
  0x19a4c116b8d2d0c8, 0x1e376c085141ab53, 0x2748774cdf8eeb99, 0x34b0bcb5e19b48a8,
  0x391c0cb3c5c95a63, 0x4ed8aa4ae3418acb, 0x5b9cca4f7763e373, 0x682e6ff3d6b2b8a3,
  0x748f82ee5defb2fc, 0x78a5636f43172f60, 0x84c87814a1f0ab72, 0x8cc702081a6439ec,
  0x90befffa23631e28, 0xa4506cebde82bde9, 0xbef9a3f7b2c67915, 0xc67178f2e372532b,
  0xca273eceea26619c, 0xd186b8c721c0c207, 0xeada7dd6cde0eb1e, 0xf57d4f7fee6ed178,
  0x06f067aa72176fba, 0x0a637dc5a2c898a6, 0x113f9804bef90dae, 0x1b710b35131c471b,
  0x28db77f523047d84, 0x32caab7b40c72493, 0x3c9ebe0a15c9bebc, 0x431d67c49c100d4c,
  0x4cc5d4becb3e42b6, 0x597f299cfc657e2a, 0x5fcb6fab3ad6faec, 0x6c44198c4a475817 ]

/--
The initial hash value H^(0), FIPS 180-4 §5.3.5.

Each is the first 64 bits of the fractional part of the square root of one of the first 8 primes.
-/
def IV : Vector UInt64 8 := #v[
  0x6a09e667f3bcc908, 0xbb67ae8584caa73b, 0x3c6ef372fe94f82b, 0xa54ff53a5f1d36f1,
  0x510e527fade682d1, 0x9b05688c2b3e6c1f, 0x1f83d9abfb41bd6b, 0x5be0cd19137e2179 ]

/-! ## Padding -/

/-- The size `m` of a message block, 1024 bits, in bytes, FIPS 180-4 §1 and §2.2.1. -/
def BLOCK_SIZE_BYTES : Nat := 128

/-- The size of the length field of the padding, 128 bits, in bytes, FIPS 180-4 §5.1.2. -/
def LENGTH_SIZE_BYTES : Nat := 16

/--
The length of a message in bits, as sixteen big-endian bytes.

FIPS 180-4 §1 admits fewer than 2^128 bits, so the length of an admitted message fits.
-/
def lengthBytes (size : Nat) : ByteArray :=
  -- Byte `i` holds bits `127 - 8i` to `120 - 8i` of the length, the most significant first.
  ⟨Array.ofFn fun i : Fin LENGTH_SIZE_BYTES => UInt8.ofNat ((size * 8) >>> (120 - 8 * i.val))⟩

/--
The padded message, FIPS 180-4 §5.1.2.

It has four parts, in order:

- The message itself, of `l` bits.
- The byte `0b10000000`: the bit 1, then seven zero bits, since `l` is a multiple of 8.
- The fewest zero bits that bring the size to 896 modulo 1024.
- The 128-bit block that holds `l`, big-endian, which completes the last 1024-bit block.
-/
def pad (message : ByteArray) : ByteArray :=
  Padding.pad BLOCK_SIZE_BYTES LENGTH_SIZE_BYTES lengthBytes message

/-! ## Words of eight bytes -/

/--
Eight bytes read as one big-endian word, FIPS 180-4 §3.1.

The first byte is the most significant.
-/
@[inline] def big64 (b0 b1 b2 b3 b4 b5 b6 b7 : UInt8) : UInt64 :=
  -- Byte `j` fills bits `63 - 8j` to `56 - 8j`.
  b0.toUInt64 <<< 56 ||| b1.toUInt64 <<< 48 ||| b2.toUInt64 <<< 40 ||| b3.toUInt64 <<< 32 |||
    b4.toUInt64 <<< 24 ||| b5.toUInt64 <<< 16 ||| b6.toUInt64 <<< 8 ||| b7.toUInt64

/-! ## One block

The words of the state and of the schedule are record fields. -/

/-- The eight words `a` to `h` of the working variables, or of a hash value. -/
structure State where
  (a b c d e f g h : UInt64)

/-- The initial hash value as a state. -/
def initial : State := ⟨IV[0], IV[1], IV[2], IV[3], IV[4], IV[5], IV[6], IV[7]⟩

/-- Sixteen consecutive words `W_t` to `W_(t+15)` of the message schedule. -/
structure Window where
  (w0 w1 w2 w3 w4 w5 w6 w7 w8 w9 w10 w11 w12 w13 w14 w15 : UInt64)

/--
The first sixteen words of the schedule are those of the block, FIPS 180-4 §6.4.2, step 1.

The block is the `m / 8` bytes of `bytes` from `start`.

Word `j` of the block is its eight bytes from `8j` on, read big-endian, FIPS 180-4 §5.2.2.
-/
def Window.ofBlock (bytes : ByteArray) (start : Nat)
    (whole : start + BLOCK_SIZE_BYTES ≤ bytes.size) :
    Window :=
  -- Word `j` is the bytes at `8j` to `8j + 7` of the block, the first one most significant.
  let word (j : Fin 16) : UInt64 :=
    -- Since `j` is at most 15, every index is below `start + 128`, so inside the array.
    big64 (bytes[start + 8 * j]'(by unfold BLOCK_SIZE_BYTES at whole; omega))
      (bytes[start + 8 * j + 1]'(by unfold BLOCK_SIZE_BYTES at whole; omega))
      (bytes[start + 8 * j + 2]'(by unfold BLOCK_SIZE_BYTES at whole; omega))
      (bytes[start + 8 * j + 3]'(by unfold BLOCK_SIZE_BYTES at whole; omega))
      (bytes[start + 8 * j + 4]'(by unfold BLOCK_SIZE_BYTES at whole; omega))
      (bytes[start + 8 * j + 5]'(by unfold BLOCK_SIZE_BYTES at whole; omega))
      (bytes[start + 8 * j + 6]'(by unfold BLOCK_SIZE_BYTES at whole; omega))
      (bytes[start + 8 * j + 7]'(by unfold BLOCK_SIZE_BYTES at whole; omega))
  -- The words `W_0` to `W_15`, in order.
  ⟨word 0, word 1, word 2, word 3, word 4, word 5, word 6, word 7,
    word 8, word 9, word 10, word 11, word 12, word 13, word 14, word 15⟩

/--
The schedule sixteen words later, FIPS 180-4 §6.4.2, step 1.

From the words `W_t` to `W_(t+15)`, it gives the words `W_(t+16)` to `W_(t+31)`.

The rounds use one window for sixteen rounds.
-/
def Window.next (w : Window) : Window :=
  -- Each new word is `W_u = σ_1^{512}(W_(u-2)) + W_(u-7) + σ_0^{512}(W_(u-15)) + W_(u-16)`.
  --
  -- The later new words read the earlier new words, so they are computed in order.
  --
  -- `n_i` is `W_(t+16+i)`; an operand past `W_(t+15)` is an earlier `n`.
  let n0 := w.w0 + smallSigma0 w.w1 + w.w9 + smallSigma1 w.w14
  let n1 := w.w1 + smallSigma0 w.w2 + w.w10 + smallSigma1 w.w15
  let n2 := w.w2 + smallSigma0 w.w3 + w.w11 + smallSigma1 n0
  let n3 := w.w3 + smallSigma0 w.w4 + w.w12 + smallSigma1 n1
  let n4 := w.w4 + smallSigma0 w.w5 + w.w13 + smallSigma1 n2
  let n5 := w.w5 + smallSigma0 w.w6 + w.w14 + smallSigma1 n3
  let n6 := w.w6 + smallSigma0 w.w7 + w.w15 + smallSigma1 n4
  let n7 := w.w7 + smallSigma0 w.w8 + n0 + smallSigma1 n5
  let n8 := w.w8 + smallSigma0 w.w9 + n1 + smallSigma1 n6
  let n9 := w.w9 + smallSigma0 w.w10 + n2 + smallSigma1 n7
  let n10 := w.w10 + smallSigma0 w.w11 + n3 + smallSigma1 n8
  let n11 := w.w11 + smallSigma0 w.w12 + n4 + smallSigma1 n9
  let n12 := w.w12 + smallSigma0 w.w13 + n5 + smallSigma1 n10
  let n13 := w.w13 + smallSigma0 w.w14 + n6 + smallSigma1 n11
  let n14 := w.w14 + smallSigma0 w.w15 + n7 + smallSigma1 n12
  let n15 := w.w15 + smallSigma0 n0 + n8 + smallSigma1 n13
  ⟨n0, n1, n2, n3, n4, n5, n6, n7, n8, n9, n10, n11, n12, n13, n14, n15⟩

/--
Round `t` on the working variables a to h, FIPS 180-4 §6.4.2, step 3.

It takes the constant `K_t^{512}` and the schedule word `W_t`, and adds modulo 2^64.
-/
@[inline] def round (s : State) (K_t W_t : UInt64) : State :=
  -- `T1 = h + Σ_1^{512}(e) + Ch(e, f, g) + K_t^{512} + W_t`.
  let T1 := s.h + bigSigma1 s.e + ch s.e s.f s.g + K_t + W_t
  -- `T2 = Σ_0^{512}(a) + Maj(a, b, c)`.
  let T2 := bigSigma0 s.a + maj s.a s.b s.c
  -- `h = g`, `g = f`, `f = e`, `e = d + T1`, then `d = c`, `c = b`, `b = a`, `a = T1 + T2`.
  { h := s.g, g := s.f, f := s.e, e := s.d + T1, d := s.c, c := s.b, b := s.a, a := T1 + T2 }

/--
Rounds `t` to `t + 15` of FIPS 180-4 §6.4.2, step 3.

The window holds `W_t` to `W_(t+15)`, and round `t + j` takes `K_(t+j)^{512}` and `W_(t+j)`.
-/
@[inline] def rounds (s : State) (w : Window) (t : Nat) (inside : t + 16 ≤ 80) : State :=
  let s := round s (K[t + 0]'(by omega)) w.w0
  let s := round s (K[t + 1]'(by omega)) w.w1
  let s := round s (K[t + 2]'(by omega)) w.w2
  let s := round s (K[t + 3]'(by omega)) w.w3
  let s := round s (K[t + 4]'(by omega)) w.w4
  let s := round s (K[t + 5]'(by omega)) w.w5
  let s := round s (K[t + 6]'(by omega)) w.w6
  let s := round s (K[t + 7]'(by omega)) w.w7
  let s := round s (K[t + 8]'(by omega)) w.w8
  let s := round s (K[t + 9]'(by omega)) w.w9
  let s := round s (K[t + 10]'(by omega)) w.w10
  let s := round s (K[t + 11]'(by omega)) w.w11
  let s := round s (K[t + 12]'(by omega)) w.w12
  let s := round s (K[t + 13]'(by omega)) w.w13
  let s := round s (K[t + 14]'(by omega)) w.w14
  let s := round s (K[t + 15]'(by omega)) w.w15
  s

/--
The hash value `H^(i)` after the block `M^(i)`, FIPS 180-4 §6.4.2, steps 1 to 4.

The block is the `m / 8` bytes of `bytes` from `start`, and `H` is `H^(i-1)`.
-/
def compress (H : State) (bytes : ByteArray) (start : Nat)
    (whole : start + BLOCK_SIZE_BYTES ≤ bytes.size) :
    State :=
  -- Step 1: the schedule starts with the sixteen words of the block.
  --
  -- It is computed sixteen words at a time.
  let w0 := Window.ofBlock bytes start whole
  let w1 := w0.next
  let w2 := w1.next
  let w3 := w2.next
  let w4 := w3.next
  -- Step 2: the working variables a to h are set to `H_0^(i-1)` to `H_7^(i-1)`.
  --
  -- Step 3: the 80 rounds run on them, sixteen on each window.
  let r := rounds (rounds (rounds (rounds (rounds H w0 0 (by omega)) w1 16 (by omega))
    w2 32 (by omega)) w3 48 (by omega)) w4 64 (by omega)
  -- Step 4: `H_0^(i) = a + H_0^(i-1)`, and so on to `H_7^(i) = h + H_7^(i-1)`, modulo 2^64.
  { a := r.a + H.a, b := r.b + H.b, c := r.c + H.c, d := r.d + H.d,
    e := r.e + H.e, f := r.f + H.f, g := r.g + H.g, h := r.h + H.h }

/--
The loop over the blocks of FIPS 180-4 §6.4.2: for `i` from 1 to `N`, `H^(i)` from `H^(i-1)`.

The blocks are the `count` blocks of `m / 8` bytes of `bytes` from `start`.
-/
def chain (bytes : ByteArray) :
    (count start : Nat) → start + BLOCK_SIZE_BYTES * count ≤ bytes.size → State → State
  -- No block is left, so the hash value is the last one computed.
  | 0, _, _, H => H
  | count + 1, start, whole, H =>
    -- The rest of the blocks start one block later, from `H^(i)`.
    chain bytes count (start + BLOCK_SIZE_BYTES) (by rw [Nat.mul_succ] at whole; omega)
      -- The block `M^(i)` starts at `start`, and the compression gives `H^(i)` from `H^(i-1)`.
      (compress H bytes start (by rw [Nat.mul_succ] at whole; omega))

/-! ## The hash -/

/-- The size of a message digest, 512 bits, in bytes, FIPS 180-4 §1. -/
def DIGEST_SIZE_BYTES : Nat := 64

/-- The eight bytes of a word, most significant first, appended to a byte array. -/
@[inline] def pushWord (out : ByteArray) (w : UInt64) : ByteArray :=
  out.push (w >>> 56).toUInt8 |>.push (w >>> 48).toUInt8 |>.push (w >>> 40).toUInt8
    |>.push (w >>> 32).toUInt8 |>.push (w >>> 24).toUInt8 |>.push (w >>> 16).toUInt8
    |>.push (w >>> 8).toUInt8 |>.push w.toUInt8

/--
The message digest `H_0^(N) ‖ H_1^(N) ‖ ... ‖ H_7^(N)`, FIPS 180-4 §6.4.2, as 64 bytes.

Each word is written big-endian, as FIPS 180-4 §3.1 does.
-/
def digest (H : State) : ByteArray :=
  let out := ByteArray.emptyWithCapacity DIGEST_SIZE_BYTES
  pushWord (pushWord (pushWord (pushWord (pushWord (pushWord (pushWord (pushWord out
    H.a) H.b) H.c) H.d) H.e) H.f) H.g) H.h

/-- SHA-512 of a message, FIPS 180-4 §6.4.

FIPS 180-4 §1 defines it below 2^125 bytes, and a longer message wraps its length field. -/
def hash (message : ByteArray) : ByteArray :=
  -- §6.4.1: the message is padded (§5.1.2) and parsed into `N` blocks of `m / 8` bytes (§5.2.2).
  let padded := pad message
  -- §6.4.1: the hash value starts as `H^(0)` (§5.3.5).
  --
  -- §6.4.2: for `i` from 1 to `N`, the compression of the block `M^(i)` gives `H^(i)`.
  --
  -- §6.4.2: the message digest is `H^(N)`, as bytes.
  digest (chain padded (padded.size / BLOCK_SIZE_BYTES) 0
    (by have := Nat.mul_div_le padded.size BLOCK_SIZE_BYTES; omega) initial)

/-- SHA-512 of a message, as its 64 bytes. -/
def hash64 (message : ByteArray) : Vector UInt8 64 :=
  ⟨(hash message).data, by simp [hash, digest, pushWord]; rfl⟩

end EthLib.Cryptography.Hash.Sha512
