// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Arkiv.Native;
using Nethermind.Core;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Arkiv.Execution;

/// <summary>A block being built on the store's head, each transaction taken or refused by Arkiv's executor; only its import commits it.</summary>
/// <param name="session">The native build, which this one owns: disposing the build disposes it.</param>
public sealed class ArkivBuild(ArkivBuildSession session) : IDisposable
{
    private ulong _cumulativeGas;

    /// <summary>Applies <paramref name="tx"/>: its receipt and the gas it spent, or null and why it was refused, after which the build goes on.</summary>
    /// <remarks>Any other native failure throws and ends the build: its block must not be built.</remarks>
    public (ArkivReceipt? Receipt, ulong Spent, string? Refused) Apply(Transaction tx)
    {
        byte[] encoded = Rlp.Encode(tx, RlpBehaviors.SkipTypedWrapping);
        try
        {
            ArkivReceipt receipt = ArkivBlockResult.DecodeReceipt(session.Apply(encoded, tx.SenderAddress!.Bytes));
            ulong spent = receipt.CumulativeGasUsed - _cumulativeGas;
            _cumulativeGas = receipt.CumulativeGasUsed;
            return (receipt, spent, null);
        }
        catch (ArkivNativeException e) when (e.Status == ArkivStatus.InvalidBlock)
        {
            return (null, 0, e.NativeMessage);
        }
    }

    /// <summary>Seals the block; the build is over after this.</summary>
    public ArkivBlockResult Finish() => ArkivBlockResult.Decode(session.Finish());

    public void Dispose() => session.Dispose();
}
