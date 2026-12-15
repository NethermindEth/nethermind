using Nethermind.PQ.Ethereum.LeanXmss;

/// <summary>
/// leanXMSS (two layers, signatures of 2,404 bytes) against the test vectors of EthLib, the specification of the
/// scheme in Lean (see <see cref="EthLibCases"/>): every case gives EthLib's output, byte for byte. 4 cases of key
/// generation, 6 of signing and 40 of verification. The verification cases include signatures whose paths are right
/// and whose digest just fails to be a codeword (a digit sum of 105 or 107 in place of 106, a digit among the last
/// six that is not zero), which a changed bit almost never produces.
/// </summary>
/// <remarks>
/// The 8 cases of signature_index are not run: they name a function that reads the leaf index of a signature, which
/// this library does not have (the index is the first four bytes, little-endian). Their files stay in the folder so
/// that it holds what EthLib's SHA256SUMS lists. What they pin, the byte order of the index, the signing cases at
/// the first leaf, the last leaf and in the second tree pin too.
/// </remarks>
internal static class LeanXmssEthLibTests
{
    internal static void Run()
    {
        EthLibCases.Unchanged("xmss", 58);
        Check.Equal(8, EthLibCases.Read("xmss", "signature_index").Count, "EthLib xmss: the cases that are not run");

        // The public key of a seed.
        foreach (EthLibCases.Case c in EthLibCases.Read("xmss", "key_gen"))
        {
            EthLibCases.SameBytes(c, () =>
            {
                using LeanXmssPrivateKey key = LeanXmssPrivateKey.FromSeed(c.Bytes("seed"));
                return key.PublicKey.ToArray();
            });
        }

        // The signature of a message at a leaf index. A key signs each index once and does not go back, so every
        // case gets a key that starts at its index. A key takes a few tenths of a second to make, so a quick run
        // signs the first of these cases only, and the cases that are refused.
        int signed = 0;
        foreach (EthLibCases.Case c in EthLibCases.Read("xmss", "sign"))
        {
            if (TestOptions.Quick && c.Output is not null && signed++ > 0) continue;
            EthLibCases.SameBytes(c, () =>
            {
                uint leaf = checked((uint)c.Number("leaf_index"));
                using LeanXmssPrivateKey key = LeanXmssPrivateKey.FromSeed(c.Bytes("seed"), leaf);
                byte[] signature = new byte[LeanXmss.SignatureSize];
                key.Sign(leaf, c.Bytes("message"), signature);
                return signature;
            });
        }

        // Whether a signature verifies: one at a time, then every case of the right lengths in one batch, in the
        // order of the files and in the opposite order.
        var batch = new List<EthLibCases.Case>();
        foreach (EthLibCases.Case c in EthLibCases.Read("xmss", "verify"))
        {
            byte[] publicKey = c.Bytes("public_key"), message = c.Bytes("message"), signature = c.Bytes("signature");
            if (c.Output is null && (publicKey.Length != LeanXmss.PublicKeySize || message.Length != LeanXmss.MessageSize))
                Check.Throws<ArgumentException>(() => LeanXmss.Verify(publicKey, message, signature), c.Name);
            else
                Check.Equal((bool?)c.Output ?? false, LeanXmss.Verify(publicKey, message, signature), c.Name);
            if (c.Output is bool) batch.Add(c);
        }
        Check.True(batch.Count >= 30 && batch.Exists(c => (bool)c.Output!) && batch.Exists(c => !(bool)c.Output!), "EthLib xmss: the batch has valid and invalid cases");
        EthLibCases.CheckBatches(batch, LeanXmss.VerifyBatch);
    }
}
