// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Abstractions;
using System.Runtime.CompilerServices;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Era1.Exceptions;
using NonBlocking;
using Nethermind.Int256;

namespace Nethermind.Era1;

public class EraStore : IEraStore
{
    private readonly char[] _eraSeparator = ['-'];

    private readonly ISpecProvider _specProvider;
    private readonly IBlockValidator _blockValidator;
    private readonly ISet<ValueHash256>? _trustedAccumulators;

    private readonly Dictionary<long, string> _epochs;
    private readonly Dictionary<long, ValueHash256> _checksums;

    // Probably should be persisted in the directory so that on restart we would not verify the epoch again.
    // But that is more relevant when we read directly from the directory
    private readonly ConcurrentDictionary<long, bool> _verifiedEpochs = new();

    /// <summary>
    /// Simple mechanism to limit opened file. Each epoch is sharded to _maxOpenFile. Whenever a reader is to be used
    /// it is removed from _openedReader unless there are no opened reader yet. When the reader is returned, the
    /// reader try to put itself back in _openedReader. If failed it try to remove and dispose current reader,
    /// otherwise, it try to dispose itself.
    /// Note: EraReader itself is concurrent safe, so there is probably a better way to do this.
    /// </summary>
    private readonly int _maxOpenFile;
    private readonly ConcurrentDictionary<int, (long, EraReader)> _openedReader = new();

    private bool _disposed = false;
    private readonly ulong _maxEraFile;

    private int LastEpoch { get; set; }
    private int FirstEpoch { get; set; } = int.MaxValue;

    private ulong? _firstBlock = null;
    public ulong FirstBlock
    {
        get
        {
            if (_firstBlock == null)
            {
                using EraRenter _ = RentReader(FirstEpoch, out EraReader smallestEraReader);
                ulong first = smallestEraReader.FirstBlock;
                if (first / _maxEraFile != (ulong)FirstEpoch)
                    throw new EraVerificationException($"First block {first} does not belong to epoch {FirstEpoch}.");
                _firstBlock = first;
            }
            return _firstBlock.Value;
        }
    }

    private ulong? _lastBlock = null;
    private readonly int _verifyConcurrency;

    public ulong LastBlock
    {
        get
        {
            if (_lastBlock == null)
            {
                using EraRenter _ = RentReader(LastEpoch, out EraReader biggestEraReader);
                _lastBlock = biggestEraReader.LastBlock;
            }
            return _lastBlock.Value;
        }
    }

    public EraStore(
        ISpecProvider specProvider,
        IBlockValidator blockValidator,
        IFileSystem fileSystem,
        string networkName,
        ulong maxEraSize,
        ISet<ValueHash256>? trustedAccumulators,
        string directory,
        int verifyConcurrency = 0
    )
    {
        _specProvider = specProvider;
        _blockValidator = blockValidator;
        _trustedAccumulators = trustedAccumulators;
        _maxEraFile = maxEraSize;
        _maxOpenFile = Environment.ProcessorCount * 2;
        _verifyConcurrency = verifyConcurrency;
        if (_verifyConcurrency == 0) _verifyConcurrency = Environment.ProcessorCount;

        // Geth behaviour seems to be to always read the checksum and fail when its missing.
        string[] checksumLines = fileSystem.File.ReadAllLines(Path.Join(directory, EraExporter.ChecksumsFileName));

        bool hasEraFile = false;
        _epochs = [];
        Dictionary<int, List<string>> duplicates = [];
        foreach (string file in EraPathUtils.GetAllEraFiles(directory, networkName, fileSystem))
        {
            string[] parts = Path.GetFileName(file).Split(_eraSeparator);
            if (parts.Length != 3 || !int.TryParse(parts[1], out int epoch) || epoch < 0)
                throw new ArgumentException($"Malformed Era1 file '{file}'.", file);
            if (_epochs.TryGetValue(epoch, out string? other))
            {
                if (!duplicates.TryGetValue(epoch, out List<string>? files))
                    duplicates[epoch] = files = [other];
                files.Add(file);
            }
            _epochs[epoch] = file;
            hasEraFile = true;
            if (epoch > LastEpoch)
                LastEpoch = epoch;
            if (epoch < FirstEpoch)
                FirstEpoch = epoch;
        }

        if (!hasEraFile)
        {
            throw new EraException($"No relevant era files in directory {directory}");
        }

        Dictionary<long, string> checksumFiles = [];
        _checksums = EraPathUtils.ParseManifest(checksumLines, FirstEpoch, checksumFiles);

        // A failed re-export can leave a new file beside the one the manifests name until an export of that epoch
        // succeeds. Read the file the checksum entry of that epoch belongs to. An epoch without an entry cannot pass a
        // validated read anyway, so it takes its ordinal-first finished file, or its ordinal-first placeholder when it has
        // no finished one, and does not keep the other epochs from opening.
        foreach ((int epoch, List<string> files) in duplicates)
        {
            _epochs[epoch] = EraPathUtils.ResolveEpochFile(files, checksumFiles.GetValueOrDefault(epoch), _checksums, epoch)
                ?? (_checksums.ContainsKey(epoch)
                    ? throw new EraException(EraPathUtils.DuplicateEpochMessage(epoch, files))
                    : files.OrderBy(static f => EraPathUtils.IsPlaceholderName(f)).ThenBy(static f => f, StringComparer.Ordinal).First());
        }
    }

    private long GetEpochNumber(ulong blockNumber)
    {
        if (blockNumber < FirstBlock)
            throw new EraException($"Block number {blockNumber} is below era store's first block {FirstBlock}.");
        long epochOffset = (long)((blockNumber - FirstBlock) / _maxEraFile);
        return FirstEpoch + epochOffset;
    }

