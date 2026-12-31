// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Abstractions;
using System.Buffers;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.EraE.Archive;
using Nethermind.EraE.Config;
using Nethermind.EraE.E2Store;
using EraException = Nethermind.Era1.Exceptions.EraException;
using Nethermind.EraE.Proofs;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;

namespace Nethermind.EraE.Export;

public sealed class EraExporter(
    IFileSystem fileSystem,
    IBlockTree blockTree,
    IBlockStore blockStore,
    IReceiptStorage receiptStorage,
    ISpecProvider specProvider,
    IEraEConfig eraConfig,
    ILogManager logManager,
    IPoSSwitcher poSSwitcher,
    IBeaconRootsProvider? beaconRootsProvider = null)
    : IEraExporter
{
    private readonly string _networkName = string.IsNullOrWhiteSpace(eraConfig.NetworkName)
        ? throw new ArgumentException("NetworkName cannot be null or whitespace.", nameof(eraConfig))
        : eraConfig.NetworkName.Trim().ToLower();

    private readonly ILogger _logger = logManager.GetClassLogger<EraExporter>();
    private readonly ReceiptMessageDecoder _receiptDecoder = new();
    private readonly ulong _eraSize = eraConfig.MaxEraSize is > 0UL and <= EraWriter.MaxEraSize
        ? eraConfig.MaxEraSize
        : throw new ArgumentException($"MaxEraSize must be between 1 and {EraWriter.MaxEraSize} (SLOTS_PER_HISTORICAL_ROOT). Got {eraConfig.MaxEraSize}.");

    public const string AccumulatorFileName = "accumulators.txt";
    public const string ChecksumsSHA256FileName = "checksums_sha256.txt";
    public const string ChecksumsFileName = "checksums.txt";

    private const int RetryDelayMs = 100;

    public Task Export(string destinationPath, ulong from, ulong to, CancellationToken cancellation = default)
    {
        if (fileSystem.File.Exists(destinationPath))
            throw new ArgumentException("Destination already exists as a file.", nameof(destinationPath));
        if (to == 0) to = blockTree.Head?.Number ?? 0UL;
        if (to > (blockTree.Head?.Number ?? 0UL))
            throw new ArgumentException($"Cannot export beyond head block {blockTree.Head?.Number ?? 0UL}.");
        if (from > to)
            throw new ArgumentException($"Start block ({from}) must not be after end block ({to}).");

        _ = blockTree.FindBlock(to, BlockTreeLookupOptions.DoNotCreateLevelIfMissing)
            ?? throw new InvalidOperationException($"Block {to} is not available. EraE export requires all block bodies to be present. Ensure the node is fully synced before exporting.");

        return DoExport(destinationPath, from, to, cancellation);
    }

    private async Task DoExport(string destinationPath, ulong from, ulong to, CancellationToken cancellation)
    {
        int concurrency = CalculateConcurrency(eraConfig.Concurrency);
        if (_logger.IsInfo) _logger.Info($"Exporting EraE blocks {from}–{to} to {destinationPath} (concurrency={concurrency})");

        if (!fileSystem.Directory.Exists(destinationPath))
            fileSystem.Directory.CreateDirectory(destinationPath);

        using ProgressReporter progress = new("EraE export", logManager, to - from + 1);
        ulong totalProcessed = 0;

        ulong startEpoch = from / _eraSize;
        ulong endEpoch = to / _eraSize;
        ulong epochCount = endEpoch - startEpoch + 1;

        using ArrayPoolList<ulong> epochIdxs = new((int)epochCount);
        for (ulong i = 0; i < epochCount; i++) epochIdxs.Add(i);

        using ArrayPoolList<ValueHash256> accumulators = new((int)epochCount, (int)epochCount);
        using ArrayPoolList<ValueHash256> checksums = new((int)epochCount, (int)epochCount);
        using ArrayPoolList<string> fileNames = new((int)epochCount, (int)epochCount);

        // Load existing hash manifests so TrySkipExistingEpoch can look up checksums and
        // accumulator roots by filename — O(1) per epoch — instead of hashing each reused era file.
        Dictionary<string, ValueHash256> cachedChecksums = LoadHashFile(Path.Combine(destinationPath, ChecksumsSHA256FileName));
        Dictionary<string, ValueHash256> cachedAccumulators = LoadHashFile(Path.Combine(destinationPath, AccumulatorFileName));
        Dictionary<ulong, List<EpochFile>> earlierEpochFiles = FindEpochFiles(destinationPath, startEpoch, endEpoch);

        // Check every epoch before writing any, so a rejected epoch leaves the directory as it was.
        EpochFile[][] earlierFiles = new EpochFile[epochCount][];
        for (ulong i = 0; i < epochCount; i++)
        {
            ulong epoch = startEpoch + i;
            (ulong writeFrom, ulong writeTo) = GetWriteRange(epoch, from, to);
            earlierFiles[i] = ReadEpochFiles(earlierEpochFiles.GetValueOrDefault(epoch));
            if (FindReusableFile(earlierFiles[i], writeFrom, writeTo) is null)
                EnsureNoBlocksLost(earlierFiles[i], epoch, writeFrom, writeTo);

            // This export overwrites or deletes the placeholder of an exported epoch, so no manifest entry of it is kept.
            foreach (EpochFile earlier in earlierFiles[i])
            {
                if (!earlier.IsPlaceholder) continue;

                string name = Path.GetFileName(earlier.Path);
                cachedChecksums.Remove(name);
                cachedAccumulators.Remove(name);
            }
        }

        // A rewritten epoch whose new file takes the name of an earlier file replaces it in place. Remove the manifest
        // entries of that name before writing any epoch: after a failure, a later export would reuse the new file with the
        // old file's hashes. A rewrite under another name keeps the earlier entries, which name the file a store reads.
        // A missing block plans nothing, as WriteEpoch fails on it.
        bool invalidated = false;
        for (ulong i = 0; i < epochCount; i++)
        {
            ulong epoch = startEpoch + i;
            (ulong writeFrom, ulong writeTo) = GetWriteRange(epoch, from, to);
            if (FindReusableFile(earlierFiles[i], writeFrom, writeTo) is not null
                || blockTree.FindBlock(writeTo, BlockTreeLookupOptions.DoNotCreateLevelIfMissing)?.Hash is not { } lastBlockHash)
                continue;

            string finalName = EraPathUtils.Filename(_networkName, epoch, lastBlockHash);
            invalidated |= cachedChecksums.Remove(finalName) | cachedAccumulators.Remove(finalName);
        }

        // Collected before any epoch is written, as it fails on an earlier file whose accumulator root cannot be read.
        SortedDictionary<long, ManifestEntry> manifest = CollectEarlierEntries(destinationPath, cachedChecksums, cachedAccumulators, cancellation);
        if (invalidated)
        {
            cancellation.ThrowIfCancellationRequested();
            await WriteManifests(destinationPath, manifest.Values, cancellation);
        }

        await Parallel.ForEachAsync(epochIdxs, new ParallelOptions
        {
            MaxDegreeOfParallelism = concurrency,
            CancellationToken = cancellation
        },
        (epochIdx, cancel) => new ValueTask(WriteEpoch(epochIdx, cancel)));

        // An earlier file may have been moved away while the epochs were written.
        foreach (long epoch in manifest.Where(e => !fileSystem.File.Exists(Path.Combine(destinationPath, e.Value.FileName))).Select(static e => e.Key).ToArray())
            manifest.Remove(epoch);

        // The epochs of this export replace the entries of an earlier one.
        for (int i = 0; i < fileNames.Count; i++)
            manifest[(long)startEpoch + i] = new ManifestEntry(fileNames[i], checksums[i], accumulators[i]);

        await WriteManifests(destinationPath, manifest.Values, cancellation);

        // Only now, with every epoch exported and the manifests naming the new files, delete the files they replace.
        for (int i = 0; i < fileNames.Count; i++)
            DeleteSupersededFiles(earlierFiles[i], Path.Combine(destinationPath, fileNames[i]));

        if (_logger.IsInfo) _logger.Info($"Finished EraE export from {from} to {to}");

        async Task WriteEpoch(ulong epochIdx, CancellationToken cancel)
        {
            int idx = (int)epochIdx;
            ulong epoch = startEpoch + epochIdx;
            (ulong writeFrom, ulong writeTo) = GetWriteRange(epoch, from, to);

            if (TrySkipExistingEpoch(earlierFiles[idx], epoch, idx, writeFrom, writeTo, accumulators, checksums, fileNames, cachedChecksums, cachedAccumulators, ref totalProcessed))
                return;

            string placeholderPath = Path.Combine(destinationPath, EraPathUtils.Filename(_networkName, epoch, Keccak.Zero));

            ValueHash256 accumulator;
            ValueHash256 sha256;
            Hash256 lastBlockHash = Keccak.Zero;

            using (EraWriter eraWriter = new(fileSystem.File.Create(placeholderPath), specProvider, beaconRootsProvider))
            {
                for (ulong blockNumber = writeFrom; blockNumber <= writeTo; blockNumber++)
                {
                    // The body is copied as stored, with its transactions kept encoded, so they are not decoded.
                    BlockHeader header = blockTree.FindHeader(blockNumber, BlockTreeLookupOptions.DoNotCreateLevelIfMissing)
                        ?? throw new EraException($"Could not find block {blockNumber}. The node may not have finished syncing block bodies for this range.");
                    OwnedBlockBodies bodies;
                    using (IMemoryOwner<byte> storedBlock = blockStore.GetOwnedRlp(blockNumber, header.Hash!) ?? throw new EraException($"Could not find block {blockNumber}. The node may not have finished syncing block bodies for this range."))
                    {
                        bodies = OwnedBlockBodies.FromEncodedBlocks([storedBlock.Memory]);
                    }
                    using OwnedBlockBodies ownedBodies = bodies;
                    Block block = new(header, bodies.DecodeWithEncodedTransactions(0)!);
                    try
                    {
                        block.Header.IsPostMerge = poSSwitcher.IsPostMerge(block.Header);

                        TxReceipt[]? receipts = receiptStorage.Get(block, true, false);
                        if (receipts is null || (block.Header.ReceiptsRoot != Keccak.EmptyTreeHash && receipts.Length == 0))
                            throw new EraException($"Could not find receipts for block {block.ToString(Block.Format.FullHashAndNumber)}.");

                        if (block.Header.ReceiptsRoot != Keccak.EmptyTreeHash)
                        {
                            Hash256 computedRoot = ReceiptTrie.CalculateRoot(specProvider.GetSpec(block.Header), receipts, _receiptDecoder);
                            if (computedRoot != block.Header.ReceiptsRoot)
                            {
                                throw new EraException(
                                    $"Receipt root mismatch at block {block.ToString(Block.Format.FullHashAndNumber)}: " +
                                    "the database contains stale or corrupt receipt data. " +
                                    "Re-import from the original ERA source before re-exporting.");
                            }
                        }

                        await eraWriter.Add(block, blockTree.GetTotalDifficulty(block.Header), bodies.GetEncoded(0), receipts, cancel);
                    }
                    finally
                    {
                        BlockBodyDecoder.ReturnTransactions(block.Body);
                    }
                    lastBlockHash = block.Hash!;
                    progress.Update(Interlocked.Increment(ref totalProcessed));
                }

                (accumulator, sha256) = await eraWriter.Finalize(cancel);
            }

            // Safe concurrent indexed writes: each epoch has a unique idx slot;
            // reads from these arrays happen only after Parallel.ForEachAsync completes.
            accumulators[idx] = accumulator;
            checksums[idx] = sha256;
            // Filename uses the last block hash as the epoch identifier — same convention as go-ethereum execdb.
            string finalName = EraPathUtils.Filename(_networkName, epoch, lastBlockHash);
            fileNames[idx] = finalName;

            string finalPath = Path.Combine(destinationPath, finalName);
            try
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        fileSystem.File.Move(placeholderPath, finalPath, true);
                        break;
                    }
                    catch (IOException) when (attempt < 3)
                    {
                        await Task.Delay(RetryDelayMs * (attempt + 1), cancel);
                    }
                }
            }
            catch
            {
                fileSystem.File.Delete(placeholderPath);
                throw;
            }
        }
    }

    // Each epoch covers [epoch * eraSize, epoch * eraSize + eraSize - 1].
    // Clamp to [from, to] to handle partial first and last epochs.
    private (ulong WriteFrom, ulong WriteTo) GetWriteRange(ulong epoch, ulong from, ulong to)
    {
        ulong epochBlockStart = epoch * _eraSize;
        return (Math.Max(epochBlockStart, from), Math.Min(epochBlockStart + _eraSize - 1, to));
    }

    // Follows the same convention as FullPruningMaxDegreeOfParallelism / VisitingOptions.AdjustMaxDegreeOfParallelism:
    //   0  → ProcessorCount / 4 (default: background-friendly, leaves 75% of CPU for the live node)
    //  -1  → ProcessorCount     (aggressive: fastest export, use when the node has no other responsibilities)
    //  >0  → exact value
    private static int CalculateConcurrency(int configured) => configured switch
    {
        0 => Math.Max(Environment.ProcessorCount / 4, 1),
        < 0 => Environment.ProcessorCount,
        _ => configured
    };

    private bool TrySkipExistingEpoch(
        EpochFile[] earlierFiles,
        ulong epoch,
        int idx,
        ulong writeFrom,
        ulong writeTo,
        ArrayPoolList<ValueHash256> accumulators,
        ArrayPoolList<ValueHash256> checksums,
        ArrayPoolList<string> fileNames,
        Dictionary<string, ValueHash256> cachedChecksums,
        Dictionary<string, ValueHash256> cachedAccumulators,
        ref ulong totalProcessed)
    {
        EpochFile? reusable = FindReusableFile(earlierFiles, writeFrom, writeTo);
        if (reusable is null)
            return false;

        string existingFile = reusable.Value.Path;
        string fileName = Path.GetFileName(existingFile);
        fileNames[idx] = fileName;

        if (cachedChecksums.TryGetValue(fileName, out ValueHash256 cachedChecksum))
        {
            // Fast path: the checksum comes from the manifest — no need to hash the era file.
            checksums[idx] = cachedChecksum;
            accumulators[idx] = GetAccumulatorRoot(cachedAccumulators, existingFile);
        }
        else
        {
            // Slow path: manifest missing or stale — read the era file directly.
            using EraReader reader = new(existingFile);
            accumulators[idx] = ReadAccumulatorRoot(reader);
            checksums[idx] = reader.CalculateChecksum();
        }

        Interlocked.Add(ref totalProcessed, writeTo - writeFrom + 1);
        if (_logger.IsDebug) _logger.Debug($"Skipping already exported epoch {epoch}.");
        return true;
    }

    /// <summary>
    /// Finds a finished file that holds the requested blocks and the blocks of every other file of the epoch, so removing
    /// the others loses nothing. Prefers a file without the <c>noreceipts</c> profile, which Nethermind cannot read
    /// receipts from, then one without the <c>noproofs</c> profile, then the canonical extension, then the first name.
    /// </summary>
    private static EpochFile? FindReusableFile(EpochFile[] earlierFiles, ulong writeFrom, ulong writeTo)
    {
        EpochFile? reusable = null;
        foreach (EpochFile candidate in earlierFiles)
        {
            if (candidate.IsPlaceholder || candidate.First > writeFrom || candidate.Last < writeTo) continue;
            if (!earlierFiles.All(other => other.IsPlaceholder || (candidate.First <= other.First && other.Last <= candidate.Last))) continue;
            if (reusable is null || IsPreferred(candidate.Path, reusable.Value.Path))
                reusable = candidate;
        }

        return reusable;

        static bool IsPreferred(string candidate, string current) => Rank(candidate) < Rank(current);

        // Lower is better; equal ranks keep the first name.
        static int Rank(string path) =>
            (EraPathUtils.HasProfile(path, EraPathUtils.NoReceiptsProfile) ? 4 : 0)
            + (EraPathUtils.HasProfile(path, EraPathUtils.NoProofsProfile) ? 2 : 0)
            + (EraPathUtils.IsCanonicalEraFile(path) ? 0 : 1);
    }

    /// <summary>
    /// A new file replaces the earlier ones, so it must hold every block they hold.
    /// </summary>
    private static void EnsureNoBlocksLost(EpochFile[] earlierFiles, ulong epoch, ulong writeFrom, ulong writeTo)
    {
        if (earlierFiles.Any(f => !f.IsPlaceholder && (f.First < writeFrom || f.Last > writeTo)))
            throw new EraException(
                $"Cannot export blocks {writeFrom}-{writeTo} of epoch {epoch}: replacing " +
                string.Join(", ", earlierFiles.Where(static f => !f.IsPlaceholder).Select(static f => $"{Path.GetFileName(f.Path)} (blocks {f.First}-{f.Last})")) +
                " would lose blocks. " +
                "Export a range that contains them, or export into another directory.");
    }

    /// <summary>
    /// Lists the era files of this network for the epochs of an export, sorted by name, before anything is written.
    /// </summary>
    private Dictionary<ulong, List<EpochFile>> FindEpochFiles(string destinationPath, ulong startEpoch, ulong endEpoch)
    {
        Dictionary<ulong, List<EpochFile>> result = [];
        foreach (string file in fileSystem.Directory.EnumerateFiles(destinationPath).Order(StringComparer.Ordinal))
        {
            if (!EraPathUtils.TryParseEpochFile(file, _networkName, out ulong epoch, out bool isPlaceholder) || epoch < startEpoch || epoch > endEpoch)
                continue;

            if (!result.TryGetValue(epoch, out List<EpochFile>? files))
                result[epoch] = files = [];
            files.Add(new EpochFile(file, isPlaceholder, 0, 0));
        }

        return result;
    }

    /// <summary>
    /// Reads the block range of each finished file. A placeholder left by an interrupted export is never reused, so it
    /// is not read. A finished file that cannot be read fails the export and is kept.
    /// </summary>
    private static EpochFile[] ReadEpochFiles(List<EpochFile>? files)
    {
        if (files is null) return [];

        EpochFile[] result = [.. files];
        for (int i = 0; i < result.Length; i++)
        {
            if (result[i].IsPlaceholder) continue;

            try
            {
                using E2StoreReader reader = new(result[i].Path);
                result[i] = result[i] with { First = reader.First, Last = reader.LastBlock };
            }
            catch (Exception e) when (e is EraException or ArgumentException)
            {
                throw new EraException($"Cannot read the block range of {Path.GetFileName(result[i].Path)}: {e.Message} Remove or repair it before exporting this epoch.", e);
            }
        }

        return result;
    }

    /// <summary>
    /// Deletes the earlier files of an epoch except the one that now holds it. A finished file of another profile may
    /// hold entries the survivor lacks, such as proofs, so it is kept. A name that differs from the survivor's only in
    /// case is a separate file only when the directory lists both names, as on a case-sensitive file system; elsewhere
    /// it is the survivor itself.
    /// </summary>
    private void DeleteSupersededFiles(EpochFile[] earlierFiles, string survivor)
    {
        string survivorName = Path.GetFileName(survivor);
        string survivorProfile = EraPathUtils.GetProfile(survivor);
        HashSet<string>? listed = null;
        foreach (EpochFile earlier in earlierFiles)
        {
            string name = Path.GetFileName(earlier.Path);
            if (name == survivorName) continue;
            if (!earlier.IsPlaceholder && !string.Equals(EraPathUtils.GetProfile(earlier.Path), survivorProfile, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(name, survivorName, StringComparison.OrdinalIgnoreCase))
            {
                listed ??= fileSystem.Directory.EnumerateFiles(Path.GetDirectoryName(survivor)!).Select(static f => Path.GetFileName(f)).ToHashSet(StringComparer.Ordinal);
                if (!listed.Contains(name) || !listed.Contains(survivorName)) continue;
            }

            fileSystem.File.Delete(earlier.Path);
        }
    }

    /// <summary>
    /// Parses a hash manifest file (checksums or accumulators) into a filename → hash lookup.
    /// Returns an empty dictionary if the file does not exist or cannot be read.
    /// </summary>
    private Dictionary<string, ValueHash256> LoadHashFile(string path)
    {
        Dictionary<string, ValueHash256> result = [];
        if (!fileSystem.File.Exists(path))
            return result;

        foreach (string line in fileSystem.File.ReadAllLines(path))
        {
            // Format: "{hash}  {filename}"  (two spaces, same as sha256sum output)
            int sep = line.IndexOf("  ", StringComparison.Ordinal);
            if (sep < 0) continue;

            string hashHex = line[..sep].Trim();
            string fileName = line[(sep + 2)..].Trim();
            if (hashHex.Length != 64) continue;
            result[fileName] = new ValueHash256(hashHex);
        }

        return result;
    }

    /// <summary>
    /// Keeps the entries of an earlier export whose era files are still in the directory, so the manifests cover the
    /// whole directory. A root read from a file is added to <paramref name="cachedAccumulators"/>, so reusing that file
    /// does not open it again after epochs have been written. Only EraE files of this network are read: the row of any
    /// other file is carried over with the root the manifest lists, or zero.
    /// </summary>
    private SortedDictionary<long, ManifestEntry> CollectEarlierEntries(
        string destinationPath,
        Dictionary<string, ValueHash256> cachedChecksums,
        Dictionary<string, ValueHash256> cachedAccumulators,
        CancellationToken cancellation)
    {
        SortedDictionary<long, ManifestEntry> manifest = [];
        foreach ((string fileName, ValueHash256 checksum) in cachedChecksums)
        {
            cancellation.ThrowIfCancellationRequested();
            string path = Path.Combine(destinationPath, fileName);
            if (!EraPathUtils.TryGetEpoch(fileName, out long epoch) || !fileSystem.File.Exists(path))
                continue;

            if (!cachedAccumulators.TryGetValue(fileName, out ValueHash256 accumulator)
                && EraPathUtils.TryParseEpochFile(fileName, _networkName, out _, out _))
            {
                accumulator = GetAccumulatorRoot(cachedAccumulators, path);
                cachedAccumulators[fileName] = accumulator;
            }
            manifest[epoch] = new ManifestEntry(fileName, checksum, accumulator);
        }

        return manifest;
    }

    /// <summary>
    /// The accumulator root the manifest lists for an era file, or the one stored in the file when the manifest has no
    /// entry for it. A missing entry is not a zero root: that is how the manifest records a post-merge epoch.
    /// </summary>
    private static ValueHash256 GetAccumulatorRoot(Dictionary<string, ValueHash256> cachedAccumulators, string eraFile)
    {
        string fileName = Path.GetFileName(eraFile);
        if (cachedAccumulators.TryGetValue(fileName, out ValueHash256 cached))
            return cached;

        try
        {
            using EraReader reader = new(eraFile);
            return ReadAccumulatorRoot(reader);
        }
        catch (Exception e) when (e is EraException or ArgumentException)
        {
            throw new EraException($"Cannot read the accumulator root of {fileName}, which {AccumulatorFileName} does not list: {e.Message} Remove or repair the file before exporting.", e);
        }
    }

    /// <summary>
    /// The accumulator root an era file stores, or zero when it stores none, as in a post-merge epoch.
    /// </summary>
    private static ValueHash256 ReadAccumulatorRoot(EraReader reader) =>
        reader.HasAccumulatorRoot ? reader.ReadAccumulatorRoot() : default;

    private async Task WriteManifests(string destinationPath, IReadOnlyCollection<ManifestEntry> entries, CancellationToken cancellation)
    {
        string accumulatorPath = Path.Combine(destinationPath, AccumulatorFileName);
        string checksumSha256FilePath = Path.Combine(destinationPath, ChecksumsSHA256FileName);
        string checksumFilePath = Path.Combine(destinationPath, ChecksumsFileName);

        // Finish all writes before replacing any manifest: a retry reads the earlier entries from them.
        string suffix = $".{Guid.NewGuid():N}.tmp";
        string pendingAccumulatorPath = accumulatorPath + suffix;
        string pendingSha256Path = checksumSha256FilePath + suffix;
        string pendingChecksumPath = checksumFilePath + suffix;
        try
        {
            await WriteLines(pendingAccumulatorPath, entries, static e => $"{e.Accumulator.ToString(false)}  {e.FileName}", cancellation);
            await WriteLines(pendingSha256Path, entries, static e => $"{e.Checksum.ToString(false)}  {e.FileName}", cancellation);
            await WriteLines(pendingChecksumPath, entries, static e => $"0x{e.Checksum.ToString(false)}", cancellation);
            fileSystem.File.Move(pendingAccumulatorPath, accumulatorPath, overwrite: true);
            fileSystem.File.Move(pendingSha256Path, checksumSha256FilePath, overwrite: true);
            fileSystem.File.Move(pendingChecksumPath, checksumFilePath, overwrite: true);
        }
        catch
        {
            fileSystem.File.Delete(pendingAccumulatorPath);
            fileSystem.File.Delete(pendingSha256Path);
            fileSystem.File.Delete(pendingChecksumPath);
            throw;
        }
    }

    private async Task WriteLines(string path, IEnumerable<ManifestEntry> entries, Func<ManifestEntry, string> format, CancellationToken cancellation)
    {
        await using FileSystemStream stream = fileSystem.FileStream.New(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await using StreamWriter writer = new(stream);

        foreach (ManifestEntry entry in entries)
        {
            cancellation.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(format(entry));
        }
    }

    private readonly record struct ManifestEntry(string FileName, ValueHash256 Checksum, ValueHash256 Accumulator);

    private readonly record struct EpochFile(string Path, bool IsPlaceholder, ulong First, ulong Last);
}
