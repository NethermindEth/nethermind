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
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Arkiv;

/// <summary>
/// The node's one handle on Arkiv's state: the native GolemDB store, executed and committed block by block.
/// </summary>
/// <remarks>
/// <para>
/// GolemDB has no rewind and reads at its head only, so Nethermind and the store must agree on which block the store
/// holds. Three things keep them in step:
/// </para>
/// <list type="bullet">
/// <item>Each committed block's native result is kept under its hash. A block Nethermind processes again — after a
/// restart that lost its last blocks, or when a multi-block branch is retried — is answered from it, not executed
/// twice.</item>
/// <item>A block is held, executed but not committed, until a block builds on it (<see cref="IArkivConfig.HoldHeadBlock"/>):
/// a competing block at the tip executes over the same parent, and whichever one the chain goes on from commits.</item>
/// <item>A store behind Nethermind's chain is brought forward by committing the held block and executing any other
/// missing blocks from Nethermind's own block tree.</item>
/// <item>A reorg below the store's head restores the newest usable store copy (<see cref="IArkivConfig.CheckpointInterval"/>)
/// on the new branch's ancestry and replays forward from it.</item>
/// </list>
/// Alongside, it keeps what GolemDB cannot: the map from each block's hash to its local account trie's root (keyed by
/// block, since sibling blocks can share a GolemDB state root and still need their own trie roots), and every entity's
/// state after every block that touched it.
/// </remarks>
public sealed partial class ArkivChain : IDisposable
{
    private const string CallHeadOnly = "Arkiv serves state at the chain head only";
    private const byte ResultPrefix = 0x01;
    private const byte RootPrefix = 0x02;
    private const byte EntityIndexPrefix = 0x03;
    private const byte EntityPrefix = 0x04;
    private const int EntityIndexKeyLength = 1 + Hash256.Size;
    private const int EntityKeyLength = 1 + Hash256.Size + sizeof(ulong);
    private const string RestoreBackupSuffix = ".restore-backup";
    private const string RestoreStagingSuffix = ".restore-staging";
    private const byte RestoreJournalPending = 1;
    private const byte RestoreJournalPublished = 2;
    private const byte HistoryTrackingVersion = 1;
    private static readonly byte[] HeadKey = [0x05, (byte)'H'];
    private static readonly byte[] PendingKey = [0x05, (byte)'P'];
    private static readonly byte[] RestoreKey = [0x05, (byte)'R'];
    private static readonly byte[] HistoryTrackingKey = [0x05, (byte)'T'];
    private static readonly byte[] UnknownEntityHistoryKey = [0x05, (byte)'U'];
    // The block a peer's store copy was installed at, with the local trie root prepared for it: number, hash, root.
    private static readonly byte[] InstallKey = [0x05, (byte)'S'];
    // The block the last peer's store copy was installed at: number, hash. Kept once the node has finished syncing from
    // it, until a later install replaces it (InstalledPeerStore).
    private static readonly byte[] InstalledStoreKey = [0x05, (byte)'C'];
    private static readonly byte[] Tombstone = [0x00];

