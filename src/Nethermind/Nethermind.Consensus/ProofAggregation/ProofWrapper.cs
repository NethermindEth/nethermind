// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using CkzgLib;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>An EIP-8437 proof wrapper <c>[transactions, deps, recursive-stark]</c>: frame transactions whose leanSPHINCS
/// proofs one EIP-8288 recursive proof replaces.</summary>
/// <remarks>
/// Each transaction is in its aggregate form: EIP-8141's network encoding with every aggregatable proof frame stripped, as
/// a block strips it (<see cref="Eip8288Dependencies.Strip(Transaction)"/>); the other proofs stay inline. A wrapper is
/// identified by the Keccak-256 of its complete canonical encoding, which <see cref="ProofWrapperCodec.MaxWrapperBytes"/>
/// bounds.
/// </remarks>
public sealed class ProofWrapper
{
    /// <summary>The aggregate transaction encodings, <c>FRAME_TX_TYPE || rlp(tx)</c>, or for a blob-carrying one
    /// <c>FRAME_TX_TYPE || rlp([tx, version, [], commitments, cell_proofs])</c>, in strictly ascending <c>tx-id</c> order.</summary>
    public required byte[][] EncodedTransactions { get; init; }

    /// <summary>The <c>encoding-hash</c> of each of <see cref="EncodedTransactions"/>, index for index.</summary>
    public required ValueHash256[] EncodingHashes { get; init; }

    /// <summary>The decoded transactions, index for index with <see cref="EncodedTransactions"/>.</summary>
    /// <remarks>Their hashes are their <c>tx-id</c>s (<see cref="FrameTxId"/>). Once <see cref="ProofWrapperCodec.MarkAggregated"/>
    /// runs, their stripped frames are proven by the wrapper's aggregate.</remarks>
    public required MempoolTransaction[] Transactions { get; init; }

    /// <summary>The canonical union of the transactions' aggregated dependencies.</summary>
    public required IReadOnlyList<AggregatedDependency> Deps { get; init; }

    public required byte[] Proof { get; init; }

    /// <summary>The complete canonical encoding.</summary>
    public required byte[] Encoded { get; init; }

    public required Hash256 Hash { get; init; }

    /// <summary>EIP-8288 <c>get_deps_hash</c> of <see cref="Deps"/>, which keys the statement the proof proves.</summary>
    public required ValueHash256 StatementHash { get; init; }

    /// <summary>EIP-8437's <c>deps-hash</c>, see <see cref="ProofWrapperCodec.ComputeDepsHash"/>.</summary>
    public required ValueHash256 DepsHash { get; init; }

    /// <summary>Keccak-256 of the concatenated, ascending <c>tx-id</c>s: EIP-8437's <c>txs-hash</c>.</summary>
    public required ValueHash256 TxsHash { get; init; }

    /// <summary>The ascending <c>tx-id</c>s: EIP-8437's manifest.</summary>
    public required Hash256[] Manifest { get; init; }

    public int Length => Encoded.Length;

    /// <summary>EIP-8437's announcement <c>flags</c>: <see cref="ProofWrapperCodec.BlobsFlag"/> exactly when a transaction
    /// carries blobs.</summary>
    public byte Flags
    {
        get
        {
            foreach (MempoolTransaction transaction in Transactions)
            {
                if (transaction.CarriesBlobs) return ProofWrapperCodec.BlobsFlag;
            }

            return 0;
        }
    }
}

/// <summary>Encodes, decodes and checks EIP-8437 proof wrappers.</summary>
public static class ProofWrapperCodec
{
    /// <summary>EIP-8437 <c>MAX_WRAPPER_BYTES</c> (2 MiB).</summary>
    public const int MaxWrapperBytes = 1 << 21;

    /// <summary>The announcement flag set when a wrapper's transactions carry blobs; every other bit is reserved.</summary>
    public const byte BlobsFlag = 0x01;

    /// <summary>A wrapper's dependency entry: <c>bytes32(LEANSPHINCS_SCHEME) || msg || key</c>.</summary>
    public const int DependencyEntryLength = 96;

