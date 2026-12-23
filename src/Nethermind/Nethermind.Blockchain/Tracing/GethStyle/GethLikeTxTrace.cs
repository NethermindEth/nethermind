// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Nethermind.Blockchain.Tracing.GethStyle.Custom;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Tracing.GethStyle;

[JsonConverter(typeof(GethLikeTxTraceConverter))]
public class GethLikeTxTrace : IDisposable
{
    public GethLikeTxTrace(IDisposable? disposable = null) => Disposable = disposable;

    public GethLikeTxTrace() { }

    public ulong Gas { get; set; }

    // EIP-8037 two-dimensional gas of a struct-log trace; set for Amsterdam+, null (omitted) otherwise.
    public TwoDimensionalGas? Eip8037Gas { get; set; }

    public bool Failed { get; set; }

    public byte[] ReturnValue { get; set; } = [];

    public Hash256? TxHash { get; set; }

    internal string? TraceError { get; set; }

    public List<GethTxTraceEntry> Entries { get; set; } = [];

    public GethLikeCustomTrace? CustomTracerResult { get; set; }

    internal IDisposable? Disposable { get; set; }

    /// <summary>The budget charged only for the data this trace keeps, for one transaction or call.</summary>
    internal TraceDataBudget? RetainedData { get; set; }

    /// <summary>
    /// Gives back what <see cref="RetainedData"/> charged, once the trace is written and its data is no longer kept for
    /// the response. A buffered response keeps the charges of every trace it returns, so disposal does not release them.
    /// </summary>
    internal void ReleaseRetainedData()
    {
        if (RetainedData is not { } budget) return;
        RetainedData = null;
        budget.Release(budget.Used);
    }

    public void Dispose() => Disposable?.Dispose();
}