    private readonly IArkivConfig _config;
    private readonly IDb _db;
    private readonly Lazy<IBlockTree> _blockTree;
    private readonly IEthereumEcdsa _ecdsa;
    private readonly ILogger _logger;
    private readonly string _storeDirectory;
    // With the default location in use: what earlier versions left where they resolved that default against the working
    // directory (a store, a restore's directories), found from the files alone, before opening either candidate native
    // store.
    private readonly (string Store, string Found)[] _formerStoreEvidence;
    private readonly string _genesisJson;
    private readonly Func<string, long?> _availableSpace;
    private readonly ClockCache<ValueHash256, Hash256> _roots = new(1 << 16);
    private readonly object _lock = new();
    // The blocks the native store holds over its head (executed with ArkivApply.Hold, not adopted, not dropped): the
    // only evidence an adoption stages. The native holds live in memory, so this goes with the handle: cleared when the
    // store is opened again (a restart, a restore, an install) and pruned as an adoption drops the holds at or below
    // its height. Under the execution lock.
    private readonly Dictionary<ValueHash256, HeldBlock> _held = [];
    // Block-to-trie-root mappings of blocks not accepted yet (an import before its postchecks): read through
    // TrieRootOf, persisted by AcceptRoot, dropped by DiscardRoot. Block processing runs one import at a time. Under
    // _stagedLock, which also covers every write of a mapping with its caching, and every cache fill from the database,
    // so no write of a mapping lands between another's write and caching. A store swap's batch that fails partway on a
    // database that writes each change at once can leave a root written that the cache has not adopted
    // (PublishReplacementHead). Never the execution lock, so a staging or a lookup does not wait for an import.
    private readonly Dictionary<ValueHash256, Hash256> _stagedRoots = [];
    private readonly object _stagedLock = new();
    // The native build sessions open over the store's current head. An adoption, a reopen or a close ends them all
    // (aborted natively), so a session never runs over a head or a store other than its own. Under the execution lock.
    private readonly HashSet<ArkivBuildSession> _builds = [];
    private ulong _handle;
    // Held for reading by each native read outside the execution lock, and for writing to close the store. Entered only
    // under the execution lock, so a read never waits to enter; a read inside never takes that lock, so a close never
    // waits forever.
    private readonly ReaderWriterLockSlim _storeGate = new();
    // The store's head commit and the block it holds, for the reads (StoreHead); null once it may have moved. Under the
    // execution lock.
    private (ulong Commit, Hash256 Block)? _storeHead;
    // The installed peer store the open native store was checked to be (InstalledPeerStore), with that store's handle;
    // withdrawn before a block is adopted on it.
    private volatile InstalledStoreState? _installedStore;
    // Why the store is closed: a swap failed, and its recovery or the reopen after it failed too
    // (ReopenAfterRestoreFailure). Null while the store is open. Operations that need the native store try again
    // (ReopenAfterFailedRollback), a read for a request and the serving worker at most once per RollbackRetryInterval.
    // Under the execution lock.
    private Exception? _failedRollback;
    // The last failed try of ReopenAfterFailedRollback by a read for a request or the serving worker, and the
    // RollbackRetryClock timestamp of its end; null until one fails after the swap's failure. Under the execution lock.
    private (Exception Error, long At)? _failedRetry;
    private bool _publishedRestorePending;
    // The arkiv database predates the history-tracking stamp and EntityHistory is on: its archive is checked once,
    // under the execution lock, and past entity reads are refused until then.
    private volatile bool _unstampedHistoryCheck;
    // The rebuild found that this database does not keep its writes or scan keys in order (the read-only overlay, a
    // removed row or the unknown height that still reads back, an unordered scan): it wrote no stamp, and past entity
    // reads stay refused for this process.
    private volatile bool _historyRebuildRefused;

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
        /// The block passed its import (<see cref="ArkivImport.Accept"/>) or is replayed from the chain: only then may an
        /// adoption commit it. An import in progress, or one refused, leaves its hold unaccepted.
        /// </summary>
        public bool Accepted { get; set; }
    }

    public ArkivChain(IArkivConfig config, IInitConfig initConfig, IDb arkivDb, Lazy<IBlockTree> blockTree, IEthereumEcdsa ecdsa, ILogManager logManager)
        : this(config, initConfig, arkivDb, blockTree, ecdsa, logManager, AvailableFreeSpace)
    {
    }

    /// <param name="availableSpace">The free bytes on the drive holding a directory, or null when unknown.</param>
    internal ArkivChain(IArkivConfig config, IInitConfig initConfig, IDb arkivDb, Lazy<IBlockTree> blockTree, IEthereumEcdsa ecdsa, ILogManager logManager, Func<string, long?> availableSpace)
        : this(config, initConfig, arkivDb, blockTree, ecdsa, logManager, availableSpace, ProcessMountTable)
    {
    }

    /// <param name="availableSpace">The free bytes on the drive holding a directory, or null when unknown.</param>
    /// <param name="mountTable">
    /// The process's mount table, as <c>/proc/self/mountinfo</c> lists it, or null where there is none to read; read once,
    /// at the start (<see cref="RefuseUnswappableStoreDirectory"/>).
    /// </param>
    internal ArkivChain(IArkivConfig config, IInitConfig initConfig, IDb arkivDb, Lazy<IBlockTree> blockTree, IEthereumEcdsa ecdsa, ILogManager logManager, Func<string, long?> availableSpace, Func<string?> mountTable)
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
        _storeDirectory = ConfiguredStoreDirectory(config, initConfig);
        _formerStoreEvidence = config.StoreDirectory is null ? FormerStoreEvidence(initConfig.BaseDbPath, _storeDirectory) : [];
        ArkivNative.Configure(config.NativeLibrary);
        Open(mountTable);
        SweepCopies();
    }

    /// <summary>
    /// How long after its failed try to reopen a store a failed swap left closed (<see cref="ReopenAfterFailedRollback"/>)
    /// a read for a request, or the serving worker, throws that try's failure again instead of trying once more; a
    /// failed try by either holds both back. A fault that lasts (a full disk, permissions, a damaged store) needs an
    /// operator, so a few seconds more before the store reopens cost little, while without the pause each admitted
    /// request that needs the closed native store would recover the journal, check the store directory and open the
    /// store again, under the execution lock. Other operations that need the store try each time, and their failed
    /// tries do not hold the reads back: a block's import, acceptance or build, as the consensus client sends blocks;
    /// and the state sync runner each time it checks the open store against a published install (as it decides on the
    /// install, at its start, while it waits for the install's header and in each round, and again before it asks each
    /// peer for a manifest) and when it installs a copy. The store any of them reopens serves the reads too.
    /// </summary>
    internal static readonly TimeSpan RollbackRetryInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The clock whose timestamps <see cref="RollbackRetryInterval"/> is measured on, as elapsed time
    /// (<see cref="TimeProvider.GetTimestamp"/>, <see cref="TimeProvider.GetElapsedTime(long)"/>), so a step of the
    /// system's wall clock neither stretches nor cuts the pause.
    /// </summary>
    internal TimeProvider RollbackRetryClock { get; init; } = TimeProvider.System;

    /// <summary>
    /// The refusal of the default location that opening an <see cref="ArkivChain"/> makes (see
    /// <see cref="RefuseFormerStores"/>), decided from the files alone, for the node to make before it resolves the
    /// arkiv database, which resolving creates on disk. Nothing is opened, created or written.
    /// </summary>
    internal static void RefuseFormerStoreLocations(IArkivConfig config, IInitConfig initConfig)
    {
        if (config.StoreDirectory is not null) return;
        string storeDirectory = ConfiguredStoreDirectory(config, initConfig);
        ThrowForFormerStores(FormerStoreEvidence(initConfig.BaseDbPath, storeDirectory), storeDirectory, restore: string.Empty);
    }

    /// <summary>The store directory in one absolute form without a trailing separator, so the sibling copy roots never land inside the store.</summary>
    private static string ConfiguredStoreDirectory(IArkivConfig config, IInitConfig initConfig)
    {
        string storeDirectory = config.StoreDirectory ?? DefaultStoreDirectory(initConfig.BaseDbPath);
        return NormalizeStoreDirectoryIfSafe(storeDirectory) ?? Path.GetFullPath(storeDirectory);
    }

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

    /// <summary>
    /// The head recorded in the managed arkiv database. After a restart over blocks that changed nothing, the store's own
    /// head commit can hold an earlier block.
    /// </summary>
    public (ulong Number, Hash256 Hash) Head
    {
        get
        {
            byte[]? head = _db.Get(HeadKey);
            return head is null ? (0, GenesisHash) : (BinaryPrimitives.ReadUInt64BigEndian(head), new Hash256(head.AsSpan(8)));
        }
    }

    internal ulong Handle => _handle;

    /// <summary>
    /// <c>arkiv_golemdb</c> beside the plugin's <c>arkiv</c> database. Early builds put the store inside that database's
    /// directory (<c>arkiv/golemdb</c>); a store found there (its data file, or a restore's directories beside it) is
    /// kept where it is. An empty directory there, or one holding other files, is not a store.
    /// </summary>
    /// <remarks>
    /// A relative database path resolves as Nethermind's databases resolve it: against Nethermind's directory unless it
    /// starts with <c>./</c> or <c>../</c>, so the store stays beside the <c>arkiv</c> database whatever the working directory.
    /// </remarks>
    public static string DefaultStoreDirectory(string baseDbPath) => DefaultStoreDirectoryIn(DatabaseDirectory(baseDbPath));

    private static string DatabaseDirectory(string baseDbPath) => Path.GetFullPath(string.Empty.GetApplicationResourcePath(baseDbPath));

    private static string DefaultStoreDirectoryIn(string databaseDirectory)
    {
        string early = EarlyStoreDirectoryIn(databaseDirectory);
        // A process can stop after renaming the live directory to its restore backup, so a restore's directories keep
        // the early location selected too.
        return HoldsStore(early) || HasRestoreDirectories(early) ? early : Path.Combine(databaseDirectory, "arkiv_golemdb");
    }

    private static string EarlyStoreDirectoryIn(string databaseDirectory) => Path.Combine(databaseDirectory, ArkivModule.DbName, "golemdb");

    /// <summary>
    /// For a relative <paramref name="baseDbPath"/> that earlier versions resolved against the working directory, to a
    /// different directory than Nethermind's databases: the stores and restore directories at either default layout
    /// there (<c>arkiv_golemdb</c>, and the early <c>arkiv/golemdb</c>), each with the store directory it belongs to.
    /// Decided from the files alone: nothing is opened.
    /// </summary>
    private static (string Store, string Found)[] FormerStoreEvidence(string baseDbPath, string storeDirectory)
    {
        if (string.IsNullOrEmpty(baseDbPath)) return [];
        string workingDirectoryBase = Path.GetFullPath(baseDbPath);
        if (string.Equals(workingDirectoryBase, DatabaseDirectory(baseDbPath), StringComparison.Ordinal)) return [];
        List<(string, string)> found = [];
        foreach (string store in (string[])[Path.Combine(workingDirectoryBase, "arkiv_golemdb"), EarlyStoreDirectoryIn(workingDirectoryBase)])
        {
            if (string.Equals(store, storeDirectory, StringComparison.Ordinal)) continue;
            if (HoldsStore(store)) found.Add((store, $"a store at {store}"));
            if (Directory.Exists(store + RestoreBackupSuffix)) found.Add((store, $"a restore's backup at {store + RestoreBackupSuffix}"));
            if (Directory.Exists(store + RestoreStagingSuffix)) found.Add((store, $"a restore's staging directory at {store + RestoreStagingSuffix}"));
        }
        return [.. found];
    }

    /// <summary>Whether <paramref name="directory"/> holds a GolemDB store: its data file, not just any entry.</summary>
    private static bool HoldsStore(string directory) => File.Exists(Path.Combine(directory, StoreDataFile));

    /// <summary>The GolemDB store's data file (MDBX), at the top of the store directory.</summary>
    private const string StoreDataFile = "mdbx.dat";

    /// <summary>Whether a restore left its backup or staging directory beside <paramref name="directory"/>.</summary>
    private static bool HasRestoreDirectories(string directory) =>
        Directory.Exists(directory + RestoreBackupSuffix) || Directory.Exists(directory + RestoreStagingSuffix);

    private void Open(Func<string?> mountTable)
    {
        RefuseFormerStores();
        RefuseUnswappableStoreDirectory(mountTable());
        RecoverAndOpen();
    }

    /// <summary>
    /// The end of a start, and the whole of a reopen after a failed swap (<see cref="ReopenAfterRestoreFailure"/>,
    /// <see cref="ReopenAfterFailedRollback"/>): recovers a restore from its journal (<see cref="RecoverRestore"/>), checks
    /// what the store directory then holds (<see cref="EnsureStoreCanBeOpened"/>), and opens the store as a start does
    /// (<see cref="OpenNative"/>). The journal's recovery comes in two phases. A pending restore is undone before the
    /// check: its backup is put back in the store's place, its staging removed and its journal cleared in the arkiv
    /// database. A published restore keeps its journal and its backup through the check: the store is opened as
    /// published, and only once the open finds its native head at the recorded head
    /// (<see cref="CompletePublishedRestore"/>) does it try to remove the backup and clear the journal: the journal is
    /// cleared even when the removal fails, which a Warn names, and the backup then kept refuses every later restore and
    /// install until it is removed. The check refuses a
    /// missing or emptied store directory while the arkiv database records progress, before a store is created or
    /// opened and before anything else is written, so a reopen does not make a genesis store over the node's progress,
    /// as a start does not. The checks of the configured location that come before it in a start
    /// (<see cref="RefuseFormerStores"/>, <see cref="RefuseUnswappableStoreDirectory"/>) are not repeated.
    /// </summary>
    private void RecoverAndOpen()
    {
        RecoverRestore();
        EnsureStoreCanBeOpened();
        OpenNative();
    }

    /// <summary>
    /// Refuses a store directory that a restore or a state-sync install could not swap: a symbolic link, or a directory a
    /// filesystem is mounted at (<paramref name="mountTable"/>, the process's mount table; null where there is none). A
    /// swap renames the store directory to its backup beside it and its staging into its place. A mount point refuses
    /// that rename, so every restore and install would fail, after a restart too; a link would be renamed itself and
    /// replaced by the staging, a directory on the link's own filesystem, so the store would leave the disk the link
    /// points to. Decided before anything is recovered, opened or created.
    /// </summary>
    private void RefuseUnswappableStoreDirectory(string? mountTable)
    {
        string store = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_storeDirectory));
        string setting = $"Arkiv.{nameof(IArkivConfig.StoreDirectory)}";
        string swap = $"a restore and a state-sync install swap the store by renaming this directory to {store}{RestoreBackupSuffix} and {store}{RestoreStagingSuffix} into its place";
        if (new DirectoryInfo(store).LinkTarget is { } target)
        {
            throw new InvalidDataException(
                $"Arkiv: the store directory {store} is a symbolic link to {target}; {swap}, which would replace the link with a directory " +
                $"on the link's side and leave the store off the disk the link points to. Set {setting} to a directory that is not a link, such " +
                "as the link's target if that is not a mount point. Nothing was opened or changed");
        }
        if (mountTable is not null && IsMountPoint(WithLinksResolved(store), mountTable))
        {
            throw new InvalidDataException(
                $"Arkiv: the store directory {store} is a mount point; {swap}, which a mount point refuses, so every restore and install would fail. " +
                $"Mount the volume at the parent directory {Path.GetDirectoryName(store)} instead, or set {setting} to a directory inside the volume " +
                "and move the store's files there. Nothing was opened or changed");
        }
    }

    /// <summary>The text of <c>/proc/self/mountinfo</c>, or null where it cannot be read (not Linux, no procfs).</summary>
    private static string? ProcessMountTable()
    {
        try
        {
            return File.Exists(ProcessMountInfo) ? File.ReadAllText(ProcessMountInfo) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private const string ProcessMountInfo = "/proc/self/mountinfo";

    /// <summary>
    /// Whether a filesystem is mounted at <paramref name="directory"/>, an absolute path without links, in
    /// <paramref name="mountTable"/>: lines as <c>/proc/self/mountinfo</c> has them, whose fifth field is the mount point,
    /// with a space, tab, newline or backslash in it written as a backslash and three octal digits.
    /// </summary>
    internal static bool IsMountPoint(string directory, string mountTable)
    {
        foreach (string line in mountTable.Split('\n'))
        {
            string[] fields = line.Split(' ');
            if (fields.Length > 4 && string.Equals(UnescapeMountField(fields[4]), directory, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    // A backslash is written as \134, so it is restored last: the other three never produce one.
    private static string UnescapeMountField(string field) =>
        field.Replace(@"\040", " ").Replace(@"\011", "\t").Replace(@"\012", "\n").Replace(@"\134", @"\");

    /// <summary>
    /// <paramref name="path"/>, absolute, with each symbolic link along it replaced by its target, as a mount table names
    /// directories. The names are taken in the order the filesystem takes them, those of each link's target included: a
    /// link is followed before a <c>..</c> after it, which then goes up from the directory the link reached. After
    /// <see cref="MaxLinksResolved"/> links the names left are taken as they are, links or not: a loop of links ends there,
    /// and so does an acyclic chain longer than that, either of which the filesystem may refuse to follow when the store
    /// is opened.
    /// </summary>
    private static string WithLinksResolved(string path)
    {
        string resolved = Path.GetPathRoot(path)!;
        List<string> names = [.. PathNames(path[resolved.Length..])];
        int links = 0;
        for (int i = 0; i < names.Count; i++)
        {
            if (names[i] == ".") continue;
            if (names[i] == "..")
            {
                resolved = Path.GetDirectoryName(resolved) ?? resolved;
                continue;
            }
            string next = Path.Combine(resolved, names[i]);
            string? target = links < MaxLinksResolved ? new DirectoryInfo(next).LinkTarget : null;
            if (target is null)
            {
                resolved = next;
                continue;
            }
            // On from the link's target, from its root if it has one, else from the directory holding the link, and then
            // with the names after the link.
            links++;
            string? root = Path.GetPathRoot(target);
            if (!string.IsNullOrEmpty(root)) resolved = root;
            names = [.. PathNames(target[(root?.Length ?? 0)..]), .. names.Skip(i + 1)];
            i = -1;
        }
        return resolved;
    }

    private static string[] PathNames(string path) => path.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

    private const int MaxLinksResolved = 40;

    /// <summary>
    /// With the default location in use, refuses to start while a store or a restore's directories sit where earlier
    /// versions put the default store, whatever the default location holds: which store the arkiv database's progress
    /// belongs to is for the operator to say. Decided from the files alone, before either store location is opened,
    /// created or recovered and before the restore journal changes; the journal is only read, to add advice. The node
    /// makes the same decision before it resolves the arkiv database (<see cref="RefuseFormerStoreLocations"/>).
    /// </summary>
    private void RefuseFormerStores()
    {
        if (_formerStoreEvidence.Length == 0) return;
        string restore = _db.Get(RestoreKey) is null
            ? string.Empty
            : "; the unfinished restore the arkiv database records is finished or undone at the location set";
        ThrowForFormerStores(_formerStoreEvidence, _storeDirectory, restore);
    }

    private static void ThrowForFormerStores((string Store, string Found)[] evidence, string storeDirectory, string restore)
    {
        if (evidence.Length == 0) return;
        string setting = $"Arkiv.{nameof(IArkivConfig.StoreDirectory)}";
        string former = string.Join(" or ", evidence.Select(e => e.Store).Distinct());
        string defaultHolds = HoldsStore(storeDirectory) ? ", which holds a store too" : ", which holds no store";
        throw new InvalidDataException(
            $"Arkiv: {setting} is not set, and earlier versions, which resolved the default store directory against the working directory, left " +
            $"{string.Join(" and ", evidence.Select(e => e.Found))}; the default store directory is now {storeDirectory}{defaultHolds}. " +
            $"Neither location was opened or changed. Set {setting} to {former} to keep the store an earlier version used, or to {storeDirectory} to use the default location{restore}");
    }

    private void OpenNative(bool recoverStartup = true)
    {
        // A store opened again holds nothing: its holds were in the closed handle's memory, and no build runs over it.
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
            // A swap's own reopen is checked once the swap publishes; until then the handle is not the checked one. The
            // check reads, and can fail, so it comes before the rewind to genesis below, which removes the entity
            // history: an open that fails there does not rewind. The rewind would change its answer only for an install
            // of the genesis block itself, which a genesis store found later need not be. The rewind writes the head, the
            // history's removal and the history-tracking stamp (which the next step would write for a genesis store) in
            // one batch, after every read it needs: a read that fails writes none of them, and so does a write that fails
            // while the production database's batch is filled; a batch that writes each change at once keeps the writes
            // before it (WriteGathered). A later step that fails, such as this open's next read of the stamp, leaves
            // the whole rewind and its stamp written.
            if (recoverStartup) CheckInstalledStore();
            if (recoverStartup && tag == GenesisHash) WriteHead(0, GenesisHash, clearUnknownHistory: false, stampHistory: true);
            if (recoverStartup) EnsureHistoryTracking(tag);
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

    /// <summary>
    /// Refuses a store past genesis (at block <paramref name="tag"/>) beside an arkiv database that holds nothing at all: a
    /// new or emptied one, as when the node's databases were removed to sync again and a store kept elsewhere was not.
    /// Nothing there says which blocks the store holds, so no import could bring it to the chain's block 1, and every
    /// one would fail. A database that holds anything else (an earlier version's, or one without its head) is left to
    /// <see cref="EnsureHistoryTracking"/> and the first import, which reads the head from the store.
    /// </summary>
    private void RefuseStoreBesideEmptyDatabase(Hash256 tag)
    {
        if (_db.Get(HeadKey) is not null || _db.GetAllKeys().Any()) return;
        throw new InvalidDataException(
            $"Arkiv: the store at {_storeDirectory} is past genesis (its head is block {tag}), but the arkiv database holds nothing: it was created " +
            "anew or emptied while the store was kept, and no import could bring the store to the chain from there. Restore the arkiv database " +
            $"kept with this store, or remove the store directory {_storeDirectory} so that the store is made again from genesis. The store was " +
            $"opened only to read its head and closed again, and no block data was written; {RecoveredBeforeRefusal}");
    }

    // Each refusal of the store directory's contents comes after the recovery of a restore's journal, at a start or at a
    // reopen after a failed swap, which can move or remove the restore's directories and clear its journal in the arkiv
    // database.
    private const string RecoveredBeforeRefusal =
        "a restore's directories beside the store may already have been moved or removed by the recovery of its journal before this check, " +
        "and its journal cleared from the arkiv database";

    /// <summary>
    /// Lets a store be opened, or a new one be created, only where that loses nothing: a directory holding the store's
    /// data file is opened. One holding other entries but no store (a new volume's <c>lost+found</c>, files put there by
    /// mistake, a store whose files were not copied yet) is refused, as a new store would be created among entries that
    /// are not the node's, which a swap would then move and remove with the store, and the arkiv database's progress would
    /// be reset to genesis. A missing or empty one is refused only while the arkiv database records progress or a
    /// restore's directories remain.
    /// </summary>
    private void EnsureStoreCanBeOpened()
    {
        if (HoldsStore(_storeDirectory)) return;
        bool recordedBeyondGenesis = RecordedHeadBeyondGenesis();
        if (Directory.Exists(_storeDirectory) && Directory.EnumerateFileSystemEntries(_storeDirectory).Any())
        {
            string reset = recordedBeyondGenesis ? ", which would also reset the arkiv database's head to genesis and remove its entity history" : string.Empty;
            // An empty directory is refused too while the arkiv database records progress (below).
            string empty = recordedBeyondGenesis
                ? " (an empty directory would be refused too, as the arkiv database records progress)"
                : ", or use an empty directory";
            throw new InvalidDataException(
                $"Arkiv: the store directory {_storeDirectory} holds other entries but no store (no {StoreDataFile}); refusing to create a new store " +
                $"among them{reset}. Restore the store's files there, or set Arkiv.{nameof(IArkivConfig.StoreDirectory)} to the directory that holds " +
                $"them{empty}. No store was opened or created and the entries were left as they are; {RecoveredBeforeRefusal}");
        }

        string? backup = RestoreBackupPathIfSafe(_storeDirectory);
        string? staging = RestoreStagingPathIfSafe(_storeDirectory);
        if (recordedBeyondGenesis || (backup is not null && Directory.Exists(backup)) || (staging is not null && Directory.Exists(staging)))
        {
            throw new InvalidDataException(
                $"Arkiv: the store at {_storeDirectory} is missing, but managed state or a restore artifact remains; " +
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

    private void RecoverRestore()
    {
        _publishedRestorePending = false;
        byte[]? encoded = _db.Get(RestoreKey);
        if (encoded is null)
        {
            // A staging directory is never a live store. It is safe to remove one left by a crash before the journal
            // was persisted; a recorded non-genesis head is rejected by EnsureStoreCanBeOpened below.
            string? abandonedStaging = RestoreStagingPathIfSafe(_storeDirectory);
            if (abandonedStaging is not null && Directory.Exists(abandonedStaging) && Directory.Exists(_storeDirectory)) Directory.Delete(abandonedStaging, recursive: true);
            return;
        }

        if (encoded.Length != 1 || (encoded[0] != RestoreJournalPending && encoded[0] != RestoreJournalPublished))
        {
            throw new InvalidDataException("Arkiv: restore journal has an unsupported format");
        }

        string live = StoreDirectoryPath;
        string backup = Path.GetFullPath(RestoreBackupPath(_storeDirectory));
        string staging = Path.GetFullPath(RestoreStagingPath(_storeDirectory));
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
            // The journal and the backup stay through the directory check, until the store opens at the recorded head
            // (CompletePublishedRestore), which then tries to remove the backup and clears the journal.
            _publishedRestorePending = true;
            return;
        }

        if (!backupExists)
        {
            // No rename has happened yet. Discard only the uncommitted candidate and leave the live store untouched.
            if (!liveExists)
            {
                throw new InvalidDataException(
                    $"Arkiv: restore journal for {live} has neither the live store nor its backup");
            }
            if (stagingExists) Directory.Delete(staging, recursive: true);
            ClearRestoreJournal();
            return;
        }

        // A backup proves that the old store was preserved. If the new directory was already installed, move it back
        // to staging first; the following steps are idempotent if this recovery itself is interrupted.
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

        string backup = Path.GetFullPath(RestoreBackupPath(_storeDirectory));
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

    private static string RestoreBackupPath(string storeDirectory) => NormalizeStoreDirectory(storeDirectory) + RestoreBackupSuffix;

    private static string RestoreStagingPath(string storeDirectory) => NormalizeStoreDirectory(storeDirectory) + RestoreStagingSuffix;

    private static string? RestoreBackupPathIfSafe(string storeDirectory)
    {
        string? live = NormalizeStoreDirectoryIfSafe(storeDirectory);
        return live is null ? null : live + RestoreBackupSuffix;
    }

    private static string? RestoreStagingPathIfSafe(string storeDirectory)
    {
        string? live = NormalizeStoreDirectoryIfSafe(storeDirectory);
        return live is null ? null : live + RestoreStagingSuffix;
    }

    private string StoreDirectoryPath => NormalizeStoreDirectory(_storeDirectory);

    internal string IncomingStoreDirectory => StoreDirectoryPath + ".incoming";

    private static string NormalizeStoreDirectory(string storeDirectory) =>
        NormalizeStoreDirectoryIfSafe(storeDirectory)
            ?? throw new InvalidDataException($"Arkiv: store directory '{storeDirectory}' has no parent for restore staging");

    private static string? NormalizeStoreDirectoryIfSafe(string storeDirectory)
    {
        string full = Path.GetFullPath(storeDirectory);
        string trimmed = Path.TrimEndingDirectorySeparator(full);
        string root = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full)!);
        return string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase) ? null : trimmed;
    }

    /// <summary>
    /// Executes <paramref name="block"/> on the store's head and, when <paramref name="commit"/> is set and its state
    /// root is the header's, applies it: committed, or held until a block builds on it (<see cref="IArkivConfig.HoldHeadBlock"/>).
    /// Throws <see cref="InvalidBlockException"/> for a block Arkiv refuses. The same as <see cref="BeginImport"/> accepted
    /// at once, with nothing run in between.
    /// </summary>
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
    /// Starts the import of <paramref name="block"/>, adopting and publishing nothing of the block itself:
    /// <see cref="ArkivImport.Accept"/> does that once the block has passed the rest of its import, as
    /// <see cref="IArkivConfig.HoldHeadBlock"/> says; disposing the import without it refuses the block. A cached
    /// result answers without executing, except to a committing run whose parent is the store's head. Otherwise a
    /// read-only run executes over the store's committed head only, and a committing run first brings the store to the
    /// block's parent (which can adopt an accepted held ancestor, replay blocks or restore a store copy) and holds the
    /// block there. Throws <see cref="InvalidBlockException"/> for a block Arkiv refuses.
    /// </summary>
    public ArkivImport BeginImport(Block block, bool commit)
    {
        if (block.IsGenesis) return new ArkivImport(this, block, ArkivBlockResult.Genesis(GenesisRoot), held: false);
        RefuseWithdrawals(block);
        lock (_lock)
        {
            ReopenAfterFailedRollback();
            // An older database's entity history is rebuilt only right before a block's intent (AdoptHeld, which
            // certifies it once the block is adopted and recorded) or right after a restored copy (BringHeadTo). Once
            // the recovery below has settled an earlier adoption (recorded, with any checkpoint due, or its intent
            // withdrawn), a cached result or a read-only run skips the rebuild and adopts nothing of this block: it
            // must not fix a cutoff while a header is missing.
            RecoverPending();
            if (TryGetReplayed(block, commit, out ArkivBlockResult replayed)) return new ArkivImport(this, block, replayed, held: false);
            if (!commit) return new ArkivImport(this, block, DryRun(block), held: false);
            return new ArkivImport(this, block, HoldForImport(block).Result, held: true);
        }
    }

    internal static void RefuseWithdrawals(Block block)
    {
        // arkiv-reth refuses any block carrying consensus-layer withdrawals (ArkivPayloadValidator): a withdrawal credits
        // an account outside Arkiv's executor, so GolemDB's balance would never see it. Refused here as there, before
        // anything runs, or the two clients would part ways on such a block.
        if (block.Withdrawals is { Length: > 0 } withdrawals)
        {
            throw new InvalidBlockException(block, $"Arkiv does not support consensus-layer withdrawals; the block carries {withdrawals.Length}");
        }
    }

    /// <summary>
    /// Adopts the block an import held, as <see cref="IArkivConfig.HoldHeadBlock"/> says (committed now, or kept held,
    /// its result beside the store, until a child adopts it). A store opened again since the execution (a restore, an
    /// install) no longer holds it: the block runs again first.
    /// </summary>
    internal void AcceptImport(Block block)
    {
        lock (_lock)
        {
            ReopenAfterFailedRollback();
            RecoverPending();
            if (Head.Hash == block.Hash) return;
            HeldBlock held = HoldForImport(block);
            held.Accepted = true;
            // Kept beside the store, not durably, until a child adopts the block (TryAdopt stages it then).
            if (_config.HoldHeadBlock) _db.PutSpan(Key(ResultPrefix, block.Hash!.Bytes), held.Encoded);
            else AdoptHeld(block.Header, held);
        }
    }

    /// <summary>
    /// The cached result of a block the store has gone past, answered without executing the block again. The block
    /// right above the recorded head is not adopted, so a result cached for it (an adoption the store never took, an
    /// earlier branch's) proves nothing about the store: it is executed, or answered from its live hold. A read-only
    /// run takes any cached result.
    /// </summary>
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

    /// <summary>
    /// A read-only run over the store's committed head. The store moves only forward, so a block on any other parent
    /// is not served by adopting, replaying or restoring toward it: that state is not at hand here, reported as
    /// <see cref="ArkivStatus.NotOnHead"/>, a local unavailability, not a refusal of the block.
    /// </summary>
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
    /// The store's hold of <paramref name="block"/>: the one it still has (an earlier attempt's, refused or failed after
    /// the execution, is not executed again), or a new execution over the block's parent.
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
    /// synced), then the native adoption, then the managed record of it. Every import, replay and adoption of a held
    /// block commits here, so an older database's entity history is rebuilt first, before the intent, from the head the
    /// block commits over, once the block is executed and ready to commit; a call refused before that rebuilds nothing.
    /// The rebuild is certified (its stamp, and the log of what it found) only after the native adoption and its
    /// managed record. An adoption that fails or stops before then certifies nothing: the database stays unstamped and
    /// the rebuild armed (a restart only arms it again), and the next eligible read or change runs it.
    /// </summary>
    private void AdoptHeld(BlockHeader header, HeldBlock held)
    {
        RebuiltEntityHistory? rebuilt = RebuildUnstampedEntityHistory();
        StagePending(header, held.Encoded);
        Adopt(header, held.Result);
        if (rebuilt is { } history) CertifyEntityHistory(history);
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
        // The operator turned history off, so this is Info. The reason is formatted only for a new or earlier cutoff,
        // whether or not Info is enabled.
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
    /// Commits <paramref name="header"/>'s block if the store holds it over its head; false when it does not (this
    /// handle never held it, or an adoption dropped it), with nothing written: the caller executes the block then. A
    /// cached result alone is not a hold, and a hold whose import was not accepted (in progress, or refused) is never
    /// adopted.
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
        // The native head moves before the recorded one: the installed store's block is not reported as the store's
        // from here (InstalledPeerStore), whether or not the adoption is recorded, until a store is checked again.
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

    /// <summary>
    /// The block the store's live native head names (<see cref="NativeHeadHash"/>, not the tag of its persisted commit),
    /// from the store itself. While the store is open it follows blocks that changed nothing, which only its memory
    /// holds; on reopen it can be behind the recorded managed head, which counts such blocks. A head the block tree
    /// knows is recorded.
    /// </summary>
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

        // An older database's entity history is rebuilt only right after a restored copy here, or right before a
        // block's intent (AdoptHeld), which certifies it only once the block is adopted and recorded. A target with an
        // unknown ancestor (above), no usable copy, or no restored copy and no body for the first block to replay
        // (below) is refused with nothing rebuilt. A body missing further up refuses it after the blocks below were
        // adopted, so those adoptions and their rebuild stay.
        bool restored = cursor.Hash != headHash;
        if (restored)
        {
            // A fork below the store's head: GolemDB cannot rewind, so restart from a copy taken on this ancestry.
            if (_logger.IsWarn) _logger.Warn($"Arkiv: block {target.ToString(BlockHeader.Format.Short)} forks below the store's head {headNumber} ({headHash}); restoring a store copy");
            BlockHeader from = RestoreCheckpointOnAncestry(cursor, ancestry);
            CheckUnstampedEntityHistory();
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
        // A held block lives in the store's memory only, so after a restart the canonical child held over the recorded
        // head runs again: expected in hold mode. Anything more (a longer replay, a restore, a head the store did not
        // record, a block off the canonical chain, or any replay with holding off) still warns.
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
            // The store never took the block: the intent is withdrawn. Its result row stays, since an earlier adoption
            // may have archived it (a replay after a restore). A committing run of that block over the recorded head
            // never takes it as its answer (it executes, or adopts its live hold; see TryGetReplayed), but a read-only
            // run can, and so can a committing run once the store's head is no longer the block's parent.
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

    /// <summary>
    /// The block the native head commit is tagged with: what the store's files hold, and so what a copy of them reopens
    /// at. After a block that changed nothing it is older than <see cref="NativeHeadHash"/>, which names that block.
    /// </summary>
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

    /// <summary>
    /// Opens a native build of the block <paramref name="header"/> describes, over the store's head (its parent). Each
    /// call on the session runs under the execution lock, so it never overlaps an import, an adoption, a restore or a
    /// close; an adoption, a reopen or a close of the store ends the session (aborted natively), and its next call
    /// fails locally with <see cref="ArkivStatus.Internal"/>.
    /// </summary>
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

    /// <summary>
    /// Records that block <paramref name="blockHash"/> has local account trie root <paramref name="trieRoot"/>, persisted
    /// at once. The mapping is cached only once written, so a failed write leaves nothing that reads as persisted; and
    /// the write and its caching are one step for every other writer of the map and for a lookup filling the cache from
    /// the database, so two writes of one block's mapping leave the cache with the value written last.
    /// </summary>
    public void MapRoot(Hash256 blockHash, Hash256 trieRoot)
    {
        lock (_stagedLock) WriteRoot(blockHash, trieRoot);
    }

    /// <summary>
    /// Stages that block <paramref name="blockHash"/>, not accepted yet, has local account trie root
    /// <paramref name="trieRoot"/>: persisted only by <see cref="AcceptRoot"/>, dropped by <see cref="DiscardRoot"/> and
    /// by a restart. <see cref="TrieRootOf"/> reads it unless it has a persisted mapping of the block cached. Staging the
    /// block again replaces its mapping.
    /// </summary>
    public void StageRoot(Hash256 blockHash, Hash256 trieRoot)
    {
        lock (_stagedLock) _stagedRoots[blockHash] = trieRoot;
    }

    /// <summary>
    /// Persists the mapping staged for <paramref name="blockHash"/>, as <see cref="MapRoot"/> does; false when none is
    /// staged. The mapping stays staged until it is written, so after a failed write a later call writes it.
    /// </summary>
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

    // Under _stagedLock: written, then cached. The installed store's identity (InstalledPeerStore) then names the root
    // written last for its block, as a start reads it (CheckInstalledStore); it is replaced only while it is still the
    // one read here, so a withdrawal in between (Adopt) stands.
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
    /// The local account trie root of the block <paramref name="blockHash"/> names, if this node processed that block:
    /// a persisted mapping this process has cached, else the staged one, else the written one. Keyed by block hash, not
    /// by GolemDB root: sibling blocks can share a GolemDB root and still have their own trie roots.
    /// </summary>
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
    /// Writes the recorded head in one batch, with, on a rewind, the removal of the entity history above it. Every read
    /// it needs (the scan of the entity archive) comes before the batch opens, so a read that fails writes nothing; a
    /// write that fails is handled as <see cref="WriteGathered"/> says.
    /// </summary>
    /// <param name="stampHistory">
    /// Also writes the history-tracking stamp, read first, when it is missing: the open's rewind to a genesis store, whose
    /// history the stamp then covers from its start, in the rewind's batch, so that a failure there leaves the rewind and
    /// the stamp both unwritten, as <see cref="WriteGathered"/> qualifies it for a write that fails.
    /// </param>
    private void WriteHead(ulong number, Hash256 hash, bool clearUnknownHistory = true, bool stampHistory = false)
    {
        GatheredWrites writes = new();
        WriteHead(writes, number, hash, clearUnknownHistory: clearUnknownHistory);
        if (stampHistory && !HasHistoryStamp()) writes.Set(HistoryTrackingKey, [HistoryTrackingVersion]);
        WriteGathered(writes);
    }

    /// <summary>
    /// Writes <paramref name="writes"/> in one batch. A write that fails while the batch is filled clears it before it is
    /// disposed, so the production database's batch (RocksDB's), which applies its writes when it is disposed, writes
    /// none of them; a batch that writes each change at once (MemDb's, the read-only overlay's) keeps those before it.
    /// </summary>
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

    /// <param name="followed">
    /// A block that must still be on the chain this node follows once every write is prepared, just before the batch
    /// opens (<see cref="InstallStore"/>'s last check); otherwise nothing is written and this throws
    /// <see cref="InvalidOperationException"/>.
    /// </param>
    /// <param name="ensureWanted">
    /// Called after <paramref name="followed"/>'s check, before the batch opens: by throwing, it refuses the publication,
    /// and nothing is written.
    /// </param>
    private void PublishReplacementHead(ulong number, Hash256 hash, Hash256? trieRoot, EntityHistoryRepair historyRepair, string cutoffReason,
        BlockHeader? followed = null, Action? ensureWanted = null)
    {
        ulong? unknownBefore = UnknownEntityHistoryFrom();
        // Every read the publication needs (the scan of the entity archive) runs before its batch opens: a batch some
        // databases give (MemDb's, the read-only overlay's) writes each change at once and cannot drop it, so a read
        // failing inside the batch would leave part of the publication written. A write failing inside the batch on
        // such a database still leaves the ones before it.
        GatheredWrites writes = new();
        ApplyEntityHistoryRepair(writes, historyRepair);
        WriteHead(writes, number, hash, truncateEntityHistory: false);
        // The scan above reads the whole database, so a forkchoice change can land during it: checked after it.
        if (followed is not null) EnsureCanonical(followed);
        ensureWanted?.Invoke();
        // The block's mapping is written, cached and made durable under the lock that every other writer of the map and
        // every lookup filling the cache from the database take (WriteRoot, TrieRootOf), so no other write of a mapping
        // or fill of the cache lands in between. The cache and the store a failure's recovery keeps are settled apart.
        // The cache: once the whole batch is written, its root enters the cache, before the WAL sync; a batch that
        // fails leaves the cache as it was. The store: recovery keeps the one the journal names as the database reads
        // it then (below). The production database's batch (RocksDB's) applies its writes when it is disposed: a
        // failure while it is filled clears it before disposal, so none of it is written, and the WAL sync can still
        // fail after it is applied. A batch that writes each change at once (MemDb's, the read-only overlay's) keeps
        // the writes made before a failure, which can include this root and the journal's published phase, while the
        // cache still holds the old mapping. The lock is taken after the checks above and inside the execution lock;
        // no holder of it takes the execution lock.
        // That value is the one written last, not always the install's. An acceptance of the block, by an import that
        // ran on the store this swap replaces, writes its own mapping over the install's when it comes after this step,
        // and PublishedInstall then reads no install, unless the two roots are equal; one that came before is written
        // over here. The two roots hold the
        // same balances and nonces, read from the same GolemDB state at the block; the imported one also holds the
        // storage the block's system calls wrote, which the install's trie, built from the accounts alone, does not.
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
            // The cache follows the step's outcome, not a comparison of root values: it is set once the batch is
            // written, before the sync. A sync that fails after it leaves the batch written and the journal reading as
            // published, so the failure's recovery keeps the new store and this mapping, which a lookup then reads in
            // place of an older one and of one staged for the block (an import of it not accepted yet), as after a
            // publication that succeeded. A step that fails before this point leaves the cache as it was. The store its
            // recovery keeps is the one the journal names: the old store while the journal reads pending, and the new
            // store once it reads published, as it already can after a failure that comes after the journal's write on
            // a database whose batch writes each change at once. A failure before the root is written leaves the block
            // looked up as before, whatever mapping of it the database already holds, the install's root or another. A
            // failure after it, on a database whose batch writes each change at once, leaves this root written but not
            // cached, whichever store is kept: a cached mapping of the block is still read until it is evicted, and a
            // lookup without one reads a mapping staged for the block first, then this root. The entry is read while
            // the bounded cache keeps it: once it is evicted, a
            // mapping staged for the block is read before the written one again, as after any write of a mapping.
            if (trieRoot is not null) _roots.Set(hash, trieRoot);
            _db.SyncWal();
        }
        _publishedRestorePending = true;
        ReportEntityHistoryCutoff(unknownBefore, historyRepair.UnknownFrom, cutoffReason, warn: _config.EntityHistory);
    }

    /// <summary>
    /// Writes gathered in memory for one batch, so that the reads they come from all succeed before the batch opens.
    /// Used by store swaps, which rewrite at most the entity archive's changed rows, and by the recorded head's writes,
    /// whose largest is a rewind's removal of the entity history above the new head: the batch holds the same writes once
    /// it is filled, so the list is worth its memory.
    /// </summary>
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
