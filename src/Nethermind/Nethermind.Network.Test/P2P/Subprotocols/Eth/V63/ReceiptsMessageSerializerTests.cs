// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using DotNetty.Buffers;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats.SyncLimits;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V63;

[Parallelizable(ParallelScope.All)]
public class ReceiptsMessageSerializerTests
{
    // The log count the decoder was pinned to before the limit was derived from the block gas ceiling.
    private const int FormerFixedLogsLimit = 270_000;

    private static void Test(TxReceipt[][]? txReceipts)
    {
        using ReceiptsMessage message = new(txReceipts?.ToPooledList<TxReceipt[]?>());
        ReceiptsMessageSerializer serializer = new(MainnetSpecProvider.Instance);
        byte[] serialized = serializer.SerializeToArray(message);
        using ReceiptsMessage deserialized = serializer.Deserialize(serialized);

        if (txReceipts is null)
        {
            Assert.That(deserialized.TxReceipts.Count, Is.EqualTo(0));
        }
        else
        {
            Assert.That(deserialized.TxReceipts.Count, Is.EqualTo(txReceipts.Length), "length");
            for (int i = 0; i < txReceipts.Length; i++)
            {
                if (txReceipts[i] is null || txReceipts[i].Length == 0)
                {
                    Assert.That(deserialized.TxReceipts[i], Is.Empty, $"receipts[{i}]");
                }
                else
                {
                    for (int j = 0; j < txReceipts[i].Length; j++)
                    {
                        using (Assert.EnterMultipleScope())
                        {
                            Assert.That(deserialized.TxReceipts[i]![j].TxType, Is.EqualTo(txReceipts[i][j].TxType), $"receipts[{i}][{j}].TxType");
                            Assert.That(deserialized.TxReceipts[i]![j].Bloom, Is.EqualTo(txReceipts[i][j].Bloom), $"receipts[{i}][{j}].Bloom");
                            Assert.That(deserialized.TxReceipts[i]![j].Error, Is.Null, $"receipts[{i}][{j}].Error");
                            Assert.That(deserialized.TxReceipts[i]![j].Index, Is.EqualTo(0), $"receipts[{i}][{j}].Index");
                            Assert.That(deserialized.TxReceipts[i]![j].Logs!.Length, Is.EqualTo(txReceipts[i][j].Logs!.Length), $"receipts[{i}][{j}].Logs.Length");
                            Assert.That(deserialized.TxReceipts[i]![j].Recipient, Is.Null, $"receipts[{i}][{j}].Recipient");
                            Assert.That(deserialized.TxReceipts[i]![j].Sender, Is.Null, $"receipts[{i}][{j}].Sender");
                            Assert.That(deserialized.TxReceipts[i]![j].BlockHash, Is.Null, $"receipts[{i}][{j}].BlockHash");
                            Assert.That(deserialized.TxReceipts[i]![j].BlockNumber, Is.EqualTo(0L), $"receipts[{i}][{j}].BlockNumber");
                            Assert.That(deserialized.TxReceipts[i]![j].ContractAddress, Is.Null, $"receipts[{i}][{j}].ContractAddress");
                            Assert.That(deserialized.TxReceipts[i]![j].GasUsed, Is.EqualTo(0L), $"receipts[{i}][{j}].GasUsed");
                            Assert.That(deserialized.TxReceipts[i]![j].GasUsedTotal, Is.EqualTo(txReceipts[i][j].GasUsedTotal), $"receipts[{i}][{j}].GasUsedTotal");
                            Assert.That(deserialized.TxReceipts[i]![j].StatusCode, Is.EqualTo(txReceipts[i][j].BlockNumber < MainnetSpecProvider.ByzantiumBlockNumber ? 0 : txReceipts[i][j].StatusCode), $"receipts[{i}][{j}].StatusCode");
                            Assert.That(deserialized.TxReceipts[i]![j].PostTransactionState, Is.EqualTo(txReceipts[i][j].BlockNumber < MainnetSpecProvider.ByzantiumBlockNumber ? txReceipts[i][j].PostTransactionState : null), $"receipts[{i}][{j}].PostTransactionState");
                        }
                    }
                }
            }
        }
    }

