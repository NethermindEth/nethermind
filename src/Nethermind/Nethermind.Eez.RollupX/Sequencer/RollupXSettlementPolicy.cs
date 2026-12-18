// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Config;

namespace Nethermind.Eez.Sequencer;

/// <summary>An L2 block by number and hash.</summary>
internal readonly record struct L2Endpoint(ulong Number, ValueHash256 Hash);

/// <summary>The settled endpoint and the timestamp of the L1 block that settled it, or registered the rollup.</summary>
internal readonly record struct SettlementAnchor(ulong L1Timestamp, L2Endpoint Endpoint);

/// <summary>Every cause that makes one settlement due.</summary>
[Flags]
internal enum DueReasons : byte
{
    None = 0,
    General = 1,
    PureAlways = 2,
    PureInterval = 4,
    CrossChain = 8,
    Fullness = 16,
    Drain = 32,
    WindowLimit = 64,
}

internal enum PureL2Mode
{
    Always,
    Interval,
}

/// <summary>Whether a retained drain's endpoint is still pending, settled, or replaced on the canonical chain.</summary>
internal enum DrainCoverage
{
    Pending,
    Covered,
    Replaced,
}

/// <param name="PureL2IntervalMs">The deadline after the anchor in the <see cref="PureL2Mode.Interval"/> mode.</param>
/// <param name="BlobFullnessBps">The fill of the blob capacity in basis points that makes a settlement due; 0 for off.</param>
/// <remarks>rX:crates/eez-composer/src/settlement_policy/config.rs:39.</remarks>
internal sealed record RollupXPolicyConfig(PureL2Mode PureL2, ulong PureL2IntervalMs, ulong MaxUnsettledL2Blocks, ushort BlobFullnessBps)
{
    public const ushort MaxBasisPoints = 10_000;

    public static RollupXPolicyConfig From(IEezConfig config) =>
        new(config.SettlementPureL2Mode == "interval" ? PureL2Mode.Interval : PureL2Mode.Always, config.SettlementPureL2IntervalMs,
            config.SettlementMaxUnsettledL2Blocks, config.SettlementBlobFullnessBps);

    /// <returns>Why the settings cannot run the policy on slots of <paramref name="k"/> blocks, or <see langword="null"/> when they can.</returns>
    public static string? FindViolation(IEezConfig config, ulong k) => config switch
    {
        { MaxBlocksPerBatch: not null } =>
            $"has {nameof(IEezConfig.MaxBlocksPerBatch)}, which is obsolete with the settlement policy; remove it and configure " +
            $"{nameof(IEezConfig.SettlementMaxUnsettledL2Blocks)} (a trigger, not a packing cap)",
        { SettlementPureL2Mode: not ("always" or "interval") } => $"requires {nameof(IEezConfig.SettlementPureL2Mode)}, always or interval",
        { SettlementPureL2Mode: "interval", SettlementPureL2IntervalMs: 0 } => $"requires {nameof(IEezConfig.SettlementPureL2IntervalMs)} in the interval mode",
        { SettlementMaxUnsettledL2Blocks: 0 } => $"requires a positive {nameof(IEezConfig.SettlementMaxUnsettledL2Blocks)}",
        { SettlementBlobFullnessBps: > MaxBasisPoints } => $"requires {nameof(IEezConfig.SettlementBlobFullnessBps)} of 0 (off) or 1 to {MaxBasisPoints}",
        _ when config.SettlementMaxUnsettledL2Blocks > ulong.MaxValue - k + 1 => $"has an overflowing {nameof(IEezConfig.SettlementMaxUnsettledL2Blocks)}",
        { MaxSpeculativeDepth: not 0 } when config.MaxSpeculativeDepth < config.SettlementMaxUnsettledL2Blocks + k - 1 =>
            $"requires {nameof(IEezConfig.MaxSpeculativeDepth)} of 0 or at least {config.SettlementMaxUnsettledL2Blocks + k - 1} " +
            $"({nameof(IEezConfig.SettlementMaxUnsettledL2Blocks)} + K - 1), not {config.MaxSpeculativeDepth}",
        _ => null,
    };
}

