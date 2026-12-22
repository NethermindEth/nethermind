// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>A fixture over Rabdi's recorded blocks: each test has a directory and a block tree of its own.</summary>
public abstract class RabdiTestBase
{
    /// <summary>Single-row keys of the arkiv database.</summary>
    protected static readonly byte[] HeadKey = [0x05, (byte)'H'], PendingKey = [0x05, (byte)'P'], RestoreJournalKey = [0x05, (byte)'R'], UnknownHistoryKey = [0x05, (byte)'U'];

    protected string _directory = null!;
    /// <summary>What the tests' block trees know: every recorded block, and the ones a test adds.</summary>
    protected Dictionary<Hash256, Block> _tree = null!;

    [SetUp]
    public void SetUpDirectoryAndTree()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"arkiv-{GetType().Name}-{Guid.NewGuid():N}");
        _tree = RabdiFixture.Blocks.ToDictionary(static b => b.Hash!);
    }

    [TearDown]
    public void RemoveDirectory()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    protected static Block B(int number) => RabdiFixture.Blocks[number - 1];

    protected Block AddToTree(Block block)
    {
        _tree[block.Hash!] = block;
        return block;
    }

    /// <summary>Opens the chain over the test's store and <paramref name="db"/>, with <see cref="_tree"/> as its block tree unless one is given.</summary>
    protected ArkivChain OpenNode(IDb db, ulong checkpointInterval = 0, bool holdHeadBlock = false, bool entityHistory = true, IBlockTree? blockTree = null,
        ILogManager? logs = null, Func<string, long?>? availableSpace = null, TimeProvider? clock = null) =>
        RabdiFixture.OpenChain(RabdiFixture.Config(_directory, checkpointInterval, holdHeadBlock, entityHistory), new InitConfig { BaseDbPath = _directory }, db,
            blockTree ?? RabdiFixture.BlockTreeOver(_tree), logs, availableSpace, clock);

    /// <summary>A chain at block 120 with store copies at 50 and 100, and a sibling of block 101, whose import restores the copy at 100.</summary>
    protected (ArkivChain Chain, Block Fork) ImportWithTwoCopies(IDb db, IBlockTree? blockTree = null, ILogManager? logs = null, Func<string, long?>? availableSpace = null, TimeProvider? clock = null)
    {
        ArkivChain chain = OpenNode(db, checkpointInterval: 50, blockTree: blockTree, logs: logs, availableSpace: availableSpace, clock: clock);
        chain.ExecuteBlocks(1, 120);
        return (chain, AddToTree(RabdiFixture.Sibling(B(101))));
    }

    /// <summary>Both the recorded head and the live store's are <paramref name="block"/>.</summary>
    protected static void AssertHead(ArkivChain chain, Block block, string? message = null) =>
        Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((block.Number, block.Hash!), block.Hash!)), message);

    /// <summary>The block the live store's head names.</summary>
    protected static Hash256 NativeTag(ArkivChain chain) => new(ArkivNative.Head(chain.Handle).AsSpan(sizeof(ulong), Hash256.Size));

    /// <summary>The store copy of block <paramref name="number"/>.</summary>
    protected string CheckpointAt(int number) =>
        Directory.GetDirectories(Path.Combine(_directory, "store.checkpoints")).Single(d => Path.GetFileName(d).StartsWith($"{number:D12}-", StringComparison.Ordinal));

    /// <summary>Every row of <paramref name="db"/>, in key order.</summary>
    protected static string[] Rows(IDb db) =>
        [.. db.GetAll().Select(static row => $"{row.Key.ToHexString()}={row.Value?.ToHexString()}").Order(StringComparer.Ordinal)];

    protected static byte[] HeightBytes(ulong height)
    {
        byte[] bytes = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, height);
        return bytes;
    }

    protected static string? Text(byte[]? json) => json is null ? null : Encoding.UTF8.GetString(json);
}
