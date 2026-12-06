using System.Runtime.InteropServices;

/// <summary>
/// The SPHINCS+ reference implementation with AVX2 (sphincs/sphincsplus, the code that PQClean and liboqs ship), as
/// built by scripts/build-native-baselines.ps1: one library per parameter set in artifacts/native. Optional; the
/// SLH-DSA table has a column for it when the library of a set is found.
/// </summary>
/// <remarks>
/// The reference implements SPHINCS+ of round 3.1. Its keys are those of FIPS 205 (the benchmark compares the public
/// keys); its signatures differ from FIPS 205 in the message digest, so they are timed and not compared.
/// </remarks>
internal sealed unsafe class SphincsPlusNative
{
    private readonly delegate* unmanaged[Cdecl]<byte*, byte*, byte*, int> _seedKeyPair;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint*, byte*, nuint, byte*, int> _signature;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, byte*, int> _verify;

    private SphincsPlusNative(nint library)
    {
        _seedKeyPair = (delegate* unmanaged[Cdecl]<byte*, byte*, byte*, int>)NativeLibrary.GetExport(library, "crypto_sign_seed_keypair");
        _signature = (delegate* unmanaged[Cdecl]<byte*, nuint*, byte*, nuint, byte*, int>)NativeLibrary.GetExport(library, "crypto_sign_signature");
        _verify = (delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, byte*, int>)NativeLibrary.GetExport(library, "crypto_sign_verify");
    }

    /// <summary>The file name of the library of a parameter set: SLH-DSA-SHA2-128s is sphincs-sha2-128s-simple-avx2.dll.</summary>
    internal static string FileName(string slhDsaName) =>
        "sphincs-" + slhDsaName.ToLowerInvariant().Replace("slh-dsa-", "") + "-simple-avx2.dll";

    /// <summary>
    /// The folder under artifacts that holds the libraries: "native" (built for this machine), or what the
    /// environment variable NETHERMIND_PQ_NATIVE names, for example "native-avx2" (built for AVX2 without AVX-512).
    /// </summary>
    internal static string Folder
    {
        get
        {
            string? name = Environment.GetEnvironmentVariable("NETHERMIND_PQ_NATIVE");
            return string.IsNullOrWhiteSpace(name) ? "native" : name;
        }
    }

    /// <summary>
    /// Loads the library of a parameter set from artifacts/native of this repository (any folder above the
    /// program), or returns null when it is not there or native baselines are switched off.
    /// </summary>
    internal static SphincsPlusNative? TryLoad(string slhDsaName)
    {
        if (BenchmarkOptions.NoNative) return null;
        string file = FileName(slhDsaName);
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            string path = Path.Combine(folder.FullName, "artifacts", Folder, file);
            if (!File.Exists(path)) continue;
            if (!NativeLibrary.TryLoad(path, out nint library)) return null;
            try { return new SphincsPlusNative(library); }
            catch (EntryPointNotFoundException) { return null; }
        }
        return null;
    }

    /// <summary>A key pair from SK.seed ‖ SK.prf ‖ PK.seed. The public key is 2n bytes, the secret key 4n bytes.</summary>
    internal void KeyPair(ReadOnlySpan<byte> seed, Span<byte> publicKey, Span<byte> secretKey)
    {
        fixed (byte* s = seed, pk = publicKey, sk = secretKey)
            if (_seedKeyPair(pk, sk, s) != 0) throw new InvalidOperationException("SPHINCS+ key generation failed.");
    }

    /// <summary>Signs; the signature buffer must have the size of the set.</summary>
    internal void Sign(ReadOnlySpan<byte> message, ReadOnlySpan<byte> secretKey, Span<byte> signature)
    {
        fixed (byte* m = message, sk = secretKey, sig = signature)
        {
            nuint length;
            if (_signature(sig, &length, m, (nuint)message.Length, sk) != 0 || length != (nuint)signature.Length)
                throw new InvalidOperationException("SPHINCS+ signing failed.");
        }
    }

    /// <summary>Verifies a signature of this implementation.</summary>
    internal bool Verify(ReadOnlySpan<byte> signature, ReadOnlySpan<byte> message, ReadOnlySpan<byte> publicKey)
    {
        fixed (byte* m = message, pk = publicKey, sig = signature)
            return _verify(sig, (nuint)signature.Length, m, (nuint)message.Length, pk) == 0;
    }
}
