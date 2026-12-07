// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Arkiv.Execution;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Serialization.Rlp;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// What the registered producer of <see cref="ArkivHost"/> puts in a block: from its candidates, and from an explicit
/// list given to <c>testing_buildBlockV1</c> or <c>testing_commitBlockV1</c>. Every block it builds is one its import
/// takes.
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
    private static readonly PrivateKey PurgeKey = new("8b3a350cf5c34c9194ca3a545d4b54b69356a5f5a39d9c7f94a17e5f7f9a6c31");

    // Explicit lists---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Both testing methods build an explicit list exactly, after the block's own protocol purge: empty, all valid, or
    /// with that purge listed first; the block built imports. A list the block cannot carry as given is refused as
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

    // Forkchoice-------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A forkchoice update naming a new head, safe and finalized block whose payload attributes carry a withdrawal, which
    /// an Arkiv chain cannot take, moves all three markers and is then refused as invalid attributes (-38003), with no
    /// payload started. With an empty withdrawal list the same update starts a payload that imports. The handler is the
    /// one the Arkiv plugin puts over the stock one.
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
            Assert.That(result.ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidPayloadAttributes));
            Assert.That(await host.Container.Resolve<IPayloadPreparationService>().GetPayload(attributes.GetPayloadId(next.Header)), Is.Null, "no payload was started");
            return;
        }
        ResultWrapper<GetPayloadV4Result?> payload = await host.Engine.engine_getPayloadV4(Bytes.FromHexString(result.Data.PayloadId!));
        await host.Import(payload.Data!.ExecutionPayload.TryGetBlock().Data!);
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
