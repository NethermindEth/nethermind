// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Stateless;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using Begin = Nethermind.Eez.Prove.V2.Begin;

namespace Nethermind.Eez.Test.Fork;

/// <summary>A node whose database ends at the fork block F, here its genesis, producing and checking the first era blocks.</summary>
public class ForkFirstBlockChainTests
{
    private const ulong RollupId = 1;
    private static readonly Address Beneficiary = TestItem.AddressF;
    private static readonly Address ProofSystem = TestItem.AddressE;
    private const ulong LegacySlotSeconds = 5;

    private BasicTestBlockchain _chain = null!;
    private EezChainRules _rules = null!;
    private EezSettlementContext _context = null!;
    private IDerivedHeaderRules _headers = null!;
    private BlockHeader _f = null!;

    [SetUp]
    public async Task SetUp()
    {
        BlockHeader genesis;
        using (BasicTestBlockchain legacy = await BasicTestBlockchain.Create(static builder => Configure(builder, EezChainRules.Rollup0)))
        {
            genesis = legacy.BlockTree.Genesis!;
        }

        _rules = ForkChainFixture.Rules(genesis, genesis.Timestamp + 1_000);
        _chain = await BasicTestBlockchain.Create(builder => Configure(builder, _rules));
        _f = _chain.BlockTree.Head!.Header;
        Assert.That(_f.Hash, Is.EqualTo(genesis.Hash), "precondition: the fork block is the node's genesis");
        _context = new EezSettlementContext(RollupId, _chain.SpecProvider.ChainId, ProofSystem, Keccak.Compute("verification key"),
            ForkChainFixture.BlockTimeSeconds, ForkChainFixture.EraGasLimit);
        _headers = EezHeaderRules.For(_rules, _chain.SpecProvider, _context);
    }

    [TearDown]
    public void TearDown() => _chain?.Dispose();

