// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Autofac.Core;
using Nethermind.Api;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.AuRa;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Consensus.AuRa.Validators;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Rewards;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Core.Threading;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.Test;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Test;
using Nethermind.Specs.Test.ChainSpecStyle;
using Nethermind.AuRa.Test;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Consensus.Transactions;
using Builders = Nethermind.Core.Test.Builders;

namespace Nethermind.Merge.AuRa.Test;

[TestFixture(true)]
[TestFixture(false)]
public class AuRaMergeEngineModuleTests(bool parallel) : EngineModuleTests(parallel)
{
    protected override MergeTestBlockchain CreateBaseBlockchain(IMergeConfig? mergeConfig = null)
    {
        MergeTestBlockchain bc = new MergeAuRaTestBlockchain(mergeConfig);
        bc.ParallelExecutionOverride = Parallel;
        return bc;
    }

    // ExecutionPayload has no fields for the AuRa step and signature.
    protected override bool GenesisSealFitsExecutionPayload => false;

    protected override Hash256 ExpectedBlockHash => new("0x990d377b67dbffee4a60db6f189ae479ffb406e8abea16af55e0469b8524cf46");
    private const string _auraWithdrawalContractAddress = "0xbabe2bed00000000000000000000000000000003";

    [TestCaseSource(nameof(GetWithdrawalValidationValues))]
    public override Task forkchoiceUpdatedV2_should_validate_withdrawals((IReleaseSpec Spec,
        string ErrorMessage,
        Withdrawal[]? Withdrawals,
        string BlockHash,
        int ErrorCode
        ) input)
        => base.forkchoiceUpdatedV2_should_validate_withdrawals(input);

    [TestCase(
        "0x76d560a6eb4ea2dd6232cc7feb6f61393d9e955baffaf3a84b1c53d3dd0746b8",
        "0x2277308bcf798426afd925e4f67303af26c83f5c1832644c4de93893d41bdbf5",
        "0xae4bd586033cba409a0c6e58c4a0808ef798747cd55a781b972e6e00b9427af8",
        "0xf0954948630d827c")]
    public override Task Should_process_block_as_expected_V4(string latestValidHash, string blockHash, string stateRoot, string payloadId)
        => base.Should_process_block_as_expected_V4(latestValidHash, blockHash, stateRoot, payloadId);

    [TestCase("0xca2fbb93848df6500fcc33f9036f43f33db9844719f0a5fc69079d8d90dbb28f", "0x4b8e5a6567229461665f1475a39665a3df55b367ca5fd9cc861fe70d4d5836c3", "0xd4ab6af74f5566d54b164115a9b00726bd35e2170d206e466c4be30ebfe23894", "0x103ea062e6e09c06")]
    public override Task Should_process_block_as_expected_V2(string latestValidHash, string blockHash, string stateRoot, string payloadId)
        => base.Should_process_block_as_expected_V2(latestValidHash, blockHash, stateRoot, payloadId);

    [TestCase("0xe4333fcde906675e50500bf53a6c73bc51b2517509bc3cff2d24d0de9b8dd23e", "0xe168b70ac8a6f7d90734010030801fbb2dcce03a657155c4024b36ba8d1e3926", "0xb22228e153345f9b")]
    public override Task processing_block_should_serialize_valid_responses(string blockHash, string latestValidHash, string payloadId)
        => base.processing_block_should_serialize_valid_responses(blockHash, latestValidHash, payloadId);

    [TestCase(
        "0xaa40d26a94de2ef75063d911a3f94eb655594e6219c670630762eb793683046c",
        "0x715332eb67484c964f3ab6e7c7b417cb35966dda287d9fb7ce2ef724d57e44b4",
        "0x3339423f06da988f138510ebd9dba1834d114181e1bfa459c8881dfe184a82b2",
        "0xebdb403215eb509f",
        _auraWithdrawalContractAddress)]
    public override async Task Should_process_block_as_expected_V6(string latestValidHash, string blockHash, string stateRoot, string payloadId, string? customWithdrawalContractAddress)
        => await base.Should_process_block_as_expected_V6(latestValidHash, blockHash, stateRoot, payloadId, customWithdrawalContractAddress);

