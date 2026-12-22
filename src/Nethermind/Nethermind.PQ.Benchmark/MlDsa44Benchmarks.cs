using Nethermind.PQ.MlDsa;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

internal static class MlDsa44Benchmarks
{
    internal static void Run()
    {
        MLDsaParameters parameters = MLDsaParameters.ml_dsa_44;
        MLDsaPrivateKeyParameters key = MLDsaPrivateKeyParameters.FromSeed(parameters, new byte[32]);
        byte[] pk = key.GetPublicKeyEncoded();
        byte[] message = new byte[32];
        MLDsaSigner signer = new(parameters, true);
        signer.Init(true, key);
        signer.BlockUpdate(message);
        byte[] signature = signer.GenerateSignature();

        void Verify()
        {
            if (!MlDsa44.Verify(pk, message, [], signature)) throw new InvalidOperationException();
        }

        void BouncyCastle()
        {
            MLDsaSigner verifier = new(parameters, false);
            verifier.Init(false, MLDsaPublicKeyParameters.FromEncoding(parameters, pk));
            verifier.BlockUpdate(message);
            if (!verifier.VerifySignature(signature)) throw new InvalidOperationException();
        }

        Bench.Header("ML-DSA-44, 32-byte message, encoded public key, microseconds", "Nethermind.PQ", "BouncyCastle");
        Bench.Row("ML-DSA-44 verify", Verify, BouncyCastle);
    }
}
