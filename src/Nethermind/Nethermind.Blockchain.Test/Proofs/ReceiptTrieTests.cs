// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Threading;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State.Proofs;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Proofs;

[Parallelizable(ParallelScope.All)]
public class ReceiptTrieTests
{
    private static readonly ReceiptMessageDecoder _decoder = new();
    private static readonly int[] RootCounts = [0, 1, 2, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65, 79, 80, 81, 127, 128, 129, 143, 144, 145, 255, 256, 257, 271, 272, 273, 4096];
    private static readonly int[] InlineCounts = [1, 2, 3, 4, 8, 16, 128, 129, 144, 257];

    [Test]
    public void Direct_root_matches_mutable_trie(
        [ValueSource(nameof(RootCounts))] int count,
        [Values] bool eip658,
        [Values] bool skipStateAndStatus,
        [Values(99, 2176)] int dataLengthRange,
        [Values(0, 2)] int workers)
    {
        using ParallelUnbalancedWork.WorkerScope? scope = workers == 0 ? null : ParallelUnbalancedWork.BeginWorkerScope(workers);
        IReleaseSpec spec = eip658 ? Osaka.Instance : Frontier.Instance;
        TxReceipt[] receipts = new TxReceipt[count];
        Random random = new(42);
        for (int i = 0; i < count; i++)
        {
            byte[] data = new byte[i % dataLengthRange];
            random.NextBytes(data);
            receipts[i] = Build.A.Receipt.WithAllFieldsFilled.WithGasUsedTotal((ulong)(i + 1) * 21000)
                .WithStatusCode((byte)(i & 1)).WithTxType(eip658 ? (TxType)(i % 5) : TxType.Legacy)
                .WithLogs(new LogEntry(TestItem.AddressA, data, [TestItem.KeccakA, TestItem.KeccakB])).TestObject;
        }

        AssertRootMatches(spec, receipts, new ReceiptMessageDecoder(skipStateAndStatus));
    }

    [Test]
    public void PreparedRoot_WithDeferredBlooms_MatchesMutableTrie(
        [Values(18, 32, 33, 34, 64, 113, 127, 128, 129, 144, 145, 192, 193, 255, 256, 257, 4096)] int count,
        [Values(1, 2)] int workers)
    {
        using ParallelUnbalancedWork.WorkerScope scope = ParallelUnbalancedWork.BeginWorkerScope(workers);
        using ReceiptTrie.PreparedRoot root = new ReceiptTrie.PreparedRoot().Begin(count, Osaka.Instance, _decoder);
        for (int i = 0; i < count; i++)
        {
            root.Receipts[i] = CreateReceipt(i);
            if (i + 1 == root.NextReceiptCount && i + 1 < count)
            {
                root.PublishBatch();
                if (workers == 2) root.WaitForPrefix();
            }
        }
        root.StartSuffix();
        (Bloom bloom, Hash256 actual) = root.WaitForCompletion();

        TxReceipt[] reference = new TxReceipt[count];
        Bloom expectedBloom = new();
        for (int i = 0; i < count; i++)
        {
            reference[i] = CreateReceipt(i);
            reference[i].CalculateBloom();
            expectedBloom.Accumulate(reference[i].Bloom);
        }

        using TrackingCappedArrayPool pool = new();
        ReceiptTrie expected = new(Osaka.Instance, reference, _decoder, pool, canBeParallel: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bloom, Is.EqualTo(expectedBloom));
            Assert.That(actual, Is.EqualTo(expected.RootHash));
            Assert.That(root.Receipts.Select(static r => r.Bloom), Is.EqualTo(reference.Select(static r => r.Bloom)));
        }

