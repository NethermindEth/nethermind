// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>A settlement claim that the batch, the calldata or the observed execution does not support.</summary>
public sealed class EezSettlementException(EezSettlementFailure failure, string message) : Exception(message)
{
    public EezSettlementException(string message) : this(EezSettlementFailure.Rejected, message)
    {
    }

    public EezSettlementFailure Failure { get; } = failure;

    /// <summary>The settling-block transaction whose effect cannot settle, so a composer can evict it and retry.</summary>
    public int? PoisonedTransactionIndex { get; init; }

    /// <summary>The batch entry whose inbound delivery reverted, so a composer can evict it and retry.</summary>
    public int? PoisonedEntryIndex { get; init; }
}

public enum EezSettlementFailure
{
    /// <summary>The batch claims something the re-executed window does not show.</summary>
    Rejected,

    /// <summary>The submitted <c>postAndVerifyBatch</c> calldata is not a canonical encoding.</summary>
    InvalidPostBatch,

    /// <summary>The batch's DA payload is malformed or belongs to another rollup.</summary>
    InvalidDaPayload,

    /// <summary>The caller passed inputs that contradict each other, e.g. checkpoints the settling block cannot have.</summary>
    InternalInvariant,
}

/// <summary>The deployment an attester signs for: the rollup, its L2 chain and the proof system that verifies it.</summary>
/// <param name="BlockTimeSeconds">The L2 block cadence derivation adds to each parent's timestamp.</param>
public sealed record EezSettlementContext(ulong RollupId, ulong ChainId, Address ProofSystem, ValueHash256 VerificationKey, ulong BlockTimeSeconds,
    ulong GasLimit = EezSettlementContext.DefaultGasLimit)
{
    public const ulong DefaultGasLimit = 30_000_000;
}

/// <summary>
/// The effect entries of a batch that L1 applied, as <c>(skip, take)</c> over them. L1 runs a contiguous run of a
/// batch's claimed steps; claimed step 0 is the anchor, which carries no effect, so claimed step <c>i</c> is effect
/// <c>i - 1</c>. A run that starts past the anchor means a competing batch in the same L1 block already made the
/// skipped hops.
/// </summary>
public readonly record struct ProducingSlice(int Skip, int Take)
{
    public static ProducingSlice OfSettledRun(int start, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        return start == 0 ? new ProducingSlice(0, length - 1) : new ProducingSlice(start - 1, length);
    }
}

internal static class EtherDelta
{
    private static readonly UInt256 MaxPositive = (UInt256.One << 191) - 1;

    public static Int256.Int256 Credit(in UInt256 value) =>
        value <= MaxPositive ? new Int256.Int256(value) : throw new EezSettlementException($"Value {value} does not fit an int192 ether delta.");

    public static Int256.Int256 Debit(in UInt256 value)
    {
        Int256.Int256 credit = Credit(value);
        Int256.Int256.Subtract(Int256.Int256.Zero, credit, out Int256.Int256 debit);
        return debit;
    }
}
