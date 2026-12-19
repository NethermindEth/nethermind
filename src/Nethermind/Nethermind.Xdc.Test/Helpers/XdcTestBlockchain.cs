// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Rewards;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.TxPool;
using Nethermind.Xdc.Types;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Xdc.RLP;

namespace Nethermind.Xdc.Test.Helpers;

public class XdcTestBlockchain : TestBlockchain
{
    private readonly Random _random = new();
    private readonly bool _useHotStuffModule;
    private readonly bool _withPresetPenaltyHistory;

    public static async Task<XdcTestBlockchain> Create(ulong blocksToAdd = 3, bool useHotStuffModule = false, Action<ContainerBuilder>? configurer = null, bool withPenalty = false, IReadOnlyList<PrivateKey>? keys = null)
    {
        XdcTestBlockchain chain = new(useHotStuffModule, withPenalty, keys);
        await chain.Build(configurer);

        FromXdcContainer fromXdcContainer = chain.Container.Resolve<FromXdcContainer>();

        Configuration testConfiguration = chain.Container.Resolve<FromContainer>().Configuration;

        if (testConfiguration.SuggestGenesisOnStart)
        {
            // The block added event is not waited by genesis, but it's needed to wait here so that `AddBlock` waits correctly.
            Task newBlockWaiter = chain.BlockTree.WaitForNewBlock(chain.CancellationToken);
            chain.MainProcessingContext.GenesisLoader.Load();
            await newBlockWaiter;
            chain.QuorumCertificateManager.Initialize((XdcBlockHeader)chain.BlockTree.Head!.Header);
        }

        await chain.AddBlocks(blocksToAdd, true);

        return chain;
    }

    public List<PrivateKey> MasterNodeCandidates { get; }
    public List<PrivateKey> RandomKeys { get; }
    public IXdcConsensusContext XdcContext => Container.Resolve<IXdcConsensusContext>();
    public IEpochSwitchManager EpochSwitchManager => _fromXdcContainer.EpochSwitchManager;
    public IQuorumCertificateManager QuorumCertificateManager => _fromXdcContainer.QuorumCertificateManager;
    public ITimeoutCertificateManager TimeoutCertificateManager => _fromXdcContainer.TimeoutCertificateManager;
    public ISnapshotManager SnapshotManager => _fromXdcContainer.SnapshotManager;
    public IMasternodesCalculator MasternodesCalculator => _fromXdcContainer.MasternodesCalculator;
    public IVotesManager VotesManager => _fromXdcContainer.VotesManager;
    internal TestRandomSigner? RandomSigner { get; private set; }
    internal XdcHotStuff ConsensusModule => (XdcHotStuff)BlockProducerRunner;

    protected XdcTestBlockchain(bool useHotStuffModule, bool withPresetPenaltyHistory = false, IReadOnlyList<PrivateKey>? keys = null)
    {
        keys ??= new PrivateKeyGenerator().Generate(210).ToList();
        MasterNodeCandidates = keys.Take(200).ToList();
        RandomKeys = keys.Skip(200).ToList();
        _useHotStuffModule = useHotStuffModule;
        _withPresetPenaltyHistory = withPresetPenaltyHistory;
    }

    public Signer Signer => (Signer)_fromXdcContainer.Signer;

