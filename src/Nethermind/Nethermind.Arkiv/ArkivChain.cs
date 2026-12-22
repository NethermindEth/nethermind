// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Nethermind.Api;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Arkiv;

/// <summary>
/// The node's one handle on Arkiv's state: the native GolemDB store, executed and committed block by block.
/// </summary>
/// <remarks>
/// GolemDB has no rewind and reads at its head only. A block is held, uncommitted, until a block builds on it, so a
/// competing tip executes over the same parent (<see cref="IArkivConfig.HoldHeadBlock"/>); a reorg below the store's head
/// restores a store copy (<see cref="IArkivConfig.CheckpointInterval"/>) and replays from it. Each block's result, its
/// local account trie's root and its entities are kept beside the store, in the <c>arkiv</c> database.
/// </remarks>
public sealed partial class ArkivChain : IDisposable
{
    private const string CallHeadOnly = "Arkiv serves state at the chain head only";
    private const byte ResultPrefix = 0x01;
    private const byte RootPrefix = 0x02;
    private const byte EntityIndexPrefix = 0x03;
    private const byte EntityPrefix = 0x04;
    private const string RestoreBackupSuffix = ".restore-backup";
    private const string RestoreStagingSuffix = ".restore-staging";
    private const byte RestoreJournalPending = 1;
    private const byte RestoreJournalPublished = 2;
    private static readonly byte[] HeadKey = [0x05, (byte)'H'];
    private static readonly byte[] PendingKey = [0x05, (byte)'P'];
    private static readonly byte[] RestoreKey = [0x05, (byte)'R'];
    private static readonly byte[] UnknownEntityHistoryKey = [0x05, (byte)'U'];
    // The block a peer's store copy was installed at, with the local trie root prepared for it: number, hash, root.
    private static readonly byte[] InstallKey = [0x05, (byte)'S'];
    // The block the last peer's store copy was installed at: number, hash (InstalledPeerStore).
    private static readonly byte[] InstalledStoreKey = [0x05, (byte)'C'];
    private static readonly byte[] Tombstone = [0x00];

    private readonly IArkivConfig _config;
    private readonly IDb _db;
    private readonly Lazy<IBlockTree> _blockTree;
    private readonly IEthereumEcdsa _ecdsa;
    private readonly ILogger _logger;
    private readonly string _storeDirectory;
    private readonly string _genesisJson;
    private readonly Func<string, long?> _availableSpace;
    private readonly ClockCache<ValueHash256, Hash256> _roots = new(1 << 16);
    private readonly object _lock = new();
    // The blocks the native store holds over its head. The holds live in its memory, so they go with the handle. Under the
    // execution lock.
    private readonly Dictionary<ValueHash256, HeldBlock> _held = [];
    // Block-to-trie-root mappings of blocks not accepted yet. Under _stagedLock, as is every write of a mapping and every
    // fill of _roots; no holder of it takes the execution lock.
    private readonly Dictionary<ValueHash256, Hash256> _stagedRoots = [];
    private readonly object _stagedLock = new();
    // The native build sessions open over the store's current head. Under the execution lock.
    private readonly HashSet<ArkivBuildSession> _builds = [];
    private ulong _handle;
    // Held for reading by each native read outside the execution lock, and for writing to close the store. Entered only
    // under the execution lock, so a read never waits to enter; a read inside never takes that lock, so a close never
    // waits forever.
    private readonly ReaderWriterLockSlim _storeGate = new();
    // The store's head commit and the block it holds, for the reads (StoreHead); null once it may have moved. Under the
    // execution lock.
    private (ulong Commit, Hash256 Block)? _storeHead;
    // The installed peer store the open store was checked to be (InstalledPeerStore); withdrawn before a block is adopted on it.
    private volatile InstalledStoreState? _installedStore;
    // Why the store is closed: a swap failed, and so did its recovery. Operations that need the store try to reopen it
    // (ReopenAfterFailedRollback). Under the execution lock.
    private Exception? _failedRollback;
    // The last failed try to reopen it by a read or the serving worker, and when it ended (RollbackRetryClock). Under the
    // execution lock.
    private (Exception Error, long At)? _failedRetry;
    private bool _publishedRestorePending;

    private sealed record EntityHistoryRepair(
        ulong PreserveThrough,
        List<(ulong Number, ArkivEntitySnapshot[] Entities)> Suffix,
        ulong? UnknownFrom);

    private sealed record InstalledStoreState(ulong Number, Hash256 Hash, Hash256 TrieRoot, ulong Handle);

    private sealed class CheckpointCandidateException(string path, Exception innerException)
        : Exception($"Arkiv: checkpoint store at {path} could not be prepared or validated", innerException);

    /// <summary>A block the native store holds over its head, with the result its execution reported.</summary>
    private sealed record HeldBlock(ulong Number, byte[] Encoded, ArkivBlockResult Result)
    {
        /// <summary>
        /// Whether the block passed its import (<see cref="ArkivImport.Accept"/>) or is replayed from the chain: only then may
        /// an adoption commit it.
        /// </summary>
        public bool Accepted { get; set; }
    }

    public ArkivChain(IArkivConfig config, IInitConfig initConfig, IDb arkivDb, Lazy<IBlockTree> blockTree, IEthereumEcdsa ecdsa, ILogManager logManager)
        : this(config, initConfig, arkivDb, blockTree, ecdsa, logManager, AvailableFreeSpace)
    {
    }

    /// <param name="availableSpace">The free bytes on the drive holding a directory, or null when unknown.</param>
    internal ArkivChain(IArkivConfig config, IInitConfig initConfig, IDb arkivDb, Lazy<IBlockTree> blockTree, IEthereumEcdsa ecdsa, ILogManager logManager, Func<string, long?> availableSpace)
    {
        _availableSpace = availableSpace;
        _config = config;
        _db = arkivDb;
        _blockTree = blockTree;
        _ecdsa = ecdsa;
        _logger = logManager.GetClassLogger<ArkivChain>();
        // The network's published genesis file is the chain spec too, so it is the default.
        string genesisFile = config.GenesisFile ?? initConfig.ChainSpecPath;
        _genesisJson = File.ReadAllText(ResolveGenesisFile(genesisFile));
        // One level down, so a swap renames nothing but the node's own folders: the configured one can be a mount point or a link.
        _storeDirectory = Path.Combine(Path.GetFullPath(config.StoreDirectory ?? DefaultStoreDirectory(initConfig.BaseDbPath)), "store");
        ArkivNative.Configure(config.NativeLibrary);
        RecoverAndOpen();
        SweepCopies();
    }

