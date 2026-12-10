// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.State.Flat.History.Changesets;
using NUnit.Framework;
using FlatHistoryColumns = Nethermind.State.Flat.FlatHistoryColumns;

namespace Nethermind.Blockchain.Test;

public partial class BlockProcessorTests
{
    // Empty but present at the parent; the priority fees go to the block's beneficiary, AddressD, not to E.
    private static readonly Address EmptyAuthority = TestItem.PrivateKeyE.Address;
    private static readonly Address Counter = new("0x000000000000000000000000000000000000c0a1");
    private static readonly Address Probe = new("0x000000000000000000000000000000000000c0a2");
    private static readonly Address Sink = new("0x000000000000000000000000000000000000c0a3");
    // Created by the single sender's transactions 3 and 5; Doomed already holds 5 wei at the parent.
    private static readonly Address Doomed = ContractAddress.From(TestItem.AddressB, 3);
    private static readonly Address Deployed = ContractAddress.From(TestItem.AddressB, 5);

    public static IEnumerable<TestCaseData> ChangesetSeedGethTracers()
    {
        yield return Case(new GethTraceOptions { Tracer = "callTracer" }, "callTracer");
        yield return Case(new GethTraceOptions { Tracer = "prestateTracer" }, "prestateTracer");
        yield return Case(new GethTraceOptions { Tracer = "prestateTracer", TracerConfig = JsonDocument.Parse("{\"diffMode\":true}").RootElement }, "prestateTracerDiffMode");
        yield return Case(new GethTraceOptions { EnableMemory = true, EnableReturnData = true }, "structLogs");

        static TestCaseData Case(GethTraceOptions options, string name) =>
            new TestCaseData(options).SetName($"ChangesetSeed_WhenThePrefixDeletedDestroyedAndDeployedAccounts_ExecutesOnlyTheTargetAndMatchesTheReplay({name})");
    }

    [TestCaseSource(nameof(ChangesetSeedGethTracers))]
    public Task ChangesetSeed_WhenThePrefixDeletedDestroyedAndDeployedAccounts_ExecutesOnlyTheTargetAndMatchesTheReplay(GethTraceOptions options) =>
        AssertChangesetSeedsEachHardCaseLikeTheReplay((chain, block, target) => GethTracer(chain, block, options with { TxHash = target }), SerializeGeth, static trace => trace.TxHash);

    [Test]
    public Task ChangesetSeed_WhenThePrefixDeletedDestroyedAndDeployedAccountsParityStyle_ExecutesOnlyTheTargetAndMatchesTheReplay() =>
        AssertChangesetSeedsEachHardCaseLikeTheReplay<ParityLikeTxTrace>(
            (_, _, target) => _ => new ParityLikeBlockTracer(target, ParityTraceTypes.Trace | ParityTraceTypes.StateDiff | ParityTraceTypes.VmTrace),
            (chain, traces) => chain.JsonSerializer.Serialize(new ParityTxTraceFromReplay(traces, true)),
            static trace => trace.TransactionHash);