    [TestCase("0xcc9bb55aba44b1b06bcf7698c4326c2c2a5cf6e653231f623f940959c5faa6c2", "0x984cf2a2391acd1f82a6de566c3833583c6c3010189c9c074de07a7ff57d9843", "0x9a03ab58cfbc1945142333a50420ce461ecd4eb7db155a14a7c49628012614e9", false, false)]
    public override async Task NewPayloadV5_accepts_valid_BAL(string? blockHash, string? receiptsRoot, string? stateRoot, bool eip8037Enabled, bool useEnginePipeline)
        => await NewPayloadV5_via_manual_block(blockHash, receiptsRoot, stateRoot, customWithdrawalContractAddress: _auraWithdrawalContractAddress);

    [TestCase(
        "0x0b3f269183f353cca80bd3b31001a377e773782cc9577cb37e4581c98b76bddc",
        "0x914892da85e1a085a90e8a02f9a9cf0777d73c5798047c7324859b1c5ad9b67f",
        "0xae38a7762690e50ef3138c25e58b3f1cd6b41e7a6385c37fce6c8246d666dbf3",
        "0x423e51b670b1d00c6504c88a2b59158beeebcfffe088bc9d4dfb427f8f19d10a",
        _auraWithdrawalContractAddress,
        TestName = "NewPayloadV5_rejects_invalid_BAL_after_processing_AuRa_expanded")]
    [TestCase("0x0b3f269183f353cca80bd3b31001a377e773782cc9577cb37e4581c98b76bddc", "0x914892da85e1a085a90e8a02f9a9cf0777d73c5798047c7324859b1c5ad9b67f", "0xae38a7762690e50ef3138c25e58b3f1cd6b41e7a6385c37fce6c8246d666dbf3", "0x423e51b670b1d00c6504c88a2b59158beeebcfffe088bc9d4dfb427f8f19d10a", _auraWithdrawalContractAddress, TestName = "NewPayloadV5_rejects_invalid_BAL_after_processing_AuRa_inline")]
    public override Task NewPayloadV5_rejects_invalid_BAL_after_processing(string blockHash, string stateRoot, string invalidBalHash, string expectedBalHash, string? customWithdrawalContractAddress)
        => base.NewPayloadV5_rejects_invalid_BAL_after_processing(blockHash, stateRoot, invalidBalHash, expectedBalHash, customWithdrawalContractAddress);

    [TestCase("0x0b3f269183f353cca80bd3b31001a377e773782cc9577cb37e4581c98b76bddc", "0x914892da85e1a085a90e8a02f9a9cf0777d73c5798047c7324859b1c5ad9b67f", "0xae38a7762690e50ef3138c25e58b3f1cd6b41e7a6385c37fce6c8246d666dbf3", _auraWithdrawalContractAddress)]
    public override Task NewPayloadV5_invalid_BAL_keeps_both_access_lists_in_bad_blocks(string blockHash, string stateRoot, string generatedBalHash, string? customWithdrawalContractAddress)
        => base.NewPayloadV5_invalid_BAL_keeps_both_access_lists_in_bad_blocks(blockHash, stateRoot, generatedBalHash, customWithdrawalContractAddress);

    [TestCase("0x9e6d047a59d94e2fefbd8055db81513a3dbb3f8d579245955e6973bb89c08759", "0x984cf2a2391acd1f82a6de566c3833583c6c3010189c9c074de07a7ff57d9843", "0x9a03ab58cfbc1945142333a50420ce461ecd4eb7db155a14a7c49628012614e9", false, false, BalErrorKind.IncorrectChange)]
    [TestCase("0x615db5d82226c9f423c19b7eac33b50a4e0d88e388e1b4f046bbe82c8916d44b", "0x984cf2a2391acd1f82a6de566c3833583c6c3010189c9c074de07a7ff57d9843", "0x9a03ab58cfbc1945142333a50420ce461ecd4eb7db155a14a7c49628012614e9", false, false, BalErrorKind.MissingChange)]
    [TestCase("0x488946657808e3a75dd3f80707aea9f4fd353a78fbcc6fc86e40f4a814ab5cac", "0x984cf2a2391acd1f82a6de566c3833583c6c3010189c9c074de07a7ff57d9843", "0x9a03ab58cfbc1945142333a50420ce461ecd4eb7db155a14a7c49628012614e9", false, false, BalErrorKind.SurplusChange)]
    [TestCase("0x06b0b7682332f93b9517ac25184b910deab89726405baa6380d2dfee0c34b39e", "0x984cf2a2391acd1f82a6de566c3833583c6c3010189c9c074de07a7ff57d9843", "0x9a03ab58cfbc1945142333a50420ce461ecd4eb7db155a14a7c49628012614e9", false, false, BalErrorKind.SurplusReads)]
    public override Task NewPayloadV5_rejects_invalid_BAL_early(string? blockHash, string? receiptsRoot, string? stateRoot, bool eip8037Enabled, bool useEnginePipeline, BalErrorKind errorKind) =>
        NewPayloadV5_via_manual_block(blockHash, receiptsRoot, stateRoot, GetExpectedBalError(errorKind), errorKind, customWithdrawalContractAddress: _auraWithdrawalContractAddress);

