using System.Text;
using Org.BouncyCastle.Crypto.Digests;

/// <summary>
/// A deliberately plain second implementation of leanSPHINCS, written line by line from the specification text
/// (leanVM, doc/lean_sphincs/main.tex at commit 3af32c7) and from FIPS 205 where that text defers to it. It uses
/// byte arrays, BouncyCastle's Keccak-256 and no batching, and it shares no code with the library. The section
/// names in the comments are those of the specification.
/// </summary>
internal static class LeanSphincsReference
{
    // Section 2, the parameter table.
    private const int N = 16;          // bytes of a hash value
    private const int W = 2;           // bits of a chain position
    private const int V = 64;          // chains of a one-time key
    private const int T = 128;         // sum of the signed chain positions
    private const int D = 3;           // layers of the hypertree
    private static readonly int[] Hl = [8, 8, 10]; // heights of the layers from the bottom
    private const int H = 26;          // h0 + h1 + h2
    private const int K = 24;          // trees of a FORS instance
    private const int A = 10;          // height of a FORS tree
    private const int M = 34;          // bytes of Hmsg
    private const ulong CMax = 1UL << 32;

    internal const int PublicKeySize = 2 * N;
    internal const int SignatureSize = N + K * (1 + A) * N + D * (4 + V * N) + H * N;

    private static readonly byte[] Name = Encoding.ASCII.GetBytes("leanSPHINCS");

    // Notation of Section 2.

    private static byte[] Cat(params byte[][] parts)
    {
        List<byte> all = [];
        foreach (byte[] part in parts) all.AddRange(part);
        return all.ToArray();
    }

    /// <summary>BE_r(z): the unsigned r-bit big-endian encoding of z.</summary>
    private static byte[] BE(ulong z, int r)
    {
        byte[] output = new byte[r / 8];
        for (int i = output.Length - 1; i >= 0; i--)
        {
            output[i] = (byte)z;
            z >>= 8;
        }
        return output;
    }

    /// <summary>Permutations of Keccak-f done so far, counted as Section 6.4 does: floor(r / 136) + 1 per input of r bytes.</summary>
    internal static long Permutations;

    /// <summary>Keccak-256 with the original padding (first padding byte 0x01).</summary>
    private static byte[] Keccak(byte[] input)
    {
        Permutations += input.Length / 136 + 1;
        KeccakDigest digest = new(256);
        digest.BlockUpdate(input, 0, input.Length);
        byte[] output = new byte[32];
        digest.DoFinal(output, 0);
        return output;
    }

    private static byte[] Trunc(byte[] x, int r) => x[..r];

    // Appendix A: enc(l, tau, t, u1, u2, u3).
    private static byte[] Enc(uint l, ulong tau, uint t, uint u1, uint u2, uint u3) =>
        Cat(BE(l, 32), BE(tau, 96), BE(t, 32), BE(u1, 32), BE(u2, 32), BE(u3, 32));

    private static byte[] AdrsChain(Key k, int i, int mu) => Enc((uint)k.L, k.Tau, 0, (uint)k.E, (uint)i, (uint)mu);
    private static byte[] AdrsPk(Key k) => Enc((uint)k.L, k.Tau, 1, (uint)k.E, 0, 0);
    private static byte[] AdrsNode(int l, ulong tau, int z, long j) => Enc((uint)l, tau, 2, 0, (uint)z, (uint)j);
    private static byte[] AdrsFors(Key k0, int z, long j) => Enc(0, k0.Tau, 3, (uint)k0.E, (uint)z, (uint)j);
    private static byte[] AdrsRoots(Key k0) => Enc(0, k0.Tau, 4, (uint)k0.E, 0, 0);
    private static byte[] AdrsPrf(Key k, int i) => Enc((uint)k.L, k.Tau, 5, (uint)k.E, (uint)i, 0);
    private static byte[] AdrsFprf(Key k0, long j) => Enc(0, k0.Tau, 6, (uint)k0.E, 0, (uint)j);
    private static byte[] AdrsEnc(Key k) => Enc((uint)k.L, k.Tau, 7, (uint)k.E, 0, 0);

    // Section 2: Th, PRF, PRFmsg, Hmsg.

    private static byte[] Th(byte[] pkSeed, byte[] adrs, byte[] m) => Trunc(Keccak(Cat(pkSeed, adrs, m)), N);

    private static byte[] Prf(byte[] pkSeed, byte[] skSeed, byte[] adrs) => Th(pkSeed, adrs, skSeed);

    private static byte[] PrfMsg(byte[] skPrf, byte[] optRand, byte[] m) => Trunc(Keccak(Cat(skPrf, optRand, m)), N);

