// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.ObjectPool;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;
using Nethermind.Specs.Forks;
using Nethermind.State.Proofs;
using Nethermind.Trie;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Proofs;

[TestFixture(true)]
[TestFixture(false)]
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class TxTrieTests(bool useEip2718)
{
    private readonly IReleaseSpec _releaseSpec = useEip2718 ? Berlin.Instance : MuirGlacier.Instance;

    private static readonly int[] MultiBlockLengths = [1, 20, 31, 32, 100, 124, 125, 132, 133, 134, 135, 261, 262, 263, 264, 300, 1000, 2164, 2165, 8192];

    private static readonly int[] RootCounts = [0, 1, 2, 7, 8, 9, 15, 16, 17, 18, 19, 20, 21, 22, 23, 31, 32, 33, 63, 64, 65, 79, 80, 81, 127, 128, 129, 143, 144, 145, 255, 256, 257, 271, 272, 273, 4096];

    [Test]
    public void Sequential_multi_block_batch_requires_all_items_to_be_eligible(
        [Values(8, 17, 40, 64)] int count, [Values(124, 125, 2164, 2165)] int otherLength,
        [Values] bool multiBlock)
    {
        byte[][] values = new byte[count][];
        Array.Fill(values, new byte[otherLength]);
        values[1] = new byte[500];
        IndexedTrieRoot.Calculator<byte[], TestValueEncoder> calculator = new(values, new(multiBlock));
        Assert.That(calculator.TryGetMultiBlockLengths(new int[count]),
            Is.EqualTo(otherLength is > 124 and <= 2164));

        using TrackingCappedArrayPool pool = new();
        TxTrie expected = new(ReadOnlySpan<Transaction>.Empty, bufferPool: pool, canBeParallel: false);
        for (int i = 0; i < count; i++) expected.Set(Rlp.Encode(i), values[i]);
        expected.UpdateRootHash(canBeParallel: false);
        Assert.That(calculator.Calculate(minItemsForParallel: IndexedTrieRoot.MinReceiptsForParallelRootHash),
            Is.EqualTo(expected.RootHash));
    }

    [Test]
    public void Sequential_multi_block_batch_computes_each_length_once(
        [Values(8, 16, 17, 64)] int count, [Values] bool multiBlock) =>
        AssertRootAndLengthCalls(count, multiBlock, -1, 0, true);

    [Test]
    public void Mixed_root_reuses_lengths_when_batch_admission_fails(
        [Values(17, 64)] int count, [Values] bool multiBlock, [Values(0, 1)] int outlierIndex,
        [Values(124, 2165)] int outlierLength, [Values] bool canBeParallel) =>
        AssertRootAndLengthCalls(count, multiBlock, outlierIndex, outlierLength, canBeParallel);

    [Test]
    public void Parallel_multi_block_batch_computes_each_length_once(
        [Values(65, 129, 255, 257)] int count, [Values(-1, 0, 1, 17)] int outlierIndex,
        [Values(124, 2165)] int outlierLength, [Values] bool allOtherValuesEligible) =>
        AssertRootAndLengthCalls(count, true, outlierIndex, outlierLength, true, allOtherValuesEligible);

    private static void AssertRootAndLengthCalls(int count, bool multiBlock, int outlierIndex, int outlierLength, bool canBeParallel, bool allOtherValuesEligible = false)
    {
        if (KeccakHash.MaxBatchWidth == 0) Assert.Ignore("Requires a Keccak batch kernel.");
        byte[][] values = new byte[count][];
        int[] lengthCalls = new int[count];
        using TrackingCappedArrayPool pool = new();
        TxTrie expected = new(ReadOnlySpan<Transaction>.Empty, bufferPool: pool, canBeParallel: false);
        for (int i = 0; i < count; i++)
        {
            byte[] value = new byte[i == outlierIndex ? outlierLength : 125 + (allOtherValuesEligible ? i % 120 : i) * 17];
            BinaryPrimitives.WriteInt32LittleEndian(value, i);
            values[i] = value;
            expected.Set(Rlp.Encode(i), value);
        }
        expected.UpdateRootHash(canBeParallel: false);

        Hash256 actual = new IndexedTrieRoot.Calculator<byte[], TestValueEncoder>(values, new(multiBlock, lengthCalls))
            .Calculate(canBeParallel, IndexedTrieRoot.MinReceiptsForParallelRootHash);
        using (Assert.EnterMultipleScope())
        {
            if (multiBlock || outlierIndex < 0) Assert.That(lengthCalls, Is.All.EqualTo(1));
            else Assert.That(lengthCalls, Is.All.LessThanOrEqualTo(1).And.Some.EqualTo(1));
            Assert.That(actual, Is.EqualTo(expected.RootHash));
        }
    }

    [Test]
    public void Encoded_leaf_length_takes_precedence_over_length_hint(
        [Values(8, 17, 64, 65)] int count, [Values(124, 136, 2165)] int actualLength,
        [Values(125, 2164)] int reportedLength)
    {
        byte[][] values = new byte[count][];
        Random random = new(4231);
        using TrackingCappedArrayPool pool = new();
        TxTrie expected = new(ReadOnlySpan<Transaction>.Empty, bufferPool: pool, canBeParallel: false);
        for (int i = 0; i < count; i++)
        {
            byte[] value = new byte[actualLength];
            random.NextBytes(value);
            values[i] = value;
            expected.Set(Rlp.Encode(i), value);
        }
        expected.UpdateRootHash(canBeParallel: false);

        Hash256 actual = new IndexedTrieRoot.Calculator<byte[], TestValueEncoder>(values, new(false, reportedLength: reportedLength)).Calculate();

        Assert.That(actual, Is.EqualTo(expected.RootHash));
    }

    [Test]
    public void Terminal_branch_batches_include_eligible_tail(
        [Values(144, 160, 176, 200, 256, 272, 400)] int count)
    {
        if (KeccakHash.MaxBatchWidth == 0) Assert.Ignore("Requires a Keccak batch kernel.");
        byte[][] values = new byte[count][];
        IndexedTrieRoot.NodeReference[] references = new IndexedTrieRoot.NodeReference[count];
        for (int i = 0; i < count; i++)
            references[i] = new(ValueKeccak.Compute(BitConverter.GetBytes(i)), Keccak.Size);
        IndexedTrieRoot.NodeReference[] original = (IndexedTrieRoot.NodeReference[])references.Clone();
        IndexedTrieRoot.Calculator<byte[], TestValueEncoder> calculator = new(values, default);
        calculator.BatchTerminalBranches(references);

        int eligible = count / 16 - 1;
        // A cleared hash-kernel lane costs nothing extra, so only a lone leftover (remainder 1) stays unbatched.
        int branchBatchSize = KeccakHash.MaxBatchWidth;
        int expectedBatched = eligible - (eligible % branchBatchSize == 1 ? 1 : 0);
        Assert.That(references.Count(reference => reference.Length == -Keccak.Size), Is.EqualTo(expectedBatched));
        byte[] branch = new byte[KeccakHash.Hash532InputLength];
        for (int i = 0; i < count; i++)
        {
            if (references[i].Length != -Keccak.Size)
            {
                Assert.That(references[i], Is.EqualTo(original[i]));
                continue;
            }
            RlpWriter writer = RlpWriter.ContentWriter(branch);
            writer.StartSequence(16 * Rlp.LengthOfKeccakRlp + 1);
            for (int j = 0; j < 16; j++) writer.Encode(original[i + j].Value);
            writer.Encode(ReadOnlySpan<byte>.Empty);
            Assert.That(references[i].Value, Is.EqualTo(ValueKeccak.Compute(branch)));
        }
    }

    [Test]
    public void Terminal_branch_batch_excludes_group_with_one_unhashed_child(
        [Values(1, 4, 7)] int groupIndex, [Values(0, 7, 15)] int childOffset)
    {
        if (KeccakHash.MaxBatchWidth == 0) Assert.Ignore("Requires a Keccak batch kernel.");
        // 128 / 16 - 1 = 7 groups, all below the position-127 remap kink, so every group start is 16 * k - 1.
        const int count = 128;
        byte[][] values = new byte[count][];
        IndexedTrieRoot.NodeReference[] references = new IndexedTrieRoot.NodeReference[count];
        for (int i = 0; i < count; i++)
            references[i] = new(ValueKeccak.Compute(BitConverter.GetBytes(i)), Keccak.Size);
        IndexedTrieRoot.NodeReference[] original = (IndexedTrieRoot.NodeReference[])references.Clone();

        int excludedGroupStart = 16 * groupIndex - 1;
        int shortPosition = excludedGroupStart + childOffset;
        references[shortPosition] = new(references[shortPosition].Value, 5);

        IndexedTrieRoot.Calculator<byte[], TestValueEncoder> calculator = new(values, default);
        calculator.BatchTerminalBranches(references);

        // One group is disqualified out of the 7 that would otherwise all batch, leaving six eligible branches.
        Assert.That(references.Count(reference => reference.Length == -Keccak.Size), Is.EqualTo(6));
        byte[] branch = new byte[KeccakHash.Hash532InputLength];
        for (int k = 1; k <= 7; k++)
        {
            int start = 16 * k - 1;
            if (start == excludedGroupStart)
            {
                for (int j = 0; j < 16; j++)
                {
                    IndexedTrieRoot.NodeReference expectedChild = start + j == shortPosition
                        ? new(original[shortPosition].Value, 5)
                        : original[start + j];
                    Assert.That(references[start + j], Is.EqualTo(expectedChild),
                        "A group with one unhashed child must fall back to per-node hashing, unchanged.");
                }
                continue;
            }
            RlpWriter writer = RlpWriter.ContentWriter(branch);
            writer.StartSequence(16 * Rlp.LengthOfKeccakRlp + 1);
            for (int j = 0; j < 16; j++) writer.Encode(original[start + j].Value);
            writer.Encode(ReadOnlySpan<byte>.Empty);
            Assert.That(references[start].Length, Is.EqualTo(-Keccak.Size));
            Assert.That(references[start].Value, Is.EqualTo(ValueKeccak.Compute(branch)));
        }
    }

    private readonly struct TestValueEncoder(bool multiBlock, int[]? lengthCalls = null, int? reportedLength = null) : IndexedTrieRoot.IValueEncoder<byte[]>
    {
        public IndexedTrieRoot.LeafBatching Batching => multiBlock ? IndexedTrieRoot.LeafBatching.MultiBlock : IndexedTrieRoot.LeafBatching.Encoded;
        public void PreparePositions(ReadOnlySpan<byte[]> items, int start, int end) { }
        public ReadOnlySpan<byte> GetEncodedValue(byte[] item) => multiBlock ? default : item;
        public int GetLength(byte[] item)
        {
            if (lengthCalls is not null) Interlocked.Increment(ref lengthCalls[BinaryPrimitives.ReadInt32LittleEndian(item)]);
            return reportedLength ?? item.Length;
        }
        public void Encode(ref RlpWriter writer, byte[] item) => writer.WriteEncoded(item);
    }

    [Test]
    public void Root_matches_mutable_trie([ValueSource(nameof(RootCounts))] int count, [Values] bool cached)
    {
        Transaction[] transactions = new Transaction[count];
        byte[][] encoded = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            Transaction transaction = Build.A.Transaction.WithNonce(i).WithType(useEip2718 ? (TxType)(i % 5) : TxType.Legacy)
                .WithData(new byte[i % 128]).WithBlobVersionedHashes(1).WithMaxFeePerBlobGas(1).WithAuthorizationCodeIfAuthorizationListTx()
                .WithSignature(new Signature(new byte[64], 0)).TestObject;
            encoded[i] = Rlp.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
            if (cached) transaction.SetPreHashMemoryNoLock(encoded[i]);
            transactions[i] = transaction;
        }

        bool compareProofs = count is > 0 and <= 273;
        using TrackingCappedArrayPool pool = new();
        TxTrie expectedTrie = new(transactions, canBuildProof: compareProofs, bufferPool: pool, canBeParallel: false);
        Hash256 expected = expectedTrie.RootHash;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TxTrie.CalculateRoot(transactions), Is.EqualTo(expected));
            Assert.That(TxTrie.CalculateRoot(transactions, canBeParallel: false), Is.EqualTo(expected));
            Assert.That(TxTrie.CalculateRoot(encoded), Is.EqualTo(expected));
            if (count == 0)
            {
                Assert.That(TxTrie.CalculateProof(transactions, 0), Is.Empty);
            }
            else if (compareProofs)
            {
                foreach (int index in (ReadOnlySpan<int>)[0, count / 2, count - 1])
                {
                    Assert.That(TxTrie.CalculateProof(transactions, index), Is.EqualTo(expectedTrie.BuildProof(index)), $"proof nodes at {index}");
                }
            }
        }
        if (count > 0) VerifyProof(TxTrie.CalculateProof(transactions, count / 2), TxTrie.CalculateRoot(transactions));
    }

    [Test]
    public void Frame_transaction_leaf_is_the_typed_ssz_root([Values(2, 128)] int count, [Values] bool encodedOnly)
    {
        Transaction regular = Build.A.Transaction.WithType(useEip2718 ? TxType.EIP1559 : TxType.Legacy).Signed().TestObject;
        byte[] regularRlp = Rlp.Encode(regular, RlpBehaviors.SkipTypedWrapping);
        byte[] frameRlp = Bytes.FromHexString(FrameTxSszTests.NoProofsTransaction);
        Transaction frame = encodedOnly
            ? new Transaction { Type = TxType.FrameTx }
            : TxDecoder.Instance.DecodeCompleteNotNull(frameRlp, RlpBehaviors.SkipTypedWrapping);
        if (encodedOnly) frame.SetPreHashMemoryNoLock(frameRlp);

        Transaction[] transactions = Enumerable.Repeat(regular, count).ToArray();
        byte[][] encoded = Enumerable.Repeat(regularRlp, count).ToArray();
        transactions[1] = frame;
        encoded[1] = frameRlp;

        byte[] frameLeaf = [0x06, .. Bytes.FromHexString(FrameTxSszTests.NoProofsRoot)];
        PatriciaTree expected = new();
        for (int i = 0; i < count; i++) expected.Set(Rlp.Encode(i), i == 1 ? frameLeaf : regularRlp);
        expected.UpdateRootHash();

        using TrackingCappedArrayPool pool = new();
        TxTrie trie = new(transactions, canBuildProof: true, bufferPool: pool);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trie.RootHash, Is.EqualTo(expected.RootHash));
            Assert.That(TxTrie.CalculateRoot(transactions), Is.EqualTo(expected.RootHash));
            Assert.That(TxTrie.CalculateRoot(encoded), Is.EqualTo(expected.RootHash));
            Assert.That(TxTrie.CalculateProof(transactions, 1), Is.EqualTo(trie.BuildProof(1)));
        }

        encoded[0] = [];
        expected.Set(Rlp.Encode(0), encoded[0]);
        expected.UpdateRootHash();
        Assert.That(TxTrie.CalculateRoot(encoded), Is.EqualTo(expected.RootHash));
    }

    private static byte[] EncodeFrame(Transaction tx) => TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping);

    private static byte[] FrameWithProof()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA));
        tx.NonceKeys = [1];
        tx.BlobVersionedHashes = [new byte[Hash256.Size]];
        return EncodeFrame(tx);
    }

    [Test]
    public void Warm_frame_root_matches_fresh_decode_and_encoding([Values] bool proof)
    {
        byte[] encoded = proof ? FrameWithProof() : Bytes.FromHexString(FrameTxSszTests.NoProofsTransaction);
        Transaction warm = TxDecoder.Instance.DecodeCompleteNotNull(encoded, RlpBehaviors.SkipTypedWrapping);
        Transaction fresh = TxDecoder.Instance.DecodeCompleteNotNull(encoded, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes);
        if (!proof)
        {
            warm.NonceKeys = [];
            warm.BlobVersionedHashes = null;
        }
        Hash256 root = TxTrie.CalculateRoot([warm]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warm.TryGetFrameRoot(stackalloc byte[FrameTxSsz.RootLength]), Is.True);
            Assert.That(warm.TryGetFrameRoot(stackalloc byte[FrameTxSsz.RootLength - 1]), Is.False);
            Assert.That(fresh.TryGetFrameRoot(stackalloc byte[FrameTxSsz.RootLength]), Is.False);
            Assert.That(root, Is.EqualTo(TxTrie.CalculateRoot([fresh])));
            Assert.That(root, Is.EqualTo(TxTrie.CalculateRoot([encoded])));
        }
    }

    [Test]
    public void Encoded_root_reuses_warm_frame_root_and_keeps_other_encodings([Values] bool warm)
    {
        byte[] encoded = FrameWithProof();
        byte[] other = Bytes.FromHexString(FrameTxSszTests.NoProofsTransaction);
        Transaction frame = TxDecoder.Instance.DecodeCompleteNotNull(encoded, RlpBehaviors.SkipTypedWrapping | (warm ? RlpBehaviors.None : RlpBehaviors.ExcludeHashes));
        Transaction ordinary = Build.A.Transaction.WithNonce(1).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        byte[] ordinaryEncoded = EncodeFrame(ordinary);
        Hash256 expected = TxTrie.CalculateRoot([ordinary, frame]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TxTrie.CalculateRoot([ordinaryEncoded, encoded], [ordinary, frame]), Is.EqualTo(expected));
            Assert.That(TxTrie.CalculateRoot([ordinaryEncoded, other], [ordinary, frame]),
                warm ? Is.EqualTo(expected) : Is.Not.EqualTo(expected));
            Assert.That(TxTrie.CalculateRoot([other, ordinaryEncoded], [frame, ordinary]),
                warm ? Is.EqualTo(TxTrie.CalculateRoot([frame, ordinary])) : Is.Not.EqualTo(TxTrie.CalculateRoot([frame, ordinary])));
            Assert.That(TxTrie.CalculateRoot([ordinaryEncoded, []], [ordinary, frame]), Is.EqualTo(TxTrie.CalculateRoot([ordinaryEncoded, []])));
        }
    }

    [Test]
    public void Encoded_root_with_a_frame_does_not_allocate_a_pair_per_transaction()
    {
        const int count = 1024;
        byte[] encodedFrame = FrameWithProof();
        Transaction frame = TxDecoder.Instance.DecodeCompleteNotNull(encodedFrame, RlpBehaviors.SkipTypedWrapping);
        Transaction ordinary = Build.A.Transaction.WithNonce(1).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        byte[] ordinaryEncoded = EncodeFrame(ordinary);
        byte[][] plain = new byte[count][];
        byte[][] mixed = new byte[count][];
        Transaction[] transactions = new Transaction[count];
        Array.Fill(plain, ordinaryEncoded);
        Array.Fill(mixed, ordinaryEncoded);
        Array.Fill(transactions, ordinary);
        mixed[0] = encodedFrame;
        transactions[0] = frame;
        TxTrie.CalculateRoot(plain, transactions);
        TxTrie.CalculateRoot(mixed, transactions);

        long before = GC.GetAllocatedBytesForCurrentThread();
        TxTrie.CalculateRoot(plain, transactions);
        long plainBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        TxTrie.CalculateRoot(mixed, transactions);
        long mixedBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(mixedBytes - plainBytes, Is.LessThan(count * 8));
    }

    private static IEnumerable<TestCaseData> FrameRootChanges()
    {
        foreach (string source in new[] { "decoded", "copy", "copyHash", "shallow", "pooled" })
        {
            TestCaseData Change(string name, Action<Transaction> change) => new TestCaseData(source, change).SetArgDisplayNames(source, name);

            yield return Change("chainId", tx => tx.ChainId++);
            yield return Change("nonce", tx => tx.Nonce++);
            yield return Change("sender", tx => tx.SenderAddress = TestItem.AddressB);
            yield return Change("gasPrice", tx => tx.GasPrice++);
            yield return Change("maxFee", tx => tx.MaxFee++);
            yield return Change("frames", tx => tx.Frames = [FrameTxTestFrames.SelfVerify()]);
            yield return Change("proof", tx => FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA));
            yield return Change("keys", tx => tx.NonceKeys = [2]);
            yield return Change("key", tx => tx.NonceKeys.AsSpan()[0]++);
            yield return Change("blobs", tx => tx.BlobVersionedHashes = [TestItem.KeccakA.Bytes.ToArray()]);
            yield return Change("blobByte", tx => tx.BlobVersionedHashes.AsSpan()[0].AsSpan()[1]++);
        }
    }

    [TestCaseSource(nameof(FrameRootChanges))]
    public void Frame_root_tracks_changes(string source, Action<Transaction> change)
    {
        byte[] encoded = FrameWithProof();
        Transaction decoded = TxDecoder.Instance.DecodeCompleteNotNull(encoded, RlpBehaviors.SkipTypedWrapping);
        Transaction tx = decoded;
        if (source == "shallow") tx = decoded.ShallowCopy();
        else if (source is "copy" or "copyHash")
        {
            tx = new Transaction();
            decoded.CopyTo(tx, copyHash: source == "copyHash");
        }
        else if (source == "pooled")
        {
            DefaultObjectPool<Transaction> pool = new(new Transaction.PoolPolicy());
            pool.Return(decoded);
            Transaction? reused = pool.Get();
            Assert.That(reused.TryGetFrameRoot(stackalloc byte[FrameTxSsz.RootLength]), Is.False);
            RlpReader reader = new(encoded);
            TxDecoder.Instance.Decode(ref reader, ref reused, RlpBehaviors.SkipTypedWrapping);
            Assert.That(reused, Is.SameAs(decoded));
        }

        Assert.That(tx.TryGetFrameRoot(stackalloc byte[FrameTxSsz.RootLength]), Is.True);
        change(tx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.TryGetFrameRoot(stackalloc byte[FrameTxSsz.RootLength]), Is.False);
            Assert.That(TxTrie.CalculateRoot([tx]), Is.EqualTo(TxTrie.CalculateRoot([EncodeFrame(tx)])));
        }
    }

    [Test]
    public void Malformed_frame_payload_cannot_be_used_as_a_trie_leaf([Values(1, 65)] int count)
    {
        byte[][] encoded = Enumerable.Repeat(new byte[] { 1 }, count).ToArray();
        encoded[^1] = [(byte)TxType.FrameTx, Rlp.EmptyListByte];
        Assert.Throws<RlpReaderException>(() => TxTrie.CalculateRoot(encoded));
    }

    [Test]
    public void Encoded_root_matches_mutable_trie([ValueSource(nameof(RootCounts))] int count, [Values] bool sparse,
        [Values(-1, 0, 124, 125, 136, 300, 2164, 2165, 8192)] int valueLength)
    {
        byte[][] encoded = new byte[count][];
        Random random = new(42);
        using TrackingCappedArrayPool pool = new();
        TxTrie trie = new(ReadOnlySpan<Transaction>.Empty, bufferPool: pool, canBeParallel: false);
        for (int i = 0; i < count; i++)
        {
            // Include unprefixed bytes, inline nodes, and the 32/56-byte RLP boundaries.
            int length = valueLength == -1 ? MultiBlockLengths[i % MultiBlockLengths.Length] : valueLength == 0 ? i % 65 + 1 : valueLength;
            byte[] value = new byte[sparse && i % 3 == 0 ? 0 : length];
            random.NextBytes(value);
            // A 0x06 envelope must contain a decodable frame transaction.
            if (value is [(byte)TxType.FrameTx, ..]) value[0] = (byte)TxType.EIP1559;
            encoded[i] = sparse && i % 6 == 0 ? null! : value;
            trie.Set(Rlp.Encode(i), value);
        }
        trie.UpdateRootHash(canBeParallel: false);

        Assert.That(TxTrie.CalculateRoot(encoded), Is.EqualTo(trie.RootHash));
    }

    [TestCase(65535)]
    [TestCase(65536)]
    [TestCase(65537)]
    [NonParallelizable]
    public void Encoded_root_handles_three_byte_indices(int count)
    {
        byte[][] encoded = new byte[count][];
        Array.Fill(encoded, new byte[] { 1 });
        using TrackingCappedArrayPool pool = new();
        TxTrie trie = new(ReadOnlySpan<Transaction>.Empty, bufferPool: pool, canBeParallel: false);
        for (int i = 0; i < count; i++) trie.Set(Rlp.Encode(i), encoded[i]);
        trie.UpdateRootHash(canBeParallel: false);

        Assert.That(TxTrie.CalculateRoot(encoded), Is.EqualTo(trie.RootHash));
    }

    [TestCase(1)]
    [TestCase(128)]
    public void Cached_rlp_slice_takes_precedence_and_is_preserved(int count)
    {
        Transaction transaction = Build.A.Transaction.TestObject;
        byte[] encoded = Rlp.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
        byte[] buffer = new byte[encoded.Length + 2];
        buffer[0] = buffer[^1] = 0xff;
        encoded.CopyTo(buffer.AsSpan(1));
        transaction.SetPreHashMemoryNoLock(buffer.AsMemory(1, encoded.Length));
        transaction.Type = (TxType)127;
        Transaction[] transactions = new Transaction[count];
        byte[][] values = new byte[count][];
        Array.Fill(transactions, transaction);
        Array.Fill(values, encoded);

        Hash256 root = TxTrie.CalculateRoot(transactions);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(root, Is.EqualTo(TxTrie.CalculateRoot(values)));
            Assert.That(buffer.AsSpan(1, encoded.Length), Is.SequenceEqualTo(encoded));
            Assert.That(buffer[0], Is.EqualTo(0xff));
            Assert.That(buffer[^1], Is.EqualTo(0xff));
        }
    }

    [TestCase(1)]
    [TestCase(128)]
    public void Encoding_failure_does_not_affect_the_next_root(int count)
    {
        Transaction transaction = Build.A.Transaction.TestObject;
        Transaction[] transactions = new Transaction[count];
        Array.Fill(transactions, Build.A.Transaction.TestObject);
        transactions[^1] = transaction;
        Hash256 expected = TxTrie.CalculateRoot(transactions);
        transaction.Type = (TxType)127;
        Assert.Throws<RlpReaderException>(() => TxTrie.CalculateRoot(transactions));

        transaction.Type = TxType.Legacy;
        Assert.That(TxTrie.CalculateRoot(transactions), Is.EqualTo(expected));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_calculate_root()
    {
        Block block = Build.A.Block.WithTransactions(Build.A.Transaction.TestObject).TestObject;
        Hash256 rootHash = TxTrie.CalculateRoot(block.Transactions);

        if (_releaseSpec == Berlin.Instance)
        {
            Assert.That(rootHash.ToString(), Is.EqualTo("0x29cc403075ed3d1d6af940d577125cc378ee5a26f7746cbaf87f1cf4a38258b5"));
        }
        else
        {
            Assert.That(rootHash.ToString(), Is.EqualTo("0x29cc403075ed3d1d6af940d577125cc378ee5a26f7746cbaf87f1cf4a38258b5"));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_collect_proof_trie_case_1()
    {
        Block block = Build.A.Block.WithTransactions(Build.A.Transaction.TestObject).TestObject;
        using TrackingCappedArrayPool pool = new();
        TxTrie txTrie = new(block.Transactions, true, pool);
        byte[][] proof = txTrie.BuildProof(0);

        txTrie.UpdateRootHash();
        VerifyProof(proof, TxTrie.CalculateRoot(block.Transactions));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_collect_proof_with_trie_case_2()
    {
        Block block = Build.A.Block.WithTransactions(Build.A.Transaction.TestObject, Build.A.Transaction.TestObject).TestObject;
        using TrackingCappedArrayPool pool = new();
        TxTrie txTrie = new(block.Transactions, true, pool);
        byte[][] proof = txTrie.BuildProof(0);
        Assert.That(proof.Length, Is.EqualTo(2));

        txTrie.UpdateRootHash();
        VerifyProof(proof, TxTrie.CalculateRoot(block.Transactions));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_collect_proof_with_trie_case_3_modified()
    {
        Block block = Build.A.Block.WithTransactions(Enumerable.Repeat(Build.A.Transaction.TestObject, 1000).ToArray()).TestObject;
        using TrackingCappedArrayPool pool = new();
        TxTrie txTrie = new(block.Transactions, true, pool);

        txTrie.UpdateRootHash();
        Hash256 streamedRoot = TxTrie.CalculateRoot(block.Transactions);
        for (int i = 0; i < 1000; i++)
        {
            byte[][] proof = txTrie.BuildProof(i);
            VerifyProof(proof, streamedRoot);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Encoded_and_decoded_transaction_paths_have_same_root()
    {
        Transaction[] transactions =
        [
            Build.A.Transaction.WithNonce(1).WithType(TxType.Legacy).Signed().TestObject,
            Build.A.Transaction.WithNonce(2).WithType(useEip2718 ? TxType.EIP1559 : TxType.Legacy).Signed().TestObject,
            Build.A.Transaction.WithNonce(3).WithType(useEip2718 ? TxType.AccessList : TxType.Legacy).Signed().TestObject,
        ];

        byte[][] encodedTransactions = transactions
            .Select(static tx => Rlp.Encode(tx, RlpBehaviors.SkipTypedWrapping))
            .ToArray();

        Hash256 decodedRoot = TxTrie.CalculateRoot(transactions);
        Hash256 encodedRoot = TxTrie.CalculateRoot(encodedTransactions);

        Assert.That(encodedRoot, Is.EqualTo(decodedRoot));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Parallel_and_non_parallel_root_hashing_produce_same_root()
    {
        const int txCount = 100;
        Transaction[] transactions = new Transaction[txCount];
        for (uint i = 0; i < txCount; i++)
        {
            transactions[i] = Build.A.Transaction.WithNonce(i + 1).Signed().TestObject;
        }

        using TrackingCappedArrayPool pool = new();
        TxTrie txTrie = new(transactions, canBuildProof: false, pool);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TxTrie.CalculateRoot(transactions, canBeParallel: true), Is.EqualTo(txTrie.RootHash));
            Assert.That(TxTrie.CalculateRoot(transactions, canBeParallel: false), Is.EqualTo(txTrie.RootHash));
        }
    }

    private static void VerifyProof(byte[][] proof, Hash256 txRoot)
    {
        for (int i = proof.Length; i > 0; i--)
        {
            Hash256 proofHash = Keccak.Compute(proof[i - 1]);
            if (i > 1)
            {
                if (!proof[i - 2].ToHexString().Contains(proofHash.ToString(false)))
                {
                    throw new InvalidDataException();
                }
            }
            else
            {
                if (proofHash != txRoot)
                {
                    throw new InvalidDataException();
                }
            }
        }
    }
}

[NonParallelizable]
public class TxTrieCodecTests
{
    [Test]
    public void Registered_codec_encodes_on_the_caller_thread([Values(1, 128)] int count, [Values] bool canBeParallel)
    {
        using TestTxDecoder decoder = new();
        Transaction[] transactions = new Transaction[count];
        Array.Fill(transactions, Build.A.Transaction.WithType(decoder.Type).TestObject);
        using TrackingCappedArrayPool pool = new();
        TxTrie expectedTrie = new(transactions, canBuildProof: true, bufferPool: pool, canBeParallel: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TxTrie.CalculateRoot(transactions, canBeParallel), Is.EqualTo(expectedTrie.RootHash));
            if (canBeParallel)
            {
                Assert.That(TxTrie.CalculateProof(transactions, count - 1), Is.EqualTo(expectedTrie.BuildProof(count - 1)));
            }
        }
    }

    [Test]
    public void Cached_encoding_survives_codec_releasing_it([Values] bool canBeParallel, [Values(0, 127)] int codecIndex)
    {
        using TestTxDecoder decoder = new();
        Transaction cached = Build.A.Transaction.TestObject;
        using OverwritingMemoryOwner owner = new(Rlp.Encode(cached, RlpBehaviors.SkipTypedWrapping));
        cached.SetPreHashMemoryNoLock(owner.Memory, owner);
        Transaction[] transactions = new Transaction[128];
        Array.Fill(transactions, Build.A.Transaction.TestObject);
        transactions[1] = cached;
        transactions[codecIndex] = Build.A.Transaction.WithType(decoder.Type).TestObject;
        using TrackingCappedArrayPool pool = new();
        Hash256 expected = new TxTrie(transactions, bufferPool: pool, canBeParallel: false).RootHash;
        decoder.OnEncode = () => Assert.That(cached.Hash, Is.Not.Null);

        Hash256 actual = TxTrie.CalculateRoot(transactions, canBeParallel);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(owner.Disposed, Is.True);
            Assert.That(actual, Is.EqualTo(expected));
        }
    }

    [Test]
    public void Encoding_failure_returns_the_scratch_rental()
    {
        if (Nethermind.Core.Cpu.RuntimeInformation.IsSingleProcessor)
            Assert.Ignore("The single-processor path does not rent batch scratch.");

        using TestTxDecoder decoder = new();
        Transaction[] transactions = new Transaction[128];
        Array.Fill(transactions, Build.A.Transaction.WithType(decoder.Type).TestObject);
        int length = transactions.Length * decoder.GetLength(transactions[0], RlpBehaviors.SkipTypedWrapping);
        byte[] scratch = ArrayPool<byte>.Shared.Rent(length);
        ArrayPool<byte>.Shared.Return(scratch);
        int calls = 0;
        decoder.OnEncode = () =>
        {
            if (++calls == 2) throw new InvalidDataException("Encoding failed after scratch was rented.");
        };

        Assert.Throws<InvalidDataException>(() => TxTrie.CalculateRoot(transactions));

        byte[] returned = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Assert.That(returned, Is.SameAs(scratch));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(returned);
        }
        decoder.OnEncode = null;
        using TrackingCappedArrayPool pool = new();
        Assert.That(TxTrie.CalculateRoot(transactions),
            Is.EqualTo(new TxTrie(transactions, bufferPool: pool, canBeParallel: false).RootHash));
    }

    private sealed class OverwritingMemoryOwner(byte[] bytes) : IMemoryOwner<byte>
    {
        public Memory<byte> Memory => bytes;
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            bytes.AsSpan().Fill(0xff);
        }
    }

    private sealed class TestTxDecoder : ITxDecoder, IDisposable
    {
        private readonly int _threadId = Environment.CurrentManagedThreadId;
        public TxType Type => (TxType)127;
        public Action? OnEncode { get; set; }

        public TestTxDecoder() => TxDecoder.Instance.RegisterDecoder(this);
        public void Dispose() => TxDecoder.Instance.RegisterDecoder(Type, null!);

        public void Decode(ref Transaction? transaction, ReadOnlySpan<byte> transactionSequence,
            ref RlpReader reader, Memory<byte> source, RlpBehaviors rlpBehaviors = RlpBehaviors.None) => throw new NotSupportedException();

        public int GetLength(Transaction transaction, RlpBehaviors rlpBehaviors, bool forSigning = false,
            bool isEip155Enabled = false, ulong chainId = 0)
        {
            Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(_threadId));
            return 3;
        }

        public void Encode(Transaction transaction, ref RlpWriter writer, RlpBehaviors rlpBehaviors = RlpBehaviors.None,
            bool forSigning = false, bool isEip155Enabled = false, ulong chainId = 0)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(_threadId));
                Assert.That(rlpBehaviors.HasFlag(RlpBehaviors.SkipTypedWrapping), Is.True);
            }
            writer.WriteByte((byte)Type);
            OnEncode?.Invoke();
            RlpSequence sequence = writer.StartSequence(1);
            writer.WriteByte(1);
            writer.EndSequence(sequence);
        }
    }
}