    [Test]
    public void Zero_length_bloom_decodes_only_on_a_chain_scheduling_eip7668([Values] bool eip7668)
    {
        IReleaseSpec spec = eip7668 ? new OverridableReleaseSpec(Eip7805Prototype.Instance) { IsEip7668Enabled = true } : Eip7805Prototype.Instance;
        ReceiptsMessageSerializer serializer = new(new TestSingleReleaseSpecProvider(spec));
        using ReceiptsMessage message = new(new TxReceipt[][] { [Build.A.Receipt.WithAllFieldsFilled.WithBloom(Bloom.ZeroLength).TestObject] }.ToPooledList<TxReceipt[]?>());
        byte[] serialized = serializer.SerializeToArray(message);

        if (eip7668)
        {
            using ReceiptsMessage deserialized = serializer.Deserialize(serialized);
            Assert.That(deserialized.TxReceipts[0]![0].Bloom, Is.SameAs(Bloom.ZeroLength));
        }
        else
        {
            Assert.That(() => serializer.Deserialize(serialized), Throws.TypeOf<RlpReaderException>());
        }
    }

    [Test]
    public void Roundtrip()
    {
        TxReceipt[][] data = [[Build.A.Receipt.WithAllFieldsFilled.TestObject, Build.A.Receipt.WithAllFieldsFilled.WithBlockNumber(0).TestObject], [Build.A.Receipt.WithAllFieldsFilled.TestObject, Build.A.Receipt.WithAllFieldsFilled.TestObject]];
        Test(data);
    }

    [Test]
    public void Roundtrip_with_IgnoreOutputs()
    {
        TxReceipt receipt = Build.A.Receipt.WithAllFieldsFilled.TestObject;

        ReceiptMessageDecoder decoder = new(skipStateAndStatus: true);
        byte[] encoded = decoder.EncodeNew(receipt);

        RlpReader context = new(encoded);
        TxReceipt decoded = decoder.Decode(ref context)!;

        TxReceipt expectedDecoded = new()
        {
            TxType = receipt.TxType,
            GasUsedTotal = receipt.GasUsedTotal,
            Bloom = receipt.Bloom,
            Logs = receipt.Logs
        };

        decoded.AssertEquivalentTo(expectedDecoded);
    }

    [Test]
    public void Roundtrip_with_eip658()
    {
        TxReceipt[][] data = [[Build.A.Receipt.WithAllFieldsFilled.TestObject, Build.A.Receipt.WithAllFieldsFilled.TestObject], [Build.A.Receipt.WithAllFieldsFilled.WithBlockNumber(MainnetSpecProvider.ConstantinopleFixBlockNumber).TestObject, Build.A.Receipt.WithAllFieldsFilled.TestObject]];
        Test(data);
    }

    [Test]
    public void Roundtrip_with_empty_block()
    {
        TxReceipt[][] data = [[], [Build.A.Receipt.WithAllFieldsFilled.TestObject]];
        Test(data);
    }

    [Test]
    public void Roundtrip_with_null_top_level() => Test(null);

    [Test]
    public void Roundtrip_with_null_block()
    {
        TxReceipt[][] data = [[Build.A.Receipt.WithAllFieldsFilled.TestObject, Build.A.Receipt.WithAllFieldsFilled.TestObject], null!];
        Test(data);
    }

    [Test]
    public void Deserialize_Throws_On_Null_Receipt()
    {
        ReceiptsMessageSerializer serializer = new(MainnetSpecProvider.Instance);
        byte[] serialized = Bytes.FromHexString("c2c1c0");

        RlpReaderException? exception = Assert.Throws<RlpReaderException>(() => serializer.Deserialize(serialized));
        Assert.That(exception?.Message, Is.EqualTo("Unexpected null array element at index 0"));
    }

    private static IEnumerable<TestCaseData> EmptyResponses()
    {
        yield return new TestCaseData(RlpTestHelper.OfEmptyList).SetArgDisplayNames("empty list");
    }

