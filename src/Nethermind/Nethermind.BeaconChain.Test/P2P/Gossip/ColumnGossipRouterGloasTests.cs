// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.SszRest;
using NSubstitute;
using Snappier;
using static Nethermind.BeaconChain.Test.Types.SignedBeaconBlockBuilders;

namespace Nethermind.BeaconChain.Test.P2P.Gossip;

public class ColumnGossipRouterGloasTests
{
    private static readonly PeerId DeliveringPeer = new Nethermind.Libp2p.Core.Identity(privateKey: null, Nethermind.Libp2p.Core.Dto.KeyType.Secp256K1).PeerId;
    private const ulong Column = 5;
    private static readonly ulong BlockSlot = FirstGloasSlot + 1;
    private static readonly Hash256 UnknownRoot = new(Enumerable.Repeat((byte)0xEE, 32).ToArray());
    private static readonly SignedBeaconBlockGloas Block = BlockWithBlobs();
    private static readonly Hash256 BlockRoot = SszRoots.HashTreeRoot(Block.Message!);
    private static readonly SignedBeaconBlock FuluBlock = CreateMinimalBlock(FirstGloasSlot - 1);
    private static readonly Hash256 FuluBlockRoot = SszRoots.HashTreeRoot(FuluBlock.Message!);

    public enum Outcome
    {
        Stored,
        Parked,
        Neither,
    }

    private static IEnumerable<TestCaseData> Cases()
    {
        yield return Case("valid sidecar is stored and accepted", Sidecar(), Column, MessageValidity.Accepted, null, Outcome.Stored);
        yield return Case("wrong subnet", Sidecar(), Column + 1, MessageValidity.Rejected, ColumnGossipDropReason.WrongSubnet, Outcome.Neither);
        yield return Case("far future slot", Sidecar(slot: BlockSlot + 2), Column, MessageValidity.Ignored, ColumnGossipDropReason.FutureSlot, Outcome.Neither);
        yield return Case("next slot before the clock disparity is parked", Sidecar(slot: BlockSlot + 1, root: UnknownRoot), Column, MessageValidity.Ignored, ColumnGossipDropReason.FutureSlot, Outcome.Parked);
        yield return Case("unknown block is parked", Sidecar(root: UnknownRoot), Column, MessageValidity.Ignored, ColumnGossipDropReason.UnknownBlock, Outcome.Parked);
        yield return Case("unknown block at an earlier slot is not parked", Sidecar(slot: BlockSlot - 1, root: UnknownRoot), Column, MessageValidity.Ignored, ColumnGossipDropReason.UnknownBlock, Outcome.Neither);
        yield return Case("old sidecar is ignored before reading its block", Sidecar(slot: BlockSlot - 33), Column, MessageValidity.Ignored, ColumnGossipDropReason.StaleSlot, Outcome.Neither);
        yield return Case("unknown block with out of range index is not parked", Sidecar(index: Column + Eip7594DasConstants.DataColumnSidecarSubnetCount, root: UnknownRoot), Column, MessageValidity.Ignored, ColumnGossipDropReason.FailedStructure, Outcome.Neither);
        yield return Case("unknown block with a proof missing is not parked", Sidecar(root: UnknownRoot, mutate: static s => s.KzgProofs = s.KzgProofs![..1]), Column, MessageValidity.Ignored, ColumnGossipDropReason.FailedStructure, Outcome.Neither);
        yield return Case("pre-Gloas block root", Sidecar(root: FuluBlockRoot), Column, MessageValidity.Rejected, ColumnGossipDropReason.SlotMismatch, Outcome.Neither);
        yield return Case("slot differs from the block", Sidecar(slot: BlockSlot - 1), Column, MessageValidity.Rejected, ColumnGossipDropReason.SlotMismatch, Outcome.Neither);
        yield return Case("fewer cells than the bid commits", Sidecar(mutate: static s => { s.Column = s.Column![..1]; s.KzgProofs = s.KzgProofs![..1]; }), Column, MessageValidity.Rejected, ColumnGossipDropReason.FailedStructure, Outcome.Neither);
        yield return Case("swapped KZG proofs", Sidecar(mutate: static s => s.KzgProofs = [s.KzgProofs![1], s.KzgProofs[0]]), Column, MessageValidity.Rejected, ColumnGossipDropReason.FailedKzgProofs, Outcome.Neither);
    }

    [TestCaseSource(nameof(Cases))]
    public void Metrics_gloas_sidecar_verdict_follows_the_spec_order(DataColumnSidecarGloas sidecar, ulong subnet, MessageValidity expected, ColumnGossipDropReason? reason, Outcome outcome)
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(subscribed: [Column, Column + 1]);

        ulong acceptedBefore = Metrics.BeaconChainGossipAccepted;
        ulong droppedBefore = Metrics.BeaconChainGossipDropped;
        StringLabel key = new(reason?.ToString() ?? "unused");
        long reasonBefore = Metrics.BeaconChainColumnGossipDroppedByReason.GetValueOrDefault(key);
        MessageValidity validity = router.Handle(subnet, gloasTopic: true, Encode(sidecar));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(Metrics.BeaconChainGossipAccepted, Is.EqualTo(acceptedBefore + (expected == MessageValidity.Accepted ? 1UL : 0UL)));
        Assert.That(Metrics.BeaconChainGossipDropped, Is.EqualTo(droppedBefore + (reason is null ? 0UL : 1UL)));
        Assert.That(Metrics.BeaconChainColumnGossipDroppedByReason.GetValueOrDefault(key), Is.EqualTo(reasonBefore + (reason is null ? 0 : 1)));
        Assert.That(validity, Is.EqualTo(expected));
        if (reason is { } dropReason)
        {
            Assert.That(router.GetDropCount(dropReason), Is.EqualTo(1), "the drop is counted under its reason");
        }

