// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.Intrinsics.X86;
using Nethermind.Crypto;

namespace Nethermind.Evm.Precompiles;

public sealed partial class LeanSphincsProtocolVerifier
{
    // The managed verifier beats the native one only with AVX2; without it, its scalar Keccak path is slower.
    private static ILeanSphincsVerifier DefaultVerifier => Avx2.IsSupported ? ManagedLeanSphincsVerifier.Instance : NativeLeanSphincsVerifier.Instance;
}
