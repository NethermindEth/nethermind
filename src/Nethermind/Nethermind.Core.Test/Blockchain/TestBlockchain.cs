// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Validators;
using Nethermind.Core.Crypto;
using Nethermind.Core.Events;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Utils;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade.Find;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Test;
using Nethermind.Evm.State;
using Nethermind.Network;
using Nethermind.State;
using Nethermind.State.Repositories;
using Nethermind.TxPool;
using Nethermind.Init.Modules;

namespace Nethermind.Core.Test.Blockchain;

public class TestBlockchain : IDisposable
{
    public const int DefaultTimeout = 30000;
    public const int HeadNumber = 3;
    protected long TestTimeout { get; init; } = DefaultTimeout;
    public IStateReader StateReader => _fromContainer.StateReader;
    public IEthereumEcdsa EthereumEcdsa => _fromContainer.EthereumEcdsa;
    public INonceManager NonceManager => _fromContainer.NonceManager;
    public ITransactionProcessor TxProcessor => _fromContainer.MainProcessingContext.TransactionProcessor;
    public IMainProcessingContext MainProcessingContext => _fromContainer.MainProcessingContext;
    public IReceiptStorage ReceiptStorage => _fromContainer.ReceiptStorage;
    public ITxPool TxPool => _fromContainer.TxPool;
    public IForkInfo ForkInfo => _fromContainer.ForkInfo;
    public IWorldStateManager WorldStateManager => _fromContainer.WorldStateManager;
    public IWorldState MainWorldState => MainProcessingContext.WorldState;
    public IReadOnlyTxProcessingEnvFactory ReadOnlyTxProcessingEnvFactory => _fromContainer.ReadOnlyTxProcessingEnvFactory;
    public IShareableTxProcessorSource ShareableTxProcessorSource => _fromContainer.ShareableTxProcessorSource;
    public IBranchProcessor BranchProcessor => _fromContainer.MainProcessingContext.BranchProcessor;
    public IBlockProcessor BlockProcessor => _fromContainer.MainProcessingContext.BlockProcessor;
    public IBlockchainProcessor BlockchainProcessor => _fromContainer.MainProcessingContext.BlockchainProcessor;
    public IBlockProcessingQueue BlockProcessingQueue => _fromContainer.MainProcessingContext.BlockProcessingQueue;
    public IReadOnlyList<IBlockPreprocessorStep> BlockPreprocessorSteps => _fromContainer.BlockPreprocessorSteps;

    public IBlockTree BlockTree => _fromContainer.BlockTree;

    public IBlockFinder BlockFinder => _fromContainer.BlockFinder;

    public ILogFinder LogFinder => _fromContainer.LogFinder;
    public IJsonSerializer JsonSerializer { get; set; } = null!;
    public IReadOnlyStateProvider ReadOnlyState => ChainHeadInfoProvider.ReadOnlyStateProvider;
    public IChainHeadInfoProvider ChainHeadInfoProvider => _fromContainer.ChainHeadInfoProvider;
    public IDb StateDb => DbProvider.StateDb;
    public IBlockProducer BlockProducer { get; protected set; } = null!;
    public IBlockProducerRunner BlockProducerRunner { get; protected set; } = null!;
    public IDbProvider DbProvider => _fromContainer.DbProvider;
    public ISpecProvider SpecProvider => _fromContainer.SpecProvider;

    public ISealEngine SealEngine => _fromContainer.SealEngine;

    public ITransactionComparerProvider TransactionComparerProvider => _fromContainer.TransactionComparerProvider;

    public IPoSSwitcher PoSSwitcher => _fromContainer.PoSSwitcher;

    protected TestBlockchain()
    {
    }

    public string SealEngineType { get; set; } = null!;

    public static readonly Address AccountA = TestItem.AddressA;
    public static readonly Address AccountB = TestItem.AddressB;
    public static readonly Address AccountC = TestItem.AddressC;

    public static readonly DateTime InitialTimestamp = new(2020, 2, 15, 12, 50, 30, DateTimeKind.Utc);

    public static readonly UInt256 InitialValue = 1000.Ether;

    public CancellationToken CancellationToken => CreateCancellationSource().Token;

