using System.Buffers.Binary;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;

/// <summary>
/// An independent, deliberately literal implementation of leanSPHINCS, written only from the specification text
/// (leanVM doc/lean_sphincs/main.tex at commit 3af32c7) and the FIPS 205 excerpts it refers to. Byte arrays, one hash
/// at a time, BouncyCastle's Keccak, no batching and no caching beyond what the text's cost counts imply (every tree
/// is built once). Section numbers in the comments are those of the specification text; "FIPS" means FIPS 205.
/// </summary>
internal static class LeanSphincsIndependent
{
    // ---------------------------------------------------------------------------------------------------------------
    // Parameters. Section "Hashing and parameters", table of symbols.
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>n = 16, bytes of a hash value.</summary>
    internal const int N = 16;
    /// <summary>w = 2, bits of a chain position (FIPS lg_w); a chain has 2^w = 4 positions.</summary>
    internal const int W = 2;
    /// <summary>v = 64 chains of a one-time key, 8n/w.</summary>
    internal const int V = 64;
    /// <summary>T = 128, the sum of the signed chain positions.</summary>
    internal const int T = 128;
    /// <summary>d = 3 layers of the hypertree.</summary>
    internal const int D = 3;
    /// <summary>h_0, h_1, h_2 = 8, 8, 10: height of a tree of each layer, from the bottom.</summary>
    internal static readonly int[] LayerHeights = [8, 8, 10];
    /// <summary>h_0.</summary>
    internal const int H0 = 8;
    /// <summary>h = 26 = h_0 + h_1 + h_2.</summary>
    internal const int H = 26;
    /// <summary>k = 24 trees of a FORS instance.</summary>
    internal const int K = 24;
    /// <summary>a = 10, height of a FORS tree.</summary>
    internal const int A = 10;
    /// <summary>m = 34 bytes of H_msg: ceil(ka/8) + ceil((h-h0)/8) + ceil(h0/8) = 30 + 3 + 1.</summary>
    internal const int M = 34;
    /// <summary>C_max = 2^32 encoding attempts per layer.</summary>
    internal const long CMax = 1L << 32;
    /// <summary>Bytes of a keccak output, and of SK.seed and SK.prf.</summary>
    internal const int SeedBytes = 32;
    /// <summary>The message is 32 bytes.</summary>
    internal const int MessageBytes = 32;
    /// <summary>The public key PK.seed || PK.root is 32 bytes.</summary>
    internal const int PublicKeyBytes = 2 * N;
    /// <summary>Signature: n + k(1+a)n + d(4+vn) + hn = 16 + 4224 + 3084 + 416 = 7740 (Section "Serialization and cost").</summary>
    internal const int SignatureBytes = N + K * (1 + A) * N + D * (4 + V * N) + H * N;
    /// <summary>The 11 ASCII bytes of "leanSPHINCS": the scheme's name and the context of PRF_msg.</summary>
    internal static readonly byte[] Context = Encoding.ASCII.GetBytes("leanSPHINCS");

    // ---------------------------------------------------------------------------------------------------------------
    // Counters: calls of Keccak-256 and permutations of Keccak-f (an input of r bytes costs floor(r/136)+1).
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>The number of Keccak-256 calls since the last reset.</summary>
    internal static long HashCalls;
    /// <summary>The number of Keccak-f permutations since the last reset.</summary>
    internal static long Permutations;

    internal static void ResetCounters() { HashCalls = 0; Permutations = 0; }

    // ---------------------------------------------------------------------------------------------------------------
    // Byte helpers
    // ---------------------------------------------------------------------------------------------------------------

    internal static byte[] Cat(params byte[][] parts)
    {
        int length = 0;
        foreach (byte[] part in parts) length += part.Length;
        byte[] result = new byte[length];
        int offset = 0;
        foreach (byte[] part in parts) { part.CopyTo(result, offset); offset += part.Length; }
        return result;
    }

    internal static byte[] Slice(byte[] source, int offset, int length) => source.AsSpan(offset, length).ToArray();

    /// <summary>BE_r(z) of the text, as bytes: the unsigned big-endian encoding of z in <paramref name="bytes"/> bytes (FIPS toByte).</summary>
    internal static byte[] Be(ulong z, int bytes)
    {
        byte[] result = new byte[bytes];
        for (int i = bytes - 1; i >= 0; i--) { result[i] = (byte)(z & 0xFF); z >>= 8; }
        return result;
    }