    private static byte[] FramedMessage(byte[] message)
    {
        byte[] ctx = Name; // the 11 ASCII bytes of "leanSPHINCS"
        return Cat(BE(0, 8), BE((ulong)ctx.Length, 8), ctx, message);
    }

    private static byte[] Hmsg(byte[] r, byte[] pkSeed, byte[] pkRoot, byte[] message)
    {
        byte[] z = Cat(r, pkSeed, pkRoot, message);
        return Trunc(Cat(Keccak(Cat(z, BE(0, 32))), Keccak(Cat(z, BE(1, 32)))), M);
    }

    // Section 2, Keys.

    private static byte[] DerivePkSeed(byte[] skSeed) => Trunc(Keccak(Cat(Name, skSeed, BE(0, 8))), N);

    private static byte[] DeriveSkPrf(byte[] skSeed) => Keccak(Cat(Name, skSeed, BE(1, 8)));

    private readonly record struct Key(int L, ulong Tau, long E);

    private sealed record Ctx(byte[] SkSeed, byte[] PkSeed);

    // Section 3, WOTS+C.

    private static byte[] Chain(Ctx c, Key k, int i, int position)
    {
        byte[] value = Prf(c.PkSeed, c.SkSeed, AdrsPrf(k, i));            // C_{i,0}
        for (int mu = 0; mu < position; mu++) value = Th(c.PkSeed, AdrsChain(k, i, mu), value); // C_{i,mu+1}
        return value;
    }

    private static byte[] WotsPublicLeaf(Ctx c, Key k)
    {
        byte[][] ends = new byte[V][];
        for (int i = 0; i < V; i++) ends[i] = Chain(c, k, i, (1 << W) - 1);
        return Th(c.PkSeed, AdrsPk(k), Cat(ends));
    }

    /// <summary>Enc(K, M, c): the positions, or null for failure.</summary>
    private static int[]? Encode(byte[] pkSeed, Key k, byte[] m, uint counter)
    {
        byte[] d = Th(pkSeed, AdrsEnc(k), Cat(m, BE(counter, 32)));
        int[] x = new int[V];
        int sum = 0;
        for (int i = 0; i < V; i++)
        {
            x[i] = (d[i / 4] >> (6 - 2 * (i % 4))) % 4;
            sum += x[i];
        }
        return sum == T ? x : null;
    }

    private static (uint Counter, byte[][] Sigma) WotsSign(Ctx c, Key k, byte[] m)
    {
        for (ulong counter = 0; counter < CMax; counter++)
        {
            int[]? x = Encode(c.PkSeed, k, m, (uint)counter);
            if (x is null) continue;
            byte[][] sigma = new byte[V][];
            for (int i = 0; i < V; i++) sigma[i] = Chain(c, k, i, x[i]);
            return ((uint)counter, sigma);
        }
        throw new InvalidOperationException("every counter failed");
    }

    private static byte[]? WotsLeaf(byte[] pkSeed, Key k, byte[] m, uint counter, byte[][] sigma)
    {
        int[]? x = Encode(pkSeed, k, m, counter);
        if (x is null) return null;
        byte[][] ends = new byte[V][];
        for (int i = 0; i < V; i++)
        {
            byte[] value = sigma[i];
            for (int mu = x[i]; mu < (1 << W) - 1; mu++) value = Th(pkSeed, AdrsChain(k, i, mu), value);
            ends[i] = value;
        }
        return Th(pkSeed, AdrsPk(k), Cat(ends));
    }

    // Section 4, the hypertree.

    /// <summary>All nodes X^{l,tau}_{z,j} of a tree: nodes[z][j].</summary>
    private static byte[][][] BuildTree(Ctx c, int l, ulong tau)
    {
        int h = Hl[l];
        byte[][][] nodes = new byte[h + 1][][];
        nodes[0] = new byte[1 << h][];
        for (int e = 0; e < 1 << h; e++) nodes[0][e] = WotsPublicLeaf(c, new Key(l, tau, e));
        for (int z = 1; z <= h; z++)
        {
            nodes[z] = new byte[1 << (h - z)][];
            for (int j = 0; j < 1 << (h - z); j++)
                nodes[z][j] = Th(c.PkSeed, AdrsNode(l, tau, z, j), Cat(nodes[z - 1][2 * j], nodes[z - 1][2 * j + 1]));
        }
        return nodes;
    }

    private static Key KeyAt(int l, ulong idx)
    {
        int beta = 0;
        for (int i = 0; i < l; i++) beta += Hl[i];
        return new Key(l, idx / (1UL << (beta + Hl[l])), (long)(idx / (1UL << beta) % (1UL << Hl[l])));
    }

