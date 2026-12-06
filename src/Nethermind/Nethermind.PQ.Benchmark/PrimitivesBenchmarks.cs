using Nethermind.PQ.Primitives;

/// <summary>
/// The basic schemes with their default parameters: this library (batched Keccak-256, eight states at once) against the simple second
/// implementation PrimitivesReference (BouncyCastle's Keccak-256, one hash at a time, from the definitions).
/// </summary>
/// <remarks>This file needs PrimitivesReference.cs of the test project to be compiled into the benchmark project too.</remarks>
internal static class PrimitivesBenchmarks
{
    /// <summary>Repeatable bytes: SHAKE256 of the label.</summary>
    private static byte[] Bytes(string label, int length)
    {
        byte[] output = new byte[length];
        Nethermind.PQ.Hashing.Keccak.Shake256(System.Text.Encoding.UTF8.GetBytes(label), output);
        return output;
    }

    internal static void Run()
    {
        PrimitivesContext context = PrimitivesContext.Default;
        PrimitivesReference.Setting setting = new(new byte[32], 32);
        byte[] seed = Bytes("benchmark seed", 32), message = Bytes("benchmark message", 64);
        Bench.Header("Primitives: microseconds per call, n = 32, Keccak-256", "this", "reference (BouncyCastle, one hash at a time)");

        // One-time schemes: Lamport, WOTS, WOTS+, target sum.
        OneTimeRows("Lamport", context, setting, OneTimeScheme.ForLamport(), PrimitivesReference.Lamport(setting, seed), seed, message);
        OneTimeRows("WOTS w=16", context, setting, OneTimeScheme.ForWots(16), PrimitivesReference.Winternitz(setting, seed, 16, false), seed, message);
        OneTimeRows("WOTS+ w=16", context, setting, OneTimeScheme.ForWotsPlus(16), PrimitivesReference.Winternitz(setting, seed, 16, true), seed, message);
        OneTimeRows("WOTS+ w=4", context, setting, OneTimeScheme.ForWotsPlus(4), PrimitivesReference.Winternitz(setting, seed, 4, true), seed, message);
        OneTimeRows("target sum v=58 b=4 T=106", context, setting, OneTimeScheme.ForTargetSum(TargetSumParameters.V58), PrimitivesReference.TargetSum(setting, seed, 58, 4, 106), seed, message);
        OneTimeRows("target sum v=64 b=4 T=128", context, setting, OneTimeScheme.ForTargetSum(TargetSumParameters.V64), PrimitivesReference.TargetSum(setting, seed, 64, 4, 128), seed, message);

        // Few-time schemes.
        ForestParameters hors = new(12, 21), fors = new(6, 33);
        byte[] pk = new byte[32], horsSignature = new byte[Hors.SignatureLength(context, hors)], forsSignature = new byte[Fors.SignatureLength(context, fors)];
        Hors.GenerateKey(context, hors, seed, pk);
        Hors.Sign(context, hors, seed, message, horsSignature);
        byte[] horsKey = (byte[])pk.Clone(), horsSig = (byte[])horsSignature.Clone(), horsRefSig = PrimitivesReference.ForestSign(setting, seed, false, 12, 21, message, 0, 0);
        Bench.Row("HORS t=2^12 k=21 keygen", () => Hors.GenerateKey(context, hors, seed, pk), () => PrimitivesReference.ForestPublicKey(setting, seed, false, 12, 21, 0, 0));
        Bench.Row("HORS t=2^12 k=21 sign", () => Hors.Sign(context, hors, seed, message, horsSignature), () => PrimitivesReference.ForestSign(setting, seed, false, 12, 21, message, 0, 0));
        Bench.Row("HORS t=2^12 k=21 verify", () => Hors.Verify(context, hors, horsKey, message, horsSig),
            () => PrimitivesReference.ForestVerify(setting, false, 12, 21, horsKey, message, horsRefSig, 0, 0));
        Fors.GenerateKey(context, fors, seed, pk);
        Fors.Sign(context, fors, seed, message, forsSignature);
        byte[] forsKey = (byte[])pk.Clone(), forsSig = (byte[])forsSignature.Clone();
        Bench.Row("FORS k=33 a=6 keygen", () => Fors.GenerateKey(context, fors, seed, pk), () => PrimitivesReference.ForestPublicKey(setting, seed, true, 6, 33, 0, 0));
        Bench.Row("FORS k=33 a=6 sign", () => Fors.Sign(context, fors, seed, message, forsSignature), () => PrimitivesReference.ForestSign(setting, seed, true, 6, 33, message, 0, 0));
        Bench.Row("FORS k=33 a=6 verify", () => Fors.Verify(context, fors, forsKey, message, forsSig),
            () => PrimitivesReference.ForestVerify(setting, true, 6, 33, forsKey, message, forsSig, 0, 0));
        ForestParameters slh = new(12, 14);
        byte[] slhSignature = new byte[Fors.SignatureLength(context, slh)];
        Bench.Row("FORS k=14 a=12 keygen", () => Fors.GenerateKey(context, slh, seed, pk), () => PrimitivesReference.ForestPublicKey(setting, seed, true, 12, 14, 0, 0));
        Bench.Row("FORS k=14 a=12 sign", () => Fors.Sign(context, slh, seed, message, slhSignature), () => PrimitivesReference.ForestSign(setting, seed, true, 12, 14, message, 0, 0));

        // Merkle signature scheme: key generation of the whole tree (2^h one-time keys), one signature, one verification.
        MerkleRows("Merkle h=6 of WOTS+ w=16", context, setting, OneTimeScheme.ForWotsPlus(16), PrimitivesReference.Winternitz(setting, seed, 16, true), 6, seed, message);
        MerkleRows("Merkle h=6 of target sum v=58", context, setting, OneTimeScheme.ForTargetSum(TargetSumParameters.V58), PrimitivesReference.TargetSum(setting, seed, 58, 4, 106), 6, seed, message);
        MerkleRows("Merkle h=4 of Lamport", context, setting, OneTimeScheme.ForLamport(), PrimitivesReference.Lamport(setting, seed), 4, seed, message);
    }