    private TestBlockchainUtil TestUtil => _fromContainer.TestBlockchainUtil;
    private PoWTestBlockchainUtil PoWTestUtil => _fromContainer.PoWTestBlockchainUtil;
    private IManualBlockProductionTrigger BlockProductionTrigger => _fromContainer.BlockProductionTrigger;

    public ManualTimestamper Timestamper => _fromContainer.ManualTimestamper;
    protected IBlocksConfig BlocksConfig => Container.Resolve<IBlocksConfig>();

    public virtual IProducedBlockSuggester Suggester { get; protected set; } = null!;

    public IExecutionRequestsProcessor MainExecutionRequestsProcessor => ((MainProcessingContext)_fromContainer.MainProcessingContext).LifetimeScope.Resolve<IExecutionRequestsProcessor>();
    public IChainLevelInfoRepository ChainLevelInfoRepository => _fromContainer.ChainLevelInfoRepository;

    protected IBlockProducerEnvFactory BlockProducerEnvFactory => _fromContainer.BlockProducerEnvFactory;
    protected ISealer Sealer => _fromContainer.Sealer;

    public static TransactionBuilder<Transaction> BuildSimpleTransaction => Builders.Build.A.Transaction.To(AccountB);

    public IContainer Container { get; set; } = null!;
    private ChainSpec? _chainSpec = null!;
    protected ChainSpec ChainSpec => _chainSpec ??= CreateChainSpec();

    // Resolving all these component at once is faster.
    protected FromContainer _fromContainer = null!;
    public sealed class FromContainer(
        Lazy<IStateReader> stateReader,
        Lazy<IEthereumEcdsa> ethereumEcdsa,
        Lazy<INonceManager> nonceManager,
        Lazy<IReceiptStorage> receiptStorage,
        Lazy<ITxPool> txPool,
        Lazy<IWorldStateManager> worldStateManager,
        Lazy<IReadOnlyList<IBlockPreprocessorStep>> blockPreprocessorSteps,
        Lazy<IBlockTree> blockTree,
        Lazy<IBlockFinder> blockFinder,
        Lazy<ILogFinder> logFinder,
        Lazy<IChainHeadInfoProvider> chainHeadInfoProvider,
        Lazy<IDbProvider> dbProvider,
        Lazy<ISpecProvider> specProvider,
        Lazy<ISealEngine> sealEngine,
        Lazy<ITransactionComparerProvider> transactionComparerProvider,
        Lazy<IPoSSwitcher> poSSwitcher,
        Lazy<IChainLevelInfoRepository> chainLevelInfoRepository,
        Lazy<IMainProcessingContext> mainProcessingContext,
        Lazy<IReadOnlyTxProcessingEnvFactory> readOnlyTxProcessingEnvFactory,
        Lazy<IBlockProducerEnvFactory> blockProducerEnvFactory,
        Lazy<Configuration> configuration,
        Lazy<TestBlockchainUtil> testBlockchainUtil,
        Lazy<PoWTestBlockchainUtil> poWTestBlockchainUtil,
        Lazy<ManualTimestamper> manualTimestamper,
        Lazy<IManualBlockProductionTrigger> blockProductionTrigger,
        Lazy<IShareableTxProcessorSource> shareableTxProcessorSource,
        Lazy<ISealer> sealer,
        Lazy<IForkInfo> forkInfo
    )
    {
        public IStateReader StateReader => stateReader.Value;
        public IEthereumEcdsa EthereumEcdsa => ethereumEcdsa.Value;
        public INonceManager NonceManager => nonceManager.Value;
        public IReceiptStorage ReceiptStorage => receiptStorage.Value;
        public ITxPool TxPool => txPool.Value;
        public IWorldStateManager WorldStateManager => worldStateManager.Value;
        public IReadOnlyList<IBlockPreprocessorStep> BlockPreprocessorSteps => blockPreprocessorSteps.Value;
        public IBlockTree BlockTree => blockTree.Value;
        public IBlockFinder BlockFinder => blockFinder.Value;
        public ILogFinder LogFinder => logFinder.Value;
        public IChainHeadInfoProvider ChainHeadInfoProvider => chainHeadInfoProvider.Value;
        public IDbProvider DbProvider => dbProvider.Value;
        public ISpecProvider SpecProvider => specProvider.Value;
        public ISealEngine SealEngine => sealEngine.Value;
        public ITransactionComparerProvider TransactionComparerProvider => transactionComparerProvider.Value;
        public IPoSSwitcher PoSSwitcher => poSSwitcher.Value;
        public IChainLevelInfoRepository ChainLevelInfoRepository => chainLevelInfoRepository.Value;
        public IMainProcessingContext MainProcessingContext => mainProcessingContext.Value;
        public IReadOnlyTxProcessingEnvFactory ReadOnlyTxProcessingEnvFactory => readOnlyTxProcessingEnvFactory.Value;
        public IBlockProducerEnvFactory BlockProducerEnvFactory => blockProducerEnvFactory.Value;
        public Configuration Configuration => configuration.Value;
        public TestBlockchainUtil TestBlockchainUtil => testBlockchainUtil.Value;
        public PoWTestBlockchainUtil PoWTestBlockchainUtil => poWTestBlockchainUtil.Value;
        public ManualTimestamper ManualTimestamper => manualTimestamper.Value;
        public IManualBlockProductionTrigger BlockProductionTrigger => blockProductionTrigger.Value;
        public IShareableTxProcessorSource ShareableTxProcessorSource => shareableTxProcessorSource.Value;
        public ISealer Sealer => sealer.Value;
        public IForkInfo ForkInfo => forkInfo.Value;
    }

