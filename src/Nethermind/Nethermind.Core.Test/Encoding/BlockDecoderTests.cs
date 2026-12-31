// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

public class BlockDecoderTests
{
    private static readonly Block[] _scenarios = BuildScenarios();

    private static Block[] BuildScenarios()
    {
        Transaction[] transactions = new Transaction[100];
        for (uint i = 0; i < transactions.Length; i++)
        {
            transactions[i] = Build.A.Transaction
                .WithData([(byte)i])
                .WithNonce(i)
                .WithValue((UInt256)i)
                .Signed(new EthereumEcdsa(TestBlockchainIds.ChainId), TestItem.PrivateKeyA, true)
                .TestObject;
        }

        BlockHeader[] uncles = new BlockHeader[2];

        for (int i = 0; i < uncles.Length; i++)
        {
            uncles[i] = Build.A.BlockHeader
                .WithWithdrawalsRoot(i % 3 == 0 ? null : Keccak.Compute(i.ToString()))
                .TestObject;
        }

        return
        [
            Build.A.Block.WithNumber(1).TestObject,
            Build.A.Block
                .WithNumber(1)
                .WithTransactions(transactions)
                .WithUncles(Build.A.BlockHeader.TestObject)
                .WithMixHash(Keccak.EmptyTreeHash)
                .TestObject,
            Build.A.Block
                .WithNumber(1)
                .WithTransactions(transactions)
                .WithUncles(uncles)
                .WithWithdrawals(8)
                .WithMixHash(Keccak.EmptyTreeHash)
                .TestObject,
            Build.A.Block
                .WithNumber(1)
                .WithBaseFeePerGas(1)
                .WithTransactions(transactions)
                .WithUncles(uncles)
                .WithWithdrawals(8)
                .WithBlobGasUsed(0)
                .WithExcessBlobGas(0)
                .WithMixHash(Keccak.EmptyTreeHash)
                .TestObject,
            Build.A.Block
                .WithNumber(1)
                .WithBaseFeePerGas(1)
                .WithTransactions(transactions)
                .WithUncles(uncles)
                .WithWithdrawals(8)
                .WithBlobGasUsed(0xff)
                .WithExcessBlobGas(0xff)
                .WithMixHash(Keccak.EmptyTreeHash)
                .TestObject,
            Build.A.Block
                .WithNumber(1)
                .WithBaseFeePerGas(1)
                .WithTransactions(transactions)
                .WithUncles(uncles)
                .WithWithdrawals(8)
                .WithBlobGasUsed(ulong.MaxValue)
                .WithExcessBlobGas(ulong.MaxValue)
                .WithMixHash(Keccak.EmptyTreeHash)
                .TestObject,
            Build.A.Block.WithNumber(1)
                .WithBaseFeePerGas(1)
                .WithTransactions(transactions)
                .WithUncles(uncles)
                .WithWithdrawals(8)
                .WithBlobGasUsed(ulong.MaxValue)
                .WithExcessBlobGas(ulong.MaxValue)
                .WithMixHash(Keccak.EmptyTreeHash)
                .TestObject,
            // This scenario sets every optional tail field, with a distinct value per field. This makes the field comparisons discriminating.
            Build.A.Block.WithNumber(1)
                .WithBaseFeePerGas(3)
                .WithTransactions(transactions)
                .WithUncles(uncles)
                .WithWithdrawals(8)
                .WithBloom(new Bloom([Build.A.LogEntry.TestObject]))
                .WithBlobGasUsed(1)
                .WithExcessBlobGas(2)
                .WithParentBeaconBlockRoot(TestItem.KeccakA)
                .WithRequestsHash(TestItem.KeccakB)
                .WithBlockAccessListHash(TestItem.KeccakC)
                .WithSlotNumber(7)
                .WithMixHash(Keccak.EmptyTreeHash)
                .TestObject
        ];
    }

    private static IEnumerable<Block> BlockScenarios() => _scenarios;

    private static IEnumerable<Block> BlockScenariosWithTxs() =>
        _scenarios.Where(static b => b.Transactions.Length > 0);