    private static void OneTimeRows(string name, PrimitivesContext context, PrimitivesReference.Setting setting, OneTimeScheme scheme, PrimitivesReference.OneTime reference, byte[] seed, byte[] message)
    {
        byte[] pk = new byte[32], signature = new byte[scheme.SignatureLength(context)];
        scheme.Kind.GenerateKey(context, seed, pk, default);
        scheme.Kind.Sign(context, seed, message, signature, default, out _);
        byte[] referenceSignature = reference.Sign(message, 0, 0);
        Bench.Row($"{name} keygen", () => scheme.Kind.GenerateKey(context, seed, pk, default), () => reference.PublicKey(0, 0));
        Bench.Row($"{name} sign", () => scheme.Kind.Sign(context, seed, message, signature, default, out _), () => reference.Sign(message, 0, 0));
        Bench.Row($"{name} verify", () => scheme.Kind.Verify(context, pk, message, signature, default), () => reference.Verify(pk, message, referenceSignature, 0, 0));
    }

    private static void MerkleRows(string name, PrimitivesContext context, PrimitivesReference.Setting setting, OneTimeScheme scheme, PrimitivesReference.OneTime reference, int height, byte[] seed, byte[] message)
    {
        MerkleSignatureKey key = MerkleSignatureKey.Create(context, scheme, height, seed);
        byte[] publicKey = key.PublicKey, signature = new byte[key.SignatureLength];
        PrimitivesReference.Merkle tree = new(setting, reference, height, 0);
        byte[] referenceSignature = tree.Sign(message, 0);
        int index = 0;
        Bench.Row($"{name} keygen", () => MerkleSignatureKey.Create(context, scheme, height, seed).Dispose(), () => _ = new PrimitivesReference.Merkle(setting, reference, height, 0));
        // The index is rewound when the tree is used up, so that the timing loop can go on (a benchmark-only hook).
        Bench.Row($"{name} sign", () =>
        {
            if (key.Remaining == 0) key.RewindForBenchmark();
            key.Sign(message, signature);
        }, () => tree.Sign(message, (uint)(index++ & ((1 << height) - 1))));
        Bench.Row($"{name} verify", () => MerkleSignature.Verify(context, scheme, height, publicKey, message, referenceSignature),
            () => tree.Verify(publicKey, message, referenceSignature, scheme.SignatureLength(context)));
        key.Dispose();
    }
}
