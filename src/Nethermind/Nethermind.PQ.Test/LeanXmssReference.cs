using System.Numerics;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;

/// <summary>
/// A deliberately simple, literal second implementation of leanXMSS, written only from
/// "leanXMSS for Ethereum PQ-Consensus, specification draft" (leanXMSS_spec_draft_2026-11.tex).
/// Byte arrays, one hash at a time, BouncyCastle's Keccak-256, BigInteger for the 128-bit integers.
/// Comments quote the section or equation of the text that each member implements. Slow by design.
/// </summary>
internal static class LeanXmssReference
{
    // ---- Parameters (Section "Hashing and parameters", table) -----------------------------------------------------

    /// <summary>v = 58: chains per one-time key, of positions 0 to 3.</summary>
    internal const int V = 58;
    /// <summary>T = 106: sum of a codeword's digits.</summary>
    internal const int T = 106;
    /// <summary>h = 16: height of each layer's trees.</summary>
    internal const int H = 16;
    /// <summary>A_max = 2^32: randomizer trials per one-time signature.</summary>
    internal const ulong AMax = 1UL << 32;

    /// <summary>Positions of a chain: 0 to 3 ("hash chains of 4 positions").</summary>
    internal const int ChainPositions = 4;
    /// <summary>A 16-byte digest has 64 digits of 2 bits (Section "WOTS+C", Codewords).</summary>
    internal const int DigitCount = 64;
    /// <summary>The secret key S_0 is 32 bytes.</summary>
    internal const int SeedLength = 32;
    /// <summary>A message m is 32 bytes.</summary>
    internal const int MessageLength = 32;
    /// <summary>The output of H is 32 bytes.</summary>
    internal const int HashLength = 32;
    /// <summary>H_0 and H_1, and so every Th output, the public parameter P, tree nodes, chain values, rho: 16 bytes.</summary>
    internal const int N = 16;
    /// <summary>An address is 16 bytes.</summary>
    internal const int AddressLength = 16;
    /// <summary>Public key = root || P = 32 bytes.</summary>
    internal const int PublicKeyLength = 2 * N;
    /// <summary>A path is h nodes of 16 bytes.</summary>
    internal const int PathLength = H * N;
    /// <summary>A layer's signature, 16(1+v+h) = 1200 bytes.</summary>
    internal const int LayerSignatureLength = N * (1 + V + H);
    /// <summary>One-time signature: rho || y_0 .. y_{v-1}.</summary>
    internal const int OneTimeSignatureLength = N * (1 + V);
    /// <summary>Signature = LE_32(idx) || bottom layer || top layer = 4 + 1200 + 1200 = 2404 bytes.</summary>
    internal const int SignatureLength = 4 + 2 * LayerSignatureLength;
    /// <summary>Keccak-256 rate: "a k-byte input costs floor(k/136)+1 permutations".</summary>
    internal const int KeccakRate = 136;

    private static readonly byte[] Name = Encoding.ASCII.GetBytes("leanXMSS"); // "the scheme's 8-byte ASCII name"

    // ---- Instrumentation (not part of the scheme): counts of hash calls and Keccak-f permutations ----------------

    /// <summary>Number of calls of <see cref="Hash"/> since the last <see cref="ResetCounters"/>.</summary>
    internal static long HashCalls;
    /// <summary>Number of permutations: sum over calls of floor(length/136)+1.</summary>
    internal static long Permutations;

    /// <summary>Sets both counters to zero.</summary>
    internal static void ResetCounters()
    {
        Interlocked.Exchange(ref HashCalls, 0);
        Interlocked.Exchange(ref Permutations, 0);
    }

    // ---- Small helpers --------------------------------------------------------------------------------------------

    private static byte[] Cat(params byte[][] parts)
    {
        int length = 0;
        foreach (byte[] part in parts) length += part.Length;
        byte[] result = new byte[length];
        int offset = 0;
        foreach (byte[] part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }
        return result;
    }

    private static byte[] Slice(byte[] data, int start, int length)
    {
        byte[] result = new byte[length];
        Buffer.BlockCopy(data, start, result, 0, length);
        return result;
    }

