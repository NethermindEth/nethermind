using System.Buffers.Binary;

namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>
/// Verifies leanVM aggregate proofs (leanSTARK): one proof that every listed leanXMSS and leanSPHINCS claim, a
/// public key and the 32-byte message it signed, had a valid signature. EIP-8288 admits leanSPHINCS claims only: its
/// callers pass an empty leanXMSS list. Verification only; there is no prover here.
/// </summary>
/// <remarks>
/// <para>
/// A port of the verifier of leanVM (github.com/leanEthereum/leanVM, <c>crates/verifier</c> and the verification of
/// <c>crates/aggregation</c>) at commit 17cb5cc6, protocol version 1, the commit of the <c>Ethereum.LeanPq</c> 0.19.2
/// bindings. A proof of another protocol version does not verify. The aggregation program the proofs are about ships
/// with this library and is checked against its pinned Fiat-Shamir IV when first used.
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
    public const uint ProtocolVersion = 1;

    /// <summary>The size of one claim: a 32-byte public key, then the 32-byte message it signed.</summary>
    public const int ClaimSize = 64;

    /// <summary>The variables of the deferred bytecode claim's point: the log size of the aggregation program's stacked bytecode.</summary>
    private const int BytecodeVariables = 23;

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
        byte[] xmss = SortedClaims(leanXmssClaims, nameof(leanXmssClaims));
        byte[] sphincs = SortedClaims(leanSphincsClaims, nameof(leanSphincsClaims));
        error = VerifySorted(AggregationGuest.Bytecode, proof, xmss, sphincs);
        return error == LeanVmVerifierError.None;
    }

    /// <summary>Loads and checks the aggregation program now rather than at the first verification, which otherwise
    /// takes a fraction of a second longer.</summary>
    public static void Prepare() => _ = AggregationGuest.Bytecode;

    /// <summary>Verifies against the claims as sorted, deduplicated lists and a given program.</summary>
    internal static LeanVmVerifierError VerifySorted(LeanVmBytecode bytecode, ReadOnlySpan<byte> proof, ReadOnlySpan<byte> xmss, ReadOnlySpan<byte> sphincs)
    {
        // The deferred point: a u64 count, then each element as two little-endian u64 limbs; the VM proof after it.
        if (proof.Length < 8 || BinaryPrimitives.ReadUInt64LittleEndian(proof) != BytecodeVariables || proof.Length < 8 + 16 * BytecodeVariables)
            return LeanVmVerifierError.Malformed;
        E[] point = new E[BytecodeVariables];
        bool zero = true;
        for (int i = 0; i < point.Length; i++)
        {
            ReadOnlySpan<byte> limbs = proof.Slice(8 + 16 * i, 16);
            point[i] = new E(BinaryPrimitives.ReadUInt64LittleEndian(limbs), BinaryPrimitives.ReadUInt64LittleEndian(limbs[8..]));
            zero &= point[i].IsZero;
        }
        LeanVmProof? vmProof = LeanVmProof.FromBytes(proof[(8 + 16 * BytecodeVariables)..]);
        if (vmProof is null) return LeanVmVerifierError.Malformed;

        try
        {
            // A leaf defers the all-zeros point, where the bytecode polynomial is its first value.
            E value = zero ? new E(bytecode.FirstWord, 0) : bytecode.Evaluate(point);
            Digest publicInput = StatementDigest(bytecode.FiatShamirIv, xmss, sphincs, point, value);
            LeanVmVerifier.VerifyExecution(bytecode, publicInput, vmProof);
            return LeanVmVerifierError.None;
        }
        catch (LeanVmRejection rejection)
        {
            return rejection.Error;
        }
    }

    /// <summary>
    /// A node's public statement, hashed to the VM's public input (<c>statement.rs</c>; <c>statementDigest</c> of
    /// <c>formal/Statement/LeanVmGuest.lean</c>): Keccak-256 of the program's IV, the digests of the leanXMSS and the
    /// leanSPHINCS claim lists, the DA digest (zero: no blobs), then the deferred point's cells and its value.
    /// </summary>
    internal static Digest StatementDigest(Digest iv, ReadOnlySpan<byte> xmss, ReadOnlySpan<byte> sphincs, E[] point, E value)
    {
        byte[] preimage = new byte[4 * 32 + 16 * (point.Length + 1)];
        iv.WriteTo(preimage);
        LeanVmHash.Hash(xmss).WriteTo(preimage.AsSpan(32));
        LeanVmHash.Hash(sphincs).WriteTo(preimage.AsSpan(64));
        for (int i = 0; i <= point.Length; i++)
        {
            E cell = i < point.Length ? point[i] : value;
            BinaryPrimitives.WriteUInt64LittleEndian(preimage.AsSpan(128 + 16 * i), cell.C0);
            BinaryPrimitives.WriteUInt64LittleEndian(preimage.AsSpan(136 + 16 * i), cell.C1);
        }
        return LeanVmHash.Hash(preimage);
    }

    /// <summary>The claims strictly sorted by public key then message, as a proof lists them.</summary>
    internal static byte[] SortedClaims(ReadOnlySpan<byte> claims, string parameter)
    {
        if (claims.Length % ClaimSize != 0) throw new ArgumentException($"Claims are {ClaimSize} bytes each.", parameter);
        byte[][] list = new byte[claims.Length / ClaimSize][];
        for (int i = 0; i < list.Length; i++) list[i] = claims.Slice(ClaimSize * i, ClaimSize).ToArray();
        Array.Sort(list, static (a, b) => a.AsSpan().SequenceCompareTo(b));
        byte[] sorted = new byte[claims.Length];
        int count = 0;
        for (int i = 0; i < list.Length; i++)
        {
            if (i > 0 && list[i].AsSpan().SequenceEqual(list[i - 1])) continue;
            list[i].CopyTo(sorted, ClaimSize * count++);
        }
        return sorted[..(ClaimSize * count)];
    }
}

/// <summary>
/// The aggregation program every node of an aggregation tree proves (leanVM's <c>guests/lean_ethereum.py</c>, compiled
/// by <c>unified_guest</c>), embedded in its compact form and prepared on first use.
/// </summary>
internal static class AggregationGuest
{
    internal const string ResourceName = "Nethermind.PQ.Ethereum.LeanVm.AggregationGuest.bin.br";

    /// <summary>The program's Fiat-Shamir IV at the pinned commit.</summary>
    public static readonly Digest ExpectedIv = Digest.FromBytes(Convert.FromHexString("48e6b44638b23e99dd4a5cfc7004980010ca8c642e5f0d2a8901107bbc2dac1b"));

    private static readonly Lazy<LeanVmBytecode> Loaded = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    public static LeanVmBytecode Bytecode => Loaded.Value;

    /// <summary>The program's compact form, decompressed.</summary>
    internal static byte[] ReadCompact()
    {
        using Stream stream = typeof(AggregationGuest).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The resource {ResourceName} is missing.");
        return LeanVmProgram.Decompress(stream);
    }

    private static LeanVmBytecode Load()
    {
        LeanVmBytecode? bytecode = LeanVmProgram.Decode(ReadCompact())?.ToBytecode();
        if (bytecode is null || bytecode.FiatShamirIv != ExpectedIv || bytecode.Length != 1 << 23)
            throw new InvalidOperationException("The embedded leanVM aggregation program does not match its pinned Fiat-Shamir IV.");
        return bytecode;
    }
}
