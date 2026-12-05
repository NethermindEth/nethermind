// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Attester;

/// <param name="TlsDirectory">Mutual TLS material: <c>ca.pem</c>, <c>cert.pem</c>, <c>key.pem</c> and <c>allowed-clients.sha256</c>.</param>
public sealed record AttesterOptions(
    IPEndPoint ListenAddress,
    string ChainConfigPath,
    ulong RollupId,
    ValueHash256 VerificationKey,
    Address AttesterAddress,
    Address ProofSystem,
    string KeyStoreDirectory,
    string PasswordFile,
    ulong BlockTimeSeconds,
    ulong GasLimit,
    WindowLimits Limits,
    TimeSpan StreamIdleTimeout,
    TimeSpan RequestTimeout,
    string? TlsDirectory = null)
{
    public bool SkipConsensusLayerCalls { get; init; }
    public string? L1ChainConfigPath { get; init; }
    public Address? Registry { get; init; }
    public Address? Manager { get; init; }
}

/// <summary>How much one <c>Prove</c> request may carry.</summary>
/// <param name="MaxBytes">Canonical protobuf size of all chunks, header included.</param>
/// <param name="MaxWitnessItems">Trie nodes, codes, keys and headers across all block witnesses.</param>
public sealed record WindowLimits(int MaxBlocks, long MaxBytes, long MaxWitnessItems)
{
    public static WindowLimits Default { get; } = new(512, 536_870_912, 1_000_000);

    /// <summary>The largest single message decoded, the byte quota capped at 256 MiB.</summary>
    public int MaxMessageBytes => (int)System.Math.Min(MaxBytes, 256 * 1024 * 1024);
}
