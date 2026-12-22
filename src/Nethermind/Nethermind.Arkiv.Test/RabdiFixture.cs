// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// Real Rabdi data: the network's genesis file and blocks 1–700 as raw RLP (exported with <c>debug_getRawBlock</c> from
/// a Nethermind node that had validated them against their headers), with facts the public RPC reports about them.
/// </summary>
public static class RabdiFixture
{
    public const ulong ChainId = 7794095;
    public static readonly Hash256 GenesisHash = new("0xa65a2b9e25129f0e8ccdf494dfd66ec744bdf400c806b832b1da86b0b939cbce");
    public static readonly Hash256 GenesisRoot = new("0x18f6f20576ca53378a20d9bf891eae550cdfdbc1473b05fe104e48f61720a9ec");

    /// <summary>The purge sender: every Rabdi block carries one protocol <c>purgeExpired</c> from it.</summary>
    public static readonly Address PurgeCaller = new("0x5ff20d1c9fea02c505a2c18f6d42feaeaf44c0af");

    private static readonly string Directory = Path.Combine(AppContext.BaseDirectory, "TestData");

    public static string GenesisFile => Path.Combine(AppContext.BaseDirectory, "Chains", "rabdi.json");

    /// <summary>A block tree that knows <paramref name="blocks"/> (which a test may add to) and block 0.</summary>
    public static IBlockTree BlockTreeOver(Dictionary<Hash256, Block> blocks)
    {
        BlockHeader genesis = new(Keccak.Zero, Keccak.OfAnEmptySequenceRlp, Address.Zero, 0, 0, 0, 0, []) { Hash = GenesisHash, Number = 0 };
        IBlockTree tree = Substitute.For<IBlockTree>();
        tree.FindHeader(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>())
            .Returns(c => blocks.TryGetValue(c.ArgAt<Hash256>(0), out Block? b) ? b.Header : c.ArgAt<Hash256>(0) == GenesisHash ? genesis : null);
        tree.FindBlock(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>())
            .Returns(c => blocks.GetValueOrDefault(c.ArgAt<Hash256>(0)));
        return tree;
    }

    /// <summary>
    /// Makes <paramref name="tree"/>'s canonical tip the block <paramref name="chain"/> records as its head, looked up in
    /// <paramref name="blocks"/>: a forkchoice that has caught up and selects the recorded block. A node can also process
    /// a block before its consensus client selects it, or keep a selected sibling; tests that need that set the tip.
    /// </summary>
    public static ArkivChain FollowedBy(this ArkivChain chain, IBlockTree tree, Dictionary<Hash256, Block> blocks)
    {
        tree.Head.Returns(_ => blocks.GetValueOrDefault(chain.Head.Hash));
        return chain;
    }

    /// <summary>
    /// Opens an <see cref="ArkivChain"/> on Rabdi's genesis over a store in <paramref name="baseDbPath"/>; the test is
    /// skipped when the native library was not built (<c>-p:BuildArkivNative=true</c>), as Nethermind builds without Rust,
    /// and fails instead when <c>ARKIV_REQUIRE_NATIVE</c> is set (the Arkiv CI workflow). Blocks commit as they execute
    /// unless <paramref name="holdHeadBlock"/> is set, as it is by default on a node. Entity history is enabled unless
    /// <paramref name="entityHistory"/> is false.
    /// </summary>
    /// <param name="entityHistory">Whether to retain entity snapshots for historical RPC reads.</param>
    /// <param name="trailingStoreDirectory">Whether to configure the store path with a trailing directory separator.</param>
    /// <param name="rollbackRetryClock">The clock between tries to reopen a store a failed swap left closed; the system's when null.</param>
    public static ArkivChain OpenChain(string baseDbPath, IDb db, IBlockTree blockTree, ulong checkpointInterval = 0, bool holdHeadBlock = false, bool entityHistory = true, bool trailingStoreDirectory = false,
        TimeProvider? rollbackRetryClock = null)
    {
        ArkivConfig config = Config(baseDbPath, checkpointInterval, holdHeadBlock, entityHistory);
        if (trailingStoreDirectory) config.StoreDirectory += Path.DirectorySeparatorChar;
        return OpenChain(config, new InitConfig { BaseDbPath = baseDbPath }, db, blockTree, rollbackRetryClock: rollbackRetryClock);
    }

