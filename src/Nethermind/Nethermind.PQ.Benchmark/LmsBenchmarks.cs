using System.Diagnostics;
using System.Globalization;
using Nethermind.PQ.Lms;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using BcLmsParameters = Org.BouncyCastle.Pqc.Crypto.Lms.LmsParameters;
using LmsParameters = Nethermind.PQ.Lms.LmsParameters;

/// <summary>Key generation, signing and verification of LMS and HSS against BouncyCastle.</summary>
internal static class LmsBenchmarks
{
    private static readonly byte[] Message = new byte[64];

    internal static void Run()
    {
        Bench.Header("LMS and HSS: microseconds per call", "this (1 thread)", "this (all threads)", "BouncyCastle");
        Lms(LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W4, once: false);
        Lms(LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W8, once: false);
        Lms(LmsParameters.Sha256M32H15, LmotsParameters.Sha256N32W4, once: true);
        Hss([new(LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W4), new(LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W4)]);
    }

    /// <summary>Times one call (a key generation that takes seconds) and prints a row like Bench.Row.</summary>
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

    private static void Lms(LmsParameters lms, LmotsParameters ots, bool once)
    {
        string name = $"{lms.Name}/{ots.Name}";
        byte[] seed = new byte[ots.N], identifier = new byte[16];
        new Random(5).NextBytes(seed);
        new Random(6).NextBytes(identifier);
        BcLmsParameters bcParameters = new(LMSigParameters.GetParametersByID((int)lms.TypeCode), LMOtsParameters.GetParametersByID((int)ots.TypeCode));
        Action<string, Action?[]> row = once ? (n, a) => Once(n, a) : (n, a) => Bench.Row(n, a);

        row($"keygen {name}",
        [
            () => LmsPrivateKey.FromSeed(lms, ots, seed, identifier, 1).Dispose(),
            () => LmsPrivateKey.FromSeed(lms, ots, seed, identifier, -1).Dispose(),
            () => Org.BouncyCastle.Pqc.Crypto.Lms.Lms.GenerateKeys(bcParameters.LMSigParameters, bcParameters.LMOtsParameters, 0, identifier, seed).GetPublicKey(),
        ]);

        using LmsPrivateKey mine = LmsPrivateKey.FromSeed(lms, ots, seed, identifier, -1);
        byte[] signature = new byte[mine.SignatureLength];
        uint q = 0;
        // The indices wrap: the work of a signature does not depend on the leaf.
        Action signMine = () => mine.SignWithIndex(q++ & ((1u << lms.Height) - 1), Message, signature);
        LmsPrivateKeyParameters theirs = Org.BouncyCastle.Pqc.Crypto.Lms.Lms.GenerateKeys(bcParameters.LMSigParameters, bcParameters.LMOtsParameters, 0, identifier, seed);
        int bcLeft = 0;
        LmsSigner bcSigner = new();
        byte[] bcSignature = [];
        Action signTheirs = () =>
        {
            if (bcLeft-- <= 0)
            {
                theirs = Org.BouncyCastle.Pqc.Crypto.Lms.Lms.GenerateKeys(bcParameters.LMSigParameters, bcParameters.LMOtsParameters, 0, identifier, seed);
                bcSigner.Init(true, theirs);
                bcLeft = (1 << lms.Height) - 1;
            }
            bcSignature = bcSigner.GenerateSignature(Message);
        };
        signTheirs();
        Bench.Row($"sign {name}", signMine, null, signTheirs);

        mine.Sign(Message, signature);
        LmsPublicKeyParameters bcPublic = LmsPublicKeyParameters.GetInstance(mine.PublicKey.ToArray());
        LmsSigner bcVerifier = new();
        bcVerifier.Init(false, bcPublic);
        byte[] publicKey = mine.PublicKey.ToArray();
        Bench.Row($"verify {name}", () => LmsVerifier.Verify(publicKey, Message, signature), null, () => bcVerifier.VerifySignature(Message, signature));
    }

    private static void Hss(LmsLevel[] levels)
    {
        string name = "HSS " + string.Join("+", levels.Select(l => $"{l.Lms.Name}/{l.Ots.Name}"));
        byte[] seed = new byte[levels[0].Ots.N], identifier = new byte[16];
        new Random(7).NextBytes(seed);
        new Random(8).NextBytes(identifier);
        BcLmsParameters[] bcLevels = levels.Select(l => new BcLmsParameters(LMSigParameters.GetParametersByID((int)l.Lms.TypeCode), LMOtsParameters.GetParametersByID((int)l.Ots.TypeCode))).ToArray();
        HssPrivateKeyParameters BcKey()
        {
            HssKeyPairGenerator generator = new();
            generator.Init(new HssKeyGenerationParameters(bcLevels, new Org.BouncyCastle.Security.SecureRandom(new Org.BouncyCastle.Crypto.Prng.DigestRandomGenerator(new Org.BouncyCastle.Crypto.Digests.Sha256Digest()))));
            return (HssPrivateKeyParameters)generator.GenerateKeyPair().Private;
        }

        Bench.Row($"keygen {name}",
            () => HssPrivateKey.FromSeed(levels, seed, identifier, 1).Dispose(),
            () => HssPrivateKey.FromSeed(levels, seed, identifier, -1).Dispose(),
            () => BcKey());

        using HssPrivateKey mine = HssPrivateKey.FromSeed(levels, seed, identifier, -1);
        mine.MaxDegreeOfParallelism = 1;
        byte[] signature = new byte[mine.SignatureLength];
        HssPrivateKeyParameters theirs = BcKey();
        HssSigner bcSigner = new();
        bcSigner.Init(true, theirs);
        byte[] bcSignature = bcSigner.GenerateSignature(Message);
        Bench.Row($"sign {name}", () => mine.Sign(Message, signature), null, () => bcSignature = bcSigner.GenerateSignature(Message));

        mine.Sign(Message, signature);
        byte[] publicKey = mine.PublicKey.ToArray();
        HssSigner bcVerifier = new();
        bcVerifier.Init(false, HssPublicKeyParameters.GetInstance(publicKey));
        Bench.Row($"verify {name}", () => HssVerifier.Verify(publicKey, Message, signature), null, () => bcVerifier.VerifySignature(Message, signature));
    }
}