    /// <summary>Traces each transaction of the hard-case block alone, once replaying the transactions before it and once
    /// seeded from the block's changesets, and asserts that the seeded run executes only its target and returns the
    /// replay's trace.</summary>
    /// <remarks>Transaction 0 has an empty prefix, so the source is never asked for it: it is the control, executed alone
    /// on both sides.</remarks>
    private static async Task AssertChangesetSeedsEachHardCaseLikeTheReplay<TTrace>(
        Func<BasicTestBlockchain, Block, Hash256, Func<IWorldState, IBlockTracer<TTrace>>> tracerFor,
        Func<BasicTestBlockchain, IReadOnlyCollection<TTrace>, string> serialize,
        Func<TTrace, Hash256?> hashOf)
    {
        IReleaseSpec spec = Prague.Instance;
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        ChangesetPrefixStateSeedSource seeds = new(index);
        using BasicTestBlockchain chain = await CreatePrefixReplayChain(spec, seeds, builder => builder.WithGenesisPostProcessor((_, state) =>
        {
            state.CreateAccount(EmptyAuthority, 0);
            // The builder's own commit sweeps an empty new account (EIP-161); only a genesis commit keeps it.
            state.Commit(spec, isGenesis: true);
            state.CreateAccount(Doomed, 5);
            byte[] counterCode = [0x5f, 0x54, 0x60, 0x01, 0x01, 0x5f, 0x55, 0x00]; // slot 0 += 1
            state.CreateAccount(Counter, 0);
            state.InsertCode(Counter, counterCode, spec);
            // slots 0-2 = BALANCE, EXTCODEHASH and EXTCODESIZE of Doomed; slot 3 = 1 records that it ran
            byte[] probeCode = [0x73, .. Doomed.Bytes, 0x31, 0x5f, 0x55, 0x73, .. Doomed.Bytes, 0x3f, 0x60, 0x01, 0x55,
                0x73, .. Doomed.Bytes, 0x3b, 0x60, 0x02, 0x55, 0x60, 0x01, 0x60, 0x03, 0x55, 0x00];
            state.CreateAccount(Probe, 0);
            state.InsertCode(Probe, probeCode, spec);
        }));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = await AddHardCaseBlock(chain, parent, spec);
        AssertHardCaseState(chain, parent, block);
        IndexThroughTheCapture(chain, index, block, parent, spec);

        for (int i = 0; i < block.Transactions.Length; i++)
        {
            Hash256 target = block.Transactions[i].Hash!;
            ExecutionCounter replayed = new();
            ExecutionCounter seeded = new();
            IReadOnlyCollection<TTrace> expected = TraceOneThroughTraceEnvironment(chain, parent, block, target, tracerFor(chain, block, target), seeds: null, replayed);
            IReadOnlyCollection<TTrace> actual = TraceOneThroughTraceEnvironment(chain, parent, block, target, tracerFor(chain, block, target), seeds, seeded);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(expected.Select(hashOf), Is.EqualTo(new[] { target }), $"precondition: the replay of transaction {i} returns one trace, of its target");
                Assert.That(actual.Select(hashOf), Is.EqualTo(new[] { target }), $"the seeded run of transaction {i} returns one trace, of its target");
                Assert.That(replayed.Calls, Is.EqualTo(i + 1), $"precondition: the replay of transaction {i} executes its prefix");
                Assert.That(seeded.Calls, Is.EqualTo(1), i == 0
                    ? "transaction 0 has no prefix, so it is the control: the source is not asked and only the target executes"
                    : $"transaction {i} is seeded, so only it executes; a refused seed replays the prefix with the same trace, and this count is the only check that sees it");
                Assert.That(serialize(chain, actual), Is.EqualTo(serialize(chain, expected)), $"the seeded trace of transaction {i} must be byte-identical to the replay");
            }
        }
    }

    /// <summary>Builds a Prague child of <paramref name="parent"/> whose transactions remove, re-create, destroy and deploy
    /// accounts that later transactions read, and returns it once it is the chain's head.</summary>
    /// <remarks>One sender, so the block keeps the order: a touched empty account is removed (EIP-161) and then authorizes
    /// a delegation (EIP-7702), where the authority's existence decides the sender's gas and refund (the authority pays
    /// nothing); a creation at a funded address destroys itself (EIP-6780) before a probe reads the address; a deployed
    /// contract is called with the slot its constructor wrote. The child carries the Prague header and body fields, block
    /// processing on the parent fills its execution commitments, and it passes the suggested-block validation before it
    /// is suggested.</remarks>
    private static async Task<Block> AddHardCaseBlock(BasicTestBlockchain chain, BlockHeader parent, IReleaseSpec spec)
    {
        ulong chainId = chain.SpecProvider.ChainId;
        EthereumEcdsa ecdsa = new(chainId);
        // constructor: SSTORE(0, 7), then return the 7-byte runtime at offset 14: slot 0 += CALLVALUE
        byte[] deployInit = [0x60, 0x07, 0x5f, 0x55, 0x60, 0x07, 0x60, 0x0e, 0x5f, 0x39, 0x60, 0x07, 0x5f, 0xf3, 0x5f, 0x54, 0x34, 0x01, 0x5f, 0x55, 0x00];
        Transaction[] transactions =
        [
            Call(0, EmptyAuthority, 0),
            Build.A.Transaction.WithType(TxType.SetCode).WithChainId(chainId).WithTo(EmptyAuthority).WithNonce(1).WithGasLimit(1_000_000)
                .WithMaxFeePerGas(1.GWei).WithMaxPriorityFeePerGas(1)
                .WithAuthorizationCode(ecdsa.Sign(TestItem.PrivateKeyE, chainId, Counter, 0))
                .SignedAndResolved(ecdsa, TestItem.PrivateKeyB).TestObject,
            Call(2, EmptyAuthority, 0),
            Build.A.Transaction.WithCode([0x73, .. Sink.Bytes, 0xff]).WithValue(1).WithNonce(3).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
            Call(4, Probe, 0),
            Build.A.Transaction.WithCode(deployInit).WithNonce(5).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
            Call(6, Deployed, 3),
        ];

        // The block's body holds this very array, so its order is checked against a copy taken before the build.
        Hash256[] order = [.. transactions.Select(static tx => tx.Hash!)];
        Block built = Build.A.Block.WithParent(parent).WithDifficulty(1).WithBeneficiary(TestItem.AddressD)
            .WithBaseFeePerGas(BaseFeeCalculator.Calculate(parent, spec)).WithParentBeaconBlockRoot(Keccak.Zero)
            .WithBlobGasUsed(0).WithExcessBlobGas(0).WithWithdrawals([]).WithTransactions(transactions).TestObject;
        Block block;
        using (chain.MainWorldState.BeginScope(parent))
            block = chain.BlockProcessor.ProcessOne(built, ProcessingOptions.NoValidation, NullBlockTracer.Instance, spec, CancellationToken.None).Block;
        Assert.That(chain.Container.Resolve<IBlockValidator>().ValidateSuggestedBlock(block, parent, out string? error), Is.True,
            $"precondition: the block passes the suggested-block validation: {error}");
        Task head = chain.WaitForNewHeadWhere(b => b.Hash == block.Hash);
        Assert.That(chain.BlockTree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));
        await head;
        Assert.That(block.Transactions.Select(static tx => tx.Hash), Is.EqualTo(order),
            "precondition: the block must hold the scenario's transactions in its order");
        return block;

        static Transaction Call(ulong nonce, Address to, int value) =>
            Build.A.Transaction.WithTo(to).WithNonce(nonce).WithValue((UInt256)value).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
    }

    /// <summary>Each check guards a way the scenario could pass without exercising its case.</summary>
    private static void AssertHardCaseState(BasicTestBlockchain chain, BlockHeader parent, Block block)
    {
        Hash256 first = block.Transactions[0].Hash!;
        ParityLikeTxTrace touch = TraceOneThroughTraceEnvironment(chain, parent, block, first,
            _ => new ParityLikeBlockTracer(first, ParityTraceTypes.StateDiff), seeds: null, new ExecutionCounter()).Single();
        ParityStateChange<UInt256?>? removal = touch.StateChanges?.GetValueOrDefault(EmptyAuthority)?.Balance;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.StateReader.TryGetAccount(parent, EmptyAuthority, out AccountStruct empty) && empty.IsTotallyEmpty, Is.True,
                "precondition: the parent holds the empty account");
            Assert.That(chain.StateReader.GetBalance(parent, Doomed), Is.EqualTo((UInt256)5), "precondition: the destroyed address is funded at the parent");
            Assert.That(chain.StateReader.TryGetAccount(parent, Deployed, out _), Is.False, "precondition: the deployed address is missing at the parent");
            Assert.That(removal?.Before, Is.EqualTo((UInt256?)UInt256.Zero), "precondition: the replay of transaction 0 removes the touched empty account");
            Assert.That(removal?.After, Is.Null, "precondition: the replay of transaction 0 removes the touched empty account");
            Assert.That(chain.StateReader.TryGetAccount(block.Header, Doomed, out _), Is.False, "the creation destroyed itself");
            Assert.That(chain.StateReader.GetBalance(block.Header, Sink), Is.EqualTo((UInt256)6), "the destroyed account paid out its 5 + 1 wei");
            Assert.That(Storage(Probe, 4), Is.EqualTo(new UInt256[] { 0, 0, 0, 1 }), "the probe ran and read a missing account");
            Assert.That(Storage(EmptyAuthority, 1), Is.EqualTo(new UInt256[] { 2 }), "the delegated code ran twice in the re-created account");
            Assert.That(Storage(Deployed, 1), Is.EqualTo(new UInt256[] { 10 }), "the call added its 3 wei to the constructor's 7");
            Assert.That(new[] { TestItem.AddressB, EmptyAuthority, Counter, Probe, Sink, Doomed, Deployed }, Has.No.Member(block.Header.Beneficiary),
                "precondition: fees go to an account the scenario does not observe");
        }

        UInt256[] Storage(Address address, int slots)
        {
            UInt256[] values = new UInt256[slots];
            for (int i = 0; i < slots; i++) chain.StateReader.GetStorage(block.Header, address, (UInt256)i, out values[i]);
            return values;
        }
    }
}
