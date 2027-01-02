// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using DotNetty.Buffers;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Crypto;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V62;

[TestFixture, Parallelizable(ParallelScope.All)]
public class TransactionsMessageSerializerTests
{
    [Test]
    public void Length_matches_the_wire_encoding([Values(TxType.Legacy, TxType.AccessList, TxType.EIP1559, TxType.SetCode)] TxType type)
    {
        TransactionsMessageSerializer serializer = new();
        Transaction transaction = Build.A.Transaction.WithType(type).WithAuthorizationCodeIfAuthorizationListTx().SignedAndResolved().TestObject;
        using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(2) { transaction, transaction });

        int length = serializer.GetLength(message);
        IByteBuffer buffer = Unpooled.Buffer();
        serializer.Serialize(buffer, message);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(length, Is.EqualTo(Rlp.LengthOfSequence(2 * MempoolTxDecoder.Instance.GetLength(transaction))));
            Assert.That(buffer.ReadableBytes, Is.EqualTo(length));
        }
    }

    [Test]
    public void Roundtrip_init()
    {
        TransactionsMessageSerializer serializer = new();
        Transaction transaction = new()
        {
            GasLimit = 10,
            GasPrice = 100,
            Data = new byte[] { 4, 5, 6 },
            Nonce = 1000,
            Signature = new Signature(1, 2, 27),
            To = null,
            Value = 10000
        };
        transaction.Hash = transaction.CalculateHash();
        transaction.SenderAddress = null;

        using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(2) { transaction, transaction });
        SerializerTester.Test(serializer, message, "e2d08203e8640a80822710830405061b0102d08203e8640a80822710830405061b0102");
    }

    [Test]
    public void Roundtrip_call()
    {
        TransactionsMessageSerializer serializer = new();
        Transaction transaction = new()
        {
            Data = new byte[] { 1, 2, 3 },
            GasLimit = 10,
            GasPrice = 100,
            Nonce = 1000,
            Signature = new Signature(1, 2, 27),
            To = TestItem.AddressA,
            Value = 10000
        };
        transaction.Hash = transaction.CalculateHash();
        transaction.SenderAddress = null;

        using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(2) { transaction, transaction });
        SerializerTester.Test(serializer, message, "f84ae48203e8640a94b7705ae4c6f81b66cdb323c65f4e8133690fc099822710830102031b0102e48203e8640a94b7705ae4c6f81b66cdb323c65f4e8133690fc099822710830102031b0102");
    }

    [Test]
    public void Can_handle_empty()
    {
        TransactionsMessageSerializer serializer = new();
        using TransactionsMessage message = new(ArrayPoolList<MempoolTransaction>.Empty());

        SerializerTester.Test(serializer, message, EthSerializerGoldens.EmptyListRlp);
    }

    [Test]
    public void To_string_empty()
    {
        using TransactionsMessage message = new(ArrayPoolList<MempoolTransaction>.Empty());
        using TransactionsMessage message2 = new(null!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(message.ToString(), Does.StartWith(nameof(TransactionsMessage)));
            Assert.That(message2.ToString(), Does.StartWith(nameof(TransactionsMessage)));
        }
    }

    [TestCaseSource(nameof(GetTransactionMessages))]
    public void Should_pass_roundtrip(TransactionsMessage transactionsMessage)
    {
        SerializerTester.Test(
            new TransactionsMessageSerializer(),
            transactionsMessage);
        transactionsMessage.Dispose();
    }

    [TestCaseSource(nameof(GetTransactionMessages))]
    public void Should_contain_network_form_tx_wrapper(TransactionsMessage transactionsMessage)
    {
        using DisposableByteBuffer buffer = PooledByteBufferAllocator.Default.Buffer(1024 * 130).AsDisposable();
        TransactionsMessageSerializer serializer = new();
        serializer.Serialize(buffer, transactionsMessage);
        transactionsMessage.Dispose();
        using TransactionsMessage deserializedMessage = serializer.Deserialize(buffer);
        foreach (MempoolTransaction tx in deserializedMessage.Transactions)
        {
            Assert.That(tx.NetworkWrapper, tx.SupportsBlobs ? Is.Not.Null : Is.Null);
        }
    }

    [TestCaseSource(nameof(OversizedItemCases))]
    public void Skips_an_oversized_item_instead_of_decoding_it(int maxTxSize, byte[] oversizedItem)
    {
        Transaction validTxBefore = SimpleSignedTx();
        Transaction validTxAfter = SimpleSignedTx(1);
        byte[] validTxBeforeBytes = MempoolTxDecoder.Instance.Encode(validTxBefore);
        byte[] validTxAfterBytes = MempoolTxDecoder.Instance.Encode(validTxAfter);
        using DisposableByteBuffer buffer = Unpooled.WrappedBuffer(EncodeAsSequence(validTxBeforeBytes, oversizedItem, validTxAfterBytes)).AsDisposable();

        TransactionsMessageSerializer serializer = new(new TxPoolConfig { MaxTxSize = maxTxSize });
        using TransactionsMessage deserialized = serializer.Deserialize(buffer);

        Assert.That(deserialized.Transactions.Count, Is.EqualTo(2), "only the two well-formed txs should survive");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deserialized.Transactions[0].Hash, Is.EqualTo(validTxBefore.Hash), "the tx before the skip should decode unaffected");
            Assert.That(deserialized.Transactions[1].Hash, Is.EqualTo(validTxAfter.Hash), "cursor should have resynchronised on the tx after the skip");
            Assert.That(deserialized.SkippedCount, Is.EqualTo(1), "the oversized item should be counted as skipped");
        }
    }

    [Test]
    public void Keeps_a_typed_tx_whose_size_is_exactly_the_configured_max()
    {
        Transaction typedTx = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithTo(TestItem.AddressA)
            .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
            .TestObject;
        (int _, int contentLength) = RlpTestHelper.PrefixAndContentLength(MempoolTxDecoder.Instance.Encode(typedTx));

        TransactionsMessageSerializer serializer = new(new TxPoolConfig { MaxTxSize = contentLength });
        using TransactionsMessage message = new(new MempoolTransaction[] { typedTx }.ToPooledList());
        using DisposableByteBuffer buffer = PooledByteBufferAllocator.Default.Buffer(1024).AsDisposable();
        serializer.Serialize(buffer, message);
        using TransactionsMessage deserialized = serializer.Deserialize(buffer);

        Assert.That(deserialized.Transactions.Count, Is.EqualTo(1), "a tx exactly at the cap must be kept, not skipped");
    }

    [Test]
    public void Never_skips_a_blob_tx_even_when_its_size_exceeds_the_cap()
    {
        // A blob tx's mempool-form sidecar is far above this cap, but eth/68 forbids broadcasting one and a
        // pooled one is already policed by announced size and ValidateSizeAndType, so this guard must not skip it.
        MempoolTransaction blobTx = Build.A.Transaction
            .WithTo(TestItem.AddressA)
            .WithShardBlobTxTypeAndFields(1)
            .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
            .MempoolTestObject;
        TransactionsMessageSerializer serializer = new(new TxPoolConfig { MaxTxSize = 500 });

        using TransactionsMessage message = new(new[] { blobTx }.ToPooledList());
        using DisposableByteBuffer buffer = PooledByteBufferAllocator.Default.Buffer(1024 * 130).AsDisposable();
        serializer.Serialize(buffer, message);
        using TransactionsMessage deserialized = serializer.Deserialize(buffer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deserialized.Transactions.Count, Is.EqualTo(1));
            Assert.That(deserialized.SkippedCount, Is.EqualTo(0));
        }
    }

    // Each prefix declares 55 content bytes the buffer does not carry: 0xb7 as a byte string, 0xf7 as a
    // sequence. A cap below the short-form maximum would let the byte string reach the type-byte peek and the
    // sequence reach the unchecked skip, both of which run past the end of the buffer - letting the sender pick
    // the exception an unguarded decode would have raised as an RLP error.
    [TestCase((byte)0xb7, TestName = "A truncated short-form byte string under a tiny cap still fails as an RLP error")]
    [TestCase((byte)0xf7, TestName = "A truncated short-form sequence under a tiny cap still fails as an RLP error")]
    public void A_size_limit_below_the_rlp_short_form_maximum_does_not_change_how_a_truncated_item_fails(byte itemPrefix)
    {
        using DisposableByteBuffer buffer = Unpooled.WrappedBuffer(EncodeAsSequence(new[] { itemPrefix })).AsDisposable();
        TransactionsMessageSerializer serializer = new(new TxPoolConfig { MaxTxSize = 10 });

        Assert.That(() => serializer.Deserialize(buffer).Dispose(), Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void Null_config_keeps_every_transaction_regardless_of_size()
    {
        List<MempoolTransaction> transactions = GetTransactions().ElementAt(1).ToList();
        using TransactionsMessage message = new(transactions.ToPooledList());
        TransactionsMessageSerializer serializer = new();

        using DisposableByteBuffer buffer = PooledByteBufferAllocator.Default.Buffer(1024 * 130).AsDisposable();
        serializer.Serialize(buffer, message);
        using TransactionsMessage deserialized = serializer.Deserialize(buffer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deserialized.Transactions.Count, Is.EqualTo(transactions.Count));
            Assert.That(deserialized.SkippedCount, Is.EqualTo(0));
        }
    }

    [Test]
    public void Skips_the_transactions_a_known_filter_settles_and_never_offers_it_a_blob_transaction()
    {
        List<MempoolTransaction> sent =
        [
            .. GetTransactions().ElementAt(1),
            Build.A.Transaction
                .WithType(TxType.SetCode)
                .WithAuthorizationCodeIfAuthorizationListTx()
                .WithTo(TestItem.AddressA)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject,
            // Above the decoder's 32 KB threshold for deferring the hash.
            Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithData(new byte[40_000])
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject,
        ];
        Transaction[] hashable = sent.Select(static tx => tx.Transaction).Where(static tx => !tx.SupportsBlobs).ToArray();
        RecordingKnownFilter filter = new([hashable[0].Hash!, hashable[2].Hash!]);
        using TransactionsMessage message = new(sent.ToPooledList());
        TransactionsMessageSerializer serializer = new();
        using DisposableByteBuffer buffer = PooledByteBufferAllocator.Default.Buffer(1024 * 130).AsDisposable();
        serializer.Serialize(buffer, message);
        buffer.MarkReaderIndex();

        TransactionsMessage filtered;
        using (TransactionsMessageSerializer.SkipKnown(filter))
        {
            filtered = serializer.Deserialize(buffer);
        }
        buffer.ResetReaderIndex();
        using TransactionsMessage unfiltered = serializer.Deserialize(buffer);

        using (filtered)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(filter.Offered, Is.EqualTo(hashable.Select(static tx => (tx.Hash!.ValueHash256, tx.Type, tx.GetLength()))), "every non-blob tx is offered once, by its real hash and network shape");
            Assert.That(filtered.Transactions.Select(static tx => tx.Hash),
                Is.EqualTo(sent.Where(tx => !filter.Known.Contains(tx.Hash!)).Select(static tx => tx.Hash)), "settled txs are skipped, the rest keep their hash");
            Assert.That(unfiltered.Transactions.Count, Is.EqualTo(sent.Count), "the filter applies only inside its scope");
        }
    }

    [Test]
    public void Only_the_frame_gate_defers_hashes_of_supported_frames()
    {
        Transaction frame = FrameTxTestFrames.FrameTx(FrameTxTestFrames.SelfVerify(), FrameTxTestFrames.Execution());
        FrameTxHash.SetHashes(frame);
        byte[] encoded = EncodeAsSequence(MempoolTxDecoder.Instance.Encode(frame));
        TransactionsMessageSerializer serializer = new();

        using (TransactionsMessageSerializer.SkipUnsupportedFrameTransactions(new FrameGate(isSupported: true)))
        using (TransactionsMessage gated = serializer.Deserialize(encoded))
        using (Assert.EnterMultipleScope())
        {
            Assert.That(gated.Transactions.Single().Hash, Is.Null);
            Assert.That(gated.Transactions.Single().Transaction.FullHash, Is.Null);
        }

        using TransactionsMessage direct = serializer.Deserialize(encoded);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(direct.Transactions.Single().Hash, Is.EqualTo(frame.Hash));
            Assert.That(direct.Transactions.Single().Transaction.FullHash, Is.EqualTo(frame.FullHash));
        }
    }

    [TestCaseSource(nameof(UndecodableFrameItemCases))]
    public void Skips_an_unsupported_frame_item_instead_of_decoding_it(byte[] frameItem)
    {
        Transaction before = SimpleSignedTx();
        Transaction after = SimpleSignedTx(1);
        byte[] encoded = EncodeAsSequence(MempoolTxDecoder.Instance.Encode(before), frameItem, frameItem, MempoolTxDecoder.Instance.Encode(after));
        TransactionsMessageSerializer serializer = new();
        FrameGate unsupported = new(isSupported: false);
        FrameGate supported = new(isSupported: true);

        TransactionsMessage filtered;
        using (TransactionsMessageSerializer.SkipUnsupportedFrameTransactions(unsupported))
        {
            filtered = serializer.Deserialize(encoded);
        }

        using (filtered)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(filtered.Transactions.Select(static tx => tx.Hash), Is.EqualTo(new[] { before.Hash, after.Hash }));
            Assert.That(filtered.SkippedCount, Is.EqualTo(0), "only oversized items are counted here");
            Assert.That(unsupported.Reported, Is.EqualTo(2));
            Assert.That(unsupported.Resolved, Is.EqualTo(1), "the gate is resolved once per message");
            Assert.That(() => serializer.Deserialize(encoded).Dispose(), Throws.InstanceOf<RlpReaderException>(), "the gate applies only inside its scope");
            Assert.That(() =>
            {
                using (TransactionsMessageSerializer.SkipUnsupportedFrameTransactions(supported))
                {
                    serializer.Deserialize(encoded).Dispose();
                }
            }, Throws.InstanceOf<RlpReaderException>(), "a supported frame item is decoded");
        }
    }

    private static IEnumerable<TestCaseData> UndecodableFrameItemCases()
    {
        yield return new TestCaseData(new byte[] { (byte)TxType.FrameTx }).SetName("Skips_an_unsupported_frame_item_that_is_only_a_type_byte");
        yield return new TestCaseData(new byte[] { 0x82, (byte)TxType.FrameTx, 0xff }).SetName("Skips_an_unsupported_short_frame_item");
        yield return new TestCaseData(EncodeOversizedTypedItem(500, (byte)TxType.FrameTx)).SetName("Skips_an_unsupported_long_frame_item");
    }

    [TestCase(new byte[] { 0x80 }, TestName = "An empty item still fails as an RLP error behind the frame gate")]
    [TestCase(new byte[] { 0xb7, (byte)TxType.FrameTx }, TestName = "A truncated frame item still fails as an RLP error behind the frame gate")]
    [TestCase(new byte[] { 0xb9, 0xff }, TestName = "A truncated length still fails as an RLP error behind the frame gate")]
    public void Frame_gate_does_not_change_how_a_malformed_item_fails(byte[] item)
    {
        FrameGate gate = new(isSupported: false);
        byte[] encoded = EncodeAsSequence(item);

        using (TransactionsMessageSerializer.SkipUnsupportedFrameTransactions(gate))
        {
            Assert.That(() => new TransactionsMessageSerializer().Deserialize(encoded).Dispose(), Throws.InstanceOf<RlpReaderException>());
        }
        Assert.That(gate.Reported, Is.EqualTo(0));
    }

    private sealed class FrameGate(bool isSupported) : IFrameTransactionGate
    {
        public int Resolved { get; private set; }
        public int Reported { get; private set; }

        public bool AreFrameTransactionsSupported()
        {
            Resolved++;
            return isSupported;
        }

        public void ReportUnsupportedFrameTransaction() => Reported++;
    }

    private sealed class RecordingKnownFilter(HashSet<ValueHash256> known) : IKnownTransactionFilter
    {
        public HashSet<ValueHash256> Known => known;
        public List<(ValueHash256 Hash, TxType Type, int Size)> Offered { get; } = [];

        public bool TrySettleKnown(in ValueHash256 hash, TxType type, int size)
        {
            Offered.Add((hash, type, size));
            return known.Contains(hash);
        }
    }

    internal static Transaction SimpleSignedTx(ulong nonce = 0) =>
        Build.A.Transaction
            .WithNonce(nonce)
            .WithTo(TestItem.AddressA)
            .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
            .TestObject;

    /// <summary>
    /// Builds a well-formed RLP long-form byte string (prefix 0xb9, a 2-byte length) declaring
    /// <paramref name="contentLength"/> content bytes: <paramref name="typeByte"/> followed by 0xff, which is
    /// not a valid start of the nested RLP structure a real decode would expect next - so attempting to decode
    /// this item throws, distinguishing a test that skipped it from one that decoded it and happened to succeed.
    /// </summary>
    internal static byte[] EncodeOversizedTypedItem(int contentLength, byte typeByte)
    {
        byte[] item = new byte[3 + contentLength];
        item[0] = 0xb9;
        item[1] = (byte)(contentLength >> 8);
        item[2] = (byte)contentLength;
        item[3] = typeByte;
        item[4] = 0xff;
        return item;
    }

    /// <summary>
    /// Builds a well-formed RLP long-form sequence (prefix 0xf9, a 2-byte length) declaring
    /// <paramref name="contentLength"/> content bytes starting with 0xff, which is not a valid start of a
    /// legacy transaction's field list - so attempting to decode this item throws, distinguishing a test that
    /// skipped it from one that decoded it and happened to succeed. Its total on-wire size - the measure the
    /// guard applies to a sequence item - is three bytes beyond <paramref name="contentLength"/>.
    /// </summary>
    private static byte[] EncodeOversizedSequenceItem(int contentLength)
    {
        byte[] item = new byte[3 + contentLength];
        item[0] = 0xf9;
        item[1] = (byte)(contentLength >> 8);
        item[2] = (byte)contentLength;
        item[3] = 0xff;
        return item;
    }

    private static IEnumerable<TestCaseData> OversizedItemCases()
    {
        const int maxTxSize = 500;

        yield return new TestCaseData(maxTxSize, EncodeOversizedTypedItem(maxTxSize + 1, (byte)TxType.EIP1559))
            .SetName("Skips a typed item whose content length exceeds the cap");
        // A sequence item is measured the way SizeTxFilter measures a decoded legacy tx, prefix included, so
        // content exactly at the cap is already over it.
        yield return new TestCaseData(maxTxSize, EncodeOversizedSequenceItem(maxTxSize))
            .SetName("Skips a sequence item its RLP prefix pushes over the cap");
    }

    /// <summary>Concatenates already-encoded RLP items behind a single outer sequence (list) prefix.</summary>
    internal static byte[] EncodeAsSequence(params byte[][] items)
    {
        int contentLength = 0;
        foreach (byte[] item in items) contentLength += item.Length;

        byte[] result = new byte[Rlp.LengthOfSequence(contentLength)];
        int prefixLength = result.Length - contentLength;
        if (prefixLength == 1)
        {
            result[0] = (byte)(0xc0 + contentLength);
        }
        else
        {
            int lengthOfLength = prefixLength - 1;
            result[0] = (byte)(0xf7 + lengthOfLength);
            int remaining = contentLength;
            for (int i = lengthOfLength; i >= 1; i--)
            {
                result[i] = (byte)remaining;
                remaining >>= 8;
            }
        }

        int offset = prefixLength;
        foreach (byte[] item in items)
        {
            item.CopyTo(result, offset);
            offset += item.Length;
        }
        return result;
    }

    private static IEnumerable<TransactionsMessage> GetTransactionMessages() =>
        GetTransactions().Select(static txs => new TransactionsMessage(txs.ToPooledList(3)));

    public static IEnumerable<IEnumerable<MempoolTransaction>> GetTransactions()
    {
        // simple transaction
        yield return new List<MempoolTransaction>
        {
            Build.A.Transaction
                .WithTo(TestItem.AddressA)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject
        };

        yield return new List<MempoolTransaction>
        {
            Build.A.Transaction
                .WithType(TxType.Legacy)
                .WithTo(TestItem.AddressA)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject,
            Build.A.Transaction
                .WithTo(TestItem.AddressA)
                .WithShardBlobTxTypeAndFields(1)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject,
            Build.A.Transaction
                .WithType(TxType.AccessList)
                .WithTo(TestItem.AddressA)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject,
            Build.A.Transaction
                .WithTo(TestItem.AddressA)
                .WithShardBlobTxTypeAndFields(2)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject,
            Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithTo(TestItem.AddressA)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject,
            Build.A.Transaction
                .WithTo(TestItem.AddressA)
                .WithShardBlobTxTypeAndFields(3)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject,
            Build.A.Transaction
                .WithType(TxType.EIP1559)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject,
        };

        // several shard blob transactions
        yield return new List<MempoolTransaction>
        {
            Build.A.Transaction
                .WithTo(TestItem.AddressA)
                .WithShardBlobTxTypeAndFields(1)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject,
            Build.A.Transaction
                .WithTo(TestItem.AddressA)
                .WithShardBlobTxTypeAndFields(2)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Sepolia), TestItem.PrivateKeyA)
                .MempoolTestObject
        };
    }
}