    /// <summary>
    /// How long after a failed try to reopen a closed store (<see cref="ReopenAfterFailedRollback"/>) reads and the serving
    /// worker get that failure again instead of another try.
    /// </summary>
    /// <remarks>
    /// What fails a reopen (a full disk, permissions, a damaged store) needs an operator, and each try holds the execution
    /// lock. Imports, builds and state sync try each time.
    /// </remarks>
    internal static readonly TimeSpan RollbackRetryInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The clock <see cref="RollbackRetryInterval"/> is measured on, as elapsed time: a step of the wall clock does not
    /// change the pause.
    /// </summary>
    internal TimeProvider RollbackRetryClock { get; init; } = TimeProvider.System;

    /// <summary>
    /// A relative path is taken from the working directory when it exists there, otherwise from Nethermind's own
    /// directory, as <c>Init.ChainSpecPath</c> is: <c>chainspec/rabdi.json</c> ships beside the Runner.
    /// </summary>
    private static string ResolveGenesisFile(string path) =>
        Path.IsPathRooted(path) || File.Exists(path) ? path : Path.Combine(AppContext.BaseDirectory, path);

    /// <summary>GolemDB's root over the genesis accounts: block 0's state root.</summary>
    public Hash256 GenesisRoot { get; private set; } = Keccak.Zero;

    /// <summary>Block 0's hash, with <see cref="GenesisRoot"/> in its header.</summary>
    public Hash256 GenesisHash { get; private set; } = Keccak.Zero;

    /// <summary>The head recorded in the arkiv database.</summary>
    /// <remarks>After a restart over blocks that changed nothing, the store's own head commit can hold an earlier block.</remarks>
    public (ulong Number, Hash256 Hash) Head
    {
        get
        {
            byte[]? head = _db.Get(HeadKey);
            return head is null ? (0, GenesisHash) : (BinaryPrimitives.ReadUInt64BigEndian(head), new Hash256(head.AsSpan(8)));
        }
    }

    internal ulong Handle => _handle;

    /// <summary>The default for <see cref="IArkivConfig.StoreDirectory"/>: <c>arkiv_golemdb</c> beside the plugin's <c>arkiv</c> database.</summary>
    /// <remarks>
    /// A relative database path resolves as Nethermind's databases resolve it: against Nethermind's directory unless it
    /// starts with <c>./</c> or <c>../</c>.
    /// </remarks>
    public static string DefaultStoreDirectory(string baseDbPath) =>
        Path.Combine(Path.GetFullPath(string.Empty.GetApplicationResourcePath(baseDbPath)), "arkiv_golemdb");

    /// <summary>Whether <paramref name="directory"/> holds a GolemDB store: its data file, not just any entry.</summary>
    private static bool HoldsStore(string directory) => File.Exists(Path.Combine(directory, StoreDataFile));

    /// <summary>The GolemDB store's data file (MDBX), at the top of the store directory.</summary>
    private const string StoreDataFile = "mdbx.dat";

    /// <summary>Opens the store, at a start and again after a failed swap, once a restore a stop interrupted is recovered.</summary>
    /// <remarks>
    /// A pending restore is undone before the store is checked and opened. A published one keeps its journal and backup until
    /// the store opens at the recorded head (<see cref="CompletePublishedRestore"/>).
    /// </remarks>
    private void RecoverAndOpen()
    {
        RecoverRestore();
        EnsureStoreCanBeOpened();
        OpenNative();
    }

    private void OpenNative(bool recoverStartup = true)
    {
        // The holds were in the closed handle's memory.
        _held.Clear();
        EndBuilds("the store was opened again");
        Directory.CreateDirectory(_storeDirectory);
        byte[] opened = ArkivNative.Open(_genesisJson, _storeDirectory);
        _handle = BinaryPrimitives.ReadUInt64LittleEndian(opened);
        try
        {
            GenesisRoot = new Hash256(opened.AsSpan(8, 32));
            GenesisHash = new Hash256(opened.AsSpan(40, 32));
            byte[] head = ArkivNative.Head(_handle);
            Hash256 tag = NativeHeadHash(head);
            if (_logger.IsInfo) _logger.Info($"Arkiv store at {_storeDirectory}: genesis {GenesisHash} (root {GenesisRoot}), head commit {BinaryPrimitives.ReadUInt64LittleEndian(head)} block {tag}");
            if (recoverStartup && tag != GenesisHash) RefuseStoreBesideEmptyDatabase(tag);
            if (recoverStartup && _publishedRestorePending) CompletePublishedRestore(tag);
            if (recoverStartup) RecoverPending(tag);
            // Can fail, so it comes before the rewind to genesis, which removes the entity history.
            if (recoverStartup) CheckInstalledStore();
            if (recoverStartup && tag == GenesisHash) WriteHead(0, GenesisHash, clearUnknownHistory: false);
            if (recoverStartup) MarkUnrecordedHistory(tag);
        }
        catch
        {
            CloseNative();
            throw;
        }
    }

    /// <summary>
    /// Closes the live store, if it is open, once the reads running on it have ended. The one place that closes it; the
    /// caller holds the execution lock, so no other read starts meanwhile.
    /// </summary>
    private void CloseNative()
    {
        if (_handle == 0) return;
        _storeGate.EnterWriteLock();
        try
        {
            ArkivNative.arkiv_close(_handle);
            _handle = 0;
            _storeHead = null;
        }
        finally
        {
            _storeGate.ExitWriteLock();
        }
    }

    /// <summary>Refuses a store past genesis (at block <paramref name="tag"/>) beside an arkiv database that holds nothing at all.</summary>
    /// <remarks>
    /// Nothing there says which blocks the store holds, so no import could bring it to the chain's block 1. A database that
    /// holds anything else is left to <see cref="MarkUnrecordedHistory"/> and the first import.
    /// </remarks>
    private void RefuseStoreBesideEmptyDatabase(Hash256 tag)
    {
        if (_db.Get(HeadKey) is not null || _db.GetAllKeys().Any()) return;
        throw new InvalidDataException(
            $"Arkiv: the store at {_storeDirectory} is past genesis (its head is block {tag}), but the arkiv database holds nothing, so no import " +
            $"could bring them together. Restore the arkiv database kept with this store, or remove {_storeDirectory} so that the store is made again from genesis");
    }

