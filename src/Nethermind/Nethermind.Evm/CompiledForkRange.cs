// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Specs;

namespace Nethermind.Evm;

/// <summary>
/// The fork range this build of the EVM serves, for code outside the EVM that must agree with it.
/// </summary>
/// <remarks>
/// The std build serves every fork. The zkEVM build folds <see cref="SpecFlags"/> to constants over its
/// fork range, so these members fold too and code gated on them drops out of the guest.
/// </remarks>
public static class CompiledForkRange
{
    /// <summary>Whether this build executes EIP-8141 frame transactions.</summary>
    public static bool SupportsFrameTransactions => SpecFlags.Eip8141Compiled;

    /// <summary>Rejects a spec outside the fork range this build serves.</summary>
    /// <exception cref="System.InvalidOperationException">The zkEVM build was given a spec it folded a rule away for.</exception>
    public static void Validate(IReleaseSpec spec) => SpecFlags.Validate(spec);
}
