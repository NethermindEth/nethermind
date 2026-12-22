// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Arkiv.Execution;
using Nethermind.Blockchain;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Init.Modules;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// What the registered producer of <see cref="ArkivHost"/> puts in a block: from its candidates, and from an explicit
/// list given to <c>testing_buildBlockV1</c> or <c>testing_commitBlockV1</c>. The tests check that the blocks they build
/// from payload attributes Arkiv takes are admitted and imported; attributes carrying a withdrawal, which no Arkiv
/// import takes, get no block.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivProducerTests
{
    private static readonly PrivateKey Sender = ArkivHost.Keys[0];
    private static readonly PrivateKey Other = ArkivHost.Keys[1];
    private static readonly PrivateKey Third = ArkivHost.Keys[2];
    private static readonly Address Recipient = ArkivHost.Keys[8].Address;

    /// <summary>The protocol purge's key, which arkiv-reth publishes as protocol material; the dev genesis does not fund its account.</summary>
    internal static readonly PrivateKey PurgeKey = new("8b3a350cf5c34c9194ca3a545d4b54b69356a5f5a39d9c7f94a17e5f7f9a6c31");

    // Explicit lists---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Both testing methods build an explicit list exactly, after the block's own protocol purge: empty, all valid, or
    /// with that purge listed first; with these payload attributes (no withdrawal), the block <c>testing_buildBlockV1</c>
    /// builds imports. A list the block cannot carry as given is refused as
    /// invalid input, and nothing is committed: one holding a transaction the import refuses (a blob hash of another
    /// version), or a copy of the purge out of place. Letters: a and b transfers, p the block's purge, x the refused one.
    /// </summary>
    [TestCase("", true)]
    [TestCase("ab", true)]
    [TestCase("pa", true)]
    [TestCase("ax", false)]
    [TestCase("ap", false)]
    public async Task Builds_an_explicit_list_after_the_purge_or_refuses_it(string listed, bool accepted)
    {
        Transaction purge = ArkivPurge.Create(ArkivHost.ChainId, 1, []);
        Transaction[] list = [.. listed.Select(c => c switch
        {
            'a' => Transfer(Sender, 0, Recipient, 1),
            'b' => Transfer(Other, 0, Recipient, 1),
            'p' => purge,
            _ => BlobTransfer(Other, version: 2),
        })];
        byte[][] rlps = [.. list.Select(static tx => TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping))];
        Hash256[] expected = [purge.Hash!, .. list.Where(tx => tx != purge).Select(static tx => tx.Hash!)];

        await using (ArkivHost host = await ArkivHost.Start())
        {
            BlockHeader genesis = host.BlockTree.Head!.Header;
            ResultWrapper<object> built = await host.Testing.testing_buildBlockV1(genesis.Hash!, ArkivHost.NextAttributes(genesis), rlps, null);
            AssertOutcome(built.Result, built.ErrorCode, accepted);
            if (accepted)
            {
                Block block = ((GetPayloadV5Result)built.Data).ExecutionPayload.TryGetBlock().Data!;
                Assert.That(block.Transactions.Select(static tx => tx.Hash), Is.EqualTo(expected));
                PayloadStatusV1 status = await host.NewPayload(block);
                Assert.That(status.Status, Is.EqualTo(PayloadStatus.Valid), status.ValidationError);
            }
        }

        await using (ArkivHost host = await ArkivHost.Start())
        {
            BlockHeader genesis = host.BlockTree.Head!.Header;
            ResultWrapper<Hash256> committed = await host.Testing.testing_commitBlockV1(ArkivHost.NextAttributes(genesis), rlps, null);
            AssertOutcome(committed.Result, committed.ErrorCode, accepted);
            Block head = host.BlockTree.Head!;
            Assert.That(head.Hash, Is.EqualTo(accepted ? committed.Data : genesis.Hash));
            if (accepted) Assert.That(head.Transactions.Select(static tx => tx.Hash), Is.EqualTo(expected));
        }

        static void AssertOutcome(Result result, int errorCode, bool accepted)
        {
            Assert.That(result.ResultType, Is.EqualTo(accepted ? ResultType.Success : ResultType.Failure), result.Error);
            if (!accepted) Assert.That(errorCode, Is.EqualTo(ErrorCodes.InvalidInput));
        }
    }

    // Candidates-------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A candidate the block's import would refuse (a blob hash of another version) is skipped while building from
    /// candidates; the rest go in, and the block imports.
    /// </summary>
    [Test]
    public async Task Skips_a_candidate_the_import_would_refuse()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Transaction refused = BlobTransfer(Other, version: 2);
        Transaction transfer = Transfer(Sender, 0, Recipient, 1);

        Block block = await host.Produce(refused, transfer);

        Assert.That(block.Transactions.Skip(1).Select(static tx => tx.Hash), Is.EqualTo(new[] { transfer.Hash }));
        await host.Import(block);
    }

    /// <summary>
    /// The protocol purge's address may send an ordinary transfer, which goes in beside the block's one purge. Another
    /// protocol purge for the block among the candidates (one naming a key, and a copy of the block's own) is dropped, and
    /// a purgeExpired call from another sender is an ordinary candidate, refused by Arkiv's executor.
    /// </summary>
    [Test]
    public async Task Takes_a_transfer_from_the_purge_sender_beside_the_one_purge()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Assert.That(PurgeKey.Address, Is.EqualTo(ArkivPurge.Sender));
        await host.ProduceAndImport(Transfer(Sender, 0, ArkivPurge.Sender, Unit.Ether));

        Transaction copy = ArkivPurge.Create(ArkivHost.ChainId, 2, []);
        Transaction another = ArkivPurge.Create(ArkivHost.ChainId, 2, [Keccak.Compute("no such entity")]);
        Transaction impostor = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithChainId(ArkivHost.ChainId)
            .WithNonce(0)
            .WithTo(ArkivPurge.Arkiv)
            .WithData(ArkivPurge.Calldata([]))
            .WithGasLimit(ArkivPurge.GasLimit)
            .WithMaxFeePerGas(10 * Unit.GWei)
            .WithMaxPriorityFeePerGas(0)
            .SignedAndResolved(ArkivHost.Ecdsa, Other)
            .TestObject;
        Transaction own = Transfer(PurgeKey, 0, Recipient, 1);

        Block block = await host.Produce(another, copy, impostor, own);

        Assert.That(block.Transactions.Select(static tx => tx.Hash), Is.EqualTo(new[] { copy.Hash, own.Hash }));
        await host.Import(block);
        Assert.That(host.Receipts(block).Single(r => r.TxHash == own.Hash).StatusCode, Is.EqualTo(StatusCode.Success));
    }

    /// <summary>
    /// The byte budget counts what the block already holds: with 1 KiB, the purge and a transfer in, a candidate filling
    /// the rest exactly goes in, and one a byte longer (still within an empty block's budget) is skipped as the core
    /// picker skips it (its gas above a transfer's), so a later transfer that fits still goes in.
    /// </summary>
    [TestCase(0, true)]
    [TestCase(1, false)]
    public async Task A_candidate_counts_against_the_bytes_already_in_the_block(int over, bool taken)
    {
        await using ArkivHost host = await ArkivHost.Start(static blocks => blocks.BlockProductionMaxTxKilobytes = 1);
        Transaction first = Transfer(Sender, 0, Recipient, 1);
        Transaction last = Transfer(Third, 0, Recipient, 1);
        long purge = ArkivPurge.Create(ArkivHost.ChainId, 1, []).GetLength();
        Transaction filler = Filler(Other, 1024 - purge - first.GetLength() + over);

        Block block = await host.Produce(first, filler, last);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(purge + filler.GetLength(), Is.LessThanOrEqualTo(1024), "it fits beside the purge alone");
            Assert.That(block.Transactions.Contains(first), Is.True);
            Assert.That(block.Transactions.Contains(filler), Is.EqualTo(taken));
            Assert.That(block.Transactions.Contains(last), Is.EqualTo(!taken));
        }
        await host.Import(block);
    }

    // Kept builds------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A block that is built and not kept (a payload build, <c>testing_buildBlockV1</c>) leaves no root mapping: it gets
    /// its mapping when it is imported.
    /// </summary>
    [Test]
    public async Task A_discarded_build_maps_no_root()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Transaction transfer = Transfer(Sender, 0, Recipient, 1);
        BlockHeader genesis = host.BlockTree.Head!.Header;
        Block produced = await host.Produce(transfer);
        ResultWrapper<object> built = await host.Testing.testing_buildBlockV1(genesis.Hash!, ArkivHost.NextAttributes(genesis), [Encode(transfer)], null);
        Assert.That(built.Result.ResultType, Is.EqualTo(ResultType.Success), built.Result.Error);
        Block fromTesting = ((GetPayloadV5Result)built.Data).ExecutionPayload.TryGetBlock().Data!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Chain.TrieRootOf(produced.Hash), Is.Null);
            Assert.That(host.Chain.TrieRootOf(fromTesting.Hash), Is.Null);
        }

        await host.Import(produced);
        Assert.That(host.Chain.TrieRootOf(produced.Hash), Is.Not.Null);
    }

    /// <summary>
    /// A transfer <c>testing_commitBlockV1</c> makes canonical without importing it leaves the account trie and the root
    /// mapping an ordinary import of the same block gives: the recipient's balance, the sender's nonce and the trie root
    /// match a second node that imported the block, and the mapping is written to the node's managed database, with
    /// nothing left owed for the block (both read back from that database, not from a node reopened over it). The next
    /// block then builds and imports over it.
    /// </summary>
    [Test]
    public async Task A_committed_block_gets_the_accounts_and_root_mapping_its_import_gives()
    {
        await using ArkivHost committing = await ArkivHost.Start();
        await using ArkivHost importing = await ArkivHost.Start();
        BlockHeader genesis = committing.BlockTree.Head!.Header;

        ResultWrapper<Hash256> committed = await committing.Testing.testing_commitBlockV1(ArkivHost.NextAttributes(genesis), [Encode(Transfer(Sender, 0, Recipient, 5))], null);
        Assert.That(committed.Result.ResultType, Is.EqualTo(ResultType.Success), committed.Result.Error);
        Block block = committing.BlockTree.FindBlock(committed.Data)!;
        await importing.Import(block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(committing.BlockTree.Head!.Hash, Is.EqualTo(block.Hash));
            Assert.That(committing.TrieAccount(block.Header, Recipient), Is.EqualTo(importing.TrieAccount(block.Header, Recipient)));
            Assert.That(committing.TrieAccount(block.Header, Recipient).Balance, Is.EqualTo(committing.TrieAccount(genesis, Recipient).Balance + 5));
            Assert.That(committing.TrieAccount(block.Header, Sender.Address).Nonce, Is.EqualTo(1));
            Assert.That(committing.TrieAccount(block.Header, Sender.Address), Is.EqualTo(importing.TrieAccount(block.Header, Sender.Address)));
            Assert.That(committing.Chain.TrieRootOf(block.Hash), Is.EqualTo(importing.Chain.TrieRootOf(block.Hash)).And.Not.Null);
            Assert.That(WrittenRoot(committing, block.Hash!), Is.EqualTo(importing.Chain.TrieRootOf(block.Hash)), "written");
            Assert.That(OwedRoot(committing, block.Hash!), Is.Null, "settled: nothing is left owed");
        }

        Block next = await committing.ProduceAndImport(Transfer(Sender, 1, Recipient, 1));
        await importing.Import(next);
        Assert.That(committing.TrieAccount(next.Header, Recipient), Is.EqualTo(importing.TrieAccount(next.Header, Recipient)));
    }

    /// <summary>
    /// A <c>testing_commitBlockV1</c> list the block cannot carry (one transfer the executor refuses for its nonce) is
    /// refused, and the block built for it is not kept: the canonical head and its accounts stay as they were, and the
    /// candidate is not mapped. The same block, built again by <c>testing_buildBlockV1</c> from the list it could carry,
    /// has the candidate's hash; committed from that list, it is kept and mapped.
    /// </summary>
    [Test]
    public async Task A_refused_commit_keeps_the_head_and_maps_nothing()
    {
        await using ArkivHost host = await ArkivHost.Start();
        BlockHeader head = host.BlockTree.Head!.Header;
        (bool, UInt256, ulong)[] accounts = [.. new[] { Sender.Address, Other.Address, Recipient }.Select(a => host.TrieAccount(head, a))];
        PayloadAttributes attributes = ArkivHost.NextAttributes(head);
        byte[] taken = Encode(Transfer(Other, 0, Recipient, 7));

        ResultWrapper<Hash256> refused = await host.Testing.testing_commitBlockV1(attributes, [taken, Encode(Transfer(Sender, 5, Recipient, 1))], null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(refused.ErrorCode, Is.EqualTo(ErrorCodes.InvalidInput));
        }
        ResultWrapper<object> built = await host.Testing.testing_buildBlockV1(head.Hash!, attributes, [taken], null);
        Block candidate = ((GetPayloadV5Result)built.Data).ExecutionPayload.TryGetBlock().Data!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.BlockTree.Head!.Hash, Is.EqualTo(head.Hash));
            Assert.That(new[] { Sender.Address, Other.Address, Recipient }.Select(a => host.TrieAccount(head, a)), Is.EqualTo(accounts));
            Assert.That(host.Chain.TrieRootOf(candidate.Hash), Is.Null, "the refused candidate is not mapped");
            Assert.That(OwedRoot(host, candidate.Hash!), Is.Null, "dropped: nothing is left owed");
        }

        ResultWrapper<Hash256> committed = await host.Testing.testing_commitBlockV1(attributes, [taken], null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(committed.Data, Is.EqualTo(candidate.Hash), "the candidate the refused call built");
            Assert.That(host.Chain.TrieRootOf(candidate.Hash), Is.Not.Null);
            Assert.That(WrittenRoot(host, candidate.Hash!), Is.EqualTo(host.Chain.TrieRootOf(candidate.Hash)), "written");
            Assert.That(OwedRoot(host, candidate.Hash!), Is.Null, "settled: nothing is left owed");
        }
    }

    /// <summary>
    /// A block <c>testing_commitBlockV1</c> made canonical keeps its root mapping though writing the mapping failed once
    /// the block was canonical (the call then ends with that storage error): a chain opened afterwards over the node's
    /// store and a copy of its managed database, as it was when the call ended, reads the block's root. Without the
    /// failure, the same.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_committed_block_keeps_its_root_though_writing_it_failed(bool fail)
    {
        ArkivRootMapTests.RootWriteFailingDb db = new();
        MemDb copy;
        string store = Path.Combine(Path.GetTempPath(), $"arkiv-committed-root-{Guid.NewGuid():N}");
        Hash256 hash;
        Hash256? root;
        try
        {
            await using (ArkivHost host = await ArkivHost.Start(null, arkiv => arkiv.StoreDirectory = store, db))
            {
                BlockHeader genesis = host.BlockTree.Head!.Header;
                db.FailNextRootWrite = fail;
                string outcome;
                try
                {
                    ResultWrapper<Hash256> committed = await host.Testing.testing_commitBlockV1(ArkivHost.NextAttributes(genesis), [Encode(Transfer(Sender, 0, Recipient, 1))], null);
                    outcome = committed.Result.ResultType.ToString();
                }
                catch (IOException)
                {
                    outcome = "storage error";
                }

                Block head = host.BlockTree.Head!;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(outcome, Is.EqualTo(fail ? "storage error" : nameof(ResultType.Success)));
                    Assert.That(head.Number, Is.EqualTo(1), "canonical");
                }
                hash = head.Hash!;
                root = host.Chain.TrieRootOf(hash);
                copy = MemDb.CopyFrom(db);
            }

            ArkivConfig config = new() { Enabled = true, GenesisFile = ArkivHost.GenesisFile, StoreDirectory = store };
            using ArkivChain reopened = new(config, new InitConfig(), copy, new Lazy<IBlockTree>(() => Substitute.For<IBlockTree>()), ArkivHost.Ecdsa, LimboLogs.Instance);
            Assert.That(reopened.TrieRootOf(hash), Is.EqualTo(root).And.Not.Null);
        }
        finally
        {
            if (Directory.Exists(store)) Directory.Delete(store, recursive: true);
        }
    }

    // Read-only runs---------------------------------------------------------------------------------------------------

    /// <summary>
    /// A read-only run of a block maps no root, and a refused witness changes no mapping. With "receipts", a receipt
    /// regeneration runs each block read-only: a block <c>testing_commitBlockV1</c> made canonical, read before anything
    /// is built over it (the store does not hold it yet, so its run is dry), keeps the mapping it was given and the
    /// accounts under it, and a block that was only built, never imported, read the same way, stays unmapped. With
    /// "witness", the reader runs no block: an Arkiv node refuses to build a witness (an
    /// <see cref="RpcErrorException"/>, see <see cref="ArkivWitnessTests"/>) before the block is executed, and the case
    /// checks what the refusals leave: the committed block's root, as read and as written, and its sender's nonce, and
    /// no mapping for the built block.
    /// </summary>
    [TestCase("witness")]
    [TestCase("receipts")]
    public async Task A_read_only_run_maps_no_root(string reader)
    {
        await using ArkivHost host = await ArkivHost.Start();
        BlockHeader genesis = host.BlockTree.Head!.Header;
        ResultWrapper<Hash256> committed = await host.Testing.testing_commitBlockV1(ArkivHost.NextAttributes(genesis), [Encode(Transfer(Sender, 0, Recipient, 5))], null);
        Assert.That(committed.Result.ResultType, Is.EqualTo(ResultType.Success), committed.Result.Error);
        Block block = host.BlockTree.FindBlock(committed.Data)!;
        Hash256 root = host.Chain.TrieRootOf(block.Hash)!;

        ReadOnlyRun(host, block, reader);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Chain.TrieRootOf(block.Hash), Is.EqualTo(root));
            Assert.That(WrittenRoot(host, block.Hash!), Is.EqualTo(root));
            Assert.That(host.TrieAccount(block.Header, Sender.Address).Nonce, Is.EqualTo(1));
        }

        Block built = await host.Produce(Transfer(Sender, 1, Recipient, 1));
        ReadOnlyRun(host, built, reader);

        Assert.That(host.Chain.TrieRootOf(built.Hash), Is.Null, "a block only read is not mapped");
    }

    private static void ReadOnlyRun(ArkivHost host, Block block, string reader)
    {
        if (reader == "receipts")
        {
            using ILifetimeScope scope = host.Container.BeginLifetimeScope(static builder => builder.RegisterModule(new ReceiptRegenerationModule()));
            scope.Resolve<ReceiptsRegenerator>().TryRegenerate(block, out _);
            return;
        }

        // Refused before the block runs; what the case checks is what the refusal leaves.
        Assert.Throws<RpcErrorException>(() => host.Container.Resolve<BlockWitnessGenerator>().Generate(block));
    }

    /// <summary>The trie root written for <paramref name="blockHash"/> to <paramref name="host"/>'s managed database, read from it directly.</summary>
    private static Hash256? WrittenRoot(ArkivHost host, Hash256 blockHash) => Read(host, 0x02, blockHash);

    /// <summary>
    /// The trie root a kept build of <paramref name="blockHash"/> still owes in <paramref name="host"/>'s managed database
    /// (written before its block could become canonical, gone once the build is settled), read from it directly.
    /// </summary>
    private static Hash256? OwedRoot(ArkivHost host, Hash256 blockHash) => Read(host, 0x06, blockHash);

    private static Hash256? Read(ArkivHost host, byte prefix, Hash256 blockHash)
    {
        // The managed database's key for a block's mapping: its prefix, then the block hash.
        byte[] key = [prefix, .. blockHash.Bytes];
        return host.Container.ResolveKeyed<IDb>(ArkivModule.DbName).Get(key) is { } root ? new Hash256(root) : null;
    }

    // Withdrawals------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Payload attributes carrying a consensus-layer withdrawal, which every Arkiv import refuses, get no block from
    /// either testing method, with an explicit list (empty or not) or from the candidates: nothing is built, committed
    /// or mapped, and the head stays. With an empty withdrawal list the same calls build and commit the block.
    /// </summary>
    [TestCase(1, "", false)]
    [TestCase(1, "a", false)]
    [TestCase(1, null, false)]
    [TestCase(0, "", true)]
    public async Task A_testing_block_with_a_withdrawal_is_refused_as_its_import_refuses_it(int withdrawals, string? listed, bool accepted)
    {
        await using ArkivHost host = await ArkivHost.Start();
        BlockHeader genesis = host.BlockTree.Head!.Header;
        PayloadAttributes attributes = ArkivHost.NextAttributes(genesis);
        attributes.Withdrawals = [.. Enumerable.Range(0, withdrawals).Select(static i => new Withdrawal { Index = (ulong)i, ValidatorIndex = 1, Address = Recipient, AmountInGwei = 1 })];
        byte[][]? list = listed?.Select(_ => Encode(Transfer(Sender, 0, Recipient, 1))).ToArray();

        ResultWrapper<object> built = await host.Testing.testing_buildBlockV1(genesis.Hash!, attributes, list, null);
        ResultWrapper<Hash256> committed = await host.Testing.testing_commitBlockV1(attributes, list, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(built.Result.ResultType, Is.EqualTo(accepted ? ResultType.Success : ResultType.Failure), built.Result.Error);
            Assert.That(committed.Result.ResultType, Is.EqualTo(accepted ? ResultType.Success : ResultType.Failure), committed.Result.Error);
            Assert.That(host.BlockTree.Head!.Number, Is.EqualTo(accepted ? 1 : 0));
            if (accepted) Assert.That(host.Chain.TrieRootOf(committed.Data), Is.Not.Null);
        }
    }

    // Forkchoice-------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A forkchoice update naming a new head, safe and finalized block whose payload attributes carry a withdrawal, which
    /// an Arkiv chain cannot take, moves all three markers and is then refused as invalid attributes (-38003), with no
    /// payload started. With an empty withdrawal list the same update starts a payload that imports. The test puts an
    /// <see cref="ArkivForkchoiceUpdatedHandler"/> over the handler the node has registered and checks the refusal it
    /// adds and the markers the inner handler moves; that the plugin registers this handler is checked at startup
    /// (<c>ArkivStartupTests</c>).
    /// </summary>
    [TestCase(1, false)]
    [TestCase(0, true)]
    public async Task A_forkchoice_update_with_withdrawals_moves_the_markers_and_refuses_the_attributes(int withdrawals, bool accepted)
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block[] chain = [await host.ProduceAndImport(), await host.ProduceAndImport(), await host.ProduceAndImport()];
        IForkchoiceUpdatedHandler handler = new ArkivForkchoiceUpdatedHandler(host.Container.Resolve<IForkchoiceUpdatedHandler>(), host.Container.Resolve<ISpecProvider>());
        ResultWrapper<ForkchoiceUpdatedV1Result> start = await handler.Handle(new ForkchoiceStateV1(chain[2].Hash!, chain[0].Hash!, chain[1].Hash!), null, 3);
        Assert.That(start.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        Block next = await host.Produce();
        Assert.That((await host.NewPayload(next)).Status, Is.EqualTo(PayloadStatus.Valid));

        PayloadAttributes attributes = ArkivHost.NextAttributes(next.Header);
        attributes.Withdrawals = [.. Enumerable.Range(0, withdrawals).Select(static i => new Withdrawal { Index = (ulong)i, ValidatorIndex = 1, Address = Recipient, AmountInGwei = 1 })];
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await handler.Handle(new ForkchoiceStateV1(next.Hash!, chain[1].Hash!, chain[2].Hash!), attributes, 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(accepted ? ResultType.Success : ResultType.Failure), result.Result.Error);
            Assert.That(host.BlockTree.Head!.Hash, Is.EqualTo(next.Hash));
            Assert.That(host.BlockTree.SafeHash, Is.EqualTo(chain[2].Hash));
            Assert.That(host.BlockTree.FinalizedHash, Is.EqualTo(chain[1].Hash));
        }
        if (!accepted)
        {
            IBlockProductionContext? started = await host.Container.Resolve<IPayloadPreparationService>().GetPayload(attributes.GetPayloadId(next.Header));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidPayloadAttributes));
                Assert.That(started, Is.Null, "no payload was started");
            }
            return;
        }
        ResultWrapper<GetPayloadV4Result?> payload = await host.Engine.engine_getPayloadV4(Bytes.FromHexString(result.Data.PayloadId!));
        await host.Import(payload.Data!.ExecutionPayload.TryGetBlock().Data!);
    }

    /// <summary>
    /// An update with withdrawals whose forkchoice state does not apply (the stock handler fails it, or answers
    /// <c>SYNCING</c> or <c>INVALID</c>) is answered as the stock handler answered it, which got the state without the
    /// attributes: only an update that applied is refused for its withdrawals.
    /// </summary>
    [TestCase("failure")]
    [TestCase("syncing")]
    [TestCase("invalid")]
    public async Task A_forkchoice_update_with_withdrawals_that_does_not_apply_is_answered_as_it_came(string outcome)
    {
        ResultWrapper<ForkchoiceUpdatedV1Result> answer = outcome switch
        {
            "failure" => ForkchoiceUpdatedV1Result.Error("unknown finalized block", MergeErrorCodes.InvalidForkchoiceState),
            "syncing" => ForkchoiceUpdatedV1Result.Syncing,
            _ => ForkchoiceUpdatedV1Result.Invalid(Keccak.Zero),
        };
        IForkchoiceUpdatedHandler stock = Substitute.For<IForkchoiceUpdatedHandler>();
        stock.Handle(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>(), Arg.Any<int>()).Returns(answer);
        ForkchoiceStateV1 state = new(Keccak.Compute("head"), Keccak.Compute("finalized"), Keccak.Compute("safe"));
        PayloadAttributes attributes = new()
        {
            Timestamp = 2,
            PrevRandao = Keccak.Zero,
            SuggestedFeeRecipient = Recipient,
            Withdrawals = [new Withdrawal { Index = 0, ValidatorIndex = 1, Address = Recipient, AmountInGwei = 1 }],
            ParentBeaconBlockRoot = Keccak.Zero,
        };

        ResultWrapper<ForkchoiceUpdatedV1Result> result = await new ArkivForkchoiceUpdatedHandler(stock, new TestSpecProvider(Prague.Instance)).Handle(state, attributes, 3);

        Assert.That(result, Is.SameAs(answer));
        await stock.Received(1).Handle(state, Arg.Is<PayloadAttributes?>(static a => a == null), 3);
    }

    // Helpers ---------------------------------------------------------------------------------------------------------

    private static byte[] Encode(Transaction tx) => TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping);

    private static Transaction Transfer(PrivateKey from, ulong nonce, Address to, UInt256 value, byte[]? data = null) => Build.A.Transaction
        .WithType(TxType.EIP1559)
        .WithChainId(ArkivHost.ChainId)
        .WithNonce(nonce)
        .WithTo(to)
        .WithValue(value)
        .WithData(data ?? [])
        // Arkiv's executor charges at least the calldata floor (EIP-7623), 10 gas a zero byte.
        .WithGasLimit(21_000 + 10 * (ulong)(data?.Length ?? 0))
        .WithMaxFeePerGas(10 * Unit.GWei)
        .WithMaxPriorityFeePerGas(Unit.GWei)
        .SignedAndResolved(ArkivHost.Ecdsa, from)
        .TestObject;

    /// <summary>A type-3 transfer from <paramref name="from"/>'s first nonce, carrying one blob hash of <paramref name="version"/>.</summary>
    private static Transaction BlobTransfer(PrivateKey from, byte version)
    {
        byte[] hash = new byte[32];
        hash[0] = version;
        return Build.A.Transaction
            .WithType(TxType.Blob)
            .WithChainId(ArkivHost.ChainId)
            .WithNonce(0)
            .WithTo(Recipient)
            .WithValue(1)
            .WithGasLimit(21_000)
            .WithMaxFeePerGas(10 * Unit.GWei)
            .WithMaxPriorityFeePerGas(Unit.GWei)
            .WithMaxFeePerBlobGas(Unit.GWei)
            .WithBlobVersionedHashes([hash])
            .SignedAndResolved(ArkivHost.Ecdsa, from)
            .TestObject;
    }

    /// <summary>A transfer from <paramref name="from"/>'s first nonce, padded with zero bytes to <paramref name="length"/> bytes.</summary>
    private static Transaction Filler(PrivateKey from, long length)
    {
        int data = (int)length - Transfer(from, 0, Recipient, 1).GetLength();
        for (int attempt = 0; attempt < 8; attempt++)
        {
            Transaction tx = Transfer(from, 0, Recipient, 1, new byte[data]);
            long missing = length - tx.GetLength();
            if (missing == 0) return tx;
            data += (int)missing;
        }
        throw new InvalidOperationException($"no transfer of {length} bytes");
    }
}