    /// <summary>The configuration <see cref="OpenChain(string, IDb, IBlockTree, ulong, bool, bool, bool, TimeProvider)"/> opens with: the store in <c>store</c> under <paramref name="baseDbPath"/>.</summary>
    public static ArkivConfig Config(string baseDbPath, ulong checkpointInterval = 0, bool holdHeadBlock = false, bool entityHistory = true) => new()
    {
        Enabled = true,
        GenesisFile = GenesisFile,
        StoreDirectory = Path.Combine(baseDbPath, "store"),
        CheckpointInterval = checkpointInterval,
        HoldHeadBlock = holdHeadBlock,
        EntityHistory = entityHistory,
        ServeState = true,
    };

    /// <summary>
    /// Opens an <see cref="ArkivChain"/> as the node does, with an optional log, free-space probe and clocks for the pause
    /// between tries to reopen a store a failed swap left closed (<see cref="ArkivChain.RollbackRetryClock"/>) and between
    /// two state files made for peers (<see cref="ArkivChain.ServingClock"/>).
    /// </summary>
    internal static ArkivChain OpenChain(IArkivConfig config, IInitConfig initConfig, IDb db, IBlockTree blockTree, ILogManager? logManager = null, Func<string, long?>? availableSpace = null,
        TimeProvider? rollbackRetryClock = null, TimeProvider? servingClock = null)
    {
        RequireNativeLibrary();
        Lazy<IBlockTree> tree = new(blockTree);
        ILogManager logs = logManager ?? LimboLogs.Instance;
        TimeProvider clock = rollbackRetryClock ?? TimeProvider.System, serving = servingClock ?? TimeProvider.System;
        return availableSpace is null
            ? new ArkivChain(config, initConfig, db, tree, new EthereumEcdsa(ChainId), logs) { RollbackRetryClock = clock, ServingClock = serving }
            : new ArkivChain(config, initConfig, db, tree, new EthereumEcdsa(ChainId), logs, availableSpace) { RollbackRetryClock = clock, ServingClock = serving };
    }

    /// <summary>Opens an <see cref="ArkivChain"/> as the node does, with <paramref name="mountTable"/> read as the process's mount table.</summary>
    internal static ArkivChain OpenChainWithMountTable(IArkivConfig config, IInitConfig initConfig, IDb db, IBlockTree blockTree, Func<string?> mountTable)
    {
        RequireNativeLibrary();
        return new ArkivChain(config, initConfig, db, new Lazy<IBlockTree>(blockTree), new EthereumEcdsa(ChainId), LimboLogs.Instance, _ => null, mountTable);
    }