// These tests read pooled objects back from the process-wide TxDecoder.TxObjectPool and blob buffer pool, where any
// concurrent decode can rent them. Neither a method-level [NonParallelizable] on a parameterized test (nunit/nunit#3371)
// nor a [NonParallelizable] fixture nested in a [Parallelizable(ParallelScope.All)] class keeps other fixtures away;
// a top-level [NonParallelizable] fixture does.
[TestFixture, NonParallelizable]
public class TransactionsMessageSerializerProcessWidePoolTests
{
    public enum BlobReturnMode { Retained, Returned, MalformedList, MalformedWrapper, MalformedClaim }

    [Test]
    public void Blob_buffers_are_reused_only_after_returning_the_transaction(
        [Values(131071, 131072, 131073)] int blobSize, [Values] BlobReturnMode returnMode)
    {
        TransactionsMessageSerializer serializer = new();
        byte[] blob = new byte[blobSize];
        Array.Fill(blob, (byte)0x11);
        Transaction sourceTx = Build.A.Transaction.WithType(TxType.Blob)
            .WithMaxFeePerBlobGas(1).WithBlobVersionedHashes(1).TestObject;
        sourceTx.Signature = new Signature(1, 2, 27);
        MempoolTransaction source = new(sourceTx, new ShardBlobNetworkWrapper([blob], [], [], ProofVersion.V0));
        using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(1) { source });
        using DisposableByteBuffer buffer = Unpooled.Buffer().AsDisposable();
        serializer.Serialize(buffer, message);
        using TransactionsMessage first = serializer.Deserialize(buffer);
        MempoolTransaction tx = first.Transactions[0];
        byte[] original = tx.NetworkWrapper!.Blobs[0];
        first.Dispose();
        if (returnMode != BlobReturnMode.Retained) ReturnToPools(tx);
        if (returnMode == BlobReturnMode.MalformedList)
        {
            buffer.Clear();
            buffer.WriteBytes(RlpTestHelper.EncodeSequence(MempoolTxDecoder.Instance.Encode(source), RlpTestHelper.OfEmptyList));
            Assert.That(() => serializer.Deserialize(buffer), Throws.TypeOf<RlpReaderException>());
        }
        if (returnMode == BlobReturnMode.MalformedWrapper)
        {
            buffer.Clear();
            serializer.Serialize(buffer, message);
            // Replace the empty commitments list with a byte string, after the blob was decoded.
            buffer.SetByte(buffer.WriterIndex - 2, 0x80);
            Assert.That(() => serializer.Deserialize(buffer), Throws.TypeOf<RlpReaderException>());
        }
        if (returnMode == BlobReturnMode.MalformedClaim)
        {
            Transaction frame = FrameTxTestFrames.FrameTx(FrameTxTestFrames.Secp256k1Proof(Address.Zero));
            frame.BlobVersionedHashes = sourceTx.BlobVersionedHashes;
            buffer.Clear();
            buffer.WriteBytes(RlpTestHelper.EncodeSequence(MempoolTxDecoder.Instance.Encode(new MempoolTransaction(frame, source.NetworkWrapper))));
            Assert.That(() => serializer.Deserialize(buffer), Throws.TypeOf<RlpReaderException>().With.Message.EqualTo(FrameTxValidation.ProofFrameZeroKey));
        }