    /// <summary>
    /// Refuses to create a store where one is missing: the arkiv database records progress, or a restore's directories remain.
    /// </summary>
    private void EnsureStoreCanBeOpened()
    {
        if (HoldsStore(_storeDirectory)) return;
        if (RecordedHeadBeyondGenesis() || Directory.Exists(RestoreBackupPath(_storeDirectory)) || Directory.Exists(RestoreStagingPath(_storeDirectory)))
        {
            throw new InvalidDataException(
                $"Arkiv: the store at {_storeDirectory} is missing (no {StoreDataFile}), but managed state or a restore artifact remains; " +
                "refusing to create a new genesis store; restore from a known-good backup or use a fresh data directory");
        }
    }

    private bool RecordedHeadBeyondGenesis()
    {
        byte[]? head = _db.Get(HeadKey);
        if (head is null) return false;
        if (head.Length != sizeof(ulong) + Hash256.Size)
        {
            throw new InvalidDataException($"Arkiv: managed head has {head.Length} bytes");
        }
        return BinaryPrimitives.ReadUInt64BigEndian(head) > 0;
    }

    /// <summary>Finishes or undoes the store swap a stop interrupted, as its journal says.</summary>
    private void RecoverRestore()
    {
        _publishedRestorePending = false;
        byte[]? encoded = _db.Get(RestoreKey);
        if (encoded is null)
        {
            // Without a journal nothing was renamed, so the staging was never the store.
            string abandonedStaging = RestoreStagingPath(_storeDirectory);
            if (Directory.Exists(abandonedStaging) && Directory.Exists(_storeDirectory)) Directory.Delete(abandonedStaging, recursive: true);
            return;
        }

        if (encoded.Length != 1 || (encoded[0] != RestoreJournalPending && encoded[0] != RestoreJournalPublished))
        {
            throw new InvalidDataException("Arkiv: restore journal has an unsupported format");
        }

        string live = StoreDirectoryPath;
        string backup = RestoreBackupPath(_storeDirectory);
        string staging = RestoreStagingPath(_storeDirectory);
        bool liveExists = Directory.Exists(live);
        bool backupExists = Directory.Exists(backup);
        bool stagingExists = Directory.Exists(staging);

        if (encoded[0] == RestoreJournalPublished)
        {
            if (!liveExists)
            {
                throw new InvalidDataException(
                    $"Arkiv: published restore has no live store at {live}; retaining its backup at {backup}");
            }
            if (stagingExists)
            {
                throw new InvalidDataException("Arkiv: published restore still has a staging directory");
            }
            // The journal and the backup stay until the store opens at the recorded head (CompletePublishedRestore).
            _publishedRestorePending = true;
            return;
        }

        if (!backupExists)
        {
            // Nothing was renamed yet: only the staging goes.
            if (!liveExists)
            {
                throw new InvalidDataException(
                    $"Arkiv: restore journal for {live} has neither the live store nor its backup");
            }
            if (stagingExists) Directory.Delete(staging, recursive: true);
            ClearRestoreJournal();
            return;
        }

        // The backup is the old store. Every step below can be repeated if this recovery is interrupted.
        if (liveExists)
        {
            if (stagingExists)
            {
                throw new InvalidDataException("Arkiv: restore journal has both an installed candidate and a staging directory");
            }
            Directory.Move(live, staging);
        }

        if (!Directory.Exists(live)) Directory.Move(backup, live);
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        ClearRestoreJournal();
    }

    private void PersistRestoreJournal()
    {
        using (IWriteBatch batch = _db.StartWriteBatch()) batch.Set(RestoreKey, [RestoreJournalPending]);
        _db.SyncWal();
    }

    private void ClearRestoreJournal()
    {
        using IWriteBatch batch = _db.StartWriteBatch();
        batch.Set(RestoreKey, null);
    }

