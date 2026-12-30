// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CkzgLib;
using Nethermind.Core.Collections;
using Nethermind.Core.Cpu;
using Nethermind.Core.Threading;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.Crypto;

public static partial class KzgPolynomialCommitments
{
    /// <summary>
    /// <see href="https://eips.ethereum.org/EIPS/eip-4844#parameters"/>
    /// </summary>
    public static readonly UInt256 BlsModulus = new(18446744069414584321ul, 6034159408538082302ul, 3691218898639771653ul, 8353516859464449352ul);

    /// <summary><see cref="BlsModulus"/> as big-endian bytes, which unlike the field need no static initializer.</summary>
    internal static ReadOnlySpan<byte> BlsModulusBigEndian =>
    [
        0x73, 0xed, 0xa7, 0x53, 0x29, 0x9d, 0x7d, 0x48, 0x33, 0x39, 0xd8, 0x08, 0x09, 0xa1, 0xd8, 0x05,
        0x53, 0xbd, 0xa4, 0x02, 0xff, 0xfe, 0x5b, 0xfe, 0xff, 0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x01
    ];

    // Bounded to half the logical cores so peer-triggered KZG work does not starve block processing.
    // Property rather than const expression so zkEVM builds fold away parallel branches without CS0162.
    internal static bool CanParallelizePeerKzg => RuntimeInformation.ProcessorCount >= 4;
    internal static ParallelOptions PeerParallelOptions =>
        field ??= new() { MaxDegreeOfParallelism = Math.Max(1, RuntimeInformation.ProcessorCount / 2) };

    public const byte KzgBlobHashVersionV1 = 1;

    /// <summary>
    /// The loaded trusted setup handle.
    /// </summary>
    /// <remarks>
    /// Blocks until an in-flight <see cref="InitializeAsync"/> completes, so a caller racing node startup
    /// never observes an unloaded setup.
    /// </remarks>
    /// <exception cref="KzgSetupUnavailableException">
    /// <see cref="InitializeAsync"/> was never called, or the load failed.
    /// </exception>
    internal static nint CkzgSetup
    {
        get
        {
            nint setup = Volatile.Read(ref _ckzgSetup);
            return setup != nint.Zero ? setup : AwaitSetup();
        }
    }

    private static nint AwaitSetup()
    {
        Task initialization = Volatile.Read(ref _initializeTask)
            ?? throw new KzgSetupUnavailableException($"KZG trusted setup is not loaded; call {nameof(InitializeAsync)} first");

        try
        {
            initialization.GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is not KzgSetupUnavailableException)
        {
            throw new KzgSetupUnavailableException("KZG trusted setup failed to load", e);
        }

        return Volatile.Read(ref _ckzgSetup);
    }

    private static nint _ckzgSetup = nint.Zero;
    private static Task? _initializeTask;
    private static readonly Lock _initializeLock = new();

    public static bool IsInitialized => Volatile.Read(ref _ckzgSetup) != nint.Zero;

    public static Task InitializeAsync(ILogger logger = default, string? setupFilePath = null)
    {
        if (_initializeTask is not null)
            return _initializeTask;

        lock (_initializeLock)
        {
            _initializeTask ??= Task.Run(() => LoadTrustedSetup(logger, setupFilePath));
            return _initializeTask;
        }
    }

    private static void LoadTrustedSetup(ILogger logger, string? setupFilePath)
    {
        if (_ckzgSetup != nint.Zero)
            return;

        string trustedSetupTextFileLocation = setupFilePath ??
            Path.Combine(AppContext.BaseDirectory, "kzg_trusted_setup.txt");

        if (logger.IsInfo)
            logger.Info($"Loading {nameof(Ckzg)} trusted setup from file {trustedSetupTextFileLocation}");

        try
        {
            nint setup = Ckzg.LoadTrustedSetup(trustedSetupTextFileLocation, 8);

            if (setup == nint.Zero)
                throw new InvalidOperationException("Failed to load trusted setup");

            try
            {
                LoadPointEvaluationLines(setup);
            }
            catch
            {
                Ckzg.FreeTrustedSetup(setup);
                throw;
            }

            Volatile.Write(ref _ckzgSetup, setup);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException or IOException or UnauthorizedAccessException)
        {
            throw new KzgSetupUnavailableException(
                $"Unable to load KZG trusted setup from '{trustedSetupTextFileLocation}'. The file may be missing, unreadable, or invalid.", e);
        }
    }

