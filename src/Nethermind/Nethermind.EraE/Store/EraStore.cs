// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.IO.Abstractions;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.EraE.Archive;
using Nethermind.EraE.E2Store;
using EraException = Nethermind.Era1.Exceptions.EraException;
using EraVerificationException = Nethermind.Era1.Exceptions.EraVerificationException;
using Nethermind.EraE.Export;
using Nethermind.Int256;

namespace Nethermind.EraE.Store;

public sealed class EraStore : IEraStore
{
    private static readonly char[] _eraSeparator = ['-'];

    private readonly ISpecProvider _specProvider;
    private readonly IBlockValidator _blockValidator;
    private readonly IReadOnlyDictionary<long, ValueHash256>? _trustedAccumulators;
    private readonly Proofs.Validator? _validator;

    private readonly Dictionary<long, string> _epochs;
    private readonly Dictionary<long, ValueHash256> _checksumsByEpoch = [];

    private readonly ConcurrentDictionary<long, bool> _verifiedEpochs = new();
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _epochLocks = new();

    private readonly int _maxOpenFile;
    private readonly ConcurrentDictionary<int, (long Epoch, EraReader Reader)> _openedReader = new();

    private readonly ulong _maxEraSize;
    private readonly int _verifyConcurrency;
    private volatile bool _disposed;

    private readonly Lazy<(ulong First, ulong Last)> _blockRange;

    public (ulong First, ulong Last) BlockRange => _blockRange.Value;

    private int LastEpoch { get; }
    private int FirstEpoch { get; } = int.MaxValue;

    public EraStore(
        ISpecProvider specProvider,
        IBlockValidator blockValidator,
        IFileSystem fileSystem,
        string networkName,
        ulong maxEraSize,
        IReadOnlyDictionary<long, ValueHash256>? trustedAccumulators,
        string directory,
        int verifyConcurrency = 0,
        Proofs.Validator? validator = null)
    {
        ArgumentNullException.ThrowIfNull(specProvider);
        ArgumentNullException.ThrowIfNull(blockValidator);
        ArgumentException.ThrowIfNullOrEmpty(networkName);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxEraSize, 0UL);

        _specProvider = specProvider;
        _blockValidator = blockValidator;
        _trustedAccumulators = trustedAccumulators;
        _validator = validator;
        _maxEraSize = maxEraSize;
        _maxOpenFile = Environment.ProcessorCount * 2;
        _verifyConcurrency = verifyConcurrency == 0 ? Environment.ProcessorCount : verifyConcurrency;

        Dictionary<long, string> checksumFiles = [];
        foreach (string line in fileSystem.File.ReadAllLines(Path.Join(directory, EraExporter.ChecksumsSHA256FileName)))
        {
            (long checksumEpoch, ValueHash256 hash) = EraPathUtils.ParseChecksumEntry(line, out string checksumFile);
            _checksumsByEpoch[checksumEpoch] = hash;
            checksumFiles[checksumEpoch] = checksumFile;
        }

        bool hasEraFile = false;
        _epochs = [];
        Dictionary<int, List<string>> duplicates = [];

        foreach (string file in EraPathUtils.GetAllEraFiles(directory, networkName, fileSystem))
        {
            string[] parts = Path.GetFileNameWithoutExtension(file).Split(_eraSeparator);
            if (parts.Length < 3 || !int.TryParse(parts[1], out int epoch) || epoch < 0)
                throw new ArgumentException($"Malformed EraE file '{file}'.", file);

            // When both the canonical .ere and the legacy .erae exist for an epoch, prefer .ere
            // so selection is deterministic regardless of filesystem enumeration order.
            if (!_epochs.TryGetValue(epoch, out string? existing) ||
                (EraPathUtils.IsCanonicalEraFile(file) && !EraPathUtils.IsCanonicalEraFile(existing)))
            {
                _epochs[epoch] = file;
            }

            if (existing is not null)
            {
                if (!duplicates.TryGetValue(epoch, out List<string>? files))
                    duplicates[epoch] = files = [existing];
                files.Add(file);
            }

            hasEraFile = true;
            if (epoch > LastEpoch) LastEpoch = epoch;
            if (epoch < FirstEpoch) FirstEpoch = epoch;
        }

        if (!hasEraFile)
            throw new EraException($"No relevant era files (.ere or .erae) found for network '{networkName}' in directory {directory}.");