    /// <summary>
    /// Skips the test when the native library was not built, or fails it when <c>ARKIV_REQUIRE_NATIVE</c> is set. Every
    /// opening here calls it; a test whose first opening is expected to throw calls it first, since
    /// <c>Assert.Throws</c> would take the skip for an exception of the wrong type and fail the test.
    /// </summary>
    internal static void RequireNativeLibrary()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "libarkiv_ffi.so"))) return;
        const string Missing = "libarkiv_ffi.so was not built: build with -p:BuildArkivNative=true to run the Arkiv tests";
        if (Environment.GetEnvironmentVariable("ARKIV_REQUIRE_NATIVE") is not null) Assert.Fail(Missing);
        Assert.Ignore(Missing);
    }

    /// <summary>
    /// Executes and commits <paramref name="block"/>, then waits for the store copy it may have started
    /// (<see cref="IArkivConfig.CheckpointInterval"/>), so that the copy holds this block and not a later one.
    /// </summary>
    internal static ArkivBlockResult ExecuteAndCopy(this ArkivChain chain, Block block)
    {
        ArkivBlockResult result = chain.Execute(block, commit: true);
        chain.Checkpointing.Wait();
        return result;
    }

    /// <summary>Copies a store no block is committed to meanwhile, or a copy of one, without its lock files.</summary>
    internal static void CopyDirectory(string source, string destination)
    {
        System.IO.Directory.CreateDirectory(destination);
        foreach (string file in System.IO.Directory.GetFiles(source))
        {
            if (Path.GetFileName(file) is not (".lock" or "mdbx.lck")) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
        foreach (string directory in System.IO.Directory.GetDirectories(source)) CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    private static readonly Lazy<Block[]> _blocks = new(LoadBlocks);

    /// <summary>Blocks 1–700, index <c>n - 1</c> for block <c>n</c>, with hashes and senders set.</summary>
    public static IReadOnlyList<Block> Blocks => _blocks.Value;

    private static Block[] LoadBlocks()
    {
        using FileStream file = File.OpenRead(Path.Combine(Directory, "rabdi-blocks-1-700.rlp.hex.gz"));
        using GZipStream gzip = new(file, CompressionMode.Decompress);
        using StreamReader reader = new(gzip);
        EthereumEcdsa ecdsa = new(ChainId);
        List<Block> blocks = [];
        while (reader.ReadLine() is { Length: > 0 } line)
        {
            Block block = Rlp.Decode<Block>(Bytes.FromHexString(line)) ?? throw new InvalidDataException("not a block");
            block.Header.Hash = block.Header.CalculateHash();
            foreach (Transaction tx in block.Transactions)
            {
                tx.SenderAddress = ecdsa.RecoverAddress(tx);
                tx.Hash = tx.CalculateHash();
            }
            blocks.Add(block);
        }
        return [.. blocks];
    }

    /// <summary>A sibling of <paramref name="block"/>: the same contents under different extra data, so a different hash with the same state.</summary>
    public static Block Sibling(Block block)
    {
        BlockHeader header = block.Header.Clone();
        header.ExtraData = [.. header.ExtraData, 0x01];
        header.Hash = header.CalculateHash();
        return block.WithReplacedHeader(header);
    }

    /// <summary><paramref name="block"/> re-parented on <paramref name="parent"/> and re-hashed.</summary>
    public static Block OnParent(Block block, Block parent)
    {
        BlockHeader header = block.Header.Clone();
        header.ParentHash = parent.Hash;
        header.Hash = header.CalculateHash();
        return block.WithReplacedHeader(header);
    }

    /// <summary>A child of <paramref name="parent"/> with no transactions, which changes no state.</summary>
    public static Block EmptyAfter(Block parent)
    {
        BlockHeader header = Blocks[(int)parent.Number].Header.Clone();
        header.ParentHash = parent.Hash;
        header.StateRoot = parent.StateRoot;
        header.TxRoot = Keccak.EmptyTreeHash;
        header.ReceiptsRoot = Keccak.EmptyTreeHash;
        header.Bloom = Bloom.Empty;
        header.GasUsed = 0;
        header.Hash = header.CalculateHash();
        return new Block(header, [], [], []);
    }

    public static readonly Address ArkivAddress = new("0x4400000000000000000000000000000000000044");

    /// <summary>Blocks with a user call to the entity engine (<c>execute(Operation[])</c>, selector 0x49650044).</summary>
    public static IEnumerable<int> EntityBlockIndexes => Enumerable.Range(0, 700).Where(i =>
        Blocks[i].Transactions.Any(tx => tx.To == ArkivAddress && tx.Data.Span.StartsWith((ReadOnlySpan<byte>)[0x49, 0x65, 0x00, 0x44])));

    /// <summary>
    /// Makes <paramref name="tree"/> answer canonical lookups (<see cref="BlockTreeLookupOptions.RequireCanonical"/>) as
    /// a node's block tree does: only for block 0 and the blocks of <paramref name="blocks"/> on the ancestry of the
    /// block <paramref name="tip"/> names when asked, which a test can move to another branch.
    /// </summary>
    public static IBlockTree WithCanonicalTip(this IBlockTree tree, Dictionary<Hash256, Block> blocks, Func<Hash256?> tip)
    {
        tree.FindHeader(Arg.Any<Hash256>(), Arg.Is<BlockTreeLookupOptions>(o => (o & BlockTreeLookupOptions.RequireCanonical) != 0), Arg.Any<ulong?>())
            .Returns(c =>
            {
                Hash256 hash = c.ArgAt<Hash256>(0);
                if (hash == GenesisHash) return tree.FindHeader(hash, BlockTreeLookupOptions.None);
                if (!blocks.TryGetValue(hash, out Block? wanted)) return null;
                Block? cursor = tip() is { } tipHash ? blocks.GetValueOrDefault(tipHash) : null;
                while (cursor is not null && cursor.Number > wanted.Number) cursor = blocks.GetValueOrDefault(cursor.ParentHash!);
                return cursor?.Hash == hash ? wanted.Header : null;
            });
        return tree;
    }
}
