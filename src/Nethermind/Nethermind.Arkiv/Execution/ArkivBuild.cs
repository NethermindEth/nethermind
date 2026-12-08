// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Arkiv.Native;
using Nethermind.Core;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Arkiv.Execution;

/// <summary>
/// A block being built natively on the store's head (<c>arkiv_ffi::build</c>): transactions applied one at a time, each
/// taken or refused by Arkiv's executor, then sealed for the root the header must carry. Never committed: the block
/// commits when it is imported like any other.
/// </summary>
/// <remarks>
/// Over an <see cref="ArkivBuildSession"/>, every call runs under the chain's execution lock; once the store's head or
/// the store itself is no longer the one the build was opened over, <see cref="Apply"/>, <see cref="ReportAccounts"/>
/// and <see cref="Finish"/> fail locally, and <see cref="Dispose"/> does nothing.
/// </remarks>
public sealed class ArkivBuild : IDisposable
{
    private readonly ArkivBuildSession? _bound;
    private ulong _session;
    private ulong _cumulativeGas;

    internal ArkivBuild(ulong session) => _session = session;

    /// <summary>A build over <paramref name="session"/>, which it owns from now on: disposing the build disposes it.</summary>
    public ArkivBuild(ArkivBuildSession session) => _bound = session;

    /// <summary>
    /// Applies <paramref name="tx"/>; its receipt and the gas it spent, or null with the reason it was refused (the
    /// build goes on without it). Any other native failure throws: the build is over and its block must not be built.
    /// </summary>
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

    /// <summary>
    /// Asks the build to report, when it finishes, every account the block wrote as the sealed block holds it, for a
    /// block that is kept without being imported. Call it before the first <see cref="Apply"/>. Over an
    /// <see cref="ArkivBuildSession"/> that is over, it fails locally as <see cref="Apply"/> does.
    /// </summary>
    internal void ReportAccounts()
    {
        if (_bound is { } bound) bound.ReportAccounts();
        else if (_session != 0) ArkivNative.BuildReportAccounts(_session);
    }

    /// <summary>Seals the block: its root, gas and receipts. The build is over after this.</summary>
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
