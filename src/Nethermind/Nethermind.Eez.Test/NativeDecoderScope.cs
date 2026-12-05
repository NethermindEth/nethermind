// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Eez.Execution;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;

namespace Nethermind.Eez.Test;

internal sealed class NativeDecoderScope : IDisposable
{
    private readonly ITxDecoder _previous = TxDecoder.Instance.GetDecoder(EezConstants.NativeSystemTxType);

    internal NativeDecoderScope(EezChainRules rules)
    {
        TxDecoder.Instance.RegisterDecoder(EezTxType.CreateDecoder(rules));
        if (rules.UsesNativeContract) TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
    }

    public void Dispose()
    {
        TxDecoder.Instance.RegisterDecoder(_previous);
        TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
    }
}
