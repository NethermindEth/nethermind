// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Eez.Execution;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Test;

internal sealed class NativeDecoderScope : IDisposable
{
    private static EezChainRules? _current;
    private readonly EezChainRules? _previous = _current;

    internal NativeDecoderScope(EezChainRules rules)
    {
        EezTxType.RegisterDecoders(rules, TxDecoder.Instance);
        _current = rules;
    }

    public void Dispose()
    {
        _current = _previous;
        if (_previous is null) EezTestSetup.RegisterRollupXDecoders();
        else EezTxType.RegisterDecoders(_previous, TxDecoder.Instance);
    }
}
