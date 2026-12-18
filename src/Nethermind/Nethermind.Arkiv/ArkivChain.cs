// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Testably.Abstractions;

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
public sealed class ArkivChain : IDisposable
{
    private const string CallHeadOnly = "Arkiv serves state at the chain head only";
    private const byte ResultPrefix = 0x01;
    private const byte RootPrefix = 0x02;
    private const byte EntityIndexPrefix = 0x03;
    private const byte EntityPrefix = 0x04;
    // A root mapping owed by a kept build (StageRootUntilSettled): written before its block can become canonical, gone
    // once the build settles it; read only where no mapping is written for the block.
    private const byte UnsettledRootPrefix = 0x06;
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
    // Block-to-trie-root mappings of blocks not accepted yet (an import before its postchecks, a kept build before its
    // block is canonical), each held by the owner that staged it, in the order they were last staged: read through
    // TrieRootOf, persisted by that owner's AcceptRoot, dropped by that owner's DiscardRoot. Two owners of one block (an
    // import and a build of it, two imports) each keep their own entry, so neither drops or persists the other's. Under
    // _stagedLock, which also covers every write of a mapping with its caching, and every cache fill from the database,
    // so no write of a mapping lands between another's write and caching. A store swap's batch that fails partway on a
    // database that writes each change at once can leave a root written that the cache has not adopted
    // (PublishReplacementHead). Never the execution lock, so a staging or a lookup does not wait for an import.
    private readonly Dictionary<ValueHash256, List<StagedRoot>> _stagedRoots = [];
    private readonly object _stagedLock = new();
    // The owner of mappings staged through the members that take none.
    private readonly object _ownerless = new();
    // The native build sessions open over the store's current head. An adoption, a reopen or a close ends them all
    // (aborted natively), so a session never runs over a head or a store other than its own. Under the execution lock.
    private readonly HashSet<ArkivBuildSession> _builds = [];
    private ulong _handle;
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
            if (_handle != 0) ArkivNative.arkiv_close(_handle);
            _handle = 0;
            throw;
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

    internal void ReportBuildAccounts(ArkivBuildSession build)
    {
        lock (_lock) ArkivNative.BuildReportAccounts(LiveSession(build));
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
        lock (_stagedLock) WriteRoot(blockHash, trieRoot, settles: false);
    }

    /// <summary>
    /// Stages, for <paramref name="owner"/>, that block <paramref name="blockHash"/> has local account trie root
    /// <paramref name="trieRoot"/>: persisted only by <see cref="AcceptRoot(Hash256, object)"/> for the same owner,
    /// dropped by its <see cref="DiscardRoot(Hash256, object)"/> and by a restart. Each owner of a block has its own
    /// mapping: another owner accepting or discarding the block leaves it. <see cref="TrieRootOf"/> reads the mapping
    /// staged last unless it has a persisted mapping of the block cached. For a block not accepted yet; staging the block
    /// again for the same owner replaces its mapping, which is then the one staged last.
    /// </summary>
    public void StageRoot(Hash256 blockHash, Hash256 trieRoot, object owner)
    {
        lock (_stagedLock) Stage(blockHash, new StagedRoot(owner, trieRoot, Unsettled: false));
    }

    /// <summary>
    /// <see cref="StageRoot(Hash256, Hash256, object)"/> for a block that can become canonical before its owner accepts
    /// the mapping (a build <c>testing_commitBlockV1</c> keeps): the mapping is also written, as owed, before it is
    /// staged, and stays written until an owner owing it accepts it, which writes the mapping in its place in the same
    /// batch, or the last owner owing it discards it. So a block made canonical keeps its root though the acceptance then
    /// fails or never comes (a stop): <see cref="TrieRootOf"/> reads an owed mapping where no mapping is written for the
    /// block, in this process and after a restart.
    /// </summary>
    internal void StageRootUntilSettled(Hash256 blockHash, Hash256 trieRoot, object owner)
    {
        lock (_stagedLock)
        {
            _db.PutSpan(Key(UnsettledRootPrefix, blockHash.Bytes), trieRoot.Bytes);
            Stage(blockHash, new StagedRoot(owner, trieRoot, Unsettled: true));
        }
    }

    // Under _stagedLock. An owner staging the block again goes to the end, so its new mapping is the one read.
    private void Stage(Hash256 blockHash, StagedRoot root)
    {
        if (!_stagedRoots.TryGetValue(blockHash, out List<StagedRoot>? staged)) _stagedRoots[blockHash] = staged = [];
        int index = IndexOf(staged, root.Owner);
        if (index >= 0) staged.RemoveAt(index);
        staged.Add(root);
    }

    /// <summary>
    /// <see cref="StageRoot(Hash256, Hash256, object)"/> for the one owner shared by every caller that names none (it
    /// and the overloads of <see cref="AcceptRoot(Hash256)"/> and <see cref="DiscardRoot(Hash256)"/> without an owner).
    /// </summary>
    public void StageRoot(Hash256 blockHash, Hash256 trieRoot) => StageRoot(blockHash, trieRoot, _ownerless);

    /// <summary>
    /// Persists the mapping <paramref name="owner"/> staged for <paramref name="blockHash"/>, as <see cref="MapRoot"/>
    /// does, even when another owner of the block has dropped its own; false when this owner staged none. The mapping
    /// stays staged until it is written, so after a failed write a later call writes it. An owed mapping
    /// (<see cref="StageRootUntilSettled"/>) is forgotten in the same write, though another owner of the block still owes
    /// one: the written mapping is read in its place, and that owner can still accept or discard its own.
    /// </summary>
    public bool AcceptRoot(Hash256 blockHash, object owner)
    {
        lock (_stagedLock)
        {
            if (!_stagedRoots.TryGetValue(blockHash, out List<StagedRoot>? staged)) return false;
            int index = IndexOf(staged, owner);
            if (index < 0) return false;
            // Persisted before the staged entry goes, so the mapping stays readable throughout.
            WriteRoot(blockHash, staged[index].Root, settles: staged[index].Unsettled);
            Unstage(blockHash, staged, index);
            return true;
        }
    }

    /// <summary><see cref="AcceptRoot(Hash256, object)"/> for the owner of the overloads without one.</summary>
    public bool AcceptRoot(Hash256 blockHash) => AcceptRoot(blockHash, _ownerless);

    /// <summary>
    /// Drops the mapping <paramref name="owner"/> staged for <paramref name="blockHash"/>; another owner's, and a
    /// persisted one, stay. An owed mapping (<see cref="StageRootUntilSettled"/>) is forgotten first, unless another
    /// owner of the block still owes one. False when this owner staged none.
    /// </summary>
    public bool DiscardRoot(Hash256 blockHash, object owner)
    {
        lock (_stagedLock)
        {
            if (!_stagedRoots.TryGetValue(blockHash, out List<StagedRoot>? staged)) return false;
            int index = IndexOf(staged, owner);
            if (index < 0) return false;
            if (staged[index].Unsettled && staged.Count(static root => root.Unsettled) == 1)
            {
                _db.Set(Key(UnsettledRootPrefix, blockHash.Bytes), null);
            }
            Unstage(blockHash, staged, index);
            return true;
        }
    }

    /// <summary><see cref="DiscardRoot(Hash256, object)"/> for the owner of the overloads without one.</summary>
    public bool DiscardRoot(Hash256 blockHash) => DiscardRoot(blockHash, _ownerless);

    // Under _stagedLock.
    private void Unstage(Hash256 blockHash, List<StagedRoot> staged, int index)
    {
        staged.RemoveAt(index);
        if (staged.Count == 0) _stagedRoots.Remove(blockHash);
    }

    // Under _stagedLock: written, then cached. A mapping that settles an owed one forgets it in the same batch. The
    // installed store's identity (InstalledPeerStore) then names the root written last for its block, as a start reads
    // it (CheckInstalledStore); it is replaced only while it is still the one read here, so a withdrawal in between
    // (Adopt) stands.
    private void WriteRoot(Hash256 blockHash, Hash256 trieRoot, bool settles)
    {
        if (!settles) _db.PutSpan(Key(RootPrefix, blockHash.Bytes), trieRoot.Bytes);
        else
        {
            using IWriteBatch batch = _db.StartWriteBatch();
            try
            {
                batch.PutSpan(Key(RootPrefix, blockHash.Bytes), trieRoot.Bytes);
                batch.Set(Key(UnsettledRootPrefix, blockHash.Bytes), null);
            }
            catch
            {
                batch.Clear();
                throw;
            }
        }
        _roots.Set(blockHash, trieRoot);
        if (_installedStore is { } installed && installed.Hash == blockHash && installed.TrieRoot != trieRoot)
        {
            System.Threading.Interlocked.CompareExchange(ref _installedStore, installed with { TrieRoot = trieRoot }, installed);
        }
    }

    private static int IndexOf(List<StagedRoot> staged, object owner)
    {
        for (int i = 0; i < staged.Count; i++)
        {
            if (ReferenceEquals(staged[i].Owner, owner)) return i;
        }
        return -1;
    }

    private readonly record struct StagedRoot(object Owner, Hash256 Root, bool Unsettled);

    /// <summary>
    /// The local account trie root of the block <paramref name="blockHash"/> names, if this node processed that block:
    /// a persisted mapping this process has cached, else the mapping staged last, else the written one, else an owed
    /// one (<see cref="StageRootUntilSettled"/>). Keyed by block hash, not by GolemDB root: sibling blocks can share a
    /// GolemDB root and still have their own trie roots.
    /// </summary>
    public Hash256? TrieRootOf(Hash256? blockHash)
    {
        if (blockHash is null) return null;
        if (_roots.TryGet(blockHash, out Hash256? cached)) return cached;
        lock (_stagedLock)
        {
            if (_stagedRoots.TryGetValue(blockHash, out List<StagedRoot>? staged)) return staged[^1].Root;
            // Read and cache finalized mappings under the lock used by writes, so no write lands between the two.
            Hash256? root = WrittenRoot(RootPrefix, blockHash);
            if (root is not null)
            {
                _roots.Set(blockHash, root);
                return root;
            }
            return WrittenRoot(UnsettledRootPrefix, blockHash);
        }
    }

    private Hash256? WrittenRoot(byte prefix, Hash256 blockHash) =>
        _db.Get(Key(prefix, blockHash.Bytes)) is { } stored ? new Hash256(stored) : null;

    // ---- entity history -------------------------------------------------------------------------------------------

    private bool HasHistoryStamp() => _db.Get(HistoryTrackingKey) is { Length: 1 } stamp && stamp[0] == HistoryTrackingVersion;

    private void EnsureHistoryTracking(Hash256 nativeTag)
    {
        bool hasStamp = HasHistoryStamp();
        // A native head can lag managed metadata after restart over no-op blocks; a stamped non-genesis managed head
        // proves continuity without requiring the two heads to have the same tag.
        bool missingNonGenesisCoverage = nativeTag != GenesisHash && !RecordedHeadBeyondGenesis();
        bool shouldMarkFromGenesis = nativeTag != GenesisHash && (!hasStamp || missingNonGenesisCoverage);
        if (hasStamp && !missingNonGenesisCoverage) return;
        if (shouldMarkFromGenesis && !hasStamp && !missingNonGenesisCoverage && _config.EntityHistory)
        {
            // Kept before the stamp existed, with a recorded head past genesis and history on: opening only arms the
            // rebuild, and the next eligible read or change runs it (CheckUnstampedEntityHistory). What each cached
            // block result proves is checked against the headers reached by parent hash from the managed head, which
            // the block tree has only once the node runs.
            _unstampedHistoryCheck = true;
            return;
        }

        ulong? unknown = UnknownEntityHistoryFrom();
        bool markFromGenesis = shouldMarkFromGenesis && (unknown is null || unknown.Value > 1);
        using (IWriteBatch batch = _db.StartWriteBatch())
        {
            if (!hasStamp) batch.Set(HistoryTrackingKey, [HistoryTrackingVersion]);
            if (markFromGenesis) batch.Set(UnknownEntityHistoryKey, HeightValue(1));
        }
        if (markFromGenesis)
        {
            // A missing managed head is named first: with it, the setting plays no part. Only a cutoff that startup newly
            // sets or advances to 1 warns; one already at 1 is kept without a message.
            ReportEntityHistoryCutoff(unknown, 1, missingNonGenesisCoverage
                ? "the store is past genesis, but the arkiv database records no head beyond it"
                : $"the arkiv database was written without entity-history tracking (by an earlier version), and with {nameof(IArkivConfig.EntityHistory)} off it is not checked against the cached block results");
        }
    }

    /// <summary>
    /// Rebuilds, once, the archive of a database kept before the history-tracking stamp existed. What that archive holds
    /// is not trusted: an earlier version could leave behind an abandoned branch's snapshots, at heights the recorded
    /// branch never touched. So every entity-history row is removed, and the blocks from the recorded head down to 1, by
    /// the headers reached by parent hash from the managed head, are recorded again from their cached results: those
    /// below the lowest block whose cached result is missing or does not reach its header's state root (below 1, so
    /// none, when a header is missing). History stays unknown from that block. Opening such a database, with a
    /// recorded head past genesis and history on, only arms the rebuild (<see cref="EnsureHistoryTracking"/>); the next
    /// eligible read or change runs it: right before a block's intent (<see cref="AdoptHeld"/>, after the block was
    /// executed), which certifies it only once the block is adopted and recorded; right after a restored copy (in
    /// <see cref="BringHeadTo"/>); or at a registered read admitted by <see cref="TryReadAtCanonical{T}"/>; and again
    /// at each of them until one certifies it. A call that attempts no change, or is refused before it does (no known
    /// ancestry, no usable copy, no restored copy and no body for the first block to replay, a refused block), runs
    /// none; an adoption that fails or stops before it is recorded leaves its rebuild uncertified. The unknown height is
    /// written first, alone, and read back; the stamp follows in its own batch, only when the height reads back as
    /// written, and in an adoption only once the block is recorded. A rebuild interrupted at any point before the stamp
    /// (an I/O failure, a failed adoption, a stop) leaves none: it stays armed in this run, a restart arms it again, and
    /// the next eligible read or change removes the rows again and starts over. One whose height does not read back is
    /// refused (below), with no stamp either. Past entity reads are refused until a rebuild is certified.
    /// <para>
    /// The work: the old history rows are deleted (a scan of their keys), the headers walked and the cached results
    /// there are decoded, their snapshots written, and then the snapshot keys scanned once more to prune the rows at or
    /// above the unknown height and build each entity's index, in one pass. Writes go in batches of at most a few
    /// thousand rows (rows, not bytes); the index pass holds one entity's recorded heights at a time, so its memory
    /// grows with the most often changed entity, besides what each ordered scan of the database holds (an in-memory
    /// database sorts all its keys).
    /// </para>
    /// <para>
    /// What it checks of the database, in three separate steps: it issues null writes for the old history and index
    /// rows one key scan finds, and reads the first of them back (with no such row it proves no deletion, and one old
    /// index row is enough to pass); it compares consecutive keys of the later snapshot scan, for which it requests an
    /// ordered scan (fewer than two snapshot keys prove no order); and it reads back the unknown height before the stamp
    /// is written. A failed check gives one Warn and refuses past entity reads for this instance, with no stamp written;
    /// rows written before it can still be visible. The read-only overlay of <c>Init.DiagnosticMode=ReadOnlyDb</c>,
    /// which keeps every write in memory over the rows on disk, is refused that way before any work. The caller holds
    /// the execution lock.
    /// </para>
    /// </summary>
    private void CheckUnstampedEntityHistory()
    {
        if (RebuildUnstampedEntityHistory() is { } rebuilt) CertifyEntityHistory(rebuilt);
    }

