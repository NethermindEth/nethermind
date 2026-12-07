// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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

/// <summary>
/// Nethermind's block processor with Arkiv's state transition. The block runs natively first — Arkiv's executor over
/// GolemDB, committed only if it reaches the header's state root — and Nethermind then builds receipts, logs and
/// blooms from that outcome, as for any block.
/// </summary>
/// <remarks>
/// The header's <c>stateRoot</c> is GolemDB's commitment, not a Merkle-Patricia root. Nethermind still keeps an account
/// trie, mirroring each account the block wrote (balance and nonce, read back from GolemDB), so <c>eth_getBalance</c>,
/// <c>eth_getTransactionCount</c> and <c>eth_getProof</c> answer at every past block. Its root is local: once the trie is
/// committed, the header gets GolemDB's root back and the pair is recorded for <see cref="State.ArkivWorldStateManager"/>
/// once the block is kept: an imported block's when its import is accepted, a built one's only for a build kept without
/// being imported (<c>testing_commitBlockV1</c>), once its caller has made it canonical.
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
    private readonly ILogger _logger = logManager.GetClassLogger<ArkivBlockProcessor>();
    private Action<Block, bool>? _settleKeptBuild;

    public override (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options, IBlockTracer blockTracer, IReleaseSpec spec, CancellationToken token)
    {
        if (suggestedBlock is BlockToProduce toProduce && _blockTransactionsExecutor is IBlockProductionTransactionsExecutor)
        {
            return Produce(toProduce, options, blockTracer, spec, token);
        }

        // ProcessingOptions.ReadOnlyChain, and only that flag, makes this a dry run: it must not move the store, which
        // cannot be moved back. Tracing does not come here: debug_* and trace_* replay blocks on the stock trace
        // processor (TransactionTraceModule).
        bool commit = !options.ContainsFlag(ProcessingOptions.ReadOnlyChain);
        // Executed now, adopted only once the block has passed the rest of its import (the checks of base.ProcessOne):
        // a block refused after its execution moves no head and leaves no root mapping.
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

    /// <summary>
    /// Builds a block as arkiv-reth's payload builder does: the protocol purge first (expired keys chosen at the parent),
    /// then the candidates in order, each taken or refused by Arkiv's executor; the header gets the root of the sealed,
    /// uncommitted branch. Nothing is committed: the block commits when it comes back for import.
    /// </summary>
    /// <remarks>
    /// A build processed without <see cref="ProcessingOptions.ReadOnlyChain"/> is kept without being imported
    /// (<c>testing_commitBlockV1</c> makes it canonical as built): its session reports the accounts the block wrote, so
    /// its account trie is the one an import would build, and its root mapping is staged until the caller settles the
    /// block (<see cref="BlockToProduce.Settle"/>). Any other build is discarded or imported later, so it maps nothing.
    /// </remarks>
    private (Block Block, TxReceipt[] Receipts) Produce(BlockToProduce block, ProcessingOptions options, IBlockTracer blockTracer, IReleaseSpec spec, CancellationToken token)
    {
        ulong number = block.Number;
        // The parent may still be held (IArkivConfig.HoldHeadBlock): a block is built over committed state.
        chain.PrepareBuild(block.Header);
        Transaction purge = ArkivPurge.Create(_specProvider.ChainId, number, chain.PurgeKeys(number));
        block.Transactions = Candidates(purge, block.Transactions, block.Header, spec);
        block.MandatoryPrefix = [purge];
        HashSet<Transaction> transactionsExemptFromByteLimit = block.TransactionsExemptFromByteLimit is { } existing
            ? [.. existing, purge]
            : [purge];
        block.TransactionsExemptFromByteLimit = transactionsExemptFromByteLimit;
        ArkivBuild build = new(chain.OpenBuildSession(block.Header));
        context.BeginBuild(build);
        try
        {
            if (!options.ContainsFlag(ProcessingOptions.ReadOnlyChain))
            {
                build.ReportAccounts();
                block.Settle = _settleKeptBuild ??= SettleKeptBuild;
            }
            return base.ProcessOne(block, options, blockTracer, spec, token);
        }
        finally
        {
            context.End();
        }
    }

    /// <summary>
    /// The block's own <paramref name="purge"/>, then each candidate the block's import would admit: Arkiv's checks for a
    /// transaction in this block at this fork, the ones <see cref="ArkivBlockValidator"/> applies.
    /// </summary>
    private IEnumerable<MempoolTransaction> Candidates(Transaction purge, IEnumerable<MempoolTransaction> candidates, BlockHeader header, IReleaseSpec spec)
    {
        yield return purge;
        ulong chainId = _specProvider.ChainId;
        foreach (MempoolTransaction candidate in candidates)
        {
            Transaction tx = candidate.Transaction;
            // Another protocol purge for this block, such as a copy of the block's own: the executor skips a protocol
            // purge's sender checks, so it would run a second time. Any other call, from that address or not, is an
            // ordinary candidate: a user's purgeExpired call is refused by the executor and skipped.
            if (ArkivPurge.IsProtocolPurge(tx, chainId, header.Number)) continue;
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
        // Built: the session seals now, after the last transaction. Only a kept build reports the accounts its block
        // wrote (see Produce); any other has none to mirror into a block that is not imported here.
        ArkivBlockResult result = context.Build is { } build ? build.Finish() : context.Current!;
        foreach (ArkivAccount account in result.Accounts) Mirror(account, spec);

        receipts = base.FinalizeBlock(block, blockTracer, options, spec, receipts);

        BlockHeader header = block.Header;
        if (header.StateRoot is { } trieRoot)
        {
            header.StateRoot = result.StateRoot;
            header.Hash = header.CalculateHash();
            if (context.Import is { } import) import.MapRoot(header.Hash, trieRoot);
            else if (context.Build is null) chain.MapRoot(header.Hash, trieRoot);
            else if (!options.ContainsFlag(ProcessingOptions.ReadOnlyChain)) chain.StageRoot(header.Hash, trieRoot);
        }
        return receipts;
    }

    /// <summary>Persists the staged root mapping of a kept build once its caller has made it canonical, or drops it.</summary>
    private void SettleKeptBuild(Block block, bool canonical)
    {
        if (canonical) chain.AcceptRoot(block.Hash!);
        else chain.DiscardRoot(block.Hash!);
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