        Array.Fill(blob, (byte)0x22);
        buffer.Clear();
        serializer.Serialize(buffer, message);
        using TransactionsMessage second = serializer.Deserialize(buffer);
        byte[] next = second.Transactions[0].NetworkWrapper!.Blobs[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(next.Length, Is.EqualTo(blobSize));
            Assert.That(next, Is.All.EqualTo(0x22));
            Assert.That(ReferenceEquals(next, original), Is.EqualTo(returnMode != BlobReturnMode.Retained && blobSize == 131072));
            if (returnMode == BlobReturnMode.Retained) Assert.That(original, Is.All.EqualTo(0x11));
        }
        if (returnMode == BlobReturnMode.Retained) ReturnToPools(tx);
        ReturnToPools(second.Transactions[0]);
    }

    [Test]
    public void Unsubmitted_blob_transaction_gives_its_buffers_back()
    {
        TransactionsMessageSerializer serializer = new();
        Transaction sourceTx = Build.A.Transaction.WithType(TxType.Blob)
            .WithMaxFeePerBlobGas(1).WithBlobVersionedHashes(1).TestObject;
        sourceTx.Signature = new Signature(1, 2, 27);
        MempoolTransaction source = new(sourceTx, new ShardBlobNetworkWrapper([new byte[131072]], [], [], ProofVersion.V0));
        using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(1) { source });
        using DisposableByteBuffer buffer = Unpooled.Buffer().AsDisposable();
        serializer.Serialize(buffer, message);
        using TransactionsMessage first = serializer.Deserialize(buffer);
        MempoolTransaction tx = first.Transactions[0];
        byte[] original = tx.NetworkWrapper!.Blobs[0];

        UnsubmittedTransactions.Return([tx]);

        buffer.Clear();
        serializer.Serialize(buffer, message);
        using TransactionsMessage second = serializer.Deserialize(buffer);
        Assert.That(second.Transactions[0].NetworkWrapper!.Blobs[0], Is.SameAs(original));
        ReturnToPools(second.Transactions[0]);
    }

    /// <summary>Reaches the handler's return of transactions it never submits, as a cancelled or refused batch does.</summary>
    private abstract class UnsubmittedTransactions() : Eth62ProtocolHandler(null!, null!, null!, null!, null!, null!, null!, null!)
    {
        public static void Return(ReadOnlySpan<MempoolTransaction> transactions) => ReturnUnsubmittedTransactions(transactions);
    }

    private static void ReturnToPools(MempoolTransaction tx)
    {
        tx.NetworkWrapper?.ReturnPooledBuffers();
        TxDecoder.TxObjectPool.Return(tx.Transaction);
    }

    // A valid signed legacy transaction followed by a null transaction.
    [TestCase("d2d08203e8640a80822710830405061b0102c0", TestName = "Malformed_list_returns_previously_decoded_transaction")]
    // A list of one valid signed legacy transaction followed by a byte the message does not take.
    [TestCase("d1d08203e8640a80822710830405061b010200", TestName = "Trailing_byte_returns_previously_decoded_transaction")]
    public void Rejected_list_returns_previously_decoded_transaction(string payload)
    {
        TransactionsMessageSerializer serializer = new();
        using DisposableByteBuffer buffer = Unpooled.WrappedBuffer(Bytes.FromHexString(payload)).AsDisposable();
        Transaction reusable = TxDecoder.TxObjectPool.Get();
        TxDecoder.TxObjectPool.Return(reusable);

        Assert.That(() => serializer.Deserialize(buffer), Throws.TypeOf<RlpReaderException>());

        Transaction returned = TxDecoder.TxObjectPool.Get();
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(returned, Is.SameAs(reusable));
                Assert.That(returned.Signature, Is.Null);
                Assert.That(returned.Data.IsEmpty, Is.True);
                Assert.That(returned.Hash, Is.Null);
            }
        }
        finally
        {
            TxDecoder.TxObjectPool.Return(returned);
        }
    }
}