    [Test]
    [TestCase(_auraWithdrawalContractAddress)]
    public override async Task GetPayloadV6_builds_block_with_BAL(string? customWithdrawalContractAddress) =>
        await base.GetPayloadV6_builds_block_with_BAL(customWithdrawalContractAddress);

    [TestCase(true, _auraWithdrawalContractAddress, TestName = "GetPayloadV6_purges_transaction_discarded_after_execution_from_BAL(discarded first)")]
    [TestCase(false, _auraWithdrawalContractAddress, TestName = "GetPayloadV6_purges_transaction_discarded_after_execution_from_BAL(discarded last)")]
    public override Task GetPayloadV6_purges_transaction_discarded_after_execution_from_BAL(bool discardedFirst, string? customWithdrawalContractAddress) =>
        base.GetPayloadV6_purges_transaction_discarded_after_execution_from_BAL(discardedFirst, customWithdrawalContractAddress);

    [Test]
    public override async Task GetPayloadBodiesHashV2_returns_correctly()
        => await base.GetPayloadBodiesHashV2_returns_correctly();

    [Test]
    public override async Task GetPayloadBodiesByRangeV2_returns_correctly()
        => await base.GetPayloadBodiesByRangeV2_returns_correctly();

    [Test]
    public override async Task Can_build_and_process_multiple_blocks_V6()
        => await base.Can_build_and_process_multiple_blocks_V6();

    [TestCase("0xa66ec67b117f57388da53271f00c22a68e6c297b564f67c5904e6f2662881875", "0xe168b70ac8a6f7d90734010030801fbb2dcce03a657155c4024b36ba8d1e3926")]
    [Parallelizable(ParallelScope.None)]
    [Obsolete]
    public override Task forkchoiceUpdatedV1_should_communicate_with_boost_relay_through_http(string blockHash, string parentHash)
        => base.forkchoiceUpdatedV1_should_communicate_with_boost_relay_through_http(blockHash, parentHash);

    [Ignore("Withdrawals are not withdrawn due to lack of Aura contract in tests")]
    public override Task Can_apply_withdrawals_correctly((Withdrawal[][] Withdrawals, (Address Account, UInt256 BalanceIncrease)[] ExpectedAccountIncrease) input) =>
        base.Can_apply_withdrawals_correctly(input);

    [Ignore("Stateless re-execution follows Ethereum block processing, not AuRa's, so no AuRa block matches its root")]
    public override Task Eip8360_tcreate_block_validates_on_another_node_and_from_its_witness() =>
        base.Eip8360_tcreate_block_validates_on_another_node_and_from_its_witness();

    [Test]
    [Category("Flaky"), Retry(3)]
    [NonParallelizable]
    [Platform(Exclude = "MacOsX", Reason = "Timing-sensitive 10ms delays too tight on macOS ARM runners")]
    public Task AuRa_getPayloadV1_does_not_wait_for_improvement_when_block_is_not_empty()
        => base.getPayloadV1_does_not_wait_for_improvement_when_block_is_not_empty();

