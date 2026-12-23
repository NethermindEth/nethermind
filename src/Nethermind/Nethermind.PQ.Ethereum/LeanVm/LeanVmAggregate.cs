// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>
/// Verifies leanVM aggregate proofs (leanSTARK) of leanXMSS and leanSPHINCS signatures.
/// For leanSPHINCS-only aggregates pass an empty leanXMSS list.
/// </summary>
/// <remarks>
/// <para>
/// A port of the verifier of leanVM (github.com/leanEthereum/leanVM, <c>crates/verifier</c> and the verification of
/// <c>crates/aggregation</c>) at commit 5693a0f8, protocol version 13. The bundled aggregation program is checked
/// against its pinned Fiat-Shamir IV on first use.
/// </para>
/// <para>
/// Both schemes encode the public parameter before the root. A claim appends the 40-byte message to this key.
/// </para>
/// <para>
/// The proof is untrusted input: every count is bounded before it is used, and any malformed proof gives
/// <see langword="false"/>. The verifier needs no hardware intrinsics; it uses a carry-less multiply where the
/// processor has one.
/// </para>
/// </remarks>
public static class LeanVmAggregate
{
    /// <summary>The leanVM protocol version whose proofs this verifies (<c>PROTOCOL_VERSION</c>).</summary>
    /// <remarks>
    /// A proof does not state its version, so a proof of another version is rejected like an invalid one. The caller has
    /// to make sure that the prover uses this version.
    /// </remarks>
    public const uint ProtocolVersion = 13;

    /// <summary>The size of one claim: a 40-byte public key, then the 40-byte message it signed.</summary>
    public const int ClaimSize = 80;

    /// <summary>The variables of the deferred bytecode claim's point: the log size of the aggregation program's stacked bytecode.</summary>
    internal const int BytecodeVariables = 23;

    /// <summary>
    /// Verifies that <paramref name="proof"/> proves exactly these claims, with no LeanDA blob commitment.
    /// </summary>
    /// <param name="proof">The aggregate's bytes, as the leanVM bindings' <c>Aggregate.ToBytes</c> gives them.</param>
    /// <param name="leanXmssClaims">The leanXMSS claims, each a public key then a message, in any order; a repeated claim counts once.</param>
    /// <param name="leanSphincsClaims">The leanSPHINCS claims, in the same form.</param>
    /// <returns>Whether the proof is valid for these claims.</returns>
    /// <exception cref="ArgumentException">A claim list is not a whole number of <see cref="ClaimSize"/>-byte claims.</exception>
    public static bool Verify(ReadOnlySpan<byte> proof, ReadOnlySpan<byte> leanXmssClaims, ReadOnlySpan<byte> leanSphincsClaims) =>
        Verify(proof, leanXmssClaims, leanSphincsClaims, out _);

    /// <inheritdoc cref="Verify(ReadOnlySpan{byte}, ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>
    /// <param name="proof">The aggregate's bytes.</param>
    /// <param name="leanXmssClaims">The leanXMSS claims.</param>
    /// <param name="leanSphincsClaims">The leanSPHINCS claims.</param>
    /// <param name="error">Why the proof was rejected, or <see cref="LeanVmVerifierError.None"/>.</param>
    public static bool Verify(ReadOnlySpan<byte> proof, ReadOnlySpan<byte> leanXmssClaims, ReadOnlySpan<byte> leanSphincsClaims, out LeanVmVerifierError error)
    {
        ReadOnlySpan<byte> xmss = EncodeClaims(leanXmssClaims, nameof(leanXmssClaims));
        ReadOnlySpan<byte> sphincs = EncodeClaims(leanSphincsClaims, nameof(leanSphincsClaims));
        error = VerifySorted(AggregationGuest.Bytecode, proof, xmss, sphincs);
        return error == LeanVmVerifierError.None;
    }

    /// <summary>Loads and checks the aggregation program now rather than at the first verification, which otherwise
    /// takes a fraction of a second longer.</summary>
    public static void Prepare() => _ = AggregationGuest.Bytecode;

    /// <summary>Verifies the encoded claims against the pinned aggregation IV and the supplied program values.</summary>
    internal static LeanVmVerifierError VerifySorted(LeanVmBytecode bytecode, ReadOnlySpan<byte> proof, ReadOnlySpan<byte> xmss, ReadOnlySpan<byte> sphincs)
    {
        const int deferredSize = (BytecodeVariables + 1) * 24;
        if (proof.Length < deferredSize) return LeanVmVerifierError.Malformed;
        ReadOnlySpan<E> deferred = MemoryMarshal.Cast<byte, E>(proof[..deferredSize]);
        Span<byte> preimage = stackalloc byte[128 + deferredSize];
        AggregationGuest.ExpectedIv.WriteTo(preimage);
        LeanVmHash.Hash(xmss).WriteTo(preimage[32..]);
        LeanVmHash.Hash(sphincs).WriteTo(preimage[64..]);
        preimage[96..128].Clear(); // No LeanDA commitment.
        proof[..deferredSize].CopyTo(preimage[128..]);

        try
        {
            Digest publicInput = LeanVmHash.Hash(preimage);
            Transcript transcript = new(proof[deferredSize..], AggregationGuest.ExpectedIv, publicInput);
            LeanVmVerifier.VerifyExecution(bytecode, publicInput, ref transcript);
            // Only a valid VM proof can request a second pass over the bytecode.
            return VerifyDeferred(bytecode, deferred);
        }
        catch (LeanVmRejection rejection)
        {
            return rejection.Error;
        }
    }