    /// <summary>The network encoding of an aggregate transaction: its typed envelope, with its blob sidecar, and its
    /// aggregatable proof frames stripped.</summary>
    public const RlpBehaviors TransactionBehaviors = RlpBehaviors.SkipTypedWrapping | RlpBehaviors.AllowStrippedProofs;

    public const string NotAggregatable = "wrapper transaction has no aggregatable proof frame";
    public const string CoveredProofRetained = "wrapper transaction retains the proof of an aggregatable proof frame";
    public const string DepsMismatch = "wrapper deps are not the canonical union of its transactions' aggregatable claims";
    public const string InvalidBlobSidecar = "wrapper transaction blob sidecar must elide blob data and match its versioned hashes";

    private static readonly int ReferenceLength = Rlp.LengthOfSequence(Rlp.LengthOfKeccakRlp);

    /// <summary>The outcome of <see cref="TryDecode"/>, which decides how the sender is treated.</summary>
    public enum Verdict
    {
        Valid,

        /// <summary>A transport violation: discarded, and its sender may be penalized.</summary>
        Malformed,

        /// <summary>A compact reference this node holds no encoding for: retried in full, without penalty.</summary>
        CacheMiss,

        /// <summary>A dependency-rule failure: discarded, but its sender is not penalized.</summary>
        Invalid,

    }

    /// <summary>The aggregate encoding of a validated frame transaction, complete or already aggregate: its network encoding
    /// with every aggregatable proof frame stripped and its blob data elided, or <see langword="null"/> when it has no
    /// aggregatable proof frame or lacks its blob sidecar.</summary>
    /// <remarks>The other proofs are kept, so the same transaction normalized from any complete copy encodes identically.</remarks>
    public static byte[]? Normalize(MempoolTransaction tx)
    {
        if (tx.Type != TxType.FrameTx || !HasAggregatableFrame(tx.Transaction)) return null;

        // Strip copies a transaction it strips; one already stripped is copied here, so encoding leaves the pooled instance as
        // it was.
        Transaction copy = Eip8288Dependencies.Strip(tx.Transaction);
        if (ReferenceEquals(copy, tx.Transaction))
        {
            copy = new Transaction();
            tx.Transaction.CopyTo(copy);
        }

        // EIP-8070 elides the blob data; the commitments and cell proofs stay, so the encoding hash binds them.
        ShardBlobNetworkWrapper? elided = tx.CarriesBlobs && tx.NetworkWrapper is { } blobs
            ? new ShardBlobNetworkWrapper([], blobs.Commitments, blobs.Proofs, blobs.Version)
            : null;
        if (tx.CarriesBlobs && elided is null) return null;
        return MempoolTxDecoder.Instance.Encode(new MempoolTransaction(copy, elided), TransactionBehaviors);
    }

    /// <summary>EIP-8437's <c>encoding-hash</c>: Keccak-256 of an aggregate transaction encoding, without its RLP string prefix.</summary>
    public static ValueHash256 EncodingHash(ReadOnlySpan<byte> encodedTransaction) => ValueKeccak.Compute(encodedTransaction);

    /// <summary>The dependencies of <paramref name="tx"/>'s aggregatable proof frames, stripped or not, unsorted and with
    /// repetitions.</summary>
    public static List<AggregatedDependency> AggregatedDependencies(Transaction tx)
    {
        List<AggregatedDependency> dependencies = [];
        ValueHash256? sigHash = null;
        foreach (TxFrame frame in tx.Frames ?? [])
        {
            if (Eip8288Dependencies.IsAggregatable(frame)) dependencies.Add(AggregatedDependencyProof.Dependency(tx, frame, ref sigHash));
        }

        return dependencies;
    }

    /// <summary>Builds the canonical wrapper of <paramref name="encodedTransactions"/>, already in ascending <c>tx-id</c>
    /// order, proven by <paramref name="proof"/>.</summary>
    /// <exception cref="ArgumentException">The encoding exceeds <see cref="MaxWrapperBytes"/>.</exception>
    public static ProofWrapper Create(IReadOnlyList<byte[]> encodedTransactions, IReadOnlyList<MempoolTransaction> transactions,
        IReadOnlyList<AggregatedDependency> deps, byte[] proof)
    {
        byte[] encoded = Encode(encodedTransactions, deps, proof);
        return Create(encodedTransactions, transactions, deps, proof, encoded, Keccak.Compute(encoded));
    }