    /// <summary>
    /// What a rebuild found, before it is certified: the recorded head it walked down from, and the lowest block whose
    /// history stays unknown (none when every block from 1 to that head is proven), with whether a header was missing.
    /// </summary>
    private readonly record struct RebuiltEntityHistory(ulong Head, ulong? Unproven, bool HeaderMissing);

    /// <summary>
    /// The rebuild of <see cref="CheckUnstampedEntityHistory"/> up to and including the readback of the unknown height,
    /// with no stamp written: what it found, or null when there is nothing to rebuild or the rebuild was refused.
    /// </summary>
    private RebuiltEntityHistory? RebuildUnstampedEntityHistory()
    {
        if (!_unstampedHistoryCheck) return null;
        if (_db is IReadOnlyDb)
        {
            // Its writes stay in memory over the rows on disk, so a null write removes neither an old row nor an older
            // writer's unknown-history height: nothing rebuilt over it can be certified, whatever keys it holds.
            RefuseHistoryRebuild($"it is the read-only overlay of Init.{nameof(IInitConfig.DiagnosticMode)}={nameof(DiagnosticMode.ReadOnlyDb)}, which keeps every write in memory over the rows on disk");
            return null;
        }

        (ulong head, Hash256 headHash) = Head;
        if (_logger.IsInfo) _logger.Info($"Arkiv: the arkiv database predates entity-history tracking; rebuilding the entity history of blocks 1 to {head} from the cached block results");
        if (RemoveEntityHistory() is { } removed && _db.Get(removed) is not null)
        {
            RefuseHistoryRebuild("a removed row still reads back");
            return null;
        }

        IBlockTree tree = _blockTree.Value;
        BlockHeader? cursor = tree.FindHeader(headHash, BlockTreeLookupOptions.None);
        ulong? unproven = null;
        bool headerMissing = false;
        ulong walked = 0;
        using (BoundedWriteBatch rows = new(_db))
        {
            while (true)
            {
                if (cursor is null)
                {
                    // Nothing below a missing header can be tied to the recorded branch.
                    (unproven, headerMissing) = (1, true);
                    break;
                }
                if (cursor.Number == 0) break;
                if (cursor.Hash is { } hash && TryGetCachedEntities(cursor, hash, out ArkivBlockResult result))
                {
                    // The native side reports each touched entity once per block. Rows at or above the lowest unproven
                    // block, which the walk finds last, are removed again when the indexes are built.
                    foreach (ArkivEntitySnapshot entity in result.Entities) rows.Set(EntityKey(entity.Key, cursor.Number), entity.Json ?? Tombstone);
                }
                else
                {
                    unproven = cursor.Number;
                }
                if (++walked % 100_000 == 0 && _logger.IsInfo) _logger.Info($"Arkiv: entity history rebuilt from block {head} down to block {cursor.Number}");
                if (cursor.Number == 1) break;
                cursor = ParentHeader(tree, cursor);
            }
        }
        if (!IndexEntityHistory(unproven))
        {
            RefuseHistoryRebuild("its key scan is not in strictly ascending order");
            return null;
        }

        // The height goes first, alone, and is read back before the stamp is written: the stamp certifies only a height
        // that reads back as written. A database that kept an older height would refuse reads the log calls complete,
        // or serve heights whose rows were just removed; then no stamp is written at all, so a stop at any point leaves
        // none, a later start arms the check again, and the next eligible read or change runs it.
        using (IWriteBatch batch = _db.StartWriteBatch())
        {
            batch.Set(UnknownEntityHistoryKey, unproven is { } from ? HeightValue(from) : null);
        }
        ulong? effective = UnknownEntityHistoryFrom();
        if (effective != unproven)
        {
            RefuseHistoryRebuild($"the unknown-history height it wrote does not read back: it wrote {DescribeHeight(unproven)} and reads {DescribeHeight(effective)}");
            return null;
        }
        return new RebuiltEntityHistory(head, unproven, headerMissing);
    }

    /// <summary>
    /// Writes the stamp over a rebuild whose unknown height read back as written, in its own batch, and then logs what
    /// the rebuild found: from here on, a start trusts the stamp and arms no rebuild (while a head past genesis is
    /// recorded).
    /// </summary>
    private void CertifyEntityHistory(RebuiltEntityHistory rebuilt)
    {
        using (IWriteBatch batch = _db.StartWriteBatch())
        {
            batch.Set(HistoryTrackingKey, [HistoryTrackingVersion]);
        }
        _unstampedHistoryCheck = false;
        if (rebuilt.Unproven is { } gap)
        {
            ReportEntityHistoryCutoff(null, gap, rebuilt.HeaderMissing
                ? "the arkiv database predates entity-history tracking, and a header between its recorded head and genesis is missing"
                : $"the arkiv database predates entity-history tracking, and block {gap}'s cached result is missing or does not reach its header's state root");
        }
        else if (_logger.IsInfo)
        {
            _logger.Info($"Arkiv: the entity history of blocks 1 to {rebuilt.Head} is complete: rebuilt from cached results that each reach their header's state root");
        }
    }

    /// <summary>
    /// Ends a rebuild the database cannot support without the stamp: nothing claims the archive complete, and past
    /// entity reads stay refused for this instance. A later start arms the rebuild again, and the next eligible read
    /// or change tries it.
    /// </summary>
    private void RefuseHistoryRebuild(string reason)
    {
        _historyRebuildRefused = true;
        _unstampedHistoryCheck = false;
        if (_logger.IsWarn) _logger.Warn($"Arkiv: the entity history of the arkiv database cannot be rebuilt: {reason}. Past arkiv_getEntity and arkiv_debugEntityExists reads answer -32006 while this instance runs. A reopen of the still unstamped database arms another attempt, which the next eligible read or change runs; past reads resume, to the extent certified, only if that attempt passes the rebuild's checks. Reads at the committed head are unaffected by this refusal.");
    }

    private static string DescribeHeight(ulong? height) => height is { } number ? $"block {number}" : "none";

    /// <summary>
    /// Issues a null write for every entity-history row its key scan finds, the indexes and the snapshots; whether the
    /// rows are then gone is up to the database. Returns the first such key, for the caller to read back, if any.
    /// </summary>
    private byte[]? RemoveEntityHistory()
    {
        byte[]? first = null;
        using (BoundedWriteBatch writes = new(_db))
        {
            foreach (byte[] key in KeysInRange(EntityIndexPrefix, EntityPrefix + 1))
            {
                if (key.Length is not (EntityIndexKeyLength or EntityKeyLength)) continue;
                writes.Set(key, null);
                first ??= key;
            }
        }
        return first;
    }

    /// <summary>
    /// Writes each entity's index from its snapshot rows, which key order gives grouped by entity and in block order,
    /// and removes the rows at or above <paramref name="unknownFrom"/>, whose blocks the archive does not cover. False,
    /// with the work left unfinished, when the scan is not in strictly ascending key order.
    /// </summary>
    private bool IndexEntityHistory(ulong? unknownFrom)
    {
        using BoundedWriteBatch writes = new(_db);
        byte[]? entity = null;
        byte[]? previous = null;
        List<ulong> numbers = [];
        foreach (byte[] key in KeysInRange(EntityPrefix, EntityPrefix + 1))
        {
            if (previous is not null && key.AsSpan().SequenceCompareTo(previous) <= 0) return false;
            previous = key;
            if (key.Length != EntityKeyLength) continue;
            ulong number = BinaryPrimitives.ReadUInt64BigEndian(key.AsSpan(1 + Hash256.Size));
            if (number >= unknownFrom)
            {
                writes.Set(key, null);
                continue;
            }
            ReadOnlySpan<byte> owner = key.AsSpan(1, Hash256.Size);
            if (entity is null || !owner.SequenceEqual(entity))
            {
                if (entity is not null) writes.Set(Key(EntityIndexPrefix, entity), EncodeEntityIndex(numbers));
                entity = owner.ToArray();
                numbers.Clear();
            }
            numbers.Add(number);
        }
        if (entity is not null) writes.Set(Key(EntityIndexPrefix, entity), EncodeEntityIndex(numbers));
        return true;
    }

    /// <summary>
    /// The keys whose first byte is from <paramref name="first"/> up to, not including, <paramref name="end"/>: through a
    /// range view where the database has one, otherwise by requesting all its keys in order. The order is the
    /// database's; a caller that relies on it checks it.
    /// </summary>
    private IEnumerable<byte[]> KeysInRange(byte first, int end)
    {
        if (_db is ISortedKeyValueStore sorted)
        {
            using ISortedView view = sorted.GetViewBetween([first], [(byte)end]);
            while (view.MoveNext()) yield return view.CurrentKey.ToArray();
            yield break;
        }
        foreach (byte[] key in _db.GetAllKeys(ordered: true))
        {
            if (key.Length > 0 && key[0] >= first && key[0] < end) yield return key;
        }
    }

    /// <summary>Writes through batches of at most a few thousand rows, so that a long rebuild does not hold all its writes at once.</summary>
    private sealed class BoundedWriteBatch(IDb db) : IDisposable
    {
        private const int MaxRows = 4096;
        private IWriteBatch _batch = db.StartWriteBatch();
        private int _rows;

        public void Set(ReadOnlySpan<byte> key, byte[]? value)
        {
            _batch.Set(key, value);
            if (++_rows < MaxRows) return;
            _batch.Dispose();
            _batch = db.StartWriteBatch();
            _rows = 0;
        }

        public void Dispose() => _batch.Dispose();
    }

    private EntityHistoryRepair BuildEntityHistoryRepair(Hash256 previousManagedHash, BlockHeader actualHead, IBlockTree tree)
    {
        ulong? previousUnknown = UnknownEntityHistoryFrom();
        BlockHeader? previousManaged = tree.FindHeader(previousManagedHash, BlockTreeLookupOptions.None);
        BlockHeader? common = previousManaged is null ? null : FindCommonAncestor(tree, previousManaged, actualHead);
        if (common is null)
        {
            return new EntityHistoryRepair(0, [], EarliestUnknown(previousUnknown, 1));
        }

        ulong? preservedUnknown = previousUnknown is { } previousNumber && previousNumber <= common.Number
            ? previousNumber
            : null;
        if (!_config.EntityHistory)
        {
            ulong? disabledUnknown = actualHead.Number > common.Number
                ? EarliestUnknown(preservedUnknown, NextHeight(common.Number))
                : preservedUnknown;
            return new EntityHistoryRepair(common.Number, [], disabledUnknown);
        }

        List<BlockHeader>? path = RestorePath(tree, common, actualHead);
        if (path is null)
        {
            return new EntityHistoryRepair(common.Number, [], EarliestUnknown(preservedUnknown, NextHeight(common.Number)));
        }

        List<(ulong Number, ArkivEntitySnapshot[] Entities)> suffix = [];
        ulong? missing = null;
        foreach (BlockHeader block in path)
        {
            if (block.Hash is not { } hash || !TryGetCachedEntities(block, hash, out ArkivBlockResult result))
            {
                missing = block.Number;
                break;
            }
            suffix.Add((block.Number, result.Entities));
        }

        ulong? unknown = missing is { } missingNumber
            ? EarliestUnknown(preservedUnknown, missingNumber)
            : preservedUnknown;
        return new EntityHistoryRepair(common.Number, suffix, unknown);
    }

    private EntityHistoryRepair BuildInstalledEntityHistoryCoverage((ulong Number, Hash256 Hash) previousManaged, BlockHeader incoming)
    {
        ulong? previousUnknown = UnknownEntityHistoryFrom();
        if (previousManaged.Number == 0)
        {
            ulong? unknownFromGenesis = incoming.Number > 0 ? 1 : previousUnknown is 0 ? 0 : null;
            return new EntityHistoryRepair(0, [], unknownFromGenesis);
        }

        IBlockTree tree = _blockTree.Value;
        BlockHeader? previousManagedHeader = tree.FindHeader(previousManaged.Hash, BlockTreeLookupOptions.None);
        BlockHeader? common = previousManagedHeader is null ? null : FindCommonAncestor(tree, previousManagedHeader, incoming);
        if (common is null)
        {
            return new EntityHistoryRepair(0, [], EarliestUnknown(previousUnknown, 1));
        }

        ulong? preservedUnknown = previousUnknown is { } previousNumber && previousNumber <= common.Number
            ? previousNumber
            : null;
        ulong? unknown = incoming.Number > common.Number
            ? EarliestUnknown(preservedUnknown, NextHeight(common.Number))
            : preservedUnknown;
        return new EntityHistoryRepair(common.Number, [], unknown);
    }

    private bool TryGetCachedEntities(BlockHeader header, Hash256 hash, out ArkivBlockResult result)
    {
        result = null!;
        if (header.StateRoot is not { } expectedRoot || !TryGetResultBytes(hash, out byte[]? encoded)) return false;
        try
        {
            result = ArkivBlockResult.Decode(encoded);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or IndexOutOfRangeException)
        {
            return false;
        }
        return result.StateRoot == expectedRoot;
    }

    private static BlockHeader? FindCommonAncestor(IBlockTree tree, BlockHeader left, BlockHeader right)
    {
        while (left.Number > right.Number)
        {
            BlockHeader? parent = ParentHeader(tree, left);
            if (parent is null) return null;
            left = parent;
        }
        while (right.Number > left.Number)
        {
            BlockHeader? parent = ParentHeader(tree, right);
            if (parent is null) return null;
            right = parent;
        }
        while (left.Hash != right.Hash)
        {
            BlockHeader? leftParent = ParentHeader(tree, left);
            BlockHeader? rightParent = ParentHeader(tree, right);
            if (leftParent is null || rightParent is null) return null;
            left = leftParent;
            right = rightParent;
        }
        return left;
    }

    private static List<BlockHeader>? RestorePath(IBlockTree tree, BlockHeader common, BlockHeader actualHead)
    {
        if (actualHead.Number < common.Number) return null;
        List<BlockHeader> reverse = [];
        BlockHeader cursor = actualHead;
        while (cursor.Number > common.Number)
        {
            reverse.Add(cursor);
            BlockHeader? parent = ParentHeader(tree, cursor);
            if (parent is null) return null;
            cursor = parent;
        }
        if (cursor.Hash != common.Hash) return null;
        reverse.Reverse();
        return reverse;
    }

    private static BlockHeader? ParentHeader(IBlockTree tree, BlockHeader header) =>
        header.Number == 0 || header.ParentHash is not { } parentHash
            ? null
            : tree.FindHeader(parentHash, BlockTreeLookupOptions.None);

    private static ulong NextHeight(ulong height) => height == ulong.MaxValue ? height : height + 1;

    private static ulong EarliestUnknown(ulong? existing, ulong candidate) =>
        existing is { } value ? Math.Min(value, candidate) : candidate;

