// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Crypto;

/// <summary>Verifies leanSPHINCS signatures for the EIP-8141 <c>LEANSPHINCS_VERIFIER</c> precompile.</summary>
/// <remarks>leanSPHINCS uses leanVM's parameters, the scheme the EIP-8288 aggregation guest verifies, so a raw witness
/// and an aggregated one get the same verdict.</remarks>
public interface ILeanSphincsVerifier
{
    /// <summary>Whether <paramref name="signature"/> is a valid signature of the 36-byte <paramref name="message"/> under
    /// the 36-byte <paramref name="publicKey"/>, its 18-byte <c>P</c> followed by its 18-byte root.</summary>
    bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature);
}
