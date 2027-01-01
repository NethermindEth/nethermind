// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.State.Proofs;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

[TestFixture]
public class BlockBodyDecoderTests
{
    [Test, NonParallelizable]
    public void Transaction_pool_use_matches_decoder_ownership(
        [Values("body", "unwrapped-body", "block")] string format,
        [Values] bool skipPooledTransactions)
    {
        BlockBody body = new([Build.A.Transaction.Signed().TestObject], []);
        BlockDecoder blockDecoder = new();
        byte[] bytes = format == "block"
            ? blockDecoder.Encode(new Block(Build.A.BlockHeader.TestObject, body))
            : BlockBodyDecoder.Instance.Encode(body);

        HashSet<Transaction> pooled = TransactionPoolTestHelper.Refill();

        RlpReader reader = new(bytes);
        RlpBehaviors behaviors = skipPooledTransactions ? RlpBehaviors.SkipPooledTransactions : RlpBehaviors.None;
        if (format == "unwrapped-body") reader = reader.EnterSequence(out _);
        BlockBody decoded = format switch
        {
            "block" => blockDecoder.DecodeGuardNotNull(ref reader, behaviors).Body,
            "body" => BlockBodyDecoder.Instance.DecodeGuardNotNull(ref reader, behaviors),
            _ => BlockBodyDecoder.Instance.DecodeUnwrapped(ref reader, usePooledTransactions: !skipPooledTransactions)
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded, Is.EqualTo(body).UsingBlockBodyComparer());
            Assert.That(pooled.Contains(decoded.Transactions[0]), Is.EqualTo(format is "body" or "unwrapped-body" && !skipPooledTransactions));
        }
    }

    [Test, NonParallelizable]
    public void Decode_failure_returns_owned_transactions(
        [Values("uncles", "withdrawals", "trailing", "transaction", "null-transaction")] string malformedField)
    {
        byte[] transactions = RlpTestHelper.EncodeSequence([Rlp.Encode(Build.A.Transaction.Signed().TestObject)]);
        byte[] bytes = malformedField switch
        {
            "transaction" => RlpTestHelper.EncodeSequence(RlpTestHelper.EncodeSequence([Rlp.Encode(Build.A.Transaction.Signed().TestObject), [0xc1, 0x80]]), RlpTestHelper.OfEmptyList),
            "null-transaction" => RlpTestHelper.EncodeSequence(RlpTestHelper.EncodeSequence([Rlp.Encode(Build.A.Transaction.Signed().TestObject), RlpTestHelper.OfEmptyList]), RlpTestHelper.OfEmptyList),
            "uncles" => RlpTestHelper.EncodeSequence(transactions, RlpTestHelper.OfEmptyByteArray),
            "withdrawals" => RlpTestHelper.EncodeSequence(transactions, RlpTestHelper.OfEmptyList, RlpTestHelper.OfEmptyByteArray),
            _ => RlpTestHelper.EncodeSequence(transactions, RlpTestHelper.OfEmptyList, RlpTestHelper.OfEmptyList, RlpTestHelper.OfEmptyByteArray)
        };
        HashSet<Transaction> pooled = TransactionPoolTestHelper.Refill();

        Assert.Throws<RlpReaderException>(() => DecodeMalformed(bytes));

        TransactionPoolTestHelper.AssertAllReturned(pooled);
    }

    private static void DecodeMalformed(byte[] bytes)
    {
        RlpReader reader = new(bytes);
        reader = reader.EnterSequence(out _);
        BlockBodyDecoder.Instance.DecodeUnwrapped(ref reader, usePooledTransactions: true);
    }

    [TestCaseSource(nameof(ValidBodies))]
    public void Roundtrip(BlockBody body)
    {
        int length = BlockBodyDecoder.Instance.GetLength(body, RlpBehaviors.None);
        byte[] bytes = new byte[length];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        BlockBodyDecoder.Instance.Encode(ref writer, body);
        RlpReader ctx = new(bytes);
        BlockBody decodedBody = BlockBodyDecoder.Instance.DecodeGuardNotNull(ref ctx);

        Assert.That(decodedBody, Is.EqualTo(body).UsingBlockBodyComparer());
    }

    [TestCaseSource(nameof(ValidBodies))]
    public void Decode_with_encoded_transactions_keeps_roots_and_hashes(BlockBody body)
    {
        BlockBody decoded = BlockBodyDecoder.Instance.DecodeWithEncodedTransactions(BlockBodyDecoder.Instance.Encode(body))!;
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(TxTrie.CalculateRoot(decoded.Transactions), Is.EqualTo(TxTrie.CalculateRoot(body.Transactions)));
                Assert.That(BlockBodyDecoder.Instance.Encode(new BlockBody([], decoded.Uncles, decoded.Withdrawals)),
                    Is.EqualTo(BlockBodyDecoder.Instance.Encode(new BlockBody([], body.Uncles, body.Withdrawals))));
                for (int i = 0; i < body.Transactions.Length; i++)
                {
                    Assert.That(decoded.Transactions[i].Type, Is.EqualTo(body.Transactions[i].Type));
                    Assert.That(decoded.Transactions[i].Hash, Is.EqualTo(body.Transactions[i].CalculateHash()));
                }
            }
        }
        finally
        {
            foreach (Transaction transaction in decoded.Transactions) TxDecoder.TxObjectPool.Return(transaction);
        }
    }

    [Test]
    public void Frame_root_matches_only_the_original_encoding()
    {
        Transaction frame = FrameTxTestFrames.FrameTx(FrameTxTestFrames.SelfVerify());
        byte[] bytes = BlockBodyDecoder.Instance.Encode(new BlockBody([frame], []));
        BlockBody body = BlockBodyDecoder.Instance.DecodeWithEncodedTransactions(bytes) ?? throw new AssertionException("Missing body");
        Transaction tx = body.Transactions.Single();
        try
        {
            FrameTxRootCache cache = tx.FrameRootCache ?? throw new AssertionException("Missing root");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cache.Matches(tx), Is.True);
                Assert.That(tx.Hash, Is.EqualTo(frame.CalculateHash()));
                Assert.That(TxTrie.CalculateRoot([tx]), Is.EqualTo(TxTrie.CalculateRoot([frame])));
            }
            Memory<byte> original = tx.PreHash;
            tx.SetPreHashMemoryNoLock(original[1..]);
            Assert.That(cache.Matches(tx), Is.False);
            tx.SetPreHashMemoryNoLock(original.ToArray());
            Assert.That(cache.Matches(tx), Is.False);
            frame.Nonce++;
            tx.SetPreHashMemoryNoLock(TxDecoder.Instance.Encode(frame, RlpBehaviors.SkipTypedWrapping));
            Assert.That(TxTrie.CalculateRoot([tx]), Is.EqualTo(TxTrie.CalculateRoot([frame])));
            tx.ClearPreHash();
            Assert.That(cache.Matches(tx), Is.False);
        }
        finally
        {
            TxDecoder.TxObjectPool.Return(tx);
        }
    }

    [TestCaseSource(nameof(ValidBodies))]
    public void Encoded_transactions_of_a_block_keep_their_hashes(BlockBody body)
    {
        Block block = new(Build.A.BlockHeader.TestObject, body);

        Transaction[] transactions = BlockBodyDecoder.DecodeEncodedTransactionsOfBlock(new BlockDecoder().Encode(block));

        try
        {
            Assert.That(transactions.Select(static tx => (tx.Type, tx.Hash)),
                Is.EqualTo(body.Transactions.Select(static tx => (tx.Type, tx.CalculateHash()))));
        }
        finally
        {
            foreach (Transaction transaction in transactions) TxDecoder.TxObjectPool.Return(transaction);
        }
    }

    [Test]
    public void Reads_the_gas_limit_of_each_transaction_type()
    {
        Transaction[] transactions =
        [
            Build.A.Transaction.WithType(TxType.Legacy).WithGasLimit(21_001).Signed().TestObject,
            Build.A.Transaction.WithType(TxType.AccessList).WithGasLimit(21_002).Signed().TestObject,
            Build.A.Transaction.WithType(TxType.EIP1559).WithGasLimit(21_003).Signed().TestObject,
            Build.A.Transaction.WithType(TxType.Blob).WithShardBlobTxTypeAndFields(isMempoolTx: false).WithGasLimit(21_004).Signed().TestObject,
            Build.A.Transaction.WithType(TxType.SetCode).WithAuthorizationCodeIfAuthorizationListTx().WithGasLimit(21_005).Signed().TestObject,
        ];
        Block block = Build.A.Block.WithTransactions(transactions).TestObject;

        Assert.That(BlockBodyDecoder.ReadTransactionGasLimits(new BlockDecoder().Encode(block), Eip8141Prototype.Instance),
            Is.EqualTo(transactions.Select(static tx => tx.GasLimit)));
    }

    [TestCase(263UL, 9_000UL + 70 * 64)]
    [TestCase(4_263UL, 9_000UL + 475 + 4_263)]
    public void Reads_the_full_gas_budget_of_a_frame_transaction(ulong execution, ulong expected)
    {
        Transaction frameTx = FrameTxTestFrames.FrameTx(
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, execution, UInt256.Zero, ReadOnlyMemory<byte>.Empty));
        Block block = Build.A.Block.WithTransactions(frameTx).TestObject;

        Assert.That(BlockBodyDecoder.ReadTransactionGasLimits(new BlockDecoder().Encode(block), Eip8141Prototype.Instance),
            Is.EqualTo(new[] { expected }));
    }

    [Test]
    public void Decode_with_encoded_transactions_returns_null_for_missing_body() =>
        Assert.That(BlockBodyDecoder.Instance.DecodeWithEncodedTransactions(RlpTestHelper.OfEmptyList), Is.Null);

    [Test, NonParallelizable]
    public void Decode_with_encoded_transactions_rejects_uncles_not_in_canonical_encoding()
    {
        // A trailing zero base fee decodes, but the header encoder leaves it out, so the uncles hash computed from the
        // decoded uncle does not cover these bytes.
        byte[] uncle = new HeaderDecoder().Encode(Build.A.BlockHeader.TestObject);
        RlpReader fields = new RlpReader(uncle).EnterSequence(out _);
        byte[] nonCanonicalUncle = RlpTestHelper.EncodeSequence(fields.ReadRaw(fields.Remaining).ToArray(), RlpTestHelper.OfEmptyByteArray);
        byte[] transaction = Rlp.Encode(Build.A.Transaction.Signed().TestObject);
        byte[] body = RlpTestHelper.EncodeSequence(RlpTestHelper.EncodeSequence([transaction]), RlpTestHelper.EncodeSequence([nonCanonicalUncle]));
        RlpReader reader = new(body);
        Assert.That(BlockBodyDecoder.Instance.Decode(ref reader, RlpBehaviors.SkipPooledTransactions)!.Uncles, Has.Length.EqualTo(1),
            "the full decode accepts the uncle, so this must assert the extra check");
        HashSet<Transaction> pooled = TransactionPoolTestHelper.Refill();

        Assert.Throws<RlpReaderException>(() => BlockBodyDecoder.Instance.DecodeWithEncodedTransactions(body));

        TransactionPoolTestHelper.AssertAllReturned(pooled);
    }

    [Test, NonParallelizable]
    public void Decode_with_encoded_transactions_failure_returns_owned_transactions(
        [Values("empty-envelope", "legacy-envelope", "wrapped-legacy", "null-transaction", "long-form-transactions", "uncles", "withdrawals",
            "withdrawal-amount", "trailing")] string malformedField)
    {
        byte[] transaction = Rlp.Encode(Build.A.Transaction.Signed().TestObject);
        byte[] transactions = RlpTestHelper.EncodeSequence([transaction]);
        byte[] bytes = malformedField switch
        {
            "empty-envelope" => BodyWithTransactions(transaction, RlpTestHelper.OfEmptyByteArray),
            "legacy-envelope" => BodyWithTransactions(transaction, [0x82, (byte)TxType.Legacy, 0xc0]),
            "wrapped-legacy" => BodyWithTransactions(transaction, Rlp.Encode(transaction)),
            "null-transaction" => BodyWithTransactions(transaction, RlpTestHelper.OfEmptyList),
            // The transaction root does not cover the list prefix, so only the canonical check rejects the long form.
            "long-form-transactions" => RlpTestHelper.EncodeSequence([0xf8, 0x00], RlpTestHelper.OfEmptyList),
            "uncles" => RlpTestHelper.EncodeSequence(transactions, RlpTestHelper.OfEmptyByteArray),
            "withdrawals" => RlpTestHelper.EncodeSequence(transactions, RlpTestHelper.OfEmptyList, RlpTestHelper.OfEmptyByteArray),
            "withdrawal-amount" => RlpTestHelper.EncodeSequence(transactions, RlpTestHelper.OfEmptyList,
                RlpTestHelper.EncodeSequence([WithdrawalWithLeadingZeroAmount()])),
            _ => RlpTestHelper.EncodeSequence(transactions, RlpTestHelper.OfEmptyList, RlpTestHelper.OfEmptyList, RlpTestHelper.OfEmptyByteArray)
        };
        HashSet<Transaction> pooled = TransactionPoolTestHelper.Refill();

        Assert.Throws<RlpReaderException>(() => BlockBodyDecoder.Instance.DecodeWithEncodedTransactions(bytes));

        TransactionPoolTestHelper.AssertAllReturned(pooled);

        static byte[] BodyWithTransactions(byte[] valid, byte[] malformed) =>
            RlpTestHelper.EncodeSequence(RlpTestHelper.EncodeSequence([valid, malformed]), RlpTestHelper.OfEmptyList);

        // The withdrawals root is computed from the decoded withdrawals, so only the canonical check rejects this form.
        static byte[] WithdrawalWithLeadingZeroAmount()
        {
            RlpReader fields = new RlpReader(new WithdrawalDecoder().Encode(Build.A.Withdrawal.WithAmount(1).TestObject)).EnterSequence(out _);
            byte[][] items = [fields.ReadEncodedItem().ToArray(), fields.ReadEncodedItem().ToArray(), fields.ReadEncodedItem().ToArray(), [0x82, 0x00, 0x01]];
            return RlpTestHelper.EncodeSequence(items);
        }
    }

    // check for RlpLimitException specifically, which should fire before decoding, so 0xC0 placeholders are fine here.
    // Tx bound at the default 1 GGas MaxBlockGas:
    // 1,000,000,000 / Eip8141Constants.IntrinsicGasCost (9,000) + 1 == 111,112 entries.
    [TestCase(111_113, 0, null, TestName = "transactions")]
    [TestCase(0, 3, null, TestName = "uncles")]
    [TestCase(0, 0, 64_001, TestName = "withdrawals")]
    public void Decode_count_over_limit_throws(int txCount, int uncleCount, int? withdrawalCount) =>
        Assert.Catch<RlpLimitException>(() => DecodeBody(BuildBodyStream(txCount, uncleCount, withdrawalCount)));

    // array of 0xC0's (interpreted as null) within the count limit
    [TestCase(111_112, 0, null, TestName = "transaction at count limit")]
    [TestCase(10, 0, null, TestName = "transaction")]
    [TestCase(0, 1, null, TestName = "uncle")]
    [TestCase(0, 0, 6, TestName = "withdrawal")]
    public void Decode_null_element_throws(int txCount, int uncleCount, int? withdrawalCount) =>
        Assert.Throws<RlpReaderException>(() => DecodeBody(BuildBodyStream(txCount, uncleCount, withdrawalCount)));

    private static IEnumerable<TestCaseData> ValidBodies()
    {
        yield return new TestCaseData(new BlockBody(
            [Build.A.Transaction.Signed().TestObject, Build.A.Transaction.Signed().TestObject], [])
        ).SetName("transactions");

        yield return new TestCaseData(new BlockBody(
            [], [Build.A.BlockHeader.TestObject, Build.A.BlockHeader.TestObject])
        ).SetName("uncles");

        yield return new TestCaseData(new BlockBody(
            [], [], [Build.A.Withdrawal.TestObject, Build.A.Withdrawal.TestObject])
        ).SetName("withdrawals");

        yield return new TestCaseData(new BlockBody(
            [Build.A.Transaction.Signed().TestObject, Build.A.Transaction.Signed().TestObject], [],
            [Build.A.Withdrawal.TestObject, Build.A.Withdrawal.TestObject])
        ).SetName("transactions + withdrawals");

        yield return new TestCaseData(new BlockBody(
            [Build.A.Transaction.WithType(TxType.EIP1559).Signed().TestObject, Build.A.Transaction.Signed().TestObject,
                Build.A.Transaction.WithType(TxType.AccessList).Signed().TestObject], [])
        ).SetName("typed transactions");
    }

    private static void DecodeBody(byte[] bytes)
    {
        RlpReader ctx = new(bytes);
        BlockBodyDecoder.Instance.DecodeUnwrapped(ref ctx, usePooledTransactions: false);
    }

    private static byte[] BuildBodyStream(int txCount, int uncleCount, int? withdrawalCount)
    {
        int totalLength = Rlp.LengthOfSequence(txCount)
                        + Rlp.LengthOfSequence(uncleCount)
                        + (withdrawalCount.HasValue ? Rlp.LengthOfSequence(withdrawalCount.Value) : 0);

        byte[] bytes = new byte[totalLength];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        WriteEmptyItems(ref writer, txCount);
        WriteEmptyItems(ref writer, uncleCount);
        if (withdrawalCount.HasValue)
            WriteEmptyItems(ref writer, withdrawalCount.Value);

        return bytes;

        static void WriteEmptyItems(ref RlpWriter writer, int count)
        {
            RlpSequence sequence = writer.StartSequence(count);
            for (int i = 0; i < count; i++)
                writer.WriteByte(Rlp.EmptyListByte); // empty-list placeholder (decodes as null)
            writer.EndSequence(sequence);
        }
    }
}