    internal static LeanVmVerifierError VerifyDeferred(LeanVmBytecode bytecode, ReadOnlySpan<E> deferred)
    {
        ReadOnlySpan<E> point = deferred[..BytecodeVariables];
        E value = point.ContainsAnyExcept(E.Zero) ? bytecode.Evaluate(point) : new E(bytecode.FirstWord, 0);
        return value == deferred[^1] ? LeanVmVerifierError.None : LeanVmVerifierError.BytecodeValue;
    }

    [InlineArray(ClaimSize)]
    private struct Claim : IComparable<Claim>
    {
        private byte _value;

        public readonly int CompareTo(Claim other)
        {
            ReadOnlySpan<byte> a = this;
            ReadOnlySpan<byte> b = other;
            int order = BinaryPrimitives.ReadUInt64BigEndian(a).CompareTo(BinaryPrimitives.ReadUInt64BigEndian(b));
            return order != 0 ? order : a[8..].SequenceCompareTo(b[8..]);
        }
    }

    /// <summary>Both schemes sort and deduplicate by P || root || message before the guest hashes root || P || message.</summary>
    internal static ReadOnlySpan<byte> EncodeClaims(ReadOnlySpan<byte> claims, string parameter)
    {
        if (claims.Length % ClaimSize != 0) throw new ArgumentException($"Claims are {ClaimSize} bytes each.", parameter);
        Claim[] sorted = MemoryMarshal.Cast<byte, Claim>(claims).ToArray();
        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i - 1].CompareTo(sorted[i]) <= 0) continue;
            sorted.AsSpan().Sort();
            break;
        }
        int count = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            Claim current = sorted[i];
            ReadOnlySpan<byte> claim = current;
            if (i + 1 < sorted.Length && claim.SequenceEqual(sorted[i + 1])) continue;
            Span<byte> target = sorted[count++];
            claim[20..40].CopyTo(target);
            claim[..20].CopyTo(target[20..]);
            claim[40..].CopyTo(target[40..]);
        }
        return MemoryMarshal.AsBytes(sorted.AsSpan(0, count));
    }
}

/// <summary>
/// The aggregation program every node of an aggregation tree proves (leanVM's <c>guests/lean_ethereum.py</c>, compiled
/// by <c>unified_guest</c>), embedded as stacked bytecode and prepared on first use.
/// </summary>
internal static class AggregationGuest
{
    internal const string ResourceName = "Nethermind.PQ.Ethereum.LeanVm.AggregationGuest.bin.br";

    /// <summary>The program's Fiat-Shamir IV at the pinned commit.</summary>
    public static readonly Digest ExpectedIv = Digest.FromBytes(Convert.FromHexString("80ac70ec3ba10d1e2d316ed259ab9ad4493fb94745826e9177b8c9764330f251"));

    private static LeanVmBytecode? _bytecode;
    private static object? _loading;

    /// <remarks>Not a <see cref="Lazy{T}"/>, which would keep the exception of a failed load, such as a lack of memory.</remarks>
    public static LeanVmBytecode Bytecode => LazyInitializer.EnsureInitialized(ref _bytecode, ref _loading, Load);

    internal static ulong[] ReadWords()
    {
        using Stream stream = typeof(AggregationGuest).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The resource {ResourceName} is missing.");
        using BrotliStream decoder = new(stream, CompressionMode.Decompress);
        ulong[] words = new ulong[1 << LeanVmAggregate.BytecodeVariables];
        decoder.ReadExactly(MemoryMarshal.AsBytes(words.AsSpan()));
        if (decoder.ReadByte() != -1) throw new InvalidDataException("Oversized aggregation program.");
        return words;
    }

    private static LeanVmBytecode Load()
    {
        ulong[] words = ReadWords();
        LeanVmBytecode? bytecode = LeanVmBytecode.Create(words.Length, i => words[i]);
        if (bytecode is null || bytecode.FiatShamirIv != ExpectedIv)
            throw new InvalidOperationException("The embedded leanVM aggregation program does not match its pinned Fiat-Shamir IV.");
        return bytecode;
    }
}