    [TestCaseSource(nameof(EmptyResponses))]
    public void Deserialize_empty_is_usable_after_an_earlier_one_is_disposed(byte[] bytes)
    {
        ReceiptsMessageSerializer serializer = new(MainnetSpecProvider.Instance);
        ReceiptsMessage first = serializer.Deserialize(bytes);
        first.Dispose();

        using ReceiptsMessage second = serializer.Deserialize(bytes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(second.TxReceipts.ToArray(), Is.Empty);
        }
    }

    [Test]
    public void Deserialize_rejects_no_bytes()
    {
        ReceiptsMessageSerializer serializer = new(MainnetSpecProvider.Instance);

        Assert.Throws(Is.InstanceOf<RlpReaderException>(), () => serializer.Deserialize([]));
    }

    [TestCase("f90102817f", true, TestName = "Deserialize_old_form_bloom_with_its_header")]
    [TestCase("f90103817f", false, TestName = "Deserialize_rejects_old_form_bloom_with_wrong_length")]
    [TestCase("f90102817e", false, TestName = "Deserialize_rejects_old_form_bloom_with_wrong_last_header_byte")]
    [TestCase("f90102807f", false, TestName = "Deserialize_rejects_old_form_bloom_with_wrong_inner_prefix")]
    public void Deserialize_checks_the_old_form_bloom_header(string bloomHeader, bool isValid)
    {
        // [[[status, gasUsed, bloom, logs]]] with the bloom in the old sequence form some nodes send.
        byte[] bloomBytes = Enumerable.Repeat((byte)1, Bloom.ByteLength).ToArray();
        string receipt = "f90108" + "01" + "01" + bloomHeader + bloomBytes.ToHexString() + "c0";
        byte[] bytes = Bytes.FromHexString("f9010e" + "f9010b" + receipt);
        ReceiptsMessageSerializer serializer = new(MainnetSpecProvider.Instance);

        if (isValid)
        {
            using ReceiptsMessage message = serializer.Deserialize(bytes);
            Assert.That(message.TxReceipts[0]![0].Bloom, Is.EqualTo(new Bloom(bloomBytes)));
        }
        else
        {
            Assert.Throws(Is.InstanceOf<RlpReaderException>(), () => serializer.Deserialize(bytes));
        }
    }

    [Test]
    public void Deserialize_non_empty_but_bytebuffer_starts_with_empty()
    {
        TxReceipt[][] data = [[Build.A.Receipt.WithAllFieldsFilled.TestObject, Build.A.Receipt.WithAllFieldsFilled.WithBlockNumber(0).TestObject], [Build.A.Receipt.WithAllFieldsFilled.TestObject, Build.A.Receipt.WithAllFieldsFilled.TestObject]];
        using ReceiptsMessage message = new(data.ToPooledList<TxReceipt[]?>());
        ReceiptsMessageSerializer serializer = new(MainnetSpecProvider.Instance);

        using DisposableByteBuffer buffer = Unpooled.Buffer(serializer.GetLength(message) + 1).AsDisposable();
        buffer.WriteByte(RlpTestHelper.OfEmptyList[0]);
        buffer.ReadByte();

        serializer.Serialize(buffer, message);
        using ReceiptsMessage deserialized = serializer.Deserialize(buffer);

        Assert.That(deserialized.TxReceipts.Count, Is.EqualTo(data.Length));
    }

    [Test]
    public void Roundtrip_mainnet_sample()
    {
        byte[] bytes = Bytes.FromHexString("f9012ef9012bf90128a08ccc6709a5df7acef07f97c5681356b6c37cfac15b554aff68e986f57116df2e825208b9010000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000c0");
        ReceiptsMessageSerializer serializer = new(MainnetSpecProvider.Instance);
        using ReceiptsMessage message = serializer.Deserialize(bytes);
        byte[] serialized = serializer.SerializeToArray(message);
        Assert.That(serialized, Is.EqualTo(bytes));
    }

