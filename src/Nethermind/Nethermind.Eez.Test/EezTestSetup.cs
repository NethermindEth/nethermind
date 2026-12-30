// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Eez.Execution;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

[SetUpFixture]
public class EezTestSetup
{
    [OneTimeSetUp]
    public void RegisterSystemTransactionDecoder() => RegisterRollupXDecoders();

    internal static void RegisterRollupXDecoders()
    {
        TxDecoder.Instance.RegisterDecoder(new EezNativeSystemTxDecoder(EezConstants.RollupXEezl2Address));
        TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
    }
}