    private ulong? UnknownEntityHistoryFrom()
    {
        byte[]? encoded = _db.Get(UnknownEntityHistoryKey);
        if (encoded is null) return null;
        return encoded.Length == sizeof(ulong) ? BinaryPrimitives.ReadUInt64BigEndian(encoded) : 0;
    }

    private void ApplyEntityHistoryRepair(IWriteBatch batch, EntityHistoryRepair repair)
    {
        Dictionary<Hash256, List<(ulong Number, byte[]? Json)>> events = [];
        foreach ((ulong number, ArkivEntitySnapshot[] entities) in repair.Suffix)
        {
            foreach (ArkivEntitySnapshot entity in entities)
            {
                if (!events.TryGetValue(entity.Key, out List<(ulong Number, byte[]? Json)>? snapshots))
                {
                    snapshots = [];
                    events.Add(entity.Key, snapshots);
                }
                if (snapshots.Count > 0 && snapshots[^1].Number == number)
                    snapshots[^1] = (number, entity.Json);
                else
                    snapshots.Add((number, entity.Json));
            }
        }

        foreach (KeyValuePair<byte[], byte[]> entry in _db.GetAll())
        {
            if (entry.Key.Length != 1 + Hash256.Size || entry.Key[0] != EntityIndexPrefix) continue;
            Hash256 entity = new(entry.Key.AsSpan(1));
            int keep = EntityHistoryUpperBound(entry.Value, repair.PreserveThrough);
            if (!events.Remove(entity, out List<(ulong Number, byte[]? Json)>? snapshots) &&
                keep * sizeof(ulong) == entry.Value.Length)
                continue;

            List<ulong> numbers = DecodeEntityIndex(entry.Value[..(keep * sizeof(ulong))]);
            for (int offset = keep * sizeof(ulong); offset < entry.Value.Length; offset += sizeof(ulong))
            {
                ulong number = BinaryPrimitives.ReadUInt64BigEndian(entry.Value.AsSpan(offset));
                batch.Set(EntityKey(entity, number), null);
            }
            if (snapshots is not null)
            {
                foreach ((ulong number, byte[]? json) in snapshots)
                {
                    if (numbers.Count == 0 || numbers[^1] != number) numbers.Add(number);
                    batch.Set(EntityKey(entity, number), json ?? Tombstone);
                }
            }
            batch.Set(entry.Key, numbers.Count == 0 ? null : EncodeEntityIndex(numbers));
        }

        foreach ((Hash256 entity, List<(ulong Number, byte[]? Json)> snapshots) in events)
        {
            List<ulong> numbers = [];
            foreach ((ulong number, byte[]? json) in snapshots)
            {
                numbers.Add(number);
                batch.Set(EntityKey(entity, number), json ?? Tombstone);
            }
            batch.Set(Key(EntityIndexPrefix, entity.Bytes), EncodeEntityIndex(numbers));
        }

        batch.Set(UnknownEntityHistoryKey, repair.UnknownFrom is { } unknown ? HeightValue(unknown) : null);
    }

    private static List<ulong> DecodeEntityIndex(ReadOnlySpan<byte> index)
    {
        if (index.Length % sizeof(ulong) != 0) throw new InvalidDataException("Arkiv: entity history index is malformed");
        List<ulong> numbers = [];
        for (int offset = 0; offset < index.Length; offset += sizeof(ulong))
            numbers.Add(BinaryPrimitives.ReadUInt64BigEndian(index[offset..]));
        return numbers;
    }

    private static byte[] EncodeEntityIndex(IReadOnlyList<ulong> numbers)
    {
        byte[] encoded = new byte[numbers.Count * sizeof(ulong)];
        for (int i = 0; i < numbers.Count; i++) BinaryPrimitives.WriteUInt64BigEndian(encoded.AsSpan(i * sizeof(ulong)), numbers[i]);
        return encoded;
    }

    private static byte[] HeightValue(ulong height)
    {
        byte[] value = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(value, height);
        return value;
    }

    private void RecordEntities(IWriteBatch batch, ulong number, ArkivEntitySnapshot[] entities)
    {
        Span<byte> numberBytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(numberBytes, number);
        foreach (ArkivEntitySnapshot entity in entities)
        {
            byte[] indexKey = Key(EntityIndexPrefix, entity.Key.Bytes);
            byte[] index = _db.Get(indexKey) ?? [];
            int position = EntityHistoryUpperBound(index, number);
            if (position == 0 || BinaryPrimitives.ReadUInt64BigEndian(index.AsSpan((position - 1) * 8)) != number)
            {
                byte[] grown = new byte[index.Length + 8];
                int offset = position * 8;
                index.AsSpan(0, offset).CopyTo(grown);
                numberBytes.CopyTo(grown.AsSpan(offset));
                index.AsSpan(offset).CopyTo(grown.AsSpan(offset + 8));
                batch.Set(indexKey, grown);
            }
            batch.Set(EntityKey(entity.Key, number), entity.Json ?? Tombstone);
        }
    }

    /// <summary>
    /// The entity's <c>arkiv_getEntity</c> JSON as of the end of block <paramref name="number"/>, from the archive this
    /// node keeps. <c>Found</c> is false when no block up to <paramref name="number"/> touched it.
    /// </summary>
    public (bool Found, JsonElement? Entity) EntityAt(Hash256 key, ulong number)
    {
        byte[]? index = _db.Get(Key(EntityIndexPrefix, key.Bytes));
        if (index is null) return (false, null);
        int found = EntityHistoryUpperBound(index, number) - 1;
        if (found < 0) return (false, null);
        ulong touched = BinaryPrimitives.ReadUInt64BigEndian(index.AsSpan(found * 8));
        byte[]? json = _db.Get(EntityKey(key, touched));
        if (json is null || json.AsSpan().SequenceEqual(Tombstone)) return (true, null);
        return (true, JsonDocument.Parse(json).RootElement.Clone());
    }

    internal bool IsEntityHistoryUnavailable(ulong number)
    {
        if (!_config.EntityHistory || _unstampedHistoryCheck || _historyRebuildRefused) return true;
        byte[]? encoded = _db.Get(UnknownEntityHistoryKey);
        if (encoded is null) return false;
        return encoded.Length != sizeof(ulong) || number >= BinaryPrimitives.ReadUInt64BigEndian(encoded);
    }

    // ---- reads ----------------------------------------------------------------------------------------------------

    /// <summary>Reads Arkiv state only while the managed store head is the canonical tip (or its held parent).</summary>
    /// <remarks>
    /// The callback runs under the execution lock and receives the recorded managed height (an explicitly selected native
    /// store can hold another block), which is also returned, read or refused. When the canonical tip is a held block,
    /// that height is its direct parent, whose state the native store still serves. When the managed-head and
    /// pending-marker check admits the read, an armed rebuild of an older database's entity history (armed at opening,
    /// and kept armed by an adoption that fails before its record) runs first, synchronously, and the callback can still
    /// return an error; other callers that need the execution lock wait for it. A read that check refuses rebuilds
    /// nothing, so a block tree that is briefly behind cannot fix a cutoff in the archive. Imports and build
    /// preparations rebuild only right before a block's intent (a commit with holding off, a replayed block, a held
    /// block a child adopts), certifying only once the block is adopted and recorded, and right after a restored copy.
    /// A cached result, a read-only run, a preparation over the current head, and a preparation refused before any
    /// change (no known ancestry, no usable copy, no restored copy and no body for the first block to replay) rebuild
    /// nothing; an adoption that fails before its block is recorded certifies nothing.
    /// <para>
    /// While a failed swap leaves the store closed, an admitted read that needs the native store first tries the
    /// store's reopen again (<see cref="ReopenAfterFailedRollback"/>), before the rebuild, unless a read for a request
    /// or the serving worker failed its try less than <see cref="RollbackRetryInterval"/> before, when it throws that
    /// try's failure: while the reopen still fails, the read throws its error and runs no rebuild. The reopen itself
    /// can still write before a later step of it fails: the recovery of a restore's journal
    /// (<see cref="RecoverAndOpen"/>), the recovery of an unrecorded adoption, and the rewind to a genesis store found
    /// in the store directory, with its history-tracking stamp: a read that fails within the rewind writes none of it,
    /// and so does a write that fails on the production database, whose batch applies only when it is disposed; a batch
    /// that writes each change at once can keep part of it (<see cref="WriteGathered"/>).
    /// Once it reopens the store, the read is admitted again over the
    /// recorded head the reopen's recovery left, which can differ (a genesis store found in the store directory takes it
    /// back to genesis). A read answered from the arkiv database alone does not try the reopen, and runs the rebuild
    /// while the store is closed. A read the store is healthy for is admitted once.
    /// </para>
    /// </remarks>
    /// <param name="read">The read, given the recorded managed height.</param>
    /// <param name="needsStore">
    /// Whether the read uses the native store, unless it reads <paramref name="historicalBlock"/> below the recorded
    /// managed height; false for a read that never does.
    /// </param>
    /// <param name="historicalBlock">
    /// The block a read answers from the arkiv database's entity history alone when it is below the recorded managed
    /// height (a past entity); null for a read that has none.
    /// </param>
    internal (bool Available, ulong Committed, T Result) TryReadAtCanonical<T>(Func<ulong, T> read, bool needsStore = false, ulong? historicalBlock = null)
    {
        lock (_lock)
        {
            (ulong committedNumber, Hash256 committedHash) = Head;
            if (!IsCanonicalView(committedNumber, committedHash)) return (false, committedNumber, default!);
            if (_failedRollback is not null && needsStore && (historicalBlock is not { } past || past >= committedNumber))
            {
                ReopenAfterFailedRollback(paced: true);
                (committedNumber, committedHash) = Head;
                if (!IsCanonicalView(committedNumber, committedHash)) return (false, committedNumber, default!);
            }
            CheckUnstampedEntityHistory();
            return (true, committedNumber, read(committedNumber));
        }
    }

    /// <summary>
    /// Whether the managed head is the canonical tip, or the parent of a canonical tip that is held over it, with no
    /// adoption pending. The caller holds the execution lock.
    /// </summary>
    private bool IsCanonicalView(ulong committedNumber, Hash256 committedHash) => IsCanonicalView(_blockTree.Value.Head, committedNumber, committedHash);

    /// <summary>
    /// <see cref="IsCanonicalView(ulong, Hash256)"/> against <paramref name="canonical"/>, the canonical tip the caller read.
    /// </summary>
    private bool IsCanonicalView(Block? canonical, ulong committedNumber, Hash256 committedHash)
    {
        bool matchesCanonical = canonical?.Hash is { } canonicalHash &&
            ((canonical.Number == committedNumber && canonicalHash == committedHash) || IsHeldChild(canonical, committedNumber, committedHash));
        return matchesCanonical && !AdoptionUnrecorded();
    }

    /// <summary>
    /// Whether the native store may hold a block whose adoption the arkiv database has not recorded yet: native adoption
    /// can precede managed publication, and the marker is written before the native change, so it can also be there
    /// while the store still holds the managed head. Until recovery resolves the marker (it records the adoption the
    /// store took, or withdraws the intent the store never took) it blocks the registered <c>arkiv_*</c> state reads
    /// (<see cref="TryReadAtCanonical{T}"/>, after their parameters are checked), every <see cref="Rpc"/> call, and
    /// making a new served copy. Copies made earlier can still be served, and <c>arkiv_getBlockTiming</c> reads the
    /// canonical header. <see cref="Call"/> refuses on its own native head check. <see cref="Account"/> is not guarded:
    /// it names no block, and reads the native store under the execution lock. The caller holds the execution lock.
    /// </summary>
    private bool AdoptionUnrecorded() => _db.Get(PendingKey) is not null;

    private bool IsHeldChild(Block canonical, ulong committedNumber, Hash256 committedHash) =>
        _config.HoldHeadBlock && canonical.Number > committedNumber && canonical.Number - committedNumber == 1 && canonical.ParentHash == committedHash;

    /// <summary>An <c>arkiv_*</c> method answered natively at the store's head; the JSON holds <c>result</c> or <c>error</c>.</summary>
    /// <remarks>
    /// Reads and calls take the execution lock: a commit invalidates every view over the head it replaces, so a read
    /// racing one fails with <c>HandleInvalid</c> (and a call's speculative branch with it). A call at the exact
    /// canonical child held over the head carries that child's hash and still reads the preserved committed state.
    /// While an adoption is unrecorded the store may hold a block the managed head does not name, so every method is
    /// refused with <c>-32006</c> until recovery resolves the marker, recording the adoption or withdrawing the intent.
    /// For valid parameters of the registered state methods the error names the same requested and latest blocks as
    /// their refusal: the block the parameters ask for (the managed head when no supported block can be read from them)
    /// and the managed head as latest. Unlike the registered methods, it does not first reject invalid parameters, and
    /// it refuses <c>arkiv_getBlockTiming</c> too.
    /// </remarks>
    public JsonElement Rpc(string method, string parametersJson)
    {
        byte[] response;
        lock (_lock)
        {
            ReopenAfterFailedRollback(paced: true);
            ulong committed = Head.Number;
            if (AdoptionUnrecorded())
            {
                // Reported as the registered method reports it: the block the parameters ask for, the head when none.
                ulong requested = ArkivRpcModule.RequestedBlock(method, parametersJson) ?? committed;
                string message = $"block {requested} is unavailable: state for this block is not retained";
                return JsonSerializer.SerializeToElement(new { error = new { code = -32006, message, data = new { requested, latest = committed, message } } });
            }
            response = ArkivNative.Rpc(_handle, method, parametersJson, committed);
        }
        return JsonDocument.Parse(response).RootElement.Clone();
    }

    /// <summary>A non-committing call at the native store's current head or its live held child.</summary>
    public JsonElement Call(BlockHeader header, object request)
    {
        Hash256? heldBlockHash;
        lock (_lock) heldBlockHash = ValidateCallHead(header);
        byte[] payload = SerializeCallRequest(request, heldBlockHash);

        byte[] response;
        lock (_lock)
        {
            ReopenAfterFailedRollback(paced: true);
            if (!Equals(heldBlockHash, ValidateCallHead(header)))
            {
                throw CallHeadError(header, Head.Number, Head.Hash);
            }
            Hash256 expectedNativeHead = Head.Hash;
            byte[] nativeHead = ArkivNative.Head(_handle);
            if (nativeHead.Length < sizeof(ulong) + Hash256.Size ||
                !nativeHead.AsSpan(sizeof(ulong), Hash256.Size).SequenceEqual(expectedNativeHead.Bytes))
            {
                throw NativeHeadError(expectedNativeHead);
            }
            if (heldBlockHash is not null) HoldAgain(heldBlockHash);
            response = ArkivNative.Call(_handle, payload);
        }
        return JsonDocument.Parse(response).RootElement.Clone();
    }