    private FromXdcContainer _fromXdcContainer = null!;
    public sealed class FromXdcContainer(
        Lazy<IEpochSwitchManager> epochSwitchManager,
        Lazy<IQuorumCertificateManager> quorumCertificateManager,
        Lazy<ITimeoutCertificateManager> timeoutCertificateManager,
        Lazy<ISnapshotManager> snapshotManager,
        Lazy<IMasternodesCalculator> masternodesCalculator,
        Lazy<IVotesManager> votesManager,
        Lazy<ISigner> signer
    )
    {
        public IEpochSwitchManager EpochSwitchManager => epochSwitchManager.Value;
        public IQuorumCertificateManager QuorumCertificateManager => quorumCertificateManager.Value;
        public ITimeoutCertificateManager TimeoutCertificateManager => timeoutCertificateManager.Value;
        public ISnapshotManager SnapshotManager => snapshotManager.Value;
        public ISigner Signer => signer.Value;
        public IVotesManager VotesManager => votesManager.Value;
        public IMasternodesCalculator MasternodesCalculator => masternodesCalculator.Value;
    }
    // Please don't add any new parameter to this method. Pass any customization via autofac's configuration
    // or override method or a utility function that wrap around the autofac configuration.
    // Try to use plugin's module where possible to make sure prod and test components are wired similarly.
    protected override Task<TestBlockchain> Build(Action<ContainerBuilder>? configurer = null)
    {
        JsonSerializer = new EthereumJsonSerializer();

        IConfigProvider configProvider = new ConfigProvider([.. CreateConfigs()]);
        configProvider.GetConfig<IFlatDbConfig>().Enabled = UseFlatDb;

        ContainerBuilder builder = ConfigureContainer(new ContainerBuilder(), configProvider);
        configurer?.Invoke(builder);

        Container = builder.Build();

        if (!_useHotStuffModule)
            // HotStuff is not running; unsubscribe SignTransactionManager so sign txs are not auto-submitted.
            ((IDisposable)Container.Resolve<ISignTransactionManager>()).Dispose();

        RandomSigner = new TestRandomSigner(MasterNodeCandidates, Container.Resolve<IBlockTree>(), Container.Resolve<IEpochSwitchManager>());

        _fromXdcContainer = Container.Resolve<FromXdcContainer>();
        _fromContainer = Container.Resolve<FromContainer>();

        BlockProcessingQueue.Start();

        BlockProducer = CreateTestBlockProducer();
        BlockProducerRunner ??= CreateBlockProducerRunner();

        Suggester = new XdcBlockSuggester(BlockTree, BlockProducerRunner);

        return Task.FromResult((TestBlockchain)this);
    }

    protected override ContainerBuilder ConfigureContainer(ContainerBuilder builder, IConfigProvider configProvider)
    {
        ContainerBuilder container = base.ConfigureContainer(builder, configProvider)
            .AddModule(new XdcModuleTestOverrides(configProvider, LimboLogs.Instance))
            // The test chain spec states no engine parameters, so the defaults stand in for them.
            .AddSingleton(new XdcChainSpecEngineParameters())
            .AddSingleton<ISpecProvider>(
            new TestSpecProvider(WrapReleaseSpec(Shanghai.Instance))
            {
                AllowTestChainOverride = false,
            })
            .AddSingleton<Configuration>()
            .AddSingleton<FromContainer>()
            .AddSingleton<FromXdcContainer>()
            .AddScoped<IGenesisBuilder>(ctx =>
                new XdcTestGenesisBuilder(
                    ctx.Resolve<ISpecProvider>(),
                    ctx.Resolve<IWorldState>(),
                    ctx.Resolve<IEnumerable<IGenesisPostProcessor>>().ToArray(),
                    ctx.Resolve<Configuration>(),
                    MasterNodeCandidates
                )
            )
            .AddSingleton<IBlockProducer, TestXdcBlockProducer>()
            .AddSingleton((ctx) => new CandidateContainer(MasterNodeCandidates))
            .AddSingleton<ISigner>(ctx =>
            {
                ISpecProvider spec = ctx.Resolve<ISpecProvider>();
                ILogManager logManager = ctx.Resolve<ILogManager>();
                //Set the first signer to be a non master node to avoid accidental block proposals
                return new Signer(spec.ChainId, TestItem.PrivateKeyA, logManager);
            })
            .AddSingleton((_) => BlockProducer)
            //.AddSingleton((_) => BlockProducerRunner)
            .AddSingleton<IRewardCalculator, ZeroRewardCalculator>()
            .AddSingleton<ITimestamper>((ctx) => ctx.Resolve<ManualTimestamper>())
            .AddSingleton<IBlockProducerRunner, XdcHotStuff>()

            .AddSingleton<ITxPool>((ctx) =>
            {
                Nethermind.TxPool.TxPool txPool = new(ctx.Resolve<IEthereumEcdsa>()!,
                    ctx.Resolve<IBlobTxStorage>() ?? NullBlobTxStorage.Instance,
                    ctx.Resolve<IChainHeadInfoProvider>(),
                    ctx.Resolve<ITxPoolConfig>(),
                    ctx.Resolve<ITxValidator>(),
                    ctx.ResolveKeyed<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey),
                    ctx.Resolve<ILogManager>(),
                    new XdcTransactionComparerProvider(ctx.Resolve<ISpecProvider>(), ctx.Resolve<IBlockTree>()).GetDefaultComparer(),
                    ctx.Resolve<FrameTxWidthLedger>(),
                    ctx.Resolve<ITxGossipPolicy>(),
                    [
                        new SignTransactionFilter(ctx.Resolve<ISnapshotManager>(), ctx.Resolve<IBlockTree>(), ctx.Resolve<ISpecProvider>()),
                        new BlackListedAddressFilter(ctx.Resolve<IChainHeadInfoProvider>(), ctx.Resolve<ISpecProvider>(), ctx.Resolve<ILogManager>()),
                        new MinGasPriceFilter(ctx.Resolve<IChainHeadInfoProvider>(), ctx.Resolve<ISpecProvider>(), ctx.Resolve<ILogManager>())
                    ]);

                return txPool;
            })

