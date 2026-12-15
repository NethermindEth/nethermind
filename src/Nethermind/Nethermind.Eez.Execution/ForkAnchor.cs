// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;

namespace Nethermind.Eez.Execution;

/// <summary>
/// The boundary where a chain that ran under other rules continues as an EEZ chain: blocks up to <see cref="Number"/> follow the
/// legacy rules, blocks above follow EEZ rules on the L1 slot grid that starts at <see cref="FirstEraTimestamp"/>. The EEZL2 contract is
/// deployed on the legacy chain before the fork, so the state of the fork block holds code with hash <see cref="Eezl2CodeHash"/>.
/// </summary>
public sealed record ForkAnchor(
    ulong Number,
    Hash256 Hash,
    Hash256 StateRoot,
    ulong FirstEraTimestamp,
    Hash256 Eezl2CodeHash)
{
    public const ulong BlockIntervalSeconds = 2;

    /// <summary>The slot time of the legacy Gnosis chains (Gnosis Chain and Chiado); the first era timestamp starts a legacy slot.</summary>
    public const ulong LegacySlotSeconds = 5;
    public const uint SyncIntervalBlocks = 6;

    /// <summary>The L1 slot time the era grid needs: one Sync interval of era blocks.</summary>
    public const ulong SyncIntervalMilliseconds = BlockIntervalSeconds * SyncIntervalBlocks * 1000;

    public ulong FirstEraNumber => Number + 1;

    public bool IsEraBlock(ulong number) => number > Number;

    /// <summary>
    /// Whether the spec of <paramref name="activation"/> carries EEZ rules: from the first era block on, or from the first era timestamp
    /// for a timestamp-only lookup.
    /// </summary>
    public bool UsesEraSpec(ForkActivation activation) =>
        activation.BlockNumber == ulong.MaxValue && activation.Timestamp is { } timestamp
            ? timestamp >= FirstEraTimestamp
            : IsEraBlock(activation.BlockNumber);

    /// <summary>Why the startup refuses a first era timestamp that a legacy fork also uses.</summary>
    public string LegacyForkTimestampError => $"the first era timestamp {FirstEraTimestamp} is also a legacy fork timestamp; the era must start at its own timestamp";

    /// <summary>Whether a fork of the legacy chain also activates at the first era timestamp, so the era start would not change the EIP-2124 fork ID.</summary>
    public bool SharesLegacyForkTimestamp(ISpecProvider legacy)
    {
        foreach (ForkActivation activation in legacy.TransitionActivations)
        {
            if (activation.Timestamp == FirstEraTimestamp)
            {
                return true;
            }
        }

        return false;
    }

    public bool IsSyncPosition(ulong number) => number >= FirstEraNumber && (number - FirstEraNumber) % SyncIntervalBlocks == 0;

    /// <summary>The only timestamp era block <paramref name="number"/> may carry; <c>null</c> below the first era block or on overflow.</summary>
    public ulong? Timestamp(ulong number)
    {
        if (number < FirstEraNumber)
        {
            return null;
        }

        ulong offset = number - FirstEraNumber;
        return offset > (ulong.MaxValue - FirstEraTimestamp) / BlockIntervalSeconds ? null : FirstEraTimestamp + offset * BlockIntervalSeconds;
    }

    /// <summary>The era block that carries <paramref name="timestamp"/>; <c>null</c> when no block does.</summary>
    public ulong? NumberAt(ulong timestamp)
    {
        if (timestamp < FirstEraTimestamp || (timestamp - FirstEraTimestamp) % BlockIntervalSeconds != 0)
        {
            return null;
        }

        ulong offset = (timestamp - FirstEraTimestamp) / BlockIntervalSeconds;
        return offset > ulong.MaxValue - FirstEraNumber ? null : FirstEraNumber + offset;
    }
}