    /// <param name="encoded">The canonical encoding of the wrapper, already built.</param>
    /// <param name="hash">The hash of <paramref name="encoded"/>.</param>
    private static ProofWrapper Create(IReadOnlyList<byte[]> encodedTransactions, IReadOnlyList<MempoolTransaction> transactions,
        IReadOnlyList<AggregatedDependency> deps, byte[] proof, byte[] encoded, Hash256 hash)
    {
        if (encoded.Length > MaxWrapperBytes) throw new ArgumentException("Proof wrapper exceeds MAX_WRAPPER_BYTES.", nameof(encodedTransactions));

        Hash256[] manifest = new Hash256[transactions.Count];
        for (int i = 0; i < manifest.Length; i++) manifest[i] = transactions[i].Hash!;
        ValueHash256[] encodingHashes = new ValueHash256[encodedTransactions.Count];
        for (int i = 0; i < encodingHashes.Length; i++) encodingHashes[i] = EncodingHash(encodedTransactions[i]);
        return new ProofWrapper
        {
            EncodedTransactions = [.. encodedTransactions],
            EncodingHashes = encodingHashes,
            Transactions = [.. transactions],
            Deps = deps,
            Proof = proof,
            Encoded = encoded,
            Hash = hash,
            StatementHash = Eip8288Dependencies.ComputeDepsHash(deps),
            DepsHash = ComputeDepsHash(deps),
            TxsHash = ComputeTxsHash(manifest),
            Manifest = manifest,
        };
    }

    /// <summary>EIP-8437's <c>txs-hash</c> of a manifest.</summary>
    public static ValueHash256 ComputeTxsHash(IReadOnlyList<Hash256> manifest)
    {
        KeccakHash hash = KeccakHash.Create();
        foreach (Hash256 txHash in manifest) hash.Update(txHash.Bytes);
        return hash.GenerateValueHash();
    }

    /// <summary>Encodes <c>[transactions, deps, recursive-stark]</c> canonically.</summary>
    public static byte[] Encode(IReadOnlyList<byte[]> encodedTransactions, IReadOnlyList<AggregatedDependency> deps, ReadOnlySpan<byte> proof) =>
        Encode(encodedTransactions, RawDeps(deps), proof, null, null);

    /// <summary>Encodes <paramref name="wrapper"/> for a compact response, writing the transactions <paramref name="reference"/>
    /// selects by their <c>encoding-hash</c> as <c>[encoding-hash]</c> references.</summary>
    public static byte[] EncodeCompact(ProofWrapper wrapper, Func<ValueHash256, bool> reference) =>
        Encode(wrapper.EncodedTransactions, RawDeps(wrapper.Deps), wrapper.Proof, wrapper.EncodingHashes, reference);

    private static byte[] RawDeps(IReadOnlyList<AggregatedDependency> deps)
    {
        byte[] rawDeps = new byte[deps.Count * DependencyEntryLength];
        for (int i = 0; i < deps.Count; i++) WriteEntry(deps[i], rawDeps.AsSpan(i * DependencyEntryLength, DependencyEntryLength));
        return rawDeps;
    }