/// <summary>The facts a settlement decision reads, taken from one canonical view.</summary>
/// <param name="Target">The L2 height the batch would settle up to.</param>
/// <param name="TargetL1Timestamp">The timestamp of the L1 block the batch would be posted in, not the local clock.</param>
/// <param name="LatestPure">The latest pending block with an included ordinary transaction.</param>
/// <param name="EstimatedStreamBytes">The native stream bytes of the whole pending range, or <see langword="null"/> when it exceeds the window.</param>
/// <param name="WindowLimitDue">Whether one more Sync interval would exceed the window ceiling.</param>
internal readonly record struct SchedulingSnapshot(SettlementAnchor Anchor, ulong Target, ulong TargetL1Timestamp, L2Endpoint? LatestPure,
    ulong? EstimatedStreamBytes, bool WindowLimitDue, ulong EffectiveBlobs, ulong UsableBytesPerBlob)
{
    /// <exception cref="EezSequencerException">Missing or contradictory inputs, or an overflow: a deferral, never a verdict.</exception>
    /// <remarks>rX:crates/eez-composer/src/settlement_policy/mod.rs:136.</remarks>
    public (DueReasons Reasons, ulong UnsettledBlocks, ulong SettlementAgeMs) Evaluate(RollupXPolicyConfig config)
    {
        if (Target < Anchor.Endpoint.Number) throw Unavailable("candidate precedes settled endpoint");
        ulong unsettled = Target - Anchor.Endpoint.Number;
        ulong targetMs = checked(TargetL1Timestamp * 1000);
        ulong anchorMs = checked(Anchor.L1Timestamp * 1000);
        if (targetMs < anchorMs) throw Unavailable("target precedes canonical anchor timestamp");
        if (EffectiveBlobs == 0 || UsableBytesPerBlob == 0) throw Unavailable("effective blob capacity is zero or unknown");
        if (LatestPure is { } pure && (pure.Number <= Anchor.Endpoint.Number || pure.Number > Target)) throw Unavailable("pure activity lies outside the pending range");
        if (EstimatedStreamBytes is null && !WindowLimitDue) throw Unavailable("missing candidate size without window limit");

        DueReasons reasons = DueReasons.None;
        if (WindowLimitDue && unsettled > 0) reasons |= DueReasons.WindowLimit;
        if (unsettled >= config.MaxUnsettledL2Blocks) reasons |= DueReasons.General;
        if (LatestPure is not null)
        {
            if (config.PureL2 == PureL2Mode.Always) reasons |= DueReasons.PureAlways;
            else if (targetMs >= checked(anchorMs + config.PureL2IntervalMs)) reasons |= DueReasons.PureInterval;
        }

        if (config.BlobFullnessBps != 0 && unsettled > 0 && EstimatedStreamBytes is { } bytes
            && (UInt128)bytes * RollupXPolicyConfig.MaxBasisPoints >= checked((UInt128)EffectiveBlobs * UsableBytesPerBlob * config.BlobFullnessBps))
        {
            reasons |= DueReasons.Fullness;
        }

        return (reasons, unsettled, targetMs - anchorMs);
    }

    internal static EezSequencerException Unavailable(string reason) => new($"The settlement policy snapshot is unavailable: {reason}.");
}

/// <param name="RequiredEndpoint">The endpoint the settlement must reach: the drain's or the cross-chain work's, whichever is higher.</param>
internal readonly record struct PolicyDecision(DueReasons Reasons, L2Endpoint? RequiredEndpoint, ulong UnsettledBlocks, ulong SettlementAgeMs)
{
    public bool IsDue => Reasons != DueReasons.None;
}

/// <summary>
/// The volatile drain obligation of the settlement policy: once a candidate is due, settlement keeps being due until its
/// endpoint is settled or replaced, even when the triggers clear. A restart starts with none.
/// </summary>
/// <remarks>rX:crates/eez-composer/src/settlement_policy/mod.rs:229.</remarks>
internal sealed class RollupXPolicyState
{
    public (L2Endpoint Endpoint, DueReasons Reasons)? Drain { get; private set; }

    /// <summary>The conservative hint whether a slot is worth preparing; a retained drain may prepare one slot for nothing.</summary>
    public DueReasons PreparationReasons(RollupXPolicyConfig config, SchedulingSnapshot snapshot)
    {
        DueReasons reasons = snapshot.Evaluate(config).Reasons;
        return Drain is null ? reasons : reasons | DueReasons.Drain;
    }

    /// <summary>Decides one real candidate; nothing changes when the snapshot is unavailable.</summary>
    /// <param name="crossChain">The endpoint admitted cross-chain work needs settled: the candidate for executable work, or a finite predecessor.</param>
    public PolicyDecision Evaluate(RollupXPolicyConfig config, SchedulingSnapshot snapshot, L2Endpoint candidate, L2Endpoint? crossChain, DrainCoverage coverage)
    {
        (DueReasons reasons, ulong unsettled, ulong age) = (snapshot with { Target = candidate.Number }).Evaluate(config);
        if (crossChain is { } work)
        {
            if (work.Number <= snapshot.Anchor.Endpoint.Number || work.Number > candidate.Number)
                throw SchedulingSnapshot.Unavailable("cross-chain predecessor is not finite pending history");
            reasons |= DueReasons.CrossChain;
        }

        (L2Endpoint Endpoint, DueReasons Reasons)? drain = coverage == DrainCoverage.Pending ? Drain : null;
        DueReasons retained = reasons & ~DueReasons.CrossChain;
        if (drain is { } intent)
        {
            bool newPure = (reasons & DueReasons.PureAlways) != 0 && snapshot.LatestPure is { } pure && pure.Number > intent.Endpoint.Number;
            drain = (newPure ? candidate : intent.Endpoint, intent.Reasons | retained);
            reasons |= DueReasons.Drain;
        }
        else if (retained != DueReasons.None)
        {
            drain = (candidate, retained);
        }

        Drain = drain;
        L2Endpoint? required = (drain?.Endpoint, crossChain) switch
        {
            ({ } periodic, { } cross) when periodic.Number > cross.Number => periodic,
            (_, { } cross) => cross,
            (var periodic, null) => periodic,
        };
        return new PolicyDecision(reasons, required, unsettled, age);
    }
}
