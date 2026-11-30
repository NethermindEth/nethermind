// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Network.P2P.Subprotocols.Eth.V75;

/// <summary>Records <see cref="Metrics.ProofWrapperEvents"/> under these labels.</summary>
internal static class ProofWrapperMetrics
{
    public const string AnnouncementReceived = "announcement_received";
    public const string Announced = "announced";
    public const string Requested = "requested";
    public const string Received = "received";
    public const string ProofVerified = "proof_verified";
    public const string ProofReused = "proof_reused";
    public const string VerificationDeferred = "verification_deferred";
    public const string RetainedProofsRefused = "retained_proofs_refused";
    public const string CacheMiss = "cache_miss";
    public const string Discarded = "discarded";
    public const string Violation = "violation";
    public const string Served = "served";
    public const string ManifestsServed = "manifests_served";
    public const string Built = "built";
    public const string TxAdmitted = "tx_admitted";
    public const string TxKnown = "tx_known";
    public const string TxAwaitingCells = "tx_awaiting_cells";
    public const string TxSkipped = "tx_skipped";
    public const string TxRejected = "tx_rejected";

    public static void Record(string wrapperEvent, long count = 1)
    {
        if (count != 0) Metrics.ProofWrapperEvents.AddOrUpdate(wrapperEvent, count, (_, value) => value + count);
    }
}
