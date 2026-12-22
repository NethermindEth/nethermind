using Nethermind.PQ.Ethereum.LeanSig;
using Nethermind.PQ.Ethereum.LeanSphincs;
using Nethermind.PQ.Ethereum.LeanVm;
using Nethermind.PQ.Ethereum.LeanXmss;
using Nethermind.PQ.Lms;
using Nethermind.PQ.Primitives;
using Nethermind.PQ.SlhDsa;
using Nethermind.PQ.Xmss;

/// <summary>The examples of README.md, so that they keep compiling and keep being true.</summary>
internal static class ReadmeTests
{
    internal static void Run()
    {
        byte[] message = new byte[32];
        new Random(7).NextBytes(message);

        {
            using LeanXmssPrivateKey key = LeanXmssPrivateKey.GeneratePruned(b: 10, maxDegreeOfParallelism: 0);
            byte[] xmssMessage = new byte[LeanXmss.MessageSize];
            message.CopyTo(xmssMessage, 0);
            byte[] signature = new byte[LeanXmss.SignatureSize];
            key.Sign(index: 7, xmssMessage, signature);
            bool valid = LeanXmss.Verify(key.PublicKey, xmssMessage, signature);
            Check.True(valid, "leanXMSS example");

            // Many signatures of one message (an attestation): eight are verified together.
            byte[] publicKeys = new byte[3 * LeanXmss.PublicKeySize], signatures = new byte[3 * LeanXmss.SignatureSize];
            for (int i = 0; i < 3; i++)
            {
                key.PublicKey.CopyTo(publicKeys.AsSpan(i * LeanXmss.PublicKeySize));
                signature.CopyTo(signatures.AsSpan(i * LeanXmss.SignatureSize));
            }
            signatures[LeanXmss.SignatureSize + 100] ^= 1;
            bool[] results = new bool[3];
            LeanXmss.VerifyBatch(publicKeys, xmssMessage, signatures, results);
            Check.True(results[0] && !results[1] && results[2], "leanXMSS batch example");
        }
        {
            // leanSPHINCS of ethereum/lean-sphincs: 40-byte messages; the profile is part of the key.
            using LeanSphincsN20PrivateKey key20 = LeanSphincsN20PrivateKey.Generate(LeanSphincsN20Profile.Standard, maxDegreeOfParallelism: 0);
            byte[] message20 = new byte[LeanSphincsN20.MessageSize];
            byte[] signature20 = new byte[LeanSphincsN20.SignatureSize];    // 6,772 bytes
            key20.Sign(message20, signature20);
            bool valid20 = LeanSphincsN20.Verify(key20.PublicKey, message20, signature20);
            Check.True(valid20, "leanSPHINCS n20 example");
        }
        {
            // leanSPHINCS of ethereum/lean-sphincs: 40-byte messages; the profile is part of the key.
            using LeanSphincsN20PrivateKey key20 = LeanSphincsN20PrivateKey.Generate(LeanSphincsN20Profile.Standard, maxDegreeOfParallelism: 0);
            byte[] message20 = new byte[LeanSphincsN20.MessageSize];
            byte[] signature20 = new byte[LeanSphincsN20.SignatureSize];    // 6,772 bytes
            key20.Sign(message20, signature20);
            bool valid20 = LeanSphincsN20.Verify(key20.PublicKey, message20, signature20);
            Check.True(valid20, "leanSPHINCS n20 example");
        }
        {
            // SLH-DSA of FIPS 205: any of the twelve sets, any message length, an optional context.
            SlhDsaParameters set = SlhDsaParameters.Sha2_128f;
            using SlhDsaPrivateKey key = SlhDsaPrivateKey.Generate(set);
            byte[] signature = new byte[set.SignatureSize];
            key.Sign(message, context: [], signature);
            bool valid = SlhDsa.Verify(set, key.PublicKey, message, context: [], signature);
            Check.True(valid, "SLH-DSA example");
        }
        {
            // LMS of RFC 8554 and XMSS of RFC 8391: stateful; the key counts its signatures itself.
            using LmsPrivateKey lms = LmsPrivateKey.Generate(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4);
            byte[] signature = new byte[lms.SignatureLength];
            lms.Sign(message, signature);
            Check.True(LmsVerifier.Verify(lms.PublicKey, message, signature), "LMS example");
            byte[] state = lms.ExportState();                               // store this before the signature leaves
            Check.True(state.Length > 0, "LMS state");

            using XmssPrivateKey xmss = XmssPrivateKey.Generate(XmssParameters.Sha2_10_256, maxDegreeOfParallelism: 0);
            signature = new byte[xmss.SignatureLength];
            xmss.Sign(message, signature);
            Check.True(XmssVerifier.Verify(xmss.PublicKey, message, signature), "XMSS example");
        }
        {
            // The building blocks as schemes of their own: here WOTS+ with chains of 16 positions.
            PrimitivesContext context = PrimitivesContext.Default;
            byte[] seed = new byte[PrimitivesContext.SeedLength], publicKey = new byte[context.N];
            byte[] signature = new byte[WotsPlus.SignatureLength(context, w: 16)];
            WotsPlus.GenerateKey(context, 16, seed, publicKey);
            WotsPlus.Sign(context, 16, seed, message, signature);
            Check.True(WotsPlus.Verify(context, 16, publicKey, message, signature), "WOTS+ example");
        }
        {
            byte[] proof = File.ReadAllBytes(Check.DataFile("LeanVmRoot.proof"));
            (byte[] leanXmssClaims, byte[] leanSphincsClaims) = LeanVmReference.ReadClaims(File.ReadAllBytes(Check.DataFile("LeanVmRoot.claims")));

            // A leanVM aggregate: one proof for many claims, each a 32-byte public key then the 32-byte message it signed.
            LeanVmAggregate.Prepare();                                      // optional: loads the aggregation program now
            bool valid = LeanVmAggregate.Verify(proof, leanXmssClaims, leanSphincsClaims);
            Check.True(valid, "leanVM example");
        }
        if (!TestOptions.Quick)
        {
            // leanSig: the signature of the lean consensus specification, on Poseidon1 over KoalaBear.
            LeanSigParameters parameters = LeanSigParameters.Prod;
            (LeanSigPublicKey publicKey, LeanSigSecretKey secretKey) =
                LeanSig.GenerateKey(parameters, activationEpoch: 0, activeEpochs: 1 << 17, maxDegreeOfParallelism: 0);
            using (secretKey)
            {
                LeanSigSignature signature = LeanSig.Sign(secretKey, epoch: 5, message);
                bool valid = LeanSig.Verify(publicKey, epoch: 5, message, signature);
                byte[] wire = signature.ToBytes();                          // 2,536 bytes
                Check.True(valid && wire.Length == 2536, "leanSig example");
                Check.True(LeanSig.Verify(parameters, publicKey.ToBytes(), 5, message, wire), "leanSig example from bytes");
            }
        }
    }
}