    private void CompletePublishedRestore(Hash256 nativeTag)
    {
        Hash256 managedHash = Head.Hash;
        if (nativeTag != managedHash)
        {
            throw new InvalidDataException(
                $"Arkiv: published restore live store has native head {nativeTag}, not managed head {managedHash}");
        }

        string backup = RestoreBackupPath(_storeDirectory);
        if (Directory.Exists(backup))
        {
            try
            {
                Directory.Delete(backup, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (_logger.IsWarn) _logger.Warn($"Arkiv: could not remove old store backup {backup}; keeping the live store usable and refusing later restores until it is removed: {e}");
            }
        }

        ClearRestoreJournal();
        _db.SyncWal();
        _publishedRestorePending = false;
    }

    private static string RestoreBackupPath(string storeDirectory) => storeDirectory + RestoreBackupSuffix;

    private static string RestoreStagingPath(string storeDirectory) => storeDirectory + RestoreStagingSuffix;

    private string StoreDirectoryPath => _storeDirectory;

    internal string IncomingStoreDirectory => _storeDirectory + ".incoming";

    /// <summary>Starts the import of <paramref name="block"/> and accepts it at once.</summary>
    /// <exception cref="InvalidBlockException">Arkiv refuses the block.</exception>
    public ArkivBlockResult Execute(Block block, bool commit)
    {
        if (block.IsGenesis) return ArkivBlockResult.Genesis(GenesisRoot);
        RefuseWithdrawals(block);
        lock (_lock)
        {
            using ArkivImport import = BeginImport(block, commit);
            import.Accept();
            return import.Result;
        }
    }

    /// <summary>
    /// Executes <paramref name="block"/> and, with <paramref name="commit"/>, holds it over its parent until
    /// <see cref="ArkivImport.Accept"/> adopts it; disposing the import without that refuses the block.
    /// </summary>
    /// <remarks>
    /// A cached result answers without executing, except for a committing run over the store's head. A committing run first
    /// brings the store to the block's parent; a read-only one executes over the committed head only.
    /// </remarks>
    /// <exception cref="InvalidBlockException">Arkiv refuses the block.</exception>
    public ArkivImport BeginImport(Block block, bool commit)
    {
        if (block.IsGenesis) return new ArkivImport(this, block, ArkivBlockResult.Genesis(GenesisRoot), held: false);
        RefuseWithdrawals(block);
        lock (_lock)
        {
            ReopenAfterFailedRollback();
            RecoverPending();
            if (TryGetReplayed(block, commit, out ArkivBlockResult replayed)) return new ArkivImport(this, block, replayed, held: false);
            if (!commit) return new ArkivImport(this, block, DryRun(block), held: false);
            return new ArkivImport(this, block, HoldForImport(block).Result, held: true);
        }
    }

    internal static void RefuseWithdrawals(Block block)
    {
        // As arkiv-reth does (ArkivPayloadValidator): a withdrawal credits an account outside Arkiv's executor, so
        // GolemDB's balance would never see it.
        if (block.Withdrawals is { Length: > 0 } withdrawals)
        {
            throw new InvalidBlockException(block, $"Arkiv does not support consensus-layer withdrawals; the block carries {withdrawals.Length}");
        }
    }

    /// <summary>
    /// Adopts the block an import held: committed now or, with <see cref="IArkivConfig.HoldHeadBlock"/>, kept held until a
    /// child adopts it.
    /// </summary>
    /// <remarks>A store opened again since the execution no longer holds the block, so it runs again first.</remarks>
    internal void AcceptImport(Block block)
    {
        lock (_lock)
        {
            ReopenAfterFailedRollback();
            RecoverPending();
            if (Head.Hash == block.Hash) return;
            HeldBlock held = HoldForImport(block);
            held.Accepted = true;
            // Not durable until a child adopts the block (TryAdopt stages it then).
            if (_config.HoldHeadBlock) _db.PutSpan(Key(ResultPrefix, block.Hash!.Bytes), held.Encoded);
            else AdoptHeld(block.Header, held);
        }
    }

    /// <summary>The cached result of a block the store has gone past, answered without executing it again.</summary>
    /// <remarks>
    /// A committing run does not take it for the block right above the recorded head: a result cached for that one, by an
    /// adoption the store never took or on an earlier branch, proves nothing about the store.
    /// </remarks>
    private bool TryGetReplayed(Block block, bool commit, out ArkivBlockResult result)
    {
        result = null!;
        if (!TryGetResultBytes(block.Hash!, out byte[]? encoded) || (commit && block.ParentHash == Head.Hash)) return false;
        result = ArkivBlockResult.Decode(encoded);
        return true;
    }

    /// <summary>
    /// Makes the store's head the parent of the block <paramref name="header"/> describes, committing it if it is held:
    /// a block is built over committed state.
    /// </summary>
    public void PrepareBuild(BlockHeader header)
    {
        lock (_lock)
        {
            ReopenAfterFailedRollback();
            RecoverPending();
            if (Head.Hash != header.ParentHash) BringHeadTo(header);
        }
    }

    private byte[] ExecuteOnHead(Block block, ArkivApply apply)
    {
        byte[] senders = new byte[block.Transactions.Length * Address.Size];
        for (int i = 0; i < block.Transactions.Length; i++)
        {
            Transaction tx = block.Transactions[i];
            Address sender = tx.SenderAddress ??= _ecdsa.RecoverAddress(tx)
                ?? throw new InvalidBlockException(block, $"transaction {i} has no recoverable sender");
            sender.Bytes.CopyTo(senders.AsSpan(i * Address.Size));
        }

        byte[] encoded;
        try
        {
            encoded = ArkivNative.ExecuteBlock(_handle, Rlp.Encode(block), senders, apply);
        }
        catch (ArkivNativeException e) when (e.Status is ArkivStatus.StateRootMismatch)
        {
            throw new InvalidBlockException(block, $"Arkiv state root mismatch: executed to {e.NativeMessage}, the header has {block.StateRoot}");
        }
        catch (ArkivNativeException e) when (e.Status == ArkivStatus.InvalidBlock)
        {
            throw new InvalidBlockException(block, $"Arkiv refused the block: {e.NativeMessage}");
        }
        return encoded;
    }

    /// <summary>Executes <paramref name="block"/> over the store's head and holds it there, uncommitted, for an adoption.</summary>
    private HeldBlock HoldOnHead(Block block)
    {
        byte[] encoded = ExecuteOnHead(block, ArkivApply.Hold);
        HeldBlock held = new(block.Number, encoded, ArkivBlockResult.Decode(encoded));
        _held[block.Hash!] = held;
        return held;
    }

    /// <summary>A read-only run over the store's committed head.</summary>
    /// <remarks>
    /// The store moves only forward, so a block on any other parent fails with <see cref="ArkivStatus.NotOnHead"/>: a state
    /// not at hand here, not a refusal of the block.
    /// </remarks>
    private ArkivBlockResult DryRun(Block block)
    {
        try
        {
            return ArkivBlockResult.Decode(ExecuteOnHead(block, ArkivApply.DryRun));
        }
        catch (ArkivNativeException e) when (e.Status == ArkivStatus.NotOnHead)
        {
            throw new ArkivNativeException(ArkivStatus.NotOnHead,
                $"the state block {block.ToString(Block.Format.Short)} builds on is not available for a read-only run, which executes only over the store's committed head: {e.NativeMessage}");
        }
    }

    /// <summary>
    /// The store's hold of <paramref name="block"/>: the one it still has from an earlier attempt, or a new execution over
    /// the block's parent.
    /// </summary>
    private HeldBlock HoldForImport(Block block)
    {
        if (_held.TryGetValue(block.Hash!, out HeldBlock? held)) return held;
        try
        {
            return HoldOnHead(block);
        }
        catch (ArkivNativeException e) when (e.Status == ArkivStatus.NotOnHead)
        {
            BringHeadTo(block.Header);
            return HoldOnHead(block);
        }
    }

    /// <summary>Executes and commits a block of the chain being replayed (its import was accepted when it first came).</summary>
    private ArkivBlockResult ExecuteAndAdopt(Block block)
    {
        HeldBlock held = HoldOnHead(block);
        held.Accepted = true;
        AdoptHeld(block.Header, held);
        return held.Result;
    }

    /// <summary>
    /// Commits the held block <paramref name="header"/> names: one durable intent (its result and the pending marker,
    /// synced), then the native adoption, then the managed record of it.
    /// </summary>
    private void AdoptHeld(BlockHeader header, HeldBlock held)
    {
        StagePending(header, held.Encoded);
        Adopt(header, held.Result);
    }

    /// <summary>Records what the store's head moving to <paramref name="header"/>'s block entails beside it.</summary>
    private void Committed(BlockHeader header, ArkivBlockResult result)
    {
        CommitMetadata(header.Number, header.Hash!, result);
        MaybeCheckpoint(header.Number, header.Hash!);
    }

    private void CommitMetadata(ulong number, Hash256 hash, ArkivBlockResult result)
    {
        ulong? unknownBefore = null, unknownAfter = null;
        using (IWriteBatch batch = _db.StartWriteBatch())
        {
            // The native side reports each touched entity once per block, so no key repeats within a batch.
            if (_config.EntityHistory) RecordEntities(batch, number, result.Entities);
            else
            {
                ulong? unknown = UnknownEntityHistoryFrom();
                if (unknown is null || number < unknown.Value) batch.Set(UnknownEntityHistoryKey, HeightValue(number));
                (unknownBefore, unknownAfter) = (unknown, EarliestUnknown(unknown, number));
            }
            batch.Set(HeadKey, HeadValue(number, hash));
            batch.Set(PendingKey, null);
        }
        // The operator turned history off, so this is Info. Checked here too, so the reason is formatted only to be logged.
        if (IsNewCutoff(unknownBefore, unknownAfter))
        {
            ReportEntityHistoryCutoff(unknownBefore, unknownAfter, $"{nameof(IArkivConfig.EntityHistory)} is off, so block {number}'s entity changes are not archived", warn: false);
        }
    }

    private static bool IsNewCutoff(ulong? before, ulong? after) => after is { } cutoff && !(before <= cutoff);

    /// <summary>Logs an unknown-history height once it is durable, when it is new or earlier than the one before.</summary>
    private void ReportEntityHistoryCutoff(ulong? before, ulong? after, string reason, bool warn = true)
    {
        if (!IsNewCutoff(before, after)) return;
        ulong cutoff = after!.Value;
        string message = $"Arkiv: entity history is unknown from block {cutoff}: {reason}. Past arkiv_getEntity and " +
            $"arkiv_debugEntityExists reads at block {cutoff} or later answer -32006; reads at the committed head are unaffected. Complete " +
            "history needs a checkpoint restore whose replay finds every later block's cached result, or a rebuild with " +
            $"Arkiv.{nameof(IArkivConfig.EntityHistory)}=true from genesis or from a matching backup of both the store and the arkiv database.";
        if (warn)
        {
            if (_logger.IsWarn) _logger.Warn(message);
        }
        else if (_logger.IsInfo)
        {
            _logger.Info(message);
        }
    }

    /// <summary>
    /// Commits <paramref name="header"/>'s block if the store holds it over its head; false when it does not, and the
    /// caller executes the block then.
    /// </summary>
    private bool TryAdopt(BlockHeader header)
    {
        if (!_held.TryGetValue(header.Hash!, out HeldBlock? held)) return false;
        if (!held.Accepted)
        {
            throw new InvalidOperationException($"Arkiv: block {header.ToString(BlockHeader.Format.Short)} is held, but its import was not accepted (still in progress, or refused)");
        }
        try
        {
            AdoptHeld(header, held);
        }
        catch (ArkivNativeException e) when (e.Status == ArkivStatus.NotOnHead)
        {
            return false;
        }
        return true;
    }

    private void Adopt(BlockHeader header, ArkivBlockResult result)
    {
        // Withdrawn before the native head moves, whether or not the adoption is then recorded.
        _installedStore = null;
        _storeHead = null;
        try
        {
            ArkivNative.Adopt(_handle, header.Hash!.Bytes);
        }
        catch (ArkivNativeException e) when (e.Status == ArkivStatus.NotOnHead)
        {
            ClearPending();
            _held.Remove(header.Hash!);
            throw;
        }
        EndBuilds("its parent is no longer the store head");
        DropHolds(header.Number);
        Committed(header, result);
    }

    /// <summary>Forgets the holds an adoption at <paramref name="number"/> dropped natively: every block held at or below it.</summary>
    private void DropHolds(ulong number)
    {
        foreach ((ValueHash256 hash, HeldBlock held) in _held)
        {
            if (held.Number <= number) _held.Remove(hash);
        }
    }

    /// <summary>Records the block the store's live native head names, if the block tree knows it.</summary>
    /// <remarks>
    /// The live head follows blocks that changed nothing in memory only, so after a reopen it can be behind the recorded one.
    /// </remarks>
    /// <returns>Whether the store's head differed from the recorded one.</returns>
    private bool ReadHeadFromStore()
    {
        Hash256 tag = NativeHeadHash(ArkivNative.Head(_handle));
        if (tag == Head.Hash) return false;
        if (_blockTree.Value.FindHeader(tag, BlockTreeLookupOptions.None) is { } header) WriteHead(header.Number, tag);
        return true;
    }

    /// <summary>Makes the store's head <paramref name="target"/>'s parent: forward along its ancestry, or back through a copy.</summary>
    private void BringHeadTo(BlockHeader target)
    {
        bool headCorrected = ReadHeadFromStore();
        IBlockTree tree = _blockTree.Value;
        (ulong headNumber, Hash256 headHash) = Head;
        List<BlockHeader> ancestry = [];
        BlockHeader? cursor = tree.FindHeader(target.ParentHash!, BlockTreeLookupOptions.None)
            ?? throw new InvalidOperationException($"Arkiv: block {target.ToString(BlockHeader.Format.Short)} has no known parent");
        while (cursor.Number > headNumber)
        {
            ancestry.Add(cursor);
            cursor = tree.FindHeader(cursor.ParentHash!, BlockTreeLookupOptions.None)
                ?? throw new InvalidOperationException($"Arkiv: missing ancestor {cursor.ParentHash}");
        }

        bool restored = cursor.Hash != headHash;
        if (restored)
        {
            // A fork below the store's head: GolemDB cannot rewind, so restart from a copy taken on this ancestry.
            if (_logger.IsWarn) _logger.Warn($"Arkiv: block {target.ToString(BlockHeader.Format.Short)} forks below the store's head {headNumber} ({headHash}); restoring a store copy");
            BlockHeader from = RestoreCheckpointOnAncestry(cursor, ancestry);
            headNumber = from.Number;
            ancestry.Clear();
            cursor = tree.FindHeader(target.ParentHash!, BlockTreeLookupOptions.None)!;
            while (cursor.Number > from.Number)
            {
                ancestry.Add(cursor);
                cursor = tree.FindHeader(cursor.ParentHash!, BlockTreeLookupOptions.None)!;
            }
        }

        // The block right above the head is usually held: then it only commits. Anything else executes from the tree.
        int executed = 0;
        for (int i = ancestry.Count - 1; i >= 0; i--)
        {
            if (TryAdopt(ancestry[i])) continue;
            Block block = tree.FindBlock(ancestry[i].Hash!, BlockTreeLookupOptions.None)
                ?? throw new InvalidOperationException($"Arkiv: block {ancestry[i].ToString(BlockHeader.Format.Short)} has no body to replay");
            ExecuteAndAdopt(block);
            executed++;
        }
        if (executed == 0) return;
        // After a restart the canonical child held over the recorded head runs again: expected in hold mode. Anything more
        // warns.
        if (_config.HoldHeadBlock && executed == 1 && ancestry.Count == 1 && !restored && !headCorrected && tree.IsMainChain(ancestry[0]))
        {
            if (_logger.IsInfo) _logger.Info($"Arkiv: block {ancestry[0].ToString(BlockHeader.Format.Short)}, held over the store's head before it was opened again, executed again from the block tree");
        }
        else if (_logger.IsWarn)
        {
            _logger.Warn($"Arkiv: the store's head {headNumber} was {ancestry.Count} blocks behind block {target.ToString(BlockHeader.Format.Short)}'s parent; executed {executed} of them from the block tree");
        }
    }

    public bool TryGetResult(Hash256 blockHash, out ArkivBlockResult result)
    {
        if (TryGetResultBytes(blockHash, out byte[]? bytes))
        {
            result = ArkivBlockResult.Decode(bytes);
            return true;
        }
        result = null!;
        return false;
    }

    private bool TryGetResultBytes(Hash256 blockHash, out byte[] bytes)
    {
        bytes = _db.Get(Key(ResultPrefix, blockHash.Bytes))!;
        return bytes is not null;
    }

    private void StagePending(BlockHeader header, byte[] encoded)
    {
        using (IWriteBatch batch = _db.StartWriteBatch())
        {
            batch.Set(Key(ResultPrefix, header.Hash!.Bytes), encoded);
            batch.Set(PendingKey, HeadValue(header.Number, header.Hash));
        }
        _db.SyncWal();
    }

    private void RecoverPending(Hash256? nativeTag = null)
    {
        byte[]? pending = _db.Get(PendingKey);
        if (pending is null) return;
        if (pending.Length != 8 + Hash256.Size)
        {
            throw new InvalidDataException($"Arkiv: pending block marker has {pending.Length} bytes");
        }

        ulong number = BinaryPrimitives.ReadUInt64BigEndian(pending);
        Hash256 hash = new(pending.AsSpan(8));
        Hash256 actualTag = nativeTag ?? NativeHeadHash(ArkivNative.Head(_handle));
        if (actualTag != hash)
        {
            // The store never took the block, so the intent is withdrawn. Its result row stays: an earlier adoption may have
            // archived it (a replay after a restore).
            ClearPending();
            return;
        }

        if (!TryGetResultBytes(hash, out byte[]? encoded))
        {
            throw new InvalidDataException($"Arkiv: native head {hash} has no staged block result");
        }

        ArkivBlockResult result = ArkivBlockResult.Decode(encoded);
        DropHolds(number);
        CommitMetadata(number, hash, result);
        MaybeCheckpoint(number, hash);
    }

    private void ClearPending()
    {
        using IWriteBatch batch = _db.StartWriteBatch();
        batch.Set(PendingKey, null);
    }

    private static Hash256 NativeHeadHash(ReadOnlySpan<byte> head)
    {
        if (head.Length < sizeof(ulong) + 2 * Hash256.Size)
        {
            throw new InvalidDataException($"Arkiv: native head response has {head.Length} bytes");
        }
        return new Hash256(head.Slice(sizeof(ulong), Hash256.Size));
    }

    private static Hash256 NativeHeadRoot(ReadOnlySpan<byte> head)
    {
        _ = NativeHeadHash(head);
        return new Hash256(head.Slice(sizeof(ulong) + Hash256.Size, Hash256.Size));
    }

    /// <summary>The block the store's files hold, and so what a copy of them reopens at.</summary>
    /// <remarks>After a block that changed nothing it is older than <see cref="NativeHeadHash"/>, which names that block.</remarks>
    private static Hash256 NativeCommittedHash(ReadOnlySpan<byte> head)
    {
        if (head.Length < sizeof(ulong) + 3 * Hash256.Size)
        {
            throw new InvalidDataException($"Arkiv: native head response has {head.Length} bytes");
        }
        return new Hash256(head.Slice(sizeof(ulong) + 2 * Hash256.Size, Hash256.Size));
    }

    // ---- block building ------------------------------------------------------------------------------------------

    /// <summary>The keys the purge of block <paramref name="number"/> names, chosen at the store's head (its parent) as arkiv-reth chooses them.</summary>
    public IReadOnlyList<Hash256> PurgeKeys(ulong number)
    {
        byte[] bytes;
        lock (_lock)
        {
            ReopenAfterFailedRollback();
            bytes = ArkivNative.PurgeKeys(_handle, number);
        }
        Hash256[] keys = new Hash256[bytes.Length / 32];
        for (int i = 0; i < keys.Length; i++) keys[i] = new Hash256(bytes.AsSpan(32 * i, 32));
        return keys;
    }

    /// <summary>Opens a native build of the block <paramref name="header"/> describes; its parent must be the store's head.</summary>
    public ArkivBuild BeginBuild(BlockHeader header)
    {
        lock (_lock)
        {
            ReopenAfterFailedRollback();
            return new ArkivBuild(ArkivNative.BuildBegin(_handle, Rlp.Encode(header)));
        }
    }

    /// <summary>Opens a native build of the block <paramref name="header"/> describes, over the store's head (its parent).</summary>
    /// <remarks>
    /// Each call on the session runs under the execution lock. An adoption, a reopen or a close of the store ends the
    /// session, and its next call fails with <see cref="ArkivStatus.Internal"/>.
    /// </remarks>
    public ArkivBuildSession OpenBuildSession(BlockHeader header)
    {
        lock (_lock)
        {
            ReopenAfterFailedRollback();
            ArkivBuildSession build = new(this, ArkivNative.BuildBegin(_handle, Rlp.Encode(header)), _handle, header.Number, header.ParentHash!);
            _builds.Add(build);
            return build;
        }
    }

    internal byte[] ApplyToBuild(ArkivBuildSession build, ReadOnlySpan<byte> transaction, ReadOnlySpan<byte> sender)
    {
        lock (_lock) return ArkivNative.BuildApply(LiveSession(build), transaction, sender);
    }

    internal byte[] FinishBuild(ArkivBuildSession build)
    {
        lock (_lock)
        {
            ulong session = LiveSession(build);
            build.End("it was finished");
            _builds.Remove(build);
            // The native side frees the session whatever it answers.
            return ArkivNative.BuildFinish(session);
        }
    }

    internal void AbortBuild(ArkivBuildSession build)
    {
        lock (_lock)
        {
            if (build.Session == 0) return;
            ArkivNative.arkiv_build_abort(build.Session);
            build.End("it was abandoned");
            _builds.Remove(build);
        }
    }

    /// <summary>The native session of <paramref name="build"/> while it still runs over the store's handle and head; a local failure otherwise.</summary>
    private ulong LiveSession(ArkivBuildSession build)
    {
        if (build.Session != 0 && build.Handle != _handle)
        {
            ArkivNative.arkiv_build_abort(build.Session);
            build.End("the store it was opened over was closed");
            _builds.Remove(build);
        }
        return build.Session != 0
            ? build.Session
            : throw new ArkivNativeException(ArkivStatus.Internal, $"the build of block {build.Number} over {build.ParentHash} is over: {build.EndReason}");
    }

    /// <summary>Ends every open build session: the store's head, or the store itself, is no longer the one they were opened over.</summary>
    private void EndBuilds(string reason)
    {
        if (_builds.Count == 0) return;
        foreach (ArkivBuildSession build in _builds)
        {
            ArkivNative.arkiv_build_abort(build.Session);
            build.End(reason);
        }
        _builds.Clear();
    }

    // ---- state root map -------------------------------------------------------------------------------------------

    /// <summary>Records the local account trie root of block <paramref name="blockHash"/>, persisted at once.</summary>
    /// <remarks>
    /// It is cached only once written, both under one lock, so the cache ends with the value written last.
    /// </remarks>
    public void MapRoot(Hash256 blockHash, Hash256 trieRoot)
    {
        lock (_stagedLock) WriteRoot(blockHash, trieRoot);
    }

    /// <summary>
    /// Stages the local account trie root of block <paramref name="blockHash"/>, not accepted yet, until
    /// <see cref="AcceptRoot"/> persists it or <see cref="DiscardRoot"/> drops it.
    /// </summary>
    public void StageRoot(Hash256 blockHash, Hash256 trieRoot)
    {
        lock (_stagedLock) _stagedRoots[blockHash] = trieRoot;
    }

    /// <summary>Persists the mapping staged for <paramref name="blockHash"/>; false when none is staged.</summary>
    /// <remarks>It stays staged until it is written, so a later call retries a failed write.</remarks>
    public bool AcceptRoot(Hash256 blockHash)
    {
        lock (_stagedLock)
        {
            if (!_stagedRoots.TryGetValue(blockHash, out Hash256? trieRoot)) return false;
            WriteRoot(blockHash, trieRoot);
            return _stagedRoots.Remove(blockHash);
        }
    }

    /// <summary>Drops the mapping staged for <paramref name="blockHash"/>; a persisted one stays. False when none is staged.</summary>
    public bool DiscardRoot(Hash256 blockHash)
    {
        lock (_stagedLock) return _stagedRoots.Remove(blockHash);
    }

    // Under _stagedLock. The installed store's identity names the root written last for its block; it is replaced only
    // while it is still the one read here, so a withdrawal in between (Adopt) stands.
    private void WriteRoot(Hash256 blockHash, Hash256 trieRoot)
    {
        _db.PutSpan(Key(RootPrefix, blockHash.Bytes), trieRoot.Bytes);
        _roots.Set(blockHash, trieRoot);
        if (_installedStore is { } installed && installed.Hash == blockHash && installed.TrieRoot != trieRoot)
        {
            System.Threading.Interlocked.CompareExchange(ref _installedStore, installed with { TrieRoot = trieRoot }, installed);
        }
    }

    /// <summary>
    /// The local account trie root of block <paramref name="blockHash"/>, if this node processed it: the cached mapping,
    /// else the staged one, else the written one.
    /// </summary>
    /// <remarks>Keyed by block hash: sibling blocks can share a GolemDB root and still have their own trie roots.</remarks>
    public Hash256? TrieRootOf(Hash256? blockHash)
    {
        if (blockHash is null) return null;
        if (_roots.TryGet(blockHash, out Hash256? cached)) return cached;
        lock (_stagedLock)
        {
            if (_stagedRoots.TryGetValue(blockHash, out Hash256? staged)) return staged;
            // Read and cached under the lock used by writes, so no write lands between the two.
            Hash256? root = WrittenRoot(blockHash);
            if (root is not null) _roots.Set(blockHash, root);
            return root;
        }
    }

    private Hash256? WrittenRoot(Hash256 blockHash) =>
        _db.Get(Key(RootPrefix, blockHash.Bytes)) is { } stored ? new Hash256(stored) : null;

    // ---- keys -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes the recorded head in one batch, with, on a rewind, the removal of the entity history above it.
    /// </summary>
    /// <remarks>
    /// The scan of the entity archive comes before the batch opens, so a read that fails writes nothing; a write that fails
    /// is handled as <see cref="WriteGathered"/> says.
    /// </remarks>
    private void WriteHead(ulong number, Hash256 hash, bool clearUnknownHistory = true)
    {
        GatheredWrites writes = new();
        WriteHead(writes, number, hash, clearUnknownHistory: clearUnknownHistory);
        WriteGathered(writes);
    }

    /// <summary>Writes <paramref name="writes"/> in one batch, cleared if filling it fails.</summary>
    /// <remarks>
    /// RocksDB's batch applies its writes when it is disposed, so none of them is written then; a batch that writes each
    /// change at once (MemDb's, the read-only overlay's) keeps those before the failure.
    /// </remarks>
    private void WriteGathered(GatheredWrites writes)
    {
        using IWriteBatch batch = _db.StartWriteBatch();
        try
        {
            writes.WriteTo(batch);
        }
        catch
        {
            batch.Clear();
            throw;
        }
    }

    /// <summary>
    /// Records the store a swap put in place, with the journal's published phase, in one batch: its head, the entity
    /// history and, for a peer install, the local trie root.
    /// </summary>
    /// <param name="followed">A block that must still be on the followed chain just before the batch opens, or nothing is written.</param>
    /// <param name="ensureWanted">Called after <paramref name="followed"/>'s check: by throwing, it refuses the publication with nothing written.</param>
    private void PublishReplacementHead(ulong number, Hash256 hash, Hash256? trieRoot, EntityHistoryRepair historyRepair, string cutoffReason,
        BlockHeader? followed = null, Action? ensureWanted = null)
    {
        ulong? unknownBefore = UnknownEntityHistoryFrom();
        // Every read comes before the batch: one that writes each change at once (see WriteGathered) could not drop them.
        GatheredWrites writes = new();
        ApplyEntityHistoryRepair(writes, historyRepair);
        WriteHead(writes, number, hash, truncateEntityHistory: false);
        // The scan above reads the whole database, so a forkchoice change can land during it.
        if (followed is not null) EnsureCanonical(followed);
        ensureWanted?.Invoke();
        // The mapping is written, cached and synced under the lock every other writer of the map takes. It is cached before
        // the sync: when that fails, the journal reads as published, so the recovery keeps the new store and this mapping.
        lock (_stagedLock)
        {
            using (IWriteBatch batch = _db.StartWriteBatch())
            {
                try
                {
                    writes.WriteTo(batch);
                    if (trieRoot is not null) batch.PutSpan(Key(RootPrefix, hash.Bytes), trieRoot.Bytes);
                    // A peer install records its block (PublishedInstall, InstalledPeerStore); a restored copy replaces
                    // any earlier install that waits to be finished.
                    batch.Set(InstallKey, trieRoot is null ? null : InstallValue(number, hash, trieRoot));
                    if (trieRoot is not null) batch.Set(InstalledStoreKey, InstalledStoreValue(number, hash));
                    batch.Set(RestoreKey, [RestoreJournalPublished]);
                }
                catch
                {
                    batch.Clear();
                    throw;
                }
            }
            if (trieRoot is not null) _roots.Set(hash, trieRoot);
            _db.SyncWal();
        }
        _publishedRestorePending = true;
        ReportEntityHistoryCutoff(unknownBefore, historyRepair.UnknownFrom, cutoffReason, warn: _config.EntityHistory);
    }

    /// <summary>Writes gathered in memory for one batch, so that every read they come from succeeds before it opens.</summary>
    private sealed class GatheredWrites : IWriteBatch
    {
        private readonly List<(byte[] Key, byte[]? Value, WriteFlags Flags)> _writes = [];

        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) => _writes.Add((key.ToArray(), value, flags));

        public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
            throw new NotSupportedException("Arkiv: a store swap merges nothing");

        public void Clear() => _writes.Clear();

        public void Dispose() { }

        public void WriteTo(IWriteBatch batch)
        {
            foreach ((byte[] key, byte[]? value, WriteFlags flags) in _writes) batch.Set(key, value, flags);
        }
    }

