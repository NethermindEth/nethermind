// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.Arkiv.Execution;

/// <summary>Nethermind's block processor with Arkiv's state transition: the block runs natively first, and receipts, logs and blooms are built from that outcome.</summary>
/// <remarks>
/// The account trie only mirrors the balance and nonce of each account the block wrote, for <c>eth_getBalance</c> and
/// <c>eth_getProof</c> at past blocks. Its root is local: the header gets GolemDB's root back, and the pair is recorded once
/// the block's import is accepted (<see cref="State.ArkivRoots"/>).
/// </remarks>
public class ArkivBlockProcessor(
    ArkivChain chain,
    ArkivBlockContext context,
    ISpecProvider specProvider,
    IBlockValidator blockValidator,
    IRewardCalculator rewardCalculator,
    IBlockProcessor.IBlockTransactionsExecutor blockTransactionsExecutor,
    IWorldState stateProvider,
    IReceiptStorage receiptStorage,
    IBeaconBlockRootHandler beaconBlockRootHandler,
    IBlockhashStore blockHashStore,
    ILogManager logManager,
    IWithdrawalProcessor withdrawalProcessor,
    IExecutionRequestsProcessor executionRequestsProcessor,
    IBlockAccessListManager balManager)
    : BlockProcessor(
        specProvider,
        blockValidator,
        rewardCalculator,
        blockTransactionsExecutor,
        stateProvider,
        receiptStorage,
        beaconBlockRootHandler,
        blockHashStore,
        logManager,
        withdrawalProcessor,
        executionRequestsProcessor,
        balManager)
{
    private readonly ArkivTransactionValidator _admission = new(specProvider.ChainId);
    private readonly EthereumEcdsa _ecdsa = new(specProvider.ChainId);
    private readonly ILogger _logger = logManager.GetClassLogger<ArkivBlockProcessor>();

    public override (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options, IBlockTracer blockTracer, IReleaseSpec spec, CancellationToken token)
    {
        if (suggestedBlock is BlockToProduce toProduce && _blockTransactionsExecutor is IBlockProductionTransactionsExecutor)
        {
            return Produce(toProduce, options, blockTracer, spec, token);
        }

        // A read-only run must not move the store, which cannot be moved back, and maps no root (FinalizeBlock).
        bool commit = !options.ContainsFlag(ProcessingOptions.ReadOnlyChain);
        // Executed now, adopted only once the block has passed the checks of base.ProcessOne as well.
        using ArkivImport import = chain.BeginImport(suggestedBlock, commit);
        context.Begin(import);
        try
        {
            (Block Block, TxReceipt[] Receipts) processed = base.ProcessOne(suggestedBlock, options, blockTracer, spec, token);
            import.Accept();
            return processed;
        }
        finally
        {
            context.End();
        }
    }

    /// <summary>Builds a block as arkiv-reth does: the protocol purge, then the candidates in order, each taken or refused by Arkiv's executor.</summary>
    /// <remarks>Nothing is committed and no root is mapped: the block commits when it comes back for import.</remarks>
    private (Block Block, TxReceipt[] Receipts) Produce(BlockToProduce block, ProcessingOptions options, IBlockTracer blockTracer, IReleaseSpec spec, CancellationToken token)
    {
        ArkivChain.RefuseWithdrawals(block);
        ulong number = block.Number;
        // The parent may still be held (IArkivConfig.HoldHeadBlock): a block is built over committed state.
        chain.PrepareBuild(block.Header);
        Transaction purge = ArkivPurge.Create(_specProvider.ChainId, number, chain.PurgeKeys(number));
        block.Transactions = Candidates(purge, block.Transactions, block.Header, spec);
        HashSet<Transaction> transactionsExemptFromByteLimit = block.TransactionsExemptFromByteLimit is { } existing
            ? [.. existing, purge]
            : [purge];
        block.TransactionsExemptFromByteLimit = transactionsExemptFromByteLimit;
        ArkivBuild build = new(chain.OpenBuildSession(block.Header));
        context.BeginBuild(build);
        try
        {
            return base.ProcessOne(block, options, blockTracer, spec, token);
        }
        finally
        {
            context.End();
        }
    }

    /// <summary>The block's own <paramref name="purge"/>, then each candidate the block's import would admit.</summary>
    private IEnumerable<MempoolTransaction> Candidates(Transaction purge, IEnumerable<MempoolTransaction> candidates, BlockHeader header, IReleaseSpec spec)
    {
        yield return purge;
        foreach (MempoolTransaction candidate in candidates)
        {
            Transaction tx = candidate.Transaction;
            // A copy of the block's own purge would run a second time: the executor skips a protocol purge's sender checks.
            if (ArkivPurge.IsProtocolPurge(tx, _ecdsa, header.Number)) continue;
            ValidationResult admission = _admission.IsWellFormedForBlock(tx, spec, header.GasLimit, header.Number);
            if (!admission.AsBool())
            {
                if (_logger.IsDebug) _logger.Debug($"Skipping transaction {tx.ToShortString()}: the block's import would refuse it: {admission.Error}");
                continue;
            }
            yield return candidate;
        }
    }

    protected override TxReceipt[] FinalizeBlock(Block block, IBlockTracer blockTracer, ProcessingOptions options, IReleaseSpec spec, TxReceipt[] receipts)
    {
        // Built: the session seals now, after the last transaction. It reports no accounts to mirror.
        ArkivBlockResult result = context.Build is { } build ? build.Finish() : context.Current!;
        foreach (ArkivAccount account in result.Accounts) Mirror(account, spec);

        receipts = base.FinalizeBlock(block, blockTracer, options, spec, receipts);

        BlockHeader header = block.Header;
        if (header.StateRoot is { } trieRoot)
        {
            header.StateRoot = result.StateRoot;
            header.Hash = header.CalculateHash();
            // A read-only run's root is not the block's: without a cached result it reported no account, and its root would
            // replace an accepted block's.
            if (!options.ContainsFlag(ProcessingOptions.ReadOnlyChain)) context.Import?.MapRoot(header.Hash, trieRoot);
        }
        return receipts;
    }

    /// <summary>Sets the account trie's copy of <paramref name="account"/> to GolemDB's values.</summary>
    private void Mirror(in ArkivAccount account, IReleaseSpec spec)
    {
        if (!_stateProvider.AccountExists(account.Address))
        {
            _stateProvider.CreateAccount(account.Address, account.Balance, account.Nonce);
            return;
        }

        UInt256 balance = _stateProvider.GetBalance(account.Address);
        if (account.Balance > balance) _stateProvider.AddToBalance(account.Address, account.Balance - balance, spec, out _);
        else if (account.Balance < balance) _stateProvider.SubtractFromBalance(account.Address, balance - account.Balance, spec, out _);
        if (_stateProvider.GetNonce(account.Address) != account.Nonce) _stateProvider.SetNonce(account.Address, account.Nonce);
    }
}
