// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Rpc;
using Nethermind.Config;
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
/// What the registered producer of <see cref="ArkivHost"/> puts in a block, and what a build leaves behind. The tests
/// check that the blocks they build from payload attributes Arkiv takes are admitted and imported; attributes carrying a
/// withdrawal, which no Arkiv import takes, get no block.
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

    // Testing namespace------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>testing_buildBlockV1</c> refuses an explicit list, empty or not, and <c>testing_commitBlockV1</c> is refused
    /// with any: each names what to do instead, and the head stays. (That a null list builds a block that imports is
    /// <see cref="A_build_maps_no_root_until_its_block_is_imported"/>'s to check.)
    /// </summary>
    [TestCase(null)]
    [TestCase(0)]
    [TestCase(1)]
    public async Task The_testing_namespace_takes_no_list_and_commits_no_block(int? listed)
    {
        await using ArkivHost host = await ArkivHost.Start();
        BlockHeader genesis = host.BlockTree.Head!.Header;
        PayloadAttributes attributes = ArkivHost.NextAttributes(genesis);
        byte[][]? list = listed is { } count
            ? [.. Enumerable.Range(0, count).Select(static _ => TxDecoder.Instance.Encode(Transfer(Sender, 0, Recipient, 1), RlpBehaviors.SkipTypedWrapping))]
            : null;

        ResultWrapper<object> built = await host.Testing.testing_buildBlockV1(genesis.Hash!, attributes, list);
        ResultWrapper<Hash256> committed = await host.Testing.testing_commitBlockV1(attributes, list);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((built.ErrorCode, built.Result.Error), Is.EqualTo(list is null ? (0, null) : (ErrorCodes.InvalidInput, ArkivTestingRpcModule.ListNotSupported)));
            Assert.That((committed.ErrorCode, committed.Result.Error), Is.EqualTo((ErrorCodes.MethodNotFound, ArkivTestingRpcModule.CommitNotSupported)));
            Assert.That(host.BlockTree.Head!.Hash, Is.EqualTo(genesis.Hash));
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

    // Root mappings----------------------------------------------------------------------------------------------------

    /// <summary>
    /// A build maps no root, on a state of its own or on the node's main state
    /// (<see cref="IBlocksConfig.BuildBlocksOnMainState"/>): its block's import does, with the accounts the block wrote. The
    /// next block, which <c>testing_buildBlockV1</c> builds from the pool (a null list), imports over it.
    /// </summary>
    [Test]
    public async Task A_build_maps_no_root_until_its_block_is_imported([Values] bool onMainState)
    {
        await using ArkivHost host = await ArkivHost.Start(blocks => blocks.BuildBlocksOnMainState = onMainState);
        BlockHeader genesis = host.BlockTree.Head!.Header;

        Block block = await host.Produce(Transfer(Sender, 0, Recipient, 5));
        Hash256? builtRoot = host.Chain.TrieRootOf(block.Hash);
        await host.Import(block);
        ResultWrapper<object> built = await host.Testing.testing_buildBlockV1(block.Hash!, ArkivHost.NextAttributes(block.Header), null);
        Assert.That(built.Result.ResultType, Is.EqualTo(ResultType.Success), built.Result.Error);
        Block next = ((GetPayloadV5Result)built.Data).ExecutionPayload.TryGetBlock().Data!;
        Hash256? nextBuiltRoot = host.Chain.TrieRootOf(next.Hash);
        await host.Import(next);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(builtRoot, Is.Null, "built, not imported");
            Assert.That(nextBuiltRoot, Is.Null, "built by the testing namespace, not imported");
            Assert.That(WrittenRoot(host, block.Hash!), Is.Not.Null.And.EqualTo(host.Chain.TrieRootOf(block.Hash)), "imported");
            Assert.That(WrittenRoot(host, next.Hash!), Is.Not.Null.And.EqualTo(host.Chain.TrieRootOf(next.Hash)), "imported");
            Assert.That(host.TrieAccount(block.Header, Recipient).Balance, Is.EqualTo(host.TrieAccount(genesis, Recipient).Balance + 5));
            Assert.That(host.TrieAccount(next.Header, Recipient), Is.EqualTo(host.TrieAccount(block.Header, Recipient)));
            Assert.That(host.TrieAccount(next.Header, Sender.Address).Nonce, Is.EqualTo(1));
        }
    }

    /// <summary>
    /// A read-only run of a block maps no root, and a refused witness changes no mapping. With "receipts", a receipt
    /// regeneration runs each block read-only: an imported block keeps the mapping its import gave it and the accounts
    /// under it, and a block that was only built, never imported, stays unmapped. With "witness", the reader runs no
    /// block: an Arkiv node refuses to build a witness (an <see cref="RpcErrorException"/>, see
    /// <see cref="ArkivWitnessTests"/>) before the block is executed, and the case checks what the refusals leave: the
    /// imported block's root, as read and as written, and its sender's nonce, and no mapping for the built block.
    /// </summary>
    [TestCase("witness")]
    [TestCase("receipts")]
    public async Task A_read_only_run_maps_no_root(string reader)
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block block = await host.ProduceAndImport(Transfer(Sender, 0, Recipient, 5));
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
    private static Hash256? WrittenRoot(ArkivHost host, Hash256 blockHash)
    {
        // The managed database's key for a block's mapping: its prefix, then the block hash.
        byte[] key = [0x02, .. blockHash.Bytes];
        return host.Container.ResolveKeyed<IDb>(ArkivModule.DbName).Get(key) is { } root ? new Hash256(root) : null;
    }

    // Withdrawals------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Payload attributes carrying a consensus-layer withdrawal, which every Arkiv import refuses, get no block from
    /// <c>testing_buildBlockV1</c>. With an empty withdrawal list the same call builds one.
    /// </summary>
    [TestCase(1, false)]
    [TestCase(0, true)]
    public async Task A_testing_block_with_a_withdrawal_is_refused_as_its_import_refuses_it(int withdrawals, bool accepted)
    {
        await using ArkivHost host = await ArkivHost.Start();
        BlockHeader genesis = host.BlockTree.Head!.Header;
        PayloadAttributes attributes = ArkivHost.NextAttributes(genesis);
        attributes.Withdrawals = [.. Enumerable.Range(0, withdrawals).Select(static i => new Withdrawal { Index = (ulong)i, ValidatorIndex = 1, Address = Recipient, AmountInGwei = 1 })];

        ResultWrapper<object> built = await host.Testing.testing_buildBlockV1(genesis.Hash!, attributes, null);

        Assert.That(built.Result.ResultType, Is.EqualTo(accepted ? ResultType.Success : ResultType.Failure), built.Result.Error);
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