    // Regression: BAL preprocessing (AuRaMergeBlockProcessor -> ApplyAuRaPreprocessingChanges)
    // must not overwrite an existing account at the withdrawal-contract or system-user address.
    // On Gnosis the withdrawal address hosts a deployed protocol contract; wiping it to an empty
    // account under the EIP-158-disabled system spec diverges state at EIP-7928 activation.
    [Test]
    public async Task BAL_preprocessing_preserves_existing_withdrawal_and_system_accounts()
    {
        Address withdrawalContract = new(_auraWithdrawalContractAddress);
        byte[] code = Bytes.FromHexString("0x60006000");
        UInt256 withdrawalBalance = new(1_000_000_000_000_000_000);
        const ulong withdrawalNonce = 7;
        UInt256 systemUserBalance = new(3_000_000_000);
        const ulong systemUserNonce = 2;

        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance, configurer: builder =>
            builder.WithGenesisPostProcessor((_, state) =>
            {
                state.CreateAccount(withdrawalContract, withdrawalBalance, withdrawalNonce);
                state.InsertCode(withdrawalContract, code, Amsterdam.Instance);
                state.CreateAccount(Address.SystemUser, systemUserBalance, systemUserNonce);
            }));

        await AddNewBlockV6(chain.EngineRpcModule, chain);

