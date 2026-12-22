// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using Nethermind.Core.Attributes;
using Nethermind.Crypto;
using G1Affine = Nethermind.Crypto.Bls.P1Affine;

namespace Nethermind.BeaconChain.Crypto;

/// <summary>Verifies with <see cref="BlsSigner"/> and <see cref="BatchSignatureVerifier"/>.</summary>
public sealed class BlsSignatureVerifier : ISignatureVerifier
{
    private static readonly StableStringLabel SingleLabel = StableStringLabel.Get("single");
    private static readonly StableStringLabel BatchLabel = StableStringLabel.Get("batch");
    private static readonly StableStringLabel FindInvalidLabel = StableStringLabel.Get("find_invalid");

    public static BlsSignatureVerifier Instance { get; } = new();

    private BlsSignatureVerifier() { }

    public bool Verify(G1Affine publicKey, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> message)
    {
        long started = Stopwatch.GetTimestamp();
        bool valid = BlsSigner.Verify(publicKey, signature, message);
        Metrics.ObserveMicros(Metrics.BeaconChainBlsVerifyMicros, started, SingleLabel);
        return valid;
    }

    public bool VerifyBatch(IReadOnlyList<BlsSignatureSet> sets)
    {
        long started = Stopwatch.GetTimestamp();
        bool valid = BatchSignatureVerifier.VerifyBatch(sets);
        Metrics.ObserveMicros(Metrics.BeaconChainBlsVerifyMicros, started, BatchLabel);
        Metrics.BeaconChainBlsBatchSize.Observe(sets.Count);
        return valid;
    }

    public int FindInvalid(IReadOnlyList<BlsSignatureSet> sets)
    {
        long started = Stopwatch.GetTimestamp();
        int invalid = BatchSignatureVerifier.FindInvalid(sets);
        Metrics.ObserveMicros(Metrics.BeaconChainBlsVerifyMicros, started, FindInvalidLabel);
        return invalid;
    }
}
