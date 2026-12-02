// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Crypto;

namespace Nethermind.Evm.Precompiles;

public sealed partial class LeanSphincsVerifierPrecompile
{
    private static ILeanSphincsVerifier DefaultVerifier => NativeLeanSphincsVerifier.Instance;
}