    private static byte[][] AuthPath(byte[][][] nodes, int h, long e)
    {
        byte[][] path = new byte[h][];
        for (int z = 0; z < h; z++) path[z] = nodes[z][(e >> z) ^ 1];
        return path;
    }

    private static byte[] TreeFold(byte[] pkSeed, Key k, byte[] q0, byte[][] path)
    {
        byte[] q = q0;
        for (int z = 0; z < Hl[k.L]; z++)
        {
            long j = k.E >> (z + 1);
            byte[] adrs = AdrsNode(k.L, k.Tau, z + 1, j);
            q = ((k.E >> z) & 1) == 0 ? Th(pkSeed, adrs, Cat(q, path[z])) : Th(pkSeed, adrs, Cat(path[z], q));
        }
        return q;
    }

    // Section 5, FORS.

    private static byte[] ForsSecret(Ctx c, Key k0, int kappa, int s) => Prf(c.PkSeed, c.SkSeed, AdrsFprf(k0, ((long)kappa << A) + s));

    /// <summary>All nodes Y^kappa_{z,j} of a FORS tree, nodes[z][j], and its secrets sk_{kappa,s}.</summary>
    private static (byte[][][] Nodes, byte[][] Secrets) BuildForsTree(Ctx c, Key k0, int kappa)
    {
        byte[][][] nodes = new byte[A + 1][][];
        byte[][] secrets = new byte[1 << A][];
        nodes[0] = new byte[1 << A][];
        for (int s = 0; s < 1 << A; s++)
        {
            secrets[s] = ForsSecret(c, k0, kappa, s);
            nodes[0][s] = Th(c.PkSeed, AdrsFors(k0, 0, ((long)kappa << A) + s), secrets[s]);
        }
        for (int z = 1; z <= A; z++)
        {
            nodes[z] = new byte[1 << (A - z)][];
            for (int j = 0; j < 1 << (A - z); j++)
                nodes[z][j] = Th(c.PkSeed, AdrsFors(k0, z, ((long)kappa << (A - z)) + j), Cat(nodes[z - 1][2 * j], nodes[z - 1][2 * j + 1]));
        }
        return (nodes, secrets);
    }

    private static byte[] ForsRecover(byte[] pkSeed, Key k0, int[] s, byte[][] secrets, byte[][][] paths)
    {
        byte[][] roots = new byte[K][];
        for (int kappa = 0; kappa < K; kappa++)
        {
            long leaf = ((long)kappa << A) + s[kappa];
            byte[] q = Th(pkSeed, AdrsFors(k0, 0, leaf), secrets[kappa]);
            for (int z = 0; z < A; z++)
            {
                long j = ((long)kappa << (A - z - 1)) + (s[kappa] >> (z + 1));
                byte[] adrs = AdrsFors(k0, z + 1, j);
                q = ((s[kappa] >> z) & 1) == 0 ? Th(pkSeed, adrs, Cat(q, paths[kappa][z])) : Th(pkSeed, adrs, Cat(paths[kappa][z], q));
            }
            roots[kappa] = q;
        }
        return Th(pkSeed, AdrsRoots(k0), Cat(roots));
    }

    /// <summary>FIPS 205 Algorithm 4, base_2b(X, b, outLen).</summary>
    private static int[] Base2b(byte[] x, int b, int outLen)
    {
        // FIPS 205 uses unbounded integers; only the low bits of total matter, and a ulong keeps them exactly.
        int input = 0, bits = 0;
        ulong total = 0;
        int[] output = new int[outLen];
        for (int o = 0; o < outLen; o++)
        {
            while (bits < b)
            {
                total = (total << 8) + x[input];
                input++;
                bits += 8;
            }
            bits -= b;
            output[o] = (int)((total >> bits) % (1UL << b));
        }
        return output;
    }

    /// <summary>Section 5, the digest: (s, idx).</summary>
    private static (int[] S, ulong Idx) SplitDigest(byte[] g)
    {
        byte[] md = g[..30];
        int[] s = Base2b(md, A, K);
        ulong tree = (((ulong)g[30] << 16) | ((ulong)g[31] << 8) | g[32]) % (1UL << (H - Hl[0]));
        ulong idx = (1UL << Hl[0]) * tree + (ulong)(g[33] % (1 << Hl[0]));
        return (s, idx);
    }

    // Section 6, the scheme.

