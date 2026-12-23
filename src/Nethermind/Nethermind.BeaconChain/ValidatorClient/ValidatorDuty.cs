// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.ValidatorClient;

/// <summary>What every duty of the validator client shares: when a duty must not be performed, how a signer's refusal is counted, and how a failed call is logged.</summary>
internal static class ValidatorDuty
{
    /// <summary>Why the duties of <paramref name="slot"/> must not be performed now, or <c>null</c> when they may be.</summary>
    internal static async Task<(string Reason, string Detail)?> RefusalToPerform(IBeaconNodeValidatorApi node, SlotClock slotClock, ulong slot, CancellationToken cancellationToken)
    {
        if (slotClock.CurrentSlot > slot) return ("Late", $"slot {slot} passed while preparing its duties");
        SyncingStatus status = await node.GetSyncingStatus(cancellationToken);
        return status.IsSyncing ? ("Syncing", $"the node is {status.SyncDistance} slots behind")
            : status.IsOptimistic ? ("Optimistic", "the head is optimistic")
            : null;
    }

    /// <returns>The signature, or <c>null</c> when the signer did not sign, which is counted and passed to <paramref name="skip"/> with its reason.</returns>
    /// <remarks>Any failure but a cancellation of <paramref name="cancellationToken"/> costs only this duty, so a signer bug cannot stop the others.</remarks>
    internal static async Task<BlsSignature?> SignAsync(Func<ValueTask<BlsSignature>> sign, Action<string, int, string> skip, CancellationToken cancellationToken)
    {
        try
        {
            return await sign();
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref Metrics.ValidatorSignerFailuresCount);
            skip(e is ValidatorSignerException signerFailure ? signerFailure.Refused ? "SignerRefused" : "SignerUnreachable" : "SignerFailed", 1, e.Message);
            return null;
        }
    }

    internal static void LogFailure(ILogger logger, string action, Exception e)
    {
        if (e is BeaconNodeApiException)
        {
            if (logger.IsWarn) logger.Warn($"{action} failed: {e.Message}");
        }
        else if (logger.IsError) logger.Error($"{action} failed unexpectedly.", e);
    }
}