    [Test]
    public void Can_do_roundtrip_null()
    {
        BlockDecoder decoder = new();
        byte[] result = decoder.Encode((Block?)null);
        Block? decoded = Rlp.Decode<Block>(result.AsSpan());
        Assert.That(decoded, Is.Null);
    }

    private readonly string regression5644 = "f902cff9025aa05297f2a4a699ba7d038a229a8eb7ab29d0073b37376ff0311f2bd9c608411830a01dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347940000000000000000000000000000000000000000a0fe77dd4ad7c2a3fa4c11868a00e4d728adcdfef8d2e3c13b256b06cbdbb02ec9a00d0abe08c162e4e0891e7a45a8107a98ae44ed47195c2d041fe574de40272df0a0056b23fbba480696b65fe5a59b8f2148a1299103c4f57df839233af2cf4ca2d2b90100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000182160c837a1200825208845c54648eb8613078366336393733363936653733366236390000000000000000000000000000f3ec96e458292ccea72a1e53e95f94c28051ab51880b7e03d933f7fa78c9692f635ae55ac3899c9c6999d33c758b5248a05894a3471282333bcd76067c5d391300a00000000000000000000000000000000000000000000000000000000000000000880000000000000000f86ff86d80843b9aca008252089422ea9f6b28db76a7162054c05ed812deb2f519cd8a152d02c7e14af6800000802da0f67424c67d9f91a87b5437db1bdaa05e29bd020ab474b2f67f7be163c9f650dda02f90ab34b44165d776ae04449b15210076d6a72abe2bda2903d4b87f0d1ce541c0";

    [Test]
    public void Can_do_roundtrip_regression()
    {
        BlockDecoder decoder = new();

        byte[] bytes = Bytes.FromHexString(regression5644);
        RlpReader ctx = new(bytes);
        Block? decoded = decoder.Decode(ref ctx);
        byte[] encoded = decoder.Encode(decoded);

        // An independent pyrlp decode of the fixed bytes produced the expected values.
        // Only this test decodes canonical wire. Only these asserts can find a self-canceling encode/decode error.
        Assert.That(decoded, Is.Not.Null);
        Assert.That(decoded!.Transactions, Has.Length.EqualTo(1));
        Transaction tx = decoded.Transactions[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(encoded.ToHexString(), Is.EqualTo(bytes.ToHexString()));
            Assert.That(decoded.Header.Number, Is.EqualTo(5644UL));
            Assert.That(decoded.Header.Difficulty, Is.EqualTo(UInt256.One));
            Assert.That(decoded.Header.Beneficiary, Is.EqualTo(Address.Zero));
            Assert.That(decoded.Header.GasLimit, Is.EqualTo(8_000_000UL));
            Assert.That(decoded.Header.GasUsed, Is.EqualTo(21_000UL));
            Assert.That(decoded.Header.Timestamp, Is.EqualTo(1549034638UL));
            Assert.That(decoded.Header.StateRoot, Is.EqualTo(new Hash256("0xfe77dd4ad7c2a3fa4c11868a00e4d728adcdfef8d2e3c13b256b06cbdbb02ec9")));
            Assert.That(tx.Nonce, Is.EqualTo(0UL));
            Assert.That(tx.GasPrice, Is.EqualTo((UInt256)1_000_000_000));
            Assert.That(tx.GasLimit, Is.EqualTo(21_000UL));
            Assert.That(tx.To, Is.EqualTo(new Address("0x22ea9f6b28db76a7162054c05ed812deb2f519cd")));
            Assert.That(tx.Value, Is.EqualTo(UInt256.Parse("100000000000000000000000")));
            Assert.That(decoded.Uncles, Is.Empty);
        }
    }