    public class Configuration
    {
        public bool SuggestGenesisOnStart = true;
        public bool AddBlockOnStart = true;
        public UInt256 AccountInitialValue = InitialValue;
        public long SlotTime = 1;
        public string? SealEngineType;
    }

    // Please don't add any new parameter to this method. Pass any customization via autofac's configuration
    // or override method or a utility function that wrap around the autofac configuration.
    // Try to use plugin's module where possible to make sure prod and test components are wired similarly.
    protected virtual async Task<TestBlockchain> Build(Action<ContainerBuilder>? configurer = null)
    {
        JsonSerializer = new EthereumJsonSerializer();

        IConfig[] configs = [.. CreateConfigs()];
        IConfigProvider configProvider = new ConfigProvider(configs);
        // A fixture that returns its own IFlatDbConfig from CreateConfigs has pinned the backend (and often
        // HistoryEnabled with it), so UseFlatDb must not be stamped over it.
        if (!TestStateBackend.PinsBackend(configs))
        {
            configProvider.GetConfig<IFlatDbConfig>().Enabled = UseFlatDb;
        }

        ContainerBuilder builder = ConfigureContainer(new ContainerBuilder(), configProvider);
        ConfigureContainer(builder, configProvider);
        configurer?.Invoke(builder);
        builder.ConfigureTestConfiguration(conf => conf.SealEngineType = SealEngineType);

        Container = builder.Build();
        _fromContainer = Container.Resolve<FromContainer>();

        Configuration testConfiguration = _fromContainer.Configuration;

        BlockProcessingQueue.Start();

        BlockProducer = CreateTestBlockProducer();
        BlockProducerRunner ??= CreateBlockProducerRunner();
        BlockProducerRunner.Start();
        Suggester = new ProducedBlockSuggester(BlockTree, BlockProducerRunner);

        if (testConfiguration.SuggestGenesisOnStart)
        {
            // The block added event is not waited by genesis, but its needed to wait here so that `AddBlock` wait correctly.
            Task newBlockWaiter = BlockTree.WaitForNewBlock(this.CancellationToken);
            MainProcessingContext.GenesisLoader.Load();
            await newBlockWaiter;
        }

        if (testConfiguration.AddBlockOnStart)
            await AddBlocksOnStart();

        return this;
    }

