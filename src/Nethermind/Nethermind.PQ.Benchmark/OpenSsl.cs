using System.Runtime.InteropServices;
using System.Text;

/// <summary>
/// A minimal binding to the SLH-DSA of OpenSSL 3.5 (libcrypto) through the EVP_PKEY API, for benchmarks and
/// cross-checks. The library is loaded from the path in the environment variable NETHERMIND_PQ_OPENSSL, or else from the
/// copy that comes with Git for Windows; <see cref="TryLoad"/> says why when neither works.
/// </summary>
internal sealed unsafe class OpenSsl
{
    internal const string DefaultPath = @"C:\Program Files\Git\mingw64\bin\libcrypto-3-x64.dll";

    private const uint ParamInteger = 1, ParamOctetString = 5;
    private const int SelectKeyPair = 0x87;

    private readonly delegate* unmanaged<nint, byte*, byte*, nint> _ctxNewFromName;
    private readonly delegate* unmanaged<nint, nint, byte*, nint> _ctxNewFromPkey;
    private readonly delegate* unmanaged<nint, void> _ctxFree;
    private readonly delegate* unmanaged<nint, int> _keygenInit;
    private readonly delegate* unmanaged<nint, Param*, int> _ctxSetParams;
    private readonly delegate* unmanaged<nint, nint*, int> _generate;
    private readonly delegate* unmanaged<nint, int> _fromdataInit;
    private readonly delegate* unmanaged<nint, nint*, int, Param*, int> _fromdata;
    private readonly delegate* unmanaged<nint, void> _pkeyFree;
    private readonly delegate* unmanaged<nint, byte*, byte*, nuint, nuint*, int> _getOctetString;
    private readonly delegate* unmanaged<nint, byte*, byte*, nint> _signatureFetch;
    private readonly delegate* unmanaged<nint, nint, Param*, int> _signMessageInit;
    private readonly delegate* unmanaged<nint, byte*, nuint*, byte*, nuint, int> _sign;
    private readonly delegate* unmanaged<nint, nint, Param*, int> _verifyMessageInit;
    private readonly delegate* unmanaged<nint, byte*, nuint, byte*, nuint, int> _verify;
    private readonly Dictionary<string, nint> _algorithms = [];

    [StructLayout(LayoutKind.Sequential)]
    private struct Param
    {
        public byte* Key;
        public uint DataType;
        public void* Data;
        public nuint DataSize;
        public nuint ReturnSize;
    }

    /// <summary>The version string of the loaded library.</summary>
    internal string Version { get; }

    private OpenSsl(nint library)
    {
        nint Get(string name) => NativeLibrary.GetExport(library, name);
        _ctxNewFromName = (delegate* unmanaged<nint, byte*, byte*, nint>)Get("EVP_PKEY_CTX_new_from_name");
        _ctxNewFromPkey = (delegate* unmanaged<nint, nint, byte*, nint>)Get("EVP_PKEY_CTX_new_from_pkey");
        _ctxFree = (delegate* unmanaged<nint, void>)Get("EVP_PKEY_CTX_free");
        _keygenInit = (delegate* unmanaged<nint, int>)Get("EVP_PKEY_keygen_init");
        _ctxSetParams = (delegate* unmanaged<nint, Param*, int>)Get("EVP_PKEY_CTX_set_params");
        _generate = (delegate* unmanaged<nint, nint*, int>)Get("EVP_PKEY_generate");
        _fromdataInit = (delegate* unmanaged<nint, int>)Get("EVP_PKEY_fromdata_init");
        _fromdata = (delegate* unmanaged<nint, nint*, int, Param*, int>)Get("EVP_PKEY_fromdata");
        _pkeyFree = (delegate* unmanaged<nint, void>)Get("EVP_PKEY_free");
        _getOctetString = (delegate* unmanaged<nint, byte*, byte*, nuint, nuint*, int>)Get("EVP_PKEY_get_octet_string_param");
        _signatureFetch = (delegate* unmanaged<nint, byte*, byte*, nint>)Get("EVP_SIGNATURE_fetch");
        _signMessageInit = (delegate* unmanaged<nint, nint, Param*, int>)Get("EVP_PKEY_sign_message_init");
        _sign = (delegate* unmanaged<nint, byte*, nuint*, byte*, nuint, int>)Get("EVP_PKEY_sign");
        _verifyMessageInit = (delegate* unmanaged<nint, nint, Param*, int>)Get("EVP_PKEY_verify_message_init");
        _verify = (delegate* unmanaged<nint, byte*, nuint, byte*, nuint, int>)Get("EVP_PKEY_verify");
        var version = (delegate* unmanaged<int, byte*>)Get("OpenSSL_version");
        Version = Marshal.PtrToStringUTF8((nint)version(0)) ?? "OpenSSL";
    }

