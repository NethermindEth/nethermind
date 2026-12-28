// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Tracing;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Evm;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Init.Modules;
using Nethermind.Int256;
using Nethermind.JsonRpc.Test.Modules;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test;

public partial class BlockProcessorTests
{
    private static readonly Address RunnerCallee = new("0xc0000000000000000000000000000000000000c1");

    /// <summary>Crosses the runner's admission threshold on the first call and leaves zero on the stack.</summary>
    internal static Prepare RunnerWarmup() => Prepare.EvmCode
        .PushData(512).Op(Instruction.JUMPDEST)
        .PushData(1).Op(Instruction.SWAP1).Op(Instruction.SUB).Op(Instruction.DUP1).PushData("0003").Op(Instruction.JUMPI);

    internal static bool HasProgram(ICodeCache cache, ValueHash256 codeHash) =>
        cache.Get(codeHash)?.FrameCodeRunnerState is BasicBlockProgram { Handlers.Length: > 0 };

    private sealed class RunnerChain(bool mainState, bool enabled) : BasicTestBlockchain
    {
        // The producer factory is selected when the module loads, before config interceptors run.
        protected override IEnumerable<IConfig> CreateConfigs() =>
            [new BlocksConfig { MinGasPrice = 0, BuildBlocksOnMainState = mainState, EnableBasicBlockRunner = enabled, PreWarming = PreWarmMode.None }];

        public Task Initialize(Action<ContainerBuilder> configure) => Build(configure);
    }

    [Test]
    public async Task Basic_blocks_preserve_production_and_sequential_validation_results([Values] bool mainState)
    {
        byte[] code = RunnerWarmup()
            .Op(Instruction.SLOAD).Op(Instruction.CALLVALUE).Op(Instruction.ADD)
            .Op(Instruction.DUP1).Op(Instruction.PUSH0).Op(Instruction.SSTORE)
            .Op(Instruction.PUSH0).Op(Instruction.MSTORE).Log(32, 0).Done;
        ValueHash256 codeHash = ValueKeccak.Compute(code);

        (BlockHeader plain, TxReceipt[] expected) = await ProduceAndValidate(false);
        (BlockHeader optimized, TxReceipt[] actual) = await ProduceAndValidate(true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(optimized.StateRoot, Is.EqualTo(plain.StateRoot));
            Assert.That(optimized.ReceiptsRoot, Is.EqualTo(plain.ReceiptsRoot));
            Assert.That(optimized.GasUsed, Is.EqualTo(plain.GasUsed));
            Assert.That(actual.Select(Summary), Is.EqualTo(expected.Select(Summary)));
            Assert.That(actual.Select(static r => r.Logs?.Single().Data[^1]), Is.EqualTo(new byte[] { 1, 3, 6 }));
        }

        static (byte, ulong, ulong) Summary(TxReceipt receipt) => (receipt.StatusCode, receipt.GasUsed, receipt.GasUsedTotal);

        async Task<(BlockHeader, TxReceipt[])> ProduceAndValidate(bool enabled)
        {
            // Isolate the two scopes so neither can inherit a program built by the other.
            StaticCodeCache producer = new(64);
            StaticCodeCache validator = new(64);
            using RunnerChain chain = new(mainState, enabled);
            await chain.Initialize(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddScoped<ICodeCache>(ctx => ctx.IsRegistered<IBlockProducerEnv>() ? producer : validator)
                .WithGenesisPostProcessor((_, state, specProvider) =>
                {
                    state.CreateAccount(RunnerCallee, UInt256.Zero);
                    state.InsertCode(RunnerCallee, code, specProvider.GenesisSpec);
                }));

            Assert.That(chain.Container.Resolve<IBlockProducerEnvFactory>(),
                Is.TypeOf(mainState ? typeof(GlobalWorldStateBlockProducerEnvFactory) : typeof(BlockProducerEnvFactory)));
            Block block = await AddThreeTransferBlock(chain, RunnerCallee);
            chain.StateReader.GetStorage(block.Header, RunnerCallee, UInt256.Zero, out UInt256 total);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(total, Is.EqualTo((UInt256)6));
                Assert.That(HasProgram(producer, codeHash), Is.EqualTo(enabled), "block production");
                Assert.That(HasProgram(validator, codeHash), Is.EqualTo(enabled), "sequential validation");
            }
            return (block.Header, chain.ReceiptStorage.Get(block));
        }
    }

    [Test]
    public async Task Block_level_access_list_execution_offers_frames_to_the_runner_of_its_scope([Values] bool parallelExecution)
    {
        FrameOfferProbe probe = new();
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Amsterdam.Instance) { AllowTestChainOverride = false })
            .Intercept<IBlocksConfig>(blocksConfig =>
            {
                blocksConfig.EnableBasicBlockRunner = true;
                blocksConfig.ParallelExecution = parallelExecution;
            })
            // Registered for the whole node, so the main processing scope resolves it as a query environment resolves its own.
            .AddSingleton<FrameCodeRunner<EthereumGasPolicy>>(probe)
            .WithGenesisPostProcessor((_, state, specProvider) =>
            {
                state.CreateAccount(RunnerCallee, UInt256.Zero);
                state.InsertCode(RunnerCallee, Prepare.EvmCode.PushData(42).PushData(0).Op(Instruction.MSTORE).Return(32, 0).Done, specProvider.GenesisSpec);
            }));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = await chain.AddBlock(Build.A.Transaction.WithTo(RunnerCallee).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject);
        Assert.That(block.Transactions, Has.Length.EqualTo(1), "precondition: the call is included");

        // Processed again with the access list it carries, on the path the configuration selects.
        Block suggested = block.WithReplacedHeader(block.Header.Clone());
        suggested.BlockAccessList = chain.Container.Resolve<IBlockAccessListStore>().Get(block.Number, block.Hash!);
        IBlockAccessListManager balManager = ((MainProcessingContext)chain.MainProcessingContext).LifetimeScope.Resolve<IBlockAccessListManager>();
        probe.Clear();
        using (chain.MainWorldState.BeginScope(parent))
        {
            chain.BlockProcessor.ProcessOne(suggested, ProcessingOptions.ReadOnlyChain, NullBlockTracer.Instance, chain.SpecProvider.GetSpec(block.Header), CancellationToken.None);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(balManager.ParallelExecutionEnabled, Is.EqualTo(parallelExecution), "precondition: the block runs on the path the configuration selects");
            Assert.That(probe.OffersFor(RunnerCallee), Is.GreaterThan(0), "the transaction runs on a machine of the access list execution");
            Assert.That(probe.OffersFor(Eip7002Constants.WithdrawalRequestPredeployAddress), Is.GreaterThan(0), "and so does the system call that ends the block");
        }
    }
}