    /// <summary>
    /// Whether this test chain uses the flat state backend. Defaults to the suite-wide selection
    /// (<see cref="TestStateBackend.UseFlatDb"/>, i.e. flat unless <c>TEST_USE_TRIE=1</c>); set this to
    /// <c>true</c>/<c>false</c> per fixture to pin a backend.
    /// </summary>
    /// <remarks>
    /// Backend-agnostic tests can leave this at the default. Pin to <c>false</c> for tests that assert
    /// patricia-specific behaviour (trie structure, state root consistency across reorgs, full pruning, trie
    /// healing, missing-trie-node errors); pin to <c>true</c> to assert a flat-only fix. A fixture that
    /// returns its own <see cref="IFlatDbConfig"/> from <see cref="CreateConfigs"/> pins the backend that way
    /// instead, and this property is not applied over it.
    /// </remarks>
    public bool UseFlatDb { get; set; } = TestStateBackend.UseFlatDb;

    protected virtual ChainSpec CreateChainSpec() => new();

    protected virtual ContainerBuilder ConfigureContainer(ContainerBuilder builder, IConfigProvider configProvider) =>
        builder
            .AddModule(new PseudoNethermindModule(ChainSpec, configProvider, LimboLogs.Instance))
            .AddModule(new TestEnvironmentModule(TestItem.PrivateKeyA, Random.Shared.Next().ToString()))
            .AddSingleton<ISpecProvider>(MainnetSpecProvider.Instance)
            .AddDecorator<ISpecProvider>((ctx, specProvider) => WrapSpecProvider(specProvider))
            .AddSingleton<ManualTimestamper>(new ManualTimestamper(InitialTimestamp))
            .AddSingleton<Configuration>()
            .AddSingleton<FromContainer>()
            .AddScoped<IGenesisBuilder, TestGenesisBuilder>()

            // Some validator configurations
            .AddSingleton<ISealValidator>(Always.Valid)
            .AddSingleton<IUnclesValidator>(Always.Valid)
            .AddSingleton<ISealer>(new NethDevSealEngine(TestItem.AddressD))

            .AddSingleton<IBlockProducer>((_) => BlockProducer)
            .AddSingleton<IBlockProducerRunner>((_) => BlockProducerRunner)

            .AddSingleton<TestBlockchainUtil.Config, Configuration>((cfg) => new TestBlockchainUtil.Config(cfg.SlotTime))

            .AddSingleton((ctx) => new PoWTestBlockchainUtil(
                ctx.Resolve<IBlockProducerRunner>(),
                ctx.Resolve<IManualBlockProductionTrigger>(),
                ctx.Resolve<ManualTimestamper>(),
                ctx.Resolve<IBlockTree>(),
                ctx.Resolve<ITxPool>(),
                ctx.Resolve<Configuration>().SlotTime
            ))
    ;

    protected virtual IEnumerable<IConfig> CreateConfigs() => [new BlocksConfig()
        {
            MinGasPrice = 0 // Tx pool test seems to need this.
        }];

    private static ISpecProvider WrapSpecProvider(ISpecProvider specProvider)
    {
        ISpecProvider unwrapped =
            specProvider is Nethermind.State.OverridableEnv.OverridableSpecProvider envSpecProvider
                ? envSpecProvider.SpecProvider
                : specProvider;

        return unwrapped is TestSpecProvider { AllowTestChainOverride: false }
            ? specProvider
            : new OverridableSpecProvider(specProvider, static s => new OverridableReleaseSpec(s) { IsEip3607Enabled = false });
    }

    protected virtual IBlockProducer CreateTestBlockProducer()
    {
        IBlockProducerEnv env = BlockProducerEnvFactory.CreatePersistent();
        return new TestBlockProducer(
            env.TxSource,
            env.ChainProcessor,
            env.ReadOnlyStateProvider,
            Sealer,
            BlockTree,
            Timestamper,
            SpecProvider,
            LogManager,
            BlocksConfig);
    }

    protected virtual IBlockProducerRunner CreateBlockProducerRunner() => new StandardBlockProducerRunner(BlockProductionTrigger, BlockTree, BlockProducer);

    public ILogManager LogManager => Container.Resolve<ILogManager>();

