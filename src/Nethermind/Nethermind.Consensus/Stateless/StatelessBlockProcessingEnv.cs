// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Tracing;
using Nethermind.Config;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Exceptions;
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
    ILogManager logManager,
    BlockProcessor.BlockValidationTransactionsExecutor.ITransactionProcessedEventHandler? transactionProcessed = null)
{
    private IBlockProcessor? _blockProcessor;
    private IBlockValidator? _blockValidator;
    private IWorldState? _worldState;
    private StatelessBlockTree? _blockTree;
    private BlockHeader? _parentHeader;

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

    public IBlockValidator BlockValidator => _blockValidator ??= CreateBlockValidator();

    public IBlockProcessor BlockProcessor => _blockProcessor ??= GetProcessor();

    public IWorldState WorldState => _worldState ??= CreateWorldState(CreateScopeProvider(witness, logManager), logManager);

    /// <summary>Creates the world state over the witness, where a bytecode access fails when the witness lacks the code.</summary>
    private static partial IWorldState CreateWorldState(IWorldStateScopeProvider scopeProvider, ILogManager logManager);

    /// <summary>Creates the block's code cache, sized for <see cref="CodeCacheCapacity"/> codes.</summary>
    private static partial ICodeCache CreateCodeCache();

    /// <summary>Creates the provider of world-state scopes over the witness.</summary>
    private partial IWorldStateScopeProvider CreateScopeProvider(Witness witness, ILogManager logManager);

    private StatelessBlockTree BlockTree
    {
        get
        {
            if (_blockTree is null)
            {
                using ArrayPoolList<BlockHeader> headers = witness.DecodeHeaders();
                _blockTree = new StatelessBlockTree(headers);
                _parentHeader = headers.Count > 0 ? headers[^1] : null;
            }

            return _blockTree;
        }
    }

    /// <summary>
    /// Validates <paramref name="suggestedBlock"/> against the witness's last header, its parent, then executes it over
    /// the witness state and validates the result.
    /// </summary>
    public StatelessBlockProcessingResult Process(Block suggestedBlock, bool validateHashes = true)
    {
        StatelessBlockTree blockTree = BlockTree;
        _parentHeader ??= suggestedBlock.Header.ParentHash is { } parentHash ? blockTree.FindHeader(parentHash, BlockTreeLookupOptions.None) : null;
        if (_parentHeader is null || suggestedBlock.Header.ParentHash != _parentHeader.Hash)
        {
            return StatelessBlockProcessingResult.Invalid("Witness is missing the parent header");
        }

        if (!BlockValidator.ValidateSuggestedBlock(suggestedBlock, _parentHeader, out string? error, validateHashes))
        {
            return StatelessBlockProcessingResult.Invalid(error);
        }

        if (!WorldState.TryBeginScope(_parentHeader, out IDisposable? scope))
        {
            return StatelessBlockProcessingResult.Invalid("The witness does not contain the parent state root.");
        }

        using (scope)
        {
            Block processedBlock;
            TxReceipt[] receipts;
            try
            {
                (processedBlock, receipts) = BlockProcessor.ProcessOne(
                    suggestedBlock, ProcessingOptions.ReadOnlyChain, NullBlockTracer.Instance, specProvider.GetSpec(suggestedBlock.Header));
            }
            catch (InvalidBlockException e)
            {
                return StatelessBlockProcessingResult.Invalid(e.Message);
            }

            return BlockValidator.ValidateProcessedBlock(processedBlock, receipts, suggestedBlock, out error)
                ? new StatelessBlockProcessingResult(_parentHeader, processedBlock, receipts, null)
                : StatelessBlockProcessingResult.Invalid(error);
        }
    }

    private IBlockValidator CreateBlockValidator()
    {
        IHeaderValidator headerValidator = CreateHeaderValidator(BlockTree);
        return CreateBlockValidator(headerValidator, new UnclesValidator(BlockTree, headerValidator, sealValidator, logManager));
    }

    /// <summary>Builds the header validator over the witness's headers; the default validates Ethereum headers.</summary>
    protected virtual IHeaderValidator CreateHeaderValidator(IBlockTree blockTree) =>
        new HeaderValidator(blockTree, sealValidator, specProvider, logManager);

    protected virtual IBlockValidator CreateBlockValidator(IHeaderValidator headerValidator, IUnclesValidator unclesValidator) =>
        new BlockValidator(new TxValidator(specProvider.ChainId), headerValidator, unclesValidator, specProvider, logManager);

    protected virtual ITransactionProcessorFactory? TransactionProcessorFactory => null;

    protected virtual IBlockProcessor.IBlockTransactionsExecutor DecorateTransactionsExecutor(IBlockProcessor.IBlockTransactionsExecutor executor) => executor;

    protected virtual IBeaconBlockRootHandler CreateBeaconBlockRootHandler(ITransactionProcessor transactionProcessor) =>
        new BeaconBlockRootHandler(transactionProcessor, WorldState);

    protected virtual IExecutionRequestsProcessor CreateExecutionRequestsProcessor(ITransactionProcessor transactionProcessor) =>
        new ExecutionRequestsProcessor(transactionProcessor);

    private BlockProcessor GetProcessor()
    {
        BlockhashProvider blockhashProvider = new(BlockTree, logManager);
        ITransactionProcessor txProcessor = CreateTransactionProcessor(WorldState, blockhashProvider);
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
                transactionProcessorFactory: TransactionProcessorFactory),
            zeroNonceStorageAccountsTransition: new ZeroNonceStorageAccountsTransition(specProvider, BlockTree)
        );
        BlockProcessor.ParallelBlockValidationTransactionsExecutor txExecutor = new(
            new BlockProcessor.BlockValidationTransactionsExecutor(
                new ExecuteTransactionProcessorAdapter(txProcessor),
                WorldState,
                transactionProcessed
            ),
            WorldState,
            specProvider,
            blockAccessListManager,
            logManager
        );

        return new BlockProcessor(
            specProvider,
            BlockValidator,
            NoBlockRewards.Instance,
            DecorateTransactionsExecutor(txExecutor),
            WorldState,
            NullReceiptStorage.Instance,
            CreateBeaconBlockRootHandler(txProcessor),
            new BlockhashStore(WorldState),
            logManager,
            new WithdrawalProcessor(WorldState, logManager),
            CreateExecutionRequestsProcessor(txProcessor),
            blockAccessListManager
        );
    }

    private ITransactionProcessor CreateTransactionProcessor(IWorldState state, IBlockhashProvider blockhashProvider)
    {
        EthereumVirtualMachine virtualMachine = new(blockhashProvider, specProvider, logManager);
        CacheCodeInfoRepository codeInfoRepository = new(state, new EthereumPrecompileProvider(), _codeCache);
        return TransactionProcessorFactory?.Create(BlobBaseFeeCalculator.Instance, specProvider, state, virtualMachine, codeInfoRepository, logManager, parallel: false)
            ?? new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, specProvider, state, virtualMachine, codeInfoRepository, logManager);
    }
}