    /// <summary>LE_r(z) with r = 8 * length: the little-endian encoding of a non-negative integer z.</summary>
    private static byte[] Le(BigInteger z, int length)
    {
        if (z.Sign < 0 || z >= BigInteger.One << (8 * length)) throw new ArgumentOutOfRangeException(nameof(z));
        byte[] result = new byte[length];
        byte[] raw = z.ToByteArray(isUnsigned: true, isBigEndian: false);
        Buffer.BlockCopy(raw, 0, result, 0, raw.Length);
        return result;
    }

    /// <summary>LE^{-1}: the integer of a little-endian byte string.</summary>
    private static BigInteger LeInverse(byte[] data) => new(data, isUnsigned: true, isBigEndian: false);

    private static bool SameBytes(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

    // ---- Hash (Section "Hashing and parameters") ------------------------------------------------------------------

    /// <summary>
    /// H = Keccak-256: "the 256-bit hash of FIPS 202 but for its padding's first byte, 0x01 where the standard has
    /// 0x06". BouncyCastle's KeccakDigest(256) is the original Keccak with padding byte 0x01 (checked in Program.cs
    /// against the known Keccak-256("") = c5d24601...a470, which differs from SHA3-256("") = a7ffc6f8...).
    /// </summary>
    internal static byte[] Hash(byte[] data)
    {
        Interlocked.Increment(ref HashCalls);
        Interlocked.Add(ref Permutations, data.Length / KeccakRate + 1);
        KeccakDigest digest = new(256);
        digest.BlockUpdate(data, 0, data.Length);
        byte[] output = new byte[HashLength];
        digest.DoFinal(output, 0);
        return output;
    }

    /// <summary>H_0: "the first ... 16 bytes of its output".</summary>
    internal static byte[] H0(byte[] data) => Slice(Hash(data), 0, N);

    /// <summary>H_1: "the ... last 16 bytes of its output".</summary>
    internal static byte[] H1(byte[] data) => Slice(Hash(data), N, N);

    /// <summary>Th(P, A, M) = H_0(P || A || M), with a 16-byte P and a 16-byte address A.</summary>
    internal static byte[] Th(byte[] p, byte[] address, byte[] message)
    {
        if (p.Length != N) throw new ArgumentException("P must be 16 bytes", nameof(p));
        if (address.Length != AddressLength) throw new ArgumentException("address must be 16 bytes", nameof(address));
        return H0(Cat(p, address, message));
    }

    // ---- Addresses (Section "Address encoding") -------------------------------------------------------------------

    /// <summary>
    /// enc(tau, mu, hi, lo) = LE_32(lo) || LE_24(hi) || LE_8(tau + 32 mu) || 0^64, with type tau &lt; 32, mu &lt; 8.
    /// </summary>
    internal static byte[] Enc(int tau, int mu, ulong hi, ulong lo)
    {
        if (tau < 0 || tau >= 32) throw new ArgumentOutOfRangeException(nameof(tau));
        if (mu < 0 || mu >= 8) throw new ArgumentOutOfRangeException(nameof(mu));
        return Cat(Le(lo, 4), Le(hi, 3), Le((BigInteger)(tau + 32 * mu), 1), new byte[8]);
    }

    /// <summary>hi_l(a) = a + 2^23 l: "the top layer sets bit 23 of hi".</summary>
    internal static ulong Hi(int layer, ulong a)
    {
        if (layer is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(layer));
        return a + (1UL << 23) * (ulong)layer;
    }

    /// <summary>A_prf(l, e, j) = enc(0, 0, hi_l(j), e).</summary>
    internal static byte[] AddressPrf(int layer, ulong e, ulong j) => Enc(0, 0, Hi(layer, j), e);

    /// <summary>A_chain(l, e, mu) = enc(1, mu, hi_l(0), e).</summary>
    internal static byte[] AddressChain(int layer, ulong e, int mu) => Enc(1, mu, Hi(layer, 0), e);

    /// <summary>A_leaf(l, e) = enc(2, 0, hi_l(0), e).</summary>
    internal static byte[] AddressLeaf(int layer, ulong e) => Enc(2, 0, Hi(layer, 0), e);

    /// <summary>A_node(l, lambda, j) = enc(3, 0, hi_l(lambda), j).</summary>
    internal static byte[] AddressNode(int layer, int level, ulong j) => Enc(3, 0, Hi(layer, (ulong)level), j);

    /// <summary>A_param = enc(5, 0, 0, 0).</summary>
    internal static byte[] AddressParam() => Enc(5, 0, 0, 0);

    /// <summary>A_rnd(l, e) = enc(7, 0, hi_l(0), e).</summary>
    internal static byte[] AddressRnd(int layer, ulong e) => Enc(7, 0, Hi(layer, 0), e);

    /// <summary>A_msg(l, e) = enc(12, 0, hi_l(0), e).</summary>
    internal static byte[] AddressMsg(int layer, ulong e) => Enc(12, 0, Hi(layer, 0), e);

    // ---- Secret key expansion (Section "Hashing and parameters") --------------------------------------------------

    /// <summary>
    /// S = H("leanXMSS" || S_0) (32 bytes), and P = Th(0^128, A_param, S), where 0^128 is 16 zero bytes in the slot of P.
    /// </summary>
    internal static void ExpandSeed(byte[] seed32, out byte[] s, out byte[] p)
    {
        if (seed32.Length != SeedLength) throw new ArgumentException("seed must be 32 bytes", nameof(seed32));
        s = Hash(Cat(Name, seed32));
        p = Th(new byte[N], AddressParam(), s);
    }

    // ---- Chains (Section "WOTS+C") --------------------------------------------------------------------------------

    private static void CheckKey(int layer, ulong e)
    {
        if (layer is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(layer));
        // Bottom keys are indices idx < 2^32 (= 2^(2h)); top keys are b = floor(idx / 2^h) < 2^h.
        ulong limit = layer == 0 ? 1UL << (2 * H) : 1UL << H;
        if (e >= limit) throw new ArgumentOutOfRangeException(nameof(e));
    }

    /// <summary>C_{i,0} = H_{i mod 2}(P || A_prf(l, e, floor(i/2)) || S).</summary>
    private static byte[] ChainStart(byte[] s, byte[] p, int layer, ulong e, int i)
    {
        byte[] input = Cat(p, AddressPrf(layer, e, (ulong)(i / 2)), s);
        return i % 2 == 0 ? H0(input) : H1(input);
    }

    /// <summary>C_{i,mu+1} = Th(P, A_chain(l, e, mu), C_{i,mu} || LE_128(i)).</summary>
    private static byte[] ChainStep(byte[] p, int layer, ulong e, int i, int mu, byte[] c) =>
        Th(p, AddressChain(layer, e, mu), Cat(c, Le(i, N)));

    private static byte[] ChainValueCore(byte[] s, byte[] p, int layer, ulong e, int chain, int position)
    {
        byte[] c = ChainStart(s, p, layer, e, chain);
        for (int mu = 0; mu < position; mu++) c = ChainStep(p, layer, e, chain, mu, c);
        return c;
    }

    /// <summary>C_{i,position} of key e on layer l, for i = chain &lt; v and position in 0..3.</summary>
    internal static byte[] ChainValue(byte[] seed32, int layer, ulong keyIndex, int chain, int position)
    {
        CheckKey(layer, keyIndex);
        if (chain < 0 || chain >= V) throw new ArgumentOutOfRangeException(nameof(chain));
        if (position < 0 || position >= ChainPositions) throw new ArgumentOutOfRangeException(nameof(position));
        ExpandSeed(seed32, out byte[] s, out byte[] p);
        return ChainValueCore(s, p, layer, keyIndex, chain, position);
    }

    // ---- Leaf (Section "WOTS+C") ----------------------------------------------------------------------------------

    /// <summary>X^l_{0,e} = Th(P, A_leaf(l, e), C_{0,3} || ... || C_{v-1,3}).</summary>
    private static byte[] LeafFromEnds(byte[] p, int layer, ulong e, byte[][] ends) =>
        Th(p, AddressLeaf(layer, e), Cat(ends));

    private static byte[] LeafCore(byte[] s, byte[] p, int layer, ulong e)
    {
        byte[][] ends = new byte[V][];
        for (int i = 0; i < V; i++) ends[i] = ChainValueCore(s, p, layer, e, i, 3);
        return LeafFromEnds(p, layer, e, ends);
    }

    /// <summary>The leaf X^l_{0,e} of one-time key e on layer l.</summary>
    internal static byte[] Leaf(byte[] seed32, int layer, ulong keyIndex)
    {
        CheckKey(layer, keyIndex);
        ExpandSeed(seed32, out byte[] s, out byte[] p);
        return LeafCore(s, p, layer, keyIndex);
    }

    // ---- Codewords (Section "WOTS+C", Codewords) ------------------------------------------------------------------

    /// <summary>x_i = floor(LE^{-1}(D) / 4^i) mod 4 for i &lt; 64, for a 16-byte digest D.</summary>
    internal static int[] Digits(byte[] digest16)
    {
        if (digest16.Length != N) throw new ArgumentException("digest must be 16 bytes", nameof(digest16));
        BigInteger d = LeInverse(digest16);
        int[] x = new int[DigitCount];
        for (int i = 0; i < DigitCount; i++) x[i] = (int)((d >> (2 * i)) & 3); // = floor(d / 4^i) mod 4
        return x;
    }

    /// <summary>A codeword: x_v = ... = x_63 = 0 and the sum of x_i for i &lt; v equals T.</summary>
    internal static bool IsCodeword(int[] digits)
    {
        if (digits.Length != DigitCount) return false;
        foreach (int x in digits) if (x < 0 || x > 3) return false;
        for (int i = V; i < DigitCount; i++) if (digits[i] != 0) return false;
        int sum = 0;
        for (int i = 0; i < V; i++) sum += digits[i];
        return sum == T;
    }

    // ---- One-time signature (Section "WOTS+C", Signing) -----------------------------------------------------------

    /// <summary>
    /// Ots.sign(l, e, M): R_0 = Th(P, A_rnd(l, e), S || M); rho_c = LE_128((LE^{-1}(R_0) + c) mod 2^128);
    /// D_c = Th(P, A_msg(l, e), M || rho_c); takes the least c &lt; A_max for which D_c is a codeword x; returns
    /// rho = rho_c || y_0 .. y_{v-1} with y_i = C_{i,x_i}; null (the text's bottom) if no c &lt; A_max does.
    /// <paramref name="trials"/> is c + 1: the number of candidates D_0 .. D_c tried (A_max if none was valid).
    /// </summary>
    internal static byte[]? OneTimeSignature(byte[] seed32, int layer, ulong keyIndex, byte[] message, out ulong trials)
    {
        CheckKey(layer, keyIndex);
        ExpandSeed(seed32, out byte[] s, out byte[] p);
        return OneTimeSignatureCore(s, p, layer, keyIndex, message, out trials);
    }

    private static byte[]? OneTimeSignatureCore(byte[] s, byte[] p, int layer, ulong e, byte[] message, out ulong trials)
    {
        byte[] r0 = Th(p, AddressRnd(layer, e), Cat(s, message));
        BigInteger r0Value = LeInverse(r0);
        BigInteger modulus = BigInteger.One << 128;
        byte[] addressMsg = AddressMsg(layer, e);
        for (ulong c = 0; c < AMax; c++)
        {
            byte[] rho = Le((r0Value + c) % modulus, N);
            byte[] d = Th(p, addressMsg, Cat(message, rho));
            int[] x = Digits(d);
            if (!IsCodeword(x)) continue;
            trials = c + 1;
            byte[][] parts = new byte[1 + V][];
            parts[0] = rho;
            for (int i = 0; i < V; i++) parts[1 + i] = ChainValueCore(s, p, layer, e, i, x[i]);
            return Cat(parts);
        }
        trials = AMax;
        return null;
    }

    /// <summary>
    /// Ots.leaf(l, e, M, rho, y): recomputes D = Th(P, A_msg(l, e), M || rho), null unless it is a codeword x,
    /// walks each y_i from position x_i to position 3, and hashes the ends into the leaf.
    /// </summary>
    private static byte[]? OtsLeaf(byte[] p, int layer, ulong e, byte[] message, byte[] oneTimeSignature)
    {
        byte[] rho = Slice(oneTimeSignature, 0, N);
        byte[] d = Th(p, AddressMsg(layer, e), Cat(message, rho));
        int[] x = Digits(d);
        if (!IsCodeword(x)) return null;
        byte[][] ends = new byte[V][];
        for (int i = 0; i < V; i++)
        {
            byte[] c = Slice(oneTimeSignature, N * (1 + i), N);
            for (int mu = x[i]; mu < 3; mu++) c = ChainStep(p, layer, e, i, mu, c);
            ends[i] = c;
        }
        return LeafFromEnds(p, layer, e, ends);
    }

    // ---- Trees (Section "Trees") ----------------------------------------------------------------------------------

    /// <summary>X^l_{lambda,j} = Th(P, A_node(l, lambda, j), X^l_{lambda-1,2j} || X^l_{lambda-1,2j+1}).</summary>
    private static byte[] NodeFromChildren(byte[] p, int layer, int level, ulong j, byte[] left, byte[] right) =>
        Th(p, AddressNode(layer, level, j), Cat(left, right));

    private const int ParallelLevel = 8;

    private static byte[] NodeCore(byte[] s, byte[] p, int layer, int level, ulong index)
    {
        if (level == 0) return LeafCore(s, p, layer, index);
        if (level <= ParallelLevel)
            return NodeFromChildren(p, layer, level, index,
                NodeCore(s, p, layer, level - 1, 2 * index), NodeCore(s, p, layer, level - 1, 2 * index + 1));

        // A big subtree: its subtrees of level ParallelLevel (recursive as above) in parallel, then the levels above.
        int shift = level - ParallelLevel;
        ulong first = index << shift;
        byte[][] row = new byte[1 << shift][];
        Parallel.For(0, row.Length, k => row[k] = NodeCore(s, p, layer, ParallelLevel, first + (ulong)k));
        for (int lv = ParallelLevel + 1; lv <= level; lv++)
        {
            byte[][] next = new byte[row.Length / 2][];
            ulong firstAtLevel = index << (level - lv);
            for (int k = 0; k < next.Length; k++)
                next[k] = NodeFromChildren(p, layer, lv, firstAtLevel + (ulong)k, row[2 * k], row[2 * k + 1]);
            row = next;
        }
        return row[0];
    }

    /// <summary>
    /// X^l_{level,index}, recursively from the leaves. The bottom layer's node indices are global: level lambda has
    /// 2^(2h-lambda) nodes; the top layer is one tree, level lambda has 2^(h-lambda) nodes.
    /// </summary>
    internal static byte[] Node(byte[] seed32, int layer, int level, ulong index)
    {
        if (layer is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(layer));
        if (level < 0 || level > H) throw new ArgumentOutOfRangeException(nameof(level));
        int bits = (layer == 0 ? 2 * H : H) - level;
        if (index >= 1UL << bits) throw new ArgumentOutOfRangeException(nameof(index));
        ExpandSeed(seed32, out byte[] s, out byte[] p);
        return NodeCore(s, p, layer, level, index);
    }

    /// <summary>
    /// The path of key e: pi_lambda = X^l_{lambda, floor(e/2^lambda) xor 1} for lambda &lt; h, as pi_0 || ... || pi_{h-1}
    /// (256 bytes). Builds the sibling subtrees with <see cref="Node"/>: together 2^h - 1 leaves.
    /// </summary>
    internal static byte[] Path(byte[] seed32, int layer, ulong keyIndex)
    {
        CheckKey(layer, keyIndex);
        byte[][] pi = new byte[H][];
        for (int lambda = 0; lambda < H; lambda++)
            pi[lambda] = Node(seed32, layer, lambda, (keyIndex >> lambda) ^ 1UL);
        return Cat(pi);
    }

    /// <summary>
    /// Tree.fold(l, e, X, pi): V_0 = X, V_{lambda+1} = Th(P, A_node(l, lambda+1, floor(e/2^(lambda+1))),
    /// V_lambda || pi_lambda), the two children swapped when bit lambda of e is one; returns V_h.
    /// </summary>
    private static byte[] Fold(byte[] p, int layer, ulong e, byte[] x, byte[] path)
    {
        byte[] v = x;
        for (int lambda = 0; lambda < H; lambda++)
        {
            byte[] sibling = Slice(path, N * lambda, N);
            ulong j = e >> (lambda + 1);
            bool bitIsOne = ((e >> lambda) & 1UL) == 1UL;
            v = bitIsOne
                ? NodeFromChildren(p, layer, lambda + 1, j, sibling, v)
                : NodeFromChildren(p, layer, lambda + 1, j, v, sibling);
        }
        return v;
    }

    // ---- Key generation, signing (Section "The scheme") -----------------------------------------------------------

    /// <summary>The root X^0_{h,b} of bottom tree b (the message that top key b signs).</summary>
    internal static byte[] BottomRoot(byte[] seed32, ulong b) => Node(seed32, 0, H, b);

    /// <summary>
    /// Key generation's public key pk = (X^1_{h,0}, P), serialised as root || P (32 bytes). Builds the top tree.
    /// </summary>
    internal static byte[] PublicKey(byte[] seed32)
    {
        ExpandSeed(seed32, out _, out byte[] p);
        return Cat(Node(seed32, 1, H, 0), p);
    }

    /// <summary>Sig(sk, idx, m); builds the trees it needs. Null if either Ots.sign failed.</summary>
    internal static byte[]? Sign(byte[] seed32, uint index, byte[] message32) =>
        Sign(seed32, index, message32, out _, out _);

    /// <summary>As <see cref="Sign(byte[], uint, byte[])"/>, with the trial counts of the bottom and the top search.</summary>
    internal static byte[]? Sign(byte[] seed32, uint index, byte[] message32, out ulong trialsBottom, out ulong trialsTop)
    {
        ulong b = index >> H;
        byte[] bottomRoot = BottomRoot(seed32, b);
        byte[] path0 = Path(seed32, 0, index);
        byte[] path1 = Path(seed32, 1, b);
        return SignWithPaths(seed32, index, message32, bottomRoot, path0, path1, out trialsBottom, out trialsTop);
    }

    /// <summary>
    /// Sig(sk, idx, m) when the root of bottom tree b = floor(idx/2^h) and the two paths (256 bytes each: the path of
    /// key idx on the bottom layer, the path of key b on the top layer) are already known.
    /// 1. (rho0, y0) = Ots.sign(0, idx, m); 2. (rho1, y1) = Ots.sign(1, b, X^0_{h,b});
    /// 3. sigma = (idx, rho0, y0, pi0, rho1, y1, pi1), or null if either failed.
    /// </summary>
    internal static byte[]? SignWithPaths(byte[] seed32, uint index, byte[] message32, byte[] bottomRoot, byte[] path0,
        byte[] path1, out ulong trialsBottom, out ulong trialsTop)
    {
        if (message32.Length != MessageLength) throw new ArgumentException("message must be 32 bytes", nameof(message32));
        if (bottomRoot.Length != N) throw new ArgumentException("root must be 16 bytes", nameof(bottomRoot));
        if (path0.Length != PathLength || path1.Length != PathLength) throw new ArgumentException("path must be 256 bytes");
        ulong b = index >> H;
        byte[]? ots0 = OneTimeSignature(seed32, 0, index, message32, out trialsBottom);
        byte[]? ots1 = OneTimeSignature(seed32, 1, b, bottomRoot, out trialsTop);
        if (ots0 == null || ots1 == null) return null;
        return Cat(Le(index, 4), ots0, path0, ots1, path1);
    }

    // ---- Verification (Section "The scheme", Verification) --------------------------------------------------------

    /// <summary>
    /// Ver((root, P), m, sigma): rejects unless sigma is 2404 bytes (here also unless pk is 32 bytes and m is 32 bytes),
    /// parses sigma as idx, (rho0, y0, pi0), (rho1, y1, pi1), computes
    /// X = Fold(0, idx, OtsLeaf(0, idx, m, rho0, y0), pi0) and X' = Fold(1, b, OtsLeaf(1, b, X, rho1, y1), pi1),
    /// and accepts exactly when neither OtsLeaf fails and X' = root.
    /// </summary>
    internal static bool Verify(byte[] publicKey, byte[] message32, byte[] signature)
    {
        if (publicKey.Length != PublicKeyLength || message32.Length != MessageLength || signature.Length != SignatureLength)
            return false;
        byte[] root = Slice(publicKey, 0, N);
        byte[] p = Slice(publicKey, N, N);

        ulong index = (ulong)(BigInteger)LeInverse(Slice(signature, 0, 4));
        ulong b = index >> H;

        byte[] ots0 = Slice(signature, 4, OneTimeSignatureLength);
        byte[] path0 = Slice(signature, 4 + OneTimeSignatureLength, PathLength);
        byte[] ots1 = Slice(signature, 4 + LayerSignatureLength, OneTimeSignatureLength);
        byte[] path1 = Slice(signature, 4 + LayerSignatureLength + OneTimeSignatureLength, PathLength);

        byte[]? leaf0 = OtsLeaf(p, 0, index, message32, ots0);
        if (leaf0 == null) return false;
        byte[] x = Fold(p, 0, index, leaf0, path0);

        byte[]? leaf1 = OtsLeaf(p, 1, b, x, ots1);
        if (leaf1 == null) return false;
        byte[] xPrime = Fold(p, 1, b, leaf1, path1);

        return SameBytes(xPrime, root);
    }
}