    /// <summary>BE^{-1}: the unsigned big-endian integer of the bytes (FIPS toInt).</summary>
    internal static ulong BeInverse(byte[] bytes)
    {
        ulong result = 0;
        foreach (byte b in bytes) result = (result << 8) | b;
        return result;
    }

    internal static byte[] Trunc(byte[] bytes, int length) => Slice(bytes, 0, length);

    // ---------------------------------------------------------------------------------------------------------------
    // Hashing. Section "Hashing and parameters".
    // Keccak: FIPS 202's 256-bit hash with first padding byte 0x01 instead of 0x06: BouncyCastle's KeccakDigest(256).
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Keccak-256 of the input; counts one call and floor(len/136)+1 permutations.</summary>
    internal static byte[] Keccak256(byte[] input)
    {
        HashCalls++;
        Permutations += input.Length / 136 + 1;
        KeccakDigest digest = new(256);
        digest.BlockUpdate(input, 0, input.Length);
        byte[] output = new byte[32];
        digest.DoFinal(output, 0);
        return output;
    }

    /// <summary>Th(PK.seed, ADRS, M) = Trunc_n(Keccak(PK.seed || ADRS || M)).</summary>
    internal static byte[] Th(byte[] pkSeed, byte[] addr, byte[] message) =>
        Trunc(Keccak256(Cat(pkSeed, addr, message)), N);

    /// <summary>F (an n-byte message) is Th.</summary>
    internal static byte[] HashF(byte[] pkSeed, byte[] addr, byte[] m1) => Th(pkSeed, addr, m1);

    /// <summary>H (a 2n-byte message) is Th.</summary>
    internal static byte[] HashH(byte[] pkSeed, byte[] addr, byte[] m2) => Th(pkSeed, addr, m2);

    /// <summary>T_l (an l*n-byte message) is Th.</summary>
    internal static byte[] HashT(byte[] pkSeed, byte[] addr, byte[] ml) => Th(pkSeed, addr, ml);

    /// <summary>PRF(PK.seed, SK.seed, ADRS) = Th(PK.seed, ADRS, SK.seed): an 80-byte input.</summary>
    internal static byte[] Prf(byte[] pkSeed, byte[] skSeed, byte[] addr) => Th(pkSeed, addr, skSeed);

    /// <summary>PRF_msg(SK.prf, opt_rand, M) = Trunc_n(Keccak(SK.prf || opt_rand || M)); M is the 45-byte framed message.</summary>
    internal static byte[] PrfMsg(byte[] skPrf, byte[] optRand, byte[] framedMessage) =>
        Trunc(Keccak256(Cat(skPrf, optRand, framedMessage)), N);

    /// <summary>M' = BE_8(0) || BE_8(|ctx|) || ctx || M (pure SLH-DSA framing, FIPS Algorithm 22 line 8), ctx = "leanSPHINCS".</summary>
    internal static byte[] FrameMessage(byte[] message) => Cat(Be(0, 1), Be((ulong)Context.Length, 1), Context, message);

