// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Evm.Tracing;

namespace Nethermind.TxPool;

/// <summary>Runs the validation prefix of an EIP-8141 frame transaction the native resolver could not decide, in a bounded read-only EVM at chain head.</summary>
/// <remarks>Optional: with no simulator wired, such transactions are admitted unresolved and hold no exposure reservation.</remarks>
public interface IFrameTxPrefixSimulator
{
    /// <summary>Runs <paramref name="tx"/>'s validation prefix at chain head and reports the payer it resolves.</summary>
    /// <remarks>Serialized node-wide and bounded by a per-simulation timeout, a cumulative per-head budget and
    /// <c>MAX_VERIFY_GAS</c>; the result says which of those, if any, ended it.</remarks>
    /// <param name="tx">The frame transaction to simulate. Any other type is rejected rather than executed.</param>
    /// <param name="proofsPreVerified">Assert only if this exact transaction's protocol-verifier proof frames have
    /// already been evaluated directly at chain head; the simulation then charges them without running them. The two sides read
    /// the head separately, so a head change between them can only mis-admit, never mis-reject.</param>
    /// <param name="local">Exempt from the per-head budget that rations simulation between gossiping peers,
    /// and the only caller that waits for a busy simulator rather than shedding, since it runs on the RPC
    /// thread. The per-simulation timeout bounds both, and <c>MAX_VERIFY_GAS</c> still applies. Assumes a
    /// trusted RPC: publicly exposed, it is the one admission path with no cumulative bound.</param>
    /// <param name="token">Honored at entry and polled cooperatively during execution. It does not gate access
    /// to the serialized processing env; a busy simulator sheds immediately rather than waiting for it.</param>
    /// <param name="preempt">Checked at entry and polled with <paramref name="token"/>; once it returns true the
    /// simulation does not start or stops, and the result is a node-bound rejection.</param>
    FrameTxSimulationResult Simulate(Transaction tx, bool proofsPreVerified = false, bool local = false, CancellationToken token = default, Func<bool>? preempt = null);

    /// <summary>Whether the current head's gossip simulation budget is already spent, read without the lock.</summary>
    /// <remarks>Advisory: lets admission defer before work the simulation would waste. <see cref="Simulate"/> stays
    /// the authoritative check.</remarks>
    bool IsHeadBudgetSpent => false;
}

/// <summary>How far a validation-prefix simulation got.</summary>
public enum FrameTxSimulationOutcome
{
    /// <summary>A node-side fault stopped the simulation before it could judge the transaction.</summary>
    /// <remarks>The zero value, so a default-constructed result defers rather than recording a null payer.</remarks>
    Undecided,

    /// <summary>The validation prefix ran to a resolved payer.</summary>
    Accepted,

    /// <summary>The prefix is invalid, and the failure is attributable to the transaction.</summary>
    Rejected,
}