    [Test]
    public void Roundtrip_one_receipt_with_accessList()
    {
        TxReceipt[][] data = [[Build.A.Receipt.WithAllFieldsFilled.WithTxType(TxType.AccessList).TestObject]];
        Test(data);
    }

    [Test]
    public void Roundtrip_with_both_txTypes_of_receipt()
    {
        TxReceipt[][] data = [[Build.A.Receipt.WithAllFieldsFilled.TestObject, Build.A.Receipt.WithAllFieldsFilled.WithBlockNumber(0).WithTxType(TxType.AccessList).TestObject], [Build.A.Receipt.WithAllFieldsFilled.WithTxType(TxType.AccessList).TestObject, Build.A.Receipt.WithAllFieldsFilled.TestObject]];
        Test(data);
    }

    [Test]
    public void Deserialize_Throws_On_TooMany_Receipts_In_A_Block()
    {
        byte[] serialized = SerializeSingleBlock(BlockBodyDecoder.TransactionsCountLimit.Limit + 1);
        ReceiptsMessageSerializer serializer = new(MainnetSpecProvider.Instance);

        Assert.Throws<RlpLimitException>(() => serializer.Deserialize(serialized));
    }

    [Test]
    public void Deserialize_Allows_More_Receipts_In_A_Block_Than_Hashes_Per_Request()
    {
        const int receiptCount = NethermindSyncLimits.MaxHashesFetch + 1;
        byte[] serialized = SerializeSingleBlock(receiptCount);
        ReceiptsMessageSerializer serializer = new(MainnetSpecProvider.Instance);

        using ReceiptsMessage deserialized = serializer.Deserialize(serialized);
        Assert.That(deserialized.TxReceipts[0]!.Length, Is.EqualTo(receiptCount));
    }

    private static byte[] SerializeSingleBlock(int receiptCount)
    {
        TxReceipt receipt = new() { StatusCode = 1, GasUsedTotal = 21_000, Bloom = Bloom.Empty, Logs = [] };
        using ReceiptsMessage message = new(new TxReceipt[][] { Enumerable.Repeat(receipt, receiptCount).ToArray() }.ToPooledList<TxReceipt[]?>());
        return new ReceiptsMessageSerializer(MainnetSpecProvider.Instance).SerializeToArray(message);
    }

    [Test]
    public void Deserialize_Allows_Receipt_Log_Count_Above_The_Former_Fixed_Limit()
    {
        TxReceipt receipt = Build.A.Receipt.WithAllFieldsFilled.TestObject;
        receipt.Logs = Enumerable.Repeat(Build.A.LogEntry.TestObject, FormerFixedLogsLimit + 1).ToArray();

        TxReceipt[][] txReceipts = [new[] { receipt }];
        using ReceiptsMessage message = new(txReceipts.ToPooledList<TxReceipt[]?>());
        ReceiptsMessageSerializer serializer = new(MainnetSpecProvider.Instance);

        byte[] serialized = serializer.SerializeToArray(message);
        using ReceiptsMessage deserialized = serializer.Deserialize(serialized);
        Assert.That(deserialized.TxReceipts[0]![0].Logs!.Length, Is.EqualTo(FormerFixedLogsLimit + 1));
    }

    [Test]
    public void Deserialize_Throws_On_A_Receipt_Log_Count_The_Message_Cannot_Hold()
    {
        // Hand-built rather than round-tripped: the point is a count no encoder would produce.
        byte[] serialized = WrapInSequence(WrapInSequence(ReceiptRlpBuilder.EncodeReceipt(ReceiptRlpBuilder.Repeat(ReceiptRlpBuilder.UnbackedLogCount))));
        ReceiptsMessageSerializer serializer = new(MainnetSpecProvider.Instance);

        Assert.Throws<RlpLimitException>(() => serializer.Deserialize(serialized));
    }

    private static byte[] WrapInSequence(byte[] inner)
    {
        byte[] bytes = new byte[Rlp.LengthOfSequence(inner.Length)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        writer.StartSequence(inner.Length);
        inner.CopyTo(bytes, writer.Length);
        return bytes;
    }
}