    /// <summary>
    /// H_msg(R, PK.seed, PK.root, M) = Trunc_m(Keccak(Z || BE_32(0)) || Keccak(Z || BE_32(1))), Z = R || PK.seed || PK.root || M
    /// (MGF1 on Keccak-256, two calls of 84 bytes, the message unframed). The message digest.
    /// </summary>
    internal static byte[] MessageDigest(byte[] r, byte[] pkSeed, byte[] pkRoot, byte[] message)
    {
        byte[] z = Cat(r, pkSeed, pkRoot, message);
        byte[] block0 = Keccak256(Cat(z, Be(0, 4)));
        byte[] block1 = Keccak256(Cat(z, Be(1, 4)));
        return Trunc(Cat(block0, block1), M);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Keys. Paragraph "Keys".
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>PK.seed = Trunc_n(Keccak("leanSPHINCS" || SK.seed || BE_8(0))): a 44-byte input.</summary>
    internal static byte[] DerivePkSeed(byte[] skSeed) => Trunc(Keccak256(Cat(Context, skSeed, Be(0, 1))), N);

    /// <summary>SK.prf = Keccak("leanSPHINCS" || SK.seed || BE_8(1)): all 32 bytes.</summary>
    internal static byte[] DeriveSkPrf(byte[] skSeed) => Keccak256(Cat(Context, skSeed, Be(1, 1)));

    // ---------------------------------------------------------------------------------------------------------------
    // Addresses. Appendix "Address encoding": enc(l, tau, t, u1, u2, u3) =
    // BE_32(l) || BE_96(tau) || BE_32(t) || BE_32(u1) || BE_32(u2) || BE_32(u3), 32 bytes.
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>enc(l, tau, t, u1, u2, u3).</summary>
    internal static byte[] Address(uint layer, ulong tree, uint type, uint u1, uint u2, uint u3) =>
        Cat(Be(layer, 4), Be(0, 4), Be(tree, 8) /* BE_96(tau): 4 zero bytes then the 8 bytes of tau */, Be(type, 4),
            Be(u1, 4), Be(u2, 4), Be(u3, 4));

    /// <summary>addr_chain(K, i, mu) = enc(l, tau, 0, e, i, mu) (WOTS_HASH): the step that leaves position mu of chain i.</summary>
    internal static byte[] AddrChain(uint l, ulong tau, uint e, uint i, uint mu) => Address(l, tau, 0, e, i, mu);

    /// <summary>addr_pk(K) = enc(l, tau, 1, e, 0, 0) (WOTS_PK).</summary>
    internal static byte[] AddrPk(uint l, ulong tau, uint e) => Address(l, tau, 1, e, 0, 0);

    /// <summary>addr_node(l, tau, z, j) = enc(l, tau, 2, 0, z, j) (TREE).</summary>
    internal static byte[] AddrNode(uint l, ulong tau, uint z, uint j) => Address(l, tau, 2, 0, z, j);

    /// <summary>addr_fors(idx, z, j) = enc(0, tau, 3, e, z, j) (FORS_TREE), (tau, e) = K_0(idx) without the layer.</summary>
    internal static byte[] AddrFors(ulong idx, uint z, uint j)
    {
        (ulong tau, uint e) = KeyOf(0, idx);
        return Address(0, tau, 3, e, z, j);
    }

    /// <summary>addr_roots(idx) = enc(0, tau, 4, e, 0, 0) (FORS_ROOTS).</summary>
    internal static byte[] AddrRoots(ulong idx)
    {
        (ulong tau, uint e) = KeyOf(0, idx);
        return Address(0, tau, 4, e, 0, 0);
    }

    /// <summary>addr_prf(K, i) = enc(l, tau, 5, e, i, 0) (WOTS_PRF).</summary>
    internal static byte[] AddrPrf(uint l, ulong tau, uint e, uint i) => Address(l, tau, 5, e, i, 0);

    /// <summary>addr_fprf(idx, j) = enc(0, tau, 6, e, 0, j) (FORS_PRF).</summary>
    internal static byte[] AddrFprf(ulong idx, uint j)
    {
        (ulong tau, uint e) = KeyOf(0, idx);
        return Address(0, tau, 6, e, 0, j);
    }

    /// <summary>addr_enc(K) = enc(l, tau, 7, e, 0, 0) (the WOTS+C encoding's own type, no FIPS counterpart).</summary>
    internal static byte[] AddrEnc(uint l, ulong tau, uint e) => Address(l, tau, 7, e, 0, 0);

    // ---------------------------------------------------------------------------------------------------------------
    // Indices. Section "The hypertree": K_l(idx) = (l, floor(idx / 2^(beta_l + h_l)), floor(idx / 2^beta_l) mod 2^h_l),
    // beta_l = h_0 + ... + h_(l-1).
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>The tree tau and leaf e of the key K_l(idx) on layer l.</summary>
    internal static (ulong Tau, uint E) KeyOf(int l, ulong idx)
    {
        int beta = 0;
        for (int q = 0; q < l; q++) beta += LayerHeights[q];
        ulong tau = idx >> (beta + LayerHeights[l]);
        uint e = (uint)((idx >> beta) & ((1UL << LayerHeights[l]) - 1));
        return (tau, e);
    }

    /// <summary>FIPS base_2^b (Algorithm 4): the first outLen integers of b bits of x, most significant bits first.</summary>
    internal static int[] Base2b(byte[] x, int b, int outLen)
    {
        int index = 0, bits = 0;
        ulong total = 0;
        int[] result = new int[outLen];
        for (int output = 0; output < outLen; output++)
        {
            while (bits < b) { total = (total << 8) + x[index]; index++; bits += 8; }
            bits -= b;
            result[output] = (int)((total >> bits) & ((1UL << b) - 1));
        }
        return result;
    }

    /// <summary>
    /// Paragraph "The digest": the 34 bytes g_0..g_33 give md = g_0..g_29 (30 bytes), (s_0..s_(k-1)) = base_2^b(md, a, k),
    /// idx = 2^h0 * (BE^{-1}(g_30 || g_31 || g_32) mod 2^(h-h0)) + (g_33 mod 2^h0).
    /// </summary>
    internal static void SplitDigest(byte[] digest, out int[] forsIndices, out ulong idx)
    {
        byte[] md = Slice(digest, 0, 30);
        forsIndices = Base2b(md, A, K);
        ulong tree = BeInverse(Slice(digest, 30, 3)) & ((1UL << (H - H0)) - 1);
        ulong leaf = digest[33] & ((1UL << H0) - 1);
        idx = (tree << H0) + leaf;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // WOTS+C. Section "WOTS+C: signing with hash chains". Key K = (l, tau, e).
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>C_{i,0} = PRF(PK.seed, SK.seed, addr_prf(K, i)).</summary>
    internal static byte[] WotsSecret(byte[] skSeed, byte[] pkSeed, uint l, ulong tau, uint e, uint i) =>
        Prf(pkSeed, skSeed, AddrPrf(l, tau, e, i));

    /// <summary>The chain recurrence from position <paramref name="from"/> to <paramref name="to"/>: C_{i,mu+1} = F(PK.seed, addr_chain(K, i, mu), C_{i,mu}).</summary>
    internal static byte[] WotsChainSteps(byte[] pkSeed, uint l, ulong tau, uint e, uint i, byte[] value, int from, int to)
    {
        byte[] current = value;
        for (int mu = from; mu < to; mu++) current = HashF(pkSeed, AddrChain(l, tau, e, i, (uint)mu), current);
        return current;
    }

    /// <summary>C_{i,position}: the value of chain i at a position 0..3, computed from the secret.</summary>
    internal static byte[] WotsChainValue(byte[] skSeed, byte[] pkSeed, uint l, ulong tau, uint e, uint i, int position) =>
        WotsChainSteps(pkSeed, l, tau, e, i, WotsSecret(skSeed, pkSeed, l, tau, e, i), 0, position);

    /// <summary>The public key (the Merkle leaf) X_{0,e} = T_v(PK.seed, addr_pk(K), C_{0,3} || ... || C_{v-1,3}).</summary>
    internal static byte[] WotsPublicKey(byte[] skSeed, byte[] pkSeed, uint l, ulong tau, uint e)
    {
        byte[][] ends = new byte[V][];
        for (uint i = 0; i < V; i++) ends[i] = WotsChainValue(skSeed, pkSeed, l, tau, e, i, 3);
        return HashT(pkSeed, AddrPk(l, tau, e), Cat(ends));
    }

    /// <summary>
    /// Enc(K, M, c): D = Th(PK.seed, addr_enc(K), M || BE_32(c)); x_i = floor(D_{floor(i/4)} / 2^(6 - 2(i mod 4))) mod 4;
    /// returns x if the sum is T, null (bottom) otherwise.
    /// </summary>
    internal static int[]? WotsEncode(byte[] pkSeed, uint l, ulong tau, uint e, byte[] m, uint c)
    {
        byte[] digest = Th(pkSeed, AddrEnc(l, tau, e), Cat(m, Be(c, 4)));
        int[] x = new int[V];
        int sum = 0;
        for (int i = 0; i < V; i++)
        {
            x[i] = (digest[i / 4] >> (6 - 2 * (i % 4))) & 3;
            sum += x[i];
        }
        return sum == T ? x : null;
    }

    /// <summary>
    /// WotsSign's search: tries c = 0, 1, ... in order and takes the first c with Enc != bottom. Returns the counter and
    /// the positions; <paramref name="trials"/> is the number of encodings evaluated (c + 1). Throws if all C_max fail.
    /// </summary>
    private static uint CounterSearchCore(byte[] pkSeed, uint l, ulong tau, uint e, byte[] m, out int[] positions, out long trials)
    {
        for (long c = 0; c < CMax; c++)
        {
            int[]? x = WotsEncode(pkSeed, l, tau, e, m, (uint)c);
            if (x != null) { positions = x; trials = c + 1; return (uint)c; }
        }
        throw new InvalidOperationException("counter search exhausted");
    }

    /// <summary>The least counter c with Enc(K, M, c) != bottom, and the number of trials (c + 1).</summary>
    internal static uint CounterSearch(byte[] pkSeed, uint l, ulong tau, uint e, byte[] m, out long trials) =>
        CounterSearchCore(pkSeed, l, tau, e, m, out _, out trials);

    /// <summary>Wots.sign(K, M): (c, sigma) with sigma_i = C_{i,x_i}; sigma is the v chain values in chain order (v*n bytes).</summary>
    internal static byte[] WotsSign(byte[] skSeed, byte[] pkSeed, uint l, ulong tau, uint e, byte[] m, out uint counter, out long trials)
    {
        counter = CounterSearchCore(pkSeed, l, tau, e, m, out int[] x, out trials);
        byte[][] sigma = new byte[V][];
        for (uint i = 0; i < V; i++) sigma[i] = WotsChainValue(skSeed, pkSeed, l, tau, e, i, x[i]);
        return Cat(sigma);
    }

    /// <summary>
    /// Wots.leaf(K, M, c, sigma): x = Enc(K, M, c) (null if bottom), C'_{i,x_i} = sigma_i, chains up to position 3,
    /// then T_v(PK.seed, addr_pk(K), C'_{0,3} || ... ). Returns null if the encoding fails.
    /// </summary>
    internal static byte[]? WotsLeaf(byte[] pkSeed, uint l, ulong tau, uint e, byte[] m, uint c, byte[] sigma)
    {
        int[]? x = WotsEncode(pkSeed, l, tau, e, m, c);
        if (x == null) return null;
        byte[][] ends = new byte[V][];
        for (uint i = 0; i < V; i++)
            ends[i] = WotsChainSteps(pkSeed, l, tau, e, i, Slice(sigma, (int)i * N, N), x[i], 3);
        return HashT(pkSeed, AddrPk(l, tau, e), Cat(ends));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Trees of the hypertree. Section "The hypertree": X_{0,e} = the WOTS+C public key, and for 1 <= z <= h_l,
    // X_{z,j} = H(PK.seed, addr_node(l, tau, z, j), X_{z-1,2j} || X_{z-1,2j+1}). Root X_{h_l,0}.
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>A node X^{l,tau}_{z,j} by recursion, as FIPS xmss_node (every call recomputes the subtree).</summary>
    internal static byte[] TreeNode(byte[] skSeed, byte[] pkSeed, uint l, ulong tau, uint z, uint j)
    {
        if (z == 0) return WotsPublicKey(skSeed, pkSeed, l, tau, j);
        byte[] left = TreeNode(skSeed, pkSeed, l, tau, z - 1, 2 * j);
        byte[] right = TreeNode(skSeed, pkSeed, l, tau, z - 1, 2 * j + 1);
        return HashH(pkSeed, AddrNode(l, tau, z, j), Cat(left, right));
    }

    /// <summary>The root X^{l,tau}_{h_l,0} of a tree (by recursion).</summary>
    internal static byte[] TreeRoot(byte[] skSeed, byte[] pkSeed, uint l, ulong tau) =>
        TreeNode(skSeed, pkSeed, l, tau, (uint)LayerHeights[l], 0);

    /// <summary>All nodes of a tree, each computed once: result[z][j] = X^{l,tau}_{z,j}.</summary>
    internal static byte[][][] TreeLevels(byte[] skSeed, byte[] pkSeed, uint l, ulong tau)
    {
        int height = LayerHeights[(int)l];
        byte[][][] levels = new byte[height + 1][][];
        levels[0] = new byte[1 << height][];
        for (uint e = 0; e < 1u << height; e++) levels[0][e] = WotsPublicKey(skSeed, pkSeed, l, tau, e);
        for (int z = 1; z <= height; z++)
        {
            levels[z] = new byte[1 << (height - z)][];
            for (uint j = 0; j < levels[z].Length; j++)
                levels[z][j] = HashH(pkSeed, AddrNode(l, tau, (uint)z, j), Cat(levels[z - 1][2 * j], levels[z - 1][2 * j + 1]));
        }
        return levels;
    }

    /// <summary>The authentication path P_z = X_{z, floor(e/2^z) xor 1}, from the leaf up (h_l * n bytes).</summary>
    internal static byte[] TreePath(byte[][][] levels, uint e)
    {
        int height = levels.Length - 1;
        byte[][] path = new byte[height][];
        for (int z = 0; z < height; z++) path[z] = levels[z][(e >> z) ^ 1];
        return Cat(path);
    }

    /// <summary>
    /// Tree.fold(K, Q_0, P): for 0 <= z < h_l, j = floor(e / 2^(z+1)), Q_{z+1} = H(.., addr_node(l, tau, z+1, j), Q_z || P_z)
    /// if bit z of e is zero, else H(.., P_z || Q_z). Returns Q_{h_l}.
    /// </summary>
    internal static byte[] TreeFold(byte[] pkSeed, uint l, ulong tau, uint e, byte[] leaf, byte[] path)
    {
        byte[] q = leaf;
        for (int z = 0; z < LayerHeights[(int)l]; z++)
        {
            uint j = e >> (z + 1);
            byte[] p = Slice(path, z * N, N);
            byte[] address = AddrNode(l, tau, (uint)z + 1, j);
            q = ((e >> z) & 1) == 0 ? HashH(pkSeed, address, Cat(q, p)) : HashH(pkSeed, address, Cat(p, q));
        }
        return q;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // FORS. Section "FORS: signing the digest". The instance of idx has addresses with layer 0, tree tau, key pair e of
    // K_0(idx). Tree kappa < k, leaf s < 2^a; node j at height z of tree kappa has tree index kappa * 2^(a-z) + j.
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>sk_{kappa,s} = PRF(PK.seed, SK.seed, addr_fprf(idx, kappa * 2^a + s)).</summary>
    internal static byte[] ForsSecret(byte[] skSeed, byte[] pkSeed, ulong idx, int kappa, int s) =>
        Prf(pkSeed, skSeed, AddrFprf(idx, (uint)(kappa * (1 << A) + s)));

    /// <summary>Y^kappa_{0,s} = F(PK.seed, addr_fors(idx, 0, kappa * 2^a + s), sk_{kappa,s}).</summary>
    internal static byte[] ForsLeaf(byte[] skSeed, byte[] pkSeed, ulong idx, int kappa, int s) =>
        HashF(pkSeed, AddrFors(idx, 0, (uint)(kappa * (1 << A) + s)), ForsSecret(skSeed, pkSeed, idx, kappa, s));

    /// <summary>A node Y^kappa_{z,j} by recursion (FIPS fors_node): Y_{z,j} = H(.., addr_fors(idx, z, kappa * 2^(a-z) + j), Y_{z-1,2j} || Y_{z-1,2j+1}).</summary>
    internal static byte[] ForsNode(byte[] skSeed, byte[] pkSeed, ulong idx, int kappa, int z, int j)
    {
        if (z == 0) return ForsLeaf(skSeed, pkSeed, idx, kappa, j);
        byte[] left = ForsNode(skSeed, pkSeed, idx, kappa, z - 1, 2 * j);
        byte[] right = ForsNode(skSeed, pkSeed, idx, kappa, z - 1, 2 * j + 1);
        return HashH(pkSeed, AddrFors(idx, (uint)z, (uint)(kappa * (1 << (A - z)) + j)), Cat(left, right));
    }

    /// <summary>The root Y^kappa_{a,0} of a FORS tree (by recursion).</summary>
    internal static byte[] ForsTreeRoot(byte[] skSeed, byte[] pkSeed, ulong idx, int kappa) => ForsNode(skSeed, pkSeed, idx, kappa, A, 0);

    /// <summary>All nodes of a FORS tree and all its secrets, each computed once: levels[z][j], secrets[s].</summary>
    internal static byte[][][] ForsTreeLevels(byte[] skSeed, byte[] pkSeed, ulong idx, int kappa, out byte[][] secrets)
    {
        byte[][][] levels = new byte[A + 1][][];
        secrets = new byte[1 << A][];
        levels[0] = new byte[1 << A][];
        for (int s = 0; s < 1 << A; s++)
        {
            secrets[s] = ForsSecret(skSeed, pkSeed, idx, kappa, s);
            levels[0][s] = HashF(pkSeed, AddrFors(idx, 0, (uint)(kappa * (1 << A) + s)), secrets[s]);
        }
        for (int z = 1; z <= A; z++)
        {
            levels[z] = new byte[1 << (A - z)][];
            for (int j = 0; j < levels[z].Length; j++)
                levels[z][j] = HashH(pkSeed, AddrFors(idx, (uint)z, (uint)(kappa * (1 << (A - z)) + j)), Cat(levels[z - 1][2 * j], levels[z - 1][2 * j + 1]));
        }
        return levels;
    }

    /// <summary>Fors.key(idx) = T_k(PK.seed, addr_roots(idx), Y^0_{a,0} || ... || Y^{k-1}_{a,0}), by recursion.</summary>
    internal static byte[] ForsPublicKey(byte[] skSeed, byte[] pkSeed, ulong idx)
    {
        byte[][] roots = new byte[K][];
        for (int kappa = 0; kappa < K; kappa++) roots[kappa] = ForsTreeRoot(skSeed, pkSeed, idx, kappa);
        return HashT(pkSeed, AddrRoots(idx), Cat(roots));
    }

    /// <summary>
    /// Fors.sign(idx, s): per tree the secret sk_{kappa,s_kappa} then the path (Y^kappa_{z, floor(s_kappa/2^z) xor 1}) for
    /// 0 <= z < a, from the leaf up: (1+a)*n bytes per tree, k trees in order. Also returns Fors.key(idx).
    /// </summary>
    internal static byte[] ForsSign(byte[] skSeed, byte[] pkSeed, ulong idx, int[] s, out byte[] forsKey)
    {
        byte[][] roots = new byte[K][];
        byte[][] parts = new byte[K * (1 + A)][];
        for (int kappa = 0; kappa < K; kappa++)
        {
            byte[][][] levels = ForsTreeLevels(skSeed, pkSeed, idx, kappa, out byte[][] secrets);
            roots[kappa] = levels[A][0];
            parts[kappa * (1 + A)] = secrets[s[kappa]];
            for (int z = 0; z < A; z++) parts[kappa * (1 + A) + 1 + z] = levels[z][(s[kappa] >> z) ^ 1];
        }
        forsKey = HashT(pkSeed, AddrRoots(idx), Cat(roots));
        return Cat(parts);
    }

    /// <summary>
    /// Fors.recover(idx, s, opening) = FIPS fors_pkFromSig: hashes each secret into its leaf, folds it to the tree's root
    /// with the bits of s_kappa and the tree's node addresses, then T_k of the k roots.
    /// </summary>
    internal static byte[] ForsPkFromSig(byte[] pkSeed, ulong idx, int[] s, byte[] forsSignature)
    {
        byte[][] roots = new byte[K][];
        for (int kappa = 0; kappa < K; kappa++)
        {
            int offset = kappa * (1 + A) * N;
            byte[] node = HashF(pkSeed, AddrFors(idx, 0, (uint)(kappa * (1 << A) + s[kappa])), Slice(forsSignature, offset, N));
            for (int z = 0; z < A; z++)
            {
                byte[] sibling = Slice(forsSignature, offset + (1 + z) * N, N);
                uint nodeIndex = (uint)(kappa * (1 << (A - z - 1)) + (s[kappa] >> (z + 1)));
                byte[] address = AddrFors(idx, (uint)z + 1, nodeIndex);
                node = ((s[kappa] >> z) & 1) == 0 ? HashH(pkSeed, address, Cat(node, sibling)) : HashH(pkSeed, address, Cat(sibling, node));
            }
            roots[kappa] = node;
        }
        return HashT(pkSeed, AddrRoots(idx), Cat(roots));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The scheme. Section "The signature scheme".
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Gen for a given SK.seed: derives PK.seed and SK.prf, builds the top tree (layer 2, tree 0, FIPS slh_keygen_internal) and
    /// returns PK = PK.seed || PK.root in <paramref name="publicKey"/>. Returns SK.prf (the other derived secret; SK = SK.seed).
    /// </summary>
    internal static byte[] KeyGen(byte[] skSeed, out byte[] publicKey)
    {
        byte[] pkSeed = DerivePkSeed(skSeed);
        byte[] skPrf = DeriveSkPrf(skSeed);
        byte[] pkRoot = TreeRoot(skSeed, pkSeed, D - 1, 0);
        publicKey = Cat(pkSeed, pkRoot);
        return skPrf;
    }

    /// <summary>
    /// Sig(SK, M) for a 32-byte message: R = PRF_msg(SK.prf, PK.seed, M'); idx and s from H_msg; the FORS opening and
    /// M_0 = Fors.key(idx); for l = 0, 1, 2: (c_l, sigma_l) = Wots.sign(K_l(idx), M_l), the path P_l, M_{l+1} = the tree's root.
    /// Signature: R, the opening, then per layer BE_32(c_l), sigma_l (chain order), P_l (leaf up).
    /// </summary>
    internal static byte[] Sign(byte[] skSeed, byte[] message32) => Sign(skSeed, message32, out _);

    /// <summary>As <see cref="Sign(byte[], byte[])"/>; <paramref name="counters"/> are c_0, c_1, c_2.</summary>
    internal static byte[] Sign(byte[] skSeed, byte[] message32, out uint[] counters)
    {
        if (message32.Length != MessageBytes) throw new ArgumentException("the message is 32 bytes");
        byte[] pkSeed = DerivePkSeed(skSeed);
        byte[] skPrf = DeriveSkPrf(skSeed);
        byte[][][] topTree = TreeLevels(skSeed, pkSeed, D - 1, 0);
        byte[] pkRoot = topTree[LayerHeights[D - 1]][0];

        byte[] r = PrfMsg(skPrf, pkSeed, FrameMessage(message32));
        byte[] digest = MessageDigest(r, pkSeed, pkRoot, message32);
        SplitDigest(digest, out int[] s, out ulong idx);

        byte[] forsSignature = ForsSign(skSeed, pkSeed, idx, s, out byte[] mCurrent);
        List<byte[]> parts = [r, forsSignature];
        counters = new uint[D];
        for (int l = 0; l < D; l++)
        {
            (ulong tau, uint e) = KeyOf(l, idx);
            byte[] sigma = WotsSign(skSeed, pkSeed, (uint)l, tau, e, mCurrent, out uint c, out _);
            counters[l] = c;
            byte[][][] levels = l == D - 1 ? topTree : TreeLevels(skSeed, pkSeed, (uint)l, tau);
            parts.Add(Be(c, 4));
            parts.Add(sigma);
            parts.Add(TreePath(levels, e));
            mCurrent = levels[LayerHeights[l]][0];
        }
        byte[] signature = Cat(parts.ToArray());
        if (signature.Length != SignatureBytes) throw new InvalidOperationException("signature length");
        return signature;
    }

    /// <summary>
    /// Ver(PK, M, sigma): rejects a wrong length; extracts idx and s from H_msg; M_0 = Fors.recover; for l = 0, 1, 2:
    /// X_l = Wots.leaf(K_l(idx), M_l, c_l, sigma_l) (reject on bottom), M_{l+1} = Tree.fold(K_l(idx), X_l, P_l); accepts
    /// exactly when M_3 = PK.root. A public key or message of the wrong length is rejected too (the text is silent).
    /// </summary>
    internal static bool Verify(byte[] publicKey, byte[] message32, byte[] signature)
    {
        if (publicKey.Length != PublicKeyBytes || message32.Length != MessageBytes || signature.Length != SignatureBytes) return false;
        byte[] pkSeed = Slice(publicKey, 0, N);
        byte[] pkRoot = Slice(publicKey, N, N);
        byte[] r = Slice(signature, 0, N);
        byte[] forsSignature = Slice(signature, N, K * (1 + A) * N);

        byte[] digest = MessageDigest(r, pkSeed, pkRoot, message32);
        SplitDigest(digest, out int[] s, out ulong idx);
        byte[] mCurrent = ForsPkFromSig(pkSeed, idx, s, forsSignature);

        int offset = N + K * (1 + A) * N;
        for (int l = 0; l < D; l++)
        {
            (ulong tau, uint e) = KeyOf(l, idx);
            uint c = (uint)BeInverse(Slice(signature, offset, 4));
            byte[] sigma = Slice(signature, offset + 4, V * N);
            byte[] path = Slice(signature, offset + 4 + V * N, LayerHeights[l] * N);
            offset += 4 + V * N + LayerHeights[l] * N;
            byte[]? leaf = WotsLeaf(pkSeed, (uint)l, tau, e, mCurrent, c, sigma);
            if (leaf == null) return false;
            mCurrent = TreeFold(pkSeed, (uint)l, tau, e, leaf, path);
        }
        return mCurrent.AsSpan().SequenceEqual(pkRoot);
    }
}