    /// <summary>Prepares the trusted setup data that <see cref="VerifyProof"/> needs besides the c-kzg setup.</summary>
    static partial void LoadPointEvaluationLines(nint setup);

    /// <param name="commitment">Hash256 to calculate hash from.</param>
    /// <param name="hashBuffer">Holds the output, can safely contain any data before the call.</param>
    /// <returns><c>true</c> if succeeds; otherwise, <c>false</c>.</returns>
    public static partial bool TryComputeCommitmentHashV1(ReadOnlySpan<byte> commitment, Span<byte> hashBuffer);

    public static partial bool VerifyProof(
        ReadOnlySpan<byte> commitment,
        ReadOnlySpan<byte> z,
        ReadOnlySpan<byte> y,
        ReadOnlySpan<byte> proof
    );

    public static void ComputeCellProofs(ReadOnlySpan<byte> blob, Span<byte> cellProofs)
    {
        using ArrayPoolSpan<byte> cells = new(Ckzg.CellsPerExtBlob * Ckzg.BytesPerCell);
        Ckzg.ComputeCellsAndKzgProofs(cells, cellProofs, blob, CkzgSetup);
    }

    /// <summary>
    /// Computes a single blob KZG proof for a blob and its commitment.
    /// </summary>
    /// <param name="blob">The input blob data. The span must be exactly <c>BYTES_PER_BLOB</c> bytes.</param>
    /// <param name="commitment">The KZG commitment for <paramref name="blob"/>. The span must be exactly <c>BYTES_PER_COMMITMENT</c> bytes.</param>
    /// <param name="proof">The output span where the <c>BYTES_PER_PROOF</c> proof is written.</param>
    public static void ComputeBlobProof(ReadOnlySpan<byte> blob, ReadOnlySpan<byte> commitment, Span<byte> proof) =>
        Ckzg.ComputeBlobKzgProof(proof, blob, commitment, CkzgSetup);

    public static void ComputeCommitment(ReadOnlySpan<byte> blob, Span<byte> commitment) =>
        Ckzg.BlobToKzgCommitment(commitment, blob, CkzgSetup);

    /// <param name="blob">The input blob data.</param>
    /// <param name="cells">The output span of size <c>CELLS_PER_EXT_BLOB * BYTES_PER_CELL</c> (262144 bytes) where cells will be written.</param>
    public static void ComputeCells(ReadOnlySpan<byte> blob, Span<byte> cells) => Ckzg.ComputeCells(cells, blob, CkzgSetup);

    /// <summary>
    /// EIP-7594 <c>verify_cell_kzg_proof_batch</c>: verifies <paramref name="count"/> cells, each against its own commitment and proof.
    /// </summary>
    /// <param name="commitments">The <c>BYTES_PER_COMMITMENT</c> commitment of each cell, concatenated.</param>
    /// <param name="cellIndices">The extended-blob index of each cell.</param>
    /// <param name="cells">The <c>BYTES_PER_CELL</c> cells, concatenated.</param>
    /// <param name="proofs">The <c>BYTES_PER_PROOF</c> proof of each cell, concatenated.</param>
    /// <param name="count">The number of cells.</param>
    /// <returns><c>true</c> if every proof is valid.</returns>
    public static bool VerifyCellProofBatch(ReadOnlySpan<byte> commitments, ReadOnlySpan<ulong> cellIndices, ReadOnlySpan<byte> cells, ReadOnlySpan<byte> proofs, int count) =>
        Ckzg.VerifyCellKzgProofBatch(commitments, cellIndices, cells, proofs, count, CkzgSetup);

    /// <summary>
    /// EIP-7594 <c>recover_cells_and_kzg_proofs</c>: rebuilds every cell and proof of an extended blob from at least half of its cells.
    /// </summary>
    /// <param name="recoveredCells">The output span of size <c>CELLS_PER_EXT_BLOB * BYTES_PER_CELL</c>.</param>
    /// <param name="recoveredProofs">The output span of size <c>CELLS_PER_EXT_BLOB * BYTES_PER_PROOF</c>.</param>
    /// <param name="cellIndices">The extended-blob index of each held cell.</param>
    /// <param name="cells">The held <c>BYTES_PER_CELL</c> cells, concatenated.</param>
    /// <param name="count">The number of held cells.</param>
    public static void RecoverCellsAndProofs(Span<byte> recoveredCells, Span<byte> recoveredProofs, ReadOnlySpan<ulong> cellIndices, ReadOnlySpan<byte> cells, int count) =>
        Ckzg.RecoverCellsAndKzgProofs(recoveredCells, recoveredProofs, cellIndices, cells, count, CkzgSetup);

