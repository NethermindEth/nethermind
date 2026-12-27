// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Evm.Tracing;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.Fork;

public class ForkReplayRpcTests
{
    private const ulong F = 2;
    private const string Refusal = "at or below the fork block";

    private BasicTestBlockchain _chain = null!;

    [TearDown]
    public void TearDown() => _chain?.Dispose();

    [Test]
    [CancelAfter(30_000)]
    public async Task Rpc_TraceBlockAtOrBelowF_ReturnsClearError([Values(F, F - 1)] ulong number, [Values] bool streamMode)
    {
        await StartForkNode(streamMode);
        ITraceRpcModule trace = _chain.Container.Resolve<IRpcModuleFactory<ITraceRpcModule>>().Create();
        IDebugRpcModule debug = _chain.Container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        BlockParameter block = new(number);
        Hash256 transaction = _chain.BlockTree.FindBlock(number, BlockTreeLookupOptions.RequireCanonical)!.Transactions[0].Hash!;

        string?[] errors =
        [
            await ErrorOf(() => trace.trace_replayBlockTransactions(block, ["trace"])),
            await ErrorOf(() => trace.trace_block(block)),
            await ErrorOf(() => debug.debug_traceBlockByNumber(block, null!, CancellationToken.None)),
            await ErrorOf(() => debug.debug_traceTransaction(transaction, null!, CancellationToken.None)),
        ];

        Assert.That(errors, Has.All.Contains(Refusal), "trace_replayBlockTransactions, trace_block, debug_traceBlockByNumber and debug_traceTransaction refuse legacy blocks");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Rpc_TraceFirstEraBlock_Succeeds([Values] bool streamMode)
    {
        await StartForkNode(streamMode);
        ITraceRpcModule trace = _chain.Container.Resolve<IRpcModuleFactory<ITraceRpcModule>>().Create();

        Assert.That(await ErrorOf(() => trace.trace_replayBlockTransactions(new BlockParameter(F + 1), ["trace"])), Is.Null, "the first era block replays");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Rpc_SimulateOnBaseBelowF_ReturnsClearError()
    {
        await StartForkNode(streamMode: false);
        IEthRpcModule eth = _chain.Container.Resolve<IRpcModuleFactory<IEthRpcModule>>().Create();
        SimulatePayload<TransactionForRpc> payload = new() { BlockStateCalls = [new BlockStateCall<TransactionForRpc>()] };

        Assert.That(await ErrorOf(() => eth.eth_simulateV1(payload, new BlockParameter(F - 1))), Does.Contain(Refusal),
            "a simulated block at F is a legacy block");
    }

    [Test]
    public void Guard_BelowF_RefusesAllButProduction()
    {
        IBlockProcessor inner = Substitute.For<IBlockProcessor>();
        ForkReplayGuard guard = new(inner, EezChainRules.Rollup0.WithFork(ForkChainFixture.Anchor with { Number = F }));
        Block belowF = Build.A.Block.WithNumber(F - 1).TestObject;
        Block firstEra = Build.A.Block.WithNumber(F + 1).TestObject;
        Block genesis = Build.A.Block.Genesis.TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => guard.ProcessOne(belowF, ProcessingOptions.ReadOnlyChain, NullBlockTracer.Instance, Prague.Instance),
                Throws.TypeOf<RpcErrorException>().With.Property(nameof(RpcErrorException.Code)).EqualTo(ErrorCodes.InvalidInput), "a replay below F is refused");
            Assert.That(() => guard.ProcessOne(belowF, ProcessingOptions.None, NullBlockTracer.Instance, Prague.Instance),
                Throws.TypeOf<RpcErrorException>(), "a fork node never executes a legacy block");
            Assert.That(() => guard.ProcessOne(belowF, ProcessingOptions.ProducingBlock, NullBlockTracer.Instance, Prague.Instance), Throws.Nothing,
                "block production is no re-execution");
            Assert.That(() => guard.ProcessOne(genesis, ProcessingOptions.None, NullBlockTracer.Instance, Prague.Instance), Throws.Nothing,
                "genesis is loaded from the chain spec, not re-executed");
            Assert.That(() => guard.ProcessOne(firstEra, ProcessingOptions.ReadOnlyChain, NullBlockTracer.Instance, Prague.Instance), Throws.Nothing,
                "era blocks replay");
        }

        inner.Received(1).ProcessOne(belowF, ProcessingOptions.ProducingBlock, NullBlockTracer.Instance, Prague.Instance, Arg.Any<CancellationToken>());
        inner.Received(1).ProcessOne(genesis, ProcessingOptions.None, NullBlockTracer.Instance, Prague.Instance, Arg.Any<CancellationToken>());
        inner.Received(1).ProcessOne(firstEra, ProcessingOptions.ReadOnlyChain, NullBlockTracer.Instance, Prague.Instance, Arg.Any<CancellationToken>());
        inner.DidNotReceive().ProcessOne(belowF, ProcessingOptions.ReadOnlyChain, Arg.Any<IBlockTracer>(), Arg.Any<IReleaseSpec>(), Arg.Any<CancellationToken>());
    }

    private async Task StartForkNode(bool streamMode)
    {
        _chain = await BasicTestBlockchain.Create(builder => Configure(builder, ForkChainFixture.Rules().WithFork(ForkChainFixture.Anchor with { Number = F }), streamMode));
        for (ulong number = 1; number <= F; number++)
            ImportUnprocessed(number, Build.A.Transaction.WithTo(TestItem.AddressD).WithNonce(number - 1).WithGasLimit(GasCostOf.Transaction)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject);
        ImportUnprocessed(F + 1);
    }

    private void ImportUnprocessed(ulong number, params Transaction[] transactions)
    {
        Block parent = _chain.BlockTree.Head!;
        Block block = Build.A.Block.WithParent(parent).WithNumber(number).WithTimestamp(parent.Timestamp + 1)
            .WithStateRoot(parent.StateRoot!).WithTransactions(transactions).TestObject;
        _chain.BlockTree.SuggestBlock(block, BlockTreeSuggestOptions.None);
        _chain.BlockTree.TryUpdateMainChain(block.Header, true, true);
        TxReceipt[] receipts = new TxReceipt[transactions.Length];
        for (int i = 0; i < receipts.Length; i++)
            receipts[i] = Build.A.Receipt.WithTransactionHash(transactions[i].Hash).WithBlockHash(block.Hash!).WithBlockNumber(number).WithIndex(i).TestObject;
        _chain.ReceiptStorage.Insert(block, receipts);
    }

    private static ContainerBuilder Configure(ContainerBuilder builder, EezChainRules rules, bool streamMode) => builder
        .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
        .AddSingleton<IJsonRpcConfig>(new JsonRpcConfig { EnableTracingStreamMode = streamMode })
        .AddSingleton<IFlatDbConfig>(new FlatDbConfig { Enabled = false })
        .AddModule(EezTestProfiles.CreateModule(new EezConfig(), rules));

    private static async Task<string?> ErrorOf(Func<IResultWrapper> call)
    {
        try
        {
            IResultWrapper result = call();
            if (result.Result.Error is { } error) return error;
            if (result.Data is not IStreamableResult streamable) return null;

            using MemoryStream output = new();
            PipeWriter writer = PipeWriter.Create(output);
            await streamable.WriteToAsync(writer, CancellationToken.None);
            await writer.FlushAsync();
            string json = Encoding.UTF8.GetString(output.ToArray());
            return json.Contains("\"error\"", StringComparison.Ordinal) ? json : null;
        }
        catch (RpcErrorException exception)
        {
            return exception.Message;
        }
    }
}