[NonParallelizable]
public class BlockTransactionCountLimitTests
{
    private ulong _maxBlockGas;

    [SetUp]
    public void RecordBlockGas() => _maxBlockGas = RlpLimit.MaxBlockGas;

    [TearDown]
    public void RestoreBlockGas() => RlpLimit.InitMaxBlockGas(_maxBlockGas);

    [TestCase(1_000_000_000ul, 111_112)]
    [TestCase(20_000_000_000_000ul, int.MaxValue - 3)]
    [TestCase(ulong.MaxValue, int.MaxValue - 3)]
    public void Transaction_count_limit_derives_from_the_block_gas_ceiling(ulong maxBlockGas, int expectedLimit)
    {
        RlpLimit.InitMaxBlockGas(maxBlockGas);

        Assert.That(BlockBodyDecoder.TransactionsCountLimit.Limit, Is.EqualTo(expectedLimit));
    }

    [Test]
    public void Small_body_decodes_under_a_block_gas_ceiling_above_the_int_range()
    {
        BlockBody body = new([Build.A.Transaction.Signed().TestObject], []);
        byte[] bytes = BlockBodyDecoder.Instance.Encode(body);
        RlpLimit.InitMaxBlockGas(20_000_000_000_000ul);

        RlpReader reader = new(bytes);
        BlockBody decoded = BlockBodyDecoder.Instance.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipPooledTransactions);

        Assert.That(decoded.Transactions, Has.Length.EqualTo(1));
    }
}