        BlockHeader head = chain.BlockTree.Head!.Header;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.StateReader.GetCode(head, withdrawalContract), Is.EqualTo(code));
            Assert.That(chain.StateReader.GetBalance(head, withdrawalContract), Is.EqualTo(withdrawalBalance));
            Assert.That(chain.StateReader.GetNonce(head, withdrawalContract), Is.EqualTo(withdrawalNonce));
            Assert.That(chain.StateReader.GetBalance(head, Address.SystemUser), Is.EqualTo(systemUserBalance));
            Assert.That(chain.StateReader.GetNonce(head, Address.SystemUser), Is.EqualTo(systemUserNonce));
        }
    }

    [Test]
    public async Task Produced_block_applies_chainspec_bytecode_rewrite([Values] bool byTimestamp)
    {
        const ulong FirstBlockTimestamp = 2;
        Address rewritten = TestItem.AddressD;
        byte[] code = Bytes.FromHexString("0x60016000");
        Dictionary<Address, byte[]> rewrite = new() { [rewritten] = code };
        MergeAuRaTestBlockchain blockchain = new()
        {
            ParallelExecutionOverride = Parallel,
            RewriteBytecode = byTimestamp ? null : new Dictionary<ulong, IDictionary<Address, byte[]>> { [1] = rewrite },
            RewriteBytecodeTimestamp = byTimestamp ? new Dictionary<ulong, IDictionary<Address, byte[]>> { [FirstBlockTimestamp] = rewrite } : null
        };
        using MergeTestBlockchain chain = await blockchain.BuildMergeTestBlockchain(configurer: builder =>
            builder.AddSingleton<ISpecProvider>(new TestSingleReleaseSpecProvider(Amsterdam.Instance)));

        await AddNewBlockV6(chain.EngineRpcModule, chain);

        BlockHeader head = chain.BlockTree.Head!.Header;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(head.Number, Is.EqualTo(1UL));
            Assert.That(head.Timestamp, Is.EqualTo(FirstBlockTimestamp));
            Assert.That(chain.StateReader.GetCode(head, rewritten), Is.EqualTo(code));
        }
    }

    // Regression: the AuRa merge chain must take its improvement window from the shared registration,
    // SecondsPerSlot * SingleBlockImprovementOfSlot, like the other merge test chains. A window fixed at
    // SecondsPerSlot (12 s) let a build that started late under CI load be cancelled before it included anything.
    [Test]
    public async Task Improvement_window_follows_SingleBlockImprovementOfSlot()
    {
        PayloadAttributes payloadAttributes = new() { Timestamp = 100, PrevRandao = TestItem.KeccakA, SuggestedFeeRecipient = Address.Zero };
        TaskCompletionSource buildCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MergeAuRaTestBlockchain blockchain = new()
        {
            ParallelExecutionOverride = Parallel,
            SingleBlockImprovementOfSlotOverride = 0
        };
        using MergeTestBlockchain chain = await blockchain.BuildMergeTestBlockchain(configurer: builder => builder
            .AddSingleton<ISpecProvider>(new TestSingleReleaseSpecProvider(London.Instance))
            .AddDecorator<IBlockProducer>((_, inner) => new BuildUntilCancelledBlockProducer(inner, payloadAttributes, buildCancelled)));

        Block head = chain.BlockTree.Head!;
        using CancellationTokenSource cts = new();
        using IBlockImprovementContext context = chain.BlockImprovementContextFactory.StartBlockImprovementContext(
            head, head.Header, payloadAttributes, DateTimeOffset.UtcNow, UInt256.Zero, new SharedCancellationTokenSource(cts));

        // The build runs until it is cancelled, so it ends with the window: at once here, after 12 s with a fixed window,
        // which makes WaitAsync throw a TimeoutException.
        Block? best = await context.ImprovementTask.WaitAsync(TimeSpan.FromSeconds(10));
        // A build that did not wait would also end with head (an empty block does not improve on it), so check that it waited.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(buildCancelled.Task.IsCompleted, Is.True, "the build for the test's payload attributes must wait until cancelled");
            Assert.That(best, Is.SameAs(head));
        }
    }

    /// <summary>
    /// Builds like the producer it decorates, except for builds with the payload attributes <c>waitFor</c>:
    /// those wait until cancelled, then complete <c>cancelled</c>.
    /// </summary>
    private sealed class BuildUntilCancelledBlockProducer(IBlockProducer inner, PayloadAttributes waitFor, TaskCompletionSource cancelled) : IBlockProducer
    {
        public Task<Block?> BuildBlock(BlockHeader? parentHeader = null, IBlockTracer? blockTracer = null, PayloadAttributes? payloadAttributes = null,
            IBlockProducer.Flags flags = IBlockProducer.Flags.None, CancellationToken cancellationToken = default) =>
            ReferenceEquals(payloadAttributes, waitFor)
                ? WaitUntilCancelled(cancellationToken)
                : inner.BuildBlock(parentHeader, blockTracer, payloadAttributes, flags, cancellationToken);

        public Task<Block?> BuildBlock(BlockHeader? parentHeader, IBlockTracer? blockTracer, PayloadAttributes? payloadAttributes,
            IBlockProducer.Flags flags, CancellationToken cancellationToken, CancellationToken abandonToken) =>
            ReferenceEquals(payloadAttributes, waitFor)
                ? WaitUntilCancelled(cancellationToken)
                : inner.BuildBlock(parentHeader, blockTracer, payloadAttributes, flags, cancellationToken, abandonToken);

        private async Task<Block?> WaitUntilCancelled(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            return null;
        }
    }

    protected override BlockBuilder BuildNewBlock(Block head)
        => base.BuildNewBlock(head).WithAura(0, []);

    protected override BlockBuilder BuildOneMoreTerminalBlock(Block head, bool correctStateRoot = true)
        => base.BuildOneMoreTerminalBlock(head, correctStateRoot).WithAura(0, []);

    public class MergeAuRaTestBlockchain : MergeTestBlockchain
    {
        public MergeAuRaTestBlockchain(IMergeConfig? mergeConfig = null)
            : base(mergeConfig) =>
            SealEngineType = Core.SealEngineType.AuRa;

        public IDictionary<ulong, IDictionary<Address, byte[]>>? RewriteBytecode { get; init; }

        public IDictionary<ulong, IDictionary<Address, byte[]>>? RewriteBytecodeTimestamp { get; init; }

        // Install AuRaMergeModule below (after AuRaModule, so its last-wins registrations take effect)
        // rather than via TestMergeModule, so BaseMergePluginModule loads exactly once (as in production).
        protected override IModule? MergeModule => null;

        protected override ContainerBuilder ConfigureContainer(ContainerBuilder builder, IConfigProvider configProvider) =>
            base.ConfigureContainer(builder, configProvider)
                .AddDecorator<ISpecProvider>((_, specProvider) =>
                {
                    // I guess ideally, just make a wrapper for `ISpecProvider` that replace only SealEngine.
                    ISpecProvider unwrappedSpecProvider = specProvider;
                    while (unwrappedSpecProvider is OverridableSpecProvider overridableSpecProvider)
                        unwrappedSpecProvider = overridableSpecProvider.SpecProvider;
                    if (unwrappedSpecProvider is TestSingleReleaseSpecProvider provider)
                        provider.SealEngine = SealEngineType;
                    return specProvider;
                })

                // Aura uses `AuRaNethermindApi` for initialization, so need to do some additional things here
                // as normally, test blockchain don't use INethermindApi at all.
                .AddModule(new AuRaModule(ChainSpec))
                .AddModule(new AuRaMergeModule())
                // Production keeps AuRa rewards after the merge, but the expected payloads in these tests assume no rewards.
                .AddDecorator<IRewardCalculator, MergeRewardCalculator>()
                .AddSingleton<NethermindApi.Dependencies>()
                .AddSingleton<IReportingValidator>(NullReportingValidator.Instance)
                .AddSingleton<ISealer>(NullSealEngine.Instance) // Test not originally made with aura sealer

                .AddSingleton<IAuRaBlockFinalizationManager>(Substitute.For<IAuRaBlockFinalizationManager>());

        protected override ChainSpec CreateChainSpec()
        {
            ChainSpec baseChainSpec = base.CreateChainSpec();
            baseChainSpec.Genesis = Builders.Build.A.Block
                .WithDifficulty(0)
                .WithAura(0, new byte[65])
                .TestObject;
            AuRaChainSpecEngineParameters.AuRaValidatorJson validatorsJson = new()
            {
                List = [Address.Zero]
            };
            baseChainSpec.EngineChainSpecParametersProvider = new TestChainSpecParametersProvider(
                new AuRaChainSpecEngineParameters
                {
                    WithdrawalContractAddress = new(_auraWithdrawalContractAddress),
                    StepDuration = { { 0, 3 } },
                    ValidatorsJson = validatorsJson,
                    RewriteBytecode = RewriteBytecode ?? new Dictionary<ulong, IDictionary<Address, byte[]>>(),
                    RewriteBytecodeTimestamp = RewriteBytecodeTimestamp ?? new Dictionary<ulong, IDictionary<Address, byte[]>>()
                });
            baseChainSpec.Parameters = new ChainParameters();
            return baseChainSpec;
        }

        protected override IBlockProducer CreateTestBlockProducer()
        {
            BlocksConfig blocksConfig = new() { MinGasPrice = 0 };
            TargetAdjustedGasLimitCalculator targetAdjustedGasLimitCalculator = new(SpecProvider, blocksConfig);
            InclusionListTxSource = Container.Resolve<IInclusionListTxSource>();
            PostMergeBlockProducerFactory blockProducerFactory = new(
                SpecProvider,
                SealEngine,
                Timestamper,
                blocksConfig,
                LogManager,
                targetAdjustedGasLimitCalculator,
                InclusionListTxSource);

            IBlockProducerEnv blockProducerEnv = BlockProducerEnvFactory.CreatePersistent();
            PostMergeBlockProducer postMergeBlockProducer = blockProducerFactory.Create(blockProducerEnv);
            BlockProducer = postMergeBlockProducer;

            IAuRaStepCalculator auraStepCalculator = Substitute.For<IAuRaStepCalculator>();
            auraStepCalculator.TimeToNextStep.Returns(TimeSpan.FromMilliseconds(0));
            IBlockProducerEnv env = BlockProducerEnvFactory.CreatePersistent();
            FollowOtherMiners gasLimitCalculator = new(MainnetSpecProvider.Instance);
            AuRaBlockProducer preMergeBlockProducer = new(
                env.TxSource,
                env.ChainProcessor,
                env.ReadOnlyStateProvider,
                Sealer,
                BlockTree,
                Timestamper,
                auraStepCalculator,
                NullReportingValidator.Instance,
                new AuRaConfig(),
                gasLimitCalculator,
                SpecProvider,
                LogManager,
                blocksConfig
            );

            return new MergeBlockProducer(preMergeBlockProducer, postMergeBlockProducer, PoSSwitcher);
        }
    }
}

[TestFixture(true)]
[TestFixture(false)]
[NonParallelizable]
public class AuRaNewPayloadExecutionTimeTests(bool parallel) : NewPayloadExecutionTimeTests(parallel)
{
    protected override MergeTestBlockchain CreateBaseBlockchain(IMergeConfig? mergeConfig = null) =>
        new AuRaMergeEngineModuleTests.MergeAuRaTestBlockchain(mergeConfig) { ParallelExecutionOverride = Parallel };
}