    private static byte[] Encode(IReadOnlyList<byte[]> encodedTransactions, ReadOnlySpan<byte> rawDeps, ReadOnlySpan<byte> proof,
        ValueHash256[]? encodingHashes, Func<ValueHash256, bool>? reference)
    {
        bool[] references = new bool[encodedTransactions.Count];
        int txsLength = 0;
        for (int i = 0; i < references.Length; i++)
        {
            byte[] transaction = encodedTransactions[i];
            // A reference is used only where it is smaller, as EIP-8437 asks.
            references[i] = reference is not null && Rlp.LengthOf(transaction) > ReferenceLength && reference(encodingHashes![i]);
            txsLength += references[i] ? ReferenceLength : Rlp.LengthOf(transaction);
        }

        int depCount = rawDeps.Length / DependencyEntryLength;
        int depsLength = depCount * Rlp.LengthOfByteString(DependencyEntryLength, 0);
        int contentLength = Rlp.LengthOfSequence(txsLength) + Rlp.LengthOfSequence(depsLength) + Rlp.LengthOf(proof);

        byte[] encoded = new byte[Rlp.LengthOfSequence(contentLength)];
        RlpWriter writer = RlpWriter.ContentWriter(encoded);
        RlpSequence outer = writer.StartSequence(contentLength);
        RlpSequence txs = writer.StartSequence(txsLength);
        for (int i = 0; i < references.Length; i++)
        {
            if (!references[i])
            {
                writer.Write(encodedTransactions[i]);
                continue;
            }

            RlpSequence referenceSequence = writer.StartSequence(Rlp.LengthOfKeccakRlp);
            writer.Encode(encodingHashes![i]);
            writer.EndSequence(referenceSequence);
        }

        writer.EndSequence(txs);
        RlpSequence depsSequence = writer.StartSequence(depsLength);
        for (int i = 0; i < depCount; i++) writer.Write(rawDeps.Slice(i * DependencyEntryLength, DependencyEntryLength));
        writer.EndSequence(depsSequence);
        writer.Write(proof);
        writer.EndSequence(outer);
        return encoded;
    }

    /// <summary>Decodes one wrapper item and checks it against its transactions' proof frames, short of verifying its proof.</summary>
    /// <param name="item">The wrapper's RLP item as received.</param>
    /// <param name="resolve">Resolves a compact <c>[encoding-hash]</c> reference to a cached aggregate transaction encoding,
    /// or <see langword="null"/> when references are not allowed, as in a <c>compact = 0</c> response.</param>
    /// <param name="maxLength">The announced length the reconstructed wrapper may not exceed.</param>
    /// <param name="canonicalHash">The hash of the reconstructed canonical wrapper, set whenever it was reconstructed, so that
    /// a wrapper found invalid is attributed to the hash it really has.</param>
    public static Verdict TryDecode(ReadOnlySpan<byte> item, Func<ValueHash256, byte[]?>? resolve, int maxLength,
        out ProofWrapper? wrapper, out string? error, out ValueHash256 canonicalHash)
    {
        wrapper = null;
        error = null;
        canonicalHash = default;
        List<byte[]> encodedTransactions = [];
        List<MempoolTransaction> transactions = [];
        byte[] rawDeps;
        byte[] proof;
        int bound = Math.Min(maxLength, MaxWrapperBytes);
        try
        {
            RlpReader reader = new(item);
            RlpReader content = reader.EnterSequence(out int contentLength);
            RlpReader txs = content.EnterSequence(out int txsLength);
            int reconstructed = 0;
            Hash256? previous = null;
            while (txs.HasNext)
            {
                byte[] encoded;
                if (txs.IsNextSequence)
                {
                    if (resolve is null) return Fail(Verdict.Malformed, "reference in a full response", out error);
                    RlpReader reference = txs.EnterSequence(out int referenceLength);
                    ValueHash256 encodingHash = new(reference.ReadBytes(ValueHash256.MemorySize));
                    txs.ExitSequence(reference, referenceLength);
                    if (resolve(encodingHash) is not { } cached) return Fail(Verdict.CacheMiss, "unresolved encoding reference", out error);
                    encoded = cached;
                }
                else
                {
                    encoded = txs.ReadBytes().ToArray();
                }

                // The complete wrapper determines the byte bound, so reconstruction stops as soon as it would cross it.
                reconstructed += Rlp.LengthOf(encoded);
                if (reconstructed > bound) return Fail(Verdict.Malformed, "reconstructed wrapper exceeds its bound", out error);

                MempoolTransaction transaction = DecodeTransaction(encoded);
                if (previous is not null && previous.CompareTo(transaction.Hash!) >= 0)
                    return Fail(Verdict.Malformed, "wrapper transactions are not in strictly ascending tx-id order", out error);
                previous = transaction.Hash;
                encodedTransactions.Add(encoded);
                transactions.Add(transaction);
            }

            content.ExitSequence(txs, txsLength);
            RlpReader depsReader = content.EnterSequence(out int depsLength);
            rawDeps = new byte[depsLength];
            int offset = 0;
            while (depsReader.HasNext)
            {
                depsReader.ReadBytes(DependencyEntryLength).CopyTo(rawDeps.AsSpan(offset));
                offset += DependencyEntryLength;
            }

            content.ExitSequence(depsReader, depsLength);
            proof = content.ReadBytes().ToArray();
            reader.ExitSequence(content, contentLength);
            if (reader.HasNext) return Fail(Verdict.Malformed, "trailing bytes after the wrapper", out error);
            Array.Resize(ref rawDeps, offset);
        }
        catch (Exception exception) when (exception is RlpReaderException)
        {
            return Fail(Verdict.Malformed, exception.Message, out error);
        }

        if (transactions.Count == 0) return Fail(Verdict.Malformed, "wrapper carries no transaction", out error);
        byte[] canonical = Encode(encodedTransactions, rawDeps, proof, null, null);
        Hash256 hash = Keccak.Compute(canonical);
        canonicalHash = hash.ValueHash256;
        // EIP-8437 bounds the bare STARK by MAX_DEPENDENCY_PROOF_BYTES and the deps by MAX_AGGREGATED_DEPS, before any proof work.
        if (proof.Length is 0 or > Eip8288Constants.MaxDependencyProofBytes) return Fail(Verdict.Invalid, "wrapper proof is empty or too large", out error);
        if (rawDeps.Length / DependencyEntryLength > Eip8288Constants.MaxAggregatedDeps)
            return Fail(Verdict.Invalid, "wrapper deps exceed MAX_AGGREGATED_DEPS", out error);

        List<AggregatedDependency> expected = [];
        foreach (MempoolTransaction transaction in transactions)
        {
            Verdict verdict = CheckProofs(transaction, expected, out error);
            if (verdict != Verdict.Valid) return verdict;
        }

        List<AggregatedDependency> deps = Eip8288Dependencies.Canonicalize(expected);
        if (!Matches(deps, rawDeps)) return Fail(Verdict.Invalid, DepsMismatch, out error);

        // Matching deps encode exactly as the wire ones did.
        ProofWrapper created = Create(encodedTransactions, transactions, deps, proof, canonical, hash);
        if (created.Length > bound) return Fail(Verdict.Malformed, "reconstructed wrapper exceeds its bound", out error);
        wrapper = created;
        return Verdict.Valid;
    }

