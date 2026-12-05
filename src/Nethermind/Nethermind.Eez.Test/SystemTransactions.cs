// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Int256;

namespace Nethermind.Eez.Test;

internal static class SystemTransactions
{
    public static Transaction Create(ulong chainId, ulong nonce = 0, UInt256 value = default, byte[]? data = null) => new()
    {
        Type = EezConstants.SystemTxType,
        ChainId = chainId,
        Nonce = nonce,
        To = EezConstants.RollupXEezl2Address,
        Value = value,
        Data = data ?? Array.Empty<byte>(),
        SenderAddress = EezConstants.SystemAddress,
        GasLimit = EezChainRules.RollupXSystemTxGasCap,
    };

    public static Transaction Native(ulong chainId, UInt256 value = default, byte[]? data = null, ulong gasLimit = 0, Hash256? source = null) => new()
    {
        Type = EezConstants.NativeSystemTxType,
        ChainId = chainId,
        To = EezConstants.Eezl2Address,
        Value = value,
        Data = data ?? Array.Empty<byte>(),
        SenderAddress = Address.SystemUser,
        GasLimit = gasLimit == 0 ? EezChainRules.RollupXSystemTxGasCap : gasLimit,
        ExtensionData = source ?? Keccak.Compute("native source"),
    };
}
