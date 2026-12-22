using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Nethermind.PQ.Ethereum.LeanVm;

/// <summary>Reads leanVM fixtures and optionally verifies them with the same revision of the Rust C bindings.</summary>
internal static partial class LeanVmReference
{
    internal static (byte[] Xmss, byte[] Sphincs) ReadClaims(ReadOnlySpan<byte> bytes)
    {
        const int size = LeanVmAggregate.ClaimSize;
        int xmssBytes = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(bytes) * size);
        byte[] xmss = bytes.Slice(8, xmssBytes).ToArray();
        bytes = bytes[(8 + xmssBytes)..];
        int sphincsBytes = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(bytes) * size);
        if (bytes.Length - 9 != sphincsBytes || bytes[^1] != 0) throw new InvalidDataException("Expected claims without a LeanDA commitment.");
        return (xmss, bytes.Slice(8, sphincsBytes).ToArray());
    }

    private const string Library = "lean_pq_native";

    [LibraryImport(Library, EntryPoint = "lpq_abi_5")]
    private static partial void AbiMarker();

    [LibraryImport(Library, EntryPoint = "lpq_protocol_version")]
    private static partial uint ProtocolVersion();

    [LibraryImport(Library, EntryPoint = "lpq_setup")]
    private static partial int Setup(nuint threads);

    [LibraryImport(Library, EntryPoint = "lpq_aggregate_from_bytes")]
    private static unsafe partial int FromBytes(byte* proof, nuint length, byte* xmss, nuint xmssCount,
        byte* sphincs, nuint sphincsCount, out nint aggregate);

    [LibraryImport(Library, EntryPoint = "lpq_aggregate_destroy")]
    private static partial void Destroy(nint aggregate);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeBuffer
    {
        public readonly nint Data;
        public readonly nuint Length;
    }

    [LibraryImport(Library, EntryPoint = "lpq_last_error")]
    private static partial int LastError(out NativeBuffer error);

    [LibraryImport(Library, EntryPoint = "lpq_buffer_free")]
    private static partial void Free(nint data, nuint length);

    private static string ReadError()
    {
        if (LastError(out NativeBuffer error) != 0)
            throw new InvalidOperationException("Failed to read the native leanVM error.");
        try
        {
            return Marshal.PtrToStringUTF8(error.Data, checked((int)error.Length));
        }
        finally
        {
            Free(error.Data, error.Length);
        }
    }

    // The bindings select some kernels at compile time, before runtime dispatch is available.
    internal static bool SupportsCpu(Architecture architecture, bool windows, bool avx2, bool pclmulqdq, bool armAes) =>
        architecture switch
        {
            Architecture.X64 => avx2 && pclmulqdq,
            Architecture.Arm64 when windows => armAes,
            _ => true,
        };

    public static bool Available(bool required)
    {
        if (!SupportsCpu(RuntimeInformation.ProcessArchitecture, OperatingSystem.IsWindows(),
            Avx2.IsSupported, Pclmulqdq.IsSupported, System.Runtime.Intrinsics.Arm.Aes.IsSupported))
        {
            if (required) throw new PlatformNotSupportedException("lean_pq_native requires AVX2 and PCLMULQDQ on x64 and AES/PMULL on Windows Arm64.");
            return false;
        }
        try
        {
            AbiMarker();
            if (ProtocolVersion() != LeanVmAggregate.ProtocolVersion)
                throw new InvalidOperationException($"The native leanVM verifier must use protocol version {LeanVmAggregate.ProtocolVersion}.");
            if (Setup(0) != 0) throw new InvalidOperationException(ReadError());
            return true;
        }
        catch (DllNotFoundException) when (!required)
        {
            return false;
        }
    }

    internal static bool Accepted(int status, string error) => status switch
    {
        0 => true, // LPQ_OK
        // LPQ_ERROR also covers resource failures, including failure to start the verifier thread.
        1 when error is "malformed aggregate: the bytes are not a leanVM aggregate proof"
            or "the aggregate does not prove the given claims" => false,
        1 => throw new InvalidOperationException(error),
        2 => throw new InvalidOperationException("The native leanVM verifier panicked."),
        _ => throw new InvalidOperationException($"Unknown native leanVM verifier status {status}."),
    };

    public static unsafe bool Verify(ReadOnlySpan<byte> proof, ReadOnlySpan<byte> xmss, ReadOnlySpan<byte> sphincs)
    {
        const int size = LeanVmAggregate.ClaimSize;
        fixed (byte* p = proof, x = xmss, s = sphincs)
        {
            int status = FromBytes(p, (nuint)proof.Length, x, (nuint)(xmss.Length / size),
                s, (nuint)(sphincs.Length / size), out nint aggregate);
            if (!Accepted(status, status == 1 ? ReadError() : string.Empty)) return false;
            Destroy(aggregate);
            return true;
        }
    }
}