    /// <summary>Deploys the system contracts that the execution requests of <paramref name="finalSpec"/> read from.</summary>
    /// <remarks>
    /// Keyed on the final spec, so a genesis built at any point of a fork schedule stays valid once a later fork reading
    /// requests (EIP-7002, EIP-7251, EIP-8282, EIP-8483) activates.
    /// </remarks>
    public static void DeployRequestPredeploys(IWorldState state, IReleaseSpec? finalSpec, IReleaseSpec genesisSpec)
    {
        if (finalSpec?.WithdrawalsEnabled is true)
        {
            state.CreateAccount(Eip7002Constants.WithdrawalRequestPredeployAddress, 0, Eip7002TestConstants.Nonce);
            state.InsertCode(Eip7002Constants.WithdrawalRequestPredeployAddress, Eip7002TestConstants.CodeHash, Eip7002TestConstants.Code, genesisSpec);
        }

        if (finalSpec?.ConsolidationRequestsEnabled is true)
        {
            state.CreateAccount(Eip7251Constants.ConsolidationRequestPredeployAddress, 0, Eip7251TestConstants.Nonce);
            state.InsertCode(Eip7251Constants.ConsolidationRequestPredeployAddress, Eip7251TestConstants.CodeHash, Eip7251TestConstants.Code, genesisSpec);
        }

        if (finalSpec?.BuilderRequestsEnabled is true)
        {
            state.CreateAccount(Eip8282Constants.BuilderDepositRequestPredeployAddress, 0, Eip8282TestConstants.BuilderDeposit.Nonce);
            state.InsertCode(Eip8282Constants.BuilderDepositRequestPredeployAddress, Eip8282TestConstants.BuilderDeposit.CodeHash, Eip8282TestConstants.BuilderDeposit.Code, genesisSpec);

            state.CreateAccount(Eip8282Constants.BuilderExitRequestPredeployAddress, 0, Eip8282TestConstants.BuilderExit.Nonce);
            state.InsertCode(Eip8282Constants.BuilderExitRequestPredeployAddress, Eip8282TestConstants.BuilderExit.CodeHash, Eip8282TestConstants.BuilderExit.Code, genesisSpec);
        }

        if (finalSpec?.PqRegistrationRequestsEnabled is true)
        {
            state.CreateAccount(Eip8483Constants.PqValidatorRegistrationRequestPredeployAddress, 0, Eip8483TestConstants.PqValidatorRegistration.Nonce);
            state.InsertCode(Eip8483Constants.PqValidatorRegistrationRequestPredeployAddress, Eip8483TestConstants.PqValidatorRegistration.CodeHash, Eip8483TestConstants.PqValidatorRegistration.Code, genesisSpec);

            state.CreateAccount(Eip8483Constants.PqBuilderRegistrationRequestPredeployAddress, 0, Eip8483TestConstants.PqBuilderRegistration.Nonce);
            state.InsertCode(Eip8483Constants.PqBuilderRegistrationRequestPredeployAddress, Eip8483TestConstants.PqBuilderRegistration.CodeHash, Eip8483TestConstants.PqBuilderRegistration.Code, genesisSpec);

            // Both contracts STATICCALL the verifier to check the proof of possession and revert when it has no code.
            state.CreateAccount(Eip8483TestConstants.LeanXmssVerifier.Address, 0, Eip8483TestConstants.LeanXmssVerifier.Nonce);
            state.InsertCode(Eip8483TestConstants.LeanXmssVerifier.Address, Eip8483TestConstants.LeanXmssVerifier.CodeHash, Eip8483TestConstants.LeanXmssVerifier.Code, genesisSpec);
        }
    }

