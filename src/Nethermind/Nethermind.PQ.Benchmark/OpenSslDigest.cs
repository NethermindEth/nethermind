using System.Runtime.InteropServices;
using System.Text;

/// <summary>
/// One hash function of OpenSSL (libcrypto) through the EVP interface, for the hash tables of the benchmarks. The
/// library is found as <see cref="OpenSsl"/> finds it. The context is made once and used again for every message,
/// which is the cheapest way to hash many short messages with OpenSSL.
/// </summary>
internal sealed unsafe class OpenSslDigest
{
    private readonly delegate* unmanaged<nint, nint, nint, int> _init;
    private readonly delegate* unmanaged<nint, byte*, nuint, int> _update;
    private readonly delegate* unmanaged<nint, byte*, uint*, int> _final;
    private readonly delegate* unmanaged<nint, byte*, nuint, int> _finalXof;
    private readonly nint _context, _algorithm;
    private readonly bool _extendable;

    private OpenSslDigest(nint library, string algorithm, bool extendable)
    {
        nint Get(string name) => NativeLibrary.GetExport(library, name);
        var fetch = (delegate* unmanaged<nint, byte*, byte*, nint>)Get("EVP_MD_fetch");
        var create = (delegate* unmanaged<nint>)Get("EVP_MD_CTX_new");
        _init = (delegate* unmanaged<nint, nint, nint, int>)Get("EVP_DigestInit_ex");
        _update = (delegate* unmanaged<nint, byte*, nuint, int>)Get("EVP_DigestUpdate");
        _final = (delegate* unmanaged<nint, byte*, uint*, int>)Get("EVP_DigestFinal_ex");
        _finalXof = (delegate* unmanaged<nint, byte*, nuint, int>)Get("EVP_DigestFinalXOF");
        fixed (byte* name = Encoding.ASCII.GetBytes(algorithm + "\0")) _algorithm = fetch(0, name, null);
        if (_algorithm == 0) throw new EntryPointNotFoundException($"OpenSSL does not know {algorithm}.");
        _context = create();
        _extendable = extendable;
    }

    /// <summary>
    /// Opens a hash function by its OpenSSL name ("KECCAK-256", "SHA3-256", "SHAKE256", "SHA2-256", "SHA2-512"), or
    /// returns null when the library or the function is not there or native baselines are switched off.
    /// </summary>
    internal static OpenSslDigest? TryOpen(string algorithm, bool extendable = false)
    {
        if (BenchmarkOptions.NoNative) return null;
        string path = Environment.GetEnvironmentVariable("NETHERMIND_PQ_OPENSSL") is { Length: > 0 } fromEnvironment ? fromEnvironment : OpenSsl.DefaultPath;
        if (!NativeLibrary.TryLoad(path, out nint library)) return null;
        try { return new OpenSslDigest(library, algorithm, extendable); }
        catch (EntryPointNotFoundException) { return null; }
    }

    /// <summary>Hashes one message. The output length is that of the function, or any length for SHAKE.</summary>
    internal void Hash(ReadOnlySpan<byte> input, Span<byte> output)
    {
        fixed (byte* source = input, target = output)
        {
            uint written;
            int ok = _init(_context, _algorithm, 0) & _update(_context, source, (nuint)input.Length) &
                (_extendable ? _finalXof(_context, target, (nuint)output.Length) : _final(_context, target, &written));
            if (ok != 1) throw new InvalidOperationException("OpenSSL digest failed.");
        }
    }
}
