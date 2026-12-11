// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Metrics = Nethermind.Blockchain.Metrics;

[assembly: InternalsVisibleTo("Nethermind.Merge.Plugin.Test")]
namespace Nethermind.Consensus.Producers
{
    /// <summary>
    /// I think this class can be significantly simplified if we split the block production into a pipeline:
    /// * prepare block frame
    /// * select transactions
    /// * seal
    /// Then the pipeline can be build from separate components
    /// And each separate component can be tested independently
    /// This would also simplify injection of various behaviours into NethDev pipeline
    /// </summary>
    public abstract class BlockProducerBase : IBlockProducer
    {
        protected IBlockchainProcessor Processor { get; }
        protected IBlockTree BlockTree { get; }
        protected readonly IGasLimitCalculator GasLimitCalculator;
        private ITimestamper Timestamper { get; }

        protected ISealer Sealer { get; }
        private IWorldState StateProvider { get; }
        private readonly IDifficultyCalculator _difficultyCalculator;
        protected readonly ISpecProvider _specProvider;
        protected internal ITxSource TxSource { get; set; }
        protected readonly int BlockProductionTimeoutMs;
        protected readonly SemaphoreSlim _producingBlockLock = new(1);
        private CancellationToken _abandonToken;
        protected ILogger Logger { get; }
        protected readonly IBlocksConfig _blocksConfig;
        internal virtual bool SupportsIncrementalPayloads => false;

        protected BlockProducerBase(
            ITxSource? txSource,
            IBlockchainProcessor? processor,
            ISealer? sealer,
            IBlockTree? blockTree,
            IWorldState? stateProvider,
            IGasLimitCalculator? gasLimitCalculator,
            ITimestamper? timestamper,
            ISpecProvider? specProvider,
            ILogManager? logManager,
            IDifficultyCalculator? difficultyCalculator,
            IBlocksConfig? blocksConfig)
        {
            TxSource = txSource ?? throw new ArgumentNullException(nameof(txSource));
            Processor = processor ?? throw new ArgumentNullException(nameof(processor));
            Sealer = sealer ?? throw new ArgumentNullException(nameof(sealer));
            BlockTree = blockTree ?? throw new ArgumentNullException(nameof(blockTree));
            StateProvider = stateProvider ?? throw new ArgumentNullException(nameof(stateProvider));
            GasLimitCalculator = gasLimitCalculator ?? throw new ArgumentNullException(nameof(gasLimitCalculator));
            Timestamper = timestamper ?? throw new ArgumentNullException(nameof(timestamper));
            _specProvider = specProvider ?? throw new ArgumentNullException(nameof(specProvider));
            _difficultyCalculator = difficultyCalculator ?? throw new ArgumentNullException(nameof(difficultyCalculator));
            Logger = logManager?.GetClassLogger<BlockProducerBase>() ?? throw new ArgumentNullException(nameof(logManager));
            _blocksConfig = blocksConfig ?? throw new ArgumentNullException(nameof(blocksConfig));

            BlockProductionTimeoutMs = _blocksConfig.BlockProductionTimeoutMs;
        }

        public Task<Block?> BuildBlock(BlockHeader? parentHeader = null, IBlockTracer? blockTracer = null,
            PayloadAttributes? payloadAttributes = null, IBlockProducer.Flags flags = IBlockProducer.Flags.None, CancellationToken token = default) =>
            BuildBlock(parentHeader, blockTracer, payloadAttributes, flags, token, default);

        public async Task<Block?> BuildBlock(BlockHeader? parentHeader, IBlockTracer? blockTracer,
            PayloadAttributes? payloadAttributes, IBlockProducer.Flags flags, CancellationToken token, CancellationToken abandonToken)
        {
            Block? block = null;
            if (await _producingBlockLock.WaitAsync(BlockProductionTimeoutMs, token))
            {
                _abandonToken = abandonToken;
                try
                {
                    block = await TryProduceNewBlock(token, parentHeader, blockTracer, payloadAttributes, flags);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    if (Logger.IsError) Logger.Error("Failed to produce block", e);
                    Metrics.FailedBlockSeals++;
                    throw;
                }
                finally
                {
                    _abandonToken = default;
                    _producingBlockLock.Release();
                }
            }
            else
            {
                if (Logger.IsInfo) Logger.Info("Failed to produce block, previous block is still being produced");
            }

            return block;
        }