    private class TestGenesisBuilder(
        ISpecProvider specProvider,
        IWorldState state,
        IGenesisPostProcessor[] postProcessors,
        Configuration testConfiguration
    ) : IGenesisBuilder
    {
        public Block Build()
        {
            // Eip4788 precompile state account
            if (specProvider.GenesisSpec.IsBeaconBlockRootAvailable)
            {
                state.CreateAccount(specProvider.GenesisSpec.Eip4788ContractAddress!, 1);
                state.InsertCode(Eip4788Constants.BeaconRootsAddress, Eip4788TestConstants.CodeHash, Eip4788TestConstants.Code, specProvider.GenesisSpec);
            }

            // Eip2935
            if (specProvider.GenesisSpec.IsEip2935Enabled)
            {
                state.CreateAccount(specProvider.GenesisSpec.Eip2935ContractAddress!, 1);
                state.InsertCode(Eip2935Constants.BlockHashHistoryAddress, Eip2935TestConstants.CodeHash, Eip2935TestConstants.Code, specProvider.GenesisSpec);
            }

            state.CreateAccount(TestItem.AddressA, testConfiguration.AccountInitialValue);
            state.CreateAccount(TestItem.AddressB, testConfiguration.AccountInitialValue);
            state.CreateAccount(TestItem.AddressC, testConfiguration.AccountInitialValue);

            byte[] code = Bytes.FromHexString("0xabcd");
            state.InsertCode(TestItem.AddressA, code, specProvider.GenesisSpec);
            state.Set(new StorageCell(TestItem.AddressA, UInt256.One), (UInt256)0xabcdef);

            DeployRequestPredeploys(state, specProvider.GetFinalSpec(), specProvider.GenesisSpec);

            BlockBuilder genesisBlockBuilder = Builders.Build.A.Block.Genesis;

            if (specProvider.GenesisSpec.IsEip4844Enabled)
            {
                genesisBlockBuilder.WithBlobGasUsed(0);
                genesisBlockBuilder.WithExcessBlobGas(0);
            }

            if (specProvider.GenesisSpec.IsBeaconBlockRootAvailable)
            {
                genesisBlockBuilder.WithParentBeaconBlockRoot(Keccak.Zero);
            }

            if (specProvider.GenesisSpec.RequestsEnabled)
            {
                genesisBlockBuilder.WithEmptyRequestsHash();
            }

            if (specProvider.GenesisSpec.BlockLevelAccessListsEnabled)
            {
                genesisBlockBuilder.WithBlockAccessListHash(Keccak.OfAnEmptySequenceRlp);
            }

            if (specProvider.GenesisSpec.IsEip7843Enabled)
            {
                genesisBlockBuilder.WithSlotNumber(0);
            }

            if (specProvider.GenesisSpec.IsEip7668Enabled)
            {
                genesisBlockBuilder.WithBloom(Bloom.ZeroLength);
            }

            Block genesisBlock = genesisBlockBuilder.TestObject;

            foreach (IGenesisPostProcessor genesisPostProcessor in postProcessors)
            {
                genesisPostProcessor.PostProcess(genesisBlock);
            }

            state.Commit(specProvider.GenesisSpec);
            state.CommitTree(0);
            genesisBlock.Header.StateRoot = state.StateRoot;
            genesisBlock.Header.Hash = genesisBlock.Header.CalculateHash();
            return genesisBlock;
        }
    }

    protected virtual AutoCancelTokenSource CreateCancellationSource() => AutoCancelTokenSource.ThatCancelAfter(Debugger.IsAttached ? TimeSpan.FromMilliseconds(-1) : TimeSpan.FromMilliseconds(TestTimeout));

    protected virtual async Task AddBlocksOnStart()
    {
        await AddBlock();
        await AddBlock(CreateTransactionBuilder().WithNonce(0).SignedAndResolved(TestItem.PrivateKeyA).TestObject);
        await AddBlock(CreateTransactionBuilder().WithNonce(1).SignedAndResolved(TestItem.PrivateKeyA).TestObject, CreateTransactionBuilder().WithNonce(2).SignedAndResolved(TestItem.PrivateKeyA).TestObject);

        using AutoCancelTokenSource cts = CreateCancellationSource();
        while (true)
        {
            cts.Token.ThrowIfCancellationRequested();
            if (BlockTree.Head?.Number == HeadNumber) return;
            await Task.Delay(1, cts.Token);
        }
    }

