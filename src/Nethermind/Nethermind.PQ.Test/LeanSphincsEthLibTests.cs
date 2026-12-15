using Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// leanSPHINCS against the test vectors of EthLib, the specification of the scheme in Lean (see
/// <see cref="EthLibCases"/>): every case gives EthLib's output, byte for byte. 4 cases of key generation, 5 of
/// signing and 26 of verification, among them one changed bit in each kind of field of each layer.
/// </summary>
internal static class LeanSphincsEthLibTests
{
    internal static void Run()
    {
        EthLibCases.Unchanged("sphincs", 35);

        // The public key of a seed.
        foreach (EthLibCases.Case c in EthLibCases.Read("sphincs", "key_gen"))
        {
            EthLibCases.SameBytes(c, () =>
            {
                using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(c.Bytes("seed"));
                return key.PublicKey.ToArray();
            });
        }

        // The signature of a message.
        foreach (EthLibCases.Case c in EthLibCases.Read("sphincs", "sign"))
        {
            EthLibCases.SameBytes(c, () =>
            {
                using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(c.Bytes("seed"));
                byte[] signature = new byte[LeanSphincs.SignatureSize];
                key.Sign(c.Bytes("message"), signature);
                return signature;
            });
        }

        // Whether a signature verifies: one at a time, then every case of the right lengths in one batch, in the
        // order of the files and in the opposite order.
        var batch = new List<EthLibCases.Case>();
        foreach (EthLibCases.Case c in EthLibCases.Read("sphincs", "verify"))
        {
            byte[] publicKey = c.Bytes("public_key"), message = c.Bytes("message"), signature = c.Bytes("signature");
            Check.Equal((bool?)c.Output ?? false, LeanSphincs.Verify(publicKey, message, signature), c.Name);
            if (c.Output is bool) batch.Add(c);
        }
        Check.True(batch.Count >= 20 && batch.Exists(c => (bool)c.Output!) && batch.Exists(c => !(bool)c.Output!), "EthLib sphincs: the batch has valid and invalid cases");
        EthLibCases.CheckBatches(batch, LeanSphincs.VerifyBatch);
    }
}