        static TxReceipt CreateReceipt(int index) => new()
        {
            GasUsedTotal = (ulong)(index + 1) * 21000,
            StatusCode = (byte)(index & 1),
            TxType = (TxType)(index % 5),
            Logs = index % 3 == 1 ? [] : [new LogEntry(TestItem.AddressA, new byte[index % 2176], [TestItem.KeccakA])]
        };
    }

    [Test]
    public void PreparedRoot_WhenEncodingFails_CanProcessAnotherBlock([Values] bool failSuffix)
    {
        using ParallelUnbalancedWork.WorkerScope scope = ParallelUnbalancedWork.BeginWorkerScope(2);
        ReceiptTrie.PreparedRoot root = new();
        using (root.Begin(ReceiptTrie.PreparedRoot.MinimumReceiptCount, Osaka.Instance, _decoder))
        {
            Populate(root.Receipts);
            TxReceipt invalid = failSuffix ? root.Receipts[^1] : root.Receipts[1];
            invalid.Logs = null;
            root.PublishBatch();
            root.WaitForPrefix();
            root.StartSuffix();
            Assert.That(() => root.WaitForCompletion(), Throws.TypeOf<RlpReaderException>());
        }

        using (root.Begin(ReceiptTrie.PreparedRoot.MinimumReceiptCount + 1, Osaka.Instance, _decoder))
        {
            Populate(root.Receipts);
            root.PublishBatch();
            root.StartSuffix();
            Hash256 actual = root.WaitForCompletion().ReceiptsRoot;
            Assert.That(actual, Is.EqualTo(ReceiptTrie.CalculateRoot(Osaka.Instance, root.Receipts, _decoder)));
        }

        static void Populate(TxReceipt[] receipts)
        {
            for (int i = 0; i < receipts.Length; i++)
                receipts[i] = Build.A.Receipt.TestObject;
        }
    }

    [Test]
    public void PreparedRoot_QueuesOneWorkerAndSkipsUnpublishedReceipts()
    {
        Queue<IThreadPoolWorkItem> pending = new();
        using ParallelUnbalancedWork.WorkerScope scope = new(3, pending.Enqueue);
        using ReceiptTrie.PreparedRoot root = new ReceiptTrie.PreparedRoot().Begin(145, Osaka.Instance, _decoder);
        foreach (int end in new[] { 17, 33, 49, 65, 81, 97, 113, 128, 144 })
        {
            Assert.That(root.NextReceiptCount, Is.EqualTo(end));
            for (int i = 0; i < end; i++)
                root.Receipts[i] ??= Build.A.Receipt.TestObject;
            root.PublishBatch();
        }
        Assert.That(pending, Has.Count.EqualTo(1));
        pending.Dequeue().Execute();
        root.Receipts[^1] = Build.A.Receipt.TestObject;
        root.StartSuffix();
        Hash256 actual = root.WaitForCompletion().ReceiptsRoot;
        Assert.That(actual, Is.EqualTo(ReceiptTrie.CalculateRoot(Osaka.Instance, root.Receipts, _decoder)));
    }

    [Test]
    public void PreparedRoot_WhenTheSuffixFinishesFirst_ThePrefixWorkerBuildsTheRoot()
    {
        Queue<IThreadPoolWorkItem> pending = new();
        using ParallelUnbalancedWork.WorkerScope scope = new(2, pending.Enqueue);
        using ReceiptTrie.PreparedRoot root = new ReceiptTrie.PreparedRoot().Begin(18, Osaka.Instance, _decoder);
        for (int i = 0; i < root.Receipts.Length; i++)
            root.Receipts[i] = Build.A.Receipt.TestObject;
        root.PublishBatch();
        // Simulate a runner that took the callback but has not entered Execute yet.
        IThreadPoolWorkItem? prefix = root.TryTakePrefix();
        Assert.That(prefix, Is.Not.Null);
        try
        {
            root.StartSuffix();
            pending.Dequeue().Execute();
        }
        finally
        {
            prefix.Execute();
        }
        Hash256 actual = root.WaitForCompletion().ReceiptsRoot;
        Assert.That(actual, Is.EqualTo(ReceiptTrie.CalculateRoot(Osaka.Instance, root.Receipts, _decoder)));
    }

    [Test]
    public void PreparedRoot_AbandonedQueueDoesNotTouchTheNextBlock()
    {
        Queue<IThreadPoolWorkItem> pending = new();
        ReceiptTrie.PreparedRoot root = new();
        using (ParallelUnbalancedWork.WorkerScope scope = new(2, pending.Enqueue))
        using (root.Begin(33, Osaka.Instance, _decoder))
        {
            for (int i = 0; i < 17; i++)
                root.Receipts[i] = Build.A.Receipt.TestObject;
            root.PublishBatch();
        }

        using (ParallelUnbalancedWork.WorkerScope scope = new(2, static _ => { }))
        using (root.Begin(18, Osaka.Instance, _decoder))
        {
            for (int i = 0; i < root.Receipts.Length; i++)
                root.Receipts[i] = Build.A.Receipt.TestObject;
            root.PublishBatch();
            pending.Dequeue().Execute();
            root.StartSuffix();
            Hash256 actual = root.WaitForCompletion().ReceiptsRoot;
            Assert.That(actual, Is.EqualTo(ReceiptTrie.CalculateRoot(Osaka.Instance, root.Receipts, _decoder)));
        }
    }

    [Test, NonParallelizable]
    public void Direct_root_matches_at_three_byte_index_boundary([Values(65535, 65536, 65537)] int count)
    {
        TxReceipt[] receipts = new TxReceipt[count];
        Array.Fill(receipts, Build.A.Receipt.WithAllFieldsFilled.TestObject);
        AssertRootMatches(Osaka.Instance, receipts, _decoder);
    }

    [Test]
    public void Direct_root_matches_with_inline_nodes([ValueSource(nameof(InlineCounts))] int count, [Values] bool mixed)
    {
        TxReceipt[] receipts = new TxReceipt[count];
        if (mixed)
        {
            for (int i = 1; i < count; i += 2)
                receipts[i] = Build.A.Receipt.WithAllFieldsFilled.TestObject;
        }
        AssertRootMatches(Osaka.Instance, receipts, _decoder);
    }

    [Test]
    public void Eip7668_root_encodes_zero_length_blooms([Values] bool eip7668)
    {
        IReleaseSpec spec = eip7668 ? new OverridableReleaseSpec(Bogota.Instance) { IsEip7668Enabled = true } : Bogota.Instance;
        TxReceipt[] receipts = [Build.A.Receipt.WithAllFieldsFilled.TestObject, Build.A.Receipt.WithAllFieldsFilled.TestObject];
        TxReceipt[] zeroLength = [Build.A.Receipt.WithAllFieldsFilled.WithBloom(Bloom.ZeroLength).TestObject, Build.A.Receipt.WithAllFieldsFilled.WithBloom(Bloom.ZeroLength).TestObject];

        AssertRootMatches(spec, receipts, _decoder);
        Assert.That(ReceiptTrie.CalculateRoot(spec, receipts, _decoder) == ReceiptTrie.CalculateRoot(Bogota.Instance, zeroLength, _decoder), Is.EqualTo(eip7668));
    }

    [Test]
    public void Custom_receipt_codec_preserves_empty_values()
    {
        TxReceipt[] receipts = [Build.A.Receipt.WithAllFieldsFilled.TestObject];
        Assert.That(ReceiptTrie.CalculateRoot(Osaka.Instance, receipts, new EmptyReceiptDecoder()), Is.EqualTo(Keccak.EmptyTreeHash));
    }

    private sealed class EmptyReceiptDecoder : RlpDecoder<TxReceipt>
    {
        protected override TxReceipt DecodeInternal(ref RlpReader reader, RlpBehaviors rlpBehaviors) => throw new NotSupportedException();
        public override int GetLength(TxReceipt item, RlpBehaviors rlpBehaviors) => 0;
        public override void Encode(ref RlpWriter writer, TxReceipt item, RlpBehaviors rlpBehaviors) { }
    }

    [Test]
    public void Encoding_failure_does_not_poison_subsequent_calculations([Values(1, 128)] int count)
    {
        TxReceipt receipt = Build.A.Receipt.WithAllFieldsFilled.TestObject;
        LogEntry[] logs = receipt.Logs!;
        TxReceipt[] receipts = new TxReceipt[count];
        Array.Fill(receipts, receipt);
        receipt.Logs = null;

        Assert.That(() => ReceiptTrie.CalculateRoot(Osaka.Instance, receipts, _decoder), Throws.TypeOf<RlpReaderException>());

        receipt.Logs = logs;
        AssertRootMatches(Osaka.Instance, receipts, _decoder);
    }

    private static void AssertRootMatches(IReleaseSpec spec, TxReceipt[] receipts, IRlpDecoder<TxReceipt> decoder)
    {
        bool compareProofs = receipts.Length is > 0 and <= 273;
        using TrackingCappedArrayPool pool = new();
        ReceiptTrie expectedTrie = new(spec, receipts, decoder, pool, canBuildProof: compareProofs, canBeParallel: false);
        Hash256 expected = expectedTrie.RootHash;
        Hash256 actual = ReceiptTrie.CalculateRoot(spec, receipts, decoder);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            if (receipts.Length == 0)
            {
                Assert.That(ReceiptTrie.CalculateReceiptProofs(spec, receipts, 0, decoder, out Hash256 emptyRoot), Is.Empty);
                Assert.That(emptyRoot, Is.EqualTo(Keccak.EmptyTreeHash));
            }
            else if (compareProofs)
            {
                foreach (int index in (ReadOnlySpan<int>)[0, receipts.Length / 2, receipts.Length - 1])
                {
                    byte[][] proof = ReceiptTrie.CalculateReceiptProofs(spec, receipts, index, decoder, out Hash256 proofRoot);
                    Assert.That(proofRoot, Is.EqualTo(expected), $"proof root at {index}");
                    Assert.That(proof, Is.EqualTo(expectedTrie.BuildProof(index)), $"proof nodes at {index}");
                }
            }
            else
            {
                byte[][] proof = ReceiptTrie.CalculateReceiptProofs(spec, receipts, receipts.Length / 2, decoder, out Hash256 proofRoot);
                Assert.That(proofRoot, Is.EqualTo(actual));
                Assert.That(Keccak.Compute(proof[0]), Is.EqualTo(actual), "proof root must match the streamed root");
            }
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_calculate_root_no_eip_658()
    {
        TxReceipt receipt = Build.A.Receipt.WithAllFieldsFilled.TestObject;
        Hash256 rootHash = ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec((1, null)),
            [receipt], _decoder);
        Assert.That(rootHash.ToString(),
            Is.EqualTo("0xe51a2d9f986d68628990c9d65e45c36128ec7bb697bd426b0bb4d18a3f3321be"));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_calculate_root()
    {
        TxReceipt receipt = Build.A.Receipt.WithAllFieldsFilled.TestObject;
        Hash256 rootHash = ReceiptTrie.CalculateRoot(
            MainnetSpecProvider.Instance.GetSpec((MainnetSpecProvider.MuirGlacierBlockNumber, null)),
            [receipt], _decoder);
        Assert.That(rootHash.ToString(),
            Is.EqualTo("0x2e6d89c5b539e72409f2e587730643986c2ef33db5e817a4223aa1bb996476d5"));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_collect_proof_with_branch()
    {
        TxReceipt receipt1 = Build.A.Receipt.WithAllFieldsFilled.TestObject;
        TxReceipt receipt2 = Build.A.Receipt.WithAllFieldsFilled.TestObject;
        using TrackingCappedArrayPool pool = new();
        ReceiptTrie trie = new(MainnetSpecProvider.Instance.GetSpec((ForkActivation)1),
            [receipt1, receipt2], _decoder, pool, true);
        byte[][] proof = trie.BuildProof(0);
        Assert.That(proof.Length, Is.EqualTo(2));

        trie.UpdateRootHash();
        VerifyProof(proof, trie.RootHash);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Parallel_and_non_parallel_root_hashing_produce_same_root()
    {
        const int receiptCount = 100;
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec((MainnetSpecProvider.MuirGlacierBlockNumber, null));
        TxReceipt[] receipts = new TxReceipt[receiptCount];
        for (uint i = 0; i < receiptCount; i++)
        {
            receipts[i] = Build.A.Receipt.WithAllFieldsFilled.WithGasUsedTotal(1000 + i).TestObject;
        }

        using TrackingCappedArrayPool parallelPool = new(receiptCount * 4, canBeParallel: true);
        ReceiptTrie parallelTrie = new(spec, receipts, _decoder, parallelPool, canBeParallel: true);
        Hash256 parallelRoot = parallelTrie.RootHash;

        using TrackingCappedArrayPool sequentialPool = new(receiptCount * 4, canBeParallel: false);
        ReceiptTrie sequentialTrie = new(spec, receipts, _decoder, sequentialPool, canBeParallel: false);
        Hash256 sequentialRoot = sequentialTrie.RootHash;

        Assert.That(sequentialRoot, Is.EqualTo(parallelRoot));
    }

    private void VerifyProof(byte[][] proof, Hash256 receiptRoot)
    {
        TrieNode node = new(NodeType.Unknown, proof.Last());
        node.ResolveNode(Substitute.For<ITrieNodeResolver>(), TreePath.Empty);
        RlpReader ctx = new(node.Value.AsSpan());
        TxReceipt receipt = _decoder.DecodeGuardNotNull(ref ctx);
        Assert.That(receipt.Bloom, Is.Not.Null);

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
            else if (proofHash != receiptRoot)
            {
                throw new InvalidDataException();
            }
        }
    }
}
