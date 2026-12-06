using System.Diagnostics;
using System.Globalization;
using Nethermind.PQ.Xmss;

/// <summary>Key generation, signing and verification of XMSS and XMSS^MT. BouncyCastle 2.7.0 has no XMSS, so that column is empty.</summary>
internal static class XmssBenchmarks
{
    private static readonly byte[] Message = new byte[64];
    private static readonly byte[] SkSeed = Bytes(1), SkPrf = Bytes(2), PubSeed = Bytes(3);

    private static byte[] Bytes(int seed)
    {
        byte[] b = new byte[32];
        new Random(seed).NextBytes(b);
        return b;
    }

    internal static void Run()
    {
        Bench.Header("XMSS and XMSS^MT: microseconds per call", "this (1 thread)", "this (all threads)", "BouncyCastle");
        Bench.Row("keygen XMSS-SHA2_10_256",
            () => XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, SkSeed, SkPrf, PubSeed, 1).Dispose(),
            () => XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, SkSeed, SkPrf, PubSeed, -1).Dispose(), null);
        Once("keygen XMSS-SHA2_16_256",
            () => XmssPrivateKey.FromSeed(XmssParameters.Sha2_16_256, SkSeed, SkPrf, PubSeed, 1).Dispose(),
            () => XmssPrivateKey.FromSeed(XmssParameters.Sha2_16_256, SkSeed, SkPrf, PubSeed, -1).Dispose(), null);
        Bench.Row("keygen XMSSMT-SHA2_20/2_256",
            () => XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_2_256, SkSeed, SkPrf, PubSeed, 1).Dispose(),
            () => XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_2_256, SkSeed, SkPrf, PubSeed, -1).Dispose(), null);

        using XmssPrivateKey key = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, SkSeed, SkPrf, PubSeed, -1);
        byte[] signature = new byte[key.SignatureLength];
        // The indices wrap: the work of a signature does not depend on the leaf.
        Bench.Row("sign XMSS-SHA2_10_256", () => { if (key.RemainingSignatures == 0) key.Core.SetNextIndexUnsafe(0); key.Sign(Message, signature); }, null, null);
        byte[] publicKey = key.PublicKey.ToArray();
        Bench.Row("verify XMSS-SHA2_10_256", () => XmssVerifier.Verify(publicKey, Message, signature), null, null);

        using XmssMtPrivateKey mt = XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_2_256, SkSeed, SkPrf, PubSeed, -1);
        byte[] mtSignature = new byte[mt.SignatureLength];
        Bench.Row("sign XMSSMT-SHA2_20/2_256", () => { if (mt.NextIndex >= 1000) mt.Core.SetNextIndexUnsafe(0); mt.Sign(Message, mtSignature); }, null, null);
        byte[] mtPublicKey = mt.PublicKey.ToArray();
        Bench.Row("verify XMSSMT-SHA2_20/2_256", () => XmssMtVerifier.Verify(mtPublicKey, Message, mtSignature), null, null);
    }

    /// <summary>Times one call (a key generation of a minute) and prints a row like Bench.Row.</summary>
    private static void Once(string name, params Action?[] actions)
    {
        if (!BenchmarkOptions.Matches(name)) return;
        List<string> cells = [];
        foreach (Action? action in actions)
        {
            if (action is null) { cells.Add("NaN"); continue; }
            long start = Stopwatch.GetTimestamp();
            action();
            cells.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds.ToString("F3", CultureInfo.InvariantCulture));
        }
        Console.WriteLine(name + "," + string.Join(",", cells));
    }
}
