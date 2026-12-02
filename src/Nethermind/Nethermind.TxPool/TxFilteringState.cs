// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.TxPool;

public ref struct TxFilteringState(Transaction tx, IAccountStateProvider accounts, IReleaseSpec headSpec)
{
    private AccountStruct _senderAccount;
    private bool? _senderHasDelegatedCode;

    /// <summary>The blob sidecar the transaction travels with, or <c>null</c> when it has none.</summary>
    /// <remarks>Replaced inside the pool when its proofs are translated or its blobs are recovered from cells.</remarks>
    public ShardBlobNetworkWrapper? NetworkWrapper { get; internal set; }

    /// <summary>Set once every proof frame claim the pool evaluates directly, those with a verifier precompile, has
    /// held against the head spec.</summary>
    /// <remarks>Lets a downstream filter assert pre-validation from what actually ran rather than from
    /// its position in the chain, so a reorder degrades to re-verifying instead of trusting a stranger.
    /// Written only inside the pool: <see cref="Filters.IIncomingTxFilter"/> is public, and an
    /// implementation outside it cannot have done the verification this claims.</remarks>
    public bool FrameProofsVerified { get; internal set; }

    /// <summary>Set when a gossiped frame transaction was deferred only because its proof verification or
    /// simulation yielded to this node's own concurrent work, so the pool may fetch it again rather than treat
    /// it as received.</summary>
    internal bool FrameValidationYielded { get; set; }

    /// <summary>Set when the transaction is re-added from a reorganised-out block rather than received from a peer.</summary>
    /// <remarks>Such a transaction has no peer to refetch it from, so its frame validation never yields to this
    /// node's block work: a deferral would drop it until someone announces it again.</remarks>
    internal bool ReAddedFromReorg { get; init; }

    /// <summary>Set once the pool has spent frame validation work on this transaction: verified its proofs or
    /// executed its validation prefix. A peer's validation budget stays charged for a rejection after this point.</summary>
    internal bool FrameValidationRan { get; set; }

    /// <summary>Set when the transaction was rejected only for its blob sidecar, which its hash does not commit to.</summary>
    internal bool SidecarRejected { get; set; }

    /// <summary>The key the pool remembers this transaction by until the next block, whatever its verdict: its hash, or
    /// for an EIP-8141 transaction carrying segregated proofs, which its hash does not commit to, the hash of its
    /// encoding with every proof inline.</summary>
    internal ValueHash256 SeenKey { get; set; }

    /// <summary>Whether a filter has taken this transaction's EIP-8141 paymaster slot and still owes its release.</summary>
    /// <remarks>The slot is counted before the filters that follow can reject, so the pool unwinds it once the
    /// outcome is known rather than leaving the sponsor permanently short.</remarks>
    public bool PaymasterReserved;

    /// <summary>Whether a filter has recorded this transaction's code dependencies (EIP-8298, EIP-8151) and still owes their release.</summary>
    internal bool CodeDependenciesReserved;

    /// <summary>Whether a filter has reserved this transaction's EIP-8141 payer exposure and still owes its release.</summary>
    /// <remarks>The reservation is taken before the filters that follow can reject, so the pool unwinds it once the
    /// outcome is known rather than leaving the payer's balance permanently committed.</remarks>
    internal bool PayerExposureReserved;

    /// <summary>The sender admission gate a filter entered for this submission, which the pool exits once it settles.</summary>
    internal System.Threading.Lock? SenderAdmissionGate;

    /// <summary>Set when this submission takes its sender's free MATCHA baseline, which the pool records once it is inserted.</summary>
    internal bool TakesSenderBaseline;

    /// <summary>Set when this submission takes its paymaster's free MATCHA baseline, which the pool records once it is inserted.</summary>
    internal bool TakesPaymasterBaseline;

    /// <summary>Set when this submission is beyond its paymaster's free MATCHA baseline, so the width filter charges the paymaster for it.</summary>
    internal bool BeyondPaymasterBaseline;

    /// <summary>Set when the paymaster filter reserved paymaster width for this submission; the pool releases the reservation when the submission ends.</summary>
    internal bool PaymasterWidthReserved;

    /// <summary>Paymaster width taken ahead of the prefix simulation and not yet settled.</summary>
    /// <remarks>The width filter settles it once the sender has paid; on any earlier exit the pool refunds it.</remarks>
    internal UInt256 PaymasterWidthHeld;

    /// <summary>
    /// The chain head specification the whole submission is judged against.
    /// </summary>
    /// <remarks>
    /// Captured once so that every filter, and the pool itself, agree on the rules a transaction was accepted
    /// under even if the head moves while the transaction travels through the pipeline.
    /// </remarks>
    public IReleaseSpec HeadSpec { get; } = headSpec;

    /// <remarks>
    /// A failed lookup leaves the out-value undefined and the readers diverge on it, so a missing
    /// account is normalised to <see cref="AccountStruct.TotallyEmpty"/>. A zeroed code hash would
    /// otherwise read back as code-bearing, and inconsistently so once the pool's account cache
    /// answers the same address from its own empty entry.
    /// </remarks>
    public AccountStruct SenderAccount
    {
        get
        {
            if (_senderAccount.IsNull && !accounts.TryGetAccount(tx.SenderAddress!, out _senderAccount))
            {
                _senderAccount = AccountStruct.TotallyEmpty;
            }

            return _senderAccount;
        }
    }

    internal bool SenderHasDelegatedCode(IReadOnlyStateProvider worldState) =>
        _senderHasDelegatedCode ??= SenderAccount.HasCode && worldState.IsDelegatedCode(SenderAccount.CodeHash);
}
