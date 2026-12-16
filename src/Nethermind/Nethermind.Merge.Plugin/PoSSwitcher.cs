// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Consensus;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Merge.Plugin
{
    /*
      The class is responsible for all logic required to switch to PoS consensus.
      More details: https://eips.ethereum.org/EIPS/eip-3675

      We divided our transition process into three steps:
      1) We reached TTD with PoWs blocks
      2) We received the first forkchoiceUpdated
      3) We finalized the first PoS block

      The important parameters for the transition process:
      TERMINAL_TOTAL_DIFFICULTY, FORK_NEXT_VALUE, TERMINAL_BLOCK_HASH, TERMINAL_BLOCK_NUMBER.

      We have different sources of these parameters. The above list starts from the highest priority:
      1) MergeConfig - we should be able to override every parameter with CLI arguments
      2) ChainSpec - we can specify our parameters during the release. Moreover, it allows us to migrate to geth chainspec in future
      3) Memory/Database - needed for the dynamic process of transition. We won't know a terminal block number before the merge
     */
    public class PoSSwitcher : IPoSSwitcher
    {
        /// <summary>Headers walked back from the head when reconstructing terminal metadata at startup.</summary>
        /// <remarks>Comfortably above one deferred-event processing branch, which is what the walk has to cover.</remarks>
        private const int MaxTerminalReconcileDepth = 256;

        private readonly IMergeConfig _mergeConfig;
        private readonly ISyncConfig _syncConfig;
        private readonly IDb _metadataDb;
        private readonly IBlockTree _blockTree;
        private readonly ISpecProvider _specProvider;
        private readonly ChainSpec _chainSpec;
        private readonly ILogger _logger;
        private readonly Lock _transitionLock = new();

        private ulong? _terminalBlockNumber;
        private ulong? _firstPoSBlockNumber;
        private bool _hasLocalChainCrossedTerminalTotalDifficulty;
        private bool _hasTerminalBlockMetadata;
        private Hash256 _finalizedBlockHash = Keccak.Zero;
        private bool _terminalBlockExplicitSpecified;
        private UInt256? _finalTotalDifficulty;

        public PoSSwitcher(
            IMergeConfig mergeConfig,
            ISyncConfig syncConfig,
            [KeyFilter(DbNames.Metadata)] IDb metadataDb,
            IBlockTree blockTree,
            ISpecProvider specProvider,
            ChainSpec chainSpec,
            ILogManager logManager)
        {
            _mergeConfig = mergeConfig;
            _syncConfig = syncConfig;
            _metadataDb = metadataDb;
            _blockTree = blockTree;
            _specProvider = specProvider;
            _chainSpec = chainSpec;
            _logger = logManager.GetClassLogger<PoSSwitcher>();

            Initialize();
        }

        private void Initialize()
        {
            LoadTerminalBlock();
            LoadFinalizedBlockHash();
            _specProvider.UpdateMergeTransitionInfo(_firstPoSBlockNumber, _mergeConfig.TerminalTotalDifficultyParsed);
            LoadFinalTotalDifficulty();

            Volatile.Write(ref _hasTerminalBlockMetadata, _terminalBlockNumber is not null);
            Volatile.Write(ref _hasLocalChainCrossedTerminalTotalDifficulty, HasDurableTerminalTotalDifficultyEvidence());

            if (!_terminalBlockExplicitSpecified && Volatile.Read(ref _finalizedBlockHash) == Keccak.Zero)
            {
                ReconcileTerminalBlockFromHead();
                _blockTree.NewHeadBlock += CheckIfTerminalBlockReached;
            }

            if (_logger.IsInfo)
                _logger.Info($"Client started with TTD: {TerminalTotalDifficulty}, TTD reached: {HasEverReachedTerminalBlock()}, Terminal Block Number {_terminalBlockNumber}, FinalTotalDifficulty: {FinalTotalDifficulty}");
        }

        private void LoadFinalTotalDifficulty() =>
            _finalTotalDifficulty = GetFinalTotalDifficulty(_mergeConfig, _syncConfig, _chainSpec, TerminalTotalDifficulty);

        /// <summary>Returns <see cref="FinalTotalDifficulty"/> as the configuration, the sync pivot or the genesis gives it.</summary>
        /// <remarks>It reads no block, so the total difficulty strategy, which the block tree depends on, can use it.</remarks>
        public static UInt256? GetFinalTotalDifficulty(IMergeConfig mergeConfig, ISyncConfig syncConfig, ChainSpec chainSpec, UInt256? terminalTotalDifficulty)
        {
            UInt256? finalTotalDifficulty = mergeConfig.FinalTotalDifficultyParsed;

            if (terminalTotalDifficulty is null)
                return finalTotalDifficulty;

            // pivot post TTD, so we know FinalTotalDifficulty
            if (HasPostTerminalTotalDifficultyPivot(syncConfig, terminalTotalDifficulty.Value))
            {
                finalTotalDifficulty = syncConfig.PivotTotalDifficultyParsed;
            }
            else if (HasPostTerminalTotalDifficultyGenesis(chainSpec, terminalTotalDifficulty.Value))
            {
                finalTotalDifficulty = chainSpec.Genesis!.Difficulty;
            }

            return finalTotalDifficulty;
        }

        /// <summary>
        /// Checks whether this node's own chain has crossed the terminal total difficulty.
        /// </summary>
        /// <remarks>
        /// Config-declared <see cref="IMergeConfig.FinalTotalDifficulty"/> (shipped in archive configs for
        /// post-merge TD bookkeeping and gossip policy) means the network merged, not that this node's chain
        /// crossed TTD — a fresh archive DB must still full-sync the pre-merge range without a CL. Only local
        /// durable evidence counts here: a post-TTD sync pivot, a merged-at-genesis chain, or a processed
        /// local head at or above TTD.
        /// </remarks>
        private bool HasDurableTerminalTotalDifficultyEvidence()
        {
            UInt256? terminalTotalDifficulty = TerminalTotalDifficulty;
            if (terminalTotalDifficulty is null)
                return false;

            if (HasPostTerminalTotalDifficultyPivot(_syncConfig, terminalTotalDifficulty.Value) || HasPostTerminalTotalDifficultyGenesis(_chainSpec, terminalTotalDifficulty.Value))
                return true;

            // Head is processed and durable, so it remains valid evidence after restart.
            return _blockTree.Head?.Header is { } head && _blockTree.GetTotalDifficulty(head) >= terminalTotalDifficulty;
        }

        private static bool HasPostTerminalTotalDifficultyPivot(ISyncConfig syncConfig, UInt256 terminalTotalDifficulty) =>
            syncConfig.PivotTotalDifficultyParsed != 0 && syncConfig.PivotTotalDifficultyParsed >= terminalTotalDifficulty;

        private static bool HasPostTerminalTotalDifficultyGenesis(ChainSpec chainSpec, UInt256 terminalTotalDifficulty) =>
            chainSpec?.Genesis is not null && chainSpec.Genesis.Difficulty >= terminalTotalDifficulty;

        /// <summary>
        /// Records the current head as the terminal block when it qualifies and no terminal metadata is persisted.
        /// </summary>
        /// <remarks>
        /// <see cref="IBlockTree.NewHeadBlock"/> is raised only after the head hash has been written, so a crash in
        /// that window leaves a committed terminal head without terminal metadata. That head is never announced
        /// again and its successors are not terminal, so the merge block number would otherwise stay unknown for
        /// the lifetime of the database.
        /// <para>
        /// One <c>UpdateMainChain</c> commits a whole processing branch and defers its events, so the durable head
        /// can already be past the terminal block. This walks back to it, stopping at the first header below the
        /// terminal total difficulty; the depth bound keeps a misconfigured TTD from scanning the chain.
        /// </para>
        /// </remarks>
        private void ReconcileTerminalBlockFromHead()
        {
            if (_terminalBlockNumber is not null)
                return;

            UInt256? terminalTotalDifficulty = TerminalTotalDifficulty;
            if (terminalTotalDifficulty is null)
                return;

            BlockHeader? header = _blockTree.Head?.Header;
            for (int depth = 0; depth < MaxTerminalReconcileDepth; depth++)
            {
                if (header is null || _blockTree.GetTotalDifficulty(header) is not { } totalDifficulty || totalDifficulty < terminalTotalDifficulty)
                    return;

                if (TryUpdateTerminalBlock(header))
                    return;

                header = _blockTree.FindParentHeader(header, BlockTreeLookupOptions.None);
            }
        }

        private void CheckIfTerminalBlockReached(object? sender, BlockEventArgs e) => TryUpdateTerminalBlock(e.Block.Header);

        private void LoadFinalizedBlockHash() => Volatile.Write(ref _finalizedBlockHash, LoadHashFromDb(MetadataDbKeys.FinalizedBlockHash) ?? Keccak.Zero);

        public bool TryUpdateTerminalBlock(BlockHeader header)
        {
            bool shouldNotifyTerminalBlockReached;
            lock (_transitionLock)
            {
                // Config-known FinalTotalDifficulty must not block recording the locally observed terminal block,
                // so this checks the finalized hash (EIP-3675 step 3) rather than TransitionFinished.
                // Genesis under a zero effective TTD is never a terminal PoW block, whatever supplied the zero:
                // classification stays chain-spec-only (see IsPostMergeGenesis) but persisting merge-transition
                // metadata for it is wrong on a MergeConfig or command-line override too.
                if (_terminalBlockExplicitSpecified || _finalizedBlockHash != Keccak.Zero
                    || header.IsGenesis && TerminalTotalDifficulty?.IsZero == true
                    || !header.IsTerminalBlock(_blockTree.GetTotalDifficulty(header), _specProvider))
                {
                    return false;
                }

                Span<byte> buffer = stackalloc byte[Rlp.LengthOfKeccakRlp];
                using (IWriteBatch batch = _metadataDb.StartWriteBatch())
                {
                    batch.PutSpan(MetadataDbKeys.TerminalPoWNumber, Rlp.Encode(header.Number, buffer));
                    batch.PutSpan(MetadataDbKeys.TerminalPoWHash, Rlp.Encode(header.Hash, buffer));
                }

                _terminalBlockNumber = header.Number;
                _firstPoSBlockNumber = header.Number + 1;
                _specProvider.UpdateMergeTransitionInfo(_firstPoSBlockNumber.Value);

                Volatile.Write(ref _hasLocalChainCrossedTerminalTotalDifficulty, true);
                shouldNotifyTerminalBlockReached = !Volatile.Read(ref _hasTerminalBlockMetadata);
                Volatile.Write(ref _hasTerminalBlockMetadata, true);
            }

            if (shouldNotifyTerminalBlockReached)
            {
                TerminalBlockReached?.Invoke(this, EventArgs.Empty);
                if (_logger.IsInfo) _logger.Info($"Reached terminal block {header}");
            }
            else if (_logger.IsInfo)
            {
                _logger.Info($"Updated terminal block {header}");
            }

            return true;
        }

        public void ForkchoiceUpdated(BlockHeader newHeadHash, Hash256 finalizedHash)
        {
            bool unsubscribeFromNewHeadBlock = false;
            if (finalizedHash != Keccak.Zero)
            {
                lock (_transitionLock)
                {
                    if (_finalizedBlockHash == Keccak.Zero)
                    {
                        unsubscribeFromNewHeadBlock = true;
                    }

                    Volatile.Write(ref _finalizedBlockHash, finalizedHash);
                }
            }

            if (unsubscribeFromNewHeadBlock)
                _blockTree.NewHeadBlock -= CheckIfTerminalBlockReached;
        }

        public bool TransitionFinished
        {
            get
            {
                if (FinalTotalDifficulty is not null)
                    return true;

                return Volatile.Read(ref _finalizedBlockHash) != Keccak.Zero;
            }
        }

        public (bool IsTerminal, bool IsPostMerge) GetBlockConsensusInfo(BlockHeader header)
        {
            if (_logger.IsTrace)
                _logger.Trace(
                    $"GetBlockConsensusInfo {header.ToString(BlockHeader.Format.FullHashAndNumber)} header.IsPostMerge: {header.IsPostMerge} header.Difficulty {header.Difficulty} TTD: {_specProvider.TerminalTotalDifficulty} MergeBlockNumber {_specProvider.MergeBlockNumber}, TransitionFinished: {TransitionFinished}");

            bool isTerminal = false, isPostMerge;
            UInt256? totalDifficulty = null;
            if (_specProvider.TerminalTotalDifficulty is null)
            {
                isTerminal = false;
                isPostMerge = false;
            }
            else if (IsPostMergeGenesis(header))
            {
                // EIP-3675 chains with chain-spec TTD == 0 are post-merge from genesis.
                isTerminal = false;
                isPostMerge = true;
            }
            else if ((totalDifficulty = _blockTree.GetTotalDifficulty(header)) is not null && totalDifficulty < _specProvider.TerminalTotalDifficulty)
            {
                // In a hive test, a block is requested from EL with total difficulty < TTD. so IsPostMerge does not work.
                isTerminal = false;
                isPostMerge = false;
            }
            else if (header.IsPostMerge) // block from Engine API, there is no need to check more cases
            {
                isTerminal = false;
                isPostMerge = true;
            }
            else if (totalDifficulty is null || (totalDifficulty == 0 && !header.IsGenesis)) // we don't know header TD, so we consider header.Difficulty
            {
                isPostMerge = header.Difficulty == 0;
                isTerminal = false; // we can't say if block isTerminal if we don't have TD
            }
            else
            {
                bool theMergeEnabled = (ForkActivation)header.Number >= _specProvider.MergeBlockNumber;
                bool isTerminalBlock = header.IsTerminalBlock(totalDifficulty, _specProvider);
                bool terminalSelectionOpen = !_terminalBlockExplicitSpecified &&
                                              Volatile.Read(ref _finalizedBlockHash) == Keccak.Zero;

                if (terminalSelectionOpen && isTerminalBlock)
                {
                    // Until FIRST_FINALIZED_BLOCK, EIP-3675 permits a later qualifying terminal PoW block.
                    isTerminal = true;
                    isPostMerge = false;
                }
                else if ((TransitionFinished || _terminalBlockExplicitSpecified) && theMergeEnabled)
                {
                    isPostMerge = true;
                }
                else
                {
                    isTerminal = isTerminalBlock;
                    isPostMerge = !isTerminal;
                }
            }

            header.IsPostMerge = isPostMerge;
            if (_logger.IsTrace)
                _logger.Trace(
                    $"GetBlockConsensusInfo Result: IsTerminal: {isTerminal}, IsPostMerge: {isPostMerge}, {header.ToString(BlockHeader.Format.FullHashAndNumber)} header.IsPostMerge: {header.IsPostMerge} TotalDifficulty {totalDifficulty} header.Difficulty {header.Difficulty} TTD: {_specProvider.TerminalTotalDifficulty} MergeBlockNumber {_specProvider.MergeBlockNumber}, TransitionFinished: {TransitionFinished}");
            return (isTerminal, isPostMerge);
        }

        public bool IsPostMerge(BlockHeader header) =>
            GetBlockConsensusInfo(header).IsPostMerge;

        // Use chain-spec TTD, not effective spec-provider TTD, so MergeConfig test overrides
        // do not change genesis classification.
        private bool IsPostMergeGenesis(BlockHeader header) =>
            header.IsGenesis && _chainSpec?.Parameters?.TerminalTotalDifficulty?.IsZero == true;

        /// <summary>
        /// Returns whether this switcher has observed local TTD evidence or concrete terminal PoW metadata.
        /// </summary>
        public bool HasEverReachedTerminalBlock()
        {
            if (Volatile.Read(ref _hasTerminalBlockMetadata) || Volatile.Read(ref _hasLocalChainCrossedTerminalTotalDifficulty))
            {
                return true;
            }

            if (HasDurableTerminalTotalDifficultyEvidence())
            {
                Volatile.Write(ref _hasLocalChainCrossedTerminalTotalDifficulty, true);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Raised once, outside the transition lock, when this process first records concrete terminal PoW metadata.
        /// </summary>
        public event EventHandler? TerminalBlockReached;

        public UInt256? TerminalTotalDifficulty => _specProvider.TerminalTotalDifficulty;

        public UInt256? FinalTotalDifficulty => _finalTotalDifficulty;

        public Hash256 ConfiguredTerminalBlockHash => _mergeConfig.TerminalBlockHashParsed;

        public ulong? ConfiguredTerminalBlockNumber => _mergeConfig.TerminalBlockNumber;

        private void LoadTerminalBlock()
        {
            ulong? mergeBlockNumber = _specProvider.MergeBlockNumber?.BlockNumber;
            _terminalBlockNumber = _mergeConfig.TerminalBlockNumber ??
                                   (mergeBlockNumber is > 0 ? mergeBlockNumber - 1 : null);

            _terminalBlockExplicitSpecified = _terminalBlockNumber is not null;
            _terminalBlockNumber ??= LoadTerminalBlockNumberFromDb();

            if (_terminalBlockNumber is not null)
                _firstPoSBlockNumber = _terminalBlockNumber + 1;
        }

        private ulong? LoadTerminalBlockNumberFromDb()
        {
            try
            {
                if (_metadataDb.KeyExists(MetadataDbKeys.TerminalPoWNumber))
                {
                    byte[]? hashFromDb = _metadataDb.Get(MetadataDbKeys.TerminalPoWNumber);
                    RlpReader ctx = new(hashFromDb);
                    return ctx.DecodeULong<OffFlag>();
                }
            }
            catch (RlpReaderException)
            {
                if (_logger.IsWarn) _logger.Warn($"Cannot decode terminal block number");
            }

            return null;
        }

        private Hash256? LoadHashFromDb(int key)
        {
            try
            {
                if (_metadataDb.KeyExists(key))
                {
                    byte[]? hashFromDb = _metadataDb.Get(key);
                    RlpReader ctx = new(hashFromDb);
                    return ctx.DecodeKeccak();
                }
            }
            catch (RlpReaderException)
            {
                if (_logger.IsWarn) _logger.Warn($"Cannot decode hash with metadata key: {key}");
            }

            return null;
        }
    }
}
