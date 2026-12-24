// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.TxPool.Collections;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

/// <summary>Backward compatibility of the persisted <see cref="Nethermind.Db.BlobTxsColumns.LightBlobTxs"/> record;
/// a record that fails to decode breaks pool startup.</summary>
[TestFixture]
public class LightTxDecoderTests
{
    [Test]
    public void Round_trip_preserves_the_type_and_proof_version([Values(TxType.Blob, TxType.FrameTx)] TxType type)
    {
        MempoolTransaction tx = BlobCarryingTx(type);

        MempoolTransaction decodedRecord = LightTxDecoder.Decode(LightTxDecoder.Encode(tx));
        LightTransaction decoded = (LightTransaction)decodedRecord.Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Type, Is.EqualTo(type));
            Assert.That(decoded.ProofVersion, Is.EqualTo(ProofVersion.V1));
            Assert.That(decoded.SenderAddress, Is.EqualTo(tx.SenderAddress));
            Assert.That(decoded.Nonce, Is.EqualTo(tx.Nonce));
            Assert.That(decoded.Hash, Is.EqualTo(tx.Hash));
            Assert.That(decodedRecord.PoolIndex, Is.EqualTo(tx.PoolIndex));
            Assert.That(decoded.BlobVersionedHashes, Is.EqualTo(tx.BlobVersionedHashes));
        }
    }

    // The type is the last always-written field and is one RLP byte, so dropping it reproduces the older layout.
    [Test]
    public void Legacy_record_without_the_type_field_decodes_as_a_blob_tx()
    {
        byte[] full = LightTxDecoder.Encode(BlobCarryingTx(TxType.Blob));

        LightTransaction decoded = (LightTransaction)LightTxDecoder.Decode(full[..^1]).Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Type, Is.EqualTo(TxType.Blob));
            Assert.That(decoded.ProofVersion, Is.EqualTo(ProofVersion.V1));
            Assert.That(decoded.NonceKeys, Is.Null);
            Assert.That(decoded.PersistedExpiryDeadline, Is.Null);
        }
    }

    // ProofVersion.V0 encodes as the RLP empty string, which a raw byte read returns as 128.
    [Test]
    public void Round_trip_preserves_the_proof_version([Values(ProofVersion.V0, ProofVersion.V1)] ProofVersion version)
    {
        MempoolTransaction tx = BlobCarryingTx(TxType.Blob) with { NetworkWrapper = new ShardBlobNetworkWrapper([[1]], [[2]], [3], version) };

        Assert.That(((LightTransaction)LightTxDecoder.Decode(LightTxDecoder.Encode(tx)).Transaction).ProofVersion, Is.EqualTo(version));
    }

    // Both trailing fields are optional and positional, so every combination has to decode back to what was
    // written - in particular a zero deadline is a deadline, not an absent field.
    [TestCaseSource(nameof(TrailingFieldCases))]
    public void Round_trip_preserves_the_optional_trailing_fields(UInt256[] nonceKeys, ulong? deadline)
    {
        MempoolTransaction tx = BlobCarryingTx(TxType.FrameTx, deadline, nonceKeys);
        SpecChangeTxValidator validator = new(TestBlockchainIds.ChainId);

        LightTransaction decoded = (LightTransaction)LightTxDecoder.Decode(LightTxDecoder.Encode(tx)).Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.NonceKeys, Is.EqualTo(nonceKeys));
            Assert.That(decoded.PersistedExpiryDeadline, Is.EqualTo(deadline));
            Assert.That(validator.IsWellFormedLight(decoded, Eip8250Prototype.Instance).Error,
                Is.EqualTo(validator.IsWellFormedLight(new LightTransaction(tx), Eip8250Prototype.Instance).Error));
        }
    }

    private static IEnumerable<TestCaseData> TrailingFieldCases()
    {
        // [0] is a keyed domain, not the account nonce, so it must survive as itself rather than collapse to an absent field.
        // [] selects the account nonce under EIP-8250, where an absent set is the refused legacy shape.
        UInt256[][] nonceKeySets = [null!, [], [UInt256.Zero], [0xbeef], [1, UInt256.MaxValue], FullWidthKeys()];
        foreach (ulong? deadline in (ulong?[])[null, 0ul, 1_000ul])
        {
            foreach (UInt256[] nonceKeys in nonceKeySets)
            {
                yield return new TestCaseData(nonceKeys, deadline);
            }
        }
    }

    // A full set of 32-byte keys is the only case that reaches the long-form sequence header and fills the
    // decoder's stack buffer exactly.
    private static UInt256[] FullWidthKeys()
    {
        UInt256[] keys = new UInt256[Eip8250Constants.MaxNonceKeys];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = UInt256.MaxValue - (UInt256)(keys.Length - 1 - i);
        }

        return keys;
    }

    // The blob fields were later put ahead of the frame-transaction ones, so a record written by an earlier build of
    // this branch no longer decodes. The pool is a cache, so it has to lose that record rather than refuse to start.
    [TestCase(TxType.Blob, null)]
    [TestCase(TxType.FrameTx, null)]
    [TestCase(TxType.FrameTx, 1_000ul)]
    public void Unreadable_record_is_skipped_and_leaves_the_rest_of_the_pool_loadable(TxType type, ulong? deadline)
    {
        MempoolTransaction readable = BlobCarryingTx(TxType.Blob);
        using MemColumnsDb<BlobTxsColumns> database = new();
        IDb lightBlobTxs = database.GetColumnDb(BlobTxsColumns.LightBlobTxs);
        lightBlobTxs.Set(UnreadableRecordKey, EncodeWithBlobFieldsLast(BlobCarryingTx(type, deadline)));
        lightBlobTxs.Set(ReadableRecordKey, LightTxDecoder.Encode(readable));

        List<MempoolTransaction>? loaded = null;
        Assert.That(() => loaded = [.. new BlobTxStorage(database).GetAll()], Throws.Nothing);
        Assert.That(loaded, Has.Count.EqualTo(1));
        Assert.That(loaded![0].Hash, Is.EqualTo(readable.Hash));
    }

    // A record layout change leaves every record unreadable at once, so the skips have to collapse into one line
    // rather than one per blob transaction in the pool.
    [Test]
    public void Unreadable_records_are_reported_as_one_warning()
    {
        const int unreadableCount = 5;
        using MemColumnsDb<BlobTxsColumns> database = new();
        IDb lightBlobTxs = database.GetColumnDb(BlobTxsColumns.LightBlobTxs);
        for (int i = 0; i < unreadableCount; i++)
        {
            lightBlobTxs.Set([(byte)i], EncodeWithBlobFieldsLast(BlobCarryingTx(TxType.FrameTx)));
        }

        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);

        // The exception type is what tells a layout change apart from one corrupt record, so the summary names it.
        string expectedType = Assert.Catch(() => LightTxDecoder.Decode(EncodeWithBlobFieldsLast(BlobCarryingTx(TxType.FrameTx))))!.GetType().Name;

        List<MempoolTransaction> loaded = [.. new BlobTxStorage(database, new OneLoggerLogManager(new ILogger(logger))).GetAll()];

        Assert.That(loaded, Is.Empty);
        logger.Received(1).Warn(Arg.Is<string>(text => text.Contains(unreadableCount.ToString()) && text.Contains(expectedType)));
    }

    // The catch must skip every record a foreign or damaged decode fails on: the mask check throws
    // ArgumentOutOfRangeException, and truncated or malformed records fail in the reader.
    [Test]
    public void Records_failing_in_different_ways_are_all_skipped()
    {
        // A long-form list prefix mid-record makes the reader take a bogus length past the end of the record.
        byte[] longFormPrefix = LightTxDecoder.Encode(BlobCarryingTx(TxType.Blob));
        longFormPrefix[64] = 0xf8;

        byte[][] corrupt =
        [
            EncodeWithBlobFieldsLast(BlobCarryingTx(TxType.FrameTx)),
            LightTxDecoder.Encode(BlobCarryingTx(TxType.Blob))[..^5],
            longFormPrefix,
            [0xff, 0xff, 0xff, 0xff],
        ];

        foreach (byte[] record in corrupt)
        {
            Assert.That(() => LightTxDecoder.Decode(record), Throws.InstanceOf<RlpReaderException>().Or.InstanceOf<ArgumentOutOfRangeException>());
        }

        MempoolTransaction readable = BlobCarryingTx(TxType.Blob);
        using MemColumnsDb<BlobTxsColumns> database = new();
        IDb lightBlobTxs = database.GetColumnDb(BlobTxsColumns.LightBlobTxs);
        for (int i = 0; i < corrupt.Length; i++)
        {
            lightBlobTxs.Set([(byte)i], corrupt[i]);
        }

        lightBlobTxs.Set([(byte)corrupt.Length], LightTxDecoder.Encode(readable));

        List<MempoolTransaction>? loaded = null;
        Assert.That(() => loaded = [.. new BlobTxStorage(database).GetAll()], Throws.Nothing);
        Assert.That(loaded, Has.Count.EqualTo(1));
        Assert.That(loaded![0].Hash, Is.EqualTo(readable.Hash));
    }

    private static readonly byte[] UnreadableRecordKey = [0];
    private static readonly byte[] ReadableRecordKey = [1];

    /// <summary>Writes the record layout that preceded the blob fields moving in front of the frame-transaction ones.</summary>
    private static byte[] EncodeWithBlobFieldsLast(MempoolTransaction tx)
    {
        bool hasDeadline = FrameTxValidation.TryGetExpiryDeadline(tx.Transaction, out ulong expiryDeadline);
        int length = Rlp.LengthOf(tx.Timestamp)
            + Rlp.LengthOf(tx.SenderAddress)
            + Rlp.LengthOf(tx.Nonce)
            + Rlp.LengthOf(tx.Hash)
            + Rlp.LengthOf(tx.Value)
            + Rlp.LengthOf(tx.GasLimit)
            + Rlp.LengthOf(tx.GasPrice)
            + Rlp.LengthOf(tx.DecodedMaxFeePerGas)
            + Rlp.LengthOf(tx.MaxFeePerBlobGas.GetValueOrDefault())
            + Rlp.LengthOf(tx.BlobVersionedHashes!)
            + Rlp.LengthOf(tx.PoolIndex)
            + Rlp.LengthOf(tx.GetLength())
            + Rlp.LengthOf(sizeof(byte))
            + Rlp.LengthOf((byte)tx.Type)
            + (hasDeadline ? Rlp.LengthOf(expiryDeadline) : 0);

        byte[] bytes = new byte[length];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        writer.Encode(tx.Timestamp);
        writer.Encode(tx.SenderAddress);
        writer.Encode(tx.Nonce);
        writer.Encode(tx.Hash);
        writer.Encode(in tx.ValueRef);
        writer.Encode(tx.GasLimit);
        writer.Encode(tx.GasPrice);
        writer.Encode(tx.DecodedMaxFeePerGas);
        writer.Encode(tx.MaxFeePerBlobGas.GetValueOrDefault());
        writer.Encode(tx.BlobVersionedHashes!);
        writer.Encode(tx.PoolIndex);
        writer.Encode(tx.GetLength());
        writer.Encode((byte)(tx.NetworkWrapper?.Version ?? default));
        writer.Encode((byte)tx.Type);
        if (hasDeadline) writer.Encode(expiryDeadline);

        return bytes;
    }

    // The nonce keys and the payer share one trailing group, because two adjacent optional sequences could not
    // be told apart: RLP does not distinguish a 20-byte integer from an address, so a two-key list is
    // byte-identical to a payer pair. All four combinations have to survive the round trip.
    [TestCase(false, false, TestName = "neither keys nor payer")]
    [TestCase(true, false, TestName = "keys alone")]
    [TestCase(false, true, TestName = "payer alone")]
    [TestCase(true, true, TestName = "keys and payer together")]
    public void Round_trip_carries_the_nonce_keys_and_the_payer_in_one_group(bool withKeys, bool withPayer)
    {
        // Two keys, each 20 bytes wide: the shape that is byte-identical to an address plus a scalar.
        UInt256[]? keys = withKeys ? [UInt256.One << 152, (UInt256.One << 152) + 1] : null;
        MempoolTransaction tx = BlobCarryingTx(TxType.FrameTx, nonceKeys: keys);
        if (withPayer)
        {
            tx.PayerAddress = TestItem.AddressB;
            tx.PayerExposure = 12_345;
        }

        MempoolTransaction decodedRecord = LightTxDecoder.Decode(LightTxDecoder.Encode(tx));
        LightTransaction decoded = (LightTransaction)decodedRecord.Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.NonceKeys, Is.EqualTo(keys));
            Assert.That(decodedRecord.PayerAddress, Is.EqualTo(withPayer ? TestItem.AddressB : null));
            Assert.That(decodedRecord.PayerExposure, Is.EqualTo(withPayer ? (UInt256)12_345 : null));
        }
    }

    // Records written before the grouping end in a flat nonce_keys list. Its first element is a scalar where the
    // grouped form always opens with the keys list, which is what lets one decoder read both.
    // A payer that never reached the exposure gate holds no reservation, and the slot cannot tell that from a
    // zero one, so the placeholder reads back as absent. The payer itself must still survive.
    [Test]
    public void Round_trip_of_a_payer_without_a_reservation_keeps_the_payer()
    {
        MempoolTransaction tx = BlobCarryingTx(TxType.FrameTx);
        tx.PayerAddress = TestItem.AddressB;
        tx.PayerExposure = null;

        MempoolTransaction decodedRecord = LightTxDecoder.Decode(LightTxDecoder.Encode(tx));
        LightTransaction decoded = (LightTransaction)decodedRecord.Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decodedRecord.PayerAddress, Is.EqualTo(TestItem.AddressB));
            Assert.That(decodedRecord.PayerExposure, Is.Null);
        }
    }

    // A sponsored transaction admitted without simulation: the exposure slot holds the placeholder. Read as a
    // zero price it would charge the sender nothing for the record.
    [Test]
    public void A_record_whose_exposure_slot_holds_the_placeholder_decodes_as_unpriced()
    {
        byte[] bare = FrameRecordWithoutGroup();
        // [keys: [], payer: absent, exposure: placeholder, paymaster: AddressC, max_fee: 5, key set: no, full hash]
        byte[] group = [0xF8, 0x3B, 0xC0, 0x80, 0x80, 0x94, .. TestItem.AddressC.Bytes, 0x05, 0x80, 0xA0, .. TestItem.KeccakB.Bytes];

        MempoolTransaction decodedRecord = LightTxDecoder.Decode([.. bare, .. group]);
        LightTransaction decoded = (LightTransaction)decodedRecord.Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.NonceKeys, Is.Null, "a group from before the key-set flag reads its empty keys list as no set");
            Assert.That(decoded.PersistedPaymaster, Is.EqualTo(TestItem.AddressC));
            Assert.That(decodedRecord.PayerAddress, Is.Null);
            Assert.That(decodedRecord.PayerExposure, Is.Null);
        }
    }

    // A payer-less frame tx reserves nothing but is still summed at the price admission recorded, and a
    // restored record is frameless and cannot be re-priced, so the exposure has to open the group alone.
    [Test]
    public void Round_trip_of_a_payerless_record_keeps_the_price_admission_recorded()
    {
        MempoolTransaction tx = BlobCarryingTx(TxType.FrameTx);
        tx.PayerExposure = 12_345;

        MempoolTransaction decodedRecord = LightTxDecoder.Decode(LightTxDecoder.Encode(tx));
        LightTransaction decoded = (LightTransaction)decodedRecord.Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.PayerAddress, Is.Null, "the record must name no payer, or this pins the payer slot instead");
            Assert.That(decodedRecord.PayerAddress, Is.Null);
            Assert.That(decodedRecord.PayerExposure, Is.EqualTo((UInt256)12_345));
        }
    }

    // The pool holds a frameless record, so the sponsor the cap counts is recoverable only from the record
    // itself. A paymaster with no resolved payer leaves slot 1 empty, which is the shape that has to survive —
    // including behind a populated keys list, which a keyed transaction admitted without simulation produces.
    [TestCase(false, false, TestName = "paymaster alone")]
    [TestCase(true, false, TestName = "paymaster behind a payer")]
    [TestCase(false, true, TestName = "paymaster behind keys, no payer")]
    [TestCase(true, true, TestName = "paymaster behind keys and a payer")]
    public void Round_trip_carries_the_paymaster(bool withPayer, bool withKeys)
    {
        // Two keys, each 20 bytes wide: the shape byte-identical to an address plus a scalar.
        UInt256[]? keys = withKeys ? [UInt256.One << 152, (UInt256.One << 152) + 1] : null;
        MempoolTransaction tx = BlobCarryingTx(TxType.FrameTx, nonceKeys: keys, paymaster: TestItem.AddressC);
        if (withPayer)
        {
            tx.PayerAddress = TestItem.AddressB;
            tx.PayerExposure = 12_345;
        }

        MempoolTransaction decodedRecord = LightTxDecoder.Decode(LightTxDecoder.Encode(tx));
        LightTransaction decoded = (LightTransaction)decodedRecord.Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.PersistedPaymaster, Is.EqualTo(TestItem.AddressC));
            Assert.That(FrameTxValidation.GetPrefixPaymaster(decoded), Is.EqualTo(TestItem.AddressC));
            Assert.That(decodedRecord.PayerAddress, Is.EqualTo(withPayer ? TestItem.AddressB : null));
            Assert.That(decodedRecord.PayerExposure, Is.EqualTo(withPayer ? (UInt256)12_345 : null));
            Assert.That(decoded.NonceKeys, Is.EqualTo(keys));
        }
    }

    // A frame transaction has no max_fee_per_blob_gas, so its max_fee rides in the group.
    [TestCase(false, TestName = "max_fee alone")]
    [TestCase(true, TestName = "max_fee behind a payer and a paymaster")]
    public void Round_trip_carries_the_max_fee(bool withPayer)
    {
        MempoolTransaction tx = BlobCarryingTx(TxType.FrameTx, paymaster: withPayer ? TestItem.AddressC : null);
        tx.MaxFee = 4_000;
        if (withPayer)
        {
            tx.PayerAddress = TestItem.AddressB;
            tx.PayerExposure = 4_000;
        }

        MempoolTransaction decodedRecord = LightTxDecoder.Decode(LightTxDecoder.Encode(tx));
        LightTransaction decoded = (LightTransaction)decodedRecord.Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.MaxFee, Is.EqualTo((UInt256)4_000));
            Assert.That(decoded.MaxFeePerBlobGas, Is.Null);
            Assert.That(decoded.DecodedMaxFeePerGas, Is.EqualTo(tx.DecodedMaxFeePerGas));
            Assert.That(decoded.PersistedPaymaster, Is.EqualTo(withPayer ? TestItem.AddressC : null));
            Assert.That(decodedRecord.PayerAddress, Is.EqualTo(withPayer ? TestItem.AddressB : null));
        }
    }

    // The record has no frames, so the max_gas its pool rank is capped by must be persisted with it.
    [Test]
    public void Round_trip_carries_the_frame_max_gas([Values(null, 21_000UL)] ulong? maxGas)
    {
        MempoolTransaction tx = BlobCarryingTx(TxType.FrameTx);
        tx.FrameMaxGas = maxGas;

        Assert.That(LightTxDecoder.Decode(LightTxDecoder.Encode(tx)).FrameMaxGas, Is.EqualTo(maxGas));
    }

    // A frame record written before max_fee was the fee field carries none. Read as a zero max_fee it would restore a
    // transaction the pool prices at nothing, so it is skipped with the other unreadable records instead.
    [Test]
    public void A_frame_record_without_max_fee_is_not_restored()
    {
        byte[] perGasRecord = FrameRecordWithoutGroup();
        MempoolTransaction zeroFee = BlobCarryingTx(TxType.FrameTx);
        MempoolTransaction readable = BlobCarryingTx(TxType.Blob);
        using MemColumnsDb<BlobTxsColumns> database = new();
        IDb lightBlobTxs = database.GetColumnDb(BlobTxsColumns.LightBlobTxs);
        lightBlobTxs.Set(UnreadableRecordKey, perGasRecord);
        lightBlobTxs.Set(ReadableRecordKey, LightTxDecoder.Encode(readable));

        List<MempoolTransaction> loaded = [.. new BlobTxStorage(database).GetAll()];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => LightTxDecoder.Decode(perGasRecord), Throws.InstanceOf<RlpReaderException>());
            Assert.That(loaded.Select(static tx => tx.Hash), Is.EqualTo(new[] { readable.Hash }));
            Assert.That(LightTxDecoder.Decode(LightTxDecoder.Encode(zeroFee)).MaxFee, Is.EqualTo(UInt256.Zero), "a zero max_fee is still a max_fee");
        }
    }

    [Test]
    public void A_frame_record_without_a_full_hash_is_not_restored()
    {
        byte[] bare = FrameRecordWithoutGroup();
        byte[] groupWithoutFullHash = [0xC6, 0xC0, 0x80, 0x80, 0x80, 0x05, 0x80];
        byte[] legacyRecord = [.. bare, .. groupWithoutFullHash];
        MempoolTransaction readable = BlobCarryingTx(TxType.FrameTx);
        using MemColumnsDb<BlobTxsColumns> database = new();
        IDb lightBlobTxs = database.GetColumnDb(BlobTxsColumns.LightBlobTxs);
        lightBlobTxs.Set(UnreadableRecordKey, legacyRecord);
        lightBlobTxs.Set(ReadableRecordKey, LightTxDecoder.Encode(readable));

        List<MempoolTransaction> loaded = [.. new BlobTxStorage(database).GetAll()];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => LightTxDecoder.Decode(legacyRecord), Throws.InstanceOf<RlpReaderException>());
            Assert.That(loaded.Select(static tx => tx.Hash), Is.EqualTo(new[] { readable.Hash }));
        }
    }

    [Test]
    public void Round_trip_of_a_blob_record_has_no_max_fee()
    {
        LightTransaction decoded = (LightTransaction)LightTxDecoder.Decode(LightTxDecoder.Encode(BlobCarryingTx(TxType.Blob))).Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.MaxFee, Is.EqualTo(UInt256.Zero));
            Assert.That(decoded.MaxFeePerBlobGas, Is.EqualTo((UInt256?)3));
        }
    }

    // Downgrade readability is why the trailing fields are one nested group: a build predating a later slot
    // must still read the record, losing that field rather than the whole record.
    [Test]
    public void A_group_carrying_a_slot_this_build_does_not_know_still_decodes()
    {
        byte[] bare = FrameRecordWithoutGroup();
        // [keys: [], payer: absent, exposure: 0, paymaster: AddressC, max_fee: 5, key set: yes, full hash, max_gas: 2, one slot this build has no name for]
        byte[] group = [0xF8, 0x3D, 0xC0, 0x80, 0x80, 0x94, .. TestItem.AddressC.Bytes, 0x05, 0x01, 0xA0, .. TestItem.KeccakB.Bytes, 0x02, 0x03];

        MempoolTransaction decodedRecord = LightTxDecoder.Decode([.. bare, .. group]);
        LightTransaction decoded = (LightTransaction)decodedRecord.Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.NonceKeys, Is.Empty);
            Assert.That(decoded.PersistedPaymaster, Is.EqualTo(TestItem.AddressC));
            Assert.That(decodedRecord.PayerAddress, Is.Null);
            Assert.That(decoded.MaxFee, Is.EqualTo((UInt256)5));
            Assert.That(FrameTxHash.GetFullHash(decoded), Is.EqualTo(TestItem.KeccakB));
            Assert.That(decodedRecord.FrameMaxGas, Is.EqualTo(2UL));
        }
    }

    [Test]
    public void A_frame_record_round_trips_its_full_hash()
    {
        LightTransaction record = new(
            TestItem.AddressA, nonce: 7, TestItem.KeccakA, value: 5, gasLimit: 1_000_000,
            gasPrice: 1, maxFeePerGas: 2, maxFeePerBlobGas: 3, [new byte[32]], size: 100,
            ProofVersion.V1, BlobCellMask.Full, sparseBlobNetworkSize: 100, TxType.FrameTx, fullHash: TestItem.KeccakC);

        LightTransaction decoded = (LightTransaction)LightTxDecoder.Decode(LightTxDecoder.Encode(new MempoolTransaction(record, null))).Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Hash, Is.EqualTo(TestItem.KeccakA));
            Assert.That(FrameTxHash.GetFullHash(decoded), Is.EqualTo(TestItem.KeccakC));
        }
    }

    // Slot 3 tolerates the placeholder for the reason slot 1 does: an absent paymaster is written out rather
    // than omitted, so the strict read would throw on it.
    [Test]
    public void A_group_whose_paymaster_slot_is_empty_decodes_as_unsponsored()
    {
        byte[] bare = FrameRecordWithoutGroup();
        // [keys: [], payer: absent, exposure: 0, paymaster: absent, max_fee: 5, key set: no, full hash]
        byte[] group = [0xE7, 0xC0, 0x80, 0x80, 0x80, 0x05, 0x80, 0xA0, .. TestItem.KeccakB.Bytes];

        LightTransaction decoded = (LightTransaction)LightTxDecoder.Decode([.. bare, .. group]).Transaction;

        Assert.That(decoded.PersistedPaymaster, Is.Null);
    }

    // A frame record always carries the group for max_fee, so a paymaster costs its address over the empty slot.
    // Measured off two frameless records that differ in nothing else: carrying the sponsor in a pay frame instead
    // would also move the two persisted size fields.
    [Test]
    public void A_paymaster_grows_a_frame_record_by_the_address()
    {
        static LightTransaction Record(Address? paymaster) => new(
            TestItem.AddressA, nonce: 7, TestItem.KeccakA, value: 5, gasLimit: 1_000_000,
            gasPrice: 1, maxFeePerGas: 2, maxFeePerBlobGas: 3, [new byte[32]], size: 100,
            ProofVersion.V1, BlobCellMask.Full, sparseBlobNetworkSize: 100, TxType.FrameTx, paymaster: paymaster);

        int grownBy = LightTxDecoder.Encode(Record(TestItem.AddressC)).Length - LightTxDecoder.Encode(Record(null)).Length;

        Assert.That(grownBy, Is.EqualTo(21));
    }

    // A zero price is what the decoder hands back as absent, as the placeholder is.
    [Test]
    public void A_zero_price_reads_back_as_unpriced()
    {
        UInt256[] keys = [1, 2];
        MempoolTransaction tx = BlobCarryingTx(TxType.FrameTx, nonceKeys: keys);
        // What admission records for a zero-cost transaction no payer resolved for.
        tx.PayerExposure = UInt256.Zero;

        byte[] encoded = LightTxDecoder.Encode(tx);
        MempoolTransaction decodedRecord = LightTxDecoder.Decode(encoded);
        LightTransaction decoded = (LightTransaction)decodedRecord.Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.NonceKeys, Is.EqualTo(keys));
            Assert.That(decodedRecord.PayerExposure, Is.Null);
            Assert.That(LightTxDecoder.Encode(decodedRecord), Is.EqualTo(encoded), "a group the decoder discards leaves the round trip without a fixed point");
        }
    }

    // A frame record always carries the group, so a payer costs its address over the empty slot, and a reservation
    // of one wei the byte the placeholder already took.
    [Test]
    public void A_payer_grows_a_frame_record_by_the_address()
    {
        MempoolTransaction bare = BlobCarryingTx(TxType.FrameTx);
        MempoolTransaction withPayer = BlobCarryingTx(TxType.FrameTx);
        withPayer.PayerAddress = TestItem.AddressB;
        withPayer.PayerExposure = 1;

        int grownBy = LightTxDecoder.Encode(withPayer).Length - LightTxDecoder.Encode(bare).Length;

        Assert.That(grownBy, Is.EqualTo(21));
    }

    // A record of any other type carries no group, so its layout is the one every earlier build wrote.
    [Test]
    public void A_blob_record_carries_no_trailing_group()
    {
        MempoolTransaction tx = BlobCarryingTx(TxType.Blob);
        byte[] encoded = LightTxDecoder.Encode(tx);

        Assert.That(encoded[^1], Is.EqualTo((byte)TxType.Blob), "the type is the last field");
    }

    /// <summary>A frame record ending before the trailing group: the same fields as a blob record, with the frame
    /// type in the last slot. Alone it is the record the per-gas fee shape left, which carries no <c>max_fee</c>.</summary>
    private static byte[] FrameRecordWithoutGroup()
    {
        byte[] record = LightTxDecoder.Encode(BlobCarryingTx(TxType.Blob));
        record[^1] = (byte)TxType.FrameTx;
        return record;
    }

    private static MempoolTransaction BlobCarryingTx(TxType type, ulong? deadline = null, UInt256[]? nonceKeys = null, Address? paymaster = null)
    {
        byte[][] versionedHashes = [new byte[32]];
        Transaction tx = new()
        {
            Type = type,
            ChainId = TestBlockchainIds.ChainId,
            SenderAddress = TestItem.AddressA,
            Nonce = 7,
            GasLimit = 1_000_000,
            GasPrice = 1,
            DecodedMaxFeePerGas = 2,
            // A frame transaction has no max_fee_per_blob_gas.
            MaxFeePerBlobGas = type == TxType.FrameTx ? null : 3,
            BlobVersionedHashes = versionedHashes,
            Value = 5,
            NonceKeys = nonceKeys,
        };

        if (type == TxType.FrameTx)
        {
            tx.Frames = paymaster is null
                ? [FrameTxTestFrames.SelfVerify(FrameTxTestFrames.PrefixFrameGas)]
                : [FrameTxTestFrames.OnlyVerify(FrameTxTestFrames.PrefixFrameGas), FrameTxTestFrames.Pay(paymaster, FrameTxTestFrames.PrefixFrameGas)];
        }

        if (deadline is not null)
        {
            // An expiry verifier frame carries a deadline only where the spec permits it: at the head.
            byte[] expiryData = new byte[Eip8141Constants.ExpiryDataLength];
            BinaryPrimitives.WriteUInt64BigEndian(expiryData, deadline.Value);
            tx.Frames = [new TxFrame(FrameMode.Verify, FrameFlags.None, Eip8141Constants.ExpiryVerifierAddress, gasLimit: 50_000, UInt256.Zero, expiryData), .. tx.Frames!];
        }

        tx.Hash = tx.CalculateHash();
        return new MempoolTransaction(tx, new ShardBlobNetworkWrapper([[1]], [[2]], [3], ProofVersion.V1)) { PoolIndex = 11, Timestamp = 42 };
    }

    [Test]
    public void should_roundtrip_sparse_blob_tx_metadata()
    {
        MempoolTransaction tx = BuildBlobTx();
        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
        BlobCellMask cellMask = BlobCellMask.FromIndices([3, 42, 100]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, cellMask, out byte[][] cells), Is.True);
        byte[][] emptyBlobs = new byte[wrapper.Blobs.Length][];
        Array.Fill(emptyBlobs, []);
        tx = tx with { NetworkWrapper = wrapper with { Blobs = emptyBlobs, CellMask = cellMask, Cells = cells } };

        LightTransaction decoded = (LightTransaction)LightTxDecoder.Decode(LightTxDecoder.Encode(tx)).Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.BlobCellMask, Is.EqualTo(cellMask));
            Assert.That(decoded.ProofVersion, Is.EqualTo(ProofVersion.V1));
            Assert.That(decoded.GetConsensusEncodingSize(), Is.EqualTo(tx.Transaction.GetLength()));
            Assert.That(decoded.GetElidedNetworkEncodingSize(), Is.EqualTo(tx.GetElidedNetworkEncodingSize()));
            Assert.That(decoded.Hash, Is.EqualTo(tx.Hash));
        }
    }

    [Test]
    public void should_roundtrip_v0_proof_version()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Cancun.Instance)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;

        LightTransaction decoded = (LightTransaction)LightTxDecoder.Decode(LightTxDecoder.Encode(tx)).Transaction;

        Assert.That(decoded.ProofVersion, Is.EqualTo(ProofVersion.V0));
    }

    [Test]
    public void should_preserve_sparse_metadata_when_reencoding_light_transaction()
    {
        MempoolTransaction tx = BuildBlobTx();
        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
        BlobCellMask cellMask = BlobCellMask.FromIndices([3, 42, 100]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, cellMask, out byte[][] cells), Is.True);
        byte[][] emptyBlobs = new byte[wrapper.Blobs.Length][];
        Array.Fill(emptyBlobs, []);
        tx = tx with { NetworkWrapper = wrapper with { Blobs = emptyBlobs, CellMask = cellMask, Cells = cells } };

        LightTransaction first = (LightTransaction)LightTxDecoder.Decode(LightTxDecoder.Encode(tx)).Transaction;
        LightTransaction second = (LightTransaction)LightTxDecoder.Decode(LightTxDecoder.Encode(first)).Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.ProofVersion, Is.EqualTo(first.ProofVersion));
            Assert.That(second.BlobCellMask, Is.EqualTo(first.BlobCellMask));
            Assert.That(second.GetElidedNetworkEncodingSize(), Is.EqualTo(first.GetElidedNetworkEncodingSize()));
        }
    }

    [Test]
    public void should_derive_elided_size_only_from_versioned_consensus_size([Values] bool hasConsensusSizeMarker)
    {
        MempoolTransaction tx = BuildBlobTx();
        BlobCellMask cellMask = BlobCellMask.FromIndices([3, 42, 100]);

        LightTransaction decoded = (LightTransaction)LightTxDecoder.Decode(EncodeLegacy(
            tx,
            includeProofVersion: true,
            cellMask,
            persistedSize: hasConsensusSizeMarker ? tx.Transaction.GetLength() : 12345,
            sizeFormatVersion: hasConsensusSizeMarker ? (byte)1 : null)).Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.BlobCellMask, Is.EqualTo(cellMask));
            Assert.That(decoded.GetConsensusEncodingSize(), Is.EqualTo(hasConsensusSizeMarker ? tx.Transaction.GetLength() : 0));
            Assert.That(decoded.GetElidedNetworkEncodingSize(), Is.EqualTo(hasConsensusSizeMarker ? tx.GetElidedNetworkEncodingSize() : 0));
        }
    }

    [Test]
    public void elided_network_encoding_size_matches_the_blob_elided_wire_length(
        [Values(1, 6)] int blobCount,
        [Values] ProofVersion proofVersion)
    {
        MempoolTransaction tx = BuildBlobTx(proofVersion, blobCount);
        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
        LightTransaction lightTx = new(tx);
        Assert.That(wrapper.Version, Is.EqualTo(proofVersion));

        int consensusSize = tx.Transaction.GetLength();
        int wrapperOverhead =
            (proofVersion is ProofVersion.V1 ? 1 : 0)               // wrapper_version
            + RlpTestHelper.OfEmptyList.Length                                // elided blobs
            + Rlp.LengthOf(wrapper.Commitments)
            + Rlp.LengthOf(wrapper.SplitProofs());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lightTx.GetElidedNetworkEncodingSize(), Is.EqualTo(tx.GetElidedNetworkEncodingSize()));
            Assert.That(
                lightTx.GetElidedNetworkEncodingSize(),
                Is.EqualTo(1 + Rlp.LengthOfSequence(consensusSize - 1 + wrapperOverhead)));
            Assert.That(lightTx.GetElidedNetworkEncodingSize(), Is.LessThan(tx.GetLength()));
            Assert.That(lightTx.GetElidedNetworkEncodingSize() - consensusSize, Is.GreaterThan(8));
        }
    }

    [Test]
    public void overflowing_derived_elided_size_is_rejected([Values] ProofVersion proofVersion) =>
        Assert.That(
            TransactionExtensions.CalculateElidedNetworkEncodingSize(int.MaxValue, proofVersion, blobCount: 128),
            Is.Zero);

    [Test]
    public void should_read_and_preserve_elided_network_encoding_size_records_written_by_earlier_branch_versions()
    {
        MempoolTransaction tx = BuildBlobTx();
        int elidedNetworkEncodingSize = tx.GetElidedNetworkEncodingSize();
        LightTransaction decoded = (LightTransaction)LightTxDecoder.Decode(EncodeLegacy(
            tx,
            includeProofVersion: true,
            BlobCellMask.Full,
            elidedNetworkEncodingSize,
            sizeFormatVersion: 2)).Transaction;
        LightTransaction reencoded = (LightTransaction)LightTxDecoder.Decode(LightTxDecoder.Encode(decoded)).Transaction;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.GetConsensusEncodingSize(), Is.Zero);
            Assert.That(decoded.GetElidedNetworkEncodingSize(), Is.EqualTo(elidedNetworkEncodingSize));
            Assert.That(reencoded.GetElidedNetworkEncodingSize(), Is.EqualTo(elidedNetworkEncodingSize));
        }
    }

    [Test]
    public void should_decode_legacy_entry_without_mask_as_full([Values] bool includeProofVersion)
    {
        MempoolTransaction tx = BuildBlobTx();

        LightTransaction decoded = (LightTransaction)LightTxDecoder.Decode(EncodeLegacy(tx, includeProofVersion)).Transaction;

        // Entries persisted before the mask field was added always hold full blobs.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.BlobCellMask, Is.EqualTo(BlobCellMask.Full));
            Assert.That(decoded.ProofVersion, Is.EqualTo(includeProofVersion ? ProofVersion.V1 : ProofVersion.V0));
            Assert.That(decoded.GetElidedNetworkEncodingSize(), Is.Zero);
            Assert.That(decoded.Hash, Is.EqualTo(tx.Hash));
        }
    }

    [Test]
    public void should_refresh_unknown_elided_network_encoding_size_with_blob_pool_metadata()
    {
        MempoolTransaction tx = BuildBlobTx();
        LightTransaction lightTx = (LightTransaction)LightTxDecoder.Decode(EncodeLegacy(tx, includeProofVersion: true)).Transaction;

        lightTx.UpdateBlobPoolMetadata(tx);

        Assert.That(lightTx.GetElidedNetworkEncodingSize(), Is.EqualTo(tx.GetElidedNetworkEncodingSize()));
    }

    [Test]
    public void should_preserve_sparse_pool_public_api()
    {
        MempoolTransaction fullTx = BuildBlobTx();
        LightTransaction lightTx = new(fullTx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(typeof(ITxPool).GetMethod(nameof(ITxPool.MergeBlobCells), [typeof(Hash256), typeof(BlobCellMask), typeof(byte[][])]), Is.Not.Null);
            Assert.That(typeof(BlobTxDistinctSortedPool).GetMethod(nameof(BlobTxDistinctSortedPool.MergeCells), [typeof(ValueHash256), typeof(BlobCellMask), typeof(byte[][])]), Is.Not.Null);
            Assert.That(lightTx.GetConsensusEncodingSize(), Is.EqualTo(fullTx.Transaction.GetLength()));
            Assert.That(lightTx.GetElidedNetworkEncodingSize(), Is.EqualTo(fullTx.GetElidedNetworkEncodingSize()));
        }
    }

    private static MempoolTransaction BuildBlobTx(ProofVersion proofVersion = ProofVersion.V1, int blobCount = 1) => Build.A.Transaction
        .WithShardBlobTxTypeAndFields(blobCount, spec: proofVersion is ProofVersion.V1 ? Osaka.Instance : Cancun.Instance)
        .WithMaxFeePerGas(1.GWei)
        .WithMaxPriorityFeePerGas(1.GWei)
        .WithNonce(0UL)
        .SignedAndResolved()
        .MempoolTestObject;

    private static byte[] EncodeLegacy(
        MempoolTransaction tx,
        bool includeProofVersion,
        BlobCellMask? cellMask = null,
        int? persistedSize = null,
        byte? sizeFormatVersion = null)
    {
        int length = Rlp.LengthOf(tx.Timestamp)
            + Rlp.LengthOf(tx.SenderAddress)
            + Rlp.LengthOf(tx.Nonce)
            + Rlp.LengthOf(tx.Hash)
            + Rlp.LengthOf(tx.Value)
            + Rlp.LengthOf(tx.GasLimit)
            + Rlp.LengthOf(tx.GasPrice)
            + Rlp.LengthOf(tx.DecodedMaxFeePerGas)
            + Rlp.LengthOf(tx.MaxFeePerBlobGas.GetValueOrDefault())
            + Rlp.LengthOf(tx.BlobVersionedHashes!)
            + Rlp.LengthOf(tx.PoolIndex)
            + Rlp.LengthOf(tx.GetLength())
            + (includeProofVersion ? Rlp.LengthOf(sizeof(byte)) : 0)
            + (cellMask is null ? 0 : Rlp.LengthOfByteString(BlobCellMask.FixedByteLength, firstByte: 0))
            + (persistedSize is null ? 0 : Rlp.LengthOf(persistedSize.Value))
            + (sizeFormatVersion is null ? 0 : Rlp.LengthOf(sizeFormatVersion.Value));

        byte[] bytes = new byte[length];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        writer.Encode(tx.Timestamp);
        writer.Encode(tx.SenderAddress);
        writer.Encode(tx.Nonce);
        writer.Encode(tx.Hash);
        writer.Encode(in tx.ValueRef);
        writer.Encode(tx.GasLimit);
        writer.Encode(tx.GasPrice);
        writer.Encode(tx.DecodedMaxFeePerGas);
        writer.Encode(tx.MaxFeePerBlobGas.GetValueOrDefault());
        writer.Encode(tx.BlobVersionedHashes!);
        writer.Encode(tx.PoolIndex);
        writer.Encode(tx.GetLength());
        if (includeProofVersion)
        {
            writer.Encode((byte)ProofVersion.V1);
        }

        if (cellMask is { } availableCellMask)
        {
            Span<byte> maskBytes = stackalloc byte[BlobCellMask.FixedByteLength];
            availableCellMask.WriteTo(maskBytes);
            writer.Encode(maskBytes);
        }

        if (persistedSize is { } networkSize)
        {
            writer.Encode(networkSize);
        }

        if (sizeFormatVersion is { } formatVersion)
        {
            writer.Encode(formatVersion);
        }

        return bytes;
    }
}
