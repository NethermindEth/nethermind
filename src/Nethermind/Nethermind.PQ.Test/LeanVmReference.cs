using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Ethereum.PostQuantum;
using Nethermind.PQ.Ethereum.LeanVm;

/// <summary>Fixture encoding and native verifier requirements of Ethereum.LeanPq 0.19.2.</summary>
internal static class LeanVmReference
{
    internal static bool IsAvailable(out string reason)
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64 && !(Avx2.IsSupported && Pclmulqdq.IsSupported))
        {
            reason = "The native library needs AVX2 and PCLMULQDQ on x64 with hardware intrinsics enabled.";
            return false;
        }
        try
        {
            if (LeanPq.ProtocolVersion != LeanVmAggregate.ProtocolVersion)
                throw new InvalidOperationException($"The native leanVM verifier must use protocol version {LeanVmAggregate.ProtocolVersion}.");
            reason = "";
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            reason = e.Message;
            return false;
        }
    }

    /// <summary>Reads claims in the form of leanVM's <c>AggregateClaims::to_bytes</c>, with no DA root.</summary>
    internal static (byte[] Xmss, byte[] Sphincs) ReadClaims(ReadOnlySpan<byte> bytes)
    {
        const int size = LeanVmAggregate.ClaimSize;
        int xmssBytes = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(bytes) * size);
        byte[] xmss = bytes.Slice(8, xmssBytes).ToArray();
        bytes = bytes[(8 + xmssBytes)..];
        int sphincsBytes = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(bytes) * size);
        if (bytes.Length - 9 != sphincsBytes || bytes[^1] != 0) throw new InvalidDataException("Expected claims without a DA root.");
        return (xmss, bytes.Slice(8, sphincsBytes).ToArray());
    }

    internal static SignatureClaim[] Claims(byte[] records)
    {
        const int size = LeanVmAggregate.ClaimSize;
        SignatureClaim[] claims = new SignatureClaim[records.Length / size];
        for (int i = 0; i < claims.Length; i++) claims[i] = new(records.AsSpan(size * i, 32), records.AsSpan(size * i + 32, 32));
        return claims;
    }
}
