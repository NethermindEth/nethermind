// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Core.Messages;

namespace Nethermind.TxPool
{
    /// <summary>
    /// Describes potential outcomes of adding transaction to the TX pool.
    /// </summary>
    /// <remarks>
    /// Equality is by an id that the declarations below hand out in order, never by a literal, so results added
    /// independently on parallel branches cannot end up sharing one. Ids start at zero, so <see cref="Accepted"/>,
    /// declared first, keeps id 0 and a default-valued result still reads as accepted.
    /// </remarks>
    public readonly struct AcceptTxResult : IEquatable<AcceptTxResult>
    {
        // Deliberately uninitialized: an initializer would make the ids depend on where this field sits in the file.
        private static int _nextId;

        /// <summary>
        /// The transaction has been accepted. This is the only 'success' outcome.
        /// </summary>
        // Code intentionally kept as nameof(): the success path returns the tx hash, not this Code string.
        public static readonly AcceptTxResult Accepted = new(nameof(Accepted));

        /// <summary>
        /// A transaction with the same hash has already been added to the pool in the past.
        /// </summary>
        public static readonly AcceptTxResult AlreadyKnown = new(TxPoolErrorMessages.AlreadyKnown);

        /// <summary>
        /// Covers scenarios where sender recovery fails.
        /// </summary>
        public static readonly AcceptTxResult FailedToResolveSender = new(TxPoolErrorMessages.FailedToRecoverSender);

        /// <summary>
        /// Fee paid by this transaction is not enough to be accepted in the mempool.
        /// </summary>
        public static readonly AcceptTxResult FeeTooLow = new(TxPoolErrorMessages.TransactionUnderpriced);

        /// <summary>
        /// Fee paid by this transaction is not enough to be accepted in the mempool.
        /// </summary>
        public static readonly AcceptTxResult FeeTooLowToCompete = new(TxPoolErrorMessages.TransactionUnderpriced);

        /// <summary>
        /// Transaction gas limit exceeds the block gas limit.
        /// </summary>
        public static readonly AcceptTxResult GasLimitExceeded = new(TxPoolErrorMessages.GasLimitReached);

        /// <summary>
        /// Sender account has not enough balance to execute this transaction.
        /// </summary>
        public static readonly AcceptTxResult InsufficientFunds = new(TxErrorMessages.InsufficientFundsForGas);

        /// <summary>
        /// Calculation of gas price * gas limit + value overflowed int256.
        /// </summary>
        public static readonly AcceptTxResult Int256Overflow = new(TxPoolErrorMessages.TransactionOverflow);

        /// <summary>
        /// Transaction format is invalid.
        /// </summary>
        public static readonly AcceptTxResult Invalid = new(TxPoolErrorMessages.TransactionInvalid);

        /// <summary>
        /// The nonce is not the next nonce after the last nonce of this sender present in TxPool.
        /// </summary>
        public static readonly AcceptTxResult NonceGap = new(TxPoolErrorMessages.NonceTooHigh);

        /// <summary>
        /// The EOA (externally owned account) that signed this transaction (sender) has already signed and executed a transaction with the same nonce.
        /// </summary>
        public static readonly AcceptTxResult OldNonce = new(TxPoolErrorMessages.NonceTooLow);

        /// <summary>
        /// Transaction is not allowed to replace the one already in the pool. Fee bump is too low or some requirements are not fulfilled
        /// </summary>
        public static readonly AcceptTxResult ReplacementNotAllowed = new(TxPoolErrorMessages.ReplacementTransactionUnderpriced);

        /// <summary>
        /// Transaction sender has code hash that is not null.
        /// </summary>
        public static readonly AcceptTxResult SenderIsContract = new(TxPoolErrorMessages.SenderNotEoa);

        /// <summary>
        /// The nonce is too far in the future.
        /// </summary>
        public static readonly AcceptTxResult NonceTooFarInFuture = new(TxPoolErrorMessages.NonceTooFarInFuture);

        /// <summary>
        /// Ignores blob transactions if sender already have pending transactions of other types; ignore other types if has already pending blobs
        /// </summary>
        public static readonly AcceptTxResult PendingTxsOfConflictingType = new(TxPoolErrorMessages.PendingTransactionTypeConflict);

        /// <summary>
        /// Ignores transactions if tx type is not supported
        /// </summary>
        public static readonly AcceptTxResult NotSupportedTxType = new(TxPoolErrorMessages.UnsupportedTransactionType);

        /// <summary>
        /// Transaction size exceeds configured max size.
        /// </summary>
        public static readonly AcceptTxResult MaxTxSizeExceeded = new(TxPoolErrorMessages.TransactionTooLarge);

        /// <summary>
        /// Only one tx with current state matching nonce is allowed per delegated account or pending delegation.
        /// </summary>
        public static readonly AcceptTxResult NotCurrentNonceForDelegation = new(TxPoolErrorMessages.DelegationNonceGap);

        /// <summary>
        /// There is a pending transaction from a delegation in the tx pool already.
        /// </summary>
        public static readonly AcceptTxResult DelegatorHasPendingTx = new(TxPoolErrorMessages.DelegationAuthorityHasPendingTx);

        /// <summary>
        /// Blob or cell proofs failed cryptographic validation after cheaper admission checks passed.
        /// </summary>
        public static readonly AcceptTxResult InvalidBlobProofs = new(TxErrorMessages.InvalidBlobProofs);

        /// <summary>
        /// The blob transaction sidecar does not contain full blobs or any sparse cells.
        /// </summary>
        public static readonly AcceptTxResult IncompleteBlobData = new(TxErrorMessages.IncompleteBlobData);

        /// <summary>
        /// No held EIP-8288 proof covers the transaction's aggregated claims; it may be admitted once one does.
        /// </summary>
        public static readonly AcceptTxResult AggregateNotCovered = new(TxPoolErrorMessages.AggregateNotCovered);

        /// <summary>
        /// An EIP-8141 proof frame's claim does not hold: the proof data is invalid.
        /// </summary>
        public static readonly AcceptTxResult FrameTxProofClaimDoesNotHold = new(TxPoolErrorMessages.TransactionInvalid, Core.FrameTxValidation.ProofClaimDoesNotHold);

        /// <summary>
        /// The node is syncing and cannot accept transactions at this time.
        /// </summary>
        public static readonly AcceptTxResult Syncing = LocalRefusal(TxPoolErrorMessages.NodeIsSyncing);

        /// <summary>
        /// The signer could not produce a signature for the transaction (locked account, missing key, remote signer rejection).
        /// </summary>
        // Code intentionally kept as nameof(): EthRpcModule.SendTx intercepts this result and surfaces only the
        // Message field with ErrorCodes.AccountLocked (-32020), so the Code string never reaches RPC callers.
        public static readonly AcceptTxResult SignFailed = new(nameof(SignFailed), "authentication needed: password or unlock");

        /// <summary>
        /// An EIP-8141 frame transaction whose expiry-verifier deadline is already behind the current head; it can
        /// never be included, so it must not enter the pool or be broadcast.
        /// </summary>
        public static readonly AcceptTxResult FrameTxExpired = new(TxPoolErrorMessages.FrameTxExpired);

        /// <summary>
        /// An EIP-8141 frame transaction whose validation prefix, its proof frames included, would cost a node more
        /// than the node verification budget to check. It stays consensus-valid; only public mempool propagation is refused.
        /// </summary>
        public static readonly AcceptTxResult FrameTxVerifyGasTooHigh = LocalRefusal(TxPoolErrorMessages.FrameTxVerifyGasTooHigh);

        /// <summary>An EIP-8141 frame transaction whose validation prefix budgets more state gas than <c>MAX_VERIFY_STATE_GAS</c>. A propagation bound separate from <see cref="FrameTxVerifyGasTooHigh"/>, not a validity rule.</summary>
        public static readonly AcceptTxResult FrameTxVerifyStateGasTooHigh = LocalRefusal(TxPoolErrorMessages.FrameTxVerifyStateGasTooHigh);

        /// <summary>An EIP-8250 transaction whose selected nonce keys are not all at its <c>nonce_seq</c>: an exact match, so neither old nor future.</summary>
        public static readonly AcceptTxResult KeyedNonceUnmet = new(TxPoolErrorMessages.KeyedNonceUnmet);

        /// <summary>An EIP-8141 frame transaction whose resolved payer's summed pending maximum cost would exceed the payer's balance.</summary>
        public static readonly AcceptTxResult FrameTxPayerExposureExceeded = LocalRefusal(TxPoolErrorMessages.FrameTxPayerExposureExceeded);

        /// <summary>An EIP-8141 frame transaction whose validation prefix can never approve a payer: unincludable rather than malformed, so the relaying peer is not disconnected.</summary>
        public static readonly AcceptTxResult FrameTxNoPayer = new(TxPoolErrorMessages.FrameTxNoPayer);

        /// <summary>An EIP-8141 frame transaction whose prefix is outside the public-mempool grammar. A propagation bound, not a validity rule.</summary>
        public static readonly AcceptTxResult FrameTxUnrecognizedPrefix = new(TxPoolErrorMessages.FrameTxUnrecognizedPrefix);

        /// <summary>A blob transaction (type 3) submitted without the blob sidecar that its mempool form requires.</summary>
        public static readonly AcceptTxResult BlobTxMissingSidecar = new(TxPoolErrorMessages.BlobTxMissingSidecar);

        /// <summary>An EIP-8141 blob-carrying frame transaction submitted without the blob sidecar that its mempool form requires.</summary>
        public static readonly AcceptTxResult FrameTxMissingSidecar = new(TxPoolErrorMessages.FrameTxMissingSidecar);

        /// <summary>An EIP-8141 frame transaction with a <c>VERIFY</c> frame behind its validation prefix. A propagation bound, not a validity rule.</summary>
        public static readonly AcceptTxResult FrameTxVerifyAfterPrefix = new(TxPoolErrorMessages.FrameTxVerifyAfterPrefix);

        /// <summary>An EIP-8141 frame transaction whose expiry verifier frame does not lead its frame list. A propagation bound, not a validity rule.</summary>
        public static readonly AcceptTxResult FrameTxMisplacedExpiryFrame = new(TxPoolErrorMessages.FrameTxMisplacedExpiryFrame);

        /// <summary>An EIP-8141 frame transaction with a malformed, repeated or misplaced EIP-8272 <c>recent_root_verify</c> frame. A propagation bound, not a validity rule.</summary>
        public static readonly AcceptTxResult FrameTxMisplacedRecentRootFrame = new(TxPoolErrorMessages.FrameTxMisplacedRecentRootFrame);

        /// <summary>A blob-carrying EIP-8141 frame transaction with an EIP-8272 <c>recent_root_verify</c> frame, offered to a persistent blob pool that cannot revalidate it. A propagation bound, not a validity rule.</summary>
        public static readonly AcceptTxResult FrameTxRecentRootWithPersistentBlobs = new(TxPoolErrorMessages.FrameTxRecentRootWithPersistentBlobs);

        /// <summary>An EIP-8141 frame transaction whose opaque validation prefix failed in-pool simulation.</summary>
        public static readonly AcceptTxResult FrameSimulationFailed = new(TxPoolErrorMessages.FrameSimulationFailed);

        /// <summary>An EIP-8141 frame transaction paying through an already fully-committed non-canonical paymaster.</summary>
        public static readonly AcceptTxResult NonCanonicalPaymasterLimitReached = LocalRefusal(TxPoolErrorMessages.NonCanonicalPaymasterLimitReached);

        /// <summary>An EIP-8141 frame transaction whose prefix relies on an account whose code can change (EIP-8298), or that EIP-8151 ecRecover returned, already relied on by the maximum number of pending transactions, or by the pay frames of the maximum number of paymasters.</summary>
        public static readonly AcceptTxResult FrameTxCodeDependencyLimitReached = LocalRefusal(TxPoolErrorMessages.FrameTxCodeDependencyLimitReached);

        /// <summary>
        /// The node declined to simulate an EIP-8141 validation prefix because its own admission bounds were spent,
        /// or stopped simulating it or verifying its proofs to yield to its own block work, so the transaction was
        /// never judged.
        /// </summary>
        /// <remarks>
        /// Distinct from <see cref="FrameSimulationFailed"/> so peer scoring can tell load shedding apart from
        /// a peer sending transactions this node rejects.
        /// </remarks>
        public static readonly AcceptTxResult FrameSimulationDeferred = LocalRefusal(TxPoolErrorMessages.FrameSimulationDeferred);

        /// <summary>
        /// An EIP-8141 frame transaction dropped unvalidated because the peer that sent it had spent its validation
        /// gas budget on transactions that failed validation.
        /// </summary>
        /// <remarks>
        /// Unlike <see cref="FrameSimulationDeferred"/>, the peer caused this, so it counts towards flood disconnects.
        /// </remarks>
        public static readonly AcceptTxResult FramePeerValidationBudgetSpent = LocalRefusal(TxPoolErrorMessages.FramePeerValidationBudgetSpent);

        /// <summary>
        /// An EIP-8250 keyed-nonce frame transaction beyond its sender's free pending baseline, submitted while
        /// the sender holds too little MATCHA width to admit another. A local mempool policy, not a validity rule.
        /// </summary>
        public static readonly AcceptTxResult WidthUnmet = LocalRefusal(TxPoolErrorMessages.WidthUnmet);

        /// <summary>
        /// An EIP-8250 keyed-nonce frame transaction whose nonce-key set intersects a pending transaction of
        /// the same sender. EIP-8250 admits several pending frame transactions per sender only on disjoint key
        /// sets, so this is a local mempool policy, not a validity rule.
        /// </summary>
        public static readonly AcceptTxResult KeyedNonceOverlap = new(TxPoolErrorMessages.KeyedNonceOverlap);

        /// <summary>
        /// An EIP-8141 frame transaction beyond its non-canonical paymaster's free pending baseline, submitted
        /// while the paymaster holds too little MATCHA width to sponsor another. A local mempool policy, not a validity rule.
        /// </summary>
        public static readonly AcceptTxResult PaymasterWidthUnmet = LocalRefusal(TxPoolErrorMessages.PaymasterWidthUnmet);

        /// <summary>
        /// Declares a result distinct from every other declared result.
        /// </summary>
        /// <remarks>For static declarations only: every call permanently consumes an id from a process-wide
        /// counter, so two calls with identical arguments are not equal to each other.</remarks>
        /// <param name="code">The short code reported to the submitter.</param>
        /// <param name="message">An optional detail appended to <paramref name="code"/>.</param>
        public AcceptTxResult(string code, string? message = null)
            : this(Interlocked.Increment(ref _nextId) - 1, code, message)
        {
        }

        private AcceptTxResult(int id, string code, string? message, bool isLocalRefusal = false)
        {
            Id = id;
            Code = code;
            Message = message;
            IsLocalRefusal = isLocalRefusal;
        }

        private static AcceptTxResult LocalRefusal(string code) => new(Interlocked.Increment(ref _nextId) - 1, code, null, isLocalRefusal: true);

        private int Id { get; }
        private string Code { get; }
        private string? Message { get; }

        /// <summary>Whether the node refused the transaction under a local budget or policy, which is no verdict on its validity.</summary>
        public bool IsLocalRefusal { get; }

        public static implicit operator bool(AcceptTxResult result) => result.Id == Accepted.Id;
        public static implicit operator AcceptTxResult(bool result) => result ? Accepted : Invalid;
        public AcceptTxResult WithMessage(string message) => new(Id, Code, message, IsLocalRefusal);
        public static bool operator ==(AcceptTxResult a, AcceptTxResult b) => a.Equals(b);
        public static bool operator !=(AcceptTxResult a, AcceptTxResult b) => !(a == b);
        public override bool Equals(object? obj) => obj is AcceptTxResult result && Equals(result);
        public bool Equals(AcceptTxResult result) => Id == result.Id;
        public override int GetHashCode() => Id.GetHashCode();
        public override string ToString() => Message is null ? Code : $"{Code}, {Message}";
    }
}