        protected virtual Task<Block?> TryProduceNewBlock(CancellationToken token, BlockHeader? parentHeader, IBlockTracer? blockTracer = null, PayloadAttributes? payloadAttributes = null, IBlockProducer.Flags flags = IBlockProducer.Flags.None)
        {
            if (parentHeader is null)
            {
                if (Logger.IsWarn) Logger.Warn("Preparing new block - parent header is null");
            }
            else
            {
                bool dontSeal = (flags & IBlockProducer.Flags.DontSeal) != 0;
                if (dontSeal || Sealer.CanSeal(parentHeader.Number + 1, parentHeader.Hash))
                {
                    Interlocked.Exchange(ref Metrics.CanProduceBlocks, 1);
                    return ProduceNewBlock(parentHeader, token, blockTracer, payloadAttributes, flags);
                }
                else
                {
                    Interlocked.Exchange(ref Metrics.CanProduceBlocks, 0);
                }
            }

            Metrics.FailedBlockSeals++;
            return Task.FromResult((Block?)null);
        }

        private Task<Block?> ProduceNewBlock(BlockHeader parent, CancellationToken token, IBlockTracer? blockTracer, PayloadAttributes? payloadAttributes = null, IBlockProducer.Flags flags = IBlockProducer.Flags.None)
        {
            BlockToProduce block = PrepareBlock(parent, payloadAttributes, flags);
            block.AbandonToken = _abandonToken;
            if (SupportsIncrementalPayloads && _blocksConfig.BuildPayloadsIncrementally && !_blocksConfig.BuildBlocksOnMainState &&
                payloadAttributes?.GetType() == typeof(PayloadAttributes) && blockTracer is PayloadImprovementTracer improvement)
            {
                improvement.Discarded = false;
                improvement.DiscardedWatermark = null;
                block.PayloadRound = improvement.Round;
                TxPoolTxSource? pool = TxSource as TxPoolTxSource ?? (TxSource as CompositeTxSource)?.StandardPoolWithoutInclusionList;
                if ((flags & IBlockProducer.Flags.EmptyBlock) == 0 && payloadAttributes.InclusionListTransactions is not { Length: > 0 } &&
                    (payloadAttributes.InclusionLists is not { } inclusionLists || InclusionLists.IsEmpty(inclusionLists)) &&
                    pool is { UsesStandardFeeOrder: true })
                {
                    block.ArrivalWatermark = new(block.Header, _specProvider.GetSpec(block.Header), _blocksConfig);
                    block.Transactions = pool.GetTransactions(parent, block.Header, block.GasLimit, filterSource: true, block.ArrivalWatermark);
                }
            }
            if (StateProvider.HasStateForTargetBlock(block.Header))
            {
                if (PreparedBlockCanBeMined(block))
                {
                    Block? processedBlock = ProcessPreparedBlock(block, blockTracer, token);
                    if (processedBlock is null)
                    {
                        if (blockTracer is PayloadImprovementTracer { Discarded: true }) return Task.FromResult<Block?>(null);
                        if (Logger.IsError) Logger.Error("Block prepared by block producer was rejected by processor.");
                        Metrics.FailedBlockSeals++;
                    }
                    else
                    {
                        if ((flags & IBlockProducer.Flags.DontSeal) != 0) return Task.FromResult(processedBlock);

                        return SealBlock(processedBlock, parent, token).ContinueWith((Func<Task<Block?>, Block?>)(t =>
                        {
                            if (t.IsCompletedSuccessfully)
                            {
                                if (t.Result is not null)
                                {
                                    if (Logger.IsDebug)
                                        Logger.Debug($"Produced block {t.Result.ToString(Block.Format.HashNumberDiffAndTx)}");
                                    Metrics.BlocksSealed++;
                                    return t.Result;
                                }
                                else
                                {
                                    if (Logger.IsInfo)
                                        Logger.Info(
                                            $"Failed to produce block {processedBlock.ToString(Block.Format.HashNumberDiffAndTx)} (null seal)");
                                    Metrics.FailedBlockSeals++;
                                }
                            }
                            else if (t.IsFaulted)
                            {
                                if (Logger.IsError) Logger.Error("Producing failed", t.Exception);
                                Metrics.FailedBlockSeals++;
                            }
                            else if (t.IsCanceled)
                            {
                                if (Logger.IsInfo) Logger.Info($"Producing block {processedBlock.Number} cancelled");
                                Metrics.FailedBlockSeals++;
                            }

                            return null;
                        }), CancellationToken.None);
                    }
                }
            }

            return Task.FromResult((Block?)null);
        }