    private bool HasEpoch(long epoch) => _epochs.ContainsKey(epoch);

    private bool IsInEpoch(ulong blockNumber, long epoch) => blockNumber >= FirstBlock && GetEpochNumber(blockNumber) == epoch;

    private EraReader GetReader(long epoch)
    {
        GuardMissingEpoch(epoch);
        EraReader reader = new(new E2StoreReader(_epochs[epoch]));
        try
        {
            ulong firstBlock = reader.FirstBlock;
            if (epoch == FirstEpoch) return reader;

            ulong expectedFirstBlock = FirstBlock + (ulong)(epoch - FirstEpoch) * _maxEraFile;
            if (firstBlock != expectedFirstBlock)
                throw new EraVerificationException($"Era file of epoch {epoch} starts at block {firstBlock}, expected {expectedFirstBlock}.");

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
        if (!(_verifiedEpochs.TryGetValue(epoch, out bool verified) && verified))
        {
            Task checksumTask = Task.Run(() =>
            {
                ValueHash256 checksum = reader.CalculateChecksum();
                if (!_checksums.TryGetValue(epoch, out ValueHash256 expectedChecksum))
                    throw new EraVerificationException($"No checksum entry found for epoch {epoch}.");
                if (checksum != expectedChecksum)
                {
                    throw new EraVerificationException(
                        $"Checksum verification failed. Checksum: {checksum}, Expected: {expectedChecksum}");
                }
            }, cancellation);

            Task accumulatorTask = Task.Run(async () =>
            {
                if (!IsInEpoch(reader.FirstBlock, epoch) || !IsInEpoch(reader.LastBlock, epoch))
                    throw new EraVerificationException($"Blocks {reader.FirstBlock} to {reader.LastBlock} are not in epoch {epoch}.");
                ValueHash256 eraAccumulator = await reader.VerifyContent(_specProvider, _blockValidator, _verifyConcurrency, validateTransactions: _trustedAccumulators is null, cancellation);
                if (_trustedAccumulators != null && !_trustedAccumulators.Contains(eraAccumulator))
                {
                    throw new EraVerificationException($"Unable to verify epoch {epoch}. Accumulator {eraAccumulator} not trusted");
                }
            }, cancellation);

            await Task.WhenAll(checksumTask, accumulatorTask);

            _verifiedEpochs.TryAdd(epoch, true);
        }
    }

    public ulong NextEraStart(ulong blockNumber)
    {
        long epoch = GetEpochNumber(blockNumber);
        using EraRenter _ = RentReader(epoch, out EraReader reader);
        return reader.LastBlock + 1;
    }

    public async Task<(Block?, TxReceipt[]?)> FindBlockAndReceipts(ulong number, bool ensureValidated = true, CancellationToken cancellation = default)
    {
        long partOfEpoch = GetEpochNumber(number);
        if (!_epochs.ContainsKey(partOfEpoch))
            return (null, null);

        using EraRenter _ = RentReader(partOfEpoch, out EraReader reader);
        if (ensureValidated) await EnsureEpochVerified(partOfEpoch, reader, cancellation);
        (Block b, TxReceipt[] r) = await reader.GetBlockByNumber(number, cancellation);
        return (b, r);
    }

    /// <inheritdoc/>
    public async Task<(Block?, ArrayPoolList<byte>?, TxReceipt[]?, UInt256?)> FindEncodedBlockAndReceipts(ulong number, bool ensureValidated = true, CancellationToken cancellation = default)
    {
        long partOfEpoch = GetEpochNumber(number);
        if (!_epochs.ContainsKey(partOfEpoch))
            return (null, null, null, null);

        using EraRenter _ = RentReader(partOfEpoch, out EraReader reader);
        if (ensureValidated) await EnsureEpochVerified(partOfEpoch, reader, cancellation);
        return await reader.GetEncodedBlockByNumber(number, cancellation);
    }

    private EraRenter RentReader(long epoch, out EraReader reader)
    {
        GuardMissingEpoch(epoch);

        int shardIdx = (int)(epoch % _maxOpenFile);
        if (_openedReader.TryRemove(shardIdx, out (long, EraReader) openedReader))
        {
            if (openedReader.Item1 == epoch)
            {
                reader = openedReader.Item2;
                return new EraRenter(this, reader, epoch);
            }

            if (!_openedReader.TryAdd(shardIdx, openedReader))
            {
                openedReader.Item2.Dispose();
            }
        }

        reader = GetReader(epoch);
        return new EraRenter(this, reader, epoch);
    }

    private void ReturnReader(long epoch, EraReader reader)
    {
        int shardIdx = (int)(epoch % _maxOpenFile);

        if (_openedReader.TryAdd(shardIdx, (epoch, reader))) return;

        // Something opened another reader of the same shard.

        // We try to remove and dispose the current one first.
        if (_openedReader.TryRemove(shardIdx, out (long, EraReader) existingReader))
        {
            existingReader.Item2.Dispose();
        }

        if (_openedReader.TryAdd(shardIdx, (epoch, reader))) return;

        // Still failed, so we just dispose ourself
        reader.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void GuardMissingEpoch(long epoch)
    {
        if (!HasEpoch(epoch))
            throw new ArgumentOutOfRangeException(nameof(epoch), epoch, "Epoch not available.");
    }

    private readonly struct EraRenter(EraStore store, EraReader reader, long epoch) : IDisposable
    {
        public void Dispose() => store.ReturnReader(epoch, reader);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (KeyValuePair<int, (long, EraReader)> kv in _openedReader)
        {
            kv.Value.Item2.Dispose();
        }
    }
}