    private Hash256? ValidateCallHead(BlockHeader header)
    {
        (ulong committedNumber, Hash256 committedHash) = Head;
        BlockHeader? canonical = _blockTree.Value.Head?.Header;
        if (canonical is null)
        {
            if (header.Hash is not { } requestedHash || requestedHash != committedHash)
            {
                throw CallHeadError(header, committedNumber, committedHash);
            }
            return null;
        }

        if (canonical.Hash is not { } canonicalHash)
        {
            throw new ArkivNativeException(ArkivStatus.Internal, $"{CallHeadOnly}. The canonical head has no recorded hash.");
        }
        // Number is the call's execution-environment override; hash and parent identify the managed block state. A
        // changed number clears ParentHash in BlockOverride.ApplyTo because EIP-2935 would otherwise use the wrong slot.
        bool parentMatchesCanonical = header.ParentHash == canonical.ParentHash ||
            (header.Number != canonical.Number && header.ParentHash is null);
        if (header.Hash is not { } requestedCanonicalHash ||
            requestedCanonicalHash != canonicalHash ||
            !parentMatchesCanonical)
        {
            throw CallHeadError(header, canonical.Number, canonicalHash);
        }

        if (canonical.Number == committedNumber && canonicalHash == committedHash) return null;
        if (_config.HoldHeadBlock && canonical.Number == committedNumber + 1 && canonical.ParentHash == committedHash)
        {
            return canonicalHash;
        }
        throw CallHeadError(header, committedNumber, committedHash);
    }

    /// <summary>
    /// Holds the canonical child over the store's head again when the store no longer does: native holds live in
    /// memory, so after the store was opened again (a restart, a restore) the first call at that child executes it once
    /// more over its parent, in hold mode, whatever result is cached for it, and checks its hash, parent and root (the
    /// execution refuses another root). The caller holds the execution lock and has checked that the block is the
    /// canonical tip right over the recorded head, and that the store's head is its parent.
    /// </summary>
    private void HoldAgain(Hash256 blockHash)
    {
        if (_held.ContainsKey(blockHash)) return;
        Block block = _blockTree.Value.FindBlock(blockHash, BlockTreeLookupOptions.None) is { } found && found.Hash == blockHash && found.ParentHash == Head.Hash
            ? found
            : throw new ArkivNativeException(ArkivStatus.Internal, $"{CallHeadOnly}. The held block {blockHash} is not in the block tree over the store's head {Head.Hash}.");
        HeldBlock held;
        try
        {
            held = HoldOnHead(block);
        }
        catch (InvalidBlockException e)
        {
            throw new ArkivNativeException(ArkivStatus.Internal, $"{CallHeadOnly}. The held block {block.ToString(Block.Format.Short)} did not execute again over its parent: {e.Message}");
        }
        // The canonical tip: its import was accepted before the store was opened again.
        held.Accepted = true;
        _db.PutSpan(Key(ResultPrefix, blockHash.Bytes), held.Encoded);
        if (_logger.IsInfo) _logger.Info($"Arkiv: block {block.ToString(Block.Format.Short)}, the canonical tip over the store's head, held again for a call after the store was opened again");
    }

    private static byte[] SerializeCallRequest(object request, Hash256? heldBlockHash)
    {
        if (heldBlockHash is null) return JsonSerializer.SerializeToUtf8Bytes(request);
        JsonObject requestJson = JsonSerializer.SerializeToNode(request)?.AsObject()
            ?? throw new InvalidOperationException("Arkiv call request must be a JSON object");
        requestJson["heldBlockHash"] = heldBlockHash.ToString();
        return JsonSerializer.SerializeToUtf8Bytes(requestJson);
    }

    private static ArkivNativeException CallHeadError(BlockHeader header, ulong number, Hash256 hash) =>
        new(ArkivStatus.BadInput, $"{CallHeadOnly}: requested {header.ToString(BlockHeader.Format.FullHashAndNumber)}, head {number} ({hash})");

    private static ArkivNativeException NativeHeadError(Hash256 expected) =>
        new(ArkivStatus.Internal, $"{CallHeadOnly}. The native store head does not match the expected state head {expected}.");