    private TransactionBuilder<Transaction> CreateTransactionBuilder()
    {
        TransactionBuilder<Transaction> txBuilder = BuildSimpleTransaction;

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

    public async Task WaitForNewHead() => await BlockTree.WaitForNewBlock(CreateCancellationSource().Token);

    public Task WaitForNewHeadWhere(Func<Block, bool> predicate) =>
        Wait.ForEventCondition<BlockReplacementEventArgs>(
            CreateCancellationSource().Token,
            (h) => BlockTree.BlockAddedToMain += h,
            (h) => BlockTree.BlockAddedToMain -= h,
            (e) => predicate(e.Block));

    public virtual Task<Block> AddBlock(params Transaction[] transactions) => TestUtil.AddBlockAndWaitForHead(false, CreateCancellationSource().Token, transactions);

    public Task<Block> AddBlock(TestBlockchainUtil.AddBlockFlags flags, params Transaction[] transactions) => TestUtil.AddBlock(flags, CreateCancellationSource().Token, transactions);

    public virtual Task<Block> AddBlockFromParent(BlockHeader parent, params Transaction[] transactions) => TestUtil.AddBlock(parent, TestBlockchainUtil.AddBlockFlags.DoNotWaitForHead, CreateCancellationSource().Token, transactions);

    public async Task AddBlockMayMissTx(params Transaction[] transactions) => await TestUtil.AddBlockAndWaitForHead(true, CreateCancellationSource().Token, transactions);

    public async Task AddBlockMayHaveExtraTx(params Transaction[] transactions) => await TestUtil.AddBlockMayHaveExtraTx(true, CreateCancellationSource().Token, transactions);

    public async Task AddBlockThroughPoW(params Transaction[] transactions) => await PoWTestUtil.AddBlockAndWaitForHead(CreateCancellationSource().Token, transactions);

    public async Task AddBlockDoNotWaitForHead(params Transaction[] transactions) => await TestUtil.AddBlockDoNotWaitForHead(false, CreateCancellationSource().Token, transactions);

    public void AddTransactions(params Transaction[] txs)
    {
        for (int i = 0; i < txs.Length; i++)
        {
            TxPool.SubmitTx(txs[i], TxHandlingOptions.None);
        }
    }

    public virtual void Dispose()
    {
        BlockProducerRunner.StopAsync();
        Container.Dispose();
    }

    /// <summary>
    /// Creates a simple transfer transaction with value defined by <paramref name="ether"/>
    /// from a rich account to <paramref name="address"/>
    /// </summary>
    /// <param name="address">Address to add funds to</param>
    /// <param name="ether">Value of ether to add to the account</param>
    /// <returns></returns>
    public async Task AddFunds(Address address, UInt256 ether) =>
        await AddBlockMayMissTx(GetFundsTransaction(address, ether));

    public async Task AddFunds(params (Address address, UInt256 ether)[] funds) =>
        await AddBlock(funds.Select((f, i) => GetFundsTransaction(f.address, f.ether, (uint)i)).ToArray());

    public async Task AddFundsAfterLondon(params (Address address, UInt256 ether)[] funds) =>
        await AddBlock(funds.Select((f, i) => GetFunds1559Transaction(f.address, f.ether, (uint)i)).ToArray());

    private Transaction GetFundsTransaction(Address address, UInt256 ether, uint index = 0)
    {
        ulong nonce = StateReader.GetNonce(BlockTree.Head!.Header, TestItem.AddressA);
        Transaction tx = Builders.Build.A.Transaction
            .To(address)
            .WithNonce(nonce + index)
            .WithValue(ether)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        return tx;
    }

    private Transaction GetFunds1559Transaction(Address address, UInt256 ether, uint index = 0)
    {
        ulong nonce = StateReader.GetNonce(BlockTree.Head!.Header, TestItem.AddressA);
        Transaction tx = Builders.Build.A.Transaction
            .To(address)
            .WithNonce(nonce + index)
            .WithMaxFeePerGas(20.GWei)
            .WithMaxPriorityFeePerGas(5.GWei)
            .WithType(TxType.EIP1559)
            .WithValue(ether)
            .WithChainId(MainnetSpecProvider.Instance.ChainId)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        return tx;
    }
}

public static class ContainerBuilderExtensions
{
    public static ContainerBuilder ConfigureTestConfiguration(this ContainerBuilder builder, Action<TestBlockchain.Configuration> configurer) =>
        builder.AddDecorator<TestBlockchain.Configuration>((_, conf) =>
        {
            configurer(conf);
            return conf;
        });
}