    private void WriteHead(
        IWriteBatch batch,
        ulong number,
        Hash256 hash,
        bool truncateEntityHistory = true,
        bool clearUnknownHistory = true)
    {
        bool rewound = truncateEntityHistory && number < Head.Number;
        if (rewound)
        {
            foreach (KeyValuePair<byte[], byte[]> entry in _db.GetAll())
            {
                if (entry.Key.Length != 1 + Hash256.Size || entry.Key[0] != EntityIndexPrefix) continue;
                int keep = EntityHistoryUpperBound(entry.Value, number);
                if (keep * sizeof(ulong) == entry.Value.Length) continue;
                Hash256 entity = new(entry.Key.AsSpan(1));
                for (int offset = keep * sizeof(ulong); offset < entry.Value.Length; offset += sizeof(ulong))
                    batch.Set(EntityKey(entity, BinaryPrimitives.ReadUInt64BigEndian(entry.Value.AsSpan(offset))), null);
                batch.Set(entry.Key, keep == 0 ? null : entry.Value.AsSpan(0, keep * sizeof(ulong)).ToArray());
            }
        }
        if (rewound && clearUnknownHistory && UnknownEntityHistoryFrom() is { } unknown && unknown > number)
            batch.Set(UnknownEntityHistoryKey, null);
        batch.Set(HeadKey, HeadValue(number, hash));
    }