    /// <summary>An account at the store's head, as GolemDB holds it.</summary>
    /// <remarks>
    /// It names no block, so it is not refused while an adoption is unrecorded: it then answers from the block the store
    /// holds, which can be one past <see cref="Head"/>.
    /// </remarks>
    public (bool Exists, UInt256 Balance, ulong Nonce) Account(Address address)
    {
        byte[] bytes;
        lock (_lock)
        {
            ReopenAfterFailedRollback(paced: true);
            bytes = ArkivNative.Account(_handle, address.Bytes);
        }
        return (bytes[0] != 0, new UInt256(bytes.AsSpan(1, 32), isBigEndian: true), BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(33)));
    }

    // ---- store copies ---------------------------------------------------------------------------------------------

    private string CheckpointRoot => StoreDirectoryPath + ".checkpoints";

    private void MaybeCheckpoint(ulong number, Hash256 hash)
    {
        ulong interval = _config.CheckpointInterval;
        if (interval == 0 || number % interval != 0) return;
        try
        {
            Checkpoint(number, hash);
        }
        catch (Exception e)
        {
            // A copy is a recovery aid; the block is committed either way, and a failed copy must not fail it.
            if (_logger.IsError) _logger.Error($"Arkiv: store copy at block {number} ({hash.ToShortString()}) failed", e);
        }
    }

    private void Checkpoint(ulong number, Hash256 hash)
    {
        string target = Path.Combine(CheckpointRoot, $"{number:D12}-{hash}");
        // Under the execution lock no commit runs, so the store's files stay those of its last durable commit while they
        // are copied: this block's or, after blocks that changed nothing, an earlier block's with the same state root,
        // which a restore validates and takes as the block the copy holds. A copy already under the name (made before a
        // restore that could not use it, and now replayed) gives way to the new one once that is complete.
        RetainCheckpointsAfterStop(number, hash);
        CopyStore(CheckpointRoot, target, replace: true);
        RetainCheckpoints(number, hash, target);
        if (_logger.IsInfo) _logger.Info($"Arkiv: store copy at block {number} ({hash.ToShortString()})");
    }

    /// <summary>
    /// Keeps two copies, at different heights, for a reorg to restore: the new one at <paramref name="number"/>, and the
    /// newest one below it should a reorg reach behind the new one. Of several there at one height (one per branch), the
    /// one on the new copy's ancestry is kept, else the one with the greatest name. The others go, those at the new
    /// copy's height or above included (the branches the node left); only names the node gives its copies are touched.
    /// This runs once the new copy has its name, so a stop just before it leaves a third completed copy, which the next
    /// copy's <see cref="RetainCheckpointsAfterStop"/> removes.
    /// </summary>
    private void RetainCheckpoints(ulong number, Hash256 hash, string kept)
    {
        List<(ulong Number, string Directory)> completed = CompletedCheckpoints(except: kept);
        string? older = null;
        if (completed.Where(c => c.Number < number).Select(c => (ulong?)c.Number).Max() is { } height)
        {
            List<string> atHeight = [.. completed.Where(c => c.Number == height).Select(c => c.Directory).Order(StringComparer.Ordinal)];
            older = atHeight[^1];
            if (atHeight.Count > 1)
            {
                // Walks the new copy's ancestry down to that height: only when the choice needs it.
                IBlockTree tree = _blockTree.Value;
                BlockHeader? ancestor = tree.FindHeader(hash, BlockTreeLookupOptions.None) is { } header ? FindAncestor(tree, header, height) : null;
                older = atHeight.Find(d => Path.GetFileName(d) == $"{height:D12}-{ancestor?.Hash}") ?? older;
            }
        }

        foreach ((_, string directory) in completed)
        {
            if (directory != older) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// Before a new checkpoint copy at <paramref name="number"/> (<paramref name="hash"/>), removes the completed copies
    /// beyond the two kept that a stop between a copy taking its name and <see cref="RetainCheckpoints"/> left, which
    /// would take the space the new copy is checked against: that rotation runs again, for the newest copy left. That is
    /// the highest one on the new copy's ancestry or, with none there, the highest with the greatest name.
    /// </summary>
    private void RetainCheckpointsAfterStop(ulong number, Hash256 hash)
    {
        if (!Directory.Exists(CheckpointRoot)) return;
        List<(ulong Number, string Directory)> completed = CompletedCheckpoints(except: null);
        if (completed.Count <= 2) return;

        // Highest first and, at one height, greatest name first. Walks the new copy's ancestry down: only after a stop.
        completed.Sort((a, b) => a.Number != b.Number ? b.Number.CompareTo(a.Number) : StringComparer.Ordinal.Compare(b.Directory, a.Directory));
        (ulong Number, string Directory) newest = completed[0];
        IBlockTree tree = _blockTree.Value;
        BlockHeader? ancestor = tree.FindHeader(hash, BlockTreeLookupOptions.None);
        foreach ((ulong height, string directory) in completed)
        {
            if (height > number) continue;
            ancestor = ancestor is null ? null : FindAncestor(tree, ancestor, height);
            if (ancestor is null) break;
            if (Path.GetFileName(directory) != $"{height:D12}-{ancestor.Hash}") continue;
            newest = (height, directory);
            break;
        }

        if (_logger.IsInfo)
            _logger.Info($"Arkiv: {completed.Count} completed store copies were left by a stop; keeping the one at block {newest.Number} and the newest below it");
        RetainCheckpoints(newest.Number, CopyHash(newest.Directory), newest.Directory);
    }

    /// <summary>The completed checkpoint copies, with their heights, but the one in <paramref name="except"/>.</summary>
    private List<(ulong Number, string Directory)> CompletedCheckpoints(string? except)
    {
        List<(ulong Number, string Directory)> completed = [];
        foreach (string directory in Directory.GetDirectories(CheckpointRoot))
        {
            if (directory == except || !IsCopyGeneration(directory, out bool staging) || staging) continue;
            completed.Add((ulong.Parse(Path.GetFileName(directory.AsSpan())[..12]), directory));
        }
        return completed;
    }

    /// <summary>The block hash in the name of the copy in <paramref name="directory"/>.</summary>
    private static Hash256 CopyHash(string directory) => new(Path.GetFileName(directory)[(12 + 1)..]);

    /// <summary>
    /// At a start, removes the store copies a stopped process left unfinished beside the checkpoints and, with
    /// <see cref="IArkivConfig.ServeState"/> off, every served copy with its label (a new one a stop left before it took
    /// its place included) and unfinished copy. Only the names the node gives its copies are touched (the restore's
    /// staging and backup are not copies): other entries stay, and the served directory goes only once empty. A failure
    /// is logged, and the start goes on.
    /// </summary>
    private void SweepCopies()
    {
        try
        {
            if (Directory.Exists(CheckpointRoot))
            {
                foreach (string directory in Directory.GetDirectories(CheckpointRoot))
                {
                    if (IsCopyGeneration(directory, out bool staging) && staging) Directory.Delete(directory, recursive: true);
                }
            }
            if (_config.ServeState || !Directory.Exists(ServedRoot)) return;
            foreach (string directory in Directory.GetDirectories(ServedRoot))
            {
                if (IsCopyGeneration(directory, out _)) Directory.Delete(directory, recursive: true);
            }
            foreach (string file in Directory.GetFiles(ServedRoot))
            {
                if (LabelledCopy(file, out _) is not null) File.Delete(file);
            }
            if (!Directory.EnumerateFileSystemEntries(ServedRoot).Any()) Directory.Delete(ServedRoot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (_logger.IsWarn) _logger.Warn($"Arkiv: could not remove the node's unfinished or unserved store copies: {e.Message}");
        }
    }

    /// <summary>
    /// Restores the newest usable store copy on the new branch's ancestry. A copy that is too large for the free space
    /// beside the store is skipped without copying (the check reserves nothing), and one that cannot be read or fails
    /// validation is skipped too: an older copy may serve. A failure to write the staging copy is the node's own and ends
    /// the restore. So does a failed open of the staged copy (other than invalid data) after which a test file cannot be
    /// created, written and flushed in a staged directory, or the staging cannot be listed; any other failed open,
    /// whatever its cause, counts as the copy's. A staging copy that could not be removed after a failure (the removal is
    /// attempted and its failure logged) ends the restore too.
    /// When no copy is restored, the error is that of the last copy that could not be read, prepared or validated, even
    /// when older ones were then skipped for space; only when every copy was skipped for space is it the space the
    /// smallest needs.
    /// </summary>
    private BlockHeader RestoreCheckpointOnAncestry(BlockHeader forkCursor, List<BlockHeader> ancestry)
    {
        IBlockTree tree = _blockTree.Value;
        List<(string Copy, BlockHeader Header)> candidates = CheckpointsOnAncestry(tree, forkCursor, ancestry);
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                "Arkiv: a reorg reaches below the GolemDB store's head and no store copy lies on the new branch. GolemDB cannot rewind; " +
                $"resync the Arkiv store, or restore a backup taken on the new branch. {nameof(IArkivConfig)}.{nameof(IArkivConfig.CheckpointInterval)} " +
                "makes copies for later reorgs.");
        }

        string staging = Path.GetFullPath(RestoreStagingPath(_storeDirectory));
        string stagingParent = Path.GetDirectoryName(staging)!;
        // Refused once the copies on the new branch's ancestry are found, before any of them is sized, staged, opened or
        // swapped in: a backup is an earlier restore's, which only the operator removes, and is never this restore's
        // predecessor (RestoreCheckpoint checks again just before the journal).
        string backup = Path.GetFullPath(RestoreBackupPath(_storeDirectory));
        if (Directory.Exists(backup)) throw new IOException($"Arkiv: restore backup already exists at {backup}");
        // A staging directory left by a stopped restore takes the space the copies below are checked against.
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);

        CheckpointCandidateException? lastFailure = null;
        (long Required, long Available)? smallestShortfall = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            (string copy, BlockHeader header) = candidates[i];
            string next = i + 1 < candidates.Count ? "; trying an older store copy" : string.Empty;
            long required;
            try
            {
                required = StoreBytes(copy);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                lastFailure = new CheckpointCandidateException(copy, e);
                if (_logger.IsWarn) _logger.Warn($"{lastFailure.Message}{next}: {e}");
                continue;
            }

            if (_availableSpace(stagingParent) is { } available && available < required)
            {
                if (smallestShortfall is not { } shortfall || required < shortfall.Required) smallestShortfall = (required, available);
                if (_logger.IsWarn) _logger.Warn($"Arkiv: checkpoint store at {copy} needs {required} bytes, but {stagingParent} has {available} bytes free; skipped without copying{next}");
                continue;
            }

            try
            {
                return RestoreCheckpoint(copy, header, tree);
            }
            catch (CheckpointCandidateException e)
            {
                lastFailure = e;
                // Staging that could not be removed leaves no room to stage another copy.
                bool stagingLeft = Directory.Exists(staging);
                if (_logger.IsWarn) _logger.Warn($"{e.Message}{(stagingLeft ? string.Empty : next)}: {e.InnerException}");
                if (stagingLeft) break;
            }
        }

        // Rethrown with its own stack trace and cause, not one reset here.
        if (lastFailure is not null) ExceptionDispatchInfo.Throw(lastFailure);
        (long smallest, long free) = smallestShortfall!.Value;
        throw new IOException(
            $"Arkiv: no store copy on the new branch's ancestry fits beside the store: the smallest needs {smallest} bytes, but {stagingParent} has {free} bytes free");
    }

    /// <summary>The store copies whose block is on the new branch's ancestry, newest first.</summary>
    private List<(string Copy, BlockHeader Header)> CheckpointsOnAncestry(IBlockTree tree, BlockHeader forkCursor, List<BlockHeader> ancestry)
    {
        List<(string, BlockHeader)> candidates = [];
        if (!Directory.Exists(CheckpointRoot)) return candidates;
        foreach (string copy in Directory.GetDirectories(CheckpointRoot).Where(d => !d.EndsWith(".partial", StringComparison.Ordinal)).OrderByDescending(d => d))
        {
            string[] parts = Path.GetFileName(copy).Split('-', 2);
            if (parts.Length != 2 || !ulong.TryParse(parts[0], out ulong number)) continue;
            Hash256 hash;
            try
            {
                hash = new Hash256(parts[1]);
            }
            catch (Exception e) when (e is FormatException or ArgumentException)
            {
                continue;
            }
            BlockHeader? onAncestry = number <= forkCursor.Number ? FindAncestor(tree, forkCursor, number) : ancestry.Find(h => h.Number == number);
            if (onAncestry is not null && onAncestry.Hash == hash) candidates.Add((copy, onAncestry));
        }
        return candidates;
    }

    private BlockHeader RestoreCheckpoint(string copy, BlockHeader header, IBlockTree tree)
    {
        if (header.Hash is null || header.StateRoot is null)
        {
            throw new InvalidDataException("Arkiv: checkpoint ancestry header has no hash or state root");
        }

        string live = StoreDirectoryPath;
        string backup = Path.GetFullPath(RestoreBackupPath(_storeDirectory));
        string staging = Path.GetFullPath(RestoreStagingPath(_storeDirectory));
        Hash256 previousManagedHash = Head.Hash;

        BlockHeader actualHead = PrepareCheckpointCandidate(copy, header, tree, staging);
        try
        {
            EntityHistoryRepair historyRepair = BuildEntityHistoryRepair(previousManagedHash, actualHead, tree);
            // A leftover backup from a previously published restore is never safe to reinterpret as this restore's
            // predecessor. Reject it before the journal or the live handle changes.
            if (Directory.Exists(backup)) throw new IOException($"Arkiv: restore backup already exists at {backup}");
            PersistRestoreJournal();

            if (_handle != 0) ArkivNative.arkiv_close(_handle);
            _handle = 0;

            try
            {
                Directory.Move(live, backup);
                Directory.Move(staging, live);
                // The candidate was validated before either rename. Open it without startup recovery so no managed
                // metadata changes can precede the publication batch below.
                OpenNative(recoverStartup: false);
                Hash256 reopenedTag = NativeHeadHash(ArkivNative.Head(_handle));
                if (reopenedTag != actualHead.Hash)
                {
                    throw new InvalidDataException($"Arkiv: restored store head changed from {actualHead.Hash} to {reopenedTag}");
                }
                PublishReplacementHead(actualHead.Number, actualHead.Hash!, trieRoot: null, historyRepair: historyRepair,
                    $"restoring the store copy at block {actualHead.Number} could not rebuild every restored block's entity history from cached results");
                CompletePublishedRestore(reopenedTag);
            }
            catch
            {
                ReopenAfterRestoreFailure();
                throw;
            }

            return actualHead;
        }
        catch
        {
            // Failures before publication leave the live handle usable. Swap failures are recovered above; a process
            // stop after a rename leaves the journal for the next process start. A journal written by a write that
            // then failed is undone by its own phase, as the next start would, together with the staging.
            if (_handle != 0) DiscardUnpublishedRestore(staging, backup);
            throw;
        }
    }

    /// <summary>
    /// Removes what a restore that failed before any rename left, the live handle still open: its staging and, when
    /// its journal was written although writing it failed, that journal, by the journal's own pending phase
    /// (<see cref="RecoverRestore"/>, which removes the staging too). Any other journal is left, with the staging, to
    /// the next start. A failure here is logged and never replaces the error that ended the restore.
    /// </summary>
    private void DiscardUnpublishedRestore(string staging, string backup)
    {
        try
        {
            byte[]? journal = _db.Get(RestoreKey);
            if (journal is null) DeleteStaging(staging);
            else if (journal is [RestoreJournalPending] && !Directory.Exists(backup)) RecoverRestore();
        }
        catch (Exception e)
        {
            if (_logger.IsWarn) _logger.Warn($"Arkiv: could not undo the unpublished restore; the node finishes it when it next starts: {e.Message}");
        }
    }

    /// <summary>
    /// Copies <paramref name="copy"/> to <paramref name="staging"/> and validates it. A copy that cannot be read or
    /// fails validation throws <see cref="CheckpointCandidateException"/>; a staging directory that cannot be written
    /// while copying, or a failed open of the staged store after which the staging check fails
    /// (<see cref="StagingRefusesFiles"/>), throws the node's own <see cref="IOException"/>.
    /// Either way the staging is removed; a failure to remove it is logged and never replaces the error that ended the
    /// attempt.
    /// </summary>
    private BlockHeader PrepareCheckpointCandidate(string copy, BlockHeader expected, IBlockTree tree, string staging)
    {
        bool prepared = false;
        try
        {
            // The candidate is copied beside the live directory, so each subsequent Directory.Move is a rename within
            // one filesystem: the live directory is neither a mount point nor a link, as the start refuses both
            // (RefuseUnswappableStoreDirectory). The old live directory remains open and untouched while this copy is
            // completed and checked.
            CopyCandidate(copy, staging);
            try
            {
                BlockHeader actualHead = ValidateCheckpointStore(staging, expected, tree);
                prepared = true;
                return actualHead;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArkivNativeException or ArgumentException or FormatException)
            {
                // Opening the staged store creates its lock files beside its data. When the staging check then fails,
                // listing the staged directories or creating, writing or flushing a test file in one (out of space or
                // inodes, not writable or not listable), the failure is taken as the node's own, as a failed staging
                // write is: the restore ends with a message naming that step and its error, and the open's error as
                // the cause. Invalid data is the copy's without a check. A check that passes does not show why the
                // open failed: a local cause it does not reproduce (descriptor pressure, say) still counts as the
                // copy's, and an older copy is tried.
                if (e is not InvalidDataException && StagingRefusesFiles(staging) is { } refused)
                {
                    throw new IOException(
                        $"Arkiv: the staged copy of the checkpoint store at {copy} could not be opened, and {refused.Failure} ({refused.Error.Message}): {e.Message}", e);
                }
                throw new CheckpointCandidateException(copy, e);
            }
        }
        finally
        {
            if (!prepared) DeleteStaging(staging);
        }
    }

    /// <summary>
    /// The step of the staging check that failed, described, with its error, or null when none did. The check creates a
    /// test file in the staged root (where the store's lock files go), writes 64 KiB to it and flushes it, then lists
    /// the directories under the root and does the same in each. Each test file has a name of its own and is removed as
    /// it is closed; a file already under that name is left alone, and as it says nothing about the directory, the
    /// check then reports none, so the validation error decides. A failure is evidence about its own step only, not
    /// about what made the validation open fail.
    /// </summary>
    private static (string Failure, Exception Error)? StagingRefusesFiles(string staging)
    {
        // Only after a failed validation: the buffer is not worth pooling, and it must not carry stale bytes.
        byte[] contents = new byte[StagingCheckBytes];
        string name = $".arkiv-write-check-{Guid.NewGuid():N}";
        string directory = staging;
        string step = Created;
        IEnumerator<string>? below = null;
        try
        {
            while (true)
            {
                string path = Path.Combine(directory, name);
                step = Created;
                FileStream file;
                try
                {
                    file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.DeleteOnClose);
                }
                catch (IOException) when (File.Exists(path))
                {
                    return null;
                }
                using (file)
                {
                    step = Written;
                    file.Write(contents);
                    step = Flushed;
                    file.Flush(flushToDisk: true);
                }
                step = Listed;
                below ??= Directory.EnumerateDirectories(staging, "*", SearchOption.AllDirectories).GetEnumerator();
                if (!below.MoveNext()) return null;
                directory = below.Current;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (step == Listed ? $"the directories under {staging} could not be listed" : $"a test file could not be {step} in {directory}", e);
        }
        finally
        {
            below?.Dispose();
        }
    }

    private const int StagingCheckBytes = 64 * 1024;
    private const string Created = "created", Written = "written", Flushed = "flushed", Listed = "listed";

    /// <summary>
    /// Copies the store copy <paramref name="copy"/> to <paramref name="staging"/>, telling the two sides apart: a copy
    /// that cannot be read is the candidate's failure (<see cref="CheckpointCandidateException"/>), while a destination
    /// that cannot be created or written, out of space or otherwise, is the node's own and no other copy avoids it.
    /// </summary>
    private static void CopyCandidate(string copy, string staging)
    {
        EnsureOutside(copy, staging);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            CopyCandidateTree(copy, copy, staging, buffer);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <remarks>
    /// On Unix each staged file is created asking for its source's read, write and execute bits (special bits are not
    /// copied), so a copy readable by its owner alone stays so; each staged directory asks for its source's plus its
    /// owner's, so its owner can fill it (the copy, then the store's lock files). The process umask can narrow either.
    /// </remarks>
    private static void CopyCandidateTree(string copy, string from, string to, byte[] buffer)
    {
        string[] files, directories;
        UnixFileMode directoryMode = default;
        try
        {
            files = Directory.GetFiles(from);
            directories = Directory.GetDirectories(from);
            if (!OperatingSystem.IsWindows()) directoryMode = (File.GetUnixFileMode(from) & PermissionBits) | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CheckpointCandidateException(copy, e);
        }

        try
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(to);
            else Directory.CreateDirectory(to, directoryMode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw StagingWriteFailure(copy, to, e);
        }

        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            if (IsLockFile(name)) continue;
            FileStreamOptions staged = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0 };
            FileStream source;
            try
            {
                if (!OperatingSystem.IsWindows()) staged.UnixCreateMode = File.GetUnixFileMode(file) & PermissionBits;
                source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0, FileOptions.SequentialScan);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new CheckpointCandidateException(copy, e);
            }

            using (source)
            {
                string target = Path.Combine(to, name);
                FileStream destination;
                try
                {
                    destination = new FileStream(target, staged);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw StagingWriteFailure(copy, target, e);
                }

                using (destination)
                {
                    while (true)
                    {
                        int read;
                        try
                        {
                            read = source.Read(buffer);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            throw new CheckpointCandidateException(copy, e);
                        }
                        if (read == 0) break;
                        try
                        {
                            destination.Write(buffer, 0, read);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            throw StagingWriteFailure(copy, target, e);
                        }
                    }
                }
            }
        }

        foreach (string directory in directories) CopyCandidateTree(copy, directory, Path.Combine(to, Path.GetFileName(directory)), buffer);
    }

    private const UnixFileMode PermissionBits =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private static IOException StagingWriteFailure(string copy, string target, Exception e) =>
        new($"Arkiv: could not write {target} while staging the checkpoint store at {copy}: {e.Message}", e);

    private BlockHeader ValidateCheckpointStore(string directory, BlockHeader expected, IBlockTree tree)
    {
        ulong candidate = 0;
        try
        {
            byte[] opened = ArkivNative.Open(_genesisJson, directory);
            candidate = BinaryPrimitives.ReadUInt64LittleEndian(opened);
            Hash256 genesisRoot = new(opened.AsSpan(8, Hash256.Size));
            Hash256 genesisHash = new(opened.AsSpan(8 + Hash256.Size, Hash256.Size));
            byte[] head = ArkivNative.Head(candidate);
            Hash256 tag = NativeHeadHash(head);
            Hash256 root = NativeHeadRoot(head);
            if (expected.Hash is null || expected.StateRoot is not { } expectedRoot || root != expectedRoot)
            {
                throw new InvalidDataException(
                    $"Arkiv: checkpoint store at {directory} has head ({tag}) with root {root}, not " +
                    $"block {expected.ToString(BlockHeader.Format.Short)} with root {expected.StateRoot}");
            }
            if (genesisHash != GenesisHash && GenesisHash != Keccak.Zero || genesisRoot != GenesisRoot && GenesisRoot != Keccak.Zero)
            {
                throw new InvalidDataException($"Arkiv: checkpoint store at {directory} belongs to another genesis");
            }
            BlockHeader actual = tree.FindHeader(tag, BlockTreeLookupOptions.None)
                ?? throw new InvalidDataException($"Arkiv: checkpoint store head {tag} is not in the block tree");
            BlockHeader? expectedAncestor = actual.Number <= expected.Number ? FindAncestor(tree, expected, actual.Number) : null;
            if (actual.Hash is not { } actualHash || actualHash != tag || expectedAncestor?.Hash != actualHash || actual.StateRoot != root)
            {
                throw new InvalidDataException($"Arkiv: checkpoint store head {tag} is not the persisted head of checkpoint {expected.Hash}");
            }
            return actual;
        }
        finally
        {
            if (candidate != 0) ArkivNative.arkiv_close(candidate);
        }
    }

    /// <summary>
    /// After a swap failed with the live store closed, recovers it as its journal says and reopens the store
    /// (<see cref="RecoverAndOpen"/>): a pending swap puts the old store back, a published one keeps the new store, and a
    /// journal already cleared leaves the live store as it is. A store directory that no longer holds the store while
    /// the arkiv database records progress is refused there, as at a start. When any of it fails, the store stays closed
    /// and the failure is kept: the first operation that needs the native store tries again
    /// (<see cref="ReopenAfterFailedRollback"/>), later ones as that says, and so does the next start.
    /// </summary>
    private void ReopenAfterRestoreFailure()
    {
        if (_handle != 0)
        {
            ArkivNative.arkiv_close(_handle);
            _handle = 0;
        }

        try
        {
            RecoverAndOpen();
        }
        catch (Exception e)
        {
            _failedRollback = e;
            _failedRetry = null;
            if (_logger.IsError) _logger.Error($"Arkiv: failed to roll back the store swap (a checkpoint restore or a peer copy's install); the store stays closed, and operations that need it try again, reads for requests and the serving worker not within {RollbackRetryInterval.TotalSeconds:0} s of a failed try by either", e);
        }
    }

    /// <summary>
    /// Before an operation uses the native store, tries again the recovery and reopen that failed after a failed swap and
    /// left the store closed (<see cref="ReopenAfterRestoreFailure"/>), with the same steps (<see cref="RecoverAndOpen"/>).
    /// The fault that stopped it, a transient I/O error say, may have cleared; otherwise every operation that needs the
    /// store would fail with a native error that does not say why, until a restart. While it still fails, the store stays
    /// closed and the failure stays kept, and the error thrown names both failures; the serving worker, which has no
    /// caller to throw to, logs it. Operations that need no native store, such as offering a copy already made, do not
    /// try. Under the execution lock.
    /// </summary>
    /// <param name="paced">
    /// For a read for a request and the serving worker: within <see cref="RollbackRetryInterval"/> after a failed try by
    /// one of them, the operation does not try, and throws that try's failure again, saying when they can try again:
    /// the interval is checked only as one of them starts, so the first of them after it tries. The first of them after
    /// the swap's failure always tries, and so does every other operation.
    /// </param>
    private void ReopenAfterFailedRollback(bool paced = false)
    {
        if (_failedRollback is not { } failed) return;
        if (paced && _failedRetry is { } last && RollbackRetryClock.GetElapsedTime(last.At) < RollbackRetryInterval)
        {
            throw new IOException(
                $"Arkiv: the store has been closed since a failed swap could not be rolled back ({failed.Message}); trying the rollback again failed too: {last.Error.Message}; reads for requests and the serving worker can try it again on their next use once {RollbackRetryInterval.TotalSeconds:0} s have passed since that try, other operations each time they need the store", last.Error);
        }
        try
        {
            RecoverAndOpen();
        }
        catch (Exception e)
        {
            if (paced) _failedRetry = (e, RollbackRetryClock.GetTimestamp());
            throw new IOException(
                $"Arkiv: the store has been closed since a failed swap could not be rolled back ({failed.Message}); trying the rollback again failed too: {e.Message}", e);
        }
        _failedRollback = null;
        _failedRetry = null;
        if (_logger.IsInfo) _logger.Info("Arkiv: the store, closed since a failed swap could not be rolled back, was recovered and reopened");
    }

    private static BlockHeader? FindAncestor(IBlockTree tree, BlockHeader from, ulong number)
    {
        BlockHeader? cursor = from;
        while (cursor is not null && cursor.Number > number) cursor = tree.FindHeader(cursor.ParentHash!, BlockTreeLookupOptions.None);
        return cursor;
    }

    /// <summary>
    /// Copies the live store to <paramref name="target"/> in <paramref name="root"/> through a staging sibling. An
    /// unfinished copy left under the staging name is removed and <paramref name="root"/> created first; then, where the
    /// drive reports its free space, a known shortfall stops the copy before any store data is copied. On a failed copy
    /// the staging is removed, and a failure to remove it is logged. The caller holds the execution lock.
    /// </summary>
    /// <param name="replace">
    /// Whether a copy already at <paramref name="target"/> gives way to this one, once this one is complete. A stop
    /// while the old one is removed leaves the name without a usable copy (a restore's validation refuses what is
    /// left) and this one unfinished, which the next start removes.
    /// </param>
    /// <param name="inspect">Checks the complete staged copy before it takes its name; a failure fails the copy.</param>
    private void CopyStore(string root, string target, bool replace = false, Action<string>? inspect = null)
    {
        string staging = target + ".partial";
        EnsureOutside(_storeDirectory, staging);
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(root);
        long required = StoreBytes(_storeDirectory);
        if (_availableSpace(root) is { } available && available < required)
        {
            throw new IOException($"Arkiv: a store copy needs {required} bytes, but {root} has {available} bytes free");
        }

        try
        {
            CopyDirectory(_storeDirectory, staging);
            inspect?.Invoke(staging);
            if (replace && Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);
        }
        catch
        {
            DeleteStaging(staging);
            throw;
        }
    }

    private void DeleteStaging(string staging)
    {
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (_logger.IsWarn) _logger.Warn($"Arkiv: could not remove the unfinished store copy {staging}: {e.Message}");
        }
    }

    /// <summary>The bytes a copy of the store takes: every file but the lock files, which are not copied.</summary>
    private static long StoreBytes(string directory)
    {
        long total = 0;
        foreach (FileInfo file in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if (!IsLockFile(file.Name)) total += file.Length;
        }
        return total;
    }

    private static readonly IFileSystem Disk = new RealFileSystem();

    private static long? AvailableFreeSpace(string directory) =>
        Disk.GetDriveInfos(directory).FirstOrDefault()?.AvailableFreeSpace;

    /// <summary>Copies <paramref name="from"/> to <paramref name="to"/>, which must not be the source or lie inside it.</summary>
    internal static void CopyDirectory(string from, string to)
    {
        EnsureOutside(from, to);
        CopyDirectoryTree(from, to);
    }

    /// <summary>
    /// Refuses a copy destination equal to or inside its source before anything is created: the copy would enumerate
    /// its own output. Both paths are compared with their directory links resolved, so an alias of the source counts as
    /// the source.
    /// </summary>
    private static void EnsureOutside(string source, string destination)
    {
        string relative = Path.GetRelativePath(ResolveLinks(source), ResolveLinks(destination));
        bool outside = Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        if (!outside) throw new IOException($"Arkiv: refusing to copy {source} to {destination}, which is the source itself or lies inside it");
    }

    /// <summary>
    /// The absolute form of <paramref name="path"/> with every link among its existing components replaced by its
    /// target; the components past the deepest existing one are kept as they are.
    /// </summary>
    private static string ResolveLinks(string path, int depth = 0)
    {
        // Gives up past 40 nested link resolutions, the kernel's limit, whether the chain loops or not.
        if (depth > 40) throw new IOException($"Arkiv: too many levels of links in {path}");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string resolved = Path.GetPathRoot(full)!;
        string[] parts = full[resolved.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string next = Path.Combine(resolved, parts[i]);
            FileSystemInfo entry = new DirectoryInfo(next);
            if (!entry.Exists && !File.Exists(next)) return Path.Combine([next, .. parts[(i + 1)..]]);
            // A relative link target is taken from the directory holding the link.
            resolved = entry.LinkTarget is { } target ? ResolveLinks(Path.Combine(resolved, target), depth + 1) : next;
        }
        return resolved;
    }

    private static void CopyDirectoryTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
        {
            // Lock files (MDBX's mdbx.lck, the immutable-data .lock) belong to the running store and hold no data.
            string name = Path.GetFileName(file);
            if (IsLockFile(name)) continue;
            File.Copy(file, Path.Combine(to, name));
        }
        foreach (string dir in Directory.GetDirectories(from)) CopyDirectoryTree(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    private static bool IsLockFile(string name) => name is ".lock" or "mdbx.lck";

    // ---- state sync -----------------------------------------------------------------------------------------------

    private string ServedRoot => StoreDirectoryPath + ".served";
    // Beside each served copy's directory: written once the copy was made from files shown to hold its block, and again
    // whenever it becomes the newest, with the number of that publication (WriteServedLabel).
    private const string ServedLabelSuffix = ".label";
    // A label is written in full under its name with this suffix added, then renamed over the label it replaces.
    private const string ServedLabelPartialSuffix = ServedLabelSuffix + PartialSuffix;
    private readonly object _servedLock = new();
    // The copy published last.
    private ArkivStoreCopy? _served;
    // The copy published before it, kept readable for peers still fetching it; after a reorg it can be at the higher
    // block of the two.
    private ArkivStoreCopy? _servedBefore;
    private bool _servedLoaded;
    // The number of the last publication: the highest in the labels on disk at the first request, then one more for
    // each copy labelled. An attempt that fails while it labels its copy has taken its number too: the numbers only
    // need to grow, and a gap between two of them changes no order.
    private ulong _servedPublication;
    // Where the last copy attempt is charged: the head it was queued at, then the block it copied or tried to copy, or
    // the charge before it again when it was refused off the canonical view.
    private ulong? _lastCopyAttempt;
    // The recorded head and canonical tip the last attempt was refused at for not being the canonical view, if it was.
    private (ulong Number, Hash256 Hash, Hash256? Tip)? _refusedView;
    private Task _copying = Task.CompletedTask;

    /// <summary>
    /// The copy of the store this node serves to peers that state-sync, or null when it has none at
    /// <paramref name="minNumber"/> or later yet. A copy whose block a reorg has taken off the chain this node follows
    /// is not offered.
    /// </summary>
    /// <remarks>
    /// A copy older than an asker can use is replaced by one made at the head in the background, and the asker asks again.
    /// A copy is several gigabytes, so a new one is started at most once every <see cref="IArkivConfig.ServedCopyAge"/>
    /// blocks, whether the last one succeeded or failed, and only one runs at a time: peers asking for ever newer ones, or
    /// asking again after a failure, cannot keep the node copying. An attempt is charged at the head when it is queued.
    /// One the head checks admit is charged instead, as it ends, at the block it copied or tried to copy, which a reorg
    /// can have taken below the queued head, even when the free-space check then refused it: that copies no store data,
    /// though preparing the target can already have removed an unlabelled or unfinished copy under its name and created
    /// the copies' directory. One refused because the recorded head is neither the canonical tip nor the parent of a held
    /// one is not charged, as nothing was tried: the charge before it stays, that recorded head and canonical tip are not
    /// checked again, and a request once either has changed can start one if it passes the other gates (the block asked
    /// for, the interval, no copy running). Any other refusal by the head checks keeps its queued charge. That gate lives
    /// as long as the process: the first serving request after a restart rebuilds it from the labelled copy on disk that
    /// was published last alone, so a failed attempt before the restart does not delay the next.
    /// </remarks>
    public ArkivStoreCopy? ServedCopy(ulong minNumber)
    {
        if (!_config.ServeState) return null;
        lock (_servedLock)
        {
            if (!_servedLoaded)
            {
                LoadServedCopies();
                _servedLoaded = true;
            }
            if (OfferedCopy(minNumber) is { } offered) return offered;

            (ulong head, Hash256 headHash) = Head;
            // A copy is made at the head, so one asked for past it could not serve the asker: neither start nor charge it.
            bool couldServe = head > 0 && minNumber <= head;
            bool intervalPassed = _lastCopyAttempt is not { } last || (head >= last && head - last >= _config.ServedCopyAge);
            if (couldServe && intervalPassed && _copying.IsCompleted && !RefusedAtThisView(head, headHash))
            {
                ulong? charged = _lastCopyAttempt;
                _lastCopyAttempt = head;
                _refusedView = null;
                _copying = Task.Run(() => CopyForServing(minNumber, charged));
            }
            return null;
        }
    }

    /// <summary>
    /// Whether the last attempt was refused off the canonical view at this recorded head and the canonical tip it saw then,
    /// which the same check would refuse again.
    /// </summary>
    private bool RefusedAtThisView(ulong number, Hash256 hash) =>
        _refusedView is { } refused && refused.Number == number && refused.Hash == hash && refused.Tip == _blockTree.Value.Head?.Hash;

    /// <summary>
    /// The newest copy, the one published last, that a peer asking for <paramref name="minNumber"/> can use: at that
    /// block or later, and of a block still on the chain this node follows (<see cref="IsCanonical"/>), which a reorg can
    /// take a copy off. Each of the two copies kept is checked on its own: a reorg can have made the newest one at a lower
    /// block than the one before it, so the newest being too low does not rule out the other. Of two that both qualify,
    /// the newest is offered, as the one the next copy keeps for peers still fetching it. After a start, the two are the
    /// ones the labels on disk say were published last (<see cref="LoadServedCopies"/>).
    /// </summary>
    private ArkivStoreCopy? OfferedCopy(ulong minNumber) =>
        Serves(_served, minNumber) ? _served : Serves(_servedBefore, minNumber) ? _servedBefore : null;

    private bool Serves(ArkivStoreCopy? copy, ulong minNumber) =>
        copy is not null && copy.Number >= minNumber && IsCanonical(copy.Number, copy.Hash);

    private const BlockTreeLookupOptions CanonicalLookup =
        BlockTreeLookupOptions.RequireCanonical | BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing;

    /// <summary>
    /// Whether block <paramref name="number"/> (<paramref name="hash"/>) is on the chain this node follows: the main
    /// chain of its block tree or, at a height where the tree has no main-chain block (a joining node's headers before
    /// it has processed any block), the beacon chain its consensus client selected. Read from the block tree each
    /// time, so a forkchoice change shows at the next call.
    /// </summary>
    internal bool IsCanonical(ulong number, Hash256 hash)
    {
        IBlockTree tree = _blockTree.Value;
        if (tree.FindHeader(hash, CanonicalLookup, number) is { } header && header.Number == number) return true;
        if (tree.FindLevel(number) is not { HasBlockOnMainChain: false } level) return false;
        foreach (BlockInfo info in level.BlockInfos)
        {
            if ((info.Metadata & BlockMetadata.BeaconMainChain) != 0) return info.BlockHash == hash;
        }
        return false;
    }

    /// <param name="minNumber">The block the request asked for at least.</param>
    /// <param name="charged">Where the attempt before this one was charged, which a refusal off the canonical view keeps.</param>
    private void CopyForServing(ulong minNumber, ulong? charged)
    {
        ulong? attempted = null;
        (ulong, Hash256, Hash256?)? refusedView = null;
        // The two copies kept, which only this attempt changes while it runs.
        string? newest, before;
        lock (_servedLock) (newest, before) = (_served?.Directory, _servedBefore?.Directory);
        try
        {
            // Copies a start or the last rotation could not remove, and labels left without their copies, are tried
            // again first, outside the execution lock: a copy is checked against the free space.
            RemoveServedCopiesBut(newest, before);
            string target;
            lock (_lock)
            {
                ReopenAfterFailedRollback(paced: true);
                // The execution lock keeps native writes out while the files are copied; the checks below make sure
                // they hold a block the copy may be offered for, which the copy is then named and labelled after.
                (ulong number, Hash256 hash) = Head;
                if (number < minNumber)
                {
                    // A reorg took the head below the request since it was queued: a copy here could not serve it.
                    if (_logger.IsDebug) _logger.Debug($"Arkiv: not copying the store to serve: its head {number} is below the requested block {minNumber}");
                    return;
                }
                // A copy reopens at the block the store's head commit is tagged with: the recorded head or, after blocks
                // that changed nothing (the native side keeps unchanged blocks in memory only), an earlier block. The
                // copy is named after that block and made only when it is at least the one asked for, on the chain
                // this node follows, at its header's state root, no adoption is unrecorded, and the recorded head is
                // the canonical tip or the parent of a held canonical tip (as for the registered reads). The staged
                // copy is opened before it takes the name, to check that its files hold that block too. These checks
                // admit the copy once, as it starts: a forkchoice change while it is made neither stops nor relabels
                // it, and it is offered only while its block stays on the chain this node follows (OfferedCopy).
                byte[] native = ArkivNative.Head(_handle);
                Hash256 committed = NativeCommittedHash(native);
                Hash256 root = NativeHeadRoot(native);
                BlockHeader? held = _blockTree.Value.FindHeader(committed, BlockTreeLookupOptions.None);
                Block? tip = _blockTree.Value.Head;
                bool adoptionUnrecorded = AdoptionUnrecorded();
                bool offView = !adoptionUnrecorded && !IsCanonicalView(tip, number, hash);
                string? refusal = adoptionUnrecorded ? "the arkiv database has not recorded the block the store adopted yet"
                    : offView ? $"the recorded head {number} ({hash}) is not the canonical tip or the parent of a held canonical tip"
                    : committed != hash && (held is null || held.Number < minNumber || held.Number == 0 || !IsCanonical(held.Number, committed))
                        ? $"its files hold block {committed}, not the recorded head {number} ({hash}), and that is no block at or after the requested {minNumber} on the chain this node follows"
                    : held?.StateRoot != root ? $"its state root is not the one block {held?.Number ?? number} ({committed}) names"
                    : null;
                if (refusal is not null)
                {
                    if (_logger.IsInfo) _logger.Info($"Arkiv: not copying the store to serve: {refusal}");
                    // Only a refusal off the canonical view gives back the charge: nothing was tried, and the same check
                    // refuses again until a block or a forkchoice change moves the recorded head or the canonical tip, so
                    // that view is not checked again. A later request still needs the minimum, the interval and no copy
                    // running. Any other refusal keeps the charge at the head it was queued at.
                    if (offView) refusedView = (number, hash, tip?.Hash);
                    return;
                }
                attempted = held!.Number;
                target = Path.Combine(ServedRoot, $"{held.Number:D12}-{committed}");
                if (!File.Exists(target + ServedLabelSuffix) || !Directory.Exists(target))
                {
                    // A directory without the label file was not shown to hold its block (an earlier build made it, or
                    // the process stopped before labelling it): it is made again. So is a copy whose label stayed when
                    // its directory went (one of the two kept, whose labels the removals above leave): the label alone
                    // does not make a copy, and the new one replaces it below.
                    if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                    CopyStore(ServedRoot, target, inspect: staged => InspectCopy(staged, committed, root));
                }
                // Labelled with the number of this publication, as is a copy already there that becomes the newest again,
                // so that a start finds the copies in the order the rotation below keeps them in.
                WriteServedLabel(target, committed, ++_servedPublication);
            }
            ArkivStoreCopy copy = DescribeCopy(target);
            lock (_servedLock)
            {
                if (_served?.Hash != copy.Hash) _servedBefore = _served;
                _served = copy;
                _lastCopyAttempt = copy.Number;
                // The copy published last and the one published before it stay.
                RemoveServedCopiesBut(_served.Directory, _servedBefore?.Directory);
            }
            if (_logger.IsInfo) _logger.Info($"Arkiv: serving a store copy at block {copy.Number} ({copy.Hash}) to peers that state-sync");
        }
        catch (Exception e)
        {
            // Charged at the block it tried to copy, past the head it was queued at or, after a reorg, below it: the next
            // attempt waits ServedCopyAge blocks from there. Set before this attempt ends, so no request in between starts
            // another. One that failed before it reached the copy keeps the head it was queued at; a failed free-space
            // check has reached it.
            if (attempted is { } height)
            {
                lock (_servedLock) _lastCopyAttempt = height;
            }
            if (_logger.IsError) _logger.Error($"Arkiv: making a store copy to serve{(attempted is { } at ? $" at block {at}" : string.Empty)} failed", e);
        }
        finally
        {
            // Outside the execution lock, as the served lock is never taken inside it; before this attempt ends, so no
            // request in between starts another.
            if (refusedView is { } view)
            {
                lock (_servedLock)
                {
                    _lastCopyAttempt = charged;
                    _refusedView = view;
                }
            }
        }
    }

    /// <summary>
    /// Opens the store copy staged in <paramref name="directory"/> to check that its files hold block
    /// <paramref name="tag"/> at <paramref name="root"/>, as the name it takes will say, then removes the lock files the
    /// open made there, which are not served.
    /// </summary>
    private void InspectCopy(string directory, Hash256 tag, Hash256 root)
    {
        ulong copy = 0;
        try
        {
            copy = BinaryPrimitives.ReadUInt64LittleEndian(ArkivNative.Open(_genesisJson, directory));
            byte[] head = ArkivNative.Head(copy);
            if (NativeCommittedHash(head) != tag || NativeHeadRoot(head) != root)
            {
                throw new InvalidDataException(
                    $"Arkiv: the store copy at {directory} holds block {NativeCommittedHash(head)} with root {NativeHeadRoot(head)}, not block {tag} with root {root}");
            }
        }
        finally
        {
            if (copy != 0) ArkivNative.arkiv_close(copy);
        }
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (IsLockFile(Path.GetFileName(file))) File.Delete(file);
        }
    }

    /// <summary>
    /// At the first serving request after a start, offers the two copies on disk with a label file (which a copy gets
    /// once it was shown to hold its block) that were published last, as the rotation kept them: by the publication
    /// numbers in their labels, not by height, as a reorg can have made the copy published last the lower one, or one of
    /// several at a height. A label is replaced whole (<see cref="WriteServedLabel"/>): a stop while a copy is labelled
    /// again leaves it the number it had or the new one. Older labelled copies are removed with their labels (a stop
    /// after a new copy's label and before the rotation leaves three, and the third would take the space the next copy
    /// is checked against), but only when every label holds its number. A label an earlier build wrote holds none and
    /// counts as published before any that does; labels without a number, and labels with the same one, are ordered by
    /// name. With a label holding none, the copy published last is not known for sure, so none is removed here: the next
    /// copy attempt removes the extra ones as it starts, before its checks, whether or not it then makes a copy. A
    /// staging directory, or a copy without its label file (published by an earlier build, which labelled a copy by the
    /// live head, or left by a process that stopped before labelling it), is removed, and so are the label of a copy
    /// whose directory is gone and a new label a stop left before it took its place
    /// (<see cref="RemoveLeftoverServedLabels"/>). A removal that fails is reported and leaves the copies offered as they
    /// are (<see cref="TryRemoveServedCopy"/>). Only names <see cref="IsCopyGeneration"/> recognizes, and the labels of
    /// finished copies, new ones not yet in place included, are touched: anything else under the directory stays, a
    /// label beside a staging name included, which the node never writes.
    /// </summary>
    private void LoadServedCopies()
    {
        if (!Directory.Exists(ServedRoot)) return;
        List<(ulong? Publication, string Directory)> copies = [];
        foreach (string directory in Directory.GetDirectories(ServedRoot))
        {
            if (!IsCopyGeneration(directory, out bool staging)) continue;
            if (!staging && File.Exists(directory + ServedLabelSuffix)) copies.Add((ServedPublication(directory), directory));
            else TryRemoveServedCopy(directory, staging);
        }
        RemoveLeftoverServedLabels(newest: null, before: null);
        copies.Sort((a, b) => a.Publication != b.Publication
            ? Nullable.Compare(a.Publication, b.Publication)
            : StringComparer.Ordinal.Compare(a.Directory, b.Directory));
        if (copies.TrueForAll(copy => copy.Publication is not null))
        {
            for (int i = 0; i < copies.Count - 2; i++) TryRemoveServedCopy(copies[i].Directory, staging: false);
        }
        if (copies.Count > 0) _served = DescribeCopy(copies[^1].Directory);
        if (copies.Count > 1) _servedBefore = DescribeCopy(copies[^2].Directory);
        _servedPublication = copies.Count > 0 ? copies[^1].Publication ?? 0 : 0;
        _lastCopyAttempt = _served?.Number;
    }

    /// <summary>
    /// Labels the copy in <paramref name="directory"/>, of block <paramref name="hash"/>, as publication
    /// <paramref name="publication"/>: the label holds the block hash and that number, each on its own line. The label
    /// is written in full under another name first, then renamed over the one it replaces, so that a stop or a failure
    /// at any point leaves the copy its old label or the new one, whole: the old one, the only record of when the copy
    /// was published before, is never written into. What a stop leaves under the other name is removed
    /// (<see cref="RemoveLeftoverServedLabels"/>).
    /// </summary>
    private static void WriteServedLabel(string directory, Hash256 hash, ulong publication)
    {
        string written = directory + ServedLabelPartialSuffix;
        File.WriteAllText(written, $"{hash}\n{publication}\n");
        File.Move(written, directory + ServedLabelSuffix, overwrite: true);
    }

    /// <summary>
    /// The publication number the label of the copy in <paramref name="directory"/> holds; null when it holds none (an
    /// earlier build wrote it), only part of one, or cannot be read.
    /// </summary>
    private static ulong? ServedPublication(string directory)
    {
        try
        {
            string text = File.ReadAllText(directory + ServedLabelSuffix);
            int start = text.IndexOf('\n') + 1;
            int end = text.Length - 1;
            return start > 0 && end > start && text[end] == '\n'
                && ulong.TryParse(text.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out ulong publication)
                ? publication
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes the served copies but <paramref name="newest"/> and <paramref name="before"/>, finished or not
    /// (<see cref="TryRemoveServedCopy"/>), then the labels left without their copies or not yet in place
    /// (<see cref="RemoveLeftoverServedLabels"/>).
    /// </summary>
    private void RemoveServedCopiesBut(string? newest, string? before)
    {
        if (!Directory.Exists(ServedRoot)) return;
        foreach (string directory in Directory.GetDirectories(ServedRoot))
        {
            if (directory == newest || directory == before || !IsCopyGeneration(directory, out bool staging)) continue;
            TryRemoveServedCopy(directory, staging);
        }
        RemoveLeftoverServedLabels(newest, before);
    }

    /// <summary>
    /// Removes a served copy that is not offered: the label of a finished one first, so that whatever a failed removal
    /// leaves is never offered again, then its directory. A failure is reported, not thrown, as the copies offered stay
    /// usable: the next copy tries again before it starts.
    /// </summary>
    private void TryRemoveServedCopy(string directory, bool staging)
    {
        try
        {
            // The node labels finished copies only: a label beside a staging name is not its own.
            if (!staging) File.Delete(directory + ServedLabelSuffix);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (_logger.IsWarn) _logger.Warn($"Arkiv: could not remove the served store copy {directory}, tried again before the next copy: {e.Message}");
        }
    }

    /// <summary>
    /// Removes the labels a stop or a failed removal left beside the served copies: the label of a copy whose directory
    /// is gone, but those of <paramref name="newest"/> and <paramref name="before"/>, the two kept, which a copy made
    /// under the same name again replaces (<see cref="CopyForServing"/>), and a new label a stop or a failure left
    /// before it took the place of the one it replaces, which the copy keeps (<see cref="WriteServedLabel"/>). Only the
    /// copy attempt running writes labels, and this runs before any attempt, as one starts, or once it has published
    /// its copy. A failure is reported, not thrown, and the next copy attempt tries again as it starts
    /// (<see cref="TryRemoveServedFile"/>).
    /// </summary>
    private void RemoveLeftoverServedLabels(string? newest, string? before)
    {
        foreach (string file in Directory.GetFiles(ServedRoot))
        {
            if (LabelledCopy(file, out bool pending) is not { } copy) continue;
            if (pending || (copy != newest && copy != before && !Directory.Exists(copy))) TryRemoveServedFile(file);
        }
    }

    /// <summary>
    /// The served copy <paramref name="file"/> is the label of or, when <paramref name="pending"/> is set, the new label
    /// of before it takes its place; null for any other file, a label beside a staging name included.
    /// </summary>
    private static string? LabelledCopy(string file, out bool pending)
    {
        pending = file.EndsWith(ServedLabelPartialSuffix, StringComparison.Ordinal);
        string copy = pending ? file[..^ServedLabelPartialSuffix.Length]
            : file.EndsWith(ServedLabelSuffix, StringComparison.Ordinal) ? file[..^ServedLabelSuffix.Length]
            : string.Empty;
        return IsCopyGeneration(copy, out bool staging) && !staging ? copy : null;
    }

    /// <summary>Removes <paramref name="file"/>, a label beside the served copies; a failure is reported, not thrown.</summary>
    private void TryRemoveServedFile(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (_logger.IsWarn) _logger.Warn($"Arkiv: could not remove {file} beside the served store copies, tried again before the next copy: {e.Message}");
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> names a store copy, served or checkpoint, or its staging directory when
    /// <paramref name="staging"/> is set: exactly 12 decimal digits of height, <c>-0x</c>, the 64 lowercase hex digits
    /// of the block hash, and <c>.partial</c> for the staging directory. With the labels of finished served copies, and a
    /// new label beside one before it takes its place, these are the only entries under the copies' directories this
    /// node creates or removes.
    /// </summary>
    /// <remarks>
    /// A copy is named <c>{number:D12}-{hash}</c>, and 12 digits is that format's minimum width, not its maximum: a copy
    /// at block 1,000,000,000,000 or above would get a longer name, which this does not recognize: a start would not
    /// offer it as a served copy, and neither cleanup nor rotation would remove it. No chain is near that height.
    /// </remarks>
    private static bool IsCopyGeneration(string path, out bool staging)
    {
        ReadOnlySpan<char> name = Path.GetFileName(path.AsSpan());
        staging = name.EndsWith(PartialSuffix, StringComparison.Ordinal);
        if (staging) name = name[..^PartialSuffix.Length];
        return name.Length == 12 + 1 + 2 + 2 * Hash256.Size
            && !name[..12].ContainsAnyExceptInRange('0', '9')
            && name[12..15] is "-0x"
            && !name[15..].ContainsAnyExcept(LowerHexDigits);
    }

    private const string PartialSuffix = ".partial";
    private static readonly SearchValues<char> LowerHexDigits = SearchValues.Create("0123456789abcdef");

    private static ArkivStoreCopy DescribeCopy(string directory)
    {
        string[] parts = Path.GetFileName(directory).Split('-', 2);
        List<(string, long)> files = Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Select(f => (Path.GetRelativePath(directory, f).Replace(Path.DirectorySeparatorChar, '/'), new FileInfo(f).Length))
            .OrderBy(f => f.Item1, StringComparer.Ordinal)
            .ToList();
        return new ArkivStoreCopy(ulong.Parse(parts[0]), new Hash256(parts[1]), directory, files);
    }

    /// <summary>
    /// Up to <paramref name="length"/> bytes at <paramref name="offset"/> of file <paramref name="file"/> of the served copy
    /// at block <paramref name="hash"/>; null when this node no longer serves that copy, the range is outside the file, or
    /// the file cannot be read (an access error is logged as a warning).
    /// </summary>
    public byte[]? ReadServedChunk(Hash256 hash, int file, long offset, int length)
    {
        ArkivStoreCopy? copy;
        lock (_servedLock) copy = _served?.Hash == hash ? _served : _servedBefore?.Hash == hash ? _servedBefore : null;
        if (copy is null || (uint)file >= (uint)copy.Files.Count) return null;
        (string path, long size) = copy.Files[file];
        if (offset < 0 || offset > size) return null;
        int count = (int)Math.Min(length, size - offset);
        byte[] data = new byte[count];
        try
        {
            using FileStream stream = new(Path.Combine(copy.Directory, path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(offset, SeekOrigin.Begin);
            stream.ReadExactly(data);
        }
        catch (IOException)
        {
            // Replaced between the lookup and the read.
            return null;
        }
        catch (UnauthorizedAccessException e)
        {
            // Made unreadable after the copy was described (its mode or owner changed): the peer gets no data, as for a
            // copy no longer served, rather than an error that would disconnect it.
            if (_logger.IsWarn) _logger.Warn($"Arkiv: cannot read {path} of the served store copy at block {copy.Number} ({copy.Hash}) for a peer: {e.Message}");
            return null;
        }
        return data;
    }

    /// <summary>
    /// Replaces the store with the peer copy downloaded to <see cref="IncomingStoreDirectory"/>, as the store at
    /// <paramref name="header"/>'s block, and publishes it with the local trie root <paramref name="prepare"/> builds and
    /// the install records (<see cref="PublishedInstall"/>, <see cref="InstalledPeerStore"/>). The block must be on the
    /// chain this node follows (<see cref="IsCanonical"/>) as the install starts and again once every write of the
    /// publication is prepared, just before its batch opens; otherwise it throws <see cref="InvalidOperationException"/>.
    /// At that second point <paramref name="ensureWanted"/>, when given, is called under the execution lock and refuses
    /// the install by throwing. Those are the points checked: a change after the second is left to the caller (the
    /// state-sync runner checks the chain again before it finishes the install). A copy of another genesis, block or root
    /// throws <see cref="InvalidDataException"/>. A failure or refusal before publication, including one after the stores
    /// were swapped, rolls back to the previous store and head and is thrown on; a rollback that fails too is tried again
    /// by the operations that need the native store (<see cref="ReopenAfterFailedRollback"/>), and at the latest when the
    /// node next starts.
    /// </summary>
    internal IReadOnlyList<(Address Address, UInt256 Balance, ulong Nonce)> InstallStore(
        BlockHeader header,
        Func<IReadOnlyList<(Address Address, UInt256 Balance, ulong Nonce)>, Hash256> prepare,
        Action? ensureWanted = null)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        if (header.Hash is not { } expectedTag || header.StateRoot is not { } expectedRoot)
            throw new InvalidDataException("Arkiv: state-sync header has no hash or state root");

        string live = StoreDirectoryPath;
        string incoming = IncomingStoreDirectory;

        string backup = Path.GetFullPath(RestoreBackupPath(_storeDirectory));
        string staging = Path.GetFullPath(RestoreStagingPath(_storeDirectory));
        Hash256 expectedGenesisHash = GenesisHash;
        Hash256 expectedGenesisRoot = GenesisRoot;
        lock (_lock)
        {
            ReopenAfterFailedRollback();
            // The chain this node follows can change while a copy downloads: checked again just before publication.
            EnsureCanonical(header);
            (ulong previousManagedNumber, Hash256 previousManagedHash) = Head;
            EntityHistoryRepair historyCoverage = BuildInstalledEntityHistoryCoverage((previousManagedNumber, previousManagedHash), header);

            // A backup is evidence for a different restore. Never reinterpret it as this install's predecessor.
            if (Directory.Exists(backup)) throw new IOException($"Arkiv: restore backup already exists at {backup}");
            if (Directory.Exists(staging)) throw new IOException($"Arkiv: restore staging already exists at {staging}");

            // StoreAccounts requires the candidate to be closed. Keep the current native handle and live directory
            // untouched while the candidate is opened, checked, and materialized.
            byte[] listed = ArkivNative.StoreAccounts(incoming);
            IReadOnlyList<(Address Address, UInt256 Balance, ulong Nonce)> accounts = ReadCandidateAccounts(
                incoming,
                expectedTag,
                expectedRoot,
                listed);
            Hash256 trieRoot = prepare(accounts);
            bool nativeClosed = false;

            try
            {
                // The journal is durable before any directory rename. Moving the downloaded sibling to the deterministic
                // restore staging name makes the subsequent swap recoverable by the same startup path as local restores.
                PersistRestoreJournal();
                Directory.Move(incoming, staging);
                if (_handle != 0) ArkivNative.arkiv_close(_handle);
                _handle = 0;
                nativeClosed = true;

                Directory.Move(live, backup);
                Directory.Move(staging, live);
                OpenNative(recoverStartup: false);
                Hash256 reopenedTag = ValidateInstalledStore(header, expectedRoot, expectedGenesisHash, expectedGenesisRoot);
                // The publication checks the followed chain and the caller's decision again once its writes are
                // prepared, after the archive scan; refused there, the swap is rolled back below like any failure before
                // publication.
                PublishReplacementHead(header.Number, expectedTag, trieRoot, historyCoverage,
                    $"the state-sync store installed at block {header.Number} carries no entity history of the blocks it skips",
                    followed: header, ensureWanted: ensureWanted);
                CompletePublishedRestore(reopenedTag);
                CheckInstalledStore();
            }
            catch
            {
                // Before the live handle is closed, the candidate is still only the downloaded sibling. After a
                // failed swap ReopenAfterRestoreFailure has recovered the store as the journal says (the old one back
                // before publication, the new one kept after it) and reopened it, or left the store closed for the
                // operations that need it to try again (ReopenAfterFailedRollback) or the next start; the journal may
                // already be cleared by then.
                if (nativeClosed) ReopenAfterRestoreFailure();
                else RecoverRestore();
                if (_handle != 0 && Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                throw;
            }

            return accounts;
        }
    }

    private void EnsureCanonical(BlockHeader header)
    {
        if (!IsCanonical(header.Number, header.Hash!))
        {
            throw new InvalidOperationException(
                $"Arkiv: block {header.ToString(BlockHeader.Format.Short)} is no longer on the chain this node follows; its state-sync store is not installed");
        }
    }

    /// <summary>
    /// The block a peer's store copy was installed at (<see cref="InstallStore"/>), with the local account trie root
    /// prepared for it, while that block is still the recorded head and the root mapping written for it is that root (a
    /// mapping staged for the block since, which <see cref="TrieRootOf"/> may read first, does not count). The record is
    /// published in one batch with the store's head, the mapping and the journal's published phase, so it is there
    /// exactly when the install was published, whether or not the node has finished syncing from it since. Null when
    /// no install was recorded (stores installed by earlier versions record none), once the head has moved on or a
    /// store copy was restored, and after <see cref="FinishInstall"/>.
    /// </summary>
    internal (ulong Number, Hash256 Hash, Hash256 TrieRoot)? PublishedInstall
    {
        get
        {
            lock (_lock)
            {
                if (_db.Get(InstallKey) is not { Length: sizeof(ulong) + 2 * Hash256.Size } record) return null;
                ulong number = BinaryPrimitives.ReadUInt64BigEndian(record);
                Hash256 hash = new(record.AsSpan(sizeof(ulong), Hash256.Size));
                Hash256 trieRoot = new(record.AsSpan(sizeof(ulong) + Hash256.Size, Hash256.Size));
                return Head == (number, hash) && WrittenRoot(RootPrefix, hash) == trieRoot ? (number, hash, trieRoot) : null;
            }
        }
    }

    /// <summary>
    /// The block of the last peer's store copy installed (<see cref="InstallStore"/>), with the local trie root written
    /// for that block last (an acceptance of the block after the install writes its own over the install's, and the
    /// root here follows it), while the open native store is that copy at that block. That is checked as the store opens at a start, or
    /// again after a failed swap, and as an install publishes, not on each read: the native head and the recorded head
    /// must both name the block, and the written root mapping must be there (a mapping only staged for the block does
    /// not count). The answer belongs to the native handle it was checked on: it is null from the moment another handle,
    /// or none, is open (a swap in progress, a closed chain), and from the moment a block is adopted on the store (its
    /// native head moves first, its recorded head after), until a store is checked again. A start on another store than
    /// the copy finds another head, and gets null; so does a start whose recorded head is past the store's native head.
    /// Unlike <see cref="PublishedInstall"/> it stays after <see cref="FinishInstall"/>. Read without the execution lock
    /// and without allocating.
    /// </summary>
    internal (ulong Number, Hash256 Hash, Hash256 TrieRoot)? InstalledPeerStore =>
        _installedStore is { } store && store.Handle == System.Threading.Volatile.Read(ref _handle) ? (store.Number, store.Hash, store.TrieRoot) : null;

    /// <summary>
    /// Sets <see cref="InstalledPeerStore"/> to the last installed peer store, if the open native store is it at its block,
    /// and to none otherwise. The root is read and the answer set under the lock every write of a mapping takes
    /// (<see cref="WriteRoot"/>): a write of the block's mapping lands before the read, or after the answer is set, and
    /// then replaces its root.
    /// </summary>
    private void CheckInstalledStore()
    {
        (ulong Number, Hash256 Hash)? open = null;
        if (_db.Get(InstalledStoreKey) is { Length: sizeof(ulong) + Hash256.Size } record)
        {
            ulong number = BinaryPrimitives.ReadUInt64BigEndian(record);
            Hash256 hash = new(record.AsSpan(sizeof(ulong), Hash256.Size));
            if (NativeHeadHash(ArkivNative.Head(_handle)) == hash && Head == (number, hash)) open = (number, hash);
        }
        lock (_stagedLock)
        {
            _installedStore = open is { } at && WrittenRoot(RootPrefix, at.Hash) is { } trieRoot
                ? new InstalledStoreState(at.Number, at.Hash, trieRoot, _handle)
                : null;
        }
    }

    private static byte[] InstalledStoreValue(ulong number, Hash256 hash)
    {
        byte[] value = new byte[sizeof(ulong) + Hash256.Size];
        BinaryPrimitives.WriteUInt64BigEndian(value, number);
        hash.Bytes.CopyTo(value.AsSpan(sizeof(ulong)));
        return value;
    }

    /// <summary>
    /// Forgets the install record of block <paramref name="hash"/>, once the node has finished syncing from it. Any
    /// other record, or none, is left as it is, so a repeated call changes nothing.
    /// </summary>
    internal void FinishInstall(Hash256 hash)
    {
        lock (_lock)
        {
            if (_db.Get(InstallKey) is not { Length: sizeof(ulong) + 2 * Hash256.Size } record ||
                !record.AsSpan(sizeof(ulong), Hash256.Size).SequenceEqual(hash.Bytes))
            {
                return;
            }
            using IWriteBatch batch = _db.StartWriteBatch();
            batch.Set(InstallKey, null);
        }
    }

    /// <summary>
    /// Forgets the install record of <paramref name="install"/>, once the node has finished syncing from it, only while
    /// the record reads as that install (<see cref="PublishedInstall"/>: its block still the recorded head and the root
    /// written for the block last still its root). A record hidden by a later acceptance of the block with another root,
    /// another install's record, or none, is left as it is. The record is read and dropped under the lock every write of
    /// a mapping takes, so an acceptance of the block lands before the read or after the record is dropped: one with
    /// another root, before the read, hides the record and keeps it; one with the install's own root leaves the record
    /// reading as the install, and it is dropped.
    /// </summary>
    /// <returns>Whether the record was dropped.</returns>
    internal bool FinishInstall((ulong Number, Hash256 Hash, Hash256 TrieRoot) install)
    {
        lock (_lock)
        {
            lock (_stagedLock)
            {
                if (PublishedInstall != install) return false;
                using IWriteBatch batch = _db.StartWriteBatch();
                batch.Set(InstallKey, null);
                return true;
            }
        }
    }

    /// <summary>
    /// Whether the install record of block <paramref name="hash"/> is kept: the node has not finished syncing from that
    /// install (<see cref="FinishInstall"/>), whether or not <see cref="PublishedInstall"/> reads the record.
    /// </summary>
    internal bool KeepsInstallRecord(Hash256 hash)
    {
        lock (_lock)
        {
            return _db.Get(InstallKey) is { Length: sizeof(ulong) + 2 * Hash256.Size } record &&
                record.AsSpan(sizeof(ulong), Hash256.Size).SequenceEqual(hash.Bytes);
        }
    }

    /// <summary>
    /// Whether the open native store is another store than the one installed at block <paramref name="hash"/>, as the
    /// store's own head tells: true when that head is of another block; false when it is of that block, whether or not
    /// the store was checked to be the installed one (<see cref="InstalledPeerStore"/>); null when no store is open. As
    /// an operation that needs the native store, it first tries again a reopen that failed after a failed swap
    /// (<see cref="ReopenAfterFailedRollback"/>), each time it is asked, as state sync paces it; the reopen checks the
    /// installed store again; when that fails again the store stays closed, and the answer is null. Under the execution
    /// lock.
    /// </summary>
    internal bool? OpenStoreIsAnotherThan(Hash256 hash)
    {
        lock (_lock)
        {
            try
            {
                ReopenAfterFailedRollback();
            }
            catch (IOException e)
            {
                if (_logger.IsDebug) _logger.Debug($"Arkiv: the store is still closed: {e.Message}");
                return null;
            }
            return _handle == 0 ? null : NativeHeadHash(ArkivNative.Head(_handle)) != hash;
        }
    }

    private static byte[] InstallValue(ulong number, Hash256 hash, Hash256 trieRoot)
    {
        byte[] value = new byte[sizeof(ulong) + 2 * Hash256.Size];
        BinaryPrimitives.WriteUInt64BigEndian(value, number);
        hash.Bytes.CopyTo(value.AsSpan(sizeof(ulong)));
        trieRoot.Bytes.CopyTo(value.AsSpan(sizeof(ulong) + Hash256.Size));
        return value;
    }

    private IReadOnlyList<(Address Address, UInt256 Balance, ulong Nonce)> ReadCandidateAccounts(
        string directory,
        Hash256 expectedTag,
        Hash256 expectedRoot,
        byte[] listed)
    {
        if (listed.Length % Address.Size != 0)
            throw new InvalidDataException($"Arkiv: native store account listing has {listed.Length} bytes");

        ulong candidate = 0;
        try
        {
            byte[] opened = ArkivNative.Open(_genesisJson, directory);
            candidate = BinaryPrimitives.ReadUInt64LittleEndian(opened);
            Hash256 candidateGenesisRoot = new(opened.AsSpan(sizeof(ulong), Hash256.Size));
            Hash256 candidateGenesisHash = new(opened.AsSpan(sizeof(ulong) + Hash256.Size, Hash256.Size));
            if (candidateGenesisHash != GenesisHash || candidateGenesisRoot != GenesisRoot)
                throw new InvalidDataException($"Arkiv: state-sync store at {directory} belongs to another genesis");

            byte[] head = ArkivNative.Head(candidate);
            Hash256 tag = NativeHeadHash(head);
            Hash256 root = NativeHeadRoot(head);
            if (tag != expectedTag || root != expectedRoot)
            {
                throw new InvalidDataException(
                    $"Arkiv: state-sync store's head is block {tag} with root {root}, not block {expectedTag} with root {expectedRoot}");
            }

            List<(Address, UInt256, ulong)> accounts = [with(listed.Length / Address.Size)];
            for (int i = 0; i < listed.Length; i += Address.Size)
            {
                Address address = new(listed.AsSpan(i, Address.Size));
                byte[] account = ArkivNative.Account(candidate, address.Bytes);
                if (account.Length != 1 + 32 + sizeof(ulong))
                    throw new InvalidDataException($"Arkiv: native account {address} has {account.Length} bytes");
                if (account[0] == 0) continue;
                accounts.Add((address, new UInt256(account.AsSpan(1, 32), isBigEndian: true), BinaryPrimitives.ReadUInt64LittleEndian(account.AsSpan(33))));
            }
            return accounts;
        }
        finally
        {
            if (candidate != 0) ArkivNative.arkiv_close(candidate);
        }
    }

    private Hash256 ValidateInstalledStore(BlockHeader expected, Hash256 expectedRoot, Hash256 expectedGenesisHash, Hash256 expectedGenesisRoot)
    {
        if (GenesisHash != expectedGenesisHash || GenesisRoot != expectedGenesisRoot)
            throw new InvalidDataException("Arkiv: installed state-sync store belongs to another genesis");
        byte[] head = ArkivNative.Head(_handle);
        Hash256 tag = NativeHeadHash(head);
        Hash256 root = NativeHeadRoot(head);
        if (tag != expected.Hash! || root != expectedRoot)
        {
            throw new InvalidDataException(
                $"Arkiv: installed state-sync store's head is block {tag} with root {root}, not block {expected.ToString(BlockHeader.Format.Short)} with root {expectedRoot}");
        }
        return tag;
    }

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
            if (_handle != 0) ArkivNative.arkiv_close(_handle);
            _handle = 0;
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
