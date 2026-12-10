// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Crypto;

/// <summary>Verifies leanSPHINCS signatures for the EIP-8141 <c>LEANSPHINCS_VERIFIER</c> precompile.</summary>
/// <remarks>leanSPHINCS is the scheme of ethereum/lean-sphincs (<c>formal/Scheme/Spec.lean</c> at 164608f): a 36-byte
/// public key, a 36-byte message and a 5,646-byte signature.</remarks>
public interface ILeanSphincsVerifier
{
    /// <summary>Whether <paramref name="signature"/> is a valid signature of <paramref name="message"/> under
    /// <paramref name="publicKey"/>, its 18-byte <c>P</c> followed by its 18-byte root. Inputs of other lengths are
    /// invalid.</summary>
    bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature);
}