/// <summary>The verdict of one validation-prefix simulation.</summary>
/// <remarks>Construct through the static factories rather than this constructor: they are the combinations
/// admission and revalidation are written against.</remarks>
/// <param name="outcome">How far the simulation got.</param>
/// <param name="payer">The resolved payer, for an accepted prefix only.</param>
/// <param name="reason">A human-readable explanation, for anything but an acceptance.</param>
/// <param name="indeterminate">Whether the outcome reflects a bound or a fault rather than the prefix.</param>
/// <param name="nodeBound">Whether that bound was one this node imposed on itself.</param>
/// <param name="yielded">Whether the simulation stood aside for work this node was doing at that moment.</param>
/// <param name="codeDependencies">Accounts whose code an accepted prefix relied on and could change: EIP-8298 targets and EIP-8151 ecRecover signers.</param>
/// <param name="senderDelegate">The account an accepted prefix's delegated sender ran the code of.</param>
/// <param name="payerIsCodelessSponsor">Whether an accepted prefix's payer is a sponsor without code.</param>
/// <param name="readsPrecompileCodeHash">Whether the prefix inspected a precompile account with EXTCODEHASH.</param>
/// <param name="madeKeystoreCall">Whether the prefix relied on Keystore storage.</param>
public readonly struct FrameTxSimulationResult(
    FrameTxSimulationOutcome outcome,
    Address? payer,
    string? reason,
    bool indeterminate = false,
    bool nodeBound = false,
    bool yielded = false,
    IReadOnlyList<FrameTxCodeDependency>? codeDependencies = null,
    FrameTxCodeDependency? senderDelegate = null,
    bool payerIsCodelessSponsor = false,
    bool readsPrecompileCodeHash = false,
    bool madeKeystoreCall = false)
{
    /// <summary>How far the simulation got.</summary>
    public FrameTxSimulationOutcome Outcome { get; } = outcome;

    /// <summary>Non-null only when <see cref="Outcome"/> is <see cref="FrameTxSimulationOutcome.Accepted"/>.</summary>
    public Address? Payer { get; } = payer;

    /// <summary>Why the prefix was not accepted; <see langword="null"/> when it was.</summary>
    public string? Reason { get; } = reason;

    /// <summary>
    /// True when the outcome reflects an admission bound or a node fault rather than the prefix, so it
    /// says nothing about validity.
    /// </summary>
    /// <remarks>Admission still declines, but revalidation must leave such a transaction pending: evicting
    /// on an exhausted budget would turn a bound into a mass eviction.</remarks>
    public bool Indeterminate { get; } = indeterminate;

    /// <summary>
    /// True when the bound was one this node imposed on itself, so the sending peer did not choose it.
    /// A timeout is indeterminate but <em>not</em> node-bound: the prefix's own wall clock trips it.
    /// </summary>
    public bool NodeBound { get; } = nodeBound;

    /// <summary>
    /// True when the simulation stood aside for work this node was doing at that moment, such as block
    /// processing or another simulation, so the same transaction can be judged moments later.
    /// </summary>
    /// <remarks>A spent per-head budget is not yielded: it holds until the next head by design.</remarks>
    public bool Yielded { get; } = yielded;

    /// <summary>Accounts an accepted prefix relied on whose code could change: EIP-8298 targets reachable through DELEGATECALL
    /// or CALLCODE, and accounts EIP-8151 ecRecover returned.</summary>
    public IReadOnlyList<FrameTxCodeDependency> CodeDependencies { get; } = codeDependencies ?? [];

    /// <summary>The account an accepted prefix's delegated sender ran the code of; <see langword="null"/> when the sender is not delegated.</summary>
    /// <remarks>Apart from <see cref="CodeDependencies"/>, as any number of senders may share a delegate.</remarks>
    public FrameTxCodeDependency? SenderDelegate { get; } = senderDelegate;

    /// <summary>Whether <see cref="Payer"/> is an account other than the sender that approved without holding code, so that only
    /// gaining code or no longer covering the cost can change its approval.</summary>
    public bool PayerIsCodelessSponsor { get; } = payerIsCodelessSponsor;

    /// <summary>Whether the prefix could observe a precompile account becoming live without its code changing.</summary>
    public bool ReadsPrecompileCodeHash { get; } = readsPrecompileCodeHash;

    /// <summary>What an accepted prefix relied on, for the pool to keep; <see langword="null"/> when it reported nothing.</summary>
    public FrameTxSimulationMetadata? Metadata => SenderDelegate is null && !PayerIsCodelessSponsor && !ReadsPrecompileCodeHash && !madeKeystoreCall
        ? null
        : new(SenderDelegate is { } senderDelegate ? (senderDelegate.Account, senderDelegate.CodeHash) : null, PayerIsCodelessSponsor, ReadsPrecompileCodeHash, madeKeystoreCall);

    /// <summary>The prefix ran to <paramref name="payer"/>.</summary>
    public static FrameTxSimulationResult Accept(Address payer, IReadOnlyList<FrameTxCodeDependency>? codeDependencies = null, FrameTxCodeDependency? senderDelegate = null,
        bool payerIsCodelessSponsor = false, bool readsPrecompileCodeHash = false, bool madeKeystoreCall = false) =>
        new(FrameTxSimulationOutcome.Accepted, payer, null, codeDependencies: codeDependencies, senderDelegate: senderDelegate,
            payerIsCodelessSponsor: payerIsCodelessSponsor, readsPrecompileCodeHash: readsPrecompileCodeHash, madeKeystoreCall: madeKeystoreCall);

    /// <summary>The prefix itself is invalid, so the transaction can be dropped.</summary>
    public static FrameTxSimulationResult Reject(string reason) => new(FrameTxSimulationOutcome.Rejected, null, reason);

    /// <summary>A rejection caused by a bound this node spent on itself, not by the prefix. Still charged to
    /// the peer as load, because shedding is what the throttle is for.</summary>
    public static FrameTxSimulationResult RejectIndeterminate(string reason) => new(FrameTxSimulationOutcome.Rejected, null, reason, indeterminate: true, nodeBound: true);

    /// <summary>A node-bound rejection because the simulation stood aside for this node's own concurrent work.</summary>
    public static FrameTxSimulationResult RejectYielded(string reason) => new(FrameTxSimulationOutcome.Rejected, null, reason, indeterminate: true, nodeBound: true, yielded: true);

    /// <summary>A rejection the prefix's own wall-clock consumption caused; retained, but chargeable to the sender.</summary>
    public static FrameTxSimulationResult RejectTimedOut(string reason) => new(FrameTxSimulationOutcome.Rejected, null, reason, indeterminate: true);

    /// <summary>The node malfunctioned rather than shed load, so the caller must not turn this into a
    /// rejection at all.</summary>
    public static FrameTxSimulationResult Undecided(string reason) => new(FrameTxSimulationOutcome.Undecided, null, reason, indeterminate: true, nodeBound: true);
}