    private static int EntityHistoryUpperBound(ReadOnlySpan<byte> index, ulong number)
    {
        int lo = 0, hi = index.Length / 8;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (BinaryPrimitives.ReadUInt64BigEndian(index[(mid * 8)..]) <= number) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static byte[] HeadValue(ulong number, Hash256 hash)
    {
        byte[] value = new byte[40];
        BinaryPrimitives.WriteUInt64BigEndian(value, number);
        hash.Bytes.CopyTo(value.AsSpan(8));
        return value;
    }

    private static byte[] Key(byte prefix, ReadOnlySpan<byte> id)
    {
        byte[] key = new byte[1 + id.Length];
        key[0] = prefix;
        id.CopyTo(key.AsSpan(1));
        return key;
    }

    private static byte[] EntityKey(Hash256 entity, ulong number)
    {
        byte[] key = new byte[1 + 32 + 8];
        key[0] = EntityPrefix;
        entity.Bytes.CopyTo(key.AsSpan(1));
        BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(33), number);
        return key;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            EndBuilds("the store was closed");
            CloseNative();
            _failedRollback = null;
            _failedRetry = null;
        }
    }

    /// <summary>The directory the node's GolemDB store lives in.</summary>
    public string StoreDirectory => _storeDirectory;

    public override string ToString() => $"Arkiv store {_storeDirectory} at block {Head.Number}";
}

/// <summary>A copy of the GolemDB store at block <see cref="Number"/> (<see cref="Hash"/>), served to peers that state-sync.</summary>
public sealed record ArkivStoreCopy(ulong Number, Hash256 Hash, string Directory, IReadOnlyList<(string Path, long Size)> Files);