        // A failed re-export can leave a new file beside the one the manifests name until an export of that epoch
        // succeeds. Read the file the checksum manifest names. Otherwise leave out placeholders, which an interrupted
        // export leaves, and read the only finished file, or the only finished .ere. An epoch with only placeholders
        // and no checksum entry cannot pass a validated read anyway, so it takes the first of them and does not keep
        // the other epochs from opening. In any other case the choice would depend on enumeration order.
        foreach ((int epoch, List<string> files) in duplicates)
        {
            if (checksumFiles.TryGetValue(epoch, out string? named) && files.Find(f => Path.GetFileName(f) == named) is { } namedFile)
            {
                _epochs[epoch] = namedFile;
                continue;
            }

            List<string> finished = files.FindAll(static f => !EraPathUtils.IsPlaceholderName(f));
            List<string> canonical = finished.FindAll(EraPathUtils.IsCanonicalEraFile);
            _epochs[epoch] = finished.Count == 1 ? finished[0]
                : canonical.Count == 1 ? canonical[0]
                : finished.Count == 0 && !_checksumsByEpoch.ContainsKey(epoch)
                    ? files.OrderBy(static f => !EraPathUtils.IsCanonicalEraFile(f)).ThenBy(static f => f, StringComparer.Ordinal).First()
                    : throw new EraException(
                        $"Epoch {epoch} has more than one era file and {EraExporter.ChecksumsSHA256FileName} names none of them: " +
                        $"{string.Join(", ", files.Select(static f => Path.GetFileName(f)))}. Re-export the epoch or remove the stale file.");
        }