    /// <summary>Loads libcrypto, or returns null and the reason.</summary>
    internal static OpenSsl? TryLoad(out string message)
    {
        string path = Environment.GetEnvironmentVariable("NETHERMIND_PQ_OPENSSL") is { Length: > 0 } fromEnvironment ? fromEnvironment : DefaultPath;
        if (!NativeLibrary.TryLoad(path, out nint library))
        {
            message = $"OpenSSL not found at {path} (set NETHERMIND_PQ_OPENSSL to the path of libcrypto 3.5 or later).";
            return null;
        }
        try
        {
            OpenSsl openSsl = new(library);
            message = openSsl.Version;
            return openSsl;
        }
        catch (EntryPointNotFoundException e)
        {
            message = $"{path} is not a usable libcrypto 3.5: {e.Message}";
            return null;
        }
    }

    private static byte[] Z(string s) => Encoding.ASCII.GetBytes(s + "\0");

    private static readonly byte[] SeedName = Z("seed"), PubName = Z("pub"), PrivName = Z("priv");
    private static readonly byte[] ContextName = Z("context-string"), EntropyName = Z("test-entropy");
    private static readonly byte[] DeterministicName = Z("deterministic"), EncodingName = Z("message-encoding");

    /// <summary>An SLH-DSA key of OpenSSL from SK.seed ‖ SK.prf ‖ PK.seed (key generation with the "seed" parameter).</summary>
    internal Key KeyFromSeed(string algorithm, ReadOnlySpan<byte> seed)
    {
        fixed (byte* name = Z(algorithm), s = seed, seedName = SeedName)
        {
            nint ctx = _ctxNewFromName(0, name, null);
            if (ctx == 0) throw new InvalidOperationException($"OpenSSL does not know {algorithm}.");
            try
            {
                Param* p = stackalloc Param[2];
                p[0] = new Param { Key = seedName, DataType = ParamOctetString, Data = s, DataSize = (nuint)seed.Length, ReturnSize = nuint.MaxValue };
                p[1] = default;
                nint pkey = 0;
                if (_keygenInit(ctx) <= 0 || _ctxSetParams(ctx, p) <= 0 || _generate(ctx, &pkey) <= 0)
                    throw new InvalidOperationException("OpenSSL key generation failed.");
                return new Key(this, pkey, algorithm);
            }
            finally
            {
                _ctxFree(ctx);
            }
        }
    }

    /// <summary>An SLH-DSA key of OpenSSL from its FIPS 205 private key encoding (4n bytes).</summary>
    internal Key KeyFromPrivate(string algorithm, ReadOnlySpan<byte> privateKey)
    {
        fixed (byte* name = Z(algorithm), priv = privateKey, privName = PrivName)
        {
            nint ctx = _ctxNewFromName(0, name, null);
            if (ctx == 0) throw new InvalidOperationException($"OpenSSL does not know {algorithm}.");
            try
            {
                Param* p = stackalloc Param[2];
                p[0] = new Param { Key = privName, DataType = ParamOctetString, Data = priv, DataSize = (nuint)privateKey.Length, ReturnSize = nuint.MaxValue };
                p[1] = default;
                nint pkey = 0;
                if (_fromdataInit(ctx) <= 0 || _fromdata(ctx, &pkey, SelectKeyPair, p) <= 0)
                    throw new InvalidOperationException("OpenSSL key import failed.");
                return new Key(this, pkey, algorithm);
            }
            finally
            {
                _ctxFree(ctx);
            }
        }
    }

    private nint Algorithm(string name)
    {
        lock (_algorithms)
        {
            if (_algorithms.TryGetValue(name, out nint algorithm)) return algorithm;
            fixed (byte* z = Z(name)) algorithm = _signatureFetch(0, z, null);
            if (algorithm == 0) throw new InvalidOperationException($"OpenSSL has no signature algorithm {name}.");
            _algorithms[name] = algorithm;
            return algorithm;
        }
    }

