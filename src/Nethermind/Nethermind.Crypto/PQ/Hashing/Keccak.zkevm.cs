// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.PQ.Hashing;

/// <summary>The zkEVM guest's stand-in for the vendored <c>PQ/Hashing/Keccak.cs</c>: the one hash the leanSPHINCS
/// verifier calls, on <see cref="KeccakHash"/>, which permutes on the zkVM's Keccak-f accelerator.</summary>
internal static class Keccak
{
    /// <summary>Writes Keccak-256 of <paramref name="input"/> to the first 32 bytes of <paramref name="output"/>.</summary>
    public static void Keccak256(ReadOnlySpan<byte> input, Span<byte> output) => KeccakHash.ComputeHash(input, output[..32]);
}