        Hash256 root = sidecar.BeaconBlockRoot!;
        Assert.That(pool.TryGetGloas(root, sidecar.Index, out _), Is.EqualTo(outcome == Outcome.Stored), "stored as verified");
        Assert.That(pool.GetPendingGloas(root, sidecar.Index), Has.Length.EqualTo(outcome == Outcome.Parked ? 1 : 0), "parked as a pending candidate");
    }

    private static IEnumerable<TestCaseData> UndecodableCases()
    {
        yield return new TestCaseData(Snappy.CompressToArray([1, 2, 3]), ColumnGossipDropReason.InvalidSsz).SetName("invalid SSZ");

        int overLimit = (int)(DataColumnSidecarGloasSize.ComputeMax(Sepolia) - DataColumnSidecarGloasSize.FixedPartLength) / DataColumnSidecarGloasSize.BytesPerBlob + 1;
        yield return new TestCaseData(Encode(Sidecar(root: UnknownRoot, mutate: s => Widen(s, overLimit))), ColumnGossipDropReason.Oversized).SetName("over the computed size bound");
    }

    [TestCaseSource(nameof(UndecodableCases))]
    public void Undecodable_or_oversized_message_is_rejected_before_the_pool(byte[] message, ColumnGossipDropReason reason)
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create();

        MessageValidity validity = router.Handle(Column, gloasTopic: true, message);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(MessageValidity.Rejected));
        Assert.That(router.GetDropCount(reason), Is.EqualTo(1));
        Assert.That(pool.GetPendingGloas(UnknownRoot, Column), Is.Empty, "nothing reaches the pending candidates");
    }

    [Test]
    public void Column_longer_than_its_epochs_blob_limit_is_not_parked()
    {
        // Mainnet schedules 15 blobs from epoch 412672 and 21 from 419072, so 16 cells at the first fit the size bound but not the blob limit.
        BeaconChainSpec mainnet = BeaconChainSpec.Mainnet;
        ulong wallSlot = 412_700 * mainnet.SlotsPerEpoch;
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(mainnet, wallSlot);
        DataColumnSidecarGloas sidecar = Sidecar(slot: 412_700 * mainnet.SlotsPerEpoch, root: UnknownRoot, mutate: static s => Widen(s, 16));

        MessageValidity validity = router.Handle(Column, gloasTopic: true, Encode(sidecar));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(MessageValidity.Ignored));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.FailedBlobCount), Is.EqualTo(1));
        Assert.That(pool.GetPendingGloas(UnknownRoot, Column), Is.Empty);
    }

    /// <summary>gloas/p2p-interface.md: [REJECT] the block passes validation; a block that was never recorded as failed stays the IGNORE of an unseen one, which is parked.</summary>
    [TestCase(true, MessageValidity.Rejected, ColumnGossipDropReason.FailedBlockValidation, 0)]
    [TestCase(false, MessageValidity.Ignored, ColumnGossipDropReason.UnknownBlock, 1)]
    public void A_sidecar_whose_block_failed_validation_is_rejected_and_not_parked(bool blockFailed, MessageValidity expected, ColumnGossipDropReason reason, int parked)
    {
        FailedBlockRoots failedBlocks = new();
        failedBlocks.Add(blockFailed ? UnknownRoot : BlockRoot, BlockSlot);
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(failedBlocks: failedBlocks);

        MessageValidity validity = router.Handle(Column, gloasTopic: true, Encode(Sidecar(root: UnknownRoot)));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(expected));
        Assert.That(router.GetDropCount(reason), Is.EqualTo(1));
        Assert.That(pool.GetPendingGloas(UnknownRoot, Column), Has.Length.EqualTo(parked));
    }

    [Test]
    public void Second_copy_of_an_accepted_sidecar_is_ignored_as_a_duplicate()
    {
        (ColumnGossipRouter router, DataColumnSidecarPool _) = Create();
        byte[] message = Encode(Sidecar());

        MessageValidity first = router.Handle(Column, gloasTopic: true, message);
        MessageValidity second = router.Handle(Column, gloasTopic: true, message);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That((first, second), Is.EqualTo((MessageValidity.Accepted, MessageValidity.Ignored)));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.Duplicate), Is.EqualTo(1));
    }

    [Test]
    public void Sidecar_on_a_subnet_this_node_did_not_subscribe_is_ignored()
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(subscribed: [Column + 1]);

        MessageValidity validity = router.Handle(Column, gloasTopic: true, Encode(Sidecar()));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(MessageValidity.Ignored));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.UnsubscribedSubnet), Is.EqualTo(1));
        Assert.That(pool.TryGetGloas(BlockRoot, Column, out _), Is.False);
    }

    [Test]
    public void Accepted_sidecar_raised_again_on_its_topic_is_processed_once()
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool, ITopic topic) = CreateWithTopic();
        byte[] message = Encode(Sidecar());

        MessageValidity validity = router.Handle(Column, gloasTopic: true, message);
        topic.OnMessage += Raise.Event<Action<PeerId, byte[]>>(DeliveringPeer, message);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(MessageValidity.Accepted));
        Assert.That(pool.TryGetGloas(BlockRoot, Column, out _), Is.True);
        Assert.That(Enum.GetValues<ColumnGossipDropReason>().Sum(router.GetDropCount), Is.Zero, "a second pass would count the sidecar as a duplicate");
    }

    [Test]
    public void Out_of_range_index_on_its_subnet_is_rejected_once_its_block_is_held([Values] bool blockRead)
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create();
        if (blockRead)
        {
            router.Handle(Column, gloasTopic: true, Encode(Sidecar()));
        }

        MessageValidity validity = router.Handle(Column, gloasTopic: true, Encode(Sidecar(index: Column + Eip7594DasConstants.DataColumnSidecarSubnetCount)));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(MessageValidity.Rejected));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.FailedStructure), Is.EqualTo(1));
        Assert.That(pool.GetPendingGloas(BlockRoot, Column + Eip7594DasConstants.DataColumnSidecarSubnetCount), Is.Empty);
    }

    [TestCase(true, 1, TestName = "Sidecars naming a stored pre-Gloas block read it from the store once")]
    [TestCase(false, 0, TestName = "Sidecar no bid can match is dropped without a store read")]
    public void Sidecars_naming_a_stored_pre_gloas_block_read_the_store_at_most_once(bool wellFormed, long expectedReads)
    {
        MemColumnsDb<BeaconChainDbColumns>? columns = null;
        (ColumnGossipRouter router, DataColumnSidecarPool _) = Create(legacyBlockIndex: true, populate: (db, _) => columns = db);
        MemDb blocks = (MemDb)columns!.GetColumnDb(BeaconChainDbColumns.Blocks);
        long readsBefore = blocks.ReadsCount;

        for (int i = 0; i < 3; i++)
        {
            int variant = i;
            router.Handle(Column, gloasTopic: true, Encode(Sidecar(root: FuluBlockRoot, mutate: s =>
            {
                s.KzgProofs![0] = DistinctProof(variant);
                if (!wellFormed) s.Column = [];
            })));
        }

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(blocks.ReadsCount - readsBefore, Is.EqualTo(expectedReads));
        Assert.That(router.GetDropCount(wellFormed ? ColumnGossipDropReason.SlotMismatch : ColumnGossipDropReason.FailedStructure), Is.EqualTo(3));
    }

    public enum StoredRoots
    {
        FuluAtGloasSlot,
        FuluBeforeFork,
        GloasAtOtherSlots,
    }

    [TestCase(StoredRoots.FuluAtGloasSlot, ColumnGossipRouter.NonGloasBlockCacheSize + 1, ColumnGossipRouter.StoreDecodesPerSlot)]
    [TestCase(StoredRoots.FuluBeforeFork, ColumnGossipRouter.NonGloasBlockCacheSize + 1, 0)]
    [TestCase(StoredRoots.GloasAtOtherSlots, ColumnGossipRouter.GloasBlockCacheSize + 1, ColumnGossipRouter.StoreDecodesPerSlot)]
    public void Sidecars_cycling_more_stored_roots_than_the_cache_holds_decode_at_most_the_slot_budget(StoredRoots kind, int count, long expectedReads)
    {
        Hash256[] roots = [];
        MemDb? blocks = null;
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(legacyBlockIndex: true, populate: (db, store) =>
        {
            blocks = (MemDb)db.GetColumnDb(BeaconChainDbColumns.Blocks);
            roots = kind == StoredRoots.GloasAtOtherSlots ? StoreGloasBlocks(store, count, atBlockSlot: false) : StoreFuluBlocks(store, count);
        });
        long readsBefore = blocks!.ReadsCount;
        ulong slot = kind == StoredRoots.FuluBeforeFork ? FirstGloasSlot - 1 : BlockSlot;

        List<MessageValidity> verdicts = [];
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (Hash256 root in roots)
            {
                verdicts.Add(router.Handle(Column, gloasTopic: true, Encode(Sidecar(slot: slot, root: root))));
            }
        }

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(blocks.ReadsCount - readsBefore, Is.EqualTo(expectedReads));
        Assert.That(verdicts, Has.None.EqualTo(MessageValidity.Accepted));
        Assert.That(pool.PendingGloasCount, Is.Zero);
    }

    [Test]
    public void Sidecar_of_a_cached_block_is_accepted_after_the_decode_budget_is_spent()
    {
        Hash256[] roots = [];
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(legacyBlockIndex: true, populate: (_, store) => roots = StoreFuluBlocks(store, ColumnGossipRouter.StoreDecodesPerSlot));
        // A forgery reads and caches the block without marking its (root, index) seen.
        MessageValidity forged = router.Handle(Column, gloasTopic: true, Encode(Sidecar(mutate: static s => s.KzgProofs = [s.KzgProofs![1], s.KzgProofs[0]])));
        RouteStoredRoots(router, roots);

        MessageValidity genuine = router.Handle(Column, gloasTopic: true, Encode(Sidecar()));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(forged, Is.EqualTo(MessageValidity.Rejected));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.StoreDecodeBudgetSpent), Is.GreaterThan(0), "the budget is spent");
        Assert.That(genuine, Is.EqualTo(MessageValidity.Accepted));
        Assert.That(pool.TryGetGloas(BlockRoot, Column, out _), Is.True);
    }

    [Test]
    public void Spent_decode_budget_is_restored_at_the_next_slot()
    {
        Hash256[] roots = [];
        MemDb? blocks = null;
        ManualTimestamper timestamper = WallClock(Sepolia, BlockSlot);
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(legacyBlockIndex: true, timestamper: timestamper, populate: (db, store) =>
        {
            blocks = (MemDb)db.GetColumnDb(BeaconChainDbColumns.Blocks);
            roots = StoreFuluBlocks(store, ColumnGossipRouter.StoreDecodesPerSlot);
        });
        RouteStoredRoots(router, roots);

        long readsBefore = blocks!.ReadsCount;
        MessageValidity spent = router.Handle(Column, gloasTopic: true, Encode(Sidecar()));
        long readsWhileSpent = blocks.ReadsCount - readsBefore;
        timestamper.Add(TimeSpan.FromSeconds(Sepolia.SecondsPerSlot));
        MessageValidity nextSlot = router.Handle(Column, gloasTopic: true, Encode(Sidecar()));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(spent, Is.EqualTo(MessageValidity.Ignored));
        Assert.That(readsWhileSpent, Is.Zero, "a spent budget reads no block record");
        Assert.That(router.GetDropCount(ColumnGossipDropReason.StoreDecodeBudgetSpent), Is.EqualTo(1));
        Assert.That(pool.GetPendingGloas(BlockRoot, Column), Is.Empty, "a stored block is never parked for");
        Assert.That(nextSlot, Is.EqualTo(MessageValidity.Accepted));
    }

    [TestCase(true, 0UL, MessageValidity.Accepted, TestName = "Canonical block at the current slot is decoded after the budget is spent")]
    [TestCase(true, 1UL, MessageValidity.Accepted, TestName = "Canonical block at the previous slot is decoded after the budget is spent")]
    [TestCase(true, 2UL, MessageValidity.Ignored, TestName = "Canonical block at an older slot waits for the next slot's budget")]
    [TestCase(false, 0UL, MessageValidity.Ignored, TestName = "Competing block at the current slot waits for the next slot's budget")]
    public void Spent_decode_budget_still_serves_the_canonical_block_and_parks_unknown_blocks(bool canonical, ulong slotsSinceBlock, MessageValidity expected)
    {
        Hash256[] roots = [];
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(legacyBlockIndex: true, wallSlot: BlockSlot + slotsSinceBlock, populate: (_, store) =>
        {
            roots = StoreFuluBlocks(store, ColumnGossipRouter.StoreDecodesPerSlot);
            store.SetCanonicalRoot(BlockSlot, canonical ? BlockRoot : Keccak.Compute("competing block"));
        });
        RouteStoredRoots(router, roots);

        MessageValidity genuine = router.Handle(Column, gloasTopic: true, Encode(Sidecar()));
        router.Handle(Column, gloasTopic: true, Encode(Sidecar(slot: BlockSlot + slotsSinceBlock, root: UnknownRoot)));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(router.GetDropCount(ColumnGossipDropReason.SlotMismatch), Is.EqualTo(ColumnGossipRouter.StoreDecodesPerSlot), "the budget is spent");
        Assert.That(genuine, Is.EqualTo(expected));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.StoreDecodeBudgetSpent), Is.EqualTo(expected == MessageValidity.Accepted ? 0 : 1));
        Assert.That(pool.GetPendingGloas(UnknownRoot, Column), Has.Length.EqualTo(1), "a block not yet stored costs no decode");
    }

    [Test]
    public void Decoding_the_canonical_block_does_not_spend_the_decode_budget()
    {
        Hash256[] roots = [];
        MemDb? blocks = null;
        (ColumnGossipRouter router, DataColumnSidecarPool _) = Create(legacyBlockIndex: true, populate: (db, store) =>
        {
            blocks = (MemDb)db.GetColumnDb(BeaconChainDbColumns.Blocks);
            roots = StoreFuluBlocks(store, ColumnGossipRouter.StoreDecodesPerSlot);
            store.SetCanonicalRoot(BlockSlot, BlockRoot);
        });
        long readsBefore = blocks!.ReadsCount;

        MessageValidity genuine = router.Handle(Column, gloasTopic: true, Encode(Sidecar()));
        RouteStoredRoots(router, roots);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(genuine, Is.EqualTo(MessageValidity.Accepted));
        Assert.That(blocks.ReadsCount - readsBefore, Is.EqualTo(1 + ColumnGossipRouter.StoreDecodesPerSlot));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.StoreDecodeBudgetSpent), Is.Zero);
    }

    [Test]
    public void Repeated_stored_pre_gloas_root_spends_one_decode_of_the_budget()
    {
        (ColumnGossipRouter router, DataColumnSidecarPool _) = Create(legacyBlockIndex: true);
        for (int i = 0; i <= ColumnGossipRouter.StoreDecodesPerSlot; i++)
        {
            int variant = i;
            router.Handle(Column, gloasTopic: true, Encode(Sidecar(root: FuluBlockRoot, mutate: s => s.KzgProofs![0] = DistinctProof(variant))));
        }

        MessageValidity genuine = router.Handle(Column, gloasTopic: true, Encode(Sidecar()));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(router.GetDropCount(ColumnGossipDropReason.SlotMismatch), Is.EqualTo(ColumnGossipRouter.StoreDecodesPerSlot + 1));
        Assert.That(genuine, Is.EqualTo(MessageValidity.Accepted));
    }

    [Test]
    public void Sidecars_for_blocks_not_stored_do_not_spend_the_decode_budget()
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create();
        for (int i = 0; i <= ColumnGossipRouter.StoreDecodesPerSlot; i++)
        {
            router.Handle(Column, gloasTopic: true, Encode(Sidecar(root: Keccak.Compute(BitConverter.GetBytes(i)))));
        }

        MessageValidity genuine = router.Handle(Column, gloasTopic: true, Encode(Sidecar()));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(pool.PendingGloasCount, Is.EqualTo(ColumnGossipRouter.StoreDecodesPerSlot + 1), "each unknown block is parked");
        Assert.That(genuine, Is.EqualTo(MessageValidity.Accepted));
    }

    [Test]
    public void Forged_flood_neither_evicts_an_earlier_candidate_nor_overfills_its_key([Values] bool sameKey)
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create();
        DataColumnSidecarGloas honest = Sidecar(root: UnknownRoot);
        router.Handle(Column, gloasTopic: true, Encode(honest));
        DataColumnSidecarGloas forged = Sidecar(root: UnknownRoot, mutate: static s => s.KzgProofs = [s.KzgProofs![1], s.KzgProofs[0]]);
        router.Handle(Column, gloasTopic: true, Encode(forged));
        Assert.That(pool.GetPendingGloas(UnknownRoot, Column).Select(static s => s.KzgProofs![0].AsSpan().ToArray()),
            Is.EquivalentTo(new[] { honest.KzgProofs![0].AsSpan().ToArray(), forged.KzgProofs![0].AsSpan().ToArray() }),
            "both candidates are kept, so availability can still find the genuine one");

        for (int i = 0; i <= DataColumnSidecarPool.MaxPendingGloasSidecars; i++)
        {
            int variant = i;
            Hash256 root = sameKey ? UnknownRoot : Keccak.Compute(BitConverter.GetBytes(variant));
            router.Handle(Column, gloasTopic: true, Encode(Sidecar(root: root, mutate: s => s.KzgProofs![0] = DistinctProof(variant))));
        }

        DataColumnSidecarGloas[] pending = pool.GetPendingGloas(UnknownRoot, Column);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(pending.Select(static s => DataColumnSidecarGloas.Encode(s)), Has.Some.EqualTo(DataColumnSidecarGloas.Encode(honest)), "the earlier candidate stays");
        Assert.That(pending, Has.Length.LessThanOrEqualTo(DataColumnSidecarPool.MaxPendingGloasCandidatesPerKey));
        Assert.That(pool.PendingGloasCount, Is.LessThanOrEqualTo(DataColumnSidecarPool.MaxPendingGloasSidecars));
    }

    [TestCase(true, MessageValidity.Rejected, MessageValidity.Accepted, TestName = "Forgery before the genuine sidecar of a held block does not suppress it")]
    [TestCase(false, MessageValidity.Accepted, MessageValidity.Ignored, TestName = "Forgery after the genuine sidecar of a held block is ignored as already seen")]
    public void Only_a_verified_sidecar_marks_its_root_and_index_seen(bool forgedFirst, MessageValidity firstExpected, MessageValidity secondExpected)
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create();
        byte[] genuine = Encode(Sidecar());
        byte[] forged = Encode(Sidecar(mutate: static s => s.KzgProofs = [s.KzgProofs![1], s.KzgProofs[0]]));

        MessageValidity first = router.Handle(Column, gloasTopic: true, forgedFirst ? forged : genuine);
        MessageValidity second = router.Handle(Column, gloasTopic: true, forgedFirst ? genuine : forged);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That((first, second), Is.EqualTo((firstExpected, secondExpected)));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.Duplicate), Is.EqualTo(forgedFirst ? 0 : 1), "a seen (root, index) is ignored before its KZG check");
        Assert.That(router.GetDropCount(ColumnGossipDropReason.FailedKzgProofs), Is.EqualTo(forgedFirst ? 1 : 0));
        Assert.That(pool.TryGetGloas(BlockRoot, Column, out DataColumnSidecarGloas? stored) ? stored.KzgProofs![0].AsSpan().ToArray() : null,
            Is.EqualTo(Sidecar().KzgProofs![0].AsSpan().ToArray()), "the genuine sidecar is stored");
    }

    [Test]
    public void Sidecar_at_the_size_and_blob_bounds_is_parked()
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create();
        int maxBlobs = (int)Sepolia.GetBlobParameters(Sepolia.GetEpoch(BlockSlot))!.Value.MaxBlobsPerBlock;
        DataColumnSidecarGloas sidecar = Sidecar(root: UnknownRoot, mutate: s => Widen(s, maxBlobs));

        MessageValidity validity = router.Handle(Column, gloasTopic: true, Encode(sidecar));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(DataColumnSidecarGloas.Encode(sidecar), Has.Length.EqualTo(44_072), "56 fixed bytes plus 21 cells and proofs of 2096 bytes");
        Assert.That(validity, Is.EqualTo(MessageValidity.Ignored));
        Assert.That(pool.GetPendingGloas(UnknownRoot, Column), Has.Length.EqualTo(1));
    }

    [Test]
    public void Stored_bid_over_its_epochs_blob_limit_does_not_accept_a_matching_sidecar()
    {
        // A later schedule entry lifts the size bound to 22 cells while the block's own epoch allows 21.
        BeaconChainSpec spec = DataColumnSidecarTestFixture.WithBlobEntry(Sepolia, new BlobScheduleEntry(Sepolia.GloasForkEpoch + 1, 22));
        SignedBeaconBlockGloas block = BlockWithBlobs();
        SszKzgCommitment commitment = DataColumnSidecarGloasTestFixture.Commitments()[0];
        block.Message!.Body!.SignedExecutionPayloadBid!.Message!.BlobKzgCommitments = [.. Enumerable.Repeat(commitment, 22)];
        Hash256 root = SszRoots.HashTreeRoot(block.Message);
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(spec, populate: (_, store) => store.PutForkedBlock(root, new ForkedSignedBeaconBlock.OfGloas(block)));

        MessageValidity validity = router.Handle(Column, gloasTopic: true, Encode(Sidecar(root: root, mutate: static s => Widen(s, 22))));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(MessageValidity.Rejected));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.FailedBlobCount), Is.EqualTo(1));
        Assert.That(pool.TryGetGloas(root, Column, out _), Is.False);
    }

    [TestCase(0UL, MessageValidity.Rejected, TestName = "Column over the blob limit naming a held block is rejected")]
    [TestCase(1UL, MessageValidity.Ignored, TestName = "Column over the blob limit naming a held block from the next slot is only ignored")]
    public void Column_over_the_blob_limit_is_convicted_only_by_a_held_block_and_a_slot_not_from_the_future(ulong slotsAhead, MessageValidity expected)
    {
        // A later schedule entry lifts the size bound to 22 cells while the block's own epoch allows 21.
        BeaconChainSpec spec = DataColumnSidecarTestFixture.WithBlobEntry(Sepolia, new BlobScheduleEntry(Sepolia.GloasForkEpoch + 1, 22));
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(spec, populate: static (_, store) => store.PutForkedBlock(BlockRoot, new ForkedSignedBeaconBlock.OfGloas(Block)));

        MessageValidity validity = router.Handle(Column, gloasTopic: true, Encode(Sidecar(slot: BlockSlot + slotsAhead, mutate: static s => Widen(s, 22))));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(expected));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.FailedBlobCount), Is.EqualTo(1));
        Assert.That(pool.GetPendingGloas(BlockRoot, Column), Is.Empty, "a column no bid can match is never parked");
    }

    [Test]
    public void Fulu_parent_slot_reads_and_gloas_block_decodes_have_separate_budgets([Values] bool spendFuluParentReads)
    {
        Hash256[] fuluRoots = [];
        Hash256[] gloasParents = [];
        (ColumnGossipRouter router, DataColumnSidecarPool _) = Create(legacyBlockIndex: true, populate: (_, store) =>
        {
            fuluRoots = StoreFuluBlocks(store, ColumnGossipRouter.StoreDecodesPerSlot);
            gloasParents = StoreGloasBlocks(store, ColumnGossipRouter.ParentSlotReadsPerSlot + 1, atBlockSlot: true);
        });
        DataColumnSidecar fulu = DataColumnSidecarTestFixture.BuildValidSidecar(Column, BlockSlot);

        MessageValidity[] spending = spendFuluParentReads
            ? [.. gloasParents[1..].Select((parent, i) => router.Handle(Column, gloasTopic: false, FuluMessage(fulu, parent, proposer: (ulong)i)))]
            : [.. fuluRoots.Select(root => router.Handle(Column, gloasTopic: true, Encode(Sidecar(root: root))))];
        MessageValidity probe = spendFuluParentReads
            ? router.Handle(Column, gloasTopic: true, Encode(Sidecar()))
            : router.Handle(Column, gloasTopic: false, FuluMessage(fulu, gloasParents[0], proposer: 1000));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(spending, Is.All.EqualTo(MessageValidity.Rejected), "fixture: every spending message reads a held block and is rejected");
        Assert.That(probe, Is.EqualTo(spendFuluParentReads ? MessageValidity.Accepted : MessageValidity.Rejected), "the probed rule's budget is still whole");
        Assert.That(router.GetDropCount(ColumnGossipDropReason.StoreDecodeBudgetSpent), Is.Zero);
    }

    [TestCase(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, TestName = "Stored record that is not snappy is not treated as an unknown block")]
    [TestCase(new byte[] { 0x03, 0x08, 0x01, 0x02, 0x03 }, TestName = "Stored record that is not a block is not treated as an unknown block")]
    public void Unreadable_stored_block_ignores_the_sidecar_without_parking_it(byte[] record)
    {
        MemDb? blocks = null;
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(populate: (db, _) =>
        {
            blocks = (MemDb)db.GetColumnDb(BeaconChainDbColumns.Blocks);
            blocks.Set(UnknownRoot.Bytes, record);
        });
        long readsBefore = blocks!.ReadsCount;

        MessageValidity validity = router.Handle(Column, gloasTopic: true, Encode(Sidecar(root: UnknownRoot)));
        for (int i = 0; i < 2; i++)
        {
            int variant = i;
            router.Handle(Column, gloasTopic: true, Encode(Sidecar(root: UnknownRoot, mutate: s => s.KzgProofs![0] = DistinctProof(variant))));
        }

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(MessageValidity.Ignored));
        Assert.That(blocks.ReadsCount - readsBefore, Is.EqualTo(1), "an unreadable record is decoded once, not once per message");
        Assert.That(router.GetDropCount(ColumnGossipDropReason.UnknownBlock), Is.EqualTo(3));
        Assert.That(pool.GetPendingGloas(UnknownRoot, Column), Is.Empty, "a candidate is kept only for a block this node may still receive");
    }

    [Test]
    public void Sidecars_of_a_stored_block_are_accepted_however_many_other_stored_blocks_are_named_first([Values] bool canonical)
    {
        Hash256[] roots = [];
        MemDb? blocks = null;
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(populate: (db, store) =>
        {
            blocks = (MemDb)db.GetColumnDb(BeaconChainDbColumns.Blocks);
            roots = StoreFuluBlocks(store, 4 * ColumnGossipRouter.StoreDecodesPerSlot);
            store.SetCanonicalRoot(BlockSlot, canonical ? BlockRoot : Keccak.Compute("competing block"));
        });
        long readsBefore = blocks!.ReadsCount;
        RouteStoredRoots(router, roots);

        MessageValidity genuine = router.Handle(Column, gloasTopic: true, Encode(Sidecar()));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(genuine, Is.EqualTo(MessageValidity.Accepted));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.SlotMismatch), Is.EqualTo(roots.Length));
        Assert.That(router.GetDropCount(ColumnGossipDropReason.StoreDecodeBudgetSpent), Is.Zero);
        Assert.That(blocks.ReadsCount - readsBefore, Is.Zero, "no block record is read for a sidecar");
        Assert.That(pool.TryGetGloas(BlockRoot, Column, out _), Is.True);
    }

    [TestCase(false, TestName = "The_summary_of_a_stored_block_serves_a_router_started_after_a_restart")]
    [TestCase(true, TestName = "A_block_stored_before_the_summary_existed_is_decoded_once_and_then_served_from_its_summary")]
    public void Stored_summaries_serve_a_restarted_router_without_further_decodes(bool legacyBlockIndex)
    {
        MemColumnsDb<BeaconChainDbColumns>? database = null;
        MemDb? blocks = null;
        (ColumnGossipRouter router, _) = Create(legacyBlockIndex: legacyBlockIndex, populate: (db, _) =>
        {
            database = db;
            blocks = (MemDb)db.GetColumnDb(BeaconChainDbColumns.Blocks);
        });
        long readsBefore = blocks!.ReadsCount;
        MessageValidity? first = null;
        long readsForFirst = 0;
        if (legacyBlockIndex)
        {
            first = router.Handle(Column, gloasTopic: true, Encode(Sidecar()));
            readsForFirst = blocks.ReadsCount - readsBefore;
        }

        DataColumnSidecarPool pool = BeaconTestServices.CreateDataColumnSidecarPool();
        ColumnGossipRouter restarted = BeaconTestServices.CreateColumnGossipRouter(Sepolia, new SlotClock(Sepolia, WallClock(Sepolia, BlockSlot)), LimboLogs.Instance, pool, new BeaconChainStore(database!, Sepolia));
        restarted.Start(_ => CreateTopic(), ForkDigest.Compute(Sepolia, Sepolia.GetEpoch(BlockSlot)), [Column]);

        MessageValidity genuine = restarted.Handle(Column, gloasTopic: true, Encode(Sidecar()));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        if (legacyBlockIndex)
        {
            Assert.That(first, Is.EqualTo(MessageValidity.Accepted));
            Assert.That(readsForFirst, Is.EqualTo(1), "the old record is decoded to write its summary");
        }
        Assert.That(genuine, Is.EqualTo(MessageValidity.Accepted));
        Assert.That(blocks.ReadsCount - readsBefore, Is.EqualTo(legacyBlockIndex ? 1 : 0), "the restarted router reads no block record");
    }

    private static (ColumnGossipRouter Router, DataColumnSidecarPool Pool) Create(BeaconChainSpec? spec = null, ulong? wallSlot = null, ulong[]? subscribed = null,
        Action<MemColumnsDb<BeaconChainDbColumns>, BeaconChainStore>? populate = null, ManualTimestamper? timestamper = null, FailedBlockRoots? failedBlocks = null, bool legacyBlockIndex = false)
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool, _) = CreateWithTopic(spec, wallSlot, subscribed, populate, timestamper, failedBlocks, legacyBlockIndex);
        return (router, pool);
    }

    private static (ColumnGossipRouter Router, DataColumnSidecarPool Pool, ITopic Topic) CreateWithTopic(BeaconChainSpec? spec = null, ulong? wallSlot = null, ulong[]? subscribed = null,
        Action<MemColumnsDb<BeaconChainDbColumns>, BeaconChainStore>? populate = null, ManualTimestamper? timestamper = null, FailedBlockRoots? failedBlocks = null, bool legacyBlockIndex = false)
    {
        spec ??= Sepolia;
        ulong slot = wallSlot ?? BlockSlot;
        MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStore store = new(db, spec);
        if (spec == Sepolia)
        {
            store.PutForkedBlock(BlockRoot, new ForkedSignedBeaconBlock.OfGloas(Block));
            store.PutForkedBlock(FuluBlockRoot, new ForkedSignedBeaconBlock.OfFulu(FuluBlock));
        }

        populate?.Invoke(db, store);
        if (legacyBlockIndex)
        {
            StripBlockSummaries(db);
        }

        DataColumnSidecarPool pool = BeaconTestServices.CreateDataColumnSidecarPool();
        SlotClock clock = new(spec, timestamper ?? WallClock(spec, slot));
        ColumnGossipRouter router = BeaconTestServices.CreateColumnGossipRouter(spec, clock, LimboLogs.Instance, pool, store, failedBlocks: failedBlocks);
        ITopic topic = CreateTopic();
        router.Start(_ => topic, ForkDigest.Compute(spec, spec.GetEpoch(slot)), subscribed ?? [Column]);
        return (router, pool, topic);
    }

    private static void StripBlockSummaries(MemColumnsDb<BeaconChainDbColumns> db)
    {
        MemDb index = (MemDb)db.GetColumnDb(BeaconChainDbColumns.BlockIndex);
        foreach (byte[] key in index.GetAllKeys().Where(static key => key.Length == 1 + Hash256.Size && key[0] == BeaconChainStore.BlockSummaryKeyPrefix).ToArray())
        {
            index.Remove(key);
        }
    }

    private static ManualTimestamper WallClock(BeaconChainSpec spec, ulong slot) =>
        new(DateTime.UnixEpoch.AddSeconds(spec.GenesisTime + slot * spec.SecondsPerSlot + 6));

    private static Hash256[] StoreFuluBlocks(BeaconChainStore store, int count)
    {
        Hash256[] roots = new Hash256[count];
        for (int i = 0; i < count; i++)
        {
            SignedBeaconBlock fulu = CreateMinimalBlock(FirstGloasSlot - 2 - (ulong)i);
            roots[i] = SszRoots.HashTreeRoot(fulu.Message!);
            store.PutForkedBlock(roots[i], new ForkedSignedBeaconBlock.OfFulu(fulu));
        }

        return roots;
    }

    private static Hash256[] StoreGloasBlocks(BeaconChainStore store, int count, bool atBlockSlot)
    {
        Hash256[] roots = new Hash256[count];
        for (int i = 0; i < count; i++)
        {
            SignedBeaconBlockGloas gloas = CreateMinimalGloasBlock(atBlockSlot ? BlockSlot : BlockSlot + 1 + (ulong)i);
            if (atBlockSlot)
            {
                gloas.Message!.ProposerIndex = 100 + (ulong)i;
            }
            roots[i] = SszRoots.HashTreeRoot(gloas.Message!);
            store.PutForkedBlock(roots[i], new ForkedSignedBeaconBlock.OfGloas(gloas));
        }

        return roots;
    }

    private static void RouteStoredRoots(ColumnGossipRouter router, Hash256[] roots)
    {
        foreach (Hash256 root in roots)
        {
            router.Handle(Column, gloasTopic: true, Encode(Sidecar(root: root)));
        }
    }

    // The inclusion proof binds the commitments to the header's body root only, so parent and proposer can be rewritten.
    private static byte[] FuluMessage(DataColumnSidecar sidecar, Hash256 parent, ulong proposer)
    {
        sidecar.SignedBlockHeader!.Message!.ParentRoot = parent;
        sidecar.SignedBlockHeader.Message.ProposerIndex = proposer;
        return Snappy.CompressToArray(DataColumnSidecar.Encode(sidecar));
    }

    private static SignedBeaconBlockGloas BlockWithBlobs()
    {
        SignedBeaconBlockGloas block = CreateMinimalGloasBlock(FirstGloasSlot + 1);
        block.Message!.Body!.SignedExecutionPayloadBid!.Message!.BlobKzgCommitments = DataColumnSidecarGloasTestFixture.Commitments();
        return block;
    }

    private static DataColumnSidecarGloas Sidecar(ulong index = Column, ulong? slot = null, Hash256? root = null, Action<DataColumnSidecarGloas>? mutate = null)
    {
        DataColumnSidecarGloas sidecar = DataColumnSidecarGloasTestFixture.BuildSidecar(Column, slot ?? BlockSlot, root ?? BlockRoot);
        sidecar.Index = index;
        mutate?.Invoke(sidecar);
        return sidecar;
    }

    private static void Widen(DataColumnSidecarGloas sidecar, int cells)
    {
        sidecar.Column = [.. Enumerable.Repeat(sidecar.Column![0], cells)];
        sidecar.KzgProofs = [.. Enumerable.Repeat(sidecar.KzgProofs![0], cells)];
    }

    private static byte[] Encode(DataColumnSidecarGloas sidecar) => Snappy.CompressToArray(DataColumnSidecarGloas.Encode(sidecar));

    [Test]
    public async Task Deferred_gloas_column_forwards_or_penalizes_its_peer([Values] bool badProof)
    {
        BeaconChainStore? store = null;
        (ColumnGossipRouter router, _) = Create(populate: (_, value) => store = value);
        byte[] payload = Encode(Sidecar(root: UnknownRoot,
            mutate: badProof ? static value => value.KzgProofs = [value.KzgProofs![1], value.KzgProofs[0]] : null));
        await GossipRouterTests.AssertDeferredPeerPenaltyAsync(GossipTopics.DataColumnSidecarTopicName(Column), payload, verdict =>
        {
            router.Handle(Column, true, payload, verdict, DeliveringPeer);
            Assert.That(verdict.IsCompleted, Is.False, "unknown-block gossip retains its sender's verdict");
            store!.PutForkedBlock(UnknownRoot, new ForkedSignedBeaconBlock.OfGloas(Block));
            router.RetryPendingGloas();
            return Task.CompletedTask;
        }, badProof ? MessageValidity.Rejected : MessageValidity.Accepted);
    }

    [Test]
    [NonParallelizable]
    public void Deferred_gloas_column_is_settled_after_all_block_checks([Values] bool badProof, [Values] bool wrongSlot, [Values] bool failedBlock)
    {
        BeaconChainStore? store = null;
        FailedBlockRoots failed = new();
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(populate: (_, value) => store = value, failedBlocks: failed);
        DataColumnSidecarGloas sidecar = Sidecar(root: UnknownRoot,
            mutate: badProof ? static value => value.KzgProofs = [value.KzgProofs![1], value.KzgProofs[0]] : null);
        List<MessageValidity> given = [];
        GossipVerdict verdict = new(validity => { given.Add(validity); return true; }, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(router.Handle(Column, true, Encode(sidecar), verdict, DeliveringPeer), Is.EqualTo(MessageValidity.Ignored));
            Assert.That((given.Count, verdict.IsHandedOff), Is.EqualTo((0, true)));
        }
        SignedBeaconBlockGloas namedBlock = CreateMinimalGloasBlock(wrongSlot ? BlockSlot + 1 : BlockSlot);
        namedBlock.Message!.Body!.SignedExecutionPayloadBid!.Message!.BlobKzgCommitments = DataColumnSidecarGloasTestFixture.Commitments();
        store!.PutForkedBlock(UnknownRoot, new ForkedSignedBeaconBlock.OfGloas(namedBlock));
        if (failedBlock) failed.Add(UnknownRoot, BlockSlot);
        ulong accepted = Interlocked.Read(ref Metrics.GossipAcceptedCount);
        router.RetryPendingGloas();

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(given, Is.EqualTo(new[] { badProof || wrongSlot || failedBlock ? MessageValidity.Rejected : MessageValidity.Accepted }));
        Assert.That(pool.TryGetGloas(UnknownRoot, Column, out _), Is.EqualTo(!badProof && !wrongSlot && !failedBlock));
        Assert.That(pool.GetPendingGloas(UnknownRoot, Column), Is.Empty);
        Assert.That(Interlocked.Read(ref Metrics.GossipAcceptedCount) - accepted, Is.EqualTo(badProof || wrongSlot || failedBlock ? 0 : 1));
    }

    [Test]
    public void Early_gloas_column_is_accepted_on_its_slot_and_unresolved_columns_expire([Values] bool blockArrives)
    {
        ManualTimestamper time = WallClock(Sepolia, BlockSlot - 1);
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(wallSlot: BlockSlot - 1, timestamper: time);
        Hash256 root = blockArrives ? BlockRoot : UnknownRoot;
        List<MessageValidity> given = [];
        GossipVerdict verdict = new(validity => { given.Add(validity); return true; }, null);
        router.Handle(Column, true, Encode(Sidecar(root: root)), verdict, DeliveringPeer);
        Assert.That(given, Is.Empty);

        time.Add(TimeSpan.FromSeconds(Sepolia.SecondsPerSlot));
        router.RetryPendingGloas();
        if (!blockArrives)
        {
            Assert.That(given, Is.Empty);
            time.Add(TimeSpan.FromSeconds(2 * Sepolia.SecondsPerSlot));
            router.RetryPendingGloas();
        }

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(given, Is.EqualTo(new[] { blockArrives ? MessageValidity.Accepted : MessageValidity.Ignored }));
        Assert.That(pool.TryGetGloas(root, Column, out _), Is.EqualTo(blockArrives));
        Assert.That(pool.GetPendingGloas(root, Column), Is.Empty);
    }

    [Test]
    public void Abandoned_gloas_column_is_removed_and_never_accepted([Values] bool pubsubExpired)
    {
        BeaconChainStore? store = null;
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(populate: (_, value) => store = value);
        List<MessageValidity> given = [];
        GossipVerdict verdict = new(validity => { given.Add(validity); return !pubsubExpired; }, null);
        router.Handle(Column, true, Encode(Sidecar(root: UnknownRoot)), verdict, DeliveringPeer);
        if (!pubsubExpired) verdict.Abandon();
        store!.PutForkedBlock(UnknownRoot, new ForkedSignedBeaconBlock.OfGloas(Block));
        router.RetryPendingGloas();
        router.RetryPendingGloas();

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(given.Count, Is.EqualTo(pubsubExpired ? 1 : 0));
        Assert.That(pool.TryGetGloas(UnknownRoot, Column, out _), Is.False);
        Assert.That(pool.GetPendingGloas(UnknownRoot, Column), Is.Empty);
        Assert.That(router.Handle(Column, true, Encode(Sidecar(root: UnknownRoot))), Is.EqualTo(MessageValidity.Accepted), "a late verdict must leave no seen claim");
    }

    [Test]
    public void Parking_rechecks_only_the_new_column_and_closes_the_import_race([Values] bool importDuringParking)
    {
        BeaconChainStore? store = null;
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create(populate: (_, value) => store = value);
        void Import() => store!.PutForkedBlock(UnknownRoot, new ForkedSignedBeaconBlock.OfGloas(Block));
        if (importDuringParking) Assert.That(pool.TryWatch(UnknownRoot, [Column], gloas: true, Import), Is.True);
        GossipVerdict first = new(static _ => true, null);
        router.Handle(Column, true, Encode(Sidecar(root: UnknownRoot)), first, DeliveringPeer);
        if (!importDuringParking)
        {
            Import();
            GossipVerdict second = new(static _ => true, null);
            router.Handle(Column, true, Encode(Sidecar(root: Hash256.Zero)), second, DeliveringPeer);
        }
        Assert.That(first.IsCompleted, Is.EqualTo(importDuringParking));
        router.RetryPendingGloas();
        Assert.That(pool.TryGetGloas(UnknownRoot, Column, out _), Is.True);
    }

    [Test]
    public void Gloas_verdict_completed_during_pool_insertion_does_not_resurrect_the_candidate()
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create();
        GossipVerdict verdict = new(static _ => true, null);
        Assert.That(pool.TryWatch(UnknownRoot, [Column], gloas: true, verdict.Abandon), Is.True);

        router.Handle(Column, true, Encode(Sidecar(root: UnknownRoot)), verdict, DeliveringPeer);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(verdict.IsCompleted, Is.True);
        Assert.That(pool.GetPendingGloas(UnknownRoot, Column), Is.Empty);
        GossipVerdict replacement = new(static _ => true, null);
        router.Handle(Column, true, Encode(Sidecar(root: UnknownRoot)), replacement, DeliveringPeer);
        Assert.That(replacement.IsHandedOff, Is.True, "completion released the peer allowance too");
        replacement.Abandon();
    }

    [Test]
    public void Verdict_cleanup_failure_still_releases_the_reservation([Values] bool registerAfterEnd, [Values] bool abandoned)
    {
        int released = 0;
        GossipVerdict verdict = new(static _ => true, () => released++);
        Action end = () =>
        {
            if (abandoned) verdict.Abandon();
            else verdict.Complete(MessageValidity.Accepted);
        };
        Action cleanup = static () => throw new InvalidOperationException("cleanup failed");
        if (registerAfterEnd)
        {
            end();
            Assert.That(() => verdict.ReleaseOnEnd(cleanup), Throws.TypeOf<InvalidOperationException>());
        }
        else
        {
            verdict.ReleaseOnEnd(cleanup);
            Assert.That(end, Throws.TypeOf<InvalidOperationException>());
        }

        Assert.That((released, verdict.Completion.IsCompleted), Is.EqualTo((1, true)));
    }

    [Test]
    public void Completing_a_verdict_reopens_one_place_for_its_root_and_column()
    {
        (ColumnGossipRouter router, _) = Create();
        byte[] message = Encode(Sidecar(root: UnknownRoot));
        GossipVerdict[] held = new GossipVerdict[DataColumnSidecarPool.MaxPendingGloasCandidatesPerKey];
        foreach (ref GossipVerdict verdict in held.AsSpan())
        {
            verdict = new(static _ => true, null);
            PeerId source = new Nethermind.Libp2p.Core.Identity(privateKey: null, Nethermind.Libp2p.Core.Dto.KeyType.Secp256K1).PeerId;
            router.Handle(Column, true, message, verdict, source);
            Assert.That(verdict.IsHandedOff, Is.True);
        }

        GossipVerdict next = new(static _ => true, null);
        router.Handle(Column, true, message, next, DeliveringPeer);
        Assert.That(next.IsHandedOff, Is.False);
        held[0].Abandon();
        router.Handle(Column, true, message, next, DeliveringPeer);
        Assert.That(next.IsHandedOff, Is.True);
        foreach (GossipVerdict verdict in held) verdict.Abandon();
        next.Abandon();
    }

    [Test]
    public void Pending_gloas_columns_are_bounded_per_peer_and_subnet()
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool) = Create();
        GossipVerdict first = new(static _ => true, null);
        GossipVerdict second = new(static _ => true, null);
        router.Handle(Column, true, Encode(Sidecar(root: UnknownRoot)), first, DeliveringPeer);
        router.Handle(Column, true, Encode(Sidecar(root: Hash256.Zero)), second, DeliveringPeer);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(first.IsHandedOff, Is.True);
        Assert.That(second.IsHandedOff, Is.False);
        Assert.That(pool.PendingGloasCount, Is.EqualTo(2), "a candidate beyond the verdict allowance remains available for recovery");
        first.Abandon();
        router.Handle(Column, true, Encode(Sidecar(root: Hash256.Zero)), second, DeliveringPeer);
        Assert.That(second.IsHandedOff, Is.True, "abandonment releases the peer's queue allowance");
        second.Abandon();
        Assert.That(pool.PendingGloasCount, Is.EqualTo(1), "the candidate without a retained verdict remains available for recovery");
    }

    private static SszKzgCommitment DistinctProof(int variant)
    {
        byte[] proof = new byte[SszKzgCommitment.KzgCommitmentLength];
        BitConverter.TryWriteBytes(proof, variant);
        return SszKzgCommitment.FromSpan(proof);
    }

    private static TestCaseData Case(string name, DataColumnSidecarGloas sidecar, ulong subnet, MessageValidity expected, ColumnGossipDropReason? reason, Outcome outcome) =>
        new TestCaseData(sidecar, subnet, expected, reason, outcome).SetName(name);

    private static ITopic CreateTopic()
    {
        ITopic topic = Substitute.For<ITopic>();
        topic.IsSubscribed.Returns(true);
        return topic;
    }
}