    /// <summary>An EVP_PKEY of SLH-DSA.</summary>
    internal sealed class Key(OpenSsl openSsl, nint pkey, string algorithm) : IDisposable
    {
        /// <summary>The public key (PK.seed ‖ PK.root).</summary>
        internal byte[] PublicKey => Get(PubName);

        /// <summary>The private key (SK.seed ‖ SK.prf ‖ PK.seed ‖ PK.root).</summary>
        internal byte[] PrivateKey => Get(PrivName);

        private byte[] Get(byte[] which)
        {
            byte[] buffer = new byte[256];
            nuint length;
            fixed (byte* b = buffer, w = which)
                if (openSsl._getOctetString(pkey, w, b, (nuint)buffer.Length, &length) <= 0) throw new InvalidOperationException("OpenSSL could not export the key.");
            return buffer[..(int)length];
        }

        /// <summary>
        /// Signs with the pure interface (context string) or, with <paramref name="internalInterface"/>, signs the
        /// message as it is. Randomness: <paramref name="entropy"/> if given, else PK.seed if
        /// <paramref name="deterministic"/>, else fresh.
        /// </summary>
        internal int Sign(ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, Span<byte> signature, bool deterministic, ReadOnlySpan<byte> entropy = default, bool internalInterface = false)
        {
            nint ctx = openSsl._ctxNewFromPkey(0, pkey, null);
            try
            {
                int det = deterministic ? 1 : 0, encoding = internalInterface ? 0 : 1;
                fixed (byte* m = message, c = context, e = entropy, s = signature, ctxName = ContextName, entName = EntropyName, detName = DeterministicName, encName = EncodingName)
                {
                    Param* p = stackalloc Param[5];
                    int count = 0;
                    if (!context.IsEmpty) p[count++] = new Param { Key = ctxName, DataType = ParamOctetString, Data = c, DataSize = (nuint)context.Length, ReturnSize = nuint.MaxValue };
                    p[count++] = new Param { Key = detName, DataType = ParamInteger, Data = &det, DataSize = 4, ReturnSize = nuint.MaxValue };
                    p[count++] = new Param { Key = encName, DataType = ParamInteger, Data = &encoding, DataSize = 4, ReturnSize = nuint.MaxValue };
                    if (!entropy.IsEmpty) p[count++] = new Param { Key = entName, DataType = ParamOctetString, Data = e, DataSize = (nuint)entropy.Length, ReturnSize = nuint.MaxValue };
                    p[count] = default;
                    nuint length = (nuint)signature.Length;
                    if (openSsl._signMessageInit(ctx, openSsl.Algorithm(algorithm), p) <= 0 || openSsl._sign(ctx, s, &length, m, (nuint)message.Length) <= 0)
                        throw new InvalidOperationException("OpenSSL signing failed.");
                    return (int)length;
                }
            }
            finally
            {
                openSsl._ctxFree(ctx);
            }
        }

        /// <summary>Verifies with the pure interface (context string) or the internal one.</summary>
        internal bool Verify(ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signature, bool internalInterface = false)
        {
            nint ctx = openSsl._ctxNewFromPkey(0, pkey, null);
            try
            {
                int encoding = internalInterface ? 0 : 1;
                fixed (byte* m = message, c = context, s = signature, ctxName = ContextName, encName = EncodingName)
                {
                    Param* p = stackalloc Param[3];
                    int count = 0;
                    if (!context.IsEmpty) p[count++] = new Param { Key = ctxName, DataType = ParamOctetString, Data = c, DataSize = (nuint)context.Length, ReturnSize = nuint.MaxValue };
                    p[count++] = new Param { Key = encName, DataType = ParamInteger, Data = &encoding, DataSize = 4, ReturnSize = nuint.MaxValue };
                    p[count] = default;
                    if (openSsl._verifyMessageInit(ctx, openSsl.Algorithm(algorithm), p) <= 0) throw new InvalidOperationException("OpenSSL verify init failed.");
                    return openSsl._verify(ctx, s, (nuint)signature.Length, m, (nuint)message.Length) == 1;
                }
            }
            finally
            {
                openSsl._ctxFree(ctx);
            }
        }

        public void Dispose() => openSsl._pkeyFree(pkey);
    }
}