            .AddSingleton<TestBlockchainUtil.Config, Configuration>((cfg) => new TestBlockchainUtil.Config(cfg.SlotTime))

            .AddSingleton((ctx) => new PoWTestBlockchainUtil(
                ctx.Resolve<IBlockProducerRunner>(),
                ctx.Resolve<IManualBlockProductionTrigger>(),
                ctx.Resolve<ManualTimestamper>(),
                ctx.Resolve<IBlockTree>(),
                ctx.Resolve<ITxPool>(),
                ctx.Resolve<Configuration>().SlotTime
            ));

        if (_withPresetPenaltyHistory)
        {
            container.AddSingleton<IPenaltyHandler, ISpecProvider, IBlockTree, IEpochSwitchManager>((specProvider, blockTree, epochSwitchManager) =>
                new PresetPenaltyHistoryHandler(specProvider, blockTree, epochSwitchManager));
        }

        return container;
    }

    private IXdcReleaseSpec WrapReleaseSpec(IReleaseSpec spec)
    {
        XdcReleaseSpec xdcSpec = XdcReleaseSpec.FromReleaseSpec(spec);

        xdcSpec.GenesisMasterNodes = MasterNodeCandidates.Take(30).Select(k => k.Address).ToArray();
        xdcSpec.EpochLength = 900;
        xdcSpec.Gap = 450;
        xdcSpec.SwitchEpoch = 0;
        xdcSpec.SwitchBlock = 0;
        xdcSpec.MasternodeReward = (UInt256)2 * Unit.Ether; // 2 Ether in Wei per masternode
        xdcSpec.ProtectorReward = Unit.Ether;               // 1 Ether in Wei per protector
        xdcSpec.ObserverReward = Unit.Ether / 2;            // 0.5 Ether in Wei per observer
        xdcSpec.MinimumGasPrice = XdcConstants.DefaultMinGasPrice * XdcConstants.Gas50xMultiplier;
        xdcSpec.MinimumMinerBlockPerEpoch = 1;
        xdcSpec.MinimumSigningTx = 1;
        xdcSpec.GasLimitBoundDivisor = 1024UL;
        xdcSpec.LimitPenaltyEpoch = 4;

        xdcSpec.BlackListedAddresses =
            [
            new Address("0x00000000000000000000000000000000b1Ac701"),
            new Address("0x00000000000000000000000000000000b1Ac702"),
            new Address("0x00000000000000000000000000000000b1Ac703"),
            new Address("0x00000000000000000000000000000000b1Ac704"),
            new Address("0x00000000000000000000000000000000b1Ac705"),
            new Address("0x00000000000000000000000000000000b1Ac706"),
            new Address("0x00000000000000000000000000000000b1Ac707"),
            ];
        xdcSpec.MergeSignRange = 15;

        xdcSpec.BlockSignerContract = new Address("0x00000000000000000000000000000000b000089");
        xdcSpec.RandomizeSMCBinary = new Address("0x00000000000000000000000000000000b000090");
        xdcSpec.FoundationWallet = new Address("0x0000000000000000000000000000000000000068");

        V2ConfigParams[] v2ConfigParams = [
            new V2ConfigParams {
                SwitchRound = 0,
                MaxMasternodes = 30,
                CertificateThreshold = 0.667,
                TimeoutSyncThreshold = 3,
                TimeoutPeriod = 3000,
                MinePeriod = 2
            },
            new V2ConfigParams {
                SwitchRound = 5,
                MaxMasternodes = 30,
                CertificateThreshold = 0.667,
                TimeoutSyncThreshold = 3,
                TimeoutPeriod = 3000,
                MinePeriod = 2
            },
            new V2ConfigParams {
                SwitchRound = 10,
                MaxMasternodes = 30,
                CertificateThreshold = 0.667,
                TimeoutSyncThreshold = 3,
                TimeoutPeriod = 3000,
                MinePeriod = 2
            },
            new V2ConfigParams {
                SwitchRound = 15,
                MaxMasternodes = 30,
                CertificateThreshold = 0.667,
                TimeoutSyncThreshold = 3,
                TimeoutPeriod = 3000,
                MinePeriod = 2
            },
            new V2ConfigParams {
                SwitchRound = 20,
                MaxMasternodes = 30,
                CertificateThreshold = 0.667,
                TimeoutSyncThreshold = 3,
                TimeoutPeriod = 3000,
                MinePeriod = 2
            }
        ];

        xdcSpec.V2Configs = v2ConfigParams.ToList();
        xdcSpec.ValidateChainId = false;
        xdcSpec.Reward = 5000;
        return xdcSpec;
    }

    protected override IBlockProducer CreateTestBlockProducer()
    {
        IBlockProducerEnv env = BlockProducerEnvFactory.CreatePersistent();
        return new TestXdcBlockProducer(
            Signer,
            Container.Resolve<CandidateContainer>(),
            EpochSwitchManager,
            MasternodesCalculator,
            XdcContext,
            env.TxSource,
            env.ChainProcessor,
            Sealer,
            BlockTree,
            env.ReadOnlyStateProvider,
            new FollowOtherMiners(SpecProvider),
            Timestamper,
            SpecProvider,
            LogManager,
            ConstantDifficulty.One,
            BlocksConfig);
    }

    protected override IBlockProducerRunner CreateBlockProducerRunner()
    {
        if (_useHotStuffModule)
        {
            return Container.Resolve<IBlockProducerRunner>();
        }
        return base.CreateBlockProducerRunner();
    }

    private class XdcTestGenesisBuilder(
        ISpecProvider specProvider,
        IWorldState state,
        IGenesisPostProcessor[] postProcessors,
        Configuration testConfiguration,
        List<PrivateKey> masterNodeCandidates
    ) : IGenesisBuilder
    {
        public Block Build()
        {
            state.CreateAccount(TestItem.AddressA, testConfiguration.AccountInitialValue);
            state.CreateAccount(TestItem.AddressB, testConfiguration.AccountInitialValue);
            state.CreateAccount(TestItem.AddressC, testConfiguration.AccountInitialValue);

            foreach (PrivateKey candidate in masterNodeCandidates)
            {
                state.CreateAccount(candidate.Address, testConfiguration.AccountInitialValue);
            }

            IXdcReleaseSpec? finalSpec = (IXdcReleaseSpec)specProvider.GetFinalSpec();

            IXdcReleaseSpec? genesisSpec = specProvider.GenesisSpec as IXdcReleaseSpec;

            state.CreateAccount(finalSpec.BlockSignerContract, 100_000);
            state.CreateAccount(finalSpec.RandomizeSMCBinary, 100_000);

            byte[] dummyCode = Prepare.EvmCode
                .STOP()
                .Done;
            Hash256 dummyCodeHashcode = Keccak.Compute(dummyCode);

            state.InsertCode(finalSpec.BlockSignerContract, dummyCodeHashcode, dummyCode, genesisSpec!, true);
            state.InsertCode(finalSpec.RandomizeSMCBinary, dummyCodeHashcode, dummyCode, genesisSpec!, true);

            XdcBlockHeaderBuilder xdcBlockHeaderBuilder = new();

            Block genesisBlock = new(xdcBlockHeaderBuilder
                .WithValidators(finalSpec.GenesisMasterNodes)
                .WithNumber(finalSpec.SwitchBlock)
                .WithGasUsed(0)
                .TestObject);

            foreach (IGenesisPostProcessor genesisPostProcessor in postProcessors)
            {
                genesisPostProcessor.PostProcess(genesisBlock);
            }

            state.Commit(specProvider.GenesisSpec!);
            state.CommitTree(0);
            genesisBlock.Header.StateRoot = state.StateRoot;
            genesisBlock.Header.Hash = genesisBlock.Header.CalculateHash();
            return genesisBlock;
        }
    }

    private class ZeroRewardCalculator : IRewardCalculator
    {
        public BlockReward[] CalculateRewards(Block block) => Array.Empty<BlockReward>();
    }

    private sealed class PresetPenaltyHistoryHandler(
        ISpecProvider specProvider,
        IBlockTree blockTree,
        IEpochSwitchManager epochSwitchManager) : IPenaltyHandler
    {
        public Address[] HandlePenalties(ulong number, Hash256 currentHash, Address[] candidates)
        {
            if (candidates.Length == 0)
            {
                return [];
            }

            IXdcReleaseSpec spec = specProvider.GetXdcSpec(number);
            if (number <= spec.SwitchBlock || number % spec.EpochLength != 0)
            {
                return [];
            }

            Address[] epochMasternodes = epochSwitchManager.GetEpochSwitchInfo(currentHash)?.Masternodes ?? [];
            if (epochMasternodes.Length == 0)
            {
                return [];
            }

            XdcBlockHeader? parentHeader = (XdcBlockHeader?)blockTree.FindHeader(currentHash, number - 1);
            Address? signer = parentHeader?.Beneficiary;
            if (signer is not null && epochMasternodes.Contains(signer))
            {
                return [signer];
            }

            return [epochMasternodes[0]];
        }
    }

    public void ChangeReleaseSpec(Action<XdcReleaseSpec> reconfigure) =>
        reconfigure((XdcReleaseSpec)SpecProvider.GetXdcSpec((XdcBlockHeader)BlockTree.Head!.Header));

    public void StartHotStuffModule()
    {
        if (!_useHotStuffModule)
            throw new InvalidOperationException("Must be using HotStuff module");
        BlockProducerRunner.Start();
    }

    public Task StopHotStuffModule()
    {
        if (!_useHotStuffModule)
            throw new InvalidOperationException("Must be using HotStuff module");
        return BlockProducerRunner.StopAsync();
    }

    public Task AddBlocks(int count, bool withTransaction = false) => AddBlocks((ulong)count, withTransaction);

    public async Task AddBlocks(ulong count, bool withTransaction = false)
    {
        ulong nonce = 0;

        for (ulong i = 0; i < count; i++)
        {
            if (withTransaction)
                await AddBlock(CreateTransactionBuilder().WithNonce(nonce++).TestObject);
            else
                await AddBlock();
        }
    }

    public override async Task<Block> AddBlock(params Transaction[] transactions)
    {
        Block b = await AddBlockWithoutCommitQc(transactions);
        CreateAndCommitQC((XdcBlockHeader)b.Header);
        return b;
    }

    public override Task<Block> AddBlockFromParent(
        BlockHeader parent,
        params Transaction[] transactions)
        => AddBlockFromParent(parent, true, transactions);

    public async Task<Block> AddBlockFromParent(
        BlockHeader parent,
        bool withQC,
        params Transaction[] transactions)
    {
        Block b = await _fromContainer.TestBlockchainUtil.AddBlock(parent, TestBlockchainUtil.AddBlockFlags.DoNotWaitForHead | TestBlockchainUtil.AddBlockFlags.MayHaveExtraTx, CreateCancellationSource().Token, transactions);

        if (withQC)
            CreateAndCommitQC((XdcBlockHeader)b.Header);

        return b;
    }

    public async Task<Block> AddBlockWithoutCommitQc(params Transaction[] txs)
    {
        await base.AddBlockMayHaveExtraTx(txs);
        return BlockTree.Head!;
    }

    public async Task TriggerAndSimulateBlockProposalAndVoting()
    {
        await TriggerBlockProposal();
        await SimulateVoting();
    }

    public async Task SimulateVoting()
    {
        if (!_useHotStuffModule)
            throw new InvalidOperationException($"Can only be used when using the {nameof(XdcHotStuff)} module");
        XdcBlockHeader head = (XdcBlockHeader)BlockTree.Head!.Header;
        IXdcReleaseSpec spec = SpecProvider.GetXdcSpec(head, XdcContext.CurrentRound);
        Address leader = ConsensusModule.GetLeaderAddress(head, XdcContext.CurrentRound, spec);

        EpochSwitchInfo epochSwitchInfo = EpochSwitchManager.GetEpochSwitchInfo(head)!;
        ulong epochSwitchNumber = epochSwitchInfo.EpochSwitchBlockInfo.BlockNumber;
        ulong temp = epochSwitchNumber - epochSwitchNumber % spec.EpochLength;
        ulong gapNumber = epochSwitchNumber == 0 ? 0UL : temp.SaturatingSub(spec.Gap);

        VoteDecoder voteDecoder = new();

        TaskCompletionSource newRoundWaitHandle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        XdcContext.NewRoundSetEvent += OnNewRound;
        try
        {
            //by setting the correct signer the block producer runner should trigger trying to propose a block
            Signer.SetSigner(MasterNodeCandidates.First(k => k.Address == leader));
            int count = 0;
            //Simulate voting until a new head is detected
            while (!newRoundWaitHandle.Task.IsCompleted)
            {
                count++;
                if (count > 300)
                {
                    break;
                }
                //Will cast a random master candidate vote for the head block and when vote threshold is reached the block should be proposed
                Vote vote = new(new BlockRoundInfo(head.Hash!, head.ExtraConsensusData?.BlockRound ?? XdcContext.CurrentRound, head.Number), gapNumber);
                SignRandom(vote);
                Task voteTask = this.VotesManager.OnReceiveVote(vote);
            }
            //Voting will trigger QC creation which triggers new round
            Task finishedTask = await Task.WhenAny(newRoundWaitHandle.Task, Task.Delay(10_000));
            if (finishedTask != newRoundWaitHandle.Task)
                Assert.Fail("After 300 votes no new head could be detected. Something is wrong.");
        }
        finally
        {
            XdcContext.NewRoundSetEvent -= OnNewRound;
        }

        void OnNewRound(object? sender, NewRoundEventArgs e) =>
            newRoundWaitHandle.SetResult();
        void SignRandom(Vote vote)
        {
            ValueHash256 hash = voteDecoder.ComputeValueHash(vote, RlpBehaviors.ForSealing);
            RandomSigner!.TrySign(in hash, out Signature signature);
            vote.Signature = signature;
            vote.Signer = RandomSigner.Address;
        }
    }

    public async Task TriggerBlockProposal()
    {
        if (!_useHotStuffModule)
            throw new InvalidOperationException("Requires HotStuff module");
        XdcBlockHeader head = (XdcBlockHeader)BlockTree.Head!.Header;
        IXdcReleaseSpec spec = SpecProvider.GetXdcSpec(head, XdcContext.CurrentRound);

        TaskCompletionSource mainChainUpdated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        BlockTree.OnUpdateMainChain += OnMainChainUpdated;
        try
        {
            //by setting the correct signer the block producer runner should trigger trying to propose a block
            Address leader = ConsensusModule.GetLeaderAddress(head, XdcContext.CurrentRound, spec);
            Signer.SetSigner(MasterNodeCandidates.First(k => k.Address == leader));
            Timestamper.Set(DateTimeOffset.FromUnixTimeSeconds((long)(head.Timestamp + spec.MinePeriod)).UtcDateTime);
            ConsensusModule.StartRoundTask(head, XdcContext.CurrentRound);

            Task waitingForHead = await Task.WhenAny(mainChainUpdated.Task, Task.Delay(10_000));
            if (waitingForHead != mainChainUpdated.Task)
                Assert.Fail("Timed out waiting for new head after setting leader as signer.");
        }
        finally
        {
            BlockTree.OnUpdateMainChain -= OnMainChainUpdated;
        }

        void OnMainChainUpdated(object? sender, OnUpdateMainChainArgs e)
        {
            if (e.WereProcessed && BlockTree.Head is { } newHead && newHead.Number > head.Number &&
                e.Headers.Any(header => header.Hash == newHead.Hash))
            {
                mainChainUpdated.TrySetResult();
            }
        }
    }

    public void CreateAndCommitQC(XdcBlockHeader header)
    {
        IXdcReleaseSpec headSpec = SpecProvider.GetXdcSpec(header, XdcContext.CurrentRound);
        EpochSwitchInfo switchInfo = EpochSwitchManager.GetEpochSwitchInfo(header.Hash!)!;

        ulong baseBlockNum = switchInfo.EpochSwitchBlockInfo.BlockNumber - switchInfo.EpochSwitchBlockInfo.BlockNumber % headSpec.EpochLength;
        ulong gap = baseBlockNum.SaturatingSub(headSpec.Gap);
        PrivateKey[] masterNodes = TakeRandomMasterNodes(headSpec, switchInfo);
        QuorumCertificate headQc = XdcTestHelper.CreateQc(new BlockRoundInfo(header.Hash!, header.ExtraConsensusData?.BlockRound ?? XdcContext.CurrentRound, header.Number), gap,
            masterNodes);
        QuorumCertificateManager.CommitCertificate(headQc);
    }

    public PrivateKey[] TakeRandomMasterNodes(IXdcReleaseSpec headSpec, EpochSwitchInfo switchInfo) =>
        switchInfo
                    .Masternodes
                    .OrderBy(x => _random.Next())
                    .Take((int)(Math.Ceiling(switchInfo.Masternodes.Length * headSpec.CertificateThreshold)))
                    .Select(a => MasterNodeCandidates.First(c => a == c.Address))
                    .ToArray();

    public TransactionBuilder<Transaction> CreateTransactionBuilder()
    {
        // The harness sets a real floor, so anything cheaper is rejected on pool admission as it would be on a live node.
        TransactionBuilder<Transaction> txBuilder = BuildSimpleTransaction.WithGasPrice(XdcConstants.DefaultMinGasPrice * XdcConstants.Gas50xMultiplier);

        Block? head = BlockFinder.Head;
        if (head is not null)
        {
            IReleaseSpec headReleaseSpec = SpecProvider.GetSpec(head.Header);

            if (headReleaseSpec.IsEip1559Enabled && headReleaseSpec.Eip1559TransitionBlock <= head.Number)
            {
                UInt256 nextFee = headReleaseSpec.BaseFeeCalculator.Calculate(head.Header, headReleaseSpec);
                txBuilder = txBuilder
                    .WithType(TxType.EIP1559)
                    .WithMaxFeePerGasIfSupports1559(nextFee * 2);
            }
        }

        return txBuilder;
    }
}
