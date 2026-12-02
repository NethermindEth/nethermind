// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;

namespace Nethermind.Evm.Precompiles;

public sealed partial class LeanSphincsVerifierPrecompile
{
    /// <remarks>The zkEVM guest links no native backend, so there every leanSPHINCS claim is a node fault.</remarks>
    private static ILeanSphincsVerifier DefaultVerifier => GuestLeanSphincsVerifier.Instance;

    private sealed class GuestLeanSphincsVerifier : ILeanSphincsVerifier
    {
        public static readonly GuestLeanSphincsVerifier Instance = new();

        public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature) =>
            throw new NativeLeanBackendException("leanSPHINCS verification is not available in the zkEVM guest.");
    }
}