    [Test]
    [CancelAfter(30_000)]
    public async Task Sequencer_And_Follower_BuildSameN_AndN1_Hashes()
    {
        (Block n, Block second) = await ProduceAndImport();

        Block derivedN = await Derive(_f, n);
        Block derivedSecond = await Derive(n.Header, second);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((n.Timestamp, n.Header.MixHash, n.GasLimit), Is.EqualTo((_rules.Fork!.FirstEraTimestamp, _f.MixHash, ForkChainFixture.EraGasLimit)),
                "precondition: the sequencer built the first era block");
            Assert.That(n.Transactions, Has.Length.EqualTo(1), "precondition: the first era block executes a transaction");
            Assert.That(derivedN.Hash, Is.EqualTo(n.Hash), "derivation rebuilds the sequencer's first era block");
            Assert.That(derivedSecond.Hash, Is.EqualTo(second.Hash), "derivation rebuilds the block after it");
        }
    }

    [TestCase(true, true, TestName = "ForkBlockHoldsTheNamedCode")]
    [TestCase(true, false, TestName = "ForkBlockHoldsOtherCode")]
    [TestCase(false, true, TestName = "ForkBlockHoldsNoCode")]
    public void Startup_ForkBlockState_RequiresTheEezl2Code(bool deployed, bool namedCode)
    {
        Address eezl2 = deployed ? Eip7002Constants.WithdrawalRequestPredeployAddress : TestItem.AddressD;
        Hash256 codeHash = namedCode ? new Hash256(Eip7002TestConstants.CodeHash) : TestItem.KeccakA;
        EezChainRules rules = ForkChainFixture.Rules(_f, _rules.Fork!.FirstEraTimestamp, eezl2, codeHash);
        IStateReader state = _chain.Container.Resolve<IStateReader>();

        Assert.That(() => EezForkStartup.Verify(rules, _chain.BlockTree, state, LegacySlotSeconds),
            deployed && namedCode ? Throws.Nothing : Throws.TypeOf<InvalidConfigurationException>(),
            "F's real state must hold the EEZL2 code the fork file names");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Container_NodeAcceptsN()
    {
        (Block n, _) = await ProduceAndImport();
        IBlockValidator validator = _chain.Container.Resolve<IBlockValidator>();
        Block oldRule = Rlp.Decode<Block>(Rlp.Encode(n))!;
        oldRule.Header.Timestamp = _f.Timestamp + ForkChainFixture.BlockTimeSeconds;
        oldRule.Header.Hash = oldRule.Header.CalculateHash();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_chain.BlockTree.IsMainChain(n.Header), Is.True, "the node processed the first era block on F");
            Assert.That(validator.ValidateSuggestedBlock(n, _f, out string? error), Is.True, error);
            Assert.That(validator.ValidateSuggestedBlock(oldRule, _f, out string? oldError), Is.False, "the node refuses the parent plus block time rule at N");
            Assert.That(oldError, Does.Contain("first era timestamp"), "the fork header validator decides it");
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Stateless_FirstEraBlock_SameHash()
    {
        (Block n, Block second) = await ProduceAndImport();
        EezStatelessExecutor executor = new(_chain.SpecProvider, _rules, LimboLogs.Instance);

        EezStatelessBlockResult[] results = executor.Execute([Stateless(_f, n), Stateless(n.Header, second)], []);

        Assert.That(results.Select(static r => r.Hash), Is.EqualTo(new[] { n.Hash, second.Hash }),
            "the prover re-executes the gas limit jump and the reset blob gas of the first era block");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Settlement_WindowWithFirstEraBlock_Attests()
    {
        (Block n, Block second) = await ProduceAndImport();
        PostBatch batch = AnchorBatch.Build(RollupId, _f.Hash!, second.Hash!, AnchorBatch.Da([n, second]), [ProofSystem]);
        byte[] calldata = EezCalldata.EncodePostAndVerifyBatch(batch);
        ProvedBlock[] proved = [Proved(_f, n), Proved(n.Header, second)];
        SettlementCheck attester = new(_chain.SpecProvider, _context, LimboLogs.Instance, _rules);
        IAttester remote = Substitute.For<IAttester>();
        remote.ProofSystem.Returns(ProofSystem);
        LocalSettlementCheck sequencer = new(_chain.SpecProvider, _context, LimboLogs.Instance, _rules);

        ValueHash256 publicInputs = attester.Verify(calldata, attester.Execute(calldata, [.. proved.Select(static b => new EezStatelessBlock(b.Rlp, b.Witness))],
            [.. proved.Select(static b => (b.Hash, b.ParentHash))], n.Number));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(publicInputs, Is.EqualTo(PostBatchProfile.PublicInputsHash(batch, RollupId, _context.VerificationKey)), "the attester signs the window");
            Assert.That(() => sequencer.Check(new ProveRequest(RollupId, n.Number, second.Number, batch, new Begin(), Array.ConvertAll(proved, StreamingEvidence.Block)), proved,
                new QuorumRegistration(1, [_context.VerificationKey]),
                [remote]), Throws.Nothing, "the sequencer's own check accepts the window it asks the attesters to sign");
        }
    }

    private async Task<(Block N, Block Second)> ProduceAndImport()
    {
        LiveBlockProducer producer = new(_chain.Container.Resolve<IBlockProducerEnvFactory>(), _headers, Beneficiary, int.MaxValue);
        Transaction transfer = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(0).WithGasLimit(21_000).WithMaxFeePerGas(20.GWei)
            .WithType(TxType.EIP1559).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Assert.That(_chain.TxPool.SubmitTx(transfer, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted), "precondition: the pool takes the transfer");

        Block n = producer.Produce(_f, TestContext.CurrentContext.CancellationToken)!;
        await Import(n);
        Block second = producer.Produce(n.Header, TestContext.CurrentContext.CancellationToken)!;
        await Import(second);
        return (n, second);
    }

    private async Task Import(Block block)
    {
        Task head = _chain.WaitForNewHead();
        _chain.BlockTree.SuggestBlock(block);
        await head;
        Assert.That(_chain.BlockTree.Head!.Hash, Is.EqualTo(block.Hash), $"precondition: the node processed block {block.Number}");
    }

    private async Task<Block> Derive(BlockHeader parent, Block block)
    {
        DerivedBlockExecutor executor = new(_chain.Container, _chain.Container.Resolve<IWorldStateManager>(), new DerivedBlockBuilder(_chain.SpecProvider, _headers));
        using IDerivedBlockSession session = executor.BeginSession();
        return await session.ExecuteAsync(parent, new DerivedBlock(block.Beneficiary!, block.Header.ExtraData, [.. AnchorBatch.Da([block])[0].Transactions]));
    }

    private EezStatelessBlock Stateless(BlockHeader parent, Block block)
    {
        ProvedBlock proved = Proved(parent, block);
        return new EezStatelessBlock(proved.Rlp, proved.Witness);
    }

    private ProvedBlock Proved(BlockHeader parent, Block block)
    {
        using IWitnessGeneratingBlockProcessingEnvScope scope = _chain.Container.Resolve<IWitnessGeneratingBlockProcessingEnvFactory>().CreateScope();
        Witness witness = scope.Env.CreateExistingBlockWitnessCollector().GetWitnessForExistingBlock(parent, block);
        return new ProvedBlock(block.Number, block.Hash!, block.ParentHash!, Rlp.Encode(block), witness);
    }

    private static ContainerBuilder Configure(ContainerBuilder builder, EezChainRules rules) => builder
        .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false, TerminalTotalDifficulty = 0 })
        .AddSingleton<IFlatDbConfig>(new FlatDbConfig { Enabled = false })
        .AddModule(EezTestProfiles.CreateModule(new EezConfig(), rules));
}
