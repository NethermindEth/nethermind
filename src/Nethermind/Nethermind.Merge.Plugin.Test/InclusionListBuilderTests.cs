// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

public class InclusionListBuilderTests
{
    private static Transaction TxOfSize(int payloadBytes, int nonce = 0, PrivateKey? sender = null, UInt256? maxFeePerGas = null)
    {
        byte[] data = new byte[payloadBytes];
        return Build.A.Transaction
            .WithNonce((ulong)nonce)
            .WithTo(TestItem.AddressA)
            .WithData(data)
            // Legacy type, so MaxFeePerGas reads back as GasPrice.
            .WithGasPrice(maxFeePerGas ?? UInt256.Zero)
            .SignedAndResolved(sender ?? TestItem.PrivateKeyA)
            .TestObject;
    }

    // Frontier leaves the parent's base fee unchanged, so the head header fixes the fee the builder asks for.
    private static InclusionListBuilder BuildBuilder(ITxPool pool, UInt256 baseFee = default, (Address Sender, ulong Nonce)[]? accountNonces = null, IReleaseSpec? spec = null)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.WithBaseFeePerGas(baseFee).WithTimestamp(HeadTimestamp).TestObject);
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec ?? Frontier.Instance);
        IReadOnlyStateProvider headState = Substitute.For<IReadOnlyStateProvider>();
        foreach ((Address sender, ulong nonce) in accountNonces ?? []) headState.GetNonce(sender).Returns(nonce);
        return new InclusionListBuilder(pool, blockTree, specProvider, headState);
    }

    private const ulong HeadTimestamp = 1_000;

    /// <summary>A Profile 2 spec: inclusion lists, frame transactions, keyed nonces and recent roots, with a base fee
    /// the head leaves unchanged when it sits at its target.</summary>
    private static readonly IReleaseSpec Profile2Spec = Eip8369Prototype.Instance;

    /// <summary>A pool whose ready buckets are the given transactions, grouped by sender and nonce-ordered.</summary>
    private static ITxPool PoolOf(params Transaction[] readyTxs) => PoolOf(null, readyTxs);

    /// <inheritdoc cref="PoolOf(Transaction[])"/>
    /// <param name="emptyBucketSenders">Senders the snapshot holds an empty bucket for.</param>
    private static ITxPool PoolOf(Address[]? emptyBucketSenders, params Transaction[] readyTxs)
    {
        Dictionary<AddressAsKey, MempoolTransaction[]> bySender = readyTxs
            .GroupBy(tx => new AddressAsKey(tx.SenderAddress!))
            .ToDictionary(g => g.Key, g => g.OrderBy(tx => tx.Nonce).Select(static tx => (MempoolTransaction)tx).ToArray());
        foreach (Address sender in emptyBucketSenders ?? []) bySender[new AddressAsKey(sender)] = [];
        ITxPool pool = Substitute.For<ITxPool>();
        pool.GetPendingTransactionsBySenderWithReadyNonFrameTx(Arg.Any<UInt256>()).Returns(bySender);
        pool.GetPendingTransactions().Returns(Array.ConvertAll(readyTxs, static tx => (MempoolTransaction)tx));
        return pool;
    }

    private static Transaction Decode(ArrayPoolList<byte> bytes)
    {
        RlpReader ctx = new(bytes.AsSpan());
        return TxDecoder.Instance.DecodeCompleteNotNull(ref ctx, RlpBehaviors.SkipTypedWrapping);
    }

    private static Transaction MinimalTx(PrivateKey sender) => Build.A.Transaction
        .WithNonce(0)
        .WithValue(0)
        .WithGasPrice(0)
        .WithGasLimit(0)
        .WithTo(null)
        .WithData([])
        .SignedAndResolved(sender)
        .TestObject;

    [Test]
    public void Empty_pool_yields_empty_inclusion_list() =>
        Assert.That(BuildBuilder(PoolOf()).GetInclusionList(), Is.Empty);

    // ITxPool's contract does not guarantee that its snapshot omits empty buckets.
    [Test]
    public void Tolerates_an_empty_bucket_from_the_pool()
    {
        ITxPool pool = PoolOf([TestItem.AddressA], TxOfSize(50, 0, TestItem.PrivateKeyB));

        using InclusionListBytes il = BuildBuilder(pool).GetInclusionList();

        Assert.That(il.Count, Is.EqualTo(1));
    }

    [Test]
    public void Caps_at_max_bytes_per_inclusion_list()
    {
        // 100 ~150-byte txs deliberately exceeds 8 KiB to force the cap.
        Transaction[] txs = [.. Enumerable.Range(0, 100).Select(i => TxOfSize(100, i))];

        using InclusionListBytes il = BuildBuilder(PoolOf(txs)).GetInclusionList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(il.Sum(t => t.Count), Is.LessThanOrEqualTo(Eip7805Constants.MaxBytesPerInclusionList));
            Assert.That(il, Is.Not.Empty);
        }
    }

    // An entry too big for the remaining budget is skipped rather than ending the encoding, so another
    // sender's smaller transaction can still take the space. The skipped sender's own later nonces are
    // excused whenever it is absent, so listing them spends the scarce byte budget for no extra coverage.
    [Test]
    public void Sender_run_ends_at_a_tx_skipped_for_the_remaining_budget()
    {
        Transaction head = TxOfSize(5 * 1024, 0, TestItem.PrivateKeyA);
        Transaction skipped = TxOfSize(4 * 1024, 1, TestItem.PrivateKeyA);
        Transaction afterSkipped = TxOfSize(50, 2, TestItem.PrivateKeyA);
        // B's run outlives A's, so the rounds after the skip hold only B and no draw order can hide a
        // premature stop: the space freed by the skip must still reach another sender.
        Transaction[] otherSender = [.. Enumerable.Range(0, 4).Select(n => TxOfSize(50, n, TestItem.PrivateKeyB))];
        Hash256?[] expected = [head.Hash, .. otherSender.Select(tx => tx.Hash)];

        using InclusionListBytes il = BuildBuilder(PoolOf([head, skipped, afterSkipped, .. otherSender])).GetInclusionList();

        using (Assert.EnterMultipleScope())
        {
            // The scenario is a short remaining budget, not a transaction too big for any list.
            Assert.That(TxDecoder.Instance.GetLength(skipped, RlpBehaviors.SkipTypedWrapping),
                Is.LessThan(Eip7805Constants.MaxBytesPerInclusionList));
            Assert.That(il.Select(b => Decode(b).Hash), Is.EquivalentTo(expected));
            Assert.That(il.Sum(t => t.Count), Is.LessThanOrEqualTo(Eip7805Constants.MaxBytesPerInclusionList));
        }
    }

    // Only what the next block could append belongs in the list, so the pool must do the readiness and
    // affordability filtering against the fee that block will charge.
    [Test]
    public void Requests_only_transactions_ready_at_the_next_base_fee()
    {
        ITxPool pool = PoolOf();

        BuildBuilder(pool, baseFee: 17).GetInclusionList().Dispose();

        pool.Received().GetPendingTransactionsBySenderWithReadyNonFrameTx((UInt256)17);
    }

    // The named parent, not the head, fixes the fee the candidates are filtered against.
    [Test]
    public void Requests_transactions_ready_at_the_named_parents_base_fee()
    {
        ITxPool pool = PoolOf();
        BlockHeader parent = Build.A.BlockHeader.WithBaseFee(23).TestObject;

        BuildBuilder(pool, baseFee: 17).GetInclusionList(parent).Dispose();

        pool.Received().GetPendingTransactionsBySenderWithReadyNonFrameTx((UInt256)23);
    }

    // Listing a frame transaction spends the byte cap for nothing, and its per-key nonce would break the
    // gapless-offset test for everything behind it — hence both assertions.
    [Test]
    public void Frame_transactions_are_kept_out_and_do_not_break_the_sender_run()
    {
        Transaction frameTx = FrameTx(TestItem.AddressA, nonce: 0);
        Transaction nonce0 = TxOfSize(50, 0);
        Transaction nonce1 = TxOfSize(50, 1);

        using InclusionListBytes il = BuildBuilder(PoolOf(frameTx, nonce0, nonce1)).GetInclusionList();

        Assert.That(il.Select(b => Decode(b).Hash), Is.EqualTo(new[] { nonce0.Hash, nonce1.Hash }));
    }

    // The pool admits a bucket on any one entry being ready, so a frame transaction can be what vouched for
    // the run; once dropped, what remains need not sit at the next account nonce.
    [Test]
    public void Drops_a_sender_run_the_removed_frame_transaction_was_vouching_for()
    {
        // A: the keyed head names a per-key sequence, and the account puts its next nonce at 100, not 101.
        Transaction keyedHead = FrameTx(TestItem.AddressA, nonce: 0, nonceKeys: [1]);
        Transaction behindKeyed = TxOfSize(50, 101, TestItem.PrivateKeyA);
        // B: the frame holds the account's next nonce, so the transaction behind it is a nonce ahead.
        Transaction accountHead = FrameTx(TestItem.AddressB, nonce: 0);
        Transaction behindAccount = TxOfSize(50, 1, TestItem.PrivateKeyB);

        using InclusionListBytes il = BuildBuilder(
            PoolOf(keyedHead, behindKeyed, accountHead, behindAccount),
            accountNonces: [(TestItem.AddressA, 100)]).GetInclusionList();

        Assert.That(il, Is.Empty);
    }

    // Keyed sequences start at 0 per key, so a keyed frame transaction heads the bucket of any sender with a
    // non-zero account nonce. Dropping those wholesale would cost ordinary transactions their coverage.
    [Test]
    public void Keeps_the_ordinary_run_behind_a_keyed_frame_transaction_the_account_says_is_next()
    {
        Transaction keyedHead = FrameTx(TestItem.AddressA, nonce: 0, nonceKeys: [1]);
        Transaction atAccountNonce = TxOfSize(50, 100, TestItem.PrivateKeyA);
        Transaction next = TxOfSize(50, 101, TestItem.PrivateKeyA);

        using InclusionListBytes il = BuildBuilder(
            PoolOf(keyedHead, atAccountNonce, next),
            accountNonces: [(TestItem.AddressA, 100)]).GetInclusionList();

        Assert.That(il.Select(b => Decode(b).Hash), Is.EqualTo(new[] { atAccountNonce.Hash, next.Hash }));
    }

    private static IEnumerable<TestCaseData> BucketsAdmittedByANonFrontEntry()
    {
        // The pool reads a bucket entry under the account nonce as spent rather than blocking, so it admits this
        // bucket on nonce 5 alone while nonce 4 heads it. Only nonce 5 is appendable.
        Transaction spent = TxOfSize(50, 4);
        Transaction atAccountNonce = TxOfSize(50, 5);
        yield return new TestCaseData(new[] { spent, atAccountNonce }, 5UL, new[] { atAccountNonce })
            .SetName("Skips_a_spent_nonce_heading_the_bucket");

        // A keyed frame transaction is judged on its own sequence however the account-nonce entries sit, so it can
        // admit a bucket whose only ordinary entry is four nonces ahead. Stripping it leaves nothing appendable.
        Transaction gapped = TxOfSize(50, 9);
        Transaction keyedFrame = FrameTx(TestItem.AddressA, nonce: 100, nonceKeys: [1]);
        yield return new TestCaseData(new[] { gapped, keyedFrame }, 5UL, Array.Empty<Transaction>())
            .SetName("Drops_a_gapped_run_admitted_by_a_keyed_frame_transaction");
    }

    // The bucket's lowest entry is not the account's next nonce: the pool admits a bucket on any one entry being
    // ready, so only a state read names the anchor.
    [TestCaseSource(nameof(BucketsAdmittedByANonFrontEntry))]
    public void Anchors_a_sender_run_at_the_account_nonce_not_at_the_bucket_front(
        Transaction[] bucket, ulong accountNonce, Transaction[] expected)
    {
        using InclusionListBytes il = BuildBuilder(
            PoolOf(bucket),
            accountNonces: [(TestItem.AddressA, accountNonce)]).GetInclusionList();

        Assert.That(il.Select(b => Decode(b).Hash), Is.EqualTo(expected.Select(tx => tx.Hash)));
    }

    // The pool admits a bucket once one entry both pays and is nonce-ready, so a transaction behind a paying head
    // can sit below the next block's base fee. The validator excuses omitting it, so listing it burns the cap.
    [Test]
    public void Truncates_a_sender_run_at_the_first_transaction_below_the_next_base_fee()
    {
        Transaction paying = TxOfSize(50, 0, maxFeePerGas: 100);
        Transaction belowBaseFee = TxOfSize(50, 1, maxFeePerGas: 5);
        Transaction behindIt = TxOfSize(50, 2, maxFeePerGas: 100);

        using InclusionListBytes il = BuildBuilder(PoolOf(paying, belowBaseFee, behindIt), baseFee: 10).GetInclusionList();

        Assert.That(il.Select(b => Decode(b).Hash), Is.EqualTo(new[] { paying.Hash }));
    }

    // The fee twin of the promotion hole: the keyed frame head is what satisfied CanPayBaseFee, so the ordinary
    // transaction promoted behind it has never been priced against the next block at all.
    [Test]
    public void Drops_an_ordinary_transaction_below_the_next_base_fee_promoted_by_a_keyed_frame_head()
    {
        Transaction keyedHead = FrameTx(TestItem.AddressA, nonce: 0, nonceKeys: [1]);
        Transaction belowBaseFee = TxOfSize(50, 100, maxFeePerGas: 5);

        using InclusionListBytes il = BuildBuilder(
            PoolOf(keyedHead, belowBaseFee),
            baseFee: 10,
            accountNonces: [(TestItem.AddressA, 100)]).GetInclusionList();

        Assert.That(il, Is.Empty);
    }

    // Every drawn sender costs one account-nonce read, so the reservoir must bound the reads whatever the pool size.
    // The frame transaction no longer decides whether that read happens; it keeps each bucket on the copying
    // branch of WithoutFrameTxs, which is what still makes this the worst case per drawn sender.
    private static (ITxPool Pool, IReadOnlyStateProvider HeadState, InclusionListBuilder Builder) WorstCaseReadSetup(int senderCount)
    {
        Transaction[] txs = new Transaction[senderCount * 2];
        for (int i = 0; i < senderCount; i++)
        {
            Address sender = SenderAt(i);
            txs[i * 2] = FrameTx(sender, nonce: 0, nonceKeys: [1]);
            // A nonce the account is not at, so every drawn sender is dropped after its read and nothing encodes.
            txs[i * 2 + 1] = Build.A.Transaction.WithNonce(500).WithTo(TestItem.AddressA).WithSenderAddress(sender).TestObject;
        }

        ITxPool pool = PoolOf(txs);
        IReadOnlyStateProvider headState = Substitute.For<IReadOnlyStateProvider>();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.TestObject);
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(Frontier.Instance);
        return (pool, headState, new InclusionListBuilder(pool, blockTree, specProvider, headState));
    }

    private static Address SenderAt(int index)
    {
        byte[] bytes = new byte[Address.Size];
        BinaryPrimitives.WriteInt32BigEndian(new Span<byte>(bytes, Address.Size - sizeof(int), sizeof(int)), index + 1);
        return new Address(bytes);
    }

    // A default pool holds 2,048 transactions, so reading state per sender rather than per drawn sender would
    // cost roughly 1,024 trie lookups per request. Bound it at the reservoir instead.
    [Test]
    public void State_reads_are_bounded_by_the_sender_sample_capacity()
    {
        const int senderCount = 1024;
        (_, IReadOnlyStateProvider headState, InclusionListBuilder builder) = WorstCaseReadSetup(senderCount);

        builder.GetInclusionList().Dispose();

        int reads = headState.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IAccountStateProvider.GetNonce));
        Assert.That(reads, Is.LessThanOrEqualTo(Eip7805Constants.MaxBytesPerInclusionList / 32),
            "a larger pool must not buy more trie reads than the reservoir draws senders");
    }

    /// <summary>Reports the worst-case cost of one inclusion-list request against a full default-size pool.</summary>
    [Explicit("measurement harness")]
    [Test]
    public void Measure_worst_case_inclusion_list_cost()
    {
        const int senderCount = 1024;
        const int iterations = 50;
        (_, IReadOnlyStateProvider headState, InclusionListBuilder builder) = WorstCaseReadSetup(senderCount);

        builder.GetInclusionList().Dispose();  // warm
        long before = headState.ReceivedCalls().Count();
        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++) builder.GetInclusionList().Dispose();
        sw.Stop();

        long reads = headState.ReceivedCalls().Count() - before;
        TestContext.Out.WriteLine($"senders={senderCount} iterations={iterations}");
        TestContext.Out.WriteLine($"per_request_ms={(double)sw.Elapsed.TotalMilliseconds / iterations:F3}");
        TestContext.Out.WriteLine($"per_request_state_reads={(double)reads / iterations:F1}");
    }

    private static Transaction FrameTx(Address sender, ulong nonce, UInt256[]? nonceKeys = null, TxFrame[]? frames = null, UInt256? maxFeePerGas = null) => new()
    {
        Type = TxType.FrameTx,
        ChainId = TestBlockchainIds.ChainId,
        SenderAddress = sender,
        Nonce = nonce,
        NonceKeys = nonceKeys,
        Frames = frames ?? [SelfVerify(100_000)],
        FrameSignatures = [],
        GasLimit = 100_000,
        GasPrice = 1,
        DecodedMaxFeePerGas = maxFeePerGas ?? 10,
    };

    private static TxFrame SelfVerify(ulong gasLimit) =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit, UInt256.Zero, default);

    private static TxFrame Expiry(ulong deadline)
    {
        byte[] data = new byte[Eip8141Constants.ExpiryDataLength];
        BinaryPrimitives.WriteUInt64BigEndian(data, deadline);
        return new TxFrame(FrameMode.Verify, FrameFlags.None, Eip8141Constants.ExpiryVerifierAddress, 10_000, UInt256.Zero, data);
    }

    /// <summary>EIP-7805 § IL Building: once Profile 2 is active a ready Profile 2 candidate is worth listing, since its
    /// omission is no longer excused; before, it only spends the byte cap.</summary>
    [Test]
    public void Lists_a_ready_profile_2_candidate_once_profile_2_is_active([Values] bool profile2Active)
    {
        Transaction ordinary = TxOfSize(50, 0, TestItem.PrivateKeyA);
        Transaction candidate = FrameTx(TestItem.AddressB, nonce: 3);

        using InclusionListBytes il = BuildBuilder(PoolOf(ordinary, candidate), accountNonces: [(TestItem.AddressB, 3)],
            spec: profile2Active ? Profile2Spec : Frontier.Instance).GetInclusionList();

        Assert.That(il.Select(b => Decode(b).Type), profile2Active
            ? Is.EquivalentTo(new[] { TxType.Legacy, TxType.FrameTx })
            : Is.EqualTo(new[] { TxType.Legacy }));
    }

    private static IEnumerable<TestCaseData> FrameTransactionsLeftOut()
    {
        yield return new TestCaseData(FrameTx(TestItem.AddressB, nonce: 2)).SetName("Leaves_out_a_candidate_not_at_the_account_nonce");
        yield return new TestCaseData(FrameTx(TestItem.AddressB, nonce: 3, frames: [new TxFrame(FrameMode.Default, FrameFlags.None, TestItem.AddressC, 50_000, UInt256.Zero, default)]))
            .SetName("Leaves_out_a_frame_transaction_with_no_profile_2_prefix");
        yield return new TestCaseData(FrameTx(TestItem.AddressB, nonce: 3, frames: [SelfVerify(Eip8369Constants.MaxVerifyGasPerTx + 1)]))
            .SetName("Leaves_out_a_frame_transaction_over_MAX_VERIFY_GAS_PER_TX");
        yield return new TestCaseData(FrameTx(TestItem.AddressB, nonce: 3, maxFeePerGas: 4)).SetName("Leaves_out_a_candidate_below_the_next_base_fee");
        yield return new TestCaseData(FrameTx(TestItem.AddressB, nonce: 3, frames: [Expiry(HeadTimestamp), SelfVerify(100_000)]))
            .SetName("Leaves_out_a_candidate_expired_by_the_parent");
    }

    [TestCaseSource(nameof(FrameTransactionsLeftOut))]
    public void Leaves_out_a_frame_transaction_that_could_not_be_enforced(Transaction frameTx)
    {
        using InclusionListBytes il = BuildBuilder(PoolOf(frameTx), baseFee: 5, accountNonces: [(TestItem.AddressB, 3)], spec: Profile2Spec).GetInclusionList();

        Assert.That(il, Is.Empty);
    }

    [Test]
    public void Lists_a_sponsored_frame_transaction()
    {
        Transaction sponsored = FrameTx(TestItem.AddressB, nonce: 3, frames:
        [
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, 50_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, TestItem.AddressC, 50_000, UInt256.Zero, default),
        ]);

        using InclusionListBytes il = BuildBuilder(PoolOf(sponsored), accountNonces: [(TestItem.AddressB, 3)], spec: Profile2Spec).GetInclusionList();

        Assert.That(il.Count, Is.EqualTo(1));
    }

    [Test]
    public void Lists_a_candidate_whose_expiry_is_after_the_parent()
    {
        Transaction candidate = FrameTx(TestItem.AddressB, nonce: 3, frames: [Expiry(HeadTimestamp + 1), SelfVerify(100_000)]);

        using InclusionListBytes il = BuildBuilder(PoolOf(candidate), accountNonces: [(TestItem.AddressB, 3)], spec: Profile2Spec).GetInclusionList();

        Assert.That(il.Count, Is.EqualTo(1));
    }

    /// <summary>EIP-7805 § IL Building: the listed candidates' total VERIFY cost stays within MAX_VERIFY_GAS_PER_IL, so
    /// the per-IL fill admits every one of them whatever its order, while ordinary transactions still fill the bytes.</summary>
    [Test]
    public void Keeps_listed_candidates_within_the_per_il_verify_budget()
    {
        const ulong verifyGas = 200_000;
        Transaction[] candidates = [.. Enumerable.Range(0, 20).Select(i => FrameTx(SenderAt(i), nonce: 0, frames: [SelfVerify(verifyGas)]))];
        Transaction[] ordinary = [.. Enumerable.Range(0, 10).Select(i => TxOfSize(50, 0, TestItem.PrivateKeys[i]))];

        using InclusionListBytes il = BuildBuilder(PoolOf([.. candidates, .. ordinary]), spec: Profile2Spec).GetInclusionList();
        Transaction[] listed = [.. il.Select(Decode)];
        ulong verifyCost = listed.Where(tx => tx.SupportsFrames).Aggregate(0UL, (sum, tx) => sum + Eip8369Profile2.VerifyBudgetCost(tx));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(listed.Count(tx => tx.SupportsFrames), Is.EqualTo((int)(Eip8369Constants.MaxVerifyGasPerIl / verifyGas)));
            Assert.That(verifyCost, Is.LessThanOrEqualTo(Eip8369Constants.MaxVerifyGasPerIl));
            Assert.That(listed.Count(tx => !tx.SupportsFrames), Is.EqualTo(ordinary.Length));
            Assert.That(il.Sum(t => t.Count), Is.LessThanOrEqualTo(Eip7805Constants.MaxBytesPerInclusionList));
        }
    }

    // A later nonce only becomes appendable once the block includes the earlier one, so a gap ends the run.
    [Test]
    public void Stops_a_sender_run_at_a_nonce_gap()
    {
        Transaction nonce0 = TxOfSize(50, 0);
        Transaction nonce1 = TxOfSize(50, 1);
        Transaction nonce3 = TxOfSize(50, 3);

        using InclusionListBytes il = BuildBuilder(PoolOf(nonce0, nonce1, nonce3)).GetInclusionList();

        Assert.That(il.Count, Is.EqualTo(2));
        Assert.That(il.Select(b => Decode(b).Hash), Is.EqualTo(new[] { nonce0.Hash, nonce1.Hash }));
    }

    // Every drawn sender must reach the list before any one of them gets a second nonce, or an account
    // with a long ready run spends the byte cap on itself and censors the rest.
    [Test]
    public void Interleaves_sender_runs_rather_than_draining_each_in_turn()
    {
        const int senderCount = 20;
        // Long enough that one sender's run alone would overrun the byte cap.
        const int runLength = 100;
        Transaction[] txs = [.. Enumerable.Range(0, senderCount)
            .SelectMany(s => Enumerable.Range(0, runLength).Select(n => TxOfSize(50, n, TestItem.PrivateKeys[s])))];
        Dictionary<Hash256, Address> senderByHash = txs.ToDictionary(tx => tx.Hash!, tx => tx.SenderAddress!);

        using InclusionListBytes il = BuildBuilder(PoolOf(txs)).GetInclusionList();

        Assert.That(il.Select(b => senderByHash[Decode(b).Hash!]).Distinct().Count(), Is.EqualTo(senderCount));
    }

    [Test]
    public void Handles_more_transactions_than_the_sample_capacity()
    {
        Transaction[] txs = [.. Enumerable.Range(0, TestItem.PrivateKeys.Length)
            .SelectMany(i => new[] { TxOfSize(0, 0, TestItem.PrivateKeys[i]), TxOfSize(0, 1, TestItem.PrivateKeys[i]) })];

        using InclusionListBytes il = BuildBuilder(PoolOf(txs)).GetInclusionList();

        Assert.That(il.Count, Is.LessThanOrEqualTo(Eip7805Constants.MaxTransactionsPerInclusionList));
        Assert.That(il.Sum(t => t.Count), Is.LessThanOrEqualTo(Eip7805Constants.MaxBytesPerInclusionList));
    }

    private static IEnumerable<TestCaseData> ReservoirCases()
    {
        yield return new TestCaseData(0).SetName("Reservoir_saturates_the_byte_budget_at_the_smallest_encoded_transaction_size");
        yield return new TestCaseData(TestItem.PrivateKeys.Length / 2).SetName("Reservoir_saturates_the_byte_budget_when_half_the_senders_are_skipped_for_size");
    }

    [TestCaseSource(nameof(ReservoirCases))]
    public void Reservoir_saturates_the_byte_budget(int sendersSkippedForSize)
    {
        Transaction[] txs = [.. TestItem.PrivateKeys.Select((key, i) => i < sendersSkippedForSize
            ? TxOfSize(Eip7805Constants.MaxBytesPerInclusionList, 0, key)
            : MinimalTx(key))];

        using InclusionListBytes il = BuildBuilder(PoolOf(txs)).GetInclusionList();
        int totalBytes = il.Sum(t => t.Count);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(totalBytes, Is.GreaterThan(Eip7805Constants.MaxBytesPerInclusionList - 100));
            Assert.That(totalBytes, Is.LessThanOrEqualTo(Eip7805Constants.MaxBytesPerInclusionList));
        }
    }

    [Test]
    public void Returned_bytes_are_valid_RLP_decoding_back_to_originals()
    {
        Transaction[] txs = [.. Enumerable.Range(0, 5).Select(i => TxOfSize(40, i))];

        using InclusionListBytes ilBytes = BuildBuilder(PoolOf(txs)).GetInclusionList();

        HashSet<Hash256> originals = [.. txs.Select(t => t.Hash!)];
        foreach (ArrayPoolList<byte> bytes in ilBytes)
        {
            Assert.That(originals, Does.Contain(Decode(bytes).Hash!));
        }
    }
}