    [Test]
    public void Can_do_roundtrip_scenarios(
        [ValueSource(nameof(BlockScenarios))] Block block)
    {
        BlockDecoder decoder = new();
        byte[] encoded = decoder.Encode(block);
        RlpReader ctx = new(encoded);
        Block? decoded = decoder.Decode(ref ctx);
        byte[] encoded2 = decoder.Encode(decoded);

        // A re-encode comparison cannot find a decode error that the matching encode hides. The field
        // comparisons below can. A fully self-canceling encode/decode pair passes both; only a test
        // that decodes canonical wire, like Can_do_roundtrip_regression, can find that class.
        Assert.That(decoded, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded!.Transactions, Has.Length.EqualTo(block.Transactions.Length));
            Assert.That(decoded.Uncles, Has.Length.EqualTo(block.Uncles.Length));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(encoded2.ToHexString(), Is.EqualTo(encoded.ToHexString()));
            // The hash pins the embedded header bytes against the standalone header encoding. It cannot find decode errors.
            Assert.That(decoded.Hash, Is.EqualTo(block.Hash));

            BlockHeader actual = decoded.Header;
            BlockHeader expected = block.Header;
            Assert.That(actual.ParentHash, Is.EqualTo(expected.ParentHash));
            Assert.That(actual.UnclesHash, Is.EqualTo(expected.UnclesHash));
            Assert.That(actual.Beneficiary, Is.EqualTo(expected.Beneficiary));
            Assert.That(actual.StateRoot, Is.EqualTo(expected.StateRoot));
            Assert.That(actual.TxRoot, Is.EqualTo(expected.TxRoot));
            Assert.That(actual.ReceiptsRoot, Is.EqualTo(expected.ReceiptsRoot));
            Assert.That(actual.Bloom, Is.EqualTo(expected.Bloom));
            Assert.That(actual.Difficulty, Is.EqualTo(expected.Difficulty));
            Assert.That(actual.Number, Is.EqualTo(expected.Number));
            Assert.That(actual.GasLimit, Is.EqualTo(expected.GasLimit));
            Assert.That(actual.GasUsed, Is.EqualTo(expected.GasUsed));
            Assert.That(actual.Timestamp, Is.EqualTo(expected.Timestamp));
            Assert.That(actual.ExtraData, Is.EqualTo(expected.ExtraData));
            Assert.That(actual.Nonce, Is.EqualTo(expected.Nonce));
            Assert.That(actual.BaseFeePerGas, Is.EqualTo(expected.BaseFeePerGas));
            Assert.That(actual.WithdrawalsRoot, Is.EqualTo(expected.WithdrawalsRoot));
            Assert.That(actual.BlobGasUsed, Is.EqualTo(expected.BlobGasUsed));
            Assert.That(actual.ExcessBlobGas, Is.EqualTo(expected.ExcessBlobGas));
            Assert.That(actual.MixHash, Is.EqualTo(expected.MixHash));
            Assert.That(actual.ParentBeaconBlockRoot, Is.EqualTo(expected.ParentBeaconBlockRoot));
            Assert.That(actual.RequestsHash, Is.EqualTo(expected.RequestsHash));
            Assert.That(actual.BlockAccessListHash, Is.EqualTo(expected.BlockAccessListHash));
            Assert.That(actual.SlotNumber, Is.EqualTo(expected.SlotNumber));

            for (int i = 0; i < block.Transactions.Length; i++)
            {
                Assert.That(decoded.Transactions[i].Hash, Is.EqualTo(block.Transactions[i].Hash), $"transaction {i}");
            }

            for (int i = 0; i < block.Uncles.Length; i++)
            {
                Assert.That(decoded.Uncles[i].Hash, Is.EqualTo(block.Uncles[i].Hash), $"uncle {i}");
            }

            Assert.That(decoded.Withdrawals?.Length, Is.EqualTo(block.Withdrawals?.Length));
        }
    }

    [Test]
    public void Encode_with_pre_encoded_transactions_produces_same_rlp(
        [ValueSource(nameof(BlockScenariosWithTxs))] Block block)
    {
        byte[][] encodedTxs = new byte[block.Transactions.Length][];
        for (int i = 0; i < block.Transactions.Length; i++)
        {
            encodedTxs[i] = Rlp.Encode(block.Transactions[i], RlpBehaviors.SkipTypedWrapping);
        }

        BlockDecoder decoder = new();
        byte[] standard = decoder.Encode(block);

        Block blockWithEncoded = new(block.Header, block.Body) { EncodedTransactions = encodedTxs };
        byte[] fast = decoder.Encode(blockWithEncoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fast.ToHexString(), Is.EqualTo(standard.ToHexString()));
            Assert.That(decoder.GetLength(blockWithEncoded, RlpBehaviors.None), Is.EqualTo(standard.Length));
        }
    }

    [Test]
    public void Encode_to_array_pool_span_matches_encode(
        [ValueSource(nameof(BlockScenarios))] Block block, [Values] bool preEncodedTransactions)
    {
        BlockDecoder decoder = new();
        Block target = preEncodedTransactions
            ? new(block.Header, block.Body) { EncodedTransactions = block.Transactions.Select(static tx => Rlp.Encode(tx, RlpBehaviors.SkipTypedWrapping)).ToArray() }
            : block;

        using ArrayPoolSpan<byte> pooled = decoder.EncodeToArrayPoolSpan(target);

        Assert.That(((ReadOnlySpan<byte>)pooled).ToArray(), Is.EqualTo(decoder.Encode(target)));
    }

    [Test]
    public void Exclude_hashes_leaves_only_the_header_hash_unset()
    {
        Block block = Build.A.Block.WithNumber(1).WithUncles(Build.A.BlockHeader.TestObject)
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject).TestObject;
        BlockDecoder decoder = new();
        RlpReader ctx = new(decoder.Encode(block));

        Block decoded = decoder.Decode(ref ctx, RlpBehaviors.ExcludeHashes)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Header.Hash, Is.Null);
            Assert.That(decoded.Uncles[0].Hash, Is.EqualTo(block.Uncles[0].Hash));
            Assert.That(decoded.Transactions[0].Hash, Is.EqualTo(block.Transactions[0].Hash));
        }
    }

    [Test]
    public void Header_behaviors_reach_the_encoded_header()
    {
        // A zero base fee with no later header field is written only under Eip1559Header.
        Block block = Build.A.Block.WithNumber(1).WithBaseFeePerGas(0)
            .WithTransactions(Build.A.Transaction.WithNonce(1).Signed().TestObject, Build.A.Transaction.WithNonce(2).Signed().TestObject)
            .TestObject;
        BlockDecoder decoder = new();

        byte[] encoded = decoder.Encode(block, RlpBehaviors.Eip1559Header);
        using ArrayPoolSpan<byte> pooled = decoder.EncodeToArrayPoolSpan(block, RlpBehaviors.Eip1559Header);
        RlpReader ctx = new(encoded);
        Block decoded = decoder.Decode(ref ctx)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(encoded.Length, Is.EqualTo(decoder.GetLength(block, RlpBehaviors.Eip1559Header)));
            Assert.That(((ReadOnlySpan<byte>)pooled).ToArray(), Is.EqualTo(encoded));
            Assert.That(decoded.Header.Hash, Is.EqualTo(block.Header.CalculateHash(RlpBehaviors.Eip1559Header)));
            Assert.That(decoded.Transactions, Has.Length.EqualTo(2));
        }
    }

    [Test]
    public void Encode_with_pre_encoded_typed_transactions_produces_same_rlp()
    {
        Transaction[] transactions =
        [
            Build.A.Transaction.WithNonce(1).WithType(TxType.Legacy).Signed().TestObject,
            Build.A.Transaction.WithNonce(2).WithType(TxType.AccessList).Signed().TestObject,
            Build.A.Transaction.WithNonce(3).WithType(TxType.EIP1559).Signed().TestObject,
        ];

        Block block = Build.A.Block
            .WithNumber(1)
            .WithBaseFeePerGas(1)
            .WithTransactions(transactions)
            .WithWithdrawals(2)
            .WithBlobGasUsed(0)
            .WithExcessBlobGas(0)
            .WithMixHash(Keccak.EmptyTreeHash)
            .TestObject;

        byte[][] encodedTxs = new byte[transactions.Length][];
        for (int i = 0; i < transactions.Length; i++)
        {
            encodedTxs[i] = Rlp.Encode(transactions[i], RlpBehaviors.SkipTypedWrapping);
        }

        BlockDecoder decoder = new();
        byte[] standard = decoder.Encode(block);

        Block blockWithEncoded = new(block.Header, block.Body) { EncodedTransactions = encodedTxs };
        byte[] fast = decoder.Encode(blockWithEncoded);

        Assert.That(fast.ToHexString(), Is.EqualTo(standard.ToHexString()));
    }

    [Test]
    public void Receipt_recovery_hashes_encoded_legacy_and_typed_transactions_without_decoding()
    {
        Transaction[] transactions =
        [
            Build.A.Transaction.WithNonce(1).WithType(TxType.Legacy).Signed().TestObject,
            Build.A.Transaction.WithNonce(2).WithType(TxType.AccessList).Signed().TestObject,
            Build.A.Transaction.WithNonce(3).WithType(TxType.EIP1559).Signed().TestObject,
        ];
        Block block = Build.A.Block
            .WithNumber(1)
            .WithBaseFeePerGas(1)
            .WithTransactions(transactions)
            .WithWithdrawals(2)
            .WithBlobGasUsed(0)
            .WithExcessBlobGas(0)
            .WithMixHash(Keccak.EmptyTreeHash)
            .TestObject;

        BlockDecoder decoder = new();
        byte[] encoded = decoder.Encode(block);
        ReceiptRecoveryBlock recovery = decoder.DecodeToReceiptRecoveryBlock(null, encoded, RlpBehaviors.None)
            ?? throw new AssertionException("encoded block should decode for receipt recovery");

        try
        {
            for (int i = 0; i < transactions.Length; i++)
            {
                Assert.That(recovery.GetNextTransactionHash(), Is.EqualTo(transactions[i].Hash), $"transaction {i}");
            }

            Assert.Throws<RlpReaderException>(() => recovery.GetNextTransactionHash());
        }
        finally
        {
            recovery.Dispose();
        }
    }

    [TestCase(true, TestName = "Receipt_recovery_value_hash_matches_the_hash_from_encoded_transactions")]
    [TestCase(false, TestName = "Receipt_recovery_value_hash_matches_the_hash_from_block_transactions")]
    public void Receipt_recovery_value_hash_matches_the_transaction_hash(bool fromEncoded)
    {
        Transaction[] transactions =
        [
            Build.A.Transaction.WithNonce(1).WithType(TxType.Legacy).Signed().TestObject,
            Build.A.Transaction.WithNonce(2).WithType(TxType.EIP1559).Signed().TestObject,
        ];
        Block block = Build.A.Block.WithNumber(1).WithBaseFeePerGas(1).WithTransactions(transactions).TestObject;
        BlockDecoder decoder = new();
        ReceiptRecoveryBlock recovery = fromEncoded
            ? decoder.DecodeToReceiptRecoveryBlock(null, decoder.Encode(block), RlpBehaviors.None)
                ?? throw new AssertionException("encoded block should decode for receipt recovery")
            : new ReceiptRecoveryBlock(block);

        try
        {
            for (int i = 0; i < transactions.Length; i++)
            {
                Assert.That(recovery.GetNextTransactionValueHash(), Is.EqualTo(transactions[i].Hash!.ValueHash256), $"transaction {i}");
            }

            Assert.Throws<RlpReaderException>(() => recovery.GetNextTransactionValueHash(), "no transaction remains");
        }
        finally
        {
            recovery.Dispose();
        }
    }

    [Test]
    public void Hashing_a_block_without_frame_transactions_allocates_nothing_after_warmup()
    {
        Transaction legacy = Build.A.Transaction.WithNonce(1).WithType(TxType.Legacy).Signed().TestObject;
        Block block = Build.A.Block.WithNumber(1).WithBaseFeePerGas(1).WithTransactions(legacy).TestObject;
        byte[] encoded = new BlockDecoder().Encode(block);
        for (int i = 0; i < 8; i++)
            BlockBodyDecoder.HashTransactionsOfBlock(encoded).Dispose();

        // A per-call allocation shows in every window. Two one-offs show in one window only, so the minimum excludes
        // them: the unused part of this thread's allocation context, which a background GC that finishes marking counts
        // as allocated (dotnet/runtime#134724, fixed for .NET 12 by dotnet/runtime#134855), and the arrays rented anew
        // after a gen2 collection trimmed the shared array pool.
        long allocated = long.MaxValue;
        for (int window = 0; window < 5; window++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            ArrayPoolSpan<ValueHash256> hashes = BlockBodyDecoder.HashTransactionsOfBlock(encoded);
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - start);
            hashes.Dispose();
        }

        Assert.That(allocated, Is.Zero);
    }

    /// <summary>EIP-8141 § Transaction Hash: every path that hashes an encoded block gives a frame transaction its
    /// signature hash, not the hash of its encoding.</summary>
    [Test]
    public void Frame_transaction_hash_is_the_signature_hash_on_every_encoded_block_path()
    {
        // The "mixed" vector of the EIP's test cases.
        byte[] frameTxEncoding = Bytes.FromHexString(
            "0x06f9014701c007941111111111111111111111111111111111111111f8fcf8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000001f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030002cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014");
        Transaction frameTx = TxDecoder.Instance.Decode(frameTxEncoding, RlpBehaviors.SkipTypedWrapping)!;
        // Without a hash, so receipt recovery from a block in memory has to compute it.
        Transaction unhashed = TxDecoder.Instance.Decode(frameTxEncoding, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes)!;
        Hash256 expected = new("0x7838dee39c2d283c38d2c4dd2cc884ed8901f2e5d1d6b21aa98ffa4b8fb4ea10");
        Transaction legacy = Build.A.Transaction.WithNonce(1).WithType(TxType.Legacy).Signed().TestObject;
        Block block = Build.A.Block.WithNumber(1).WithBaseFeePerGas(1).WithTransactions(legacy, frameTx).TestObject;
        BlockDecoder decoder = new();
        byte[] encoded = decoder.Encode(block);

        using ArrayPoolSpan<ValueHash256> batch = BlockBodyDecoder.HashTransactionsOfBlock(encoded);
        Transaction[] lazy = BlockBodyDecoder.DecodeEncodedTransactionsOfBlock(encoded);
        ReceiptRecoveryBlock recovery = decoder.DecodeToReceiptRecoveryBlock(null, encoded, RlpBehaviors.None)
            ?? throw new AssertionException("encoded block should decode for receipt recovery");
        try
        {
            recovery.SkipNextTransaction();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(frameTx.Hash, Is.EqualTo(expected));
                Assert.That(batch[0], Is.EqualTo(legacy.Hash!.ValueHash256));
                Assert.That(batch[1], Is.EqualTo(expected.ValueHash256));
                Assert.That(lazy[1].Hash, Is.EqualTo(expected));
                Assert.That(recovery.GetNextTransactionValueHash(), Is.EqualTo(expected.ValueHash256));
                Assert.That(unhashed.Hash, Is.Null);
                Assert.That(new ReceiptRecoveryBlock(Build.A.Block.WithTransactions(unhashed).TestObject).GetNextTransactionHash(), Is.EqualTo(expected));
            }
        }
        finally
        {
            recovery.Dispose();
            foreach (Transaction transaction in lazy) TxDecoder.TxObjectPool.Return(transaction);
        }
    }

    [Test]
    public void Receipt_recovery_transaction_at_an_index_does_not_reference_the_block_memory()
    {
        Transaction[] transactions =
        [
            Build.A.Transaction.WithNonce(1).WithType(TxType.Legacy).WithTo(null).WithCode([0x60, 0x00]).Signed().TestObject,
            Build.A.Transaction.WithNonce(2).WithType(TxType.EIP1559).WithMaxFeePerGas(1).WithData([1, 2, 3]).Signed().TestObject,
            Build.A.Transaction.WithNonce(3).WithMaxFeePerGas(1).WithShardBlobTxTypeAndFields(2, isMempoolTx: false).Signed().TestObject,
            Build.A.Transaction.WithNonce(4).WithType(TxType.SetCode).WithMaxFeePerGas(1)
                .WithAuthorizationCode(new AuthorizationTuple(1, TestItem.AddressC, 7, new Signature(new byte[64], 0))).Signed().TestObject,
        ];
        BlockDecoder decoder = new();
        byte[] encoded = decoder.Encode(Build.A.Block.WithNumber(1).WithBaseFeePerGas(1).WithTransactions(transactions).TestObject);
        ReceiptRecoveryBlock recovery = decoder.DecodeToReceiptRecoveryBlock(null, encoded, RlpBehaviors.None)
            ?? throw new AssertionException("encoded block should decode for receipt recovery");
        recovery.SkipNextTransaction();

        Transaction[] decoded = Enumerable.Range(0, transactions.Length).Reverse().Select(recovery.GetTransaction).Reverse().ToArray();
        Array.Fill(encoded, (byte)0xff);

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < transactions.Length; i++)
            {
                Assert.That(decoded[i].Hash, Is.EqualTo(transactions[i].Hash), $"transaction {i}");
                Assert.That(TxDecoder.Instance.Encode(decoded[i]), Is.EqualTo(TxDecoder.Instance.Encode(transactions[i])), $"transaction {i}");
            }

            Assert.Throws<RlpReaderException>(() => recovery.GetTransaction(transactions.Length));
        }
    }

    [Test]
    public void Receipt_recovery_calculates_a_missing_in_memory_transaction_hash()
    {
        Transaction transaction = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithMaxFeePerGas(1)
            .Signed()
            .TestObject;
        Hash256 expectedHash = transaction.CalculateHash();
        transaction.Hash = null;
        ReceiptRecoveryBlock recovery = new(Build.A.Block.WithTransactions(transaction).TestObject);
        Hash256 actualHash = recovery.GetNextTransactionHash();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actualHash, Is.EqualTo(expectedHash));
            Assert.That(transaction.Hash, Is.EqualTo(expectedHash), "the calculated hash should be cached on the transaction");
        }
    }

    public static byte[][] MalformedRecoveryTransactions =
    [
        [],
        [0xc0],
        [0x80],
        [0x01],
        [0x81, 0x01],
        [0x82, 0x00, 0xc0],
        [0x82, 0x80, 0xc0],
        [0x82, 0x01],
        [0xc2, 0x80],
        [0xb8, 0x38],
        [0xb8, 0x01, 0x01],
    ];

    [Test]
    public void Receipt_recovery_rejects_malformed_transaction_envelopes(
        [ValueSource(nameof(MalformedRecoveryTransactions))] byte[] transactionData, [Values] bool skip)
    {
        ReceiptRecoveryBlock recovery = new(
            null,
            Build.A.BlockHeader.TestObject,
            transactionData,
            transactionCount: 1);

        Assert.Throws<RlpReaderException>(() =>
        {
            if (skip) recovery.SkipNextTransaction();
            else recovery.GetNextTransactionHash();
        });
    }

    [Test]
    public void Get_length_null()
    {
        BlockDecoder decoder = new();
        Assert.That(decoder.GetLength((Block?)null, RlpBehaviors.None), Is.EqualTo(1));
    }

    public static byte[][] MalformedInput =
    [
        [0xFF, 0xFF],  // Bug #001 original.
        [0xF8, 0xFF],  // Long list prefix, no length.
        [0xB8, 0xFF],  // Long string prefix, no length.
        "\0\0"u8.ToArray() // Invalid prefix.
    ];

    /// <summary>
    /// Fuzz-generated edge case: Very short truncated input.
    /// </summary>
    [TestCaseSource(nameof(MalformedInput))]
    public void Rejects_malformed_input(byte[] input)
    {
        BlockDecoder decoder = new();
        Assert.Throws<RlpReaderException>(() =>
        {
            RlpReader ctx = new(input);
            decoder.Decode(ref ctx);
        });
    }
}
