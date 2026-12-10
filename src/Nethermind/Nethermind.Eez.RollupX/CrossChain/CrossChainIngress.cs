// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.Eez.CrossChain;

/// <summary>A source chain cross-chain transactions come from: its id, the reads the gate makes and how a transaction is classified.</summary>
internal sealed record CrossChainSource(CrossChainDirection Direction, ulong ChainId, ISourceChainState State, ICrossChainClassifier Classifier);

/// <summary>The answer to a submission: the transaction hash, and why it was refused when it was.</summary>
internal readonly record struct CrossChainSubmission(Hash256 Hash, string? Error)
{
    public bool Held => Error is null;
}

/// <summary>
/// Admits cross-chain transactions into the <see cref="HeldPool"/> after the checks that keep out what no Sync slot can ever include:
/// envelope type, source chain id, fee and gas bounds, a target with code, the balance for the upfront cost, and a contiguous nonce.
/// </summary>
/// <remarks>
/// rX:crates/eez-node/src/ingress.rs:66-275. A classification runs a transaction anyone can send, so it runs only on an envelope
/// a block could include and a sender that can pay for it, off the request thread, with a deadline and a bound on how many run
/// at once. Each direction has its own bound, as upstream serves each source chain on its own front: L1 submissions cannot
/// hold up the L2 ones. The admission checks have the same deadline and bound.
/// </remarks>
internal sealed class CrossChainIngress(HeldPool pool, CrossChainSource inbound, CrossChainSource outbound, ILogManager logManager,
    TimeSpan? checkTimeout = null, int maxChecks = CrossChainIngress.MaxConcurrentChecks)
{
    /// <summary>The source-chain checks that run at once in one direction; a later one waits for a free place until its deadline.</summary>
    public const int MaxConcurrentChecks = 4;

    /// <summary>How long a classification or an admission check may take, waiting included.</summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(2);

    /// <summary>The per-transaction gas cap of EIP-7825, which both source chains apply.</summary>
    public const ulong TransactionGasCap = 1UL << 24;

    /// <summary>The refusal while the node cannot yet drain the pool.</summary>
    /// <remarks>rX:crates/eez-node/src/ingress.rs:302, the message clients match.</remarks>
    public const string StartingUp = "eez node is starting up; cross-chain submissions are not accepted yet";

    private const string UpfrontCostOverflow = "upfront cost overflow: value + gas_limit * max_fee_per_gas";
    private const string SignatureRecoveryFailed = "signature recovery failed";

    private readonly Gate _inbound = new(inbound, new EthereumEcdsa(inbound.ChainId), new SemaphoreSlim(maxChecks));
    private readonly Gate _outbound = new(outbound, new EthereumEcdsa(outbound.ChainId), new SemaphoreSlim(maxChecks));
    private readonly ILogger _logger = logManager.GetClassLogger<CrossChainIngress>();
    private readonly TimeSpan _checkTimeout = checkTimeout ?? CheckTimeout;
    private volatile bool _ready;

    public HeldPool Pool { get; } = pool;

    public bool IsReady => _ready;

    public void MarkReady() => _ready = true;

    /// <returns>Why a submission is refused before anything runs it, or <see langword="null"/> when it may be classified.</returns>
    public string? Precheck(Transaction transaction, CrossChainDirection direction) => !_ready ? StartingUp : CheckEnvelope(transaction, Gates(direction).Source);

    /// <returns>Why the sender cannot pay the transaction's upfront cost on its source chain, or <see langword="null"/> when it can.</returns>
    /// <remarks>One balance read, before a classification runs the transaction: a key with no funds cannot keep the classifications busy.</remarks>
    public async Task<string?> CheckFunds(Transaction transaction, CrossChainDirection direction, CancellationToken token)
    {
        Gate gate = Gates(direction);
        if (UpfrontCost(transaction) is not { } cost) return UpfrontCostOverflow;
        if (gate.Ecdsa.RecoverAddress(transaction, useSignatureChainId: true) is not { } sender) return SignatureRecoveryFailed;

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_checkTimeout);
        try
        {
            UInt256 balance = await gate.Source.State.Balance(sender, deadline.Token);
            return balance < cost ? InsufficientBalance(sender, balance, cost) : null;
        }
        catch (SourceChainException e)
        {
            return e.Message;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return TimedOut();
        }
    }

    /// <returns>
    /// Whether the transaction enters the manager on its source chain; <see langword="null"/> when that is unknown, also when
    /// the classification does not finish in time. An envelope no block can include is not run: it is not cross-chain.
    /// </returns>
    public async Task<bool?> Classify(Transaction transaction, CrossChainDirection direction, CancellationToken token)
    {
        if (transaction.IsContractCreation) return false;
        Gate gate = Gates(direction);
        try
        {
            if (CheckEnvelope(transaction, gate.Source) is not null) return false;
        }
        catch (SourceChainException)
        {
            return null;
        }

        if (gate.Ecdsa.RecoverAddress(transaction, useSignatureChainId: true) is not { } sender) return null;

        long started = Environment.TickCount64;
        if (!await gate.Checks.WaitAsync(_checkTimeout, token)) return null;
        TimeSpan left = _checkTimeout - TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
        CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        Task<bool?> run = Task.Run(() => gate.Source.Classifier.IsCrossChain(transaction, sender, deadline.Token), CancellationToken.None);
        _ = run.ContinueWith(static (_, state) =>
        {
            (SemaphoreSlim slots, CancellationTokenSource cancellation) = ((SemaphoreSlim, CancellationTokenSource))state!;
            cancellation.Dispose();
            slots.Release();
        }, (gate.Checks, deadline), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try
        {
            return await run.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (_logger.IsDebug) _logger.Debug($"The classification of {transaction.Hash} ({direction}) did not finish in {_checkTimeout}; it counts as unknown.");
            return null;
        }
    }

    /// <summary>Checks <paramref name="transaction"/> on its source chain and holds it for the next Sync slot.</summary>
    /// <param name="raw">The transaction's EIP-2718 encoding, whose hash is the transaction hash.</param>
    public async Task<CrossChainSubmission> Hold(Transaction transaction, byte[] raw, CrossChainDirection direction, CancellationToken token)
    {
        Hash256 hash = Keccak.Compute(raw);
        if (!_ready) return new(hash, StartingUp);
        Gate gate = Gates(direction);
        string? error;
        HeldTransaction? held = null;
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_checkTimeout);
        try
        {
            await gate.Checks.WaitAsync(deadline.Token);
            try
            {
                (error, held) = await Check(transaction, raw, hash, gate.Source, gate.Ecdsa, deadline.Token);
            }
            finally
            {
                gate.Checks.Release();
            }
        }
        catch (SourceChainException e)
        {
            error = e.Message;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            error = TimedOut();
        }

        if (error is null && held is not null)
        {
            if (_logger.IsInfo) _logger.Info($"Held cross-chain transaction {hash} from {held.Sender} nonce {held.Nonce} ({direction}) for the next Sync slot.");
            return new(hash, null);
        }

        if (_logger.IsDebug) _logger.Debug($"Refused cross-chain transaction {hash} ({direction}): {error}");
        return new(hash, error);
    }

    private async Task<(string? Error, HeldTransaction? Held)> Check(Transaction transaction, byte[] raw, Hash256 hash, CrossChainSource source,
        EthereumEcdsa ecdsa, CancellationToken token)
    {
        if (CheckEnvelope(transaction, source) is { } envelope) return (envelope, null);
        if (UpfrontCost(transaction) is not { } cost) return (UpfrontCostOverflow, null);
        if (ecdsa.RecoverAddress(transaction, useSignatureChainId: true) is not { } sender) return (SignatureRecoveryFailed, null);
        if (transaction.To is not { } to)
            return ("creations are not cross-chain: a contract creation has no target; submit deploys to the chain's own RPC", null);

        LatestBlock latest = await source.State.Latest(token);
        if (transaction.GasLimit > latest.GasLimit)
            return ($"gas limit {transaction.GasLimit} exceeds the source chain's block gas limit {latest.GasLimit}", null);
        UInt256 floor = MinMaxFee(latest.BaseFeePerGas);
        if (transaction.MaxFeePerGas < floor)
            return ($"max_fee_per_gas {transaction.MaxFeePerGas} is below {floor}, the source chain's base fee less one block's largest fall; raise the fee cap", null);
        if (!await source.State.HasCode(to, token))
            return ($"target {to} has no code on the source chain: a cross-chain call must target a deployed contract or proxy; " +
                "create the proxy first or use the bridge, then resubmit", null);
        UInt256 balance = await source.State.Balance(sender, token);
        if (balance < cost) return (InsufficientBalance(sender, balance, cost), null);
        ulong onChain = await source.State.PendingNonce(sender, token);
        if (source.State.HasPendingNonce(sender, transaction.Nonce))
            return ($"nonce {transaction.Nonce} for {sender} is already in the source transaction pool", null);

        HeldTransaction held = new(raw, hash, sender, transaction.Nonce, source.Direction, transaction.MaxFeePerGas, transaction.MaxPriorityFeePerGas);
        HeldAdmissionResult result = Pool.Admit(held, onChain);
        return result.Accepted ? (null, held) : (Describe(result, held), null);
    }

    /// <summary>The checks on the envelope alone, which reject what no block can ever include.</summary>
    /// <remarks>
    /// rX:crates/eez-node/src/ingress.rs:187. Blob and EIP-7702 transactions are out: an authorization bumps other accounts' nonces,
    /// which breaks the pool's contiguity. The fee cap is checked against the base fee with the source chain's state.
    /// </remarks>
    internal static string? CheckEnvelope(Transaction transaction, CrossChainSource source)
    {
        if (transaction.Type is not (TxType.Legacy or TxType.AccessList or TxType.EIP1559))
            return $"unsupported transaction type {transaction.Type}: cross-chain submissions accept legacy (EIP-155), EIP-2930 and EIP-1559 only";
        ulong? chainId = transaction.Type == TxType.Legacy ? transaction.Signature?.ChainId : transaction.ChainId;
        if (chainId is null) return "missing source-chain id; replay-unprotected legacy transactions are not accepted for cross-chain submission";
        if (chainId != source.ChainId) return $"wrong source-chain id {chainId} for a {source.Direction} submission: expected {source.ChainId}";
        if (transaction.Supports1559 && transaction.MaxPriorityFeePerGas > transaction.MaxFeePerGas)
            return $"max_priority_fee_per_gas {transaction.MaxPriorityFeePerGas} exceeds max_fee_per_gas {transaction.MaxFeePerGas}";
        if (transaction.GasLimit > TransactionGasCap)
            return $"gas limit {transaction.GasLimit} exceeds the per-transaction cap {TransactionGasCap} (EIP-7825)";
        ulong intrinsic = IntrinsicGasCalculator.Calculate(transaction, source.State.Spec).MinimalGas;
        return transaction.GasLimit < intrinsic ? $"gas limit {transaction.GasLimit} is below the transaction's intrinsic gas {intrinsic}" : null;
    }

    /// <summary>
    /// The lowest fee cap held: the base fee less the 1/8 one block can take off it. A lower cap could not run for several
    /// blocks, and held at the front of the queue it would only keep paying transactions out.
    /// </summary>
    internal static UInt256 MinMaxFee(in UInt256 baseFee) => baseFee - baseFee / 8;

    /// <returns>value + gas limit * max fee, or <see langword="null"/> on overflow.</returns>
    internal static UInt256? UpfrontCost(Transaction transaction) =>
        UInt256.MultiplyOverflow(transaction.GasLimit, transaction.MaxFeePerGas, out UInt256 gas) ||
        UInt256.AddOverflow(transaction.Value, gas, out UInt256 cost)
            ? null
            : cost;

    private static string Describe(in HeldAdmissionResult result, HeldTransaction held) => result.Kind switch
    {
        HeldAdmission.Nonce =>
            $"invalid nonce {held.Nonce} for {held.Sender}: expected next unreserved nonce {result.ExpectedNonce} (source-chain nonce {result.OnChainNonce})",
        HeldAdmission.UnderpricedReplacement =>
            $"replacement underpriced for {held.Sender} nonce {held.Nonce}: max_fee_per_gas {held.MaxFeePerGas} (need {result.RequiredMaxFee}), " +
            $"priority fee {held.PriorityFeePerGas} (need {result.RequiredPriorityFee})",
        HeldAdmission.SenderFull => $"{held.Sender} holds the most cross-chain transactions allowed in one direction; retry once some settle",
        _ => "the cross-chain pool is full; retry later",
    };

    private static string InsufficientBalance(Address sender, in UInt256 balance, in UInt256 cost) =>
        $"insufficient balance for {sender}: have {balance}, need {cost} (value + gas_limit * max_fee)";

    private string TimedOut() => $"the source-chain checks did not finish in {_checkTimeout}; retry";

    private Gate Gates(CrossChainDirection direction) => direction == CrossChainDirection.Inbound ? _inbound : _outbound;

    private sealed record Gate(CrossChainSource Source, EthereumEcdsa Ecdsa, SemaphoreSlim Checks);
}