    /// <summary>Gen from a given SK.seed: returns PK = PK.seed || PK.root.</summary>
    internal static byte[] PublicKey(byte[] skSeed)
    {
        Ctx c = new(skSeed, DerivePkSeed(skSeed));
        byte[][][] top = BuildTree(c, D - 1, 0);
        return Cat(c.PkSeed, top[Hl[D - 1]][0]);
    }

    internal static byte[] Sign(byte[] skSeed, byte[] message)
    {
        if (message.Length != 32) throw new ArgumentException("the message is 32 bytes");
        // 1.
        Ctx c = new(skSeed, DerivePkSeed(skSeed));
        byte[] skPrf = DeriveSkPrf(skSeed);
        byte[][][] top = BuildTree(c, D - 1, 0);
        byte[] pkRoot = top[Hl[D - 1]][0];
        // 2.
        byte[] r = PrfMsg(skPrf, c.PkSeed, FramedMessage(message));
        (int[] s, ulong idx) = SplitDigest(Hmsg(r, c.PkSeed, pkRoot, message));
        // 3.
        Key k0 = KeyAt(0, idx);
        List<byte[]> signature = [r];
        byte[][] roots = new byte[K][];
        for (int kappa = 0; kappa < K; kappa++)
        {
            (byte[][][] tree, byte[][] secrets) = BuildForsTree(c, k0, kappa);
            roots[kappa] = tree[A][0];
            signature.Add(secrets[s[kappa]]);
            for (int z = 0; z < A; z++) signature.Add(tree[z][(s[kappa] >> z) ^ 1]);
        }
        byte[] ml = Th(c.PkSeed, AdrsRoots(k0), Cat(roots));
        // 4.
        for (int l = 0; l < D; l++)
        {
            Key kl = KeyAt(l, idx);
            (uint counter, byte[][] sigma) = WotsSign(c, kl, ml);
            byte[][][] tree = l == D - 1 ? top : BuildTree(c, l, kl.Tau); // the top tree of step 1
            signature.Add(BE(counter, 32));
            signature.AddRange(sigma);
            signature.AddRange(AuthPath(tree, Hl[l], kl.E));
            ml = tree[Hl[l]][0];
        }
        // 5.
        byte[] result = Cat(signature.ToArray());
        if (result.Length != SignatureSize) throw new InvalidOperationException("signature size");
        return result;
    }

    internal static bool Verify(byte[] publicKey, byte[] message, byte[] signature)
    {
        if (signature.Length != SignatureSize || publicKey.Length != PublicKeySize || message.Length != 32) return false;
        byte[] pkSeed = publicKey[..N], pkRoot = publicKey[N..];
        int at = 0;
        byte[] Take(int count)
        {
            byte[] part = signature[at..(at + count)];
            at += count;
            return part;
        }
        byte[] r = Take(N);
        byte[][] secrets = new byte[K][];
        byte[][][] paths = new byte[K][][];
        for (int kappa = 0; kappa < K; kappa++)
        {
            secrets[kappa] = Take(N);
            paths[kappa] = new byte[A][];
            for (int z = 0; z < A; z++) paths[kappa][z] = Take(N);
        }
        // 1.
        (int[] s, ulong idx) = SplitDigest(Hmsg(r, pkSeed, pkRoot, message));
        // 2.
        byte[] ml = ForsRecover(pkSeed, KeyAt(0, idx), s, secrets, paths);
        // 3.
        for (int l = 0; l < D; l++)
        {
            Key kl = KeyAt(l, idx);
            byte[] cBytes = Take(4);
            uint counter = ((uint)cBytes[0] << 24) | ((uint)cBytes[1] << 16) | ((uint)cBytes[2] << 8) | cBytes[3];
            byte[][] sigma = new byte[V][];
            for (int i = 0; i < V; i++) sigma[i] = Take(N);
            byte[][] path = new byte[Hl[l]][];
            for (int z = 0; z < Hl[l]; z++) path[z] = Take(N);
            byte[]? x = WotsLeaf(pkSeed, kl, ml, counter, sigma);
            if (x is null) return false;
            ml = TreeFold(pkSeed, kl, x, path);
        }
        // 4.
        return ml.AsSpan().SequenceEqual(pkRoot);
    }

    /// <summary>The counters c_l of a signature, read from its layout (Section 6.4).</summary>
    internal static uint[] Counters(byte[] signature)
    {
        uint[] counters = new uint[D];
        int at = N + K * (1 + A) * N;
        for (int l = 0; l < D; l++)
        {
            counters[l] = ((uint)signature[at] << 24) | ((uint)signature[at + 1] << 16) | ((uint)signature[at + 2] << 8) | signature[at + 3];
            at += 4 + V * N + Hl[l] * N;
        }
        return counters;
    }
}