    /// <inheritdoc cref="TryDecode(ReadOnlySpan{byte}, Func{ValueHash256, byte[]}?, int, out ProofWrapper?, out string?, out ValueHash256)"/>
    public static Verdict TryDecode(ReadOnlySpan<byte> item, Func<ValueHash256, byte[]?>? resolve, int maxLength,
        out ProofWrapper? wrapper, out string? error) => TryDecode(item, resolve, maxLength, out wrapper, out error, out _);

    /// <summary>Verifies <paramref name="wrapper"/>'s leanVM aggregate against its exact dependency union.</summary>
    public static bool VerifyProof(ProofWrapper wrapper, ILeanProofVerifier verifier) => verifier.VerifyAggregate(wrapper.Proof, wrapper.Deps);

    /// <summary>Marks the stripped proof frames of a verified wrapper's transactions as proven by its aggregate.</summary>
    public static void MarkAggregated(ProofWrapper wrapper)
    {
        foreach (MempoolTransaction transaction in wrapper.Transactions) Eip8288Dependencies.MarkAggregated(transaction.Transaction);
    }

    private static MempoolTransaction DecodeTransaction(byte[] encoded)
    {
        MempoolTransaction transaction;
        try
        {
            transaction = MempoolTxDecoder.Instance.DecodeCompleteNotNull(encoded, TransactionBehaviors);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new RlpReaderException("wrapper transaction is not a frame transaction in aggregate form", exception);
        }

        // EIP-8437: the elided blob field is the empty list, not an empty byte string, which the decoder would also take.
        if (transaction.CarriesBlobs && !IsBlobFieldAList(encoded)) throw new RlpReaderException("elided blob field is not a list");
        transaction.Hash ??= transaction.Transaction.CalculateHash();
        return transaction;
    }

