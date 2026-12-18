// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Specs;

namespace Nethermind.Blockchain.Tracing.GethStyle;

public class GethLikeBlockMemoryTracer(GethTraceOptions options, long destroyRefund = 0, bool isEip8037Enabled = false, ISpecProvider? specProvider = null)
    : BlockTracerBase<GethLikeTxTrace, GethLikeTxMemoryTracer>(options.TxHash)
{
    private readonly ISpecProvider? _specProvider = specProvider;
    private readonly bool _fixedDestroyRefund = specProvider is not null;
    private long _destroyRefund = destroyRefund;
    private bool _isEip8037Enabled = isEip8037Enabled;
    private bool _isPostMerge;

    /// <summary>
    /// Creates a tracer that selects the self-destruct refund from the active specification for each block.
    /// </summary>
    /// <param name="options">Geth trace configuration.</param>
    /// <param name="specProvider">Provider used to resolve the active block specification.</param>
    public GethLikeBlockMemoryTracer(GethTraceOptions options, ISpecProvider specProvider)
        : this(options, 0, false, specProvider ?? throw new ArgumentNullException(nameof(specProvider)))
        => _fixedDestroyRefund = false;

    /// <inheritdoc/>
    public override void StartNewBlockTrace(Block block)
    {
        base.StartNewBlockTrace(block);
        _isPostMerge = block.Header.IsPostMerge;

        if (_specProvider is not null)
        {
            IReleaseSpec spec = _specProvider.GetSpec(block.Header);
            if (!_fixedDestroyRefund) _destroyRefund = (long)spec.GasCosts.DestroyRefund;
            _isEip8037Enabled = spec.IsEip8037Enabled;
        }
    }

    protected override GethLikeTxMemoryTracer OnStart(Transaction? tx) => new(tx, options, _destroyRefund, _isEip8037Enabled) { IsPostMerge = _isPostMerge };

    protected override GethLikeTxTrace OnEnd(GethLikeTxMemoryTracer txTracer) => txTracer.BuildResult();
}