        protected virtual Task<Block> SealBlock(Block block, BlockHeader parent, CancellationToken token) =>
            Sealer.SealBlock(block, token);

        protected virtual Block? ProcessPreparedBlock(Block block, IBlockTracer? blockTracer,
            CancellationToken token = default) => Processor.Process(block, GetProcessingOptions(), blockTracer ?? NullBlockTracer.Instance, token);

        private bool PreparedBlockCanBeMined(Block? block)
        {
            if (block is null)
            {
                if (Logger.IsError) Logger.Error("Failed to prepare block for mining.");
                return false;
            }

            return true;
        }

        protected virtual BlockHeader PrepareBlockHeader(BlockHeader parent,
            PayloadAttributes? payloadAttributes = null)
        {
            ulong timestamp = payloadAttributes?.Timestamp ?? Math.Max(parent.Timestamp + 1, Timestamper.UnixTime.Seconds);
            Address blockAuthor = payloadAttributes?.SuggestedFeeRecipient ?? Sealer.Address;
            BlockHeader header = new(
                parent.Hash!,
                Keccak.OfAnEmptySequenceRlp,
                blockAuthor,
                UInt256.Zero,
                parent.Number + 1,
                payloadAttributes?.GetGasLimit(parent, GasLimitCalculator) ?? GasLimitCalculator.GetGasLimit(parent),
                timestamp,
                _blocksConfig.GetExtraDataBytes())
            {
                Author = blockAuthor,
                MixHash = payloadAttributes?.PrevRandao,
                ParentBeaconBlockRoot = payloadAttributes?.ParentBeaconBlockRoot,
                SlotNumber = payloadAttributes?.SlotNumber
            };

            UInt256 difficulty = _difficultyCalculator.Calculate(header, parent);
            header.Difficulty = difficulty;
            header.TotalDifficulty = parent.TotalDifficulty + difficulty;

            if (Logger.IsDebug) Logger.Debug($"Setting total difficulty to {parent.TotalDifficulty} + {difficulty}.");

            header.BaseFeePerGas = BaseFeeCalculator.Calculate(parent, _specProvider.GetSpec(header));

            return header;
        }

        protected virtual BlockToProduce PrepareBlock(BlockHeader parent, PayloadAttributes? payloadAttributes = null, IBlockProducer.Flags flags = IBlockProducer.Flags.None)
        {
            BlockHeader header = PrepareBlockHeader(parent, payloadAttributes);

            IEnumerable<MempoolTransaction> transactions = (flags & IBlockProducer.Flags.EmptyBlock) != 0 ?
                Array.Empty<MempoolTransaction>() :
                TxSource.GetTransactions(parent, header, header.GasLimit, payloadAttributes, filterSource: true);

            return new BlockToProduce(header, transactions, Array.Empty<BlockHeader>(), payloadAttributes?.Withdrawals)
            {
                PreparedWithdrawalsRoot = payloadAttributes?.PreparedWithdrawalsRoot
            };
        }

        private ProcessingOptions GetProcessingOptions()
        {
            if (_blocksConfig.BuildBlocksOnMainState)
                return ProcessingOptions.NoValidation | ProcessingOptions.StoreReceipts | ProcessingOptions.DoNotUpdateHead;
            return ProcessingOptions.ProducingBlock;
        }
    }
}