    /// <summary>Whether the blob field of a blob-carrying network encoding, <c>[tx, version, blobs, commitments, cell_proofs]</c>,
    /// is a list.</summary>
    private static bool IsBlobFieldAList(ReadOnlySpan<byte> encoded)
    {
        RlpReader reader = new(encoded[1..]);
        RlpReader fields = reader.EnterSequence(out _);
        fields.SkipItem();
        if (!fields.IsNextSequence) fields.SkipItem();
        return fields.ReadEncodedItem()[0] >= 0xc0;
    }

    private static bool HasAggregatableFrame(Transaction tx)
    {
        foreach (TxFrame frame in tx.Frames ?? [])
        {
            if (Eip8288Dependencies.IsAggregatable(frame)) return true;
        }

        return false;
    }

    /// <remarks>The decoder admits a stripped frame only where it is aggregatable, so every other proof is inline.</remarks>
    private static Verdict CheckProofs(MempoolTransaction transaction, List<AggregatedDependency> deps, out string? error)
    {
        error = null;
        if (transaction.Type != TxType.FrameTx || !FrameTxValidation.HasStrippedProof(transaction.Transaction))
            return Fail(Verdict.Invalid, NotAggregatable, out error);
        if (transaction.CarriesBlobs ? !HasElidedSidecar(transaction) : transaction.NetworkWrapper is not null)
            return Fail(Verdict.Invalid, InvalidBlobSidecar, out error);
        if (Eip8288Dependencies.HasUnstrippedAggregatableFrame(transaction.Transaction)) return Fail(Verdict.Invalid, CoveredProofRetained, out error);

        deps.AddRange(AggregatedDependencies(transaction.Transaction));
        return Verdict.Valid;
    }

    /// <summary>EIP-8070's elided sidecar: no blob data, and a commitment per versioned hash, hashing to it, with all its
    /// cell proofs.</summary>
    private static bool HasElidedSidecar(MempoolTransaction transaction)
    {
        if (transaction.NetworkWrapper is not ShardBlobNetworkWrapper { Blobs.Length: 0, Version: ProofVersion.V1 } sidecar
            || transaction.BlobVersionedHashes is not { } hashes || sidecar.Commitments.Length != hashes.Length
            || sidecar.Proofs.Length != hashes.Length * Ckzg.CellsPerExtBlob * ShardBlobNetworkWrapper.BytesPerProof)
        {
            return false;
        }

        Span<byte> hash = stackalloc byte[32];
        for (int i = 0; i < hashes.Length; i++)
        {
            if (sidecar.Commitments[i] is not { Length: Ckzg.BytesPerCommitment } commitment
                || !KzgPolynomialCommitments.TryComputeCommitmentHashV1(commitment, hash) || !hash.SequenceEqual(hashes[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Matches(List<AggregatedDependency> deps, ReadOnlySpan<byte> rawDeps)
    {
        if (rawDeps.Length != deps.Count * DependencyEntryLength) return false;
        Span<byte> triple = stackalloc byte[DependencyEntryLength];
        for (int i = 0; i < deps.Count; i++)
        {
            WriteEntry(deps[i], triple);
            if (!triple.SequenceEqual(rawDeps.Slice(i * DependencyEntryLength, DependencyEntryLength))) return false;
        }

        return true;
    }

    /// <summary>Writes <paramref name="dependency"/>'s 96-byte wire entry.</summary>
    public static void WriteEntry(AggregatedDependency dependency, Span<byte> destination)
    {
        destination[..31].Clear();
        destination[31] = Eip8288Constants.LeanSphincsScheme;
        dependency.WriteTo(destination[32..]);
    }

    /// <summary>EIP-8437's <c>deps-hash</c>: Keccak-256 of the concatenated 96-byte entries, a wire hint independent of EIP-8288's
    /// <c>block_deps_hash</c>.</summary>
    public static ValueHash256 ComputeDepsHash(IReadOnlyList<AggregatedDependency> deps)
    {
        KeccakHash hash = KeccakHash.Create();
        Span<byte> entry = stackalloc byte[DependencyEntryLength];
        foreach (AggregatedDependency dependency in deps)
        {
            WriteEntry(dependency, entry);
            hash.Update(entry);
        }

        return hash.GenerateValueHash();
    }

    private static Verdict Fail(Verdict verdict, string message, out string? error)
    {
        error = message;
        return verdict;
    }
}