        _blockRange = new Lazy<(ulong, ulong)>(() =>
        {
            using EraRenter f = RentReader(FirstEpoch, out EraReader firstReader);
            using EraRenter l = RentReader(LastEpoch, out EraReader lastReader);
            return (firstReader.FirstBlock, lastReader.LastBlock);
        });
    }

    private long GetEpochNumber(ulong blockNumber) => (long)(blockNumber / _maxEraSize);

    private EraReader GetReader(long epoch)
    {
        if (!_epochs.TryGetValue(epoch, out string? path))
            throw new ArgumentOutOfRangeException(nameof(epoch), epoch, "Epoch not available.");

        EraReader reader = new(new E2StoreReader(path));
        try
        {
            ulong firstBlock = reader.FirstBlock;
            ulong lastBlock = reader.LastBlock;
            if (GetEpochNumber(firstBlock) != epoch || GetEpochNumber(lastBlock) != epoch)
                throw new EraVerificationException($"Era file of epoch {epoch} holds blocks {firstBlock} to {lastBlock}, outside the epoch.");

            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    private async ValueTask EnsureEpochVerified(long epoch, EraReader reader, CancellationToken cancellation)
    {
        if (_verifiedEpochs.TryGetValue(epoch, out bool verified) && verified) return;

        EnsureEpochListed(_trustedAccumulators, epoch);
        SemaphoreSlim epochLock = _epochLocks.GetOrAddDisposable(epoch, static _ => new SemaphoreSlim(1, 1));
        await epochLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            // Double-check: another worker may have verified this epoch while we were waiting
            if (_verifiedEpochs.TryGetValue(epoch, out verified) && verified) return;

            // Both tasks share the same EraReader. E2StoreReader uses RandomAccess (positional I/O)
            // so concurrent reads from different offsets are safe without additional locking.
            Task checksumTask = Task.Run(() =>
            {
                ValueHash256 actual = reader.CalculateChecksum();
                if (!_checksumsByEpoch.TryGetValue(epoch, out ValueHash256 expected))
                    throw new EraVerificationException($"No checksum entry found for epoch {epoch}.");
                if (actual != expected)
                    throw new EraVerificationException($"Checksum mismatch for epoch {epoch}. Got {actual}, expected {expected}.");
            }, cancellation);

            Task accumulatorTask = Task.Run(async () =>
            {
                EnsureBlocksInEpoch(reader, epoch, _maxEraSize);
                ValueHash256 accRoot = await reader.VerifyContent(_specProvider, _blockValidator, _verifyConcurrency, _validator, cancellation).ConfigureAwait(false);
                EnsureTrustedAccumulator(_trustedAccumulators, epoch, accRoot);
            }, cancellation);

            await Task.WhenAll(checksumTask, accumulatorTask).ConfigureAwait(false);
            _verifiedEpochs.TryAdd(epoch, true);
        }
        finally
        {
            epochLock.Release();
        }
    }

    internal static void EnsureBlocksInEpoch(EraReader reader, long epoch, ulong maxEraSize)
    {
        if ((long)(reader.FirstBlock / maxEraSize) != epoch || (long)(reader.LastBlock / maxEraSize) != epoch)
            throw new EraVerificationException($"Blocks {reader.FirstBlock} to {reader.LastBlock} are not in epoch {epoch}.");
    }

    internal static void EnsureEpochListed(IReadOnlyDictionary<long, ValueHash256>? pins, long epoch)
    {
        if (pins is not null && !pins.ContainsKey(epoch))
            throw new EraVerificationException($"Epoch {epoch} is not trusted.");
    }

    /// <remarks>A pinned epoch must carry exactly its pinned root, so a file without a root cannot pass a non-zero pin.</remarks>
    internal static void EnsureTrustedAccumulator(IReadOnlyDictionary<long, ValueHash256>? trustedAccumulators, long epoch, in ValueHash256 accumulatorRoot)
    {
        if (trustedAccumulators is not null && (!trustedAccumulators.TryGetValue(epoch, out ValueHash256 trusted) || trusted != accumulatorRoot))
            throw new EraVerificationException($"AccumulatorRoot {accumulatorRoot} for epoch {epoch} is not trusted.");
    }

    public bool HasEpoch(ulong blockNumber) => _epochs.ContainsKey(GetEpochNumber(blockNumber));

    public ulong NextEraStart(ulong blockNumber)
    {
        long epoch = GetEpochNumber(blockNumber);
        using EraRenter _ = RentReader(epoch, out EraReader reader);
        return reader.LastBlock + 1;
    }

    public async Task<(Block?, TxReceipt[]?)> FindBlockAndReceipts(ulong number, bool ensureValidated = true, CancellationToken cancellation = default)
    {
        long epoch = GetEpochNumber(number);
        if (!_epochs.ContainsKey(epoch))
            return (null, null);

        using EraRenter _ = RentReader(epoch, out EraReader reader);
        if (ensureValidated) await EnsureEpochVerified(epoch, reader, cancellation);
        (Block b, TxReceipt[] r) = await reader.GetBlockByNumber(number, cancellation);
        return (b, r);
    }

    /// <inheritdoc/>
    public async Task<(Block?, ArrayPoolList<byte>?, TxReceipt[]?, UInt256?)> FindEncodedBlockAndReceipts(ulong number, bool ensureValidated = true, CancellationToken cancellation = default)
    {
        long epoch = GetEpochNumber(number);
        if (!_epochs.ContainsKey(epoch))
            return (null, null, null, null);

        using EraRenter _ = RentReader(epoch, out EraReader reader);
        if (ensureValidated) await EnsureEpochVerified(epoch, reader, cancellation);
        return await reader.GetEncodedBlockByNumber(number, cancellation);
    }

    private EraRenter RentReader(long epoch, out EraReader reader)
    {
        int shardIdx = (int)(epoch % _maxOpenFile);
        if (_openedReader.TryRemove(shardIdx, out (long Epoch, EraReader Reader) opened))
        {
            if (opened.Epoch == epoch)
            {
                reader = opened.Reader;
                return new EraRenter(this, reader, epoch);
            }

            if (!_openedReader.TryAdd(shardIdx, opened))
                opened.Reader.Dispose();
        }

        reader = GetReader(epoch);
        return new EraRenter(this, reader, epoch);
    }

    private void ReturnReader(long epoch, EraReader reader)
    {
        if (!_disposed)
        {
            int shardIdx = (int)(epoch % _maxOpenFile);

            if (_openedReader.TryAdd(shardIdx, (epoch, reader))) return;

            if (_openedReader.TryRemove(shardIdx, out (long Epoch, EraReader Reader) existing))
                existing.Reader.Dispose();

            if (_openedReader.TryAdd(shardIdx, (epoch, reader))) return;
        }

        reader.Dispose();
    }

    private readonly struct EraRenter(EraStore store, EraReader reader, long epoch) : IDisposable
    {
        public void Dispose() => store.ReturnReader(epoch, reader);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (KeyValuePair<int, (long Epoch, EraReader Reader)> kv in _openedReader)
            kv.Value.Reader.Dispose();

        foreach (KeyValuePair<long, SemaphoreSlim> kv in _epochLocks)
            kv.Value.Dispose();
    }
}
