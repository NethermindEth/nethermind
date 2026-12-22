// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.JsonRpc;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>Native reads beside what moves or closes the store: block imports, a restore, a shutdown.</summary>
[TestFixture]
[NonParallelizable]
public class ArkivChainReadsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // Long enough for a store that does not wait for a read to close under it.
    private static readonly TimeSpan Watched = TimeSpan.FromSeconds(1);

    private string _directory = null!;
    private Dictionary<Hash256, Block> _tree = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-reads-tests-" + Guid.NewGuid().ToString("N"));
        _tree = RabdiFixture.Blocks.ToDictionary(static b => b.Hash!);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static Block B(int number) => RabdiFixture.Blocks[number - 1];

    private ArkivChain Open(string name = "node", ulong checkpointInterval = 0) =>
        RabdiFixture.OpenChain(Path.Combine(_directory, name), new MemDb(), RabdiFixture.BlockTreeOver(_tree), checkpointInterval);

    /// <summary>
    /// Four readers ask while blocks are imported as a node imports them, each tip held over the store's head. Every
    /// answer is the one a node with nothing else to do gives at one of the heads the store had meanwhile.
    /// </summary>
    [Test]
    public void Reads_beside_imports_answer_as_they_do_between_imports()
    {
        int first = RabdiFixture.EntityBlockIndexes.First() + 2, last = RabdiFixture.Blocks.Count;
        Address owner = RabdiFixture.Blocks.Take(last).SelectMany(static b => b.Transactions.Skip(1)).GroupBy(static tx => tx.SenderAddress!).MaxBy(static g => g.Count())!.Key;
        Hash256 key = null!;
        Dictionary<ulong, string[]> expected = [];
        using (Node still = new(this, "still"))
        {
            for (int n = 1; n <= last; n++)
            {
                ArkivBlockResult result = still.Import(B(n));
                key ??= result.Entities.FirstOrDefault(static e => e.Json is not null).Key;
                if (n >= first) expected[still.Chain.Head.Number] = [.. Readers.Select(read => read(still, key!, owner)!)];
            }
        }

        using Node node = new(this, "node");
        for (int n = 1; n <= first; n++) node.Import(B(n));
        using CancellationTokenSource imported = new();
        Task<(HashSet<ulong> Heads, string? Wrong)>[] readers = [.. Enumerable.Range(0, Readers.Length).Select(reader => Task.Factory.StartNew<(HashSet<ulong>, string?)>(() =>
        {
            HashSet<ulong> heads = [];
            while (!imported.IsCancellationRequested)
            {
                ulong before = node.Chain.Head.Number;
                string? answer = Readers[reader](node, key, owner);
                ulong after = node.Chain.Head.Number;
                if (answer is null) continue;
                ulong? at = null;
                for (ulong n = before; n <= after; n++) if (expected[n][reader] == answer) at = n;
                if (at is null) return (heads, $"reader {reader} between {before} and {after}: {answer}");
                heads.Add(at.Value);
            }
            return (heads, null);
        }, TaskCreationOptions.LongRunning))];
        try
        {
            for (int n = first + 1; n <= last; n++)
            {
                node.Import(B(n));
                // As between two blocks on a node: reads are admitted while no import holds the lock.
                Thread.Sleep(1);
            }
        }
        finally
        {
            imported.Cancel();
            Task.WaitAll(readers);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Chain.Head, Is.EqualTo((B(last - 1).Number, B(last - 1).Hash!)));
            Assert.That(readers.Select(static r => r.Result.Wrong), Is.All.Null);
            Assert.That(readers.Select(static r => r.Result.Heads.Count), Is.All.GreaterThan(10), "each reader answered at many heads");
        }
    }

    /// <summary>What each reader asks: a query, an entity, an account, and a call for the owner's entity nonce (null when the tip it named is gone).</summary>
    private static readonly Func<Node, Hash256, Address, string?>[] Readers =
    [
        static (node, _, _) => Text(node.Rpc.arkiv_query("*")),
        static (node, key, _) => Text(node.Rpc.arkiv_getEntity(key)),
        static (node, _, owner) => node.Chain.Account(owner).ToString(),
        static (node, _, owner) =>
        {
            BlockHeader tip = node.Tip.Header;
            try
            {
                return node.Chain.Call(tip, new
                {
                    from = owner.ToString(),
                    to = RabdiFixture.ArkivAddress.ToString(),
                    data = "0x36917bfd000000000000000000000000" + owner.ToString(false, false),
                    value = "0x0",
                    gas = 1_000_000UL,
                    gasPrice = 0UL,
                    nonce = 0UL,
                    blockNumber = tip.Number,
                    timestamp = tip.Timestamp,
                    baseFee = 0UL,
                    blockGasLimit = tip.GasLimit,
                    beneficiary = Address.Zero.ToString(),
                }).GetRawText();
            }
            catch (ArkivNativeException e) when (e.Status == ArkivStatus.BadInput && e.Message.Contains("chain head only: requested") && node.Tip.Hash != tip.Hash)
            {
                return null;
            }
        },
    ];

    private static string Text(ResultWrapper<JsonElement?> response) =>
        response.Result.ResultType == ResultType.Success ? response.Data?.GetRawText() ?? "null" : $"{response.ErrorCode} {response.Result.Error}";

    /// <summary>A node that holds its tip, with the canonical head moved to each block once it is imported.</summary>
    private sealed class Node : IDisposable
    {
        private volatile Block? _tip;

        public Node(ArkivChainReadsTests test, string name)
        {
            IBlockTree tree = RabdiFixture.BlockTreeOver(test._tree);
            tree.Head.Returns(_ => _tip);
            Chain = RabdiFixture.OpenChain(Path.Combine(test._directory, name), new MemDb(), tree, holdHeadBlock: true);
            Rpc = new ArkivRpcModule(Chain, tree);
        }

        public ArkivChain Chain { get; }
        public ArkivRpcModule Rpc { get; }
        public Block Tip => _tip!;

        public ArkivBlockResult Import(Block block)
        {
            ArkivBlockResult result = Chain.Execute(block, commit: true);
            _tip = block;
            return result;
        }

        public void Dispose() => Chain.Dispose();
    }

    private static ulong QueriedAt(byte[] response) =>
        Convert.ToUInt64(JsonDocument.Parse(response).RootElement.GetProperty("result").GetProperty("blockNumber").GetString(), 16);

    /// <summary>A query at the store's head that runs <paramref name="first"/> before it reads.</summary>
    private static byte[] Query(ArkivChain chain, Action first) => chain.ReadStore(() =>
    {
        ulong head = chain.Head.Number;
        return (handle, commit) =>
        {
            first();
            return ArkivNative.Rpc(handle, commit, "arkiv_query", "[\"*\"]", head);
        };
    })!;

    [Test]
    public void A_held_up_read_does_not_delay_an_import()
    {
        using ArkivChain chain = Open();
        chain.Execute(B(1), commit: true);
        using ManualResetEventSlim started = new(), release = new();
        Task<byte[]> read = Task.Run(() => Query(chain, () =>
        {
            started.Set();
            release.Wait(Patience);
        }));
        Assert.That(started.Wait(Patience), Is.True);

        bool imported = Task.Run(() => chain.Execute(B(2), commit: true)).Wait(TimeSpan.FromSeconds(10));
        release.Set();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(imported, Is.True, "the block is imported while the read runs");
            Assert.That(read.Wait(Patience), Is.True);
            Assert.That(QueriedAt(read.Result), Is.EqualTo(2UL), "the read whose block is gone is answered at the new head");
        }
    }

    [Test]
    public void A_read_that_loses_its_block_twice_is_answered_under_the_lock()
    {
        using ArkivChain chain = Open();
        chain.Execute(B(1), commit: true);
        int tries = 0;
        List<bool> importedMeanwhile = [];
        Task import = Task.CompletedTask;

        byte[] response = Query(chain, () =>
        {
            Block next = B(++tries + 1);
            import = Task.Run(() => chain.Execute(next, commit: true));
            importedMeanwhile.Add(import.Wait(tries < 3 ? Patience : Watched));
        });

        Assert.That(import.Wait(Patience), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(importedMeanwhile, Is.EqualTo(new[] { true, true, false }), "the third try keeps the head from moving");
            Assert.That(QueriedAt(response), Is.EqualTo(3UL));
            Assert.That(chain.Head.Number, Is.EqualTo(4UL));
        }
    }

    [Test]
    public void Closing_the_store_waits_for_a_running_read([Values] bool restore)
    {
        using ArkivChain chain = Open(checkpointInterval: 10);
        for (int n = 1; n <= 15; n++) chain.Execute(B(n), commit: true);
        Block fork = RabdiFixture.Sibling(B(12));
        _tree[fork.Hash!] = fork;
        using ManualResetEventSlim started = new(), release = new();
        Task<byte[]> read = Task.Run(() => Query(chain, () =>
        {
            started.Set();
            release.Wait(Patience);
        }));
        Assert.That(started.Wait(Patience), Is.True);

        ulong opened = chain.Handle;
        Task closing = Task.Run(() =>
        {
            if (restore) chain.Execute(fork, commit: true);
            else chain.Dispose();
        });
        bool closedUnderTheRead = SpinWait.SpinUntil(() => chain.Handle != opened, Watched);
        release.Set();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(closedUnderTheRead, Is.False);
            Assert.That(read.Wait(Patience), Is.True);
            Assert.That(QueriedAt(read.Result), Is.EqualTo(15UL), "answered by the store it was admitted to");
            Assert.That(closing.Wait(Patience), Is.True);
            Assert.That(chain.Handle, Is.Not.EqualTo(opened));
        }
        if (restore) Assert.That(QueriedAt(Query(chain, static () => { })), Is.EqualTo(12UL), "the restored store is read");
        else Assert.That(() => chain.Account(Address.Zero), Throws.TypeOf<ArkivNativeException>(), "the closed store is not");
    }
}
