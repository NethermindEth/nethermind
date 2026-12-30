// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezReceiptTests
{
    [Test]
    public void Encode_SystemTransactionReceipt_IsTypedWithTheSystemTransactionType([Values((byte)EezConstants.NativeSystemTxType, NativeHistoryEnvelope.Type)] byte type)
    {
        ReceiptMessageDecoder decoder = new();
        byte[] Encode(TxType txType) => decoder.EncodeNew(Build.A.Receipt.WithTxType(txType).WithStatusCode(1).WithGasUsedTotal(42_000)
            .WithLogs(Build.A.LogEntry.TestObject).TestObject, RlpBehaviors.SkipTypedWrapping);
        Assert.That(Encode((TxType)type), Is.EqualTo(Bytes.Concat(type, Encode(TxType.Legacy))),
            "the receipts root commits to the system type followed by the ordinary receipt payload");
    }

    [Test]
    public void Encode_NativeReceipt_IndependentVectorMatchesBytesAndHash()
    {
        JsonElement vector = StatelessFixtures.ReadJson(UpstreamVectors.RollupX + "crates/eez-control-rpc/conformance", "native-profile-v1.json").GetProperty("vectors")
            .EnumerateArray().Single(item => item.GetProperty("id").GetString() == "native-success-receipt");
        TxReceipt receipt = new() { TxType = EezConstants.NativeSystemTxType, StatusCode = 1, GasUsedTotal = 21_000, Bloom = Bloom.Empty, Logs = [] };
        byte[] encoded = new ReceiptMessageDecoder().EncodeNew(receipt, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.Eip658Receipts);
        Assert.That((encoded, Keccak.Compute(encoded)), Is.EqualTo((Bytes.FromHexString(vector.GetProperty("expectedBytes").GetString()!),
            new Hash256(vector.GetProperty("expectedKeccak256").GetString()!))));
    }
}
