// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Config;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;

[assembly: InternalsVisibleTo("Nethermind.Stateless.Executor")]

namespace Nethermind.Consensus.Stateless;

public partial class StatelessBlockProcessingEnv(
    Witness witness,
    ISpecProvider specProvider,
    ISealValidator sealValidator,
    ILogManager logManager)
{
    private IBlockProcessor? _blockProcessor;
    private IWorldState? _worldState;
    private readonly StatelessBlockTree? _blockTree;
    private readonly IBlockValidator? _blockValidator;

    internal StatelessBlockProcessingEnv(
        Witness witness,
        ISpecProvider specProvider,
        ISealValidator sealValidator,
        ILogManager logManager,
        StatelessBlockTree blockTree,
        IBlockValidator blockValidator) : this(witness, specProvider, sealValidator, logManager)
    {
        _blockTree = blockTree;
        _blockValidator = blockValidator;
    }
    // Per-block: StaticCodeCache.Instance would leak code across blocks and mask deliberately missing
    // witness code. The first fetch of each hash still reads through the world state.
    private readonly ICodeCache _codeCache = CreateCodeCache();

    // A block touches a few hundred distinct hashes; MemoryAllowance.CodeCacheSize would round up to
    // ~0.4 MB zeroed per block (LOH on the host). On the host overflow only costs a re-read; the guest's
    // map takes this as its initial size and grows past it.
    private const int CodeCacheCapacity = 512;

    public IBlockProcessor BlockProcessor => _blockProcessor ??= GetProcessor();

    public IWorldState WorldState => _worldState ??= CreateWorldState(
        CreateScopeProvider(witness, logManager),
        logManager
    );

    /// <summary>Creates the world state over the witness, where a bytecode access fails when the witness lacks the code.</summary>
    private static partial IWorldState CreateWorldState(IWorldStateScopeProvider scopeProvider, ILogManager logManager);

    /// <summary>Creates the block's code cache, sized for <see cref="CodeCacheCapacity"/> codes.</summary>
    private static partial ICodeCache CreateCodeCache();

    /// <summary>Creates the provider of world-state scopes over the witness.</summary>
    private static partial IWorldStateScopeProvider CreateScopeProvider(Witness witness, ILogManager logManager);

    /// <summary>Makes <paramref name="processor"/>, which runs the system calls, report them where a tool asked for it.</summary>
    /// <remarks>Implemented on the host only: the guest has no tracing.</remarks>
    partial void TraceSystemCalls(ref ITransactionProcessor processor);

    /// <summary>Sets <paramref name="factory"/> to one whose processors report the system calls where a tool asked for it:
    /// a block with an access list (EIP-7928) runs them on those.</summary>
    /// <inheritdoc cref="TraceSystemCalls(ref ITransactionProcessor)" path="/remarks"/>
    partial void TraceSystemCalls(ref ITransactionProcessorFactory? factory);

    private BlockProcessor GetProcessor()
    {
        using ArrayPoolList<BlockHeader>? readOnlyCollection = _blockTree is null ? witness.DecodeHeaders() : null;
        StatelessBlockTree statelessBlockTree = _blockTree ?? new(readOnlyCollection!);
        BlockhashProvider blockhashProvider = new(statelessBlockTree, logManager);
        EthereumTransactionProcessor txProcessor = CreateTransactionProcessor(WorldState, blockhashProvider);
        ITransactionProcessorFactory? balProcessorFactory = null;
        TraceSystemCalls(ref balProcessorFactory);
        BlockAccessListManager blockAccessListManager = new(
            WorldState,
            logManager,
            new BlocksConfig()
            {
                ParallelExecution = false,
                ParallelExecutionBatchRead = false
            },
            new WithdrawalProcessorFactory(logManager),
            new BalTxProcessorFactory(blockhashProvider, specProvider, logManager,
                codeInfoRepositoryFactory: state => new CacheCodeInfoRepository(state, new EthereumPrecompileProvider(), _codeCache),
                transactionProcessorFactory: balProcessorFactory),
            zeroNonceStorageAccountsTransition: new ZeroNonceStorageAccountsTransition(specProvider, statelessBlockTree)
        );
        BlockProcessor.ParallelBlockValidationTransactionsExecutor txExecutor = new(
            new BlockProcessor.BlockValidationTransactionsExecutor(
                new ExecuteTransactionProcessorAdapter(txProcessor),
                WorldState
            ),
            WorldState,
            specProvider,
            blockAccessListManager,
            logManager
        );

        ITransactionProcessor systemCallProcessor = txProcessor;
        TraceSystemCalls(ref systemCallProcessor);

        return new BlockProcessor(
            specProvider,
            _blockValidator ?? CreateBlockValidator(statelessBlockTree),
            NoBlockRewards.Instance,
            txExecutor,
            WorldState,
            NullReceiptStorage.Instance,
            new BeaconBlockRootHandler(systemCallProcessor, WorldState),
            new BlockhashStore(WorldState),
            logManager,
            new WithdrawalProcessor(WorldState, logManager),
            new ExecutionRequestsProcessor(systemCallProcessor),
            blockAccessListManager
        );
    }

    private BlockValidator CreateBlockValidator(StatelessBlockTree blockTree)
    {
        HeaderValidator headerValidator = new(blockTree, sealValidator, specProvider, logManager);
        return new BlockValidator(
            new TxValidator(specProvider.ChainId),
            headerValidator,
            new UnclesValidator(blockTree, headerValidator, sealValidator, logManager),
            specProvider,
            logManager
        );
    }

    private EthereumTransactionProcessor CreateTransactionProcessor(IWorldState state, IBlockhashProvider blockhashProvider)
        => new(
            BlobBaseFeeCalculator.Instance,
            specProvider,
            state,
            new EthereumVirtualMachine(blockhashProvider, specProvider, logManager),
            new CacheCodeInfoRepository(state, new EthereumPrecompileProvider(), _codeCache),
            logManager
        );
}