    /// <summary>
    /// Returns whether <paramref name="blob"/> has length <c>BYTES_PER_BLOB</c> and every 32-byte field element
    /// is canonical (strictly less than <see cref="BlsModulus"/>).
    /// </summary>
    public static bool IsCanonicalBlob(ReadOnlySpan<byte> blob)
    {
        if (blob.Length != Ckzg.BytesPerBlob)
        {
            return false;
        }

        const byte modulusFirstByte = 0x73;
        for (int offset = 0; offset < Ckzg.BytesPerBlob; offset += Ckzg.BytesPerFieldElement)
        {
            byte firstByte = blob[offset];
            if (firstByte < modulusFirstByte)
            {
                continue;
            }

            if (firstByte > modulusFirstByte
                || blob.Slice(offset, Ckzg.BytesPerFieldElement).SequenceCompareTo(BlsModulusBigEndian) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    internal delegate bool ChunkVerifier(int start, int length, ref int failed);

    private const int ChunkFailed = 1;
    private const int ChunkUnavailable = 2;

    /// <summary>
    /// Records that a chunk could not be verified because of a local failure rather than invalid input,
    /// unless another chunk already failed.
    /// </summary>
    internal static void MarkChunkUnavailable(ref int failed) => Interlocked.CompareExchange(ref failed, ChunkUnavailable, 0);

    /// <summary>
    /// Splits <paramref name="itemCount"/> items into balanced chunks bounded by
    /// [<paramref name="minItemsPerChunk"/>, <paramref name="maxItemsPerChunk"/>] and runs
    /// <paramref name="verifyChunk"/> across workers with early exit on the first failure.
    /// </summary>
    /// <param name="unavailable">Set when the first recorded failure was a chunk that called
    /// <see cref="MarkChunkUnavailable"/>.</param>
    internal static bool VerifyInChunks(
        int itemCount,
        int minItemsPerChunk,
        int maxItemsPerChunk,
        ParallelOptions parallelOptions,
        ChunkVerifier verifyChunk,
        out bool unavailable)
    {
        unavailable = false;
        if (itemCount <= 0)
        {
            return true;
        }

        int failed = 0;
        int maxChunks = itemCount / minItemsPerChunk;
        if (maxChunks <= 1)
        {
            return VerifySingleChunk(itemCount, verifyChunk, out unavailable);
        }

        int maxWorkers = parallelOptions.MaxDegreeOfParallelism > 0
            ? parallelOptions.MaxDegreeOfParallelism
            : RuntimeInformation.ProcessorCount;
        int minChunksForMemoryCap = (itemCount + maxItemsPerChunk - 1) / maxItemsPerChunk;
        int targetChunks = maxWorkers > 1
            ? Math.Max(minChunksForMemoryCap, maxWorkers)
            : minChunksForMemoryCap;
        int chunkCount = Math.Min(maxChunks, targetChunks);
        if (chunkCount <= 1)
        {
            return VerifySingleChunk(itemCount, verifyChunk, out unavailable);
        }

        int baseItems = itemCount / chunkCount;
        int remainder = itemCount % chunkCount;

        ParallelUnbalancedWork.For(0, chunkCount, parallelOptions, chunkIndex =>
        {
            if (Volatile.Read(ref failed) != 0)
            {
                return;
            }

            int start = chunkIndex * baseItems + Math.Min(chunkIndex, remainder);
            int length = baseItems + (chunkIndex < remainder ? 1 : 0);
            if (!verifyChunk(start, length, ref failed))
            {
                Interlocked.CompareExchange(ref failed, ChunkFailed, 0);
            }
        });

        int outcome = Volatile.Read(ref failed);
        unavailable = outcome == ChunkUnavailable;
        return outcome == 0;
    }

    private static bool VerifySingleChunk(int itemCount, ChunkVerifier verifyChunk, out bool unavailable)
    {
        int failed = 0;
        bool valid = verifyChunk(0, itemCount, ref failed);
        unavailable = !valid && failed == ChunkUnavailable;
        return valid;
    }
}
