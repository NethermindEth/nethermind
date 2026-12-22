// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Arkiv.Native;
using Nethermind.Core;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Arkiv.Execution;

/// <summary>A block being built on the store's head, each transaction taken or refused by Arkiv's executor; only its import commits it.</summary>
public sealed class ArkivBuild : IDisposable
{
    private readonly ArkivBuildSession? _bound;
    private ulong _session;
    private ulong _cumulativeGas;

    internal ArkivBuild(ulong session) => _session = session;

    /// <summary>A build over <paramref name="session"/>, which it owns: disposing the build disposes it.</summary>
    public ArkivBuild(ArkivBuildSession session) => _bound = session;

    /// <summary>Applies <paramref name="tx"/>: its receipt and the gas it spent, or null and why it was refused, after which the build goes on.</summary>
    /// <remarks>Any other native failure throws and ends the build: its block must not be built.</remarks>
    public (ArkivReceipt? Receipt, ulong Spent, string? Refused) Apply(Transaction tx)
    {
        byte[] encoded = Rlp.Encode(tx, RlpBehaviors.SkipTypedWrapping);
        try
        {
            byte[] receiptBytes = _bound is { } bound
                ? bound.Apply(encoded, tx.SenderAddress!.Bytes)
                : ArkivNative.BuildApply(_session, encoded, tx.SenderAddress!.Bytes);
            ArkivReceipt receipt = ArkivBlockResult.DecodeReceipt(receiptBytes);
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
    public ArkivBlockResult Finish()
    {
        if (_bound is { } bound) return ArkivBlockResult.Decode(bound.Finish());
        ulong session = _session;
        _session = 0;
        return ArkivBlockResult.Decode(ArkivNative.BuildFinish(session));
    }

    public void Dispose()
    {
        if (_bound is { } bound)
        {
            bound.Dispose();
            return;
        }
        if (_session != 0) ArkivNative.arkiv_build_abort(_session);
        _session = 0;
    }
}
