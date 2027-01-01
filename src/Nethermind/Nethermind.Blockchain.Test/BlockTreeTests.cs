// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.Test.Blocks;
using Nethermind.Blockchain.Visitors;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Consensus.Stateless;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Specs;
using Nethermind.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Repositories;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Core.Caching;
using ThreadingTimeout = System.Threading.Timeout;

namespace Nethermind.Blockchain.Test;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class BlockTreeTests
{
    [Test]
    public void DefaultPreMergeSuggestionGuardStillRejectsLighterHeaders()
    {
        BlockTree tree = BuildBlockTree();
        Block genesis = Build.A.Block.Genesis.TestObject;
        tree.SuggestBlock(genesis);

        Block heavier = Build.A.Block
            .WithNumber(1)
            .WithParent(genesis)
            .WithDifficulty((UInt256)2)
            .TestObject;
        tree.SuggestBlock(heavier);

        Block lighter = Build.A.Block
            .WithNumber(1)
            .WithParent(genesis)
            .WithDifficulty((UInt256)1)
            .TestObject;
        tree.SuggestBlock(lighter);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.BestSuggestedHeader?.Hash, Is.EqualTo(heavier.Hash));
            Assert.That(tree.BestSuggestedBody?.Hash, Is.EqualTo(heavier.Hash));
        }
    }

    [Test]
    public void ProtectedSuggestionGuardAllowsAnAlternatePolicyToPromoteLighterHeader()
    {
        BlockTreeBuilder builder = BuildBlockTreeBuilder();
        AlternatePolicyBlockTree tree = new(builder);
        Block genesis = Build.A.Block.Genesis.TestObject;
        tree.SuggestBlock(genesis);

        Block heavier = Build.A.Block
            .WithNumber(1)
            .WithParent(genesis)
            .WithDifficulty((UInt256)2)
            .TestObject;
        tree.SuggestBlock(heavier);

        Block lighter = Build.A.Block
            .WithNumber(1)
            .WithParent(genesis)
            .WithDifficulty((UInt256)1)
            .TestObject;
        tree.SuggestBlock(lighter);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.BestSuggestedHeader?.Hash, Is.EqualTo(lighter.Hash));
            Assert.That(tree.BestSuggestedBody?.Hash, Is.EqualTo(lighter.Hash));
            Assert.That(tree.GetTotalDifficulty(tree.BestSuggestedHeader!), Is.EqualTo(genesis.Difficulty + lighter.Difficulty));
        }
    }

    [Test]
    public void KnownLowerHeaderPayloadTakesTheExistingAlreadyKnownPath()
    {
        BlockTree tree = BuildBlockTree();
        Block genesis = Build.A.Block.Genesis.TestObject;
        tree.SuggestBlock(genesis);

        Block mainBlock = Build.A.Block
            .WithNumber(1)
            .WithParent(genesis)
            .WithDifficulty((UInt256)2)
            .TestObject;
        tree.SuggestBlock(mainBlock);
        Block mainHead = Build.A.Block
            .WithNumber(2)
            .WithParent(mainBlock)
            .WithDifficulty((UInt256)2)
            .TestObject;
        tree.SuggestBlock(mainHead);

        Block lowerBranch = Build.A.Block
            .WithNumber(1)
            .WithParent(genesis)
            .WithDifficulty((UInt256)1)
            .TestObject;
        AddBlockResult headerResult = tree.SuggestHeader(lowerBranch.Header);
        AddBlockResult blockResult = tree.SuggestBlock(lowerBranch);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headerResult, Is.EqualTo(AddBlockResult.Added));
            Assert.That(blockResult, Is.EqualTo(AddBlockResult.AlreadyKnown));
            Assert.That(tree.BestSuggestedHeader?.Hash, Is.EqualTo(mainHead.Hash));
            Assert.That(tree.BestSuggestedBody?.Hash, Is.EqualTo(mainHead.Hash));
        }
    }

    [Test]
    public void AlternateKnownHeaderPolicyReachesNormalPromotionHooks()
    {
        BlockTreeBuilder builder = BuildBlockTreeBuilder();
        AlternatePolicyBlockTree tree = new(builder);
        Block genesis = Build.A.Block.Genesis.TestObject;
        tree.SuggestBlock(genesis);

        Block main = Build.A.Block
            .WithNumber(1)
            .WithParent(genesis)
            .WithDifficulty((UInt256)2)
            .TestObject;
        tree.SuggestBlock(main);
        Block lower = Build.A.Block
            .WithNumber(1)
            .WithParent(genesis)
            .WithDifficulty((UInt256)1)
            .WithExtraData([0x01])
            .TestObject;
        int lowerPromotionNotifications = 0;
        tree.NewBestSuggestedBlock += (_, args) =>
        {
            if (args.Block.Hash == lower.Hash) lowerPromotionNotifications++;
        };
        AddBlockResult headerResult = tree.SuggestHeader(lower.Header);
        AddBlockResult blockResult = tree.SuggestBlock(lower);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headerResult, Is.EqualTo(AddBlockResult.Added));
            Assert.That(blockResult, Is.EqualTo(AddBlockResult.Added));
            Assert.That(tree.BestSuggestedHeader?.Hash, Is.EqualTo(lower.Hash));
            Assert.That(tree.BestSuggestedBody?.Hash, Is.EqualTo(lower.Hash));
            Assert.That(lowerPromotionNotifications, Is.EqualTo(1));
        }
    }

    [Test]
    public void IsKnownBlock_requires_the_correct_canonical_head_number([Range(-1, 1)] int offset)
    {
        BlockTree tree = Build.A.BlockTree().OfChainLength(3).TestObject;
        Block head = tree.Head!;
        ulong requestedNumber = (ulong)((long)head.Number + offset);
        Assert.That(tree.IsKnownBlock(requestedNumber, head.Hash!), Is.EqualTo(offset == 0));
    }

    [Test]
    public void IsKnownBlock_does_not_accept_an_unknown_hash_above_the_progress_bound()
    {
        BlockTree tree = Build.A.BlockTree().OfChainLength(3).TestObject;
        Assert.That(tree.IsKnownBlock(tree.BestKnownNumber + 1, TestItem.KeccakA), Is.False);
    }

    [Test]
    public void IsKnownBlock_does_not_accept_header_only_beacon_metadata([Values] bool aboveProgressBound)
    {
        BlockTree tree = Build.A.BlockTree().OfChainLength(3).TestObject;
        Block head = tree.Head!;
        ulong number = head.Number + (aboveProgressBound ? 1UL : 0UL);
        BlockHeader beacon = Build.A.BlockHeader.WithNumber(number)
            .WithParentHash(aboveProgressBound ? head.Hash! : head.ParentHash!)
            .WithExtraData([1])
            .TestObject;
        Assert.That(tree.Insert(beacon, BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded), Is.EqualTo(AddBlockResult.Added));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.IsKnownBeaconBlock(number, beacon.Hash!), Is.True);
            Assert.That(tree.IsKnownBlock(number, beacon.Hash!), Is.False);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Maintenance_waits_for_transient_ordinary_mutation([Values] bool releaseBeforeTimeout)
    {
        BlockTreeMutationLock mutationLock = new();
        TaskCompletionSource<bool> completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread contender = new(() =>
        {
            try
            {
                bool entered = releaseBeforeTimeout
                    ? mutationLock.TryEnter(out BlockTreeMutationLock.Scope scope, maintenance: true, ThreadingTimeout.InfiniteTimeSpan)
                    : mutationLock.TryEnter(out scope, maintenance: true);
                using (scope) completed.SetResult(entered);
            }
            catch (Exception exception) { completed.SetException(exception); }
        });
        using (mutationLock.Enter())
        {
            contender.Start();
            Assert.That(SpinWait.SpinUntil(() => completed.Task.IsCompleted ||
                (contender.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(10)), Is.True);
            if (releaseBeforeTimeout)
                Assert.That(completed.Task.IsCompleted, Is.False, "transient contention must wait instead of refusing immediately");
            else
                Assert.That(contender.Join(TimeSpan.FromSeconds(10)), Is.True, "maintenance must have a bounded wait");
        }
#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
        Assert.That(await completed.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(releaseBeforeTimeout));
#pragma warning restore NUnit2045
        Assert.That(contender.Join(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(mutationLock.TryEnter(out BlockTreeMutationLock.Scope retry, maintenance: true), Is.True);
        retry.Dispose();
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Lowest_served_block_follows_the_latest_push_but_never_drops_below_the_published_boundary()
    {
        BlockTree tree = Build.A.BlockTree().OfChainLength(3).TestObject;
        ulong published = tree.GetLowestBlock();

        tree.UpdateLowestServedBlock(published + 500);
        Assert.That(tree.LowestServedBlock, Is.EqualTo(published + 500));

        tree.UpdateLowestServedBlock(published + 100);
        Assert.That(tree.LowestServedBlock, Is.EqualTo(published + 100), "the served floor follows a descending frontier down");

        tree.UpdateLowestServedBlock(0);
        Assert.That(tree.LowestServedBlock, Is.EqualTo(published), "the served floor never reports below the published boundary");
    }

    [TestCase(1UL, 0UL, 0UL)]
    [TestCase(2UL, 0UL, 2UL)]
    [TestCase(1UL, 3UL, 3UL)]
    [TestCase(10UL, 0UL, null)] // Floor above the stored chain, as while headers still sync down to the barrier.
    [MaxTime(Timeout.MaxTestTime)]
    public void Earliest_resolves_to_the_lowest_served_block(ulong oldestBlock, ulong servedFrontier, ulong? expected)
    {
        BlockTree tree = Build.A.BlockTree().OfChainLength(5).TestObject;
        tree.NewOldestBlock(oldestBlock);
        tree.UpdateLowestServedBlock(servedFrontier);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(((IBlockFinder)tree).FindBlock(BlockParameter.Earliest)?.Number, Is.EqualTo(expected));
            Assert.That(((IBlockFinder)tree).FindHeader(BlockParameter.Earliest)?.Number, Is.EqualTo(expected));
        }
    }

    private IContainer? _rewindContainer;

    private TestMemDb _blocksInfosDb = null!;
    private TestMemDb _headersDb = null!;
    private TestMemDb _blocksDb = null!;

    [TearDown]
    public void TearDown()
    {
        _rewindContainer?.Dispose();
        _blocksDb?.Dispose();
        _headersDb?.Dispose();
    }

    private BlockTree BuildBlockTree() => BuildBlockTreeBuilder().TestObject;

    private BlockTreeBuilder BuildBlockTreeBuilder()
    {
        _blocksDb = new TestMemDb();
        _headersDb = new TestMemDb();
        _blocksInfosDb = new TestMemDb();
        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithBlocksDb(_blocksDb)
            .WithHeadersDb(_headersDb)
            .WithBlockInfoDb(_blocksInfosDb)
            .WithoutSettingHead;
        return builder;
    }

    private static void AddToMain(BlockTree blockTree, Block block0)
    {
        blockTree.SuggestBlock(block0);
        blockTree.TryUpdateMainChain(block0.Header, true, preloadedBlocks: new[] { block0 });
    }

    private (BlockTree blockTree, Block genesis) BuildBlockTreeWithGenesis(bool forceUpdateHead = false)
    {
        BlockTree blockTree = BuildBlockTree();
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        blockTree.SuggestBlock(genesis);
        blockTree.TryUpdateMainChain(genesis.Header, wereProcessed: true, forceUpdateHeadBlock: forceUpdateHead, preloadedBlocks: new[] { genesis });
        return (blockTree, genesis);
    }

    private static Block[] BuildAndSuggestChain(BlockTree blockTree, Block parent, int count)
    {
        Block[] chain = new Block[count];
        for (int i = 0; i < count; i++)
        {
            chain[i] = Build.A.Block.WithNumber(parent.Number + 1).WithParent(parent).TestObject;
            blockTree.SuggestBlock(chain[i]);
            parent = chain[i];
        }
        return chain;
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_persists_generated_block_access_lists_for_processed_blocks()
    {
        _blocksDb = new TestMemDb();
        _headersDb = new TestMemDb();
        _blocksInfosDb = new TestMemDb();

        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithBlocksDb(_blocksDb)
            .WithHeadersDb(_headersDb)
            .WithBlockInfoDb(_blocksInfosDb)
            .WithoutSettingHead;
        BlockTree blockTree = builder.TestObject;
        IBlockAccessListStore blockAccessListStore = builder.BlockAccessListStore;

        Block genesis = Build.A.Block.Genesis.TestObject;
        AddToMain(blockTree, genesis);

        Block block = Build.A.Block
            .WithNumber(1)
            .WithParent(genesis)
            .TestObject;

        Assert.That(blockTree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));
        using MemoryManager<byte>? missingBal = blockAccessListStore.GetRlp(block.Number, block.Hash!);
        Assert.That(missingBal, Is.Null);

        byte[] encodedBal = Rlp.Encode(new ReadOnlyBlockAccessList());
        block.GeneratedBlockAccessList = new GeneratedBlockAccessList();
        block.EncodedBlockAccessList = encodedBal;
        block.Header.BlockAccessListHash = new Hash256(ValueKeccak.Compute(encodedBal).Bytes);

        blockTree.TryUpdateMainChain(block.Header, true, preloadedBlocks: new[] { block });

        using MemoryManager<byte>? persistedBal = blockAccessListStore.GetRlp(block.Number, block.Hash!);
        Assert.That(persistedBal, Is.Not.Null);
        Assert.That(persistedBal!.Memory, Is.SequenceEqualTo(encodedBal));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Add_genesis_shall_notify()
    {
        bool hasNotified = false;
        BlockTree blockTree = BuildBlockTree();
        blockTree.NewHeadBlock += (_, _) => { hasNotified = true; };

        bool hasNotifiedNewSuggested = false;
        blockTree.NewSuggestedBlock += (_, _) => { hasNotifiedNewSuggested = true; };

        Block block = Build.A.Block.WithNumber(0).TestObject;
        AddBlockResult result = blockTree.SuggestBlock(block);
        blockTree.TryUpdateMainChain(block.Header, true, preloadedBlocks: new[] { block });

        AssertSuggestNotifications(result, hasNotified, hasNotifiedNewSuggested);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Add_genesis_shall_work_even_with_0_difficulty()
    {
        bool hasNotified = false;
        BlockTree blockTree = BuildBlockTree();
        blockTree.NewBestSuggestedBlock += (_, _) => { hasNotified = true; };

        bool hasNotifiedNewSuggested = false;
        blockTree.NewSuggestedBlock += (_, _) => { hasNotifiedNewSuggested = true; };

        Block block = Build.A.Block.WithNumber(0).WithDifficulty(0).TestObject;
        AddBlockResult result = blockTree.SuggestBlock(block);

        AssertSuggestNotifications(result, hasNotified, hasNotifiedNewSuggested);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Suggesting_genesis_many_times_does_not_cause_any_trouble()
    {
        BlockTree blockTree = BuildBlockTree();
        Block blockA = Build.A.Block.WithNumber(0).TestObject;
        Block blockB = Build.A.Block.WithNumber(0).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.SuggestBlock(blockA), Is.EqualTo(AddBlockResult.Added));
            Assert.That(blockTree.SuggestBlock(blockB), Is.EqualTo(AddBlockResult.AlreadyKnown));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Shall_notify_on_new_head_block_after_genesis()
    {
        bool hasNotified = false;
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        blockTree.SuggestBlock(block0);
        blockTree.NewHeadBlock += (_, _) => { hasNotified = true; };

        bool hasNotifiedNewSuggested = false;
        blockTree.NewSuggestedBlock += (_, _) => { hasNotifiedNewSuggested = true; };

        AddBlockResult result = blockTree.SuggestBlock(block1);
        blockTree.TryUpdateMainChain(block1.Header, true, preloadedBlocks: new[] { block1 });

        AssertSuggestNotifications(result, hasNotified, hasNotifiedNewSuggested);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Shall_notify_new_head_block_once_and_block_added_to_main_multiple_times_when_adding_multiple_blocks_at_once()
    {
        int newHeadBlockNotifications = 0;
        int blockAddedToMainNotifications = 0;

        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithDifficulty(0).WithParent(block1).TestObject;
        Block block3 = Build.A.Block.WithNumber(3).WithDifficulty(0).WithParent(block2).TestObject;

        // Canonicalize genesis first (as a real node does) so the later walk stops at it instead of moving it.
        blockTree.SuggestBlock(block0);
        blockTree.TryUpdateMainChain(block0.Header, true);
        blockTree.NewHeadBlock += (_, _) => { newHeadBlockNotifications++; };
        blockTree.BlockAddedToMain += (_, _) => { blockAddedToMainNotifications++; };

        blockTree.SuggestBlock(block1);
        blockTree.SuggestBlock(block2);
        blockTree.SuggestBlock(block3);
        blockTree.TryUpdateMainChain(block3.Header, true, preloadedBlocks: new[] { block1, block2, block3 });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(newHeadBlockNotifications, Is.EqualTo(1), "new head block");
            Assert.That(blockAddedToMainNotifications, Is.EqualTo(3), "block added to main");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_fires_main_chain_events_after_chain_level_repository_batch_flushed()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithDifficulty(3).WithParent(block1).TestObject;

        AddToMain(blockTree, block0);
        blockTree.SuggestBlock(block1);
        blockTree.SuggestBlock(block2);

        List<bool> blockAddedDbObservations = [];
        bool newHeadDbObserved = false;
        bool onUpdateDbObserved = false;

        // A new ChainLevelInfoRepository instance starts with an empty cache, so HasBlockOnMainChain
        // can only be observed via the underlying IDb. Pre-fix, TryUpdateMainChain held its write batch
        // open across the event invocations, so a fresh repository would miss the new canonical
        // markers. After the fix, the batch is disposed (and therefore flushed) before any of these
        // events fires, so each subscriber observes a fully persisted level.
        blockTree.BlockAddedToMain += (_, e) =>
        {
            ChainLevelInfoRepository freshRepo = new(_blocksInfosDb);
            ChainLevelInfo? level = freshRepo.LoadLevel(e.Block.Number);
            blockAddedDbObservations.Add(level?.HasBlockOnMainChain == true);
        };
        blockTree.NewHeadBlock += (_, e) =>
        {
            ChainLevelInfoRepository freshRepo = new(_blocksInfosDb);
            ChainLevelInfo? level = freshRepo.LoadLevel(e.Block.Number);
            newHeadDbObserved = level?.HasBlockOnMainChain == true;
        };
        blockTree.OnUpdateMainChain += (_, e) =>
        {
            ChainLevelInfoRepository freshRepo = new(_blocksInfosDb);
            ChainLevelInfo? level = freshRepo.LoadLevel(e.Headers[^1].Number);
            onUpdateDbObserved = level?.HasBlockOnMainChain == true;
        };

        blockTree.TryUpdateMainChain(block2.Header, wereProcessed: true, preloadedBlocks: new[] { block1, block2 });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockAddedDbObservations, Is.EqualTo(new[] { true, true }));
            Assert.That(newHeadDbObserved, Is.True);
            Assert.That(onUpdateDbObserved, Is.True);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_reorgs_to_header_loading_branch_blocks_from_store_without_preloading()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        AddToMain(blockTree, block0);

        // Branch A becomes canonical first.
        Block a1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block a2 = Build.A.Block.WithNumber(2).WithDifficulty(3).WithParent(a1).TestObject;
        foreach (Block block in new[] { a1, a2 })
        {
            blockTree.SuggestBlock(block);
            blockTree.TryUpdateMainChain(block.Header, wereProcessed: true, preloadedBlocks: new[] { block });
        }

        // Branch B is only suggested (present in the store, not on the main chain).
        Block b1 = Build.A.Block.WithNumber(1).WithDifficulty(3).WithParent(block0).TestObject;
        Block b2 = Build.A.Block.WithNumber(2).WithDifficulty(5).WithParent(b1).TestObject;
        Block b3 = Build.A.Block.WithNumber(3).WithDifficulty(7).WithParent(b2).TestObject;
        foreach (Block block in new[] { b1, b2, b3 }) blockTree.SuggestBlock(block);

        List<ulong> addedToMain = [];
        blockTree.BlockAddedToMain += (_, e) => addedToMain.Add(e.Block.Number);

        // Reorg to b3 by header only - no preloaded blocks. TryUpdateMainChain must walk the branch and
        // pull each full block from the store itself.
        bool updated = blockTree.TryUpdateMainChain(b3.Header, wereProcessed: true, forceUpdateHeadBlock: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated, Is.True);
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(b3.Hash));
            Assert.That(blockTree.IsMainChain(b1.Header) && blockTree.IsMainChain(b2.Header) && blockTree.IsMainChain(b3.Header), Is.True, "branch B canonical");
            Assert.That(blockTree.IsMainChain(a1.Header) || blockTree.IsMainChain(a2.Header), Is.False, "branch A no longer canonical");
            Assert.That(addedToMain, Is.EqualTo(new ulong[] { 1, 2, 3 }), "BlockAddedToMain fired for each reorged block in order");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_uses_preloaded_head_when_body_is_missing_from_store()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        AddToMain(blockTree, block0);

        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(blockTree.SuggestHeader(block1.Header), Is.EqualTo(AddBlockResult.Added));
#pragma warning restore NUnit2045
        Assert.That(blockTree.FindBlock(block1.Hash!, BlockTreeLookupOptions.None), Is.Null, "precondition: body is not in the store");
        Assert.That(blockTree.TryUpdateMainChain(block1.Header, wereProcessed: true), Is.False, "no body and no preloaded block - still rejected");

        bool updated = blockTree.TryUpdateMainChain(block1.Header, wereProcessed: true, preloadedBlocks: new[] { block1 });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated, Is.True);
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(block1.Hash));
            Assert.That(blockTree.IsMainChain(block1.Header), Is.True);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void BlockTreeOverlay_ResetMainChain_sets_overlay_head_without_mutating_base_head()
    {
        using TestMemDb baseBlocksDb = new();
        using TestMemDb overlayBlocksDb = new();
        using TestMemDb headersDb = new();
        using TestMemDb blocksInfosDb = new();

        BlockTree BuildTree(TestMemDb blocksDb) => Build.A.BlockTree()
            .WithBlocksDb(blocksDb)
            .WithHeadersDb(headersDb)
            .WithBlockInfoDb(blocksInfosDb)
            .WithoutSettingHead
            .TestObject;

        BlockTree baseTree = BuildTree(baseBlocksDb);
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        AddToMain(baseTree, block0);
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        AddToMain(baseTree, block1);

        GeneratedBlockAccessList generatedBlockAccessList = new();
        byte[] encodedBlockAccessList = [1];
        block1.GeneratedBlockAccessList = generatedBlockAccessList;
        block1.EncodedBlockAccessList = encodedBlockAccessList;

        BlockTree overlayTree = BuildTree(overlayBlocksDb);
        Assert.That(overlayTree.FindBlock(block1.Hash!, BlockTreeLookupOptions.None), Is.Null, "precondition: body is not in the overlay store");
        BlockTreeOverlay blockTreeOverlay = new(new ReadOnlyBlockTree(baseTree), overlayTree);

        blockTreeOverlay.ResetMainChain();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(overlayTree.Head!.Hash, Is.EqualTo(block1.Hash));
            Assert.That(block1.GeneratedBlockAccessList, Is.SameAs(generatedBlockAccessList));
            Assert.That(block1.EncodedBlockAccessList, Is.SameAs(encodedBlockAccessList));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void BlockTreeOverlay_ResetMainChain_far_below_best_known_rewrites_levels_above_head_only_when_clearing_stale_markers([Values] bool clearStaleMarkers)
    {
        const int levelsAboveHead = 1_024;
        using TestMemDb baseBlocksDb = new();
        using TestMemDb overlayBlocksDb = new();
        using TestMemDb headersDb = new();
        using TestMemDb blocksInfosDb = new();

        BlockTreeBuilder BuildTree(TestMemDb blocksDb) => Build.A.BlockTree()
            .WithBlocksDb(blocksDb)
            .WithHeadersDb(headersDb)
            .WithBlockInfoDb(blocksInfosDb)
            .WithoutSettingHead;

        BlockTree baseTree = BuildTree(baseBlocksDb).TestObject;
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        AddToMain(baseTree, block0);
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        AddToMain(baseTree, block1);

        // Contiguous canonical levels above the head, as beacon sync leaves them while the head is far behind.
        ChainLevelInfoRepository levels = new(blocksInfosDb);
        for (ulong number = block1.Number + 1; number <= block1.Number + levelsAboveHead; number++)
        {
            levels.PersistLevel(number, new ChainLevelInfo(true, new BlockInfo(TestItem.KeccakA, UInt256.One)));
        }

        BlockTreeBuilder overlayBuilder = BuildTree(overlayBlocksDb);
        BlockTree overlayTree = new(overlayBuilder.BlockStore, overlayBuilder.HeaderStore, blocksInfosDb, overlayBuilder.MetadataDb,
            overlayBuilder.BadBlockStore, overlayBuilder.BlockAccessListStore, overlayBuilder.ChainLevelInfoRepository, MainnetSpecProvider.Instance,
            overlayBuilder.SyncConfig, overlayBuilder.SyncPivotStore, overlayBuilder.StateBoundary, LimboLogs.Instance, new BlockTreeMutationLock())
        {
            ClearStaleMarkersOnForcedHeadUpdate = clearStaleMarkers
        };
        Assert.That(overlayTree.BestKnownNumber, Is.EqualTo(block1.Number + levelsAboveHead), "precondition: the head is far below best known");
        BlockTreeOverlay blockTreeOverlay = new(new ReadOnlyBlockTree(baseTree), overlayTree);

        long writesBefore = blocksInfosDb.WritesCount;
        blockTreeOverlay.ResetMainChain();
        long writes = blocksInfosDb.WritesCount - writesBefore;

        ChainLevelInfo? levelAboveHead = new ChainLevelInfoRepository(blocksInfosDb).LoadLevel(block1.Number + 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(overlayTree.Head!.Hash, Is.EqualTo(block1.Hash));
            if (clearStaleMarkers)
            {
                Assert.That(writes, Is.GreaterThanOrEqualTo(levelsAboveHead), "a regular tree clears every stale marker above the new head");
                Assert.That(levelAboveHead!.HasBlockOnMainChain, Is.False);
            }
            else
            {
                Assert.That(writes, Is.LessThan(8), "the overlay must not rewrite the levels above the base head");
                Assert.That(levelAboveHead!.HasBlockOnMainChain, Is.True);
            }
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_returns_false_without_mutating_when_a_predecessor_is_missing()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        AddToMain(blockTree, block0);
        Block head1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        blockTree.SuggestBlock(head1);
        blockTree.TryUpdateMainChain(head1.Header, wereProcessed: true, preloadedBlocks: new[] { head1 });

        // A head whose ancestry is not present in the tree cannot be reorged to: the walk back to the main
        // chain hits a missing predecessor and must bail out without mutating anything.
        Block ghostParent = Build.A.Block.WithNumber(1).WithDifficulty(3).WithParent(block0).TestObject; // never added
        Block newHead = Build.A.Block.WithNumber(2).WithDifficulty(5).WithParent(ghostParent).TestObject;

        bool updated = blockTree.TryUpdateMainChain(newHead.Header, wereProcessed: true, forceUpdateHeadBlock: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated, Is.False);
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(head1.Hash), "head unchanged after a failed reorg");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Shall_notify_on_new_suggested_block_after_genesis()
    {
        bool hasNotified = false;
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        blockTree.SuggestBlock(block0);
        blockTree.NewBestSuggestedBlock += (_, _) => { hasNotified = true; };

        bool hasNotifiedNewSuggested = false;
        blockTree.NewSuggestedBlock += (_, _) => { hasNotifiedNewSuggested = true; };

        AddBlockResult result = blockTree.SuggestBlock(block1);

        AssertSuggestNotifications(result, hasNotified, hasNotifiedNewSuggested);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void New_best_suggested_block_propagates_non_blocking_processing_option(bool nonBlockingProcessing)
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        blockTree.SuggestBlock(block0);

        BlockEventArgs? notification = null;
        blockTree.NewBestSuggestedBlock += (_, args) => notification = args;

        BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess;
        if (nonBlockingProcessing)
        {
            options |= BlockTreeSuggestOptions.NonBlockingProcessing;
        }

        AddBlockResult result = blockTree.SuggestBlock(block1, options);

        Assert.That(notification, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddBlockResult.Added));
            Assert.That(notification!.Block.Hash, Is.EqualTo(block1.Hash));
            Assert.That(notification.NonBlockingProcessing, Is.EqualTo(nonBlockingProcessing));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Shall_not_notify_but_add_on_lower_difficulty()
    {
        bool hasNotifiedBest = false;
        bool hasNotifiedHead = false;
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(3).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        blockTree.SuggestBlock(block0);
        blockTree.SuggestBlock(block1);
        blockTree.NewHeadBlock += (_, _) => { hasNotifiedHead = true; };
        blockTree.NewBestSuggestedBlock += (_, _) => { hasNotifiedBest = true; };

        bool hasNotifiedNewSuggested = false;
        blockTree.NewSuggestedBlock += (_, _) => { hasNotifiedNewSuggested = true; };

        AddBlockResult result = blockTree.SuggestBlock(block2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasNotifiedBest, Is.False, "notification best");
            Assert.That(hasNotifiedHead, Is.False, "notification head");
            Assert.That(result, Is.EqualTo(AddBlockResult.Added), "result");
            Assert.That(hasNotifiedNewSuggested, Is.True, "NewSuggestedBlock");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Shall_ignore_orphans()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithDifficulty(3).TestObject;
        blockTree.SuggestBlock(block0);
        AddBlockResult result = blockTree.SuggestBlock(block2);
        Assert.That(result, Is.EqualTo(AddBlockResult.UnknownParent));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Shall_ignore_known()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        blockTree.SuggestBlock(block0);
        blockTree.SuggestBlock(block1);
        AddBlockResult result = blockTree.SuggestBlock(block1);
        Assert.That(result, Is.EqualTo(AddBlockResult.AlreadyKnown));
    }

    [TestCase(false)]
    [TestCase(true)]
    [MaxTime(Timeout.MaxTestTime)]
    public void Suggesting_a_block_whose_header_is_already_known_stores_missing_payloads(bool bodyAlreadyStored)
    {
        BlockTreeBuilder builder = BuildBlockTreeBuilder();
        BlockTree blockTree = builder.TestObject;
        IBlockAccessListStore blockAccessListStore = builder.BlockAccessListStore;
        IBlockStore blockStore = builder.BlockStore;
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        blockTree.SuggestBlock(block0);

        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        byte[] encodedBal = Rlp.Encode(new ReadOnlyBlockAccessList());
        block1.EncodedBlockAccessList = encodedBal;
        block1.Header.BlockAccessListHash = new Hash256(ValueKeccak.Compute(encodedBal).Bytes);
        if (bodyAlreadyStored)
        {
            blockStore.Insert(block1);
        }

        blockTree.Insert(block1.Header); // fast sync inserts headers ahead of the bodies

        AddBlockResult result = blockTree.SuggestBlock(block1);

        using MemoryManager<byte>? persistedBal = blockAccessListStore.GetRlp(block1.Number, block1.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddBlockResult.AlreadyKnown));
            Assert.That(blockTree.FindBlock(block1.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded, blockNumber: block1.Number),
                Is.Not.Null, "a known header must not make the block's body be discarded");
            Assert.That(persistedBal?.Memory, Is.SequenceEqualTo(encodedBal));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Suggesting_a_block_whose_body_is_already_stored_still_stores_its_access_list()
    {
        BlockTreeBuilder builder = BuildBlockTreeBuilder();
        BlockTree blockTree = builder.TestObject;
        IBlockAccessListStore blockAccessListStore = builder.BlockAccessListStore;
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        blockTree.SuggestBlock(block0);

        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        byte[] encodedBal = Rlp.Encode(new ReadOnlyBlockAccessList());
        block1.Header.BlockAccessListHash = new Hash256(ValueKeccak.Compute(encodedBal).Bytes);
        blockTree.Insert(block1.Header);
        blockTree.SuggestBlock(block1); // the bodies feed lands first, carrying no access list

        // the access lists feed descends independently, so the same block can come back carrying only that
        block1.EncodedBlockAccessList = encodedBal;

        AddBlockResult result = blockTree.SuggestBlock(block1);

        using MemoryManager<byte>? persistedBal = blockAccessListStore.GetRlp(block1.Number, block1.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddBlockResult.AlreadyKnown));
            Assert.That(persistedBal?.Memory, Is.SequenceEqualTo(encodedBal),
                "a stored body must not make the block's access list be discarded");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Cleans_invalid_blocks_before_starting()
    {
        MemDb blockInfosDb = new();
        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithBlockInfoDb(blockInfosDb)
            .WithoutSettingHead;
        IBlockStore blockStore = builder.BlockStore;
        BlockTree tree = builder.TestObject;

        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithDifficulty(3).WithParent(block1).TestObject;
        Block block3 = Build.A.Block.WithNumber(3).WithDifficulty(4).WithParent(block2).TestObject;

        tree.SuggestBlock(block0);
        tree.ForceMainChainForTest([block0]);
        tree.SuggestBlock(block1);
        tree.SuggestBlock(block2);
        tree.SuggestBlock(block3);

        blockInfosDb.Set(BlockTree.DeletePointerAddressInDb, block1.Hash!.Bytes);
        BlockTree tree2 = Build.A.BlockTree()
            .WithoutSettingHead
            .WithDatabaseFrom(builder)
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree2.BestKnownNumber, Is.EqualTo(0L), "best known");
            Assert.That(tree2.Head?.Number, Is.EqualTo(0), "head");
            Assert.That(tree2.BestSuggestedHeader!.Number, Is.EqualTo(0L), "suggested");
            Assert.That(blockStore.Get(block1.Number, block1.Hash!), Is.Null, "block 1");
            Assert.That(blockStore.Get(block2.Number, block2.Hash!), Is.Null, "block 2");
            Assert.That(blockStore.Get(block3.Number, block3.Hash!), Is.Null, "block 3");
            Assert.That(blockInfosDb.Get(1), Is.Null, "level 1");
            Assert.That(blockInfosDb.Get(2), Is.Null, "level 2");
            Assert.That(blockInfosDb.Get(3), Is.Null, "level 3");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_cleaning_descendants_of_invalid_does_not_touch_other_branches()
    {
        MemDb blockInfosDb = new();
        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithBlockInfoDb(blockInfosDb)
            .WithoutSettingHead;
        IBlockStore blockStore = builder.BlockStore;
        BlockTree tree = builder.TestObject;

        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithDifficulty(3).WithParent(block1).TestObject;
        Block block3 = Build.A.Block.WithNumber(3).WithDifficulty(4).WithParent(block2).TestObject;

        Block block1B = Build.A.Block.WithNumber(1).WithDifficulty(1).WithParent(block0).TestObject;
        Block block2B = Build.A.Block.WithNumber(2).WithDifficulty(1).WithParent(block1B).TestObject;
        Block block3B = Build.A.Block.WithNumber(3).WithDifficulty(1).WithParent(block2B).TestObject;

        tree.SuggestBlock(block0);
        tree.ForceMainChainForTest([block0]);
        tree.SuggestBlock(block1);
        tree.SuggestBlock(block2);
        tree.SuggestBlock(block3);

        tree.SuggestBlock(block1B);
        tree.SuggestBlock(block2B);
        tree.SuggestBlock(block3B);

        blockInfosDb.Set(BlockTree.DeletePointerAddressInDb, block1.Hash!.Bytes);
        BlockTree tree2 = Build.A.BlockTree()
            .WithoutSettingHead
            .WithDatabaseFrom(builder)
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree2.BestKnownNumber, Is.EqualTo(3L), "best known");
            Assert.That(tree2.Head?.Number, Is.EqualTo(0), "head");
            Assert.That(tree2.BestSuggestedHeader!.Hash, Is.EqualTo(block3B.Hash), "suggested");

            Assert.That(blockStore.Get(block1.Number, block1.Hash!), Is.Null, "block 1");
            Assert.That(blockStore.Get(block2.Number, block2.Hash!), Is.Null, "block 2");
            Assert.That(blockStore.Get(block3.Number, block3.Hash!), Is.Null, "block 3");

            Assert.That(blockInfosDb.Get(1), Is.Not.Null, "level 1");
            Assert.That(blockInfosDb.Get(2), Is.Not.Null, "level 2");
            Assert.That(blockInfosDb.Get(3), Is.Not.Null, "level 3");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_load_best_known_up_to_256million()
    {
        _blocksDb = new TestMemDb();
        _headersDb = new TestMemDb();
        TestMemDb blocksInfosDb = new();

        byte[] chainLevel = Rlp.Encode(new ChainLevelInfo(true, new BlockInfo(TestItem.KeccakA, 1)));
        blocksInfosDb.ReadFunc = (key) =>
        {
            if (!Bytes.AreEqual(key, BlockTree.DeletePointerAddressInDb.Bytes))
            {
                return chainLevel;
            }

            return null!;
        };

        BlockTree blockTree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithBlocksDb(_blocksDb)
            .WithHeadersDb(_headersDb)
            .WithBlockInfoDb(blocksInfosDb)
            .TestObject;

        Assert.That(blockTree.BestKnownNumber, Is.EqualTo(256000000));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Add_and_find_branch()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block = Build.A.Block.TestObject;
        blockTree.SuggestBlock(block);
        Block? found = blockTree.FindBlock(block.Hash, BlockTreeLookupOptions.None);
        Assert.That(found?.Header.CalculateHash(), Is.EqualTo(block.Hash));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Add_on_branch_move_find()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block = Build.A.Block.TestObject;
        AddToMain(blockTree, block);
        Block? found = blockTree.FindBlock(block.Hash, BlockTreeLookupOptions.RequireCanonical);
        Assert.That(found?.Header.CalculateHash(), Is.EqualTo(block.Hash));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Add_on_branch_move_find_via_block_finder_interface()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block = Build.A.Block.TestObject;
        AddToMain(blockTree, block);
        Block? found = ((IBlockFinder)blockTree).FindBlock(new BlockParameter(block.Hash!, true));
        Assert.That(found?.Header.CalculateHash(), Is.EqualTo(block.Hash));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Add_on_branch_and_not_find_on_main()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block = Build.A.Block.TestObject;
        blockTree.SuggestBlock(block);
        Assert.That(blockTree.FindHeader(block.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
        Block? found = blockTree.FindBlock(block.Hash, BlockTreeLookupOptions.RequireCanonical);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.Null);
            Assert.That(blockTree.FindHeader(block.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Add_on_branch_and_not_find_on_main_via_block_finder_interface()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block = Build.A.Block.TestObject;
        blockTree.SuggestBlock(block);
        Block? found = ((IBlockFinder)blockTree).FindBlock(new BlockParameter(block.Hash!, true));
        Assert.That(found, Is.Null);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_header_with_require_canonical_returns_null_when_chain_level_is_missing()
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(1);
        BlockTree blockTree = builder.TestObject;

        BlockHeader headerWithoutLevel = Build.A.BlockHeader.WithNumber(2).TestObject;
        Assert.That(blockTree.Insert(headerWithoutLevel, 3_000_000, BlockTreeInsertHeaderOptions.BeaconHeaderMetadata), Is.EqualTo(AddBlockResult.Added));
        builder.ChainLevelInfoRepository.Delete(headerWithoutLevel.Number);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.BestKnownBeaconNumber, Is.GreaterThan(blockTree.BestKnownNumber),
                "test setup must take the path where the level-creation guard skips creating the missing level");
            Assert.That(blockTree.FindHeader(headerWithoutLevel.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_block_with_require_canonical_returns_null_when_chain_level_is_missing()
    {
        // Regression test for issue #8029: an unclean shutdown between the block write and the chain level
        // write leaves a block without a level. When the beacon search guard skips level creation,
        // FindBlock with RequireCanonical used to throw NullReferenceException on the missing level.
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(1);
        BlockTree blockTree = builder.TestObject;

        Block blockWithoutLevel = Build.A.Block.WithNumber(2).TestObject;
        Assert.That(blockTree.Insert(blockWithoutLevel, BlockTreeInsertBlockOptions.SaveHeader, BlockTreeInsertHeaderOptions.BeaconHeaderMetadata | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded), Is.EqualTo(AddBlockResult.Added));
        builder.ChainLevelInfoRepository.Delete(blockWithoutLevel.Number);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.BestKnownBeaconNumber, Is.GreaterThan(blockTree.BestKnownNumber),
                "test setup must take the path where the level-creation guard skips creating the missing level");
            Assert.That(blockTree.FindBlock(blockWithoutLevel.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void FindCanonicalHeaderIfBloomMatches_finds_what_find_header_finds([Values] bool bloomMatches)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(BlockStore.CacheSize + 8);
        BlockTree blockTree = builder.TestObject;
        Block branch = Build.A.Block.WithParent(blockTree.Head!).TestObject;
        blockTree.SuggestBlock(branch, BlockTreeSuggestOptions.None);

        for (ulong number = 0; number <= branch.Number + 1; number++)
        {
            BlockHeader? expected = blockTree.FindHeader(number, BlockTreeLookupOptions.RequireCanonical);
            BlockHeader? actual = blockTree.FindCanonicalHeaderIfBloomMatches(number, _ => bloomMatches, out bool found);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.EqualTo(expected is not null), $"found {number}");
                Assert.That(actual?.Hash, Is.EqualTo(bloomMatches ? expected?.Hash : null), $"hash {number}");
            }
        }
    }

    public enum CanonicalHeadersBatchMode
    {
        ConsecutiveRange,
        ConsecutiveBlockNumbers,
        SparseBlockNumbers,
        DefaultInterfaceConsecutiveRange,
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void FindCanonicalHeadersIfBloomMatches_finds_what_the_single_lookup_finds([Values] bool bloomMatches, [Values] CanonicalHeadersBatchMode mode)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(BlockStore.CacheSize + 8);
        BlockTree blockTree = builder.TestObject;
        Block branch = Build.A.Block.WithParent(blockTree.Head!).TestObject;
        blockTree.SuggestBlock(branch, BlockTreeSuggestOptions.None);
        builder.ChainLevelInfoRepository.PersistLevel(1, new ChainLevelInfo(true, new BlockInfo(Keccak.Zero, 1)));
        builder.HeaderStore.Delete(blockTree.FindHash(2)!);
        ((IClearableCache)builder.ChainLevelInfoRepository).ClearCache();
        ((IClearableCache)builder.HeaderStore).ClearCache();

        ulong[] blockNumbers = mode == CanonicalHeadersBatchMode.SparseBlockNumbers
            ? [0, 1, 2, 3, 5, (ulong)BlockStore.CacheSize, branch.Number - 1, branch.Number, branch.Number + 1]
            : Enumerable.Range(0, (int)branch.Number + 2).Select(static i => (ulong)i).ToArray();
        BlockHeader?[] headers = new BlockHeader?[blockNumbers.Length];
        bool[] found = new bool[blockNumbers.Length];
        switch (mode)
        {
            case CanonicalHeadersBatchMode.ConsecutiveRange:
                blockTree.FindCanonicalHeadersIfBloomMatches(0, _ => bloomMatches, headers, found);
                break;
            case CanonicalHeadersBatchMode.DefaultInterfaceConsecutiveRange:
                SparseOnlyBlockFinder finder = new(blockTree);
                ((IBlockFinder)finder).FindCanonicalHeadersIfBloomMatches(0, _ => bloomMatches, headers, found);
                Assert.That(finder.SparseBatchCalled, Is.True);
                break;
            default:
                blockTree.FindCanonicalHeadersIfBloomMatches(blockNumbers, _ => bloomMatches, headers, found);
                break;
        }

        for (int i = 0; i < blockNumbers.Length; i++)
        {
            ulong number = blockNumbers[i];
            BlockHeader? expected = blockTree.FindCanonicalHeaderIfBloomMatches(number, _ => bloomMatches, out bool expectedFound);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found[i], Is.EqualTo(expectedFound), $"found {number}");
                Assert.That(headers[i]?.Hash, Is.EqualTo(expected?.Hash), $"hash {number}");
            }
        }

        Assert.That(found[1..3], Is.All.False, "a zero-hash level and a missing header are not found");
    }

    private sealed class SparseOnlyBlockFinder(IBlockTree inner) : BlockTreeTestDouble(inner), IBlockFinder
    {
        public bool SparseBatchCalled { get; private set; }

        public void FindCanonicalHeadersIfBloomMatches(ReadOnlyMemory<ulong> blockNumbers, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found)
        {
            SparseBatchCalled = true;
            Inner!.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void FindCanonicalHeaderIfBloomMatches_does_not_cache_a_historical_level()
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(BlockStore.CacheSize + 8);
        BlockTree blockTree = builder.TestObject;
        ((IClearableCache)builder.ChainLevelInfoRepository).ClearCache();
        MemDb blockInfoDb = (MemDb)builder.BlockInfoDb;

        long readsBefore = blockInfoDb.ReadsCount;
        for (int i = 0; i < 2; i++)
        {
            Assert.That(blockTree.FindCanonicalHeaderIfBloomMatches(1, static _ => true, out _), Is.Not.Null);
        }

        Assert.That(blockInfoDb.ReadsCount - readsBefore, Is.EqualTo(2));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void FindCanonicalHeaderIfBloomMatches_rejects_a_historical_block_without_allocating()
    {
        BlockTreeBuilder builder = Build.A.BlockTree().WithHeaderStore(new HeaderStore(new MemDb(), new MemDb()));
        builder.BlockInfoDb = new MemDb();
        builder.OfChainLength(BlockStore.CacheSize + 8);
        BlockTree blockTree = builder.TestObject;
        ((IClearableCache)builder.ChainLevelInfoRepository).ClearCache();
        Func<ReadOnlySpan<byte>, bool> rejectBloom = static _ => false;
        blockTree.FindCanonicalHeaderIfBloomMatches(1, rejectBloom, out _);

        // A background GC that finishes marking inside the measured window counts the unused part of this thread's
        // allocation context as allocated (dotnet/runtime#134724, fixed for .NET 12 by dotnet/runtime#134855).
        // A blocking collection leaves the context empty, and it stays empty while nothing allocates.
        GC.Collect();
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        BlockHeader? header = blockTree.FindCanonicalHeaderIfBloomMatches(1, rejectBloom, out bool found);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(header, Is.Null);
            Assert.That(allocated, Is.Zero);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void FindCanonicalHeaderIfBloomMatches_skips_a_historical_level_with_a_zero_hash()
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(BlockStore.CacheSize + 8);
        BlockTree blockTree = builder.TestObject;
        builder.ChainLevelInfoRepository.PersistLevel(1, new ChainLevelInfo(true, new BlockInfo(Keccak.Zero, 1)));
        ((IClearableCache)builder.ChainLevelInfoRepository).ClearCache();

        BlockHeader? header = blockTree.FindCanonicalHeaderIfBloomMatches(1, static _ => true, out bool found);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.False);
            Assert.That(header, Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_by_number_basic()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        Block? found = blockTree.FindBlock(2, BlockTreeLookupOptions.None);
        Assert.That(found?.Header.CalculateHash(), Is.EqualTo(block2.Hash));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_by_number_beyond_what_is_known_returns_null()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        Block? found = blockTree.FindBlock(1920000, BlockTreeLookupOptions.None);
        Assert.That(found, Is.Null);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_by_number_returns_null_when_block_is_missing()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);

        Block? found = blockTree.FindBlock(5, BlockTreeLookupOptions.None);
        Assert.That(found, Is.Null);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_headers_basic()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders(block0.Hash, 2, 0, false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headers.Count, Is.EqualTo(2));
            Assert.That(headers[0].Hash, Is.EqualTo(block0.Hash));
            Assert.That(headers[1].Hash, Is.EqualTo(block1.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_headers_skip()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders(block0.Hash, 2, 1, false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headers.Count, Is.EqualTo(2));
            Assert.That(headers[0].Hash, Is.EqualTo(block0.Hash));
            Assert.That(headers[1].Hash, Is.EqualTo(block2.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_headers_forward_returns_only_descendants_of_origin([Values(0, 1)] int skip, [Values(2, 4)] int numberOfBlocks, [Values] bool sideChainOrigin)
    {
        BlockTree blockTree = BuildBlockTree();
        Block[] canonical = new Block[4];
        canonical[0] = Build.A.Block.WithNumber(0).TestObject;
        AddToMain(blockTree, canonical[0]);
        for (int i = 1; i < canonical.Length; i++)
        {
            canonical[i] = Build.A.Block.WithParent(canonical[i - 1]).TestObject;
            AddToMain(blockTree, canonical[i]);
        }

        Block block1b = Build.A.Block.WithParent(canonical[0]).WithExtraData([1]).TestObject;
        Block block2b = Build.A.Block.WithParent(block1b).WithExtraData([1]).TestObject;
        blockTree.SuggestBlock(block1b);
        blockTree.SuggestBlock(block2b);

        Hash256[] expected = sideChainOrigin
            ? [block1b.Hash!]
            : Enumerable.Range(0, numberOfBlocks)
                .Select(i => 1 + i * (skip + 1))
                .TakeWhile(number => number < canonical.Length)
                .Select(number => canonical[number].Hash!)
                .ToArray();

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders(sideChainOrigin ? block1b.Hash : canonical[1].Hash, numberOfBlocks, skip, false);
        Assert.That(headers.TakeWhile(static header => header is not null).Select(static header => header.Hash), Is.EqualTo(expected));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_headers_forward_stops_when_next_level_resolves_to_another_branch([Values(0, 1)] int skip)
    {
        // Head is 1, while levels 2 and 3 only hold a branch that forks below 1, as when a reorg lands between two level lookups
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithParent(block0).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);

        Block block1b = Build.A.Block.WithParent(block0).WithExtraData([1]).TestObject;
        Block block2b = Build.A.Block.WithParent(block1b).WithExtraData([1]).TestObject;
        Block block3b = Build.A.Block.WithParent(block2b).WithExtraData([1]).TestObject;
        blockTree.SuggestBlock(block1b);
        blockTree.SuggestBlock(block2b);
        blockTree.SuggestBlock(block3b);

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders(block1.Hash, 4, skip, false);
        Assert.That(headers.TakeWhile(static header => header is not null).Select(static header => header.Hash), Is.EqualTo(new[] { block1.Hash }));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_headers_forward_stops_at_branch_change_after_valid_steps([Values(0, 1)] int skip)
    {
        // Head is A4, while levels 5 and 6 only hold a suggested branch S1-S6 that forks at A0, so the walk from A1 has valid steps before the branch change
        BlockTree blockTree = BuildBlockTree();
        Block[] main = new Block[5];
        main[0] = Build.A.Block.WithNumber(0).TestObject;
        AddToMain(blockTree, main[0]);
        for (int i = 1; i < main.Length; i++)
        {
            main[i] = Build.A.Block.WithParent(main[i - 1]).TestObject;
            AddToMain(blockTree, main[i]);
        }

        Block parent = main[0];
        for (int i = 1; i <= 6; i++)
        {
            parent = Build.A.Block.WithParent(parent).WithExtraData([1]).TestObject;
            blockTree.SuggestBlock(parent);
        }

        Hash256[] expected = skip == 0
            ? [main[1].Hash!, main[2].Hash!, main[3].Hash!, main[4].Hash!]
            : [main[1].Hash!, main[3].Hash!];

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders(main[1].Hash, 5, skip, false);
        Assert.That(headers.TakeWhile(static header => header is not null).Select(static header => header.Hash), Is.EqualTo(expected));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_headers_reverse_returns_only_ancestors_of_origin([Values(0, 1, 2)] int skip, [Values] bool sideChainOrigin)
    {
        // Main chain 0-4 and a suggested branch 2b-4b that forks at 1
        BlockTree blockTree = BuildBlockTree();
        Block[] main = new Block[5];
        main[0] = Build.A.Block.WithNumber(0).TestObject;
        AddToMain(blockTree, main[0]);
        for (int i = 1; i < main.Length; i++)
        {
            main[i] = Build.A.Block.WithParent(main[i - 1]).TestObject;
            AddToMain(blockTree, main[i]);
        }

        Block[] branch = new Block[5];
        branch[1] = main[1];
        for (int i = 2; i < branch.Length; i++)
        {
            branch[i] = Build.A.Block.WithParent(branch[i - 1]).WithExtraData([1]).TestObject;
            blockTree.SuggestBlock(branch[i]);
        }

        // With a skip, a side origin cannot tell an ancestor from a block of another branch by number, so it finds only itself
        Block[] expected = (sideChainOrigin, skip) switch
        {
            (true, 0) => [branch[4], branch[3], branch[2]],
            (true, _) => [branch[4]],
            (false, 0) => [main[4], main[3], main[2]],
            (false, 1) => [main[4], main[2], main[0]],
            (false, _) => [main[4], main[1]],
        };

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders((sideChainOrigin ? branch[4] : main[4]).Hash, 3, skip, true);
        Assert.That(headers.TakeWhile(static header => header is not null).Select(static header => header.Hash), Is.EqualTo(expected.Select(static block => block.Hash)));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_headers_reverse()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        Block block3 = Build.A.Block.WithNumber(3).WithParent(block2).TestObject;
        Block block4 = Build.A.Block.WithNumber(4).WithParent(block3).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);
        AddToMain(blockTree, block3);
        AddToMain(blockTree, block4);

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders(block2.Hash, 2, 0, true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headers.Count, Is.EqualTo(2));
            Assert.That(headers[0].Hash, Is.EqualTo(block2.Hash));
            Assert.That(headers[1].Hash, Is.EqualTo(block1.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_headers_reverse_skip()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders(block2.Hash, 2, 1, true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headers.Count, Is.EqualTo(2));
            Assert.That(headers[0].Hash, Is.EqualTo(block2.Hash));
            Assert.That(headers[1].Hash, Is.EqualTo(block0.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_headers_reverse_below_zero()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders(block0.Hash, 2, 1, true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headers.Count, Is.EqualTo(2));
            Assert.That(headers[0].Hash, Is.EqualTo(block0.Hash));
            Assert.That(headers[1], Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_finding_headers_does_not_find_a_header_it_breaks_the_loop()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders(block0.Hash, 100, 0, false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headers.Count, Is.EqualTo(100));
            Assert.That(headers[0].Hash, Is.EqualTo(block0.Hash));
            Assert.That(headers[3], Is.Null);

            Assert.That(_headersDb.ReadsCount, Is.EqualTo(0));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_finding_blocks_does_not_find_a_block_it_breaks_the_loop()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders(block0.Hash, 100, 0, false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headers.Count, Is.EqualTo(100));
            Assert.That(headers[0].Hash, Is.EqualTo(block0.Hash));
            Assert.That(headers[3], Is.Null);

            Assert.That(_headersDb.ReadsCount, Is.EqualTo(0));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_sequence_basic_longer()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        int length = 256;
        using IOwnedReadOnlyList<BlockHeader> blocks = blockTree.FindHeaders(block0.Hash, length, 0, false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks.Count, Is.EqualTo(length));
            Assert.That(blocks[0].CalculateHash(), Is.EqualTo(block0.Hash));
            Assert.That(blocks[1].CalculateHash(), Is.EqualTo(block1.Hash));
            Assert.That(blocks[2].CalculateHash(), Is.EqualTo(block2.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_sequence_basic_shorter()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        int length = 2;
        using IOwnedReadOnlyList<BlockHeader> blocks = blockTree.FindHeaders(block1.Hash, length, 0, false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks.Count, Is.EqualTo(length));
            Assert.That(blocks[0].CalculateHash(), Is.EqualTo(block1.Hash));
            Assert.That(blocks[1].CalculateHash(), Is.EqualTo(block2.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_sequence_basic()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        int length = 3;
        using IOwnedReadOnlyList<BlockHeader> blocks = blockTree.FindHeaders(block0.Hash, length, 0, false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks.Count, Is.EqualTo(length));
            Assert.That(blocks[0].CalculateHash(), Is.EqualTo(block0.Hash));
            Assert.That(blocks[1].CalculateHash(), Is.EqualTo(block1.Hash));
            Assert.That(blocks[2].CalculateHash(), Is.EqualTo(block2.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_sequence_reverse()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        using IOwnedReadOnlyList<BlockHeader> blocks = blockTree.FindHeaders(block2.Hash, 3, 0, true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks.Count, Is.EqualTo(3));

            Assert.That(blocks[0].CalculateHash(), Is.EqualTo(block2.Hash));
            Assert.That(blocks[2].CalculateHash(), Is.EqualTo(block0.Hash));
        }
    }


    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_sequence_zero_blocks()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        using IOwnedReadOnlyList<BlockHeader> blocks = blockTree.FindHeaders(block0.Hash, 0, 0, false);
        Assert.That(blocks.Count, Is.EqualTo(0));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_sequence_one_block()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        using IOwnedReadOnlyList<BlockHeader> blocks = blockTree.FindHeaders(block2.Hash, 1, 0, false);
        Assert.That(blocks.Count, Is.EqualTo(1));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_sequence_basic_skip()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        using IOwnedReadOnlyList<BlockHeader> blocks = blockTree.FindHeaders(block0.Hash, 2, 1, false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks.Count, Is.EqualTo(2), "length");
            Assert.That(blocks[0].CalculateHash(), Is.EqualTo(block0.Hash));
            Assert.That(blocks[1].CalculateHash(), Is.EqualTo(block2.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Find_sequence_some_empty()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithParent(block1).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        AddToMain(blockTree, block2);

        using IOwnedReadOnlyList<BlockHeader> blocks = blockTree.FindHeaders(block0.Hash, 4, 0, false);
        Assert.That(blocks.Count, Is.EqualTo(4));
        Assert.That(blocks[3], Is.Null);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Total_difficulty_is_calculated_when_exists_parent_with_total_difficulty()
    {
        BlockTree blockTree = BuildBlockTree();

        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        blockTree.SuggestBlock(block0);
        Block block1 = Build.A.Block.WithNumber(1).WithParentHash(block0.Hash!).WithDifficulty(2).TestObject;
        blockTree.SuggestBlock(block1);
        Assert.That(blockTree.GetTotalDifficulty(block1.Header), Is.EqualTo((UInt256?)3));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Repairing_an_ancestor_total_difficulty_keeps_it_processed()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(1).TestObject;
        Block genesis = blockTree.Head!;
        Block block1 = Build.A.Block.WithParent(genesis).WithDifficulty(2).TestObject;
        blockTree.Insert(block1.Header, UInt256.Zero, BlockTreeInsertHeaderOptions.None);
        blockTree.Insert(block1);
        blockTree.MarkChainAsProcessed([block1]);
        BlockHeader header2 = Build.A.BlockHeader.WithParent(block1.Header).WithDifficulty(3).TestObject;

        blockTree.Insert(header2, null, BlockTreeInsertHeaderOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.GetTotalDifficulty(header2), Is.EqualTo((UInt256?)(genesis.Difficulty + 5)));
            Assert.That(blockTree.GetInfo(block1.Number, block1.Hash!).Info!.TotalDifficulty, Is.EqualTo(genesis.Difficulty + 2));
            Assert.That(blockTree.WasProcessed(block1.Number, block1.Hash!), Is.True);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Total_difficulty_is_null_when_no_parent()
    {
        BlockTree blockTree = BuildBlockTree();

        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        blockTree.SuggestBlock(block0);

        Block block2 = Build.A.Block.WithNumber(1).WithDifficulty(3).WithParentHash(Keccak.Zero).TestObject;
        blockTree.SuggestBlock(block2);
        Assert.That(blockTree.GetTotalDifficulty(block2.Header), Is.Null);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Inserted_header_total_difficulty_is_stored_and_derived_for_child_without_one([Values(7ul, 123_456_789ul)] ulong parentTotalDifficulty)
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(1).TestObject;
        BlockHeader parent = Build.A.BlockHeader.WithParent(blockTree.Head!.Header).WithDifficulty(2).TestObject;
        BlockHeader child = Build.A.BlockHeader.WithParent(parent).WithDifficulty(3).TestObject;

        blockTree.Insert(parent, parentTotalDifficulty, BlockTreeInsertHeaderOptions.None);
        blockTree.Insert(child, UInt256.Zero, BlockTreeInsertHeaderOptions.None);
        // Without a total difficulty, a re-insert keeps the stored one rather than calculating it from the ancestors.
        blockTree.Insert(parent, null, BlockTreeInsertHeaderOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.GetInfo(parent.Number, parent.Hash!).Info!.TotalDifficulty, Is.EqualTo((UInt256)parentTotalDifficulty));
            Assert.That(blockTree.GetInfo(child.Number, child.Hash!).Info!.TotalDifficulty, Is.EqualTo(UInt256.Zero));
            Assert.That(blockTree.GetTotalDifficulty(child), Is.EqualTo((UInt256?)(parentTotalDifficulty + 3)));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Zero_total_difficulty_is_known_at_a_zero_difficulty_genesis_and_on_chains_where_it_is_always_zero([Values] bool alwaysZero)
    {
        CustomSpecProvider specProvider = new(((ForkActivation)0, London.Instance))
        {
            TerminalTotalDifficulty = alwaysZero ? UInt256.Zero : null
        };
        BlockTree blockTree = Build.A.BlockTree(specProvider).WithoutSettingHead.TestObject;
        Block genesis = Build.A.Block.WithNumber(0).WithDifficulty(0).TestObject;
        blockTree.SuggestBlock(genesis);
        blockTree.TryUpdateMainChain(genesis.Header, true, preloadedBlocks: [genesis]);
        BlockHeader child = Build.A.BlockHeader.WithParent(genesis.Header).WithDifficulty(5).TestObject;
        BlockHeader grandchild = Build.A.BlockHeader.WithParent(child).WithDifficulty(7).TestObject;

        UInt256? notInsertedChildTotalDifficulty = blockTree.GetTotalDifficulty(child);
        blockTree.Insert(child, UInt256.Zero, BlockTreeInsertHeaderOptions.None);
        blockTree.Insert(grandchild, UInt256.Zero, BlockTreeInsertHeaderOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(notInsertedChildTotalDifficulty, Is.EqualTo((UInt256?)(alwaysZero ? 0 : 5)));
            Assert.That(blockTree.GetTotalDifficulty(child), Is.EqualTo((UInt256?)(alwaysZero ? 0 : 5)));
            Assert.That(blockTree.GetTotalDifficulty(grandchild), alwaysZero ? Is.EqualTo((UInt256?)UInt256.Zero) : Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Lookups_of_blocks_without_a_level_read_it_at_most_once_and_do_not_create_it()
    {
        TestMemDb blockInfosDb = new();
        BlockTreeBuilder builder = Build.A.BlockTree().WithBlockInfoDb(blockInfosDb).OfChainLength(3);
        BlockTree blockTree = builder.TestObject;
        BlockHeader head = blockTree.Head!.Header;
        BlockHeader newHeader = Build.A.BlockHeader.WithParent(head).WithDifficulty(5).TestObject;
        BlockHeader cachedHeader = Build.A.BlockHeader.WithParent(head).WithDifficulty(7).TestObject;
        Block cachedBlock = Build.A.Block.WithParent(head).WithDifficulty(9).TestObject;
        builder.HeaderStore.Cache(cachedHeader);
        builder.BlockStore.Cache(cachedBlock);
        byte[] newLevelKey = (head.Number + 1).ToBigEndianSpanWithoutLeadingZeros(out _).ToArray();

        UInt256? newHeaderTotalDifficulty = blockTree.GetTotalDifficulty(newHeader);
        UInt256? newHeaderTotalDifficultyAgain = blockTree.GetTotalDifficulty(newHeader);
        BlockHeader? foundHeader = blockTree.FindHeader(cachedHeader.Hash, BlockTreeLookupOptions.None);
        Block? foundBlock = blockTree.FindBlock(cachedBlock.Hash, BlockTreeLookupOptions.None, cachedBlock.Number);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(newHeaderTotalDifficulty, Is.EqualTo(blockTree.GetTotalDifficulty(head) + (UInt256)5));
            Assert.That(newHeaderTotalDifficultyAgain, Is.EqualTo(newHeaderTotalDifficulty));
            Assert.That(foundHeader, Is.SameAs(cachedHeader));
            Assert.That(foundBlock?.Hash, Is.EqualTo(cachedBlock.Hash));
            blockInfosDb.KeyWasRead(newLevelKey, 1);
            blockInfosDb.KeyWasWritten(newLevelKey, 0);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Visitor_calculating_missing_total_difficulty_stores_it_before_visiting_each_block([Values] bool alwaysZero, [Values(0ul, 2ul)] ulong startLevel)
    {
        CustomSpecProvider specProvider = new(((ForkActivation)0, London.Instance))
        {
            TerminalTotalDifficulty = alwaysZero ? UInt256.Zero : null
        };
        TestMemDb blockInfoDb = new();
        BlockTree blockTree = Build.A.BlockTree(specProvider).WithBlockInfoDb(blockInfoDb).WithoutSettingHead.TestObject;
        Block genesis = Build.A.Block.WithNumber(0).WithDifficulty(alwaysZero ? 0UL : 1UL).TestObject;
        blockTree.SuggestBlock(genesis);
        blockTree.TryUpdateMainChain(genesis.Header, true, preloadedBlocks: [genesis]);
        Block block1 = Build.A.Block.WithParent(genesis).WithDifficulty(alwaysZero ? 0UL : 2UL).TestObject;
        Block block2 = Build.A.Block.WithParent(block1).WithDifficulty(alwaysZero ? 0UL : 3UL).TestObject;
        foreach (Block block in (Block[])[block1, block2])
        {
            blockTree.Insert(block.Header, UInt256.Zero, BlockTreeInsertHeaderOptions.None);
            blockTree.Insert(block);
        }
        blockTree.MarkChainAsProcessed([block1]);

        IBlockTreeVisitor visitor = Substitute.For<IBlockTreeVisitor>();
        visitor.CalculateTotalDifficultyIfMissing.Returns(true);
        visitor.StartLevelInclusive.Returns(startLevel);
        visitor.EndLevelExclusive.Returns(3ul);
        List<UInt256> totalDifficultiesWhenVisited = [];
        visitor.VisitBlock(Arg.Any<Block>(), Arg.Any<CancellationToken>()).Returns(callInfo =>
        {
            Block block = callInfo.Arg<Block>();
            totalDifficultiesWhenVisited.Add(blockTree.GetInfo(block.Number, block.Hash!).Info!.TotalDifficulty);
            return Task.FromResult(BlockVisitOutcome.None);
        });
        int writesDuringVisit = 0;
        blockInfoDb.WriteFunc = (_, _) =>
        {
            writesDuringVisit++;
            return true;
        };

        await blockTree.Accept(visitor, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            UInt256[] expectedTotalDifficulties = alwaysZero ? [0, 0, 0] : [1, 3, 6];
            Assert.That(totalDifficultiesWhenVisited, Is.EqualTo(expectedTotalDifficulties[(int)startLevel..]));
            Assert.That(blockTree.WasProcessed(block1.Number, block1.Hash!), Is.True);
            Assert.That(writesDuringVisit, Is.EqualTo(alwaysZero ? 0 : 2));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Head_block_gets_updated()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);

        Assert.That(blockTree.Head!.CalculateHash(), Is.EqualTo(block1.Hash));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Best_suggested_block_gets_updated()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        AddToMain(blockTree, block0);
        blockTree.SuggestBlock(block1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.Head!.CalculateHash(), Is.EqualTo(block0.Hash), "head block");
            Assert.That(blockTree.BestSuggestedHeader!.CalculateHash(), Is.EqualTo(block1.Hash), "best suggested");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Sets_genesis_block()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        AddToMain(blockTree, block0);

        Assert.That(blockTree.Genesis!.CalculateHash(), Is.EqualTo(block0.Hash));
    }

    // safeBlockHash is null in the AuRa-finalization-post-snap case (#11775): SafeHash has not been
    // set yet, so ForkChoiceUpdated must tolerate a null safe (and finalized) hash without NRE'ing in
    // HeaderStore.GetBlockNumber. The subscriber forces evaluation of the OnForkChoiceUpdated args
    // (the GetBlockNumber lookups), which is skipped when the event has no subscribers.
    [TestCase(true, TestName = "ForkChoiceUpdated_update_hashes")]
    [TestCase(false, TestName = "ForkChoiceUpdated_tolerates_null_safe_hash")]
    public void ForkChoiceUpdated_update_hashes(bool withSafeHash)
    {
        BlockTree blockTree = BuildBlockTree();
        blockTree.OnForkChoiceUpdated += (_, _) => { };

        Hash256 finalizedBlockHash = TestItem.KeccakB;
        Hash256? safeBlockHash = withSafeHash ? TestItem.KeccakC : null;
        blockTree.ForkChoiceUpdated(finalizedBlockHash, safeBlockHash);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FinalizedHash, Is.EqualTo(finalizedBlockHash));
            Assert.That(blockTree.SafeHash, Is.EqualTo(safeBlockHash));
        }
    }

    [Test]
    public void ForkChoiceUpdated_keeps_known_hash_when_given_zero([Values] bool zeroFinalized, [Values] bool zeroSafe)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(1);
        BlockTree blockTree = builder.TestObject;
        blockTree.ForkChoiceUpdated(TestItem.KeccakA, TestItem.KeccakB);

        blockTree.ForkChoiceUpdated(zeroFinalized ? Keccak.Zero : TestItem.KeccakC, zeroSafe ? Keccak.Zero : TestItem.KeccakD);

        Hash256 expectedFinalized = zeroFinalized ? TestItem.KeccakA : TestItem.KeccakC;
        Hash256 expectedSafe = zeroSafe ? TestItem.KeccakB : TestItem.KeccakD;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FinalizedHash, Is.EqualTo(expectedFinalized));
            Assert.That(blockTree.SafeHash, Is.EqualTo(expectedSafe));
        }

        AssertPersistedForkChoice(builder, expectedFinalized, expectedSafe);
    }

    [TestCase(2UL, 3UL, 3UL, TestName = "ForkChoiceUpdated_raises_a_kept_safe_hash_below_the_new_finalized_one")]
    [TestCase(4UL, 3UL, 4UL, TestName = "ForkChoiceUpdated_keeps_a_kept_safe_hash_above_the_new_finalized_one")]
    public void ForkChoiceUpdated_keeps_the_safe_hash_at_or_above_the_finalized_one(ulong safe, ulong newFinalized, ulong expectedSafe)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(5);
        BlockTree blockTree = builder.TestObject;
        Hash256 HashOf(ulong number) => blockTree.FindHeader(number, BlockTreeLookupOptions.None)!.Hash!;
        blockTree.ForkChoiceUpdated(HashOf(1), HashOf(safe));

        blockTree.ForkChoiceUpdated(HashOf(newFinalized), Keccak.Zero);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FinalizedHash, Is.EqualTo(HashOf(newFinalized)));
            Assert.That(blockTree.SafeHash, Is.EqualTo(HashOf(expectedSafe)));
        }

        AssertPersistedForkChoice(builder, HashOf(newFinalized), HashOf(expectedSafe));
    }

    private static IEnumerable<TestCaseData> ForkChoicePairs()
    {
        yield return new TestCaseData(TestItem.KeccakA, TestItem.KeccakB).SetArgDisplayNames("finalized", "safe");
        yield return new TestCaseData(null, null).SetArgDisplayNames("null", "null");
        yield return new TestCaseData(Keccak.Zero, Keccak.Zero).SetArgDisplayNames("zero", "zero");
        yield return new TestCaseData(null, TestItem.KeccakB).SetArgDisplayNames("null", "safe");
        yield return new TestCaseData(TestItem.KeccakA, null).SetArgDisplayNames("finalized", "null");
    }

    [TestCaseSource(nameof(ForkChoicePairs))]
    public void ForkChoiceUpdated_persists_pair_once_and_notifies_on_every_call(Hash256? finalizedHash, Hash256? safeHash)
    {
        (BlockTreeBuilder builder, ForkChoiceMetadataSpyDb metadataDb) = BuildWithForkChoiceSpy();
        BlockTree blockTree = builder.TestObject;
        int notifications = 0;
        blockTree.OnForkChoiceUpdated += (_, _) => notifications++;

        for (int call = 1; call <= 2; call++)
        {
            blockTree.ForkChoiceUpdated(finalizedHash, safeHash);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(metadataDb.DirectForkChoiceWrites, Is.Zero);
                Assert.That(metadataDb.ForkChoiceCommits, Is.EqualTo(new[] { ForkChoiceMetadataSpyDb.BothKeys }));
                Assert.That(notifications, Is.EqualTo(call));
                AssertPersistedForkChoice(builder, finalizedHash, safeHash);
            }
        }
    }

    // Subscribers may read the metadata db, so the pair must be committed before either event fires.
    [Test]
    public void ForkChoiceUpdated_commits_before_notifying([Values] bool observeInBlocksFinalized)
    {
        (BlockTreeBuilder builder, ForkChoiceMetadataSpyDb metadataDb) = BuildWithForkChoiceSpy(chainLength: 3);
        BlockTree blockTree = builder.TestObject;
        Hash256 finalizedHash = blockTree.FindHeader(1, BlockTreeLookupOptions.None)!.Hash!;

        int? commitsSeen = null;
        if (observeInBlocksFinalized)
            blockTree.BlocksFinalized += (_, _) => commitsSeen = metadataDb.ForkChoiceCommits.Count;
        else
            blockTree.OnForkChoiceUpdated += (_, _) => commitsSeen = metadataDb.ForkChoiceCommits.Count;

        blockTree.ForkChoiceUpdated(finalizedHash, finalizedHash);

        Assert.That(commitsSeen, Is.EqualTo(1));
    }

    [Test]
    public void ForkChoiceUpdated_propagates_commit_failure(
        [Values(ForkChoiceCommitFault.ThrowBeforeApply, ForkChoiceCommitFault.ThrowAfterApply)] ForkChoiceCommitFault fault)
    {
        (BlockTreeBuilder builder, ForkChoiceMetadataSpyDb metadataDb) = BuildWithForkChoiceSpy(chainLength: 3);
        BlockTree blockTree = builder.TestObject;
        Hash256 finalizedHash = blockTree.FindHeader(1, BlockTreeLookupOptions.None)!.Hash!;
        int finalizedEvents = 0;
        int forkChoiceEvents = 0;
        blockTree.BlocksFinalized += (_, _) => finalizedEvents++;
        blockTree.OnForkChoiceUpdated += (_, _) => forkChoiceEvents++;

        metadataDb.NextCommitFault = fault;
        Assert.That(() => blockTree.ForkChoiceUpdated(finalizedHash, finalizedHash), Throws.TypeOf<System.IO.IOException>());
        int commitsAfterFailure = metadataDb.ForkChoiceCommits.Count;
        (int Finalized, int ForkChoice) eventsAfterFailure = (finalizedEvents, forkChoiceEvents);
        Hash256? publishedAfterFailure = blockTree.FinalizedHash;

        blockTree.ForkChoiceUpdated(finalizedHash, finalizedHash);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(eventsAfterFailure, Is.EqualTo((0, 0)));
            Assert.That(publishedAfterFailure, Is.Not.EqualTo(finalizedHash));
            Assert.That(metadataDb.ForkChoiceCommits.Count, Is.EqualTo(commitsAfterFailure + 1));
            Assert.That(finalizedEvents, Is.EqualTo(1), "the retry must still report the newly finalized block");
            Assert.That(blockTree.FinalizedHash, Is.EqualTo(finalizedHash));
        }
    }

    // A failed commit may or may not have reached disk, so the next call must write whichever pair it gets.
    [Test]
    public void ForkChoiceUpdated_rewrites_after_failed_commit(
        [Values(ForkChoiceCommitFault.ThrowBeforeApply, ForkChoiceCommitFault.ThrowAfterApply)] ForkChoiceCommitFault fault,
        [Values] bool retryFailedPair)
    {
        (BlockTreeBuilder builder, ForkChoiceMetadataSpyDb metadataDb) = BuildWithForkChoiceSpy();
        BlockTree blockTree = builder.TestObject;
        Hash256 retried = retryFailedPair ? TestItem.KeccakB : TestItem.KeccakA;

        blockTree.ForkChoiceUpdated(TestItem.KeccakA, TestItem.KeccakA);
        metadataDb.NextCommitFault = fault;
        Assert.That(() => blockTree.ForkChoiceUpdated(TestItem.KeccakB, TestItem.KeccakB), Throws.TypeOf<System.IO.IOException>());
        int commitsBeforeRetry = metadataDb.ForkChoiceCommits.Count;

        blockTree.ForkChoiceUpdated(retried, retried);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadataDb.ForkChoiceCommits, Has.Count.EqualTo(commitsBeforeRetry + 1));
            AssertPersistedForkChoice(builder, retried, retried);
        }
    }

    [Test]
    public void ForkChoiceUpdated_keeps_pair_when_subscriber_throws()
    {
        (BlockTreeBuilder builder, ForkChoiceMetadataSpyDb metadataDb) = BuildWithForkChoiceSpy();
        BlockTree blockTree = builder.TestObject;
        bool throwFromSubscriber = true;
        blockTree.OnForkChoiceUpdated += (_, _) =>
        {
            if (throwFromSubscriber) throw new InvalidOperationException("subscriber failure");
        };

        Assert.That(() => blockTree.ForkChoiceUpdated(TestItem.KeccakA, TestItem.KeccakB), Throws.InvalidOperationException);
        throwFromSubscriber = false;
        blockTree.ForkChoiceUpdated(TestItem.KeccakA, TestItem.KeccakB);

        Assert.That(metadataDb.ForkChoiceCommits, Has.Count.EqualTo(1));
    }

    // Persisted state can advance while the forkchoice pair stays the same; the pivot must still follow it.
    [Test]
    public void ForkChoiceUpdated_advances_pivot_for_repeated_pair()
    {
        (BlockTreeBuilder builder, ForkChoiceMetadataSpyDb metadataDb) = BuildWithForkChoiceSpy(chainLength: 10);
        BlockTree blockTree = builder.TestObject;
        Hash256 finalizedHash = blockTree.FindHeader(8, BlockTreeLookupOptions.None)!.Hash!;

        builder.StateBoundary.BestPersistedState = 5ul;
        blockTree.ForkChoiceUpdated(finalizedHash, finalizedHash);
        ulong pivotBefore = blockTree.SyncPivot.BlockNumber;

        builder.StateBoundary.BestPersistedState = 7ul;
        blockTree.ForkChoiceUpdated(finalizedHash, finalizedHash);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pivotBefore, Is.EqualTo(5ul));
            Assert.That(blockTree.SyncPivot.BlockNumber, Is.EqualTo(7ul));
            Assert.That(metadataDb.ForkChoiceCommits, Has.Count.EqualTo(1));
        }
    }

    // Callers on different threads (AuRa finalization, era import, XDC) must not interleave compare and commit.
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ForkChoiceUpdated_serializes_pair_persistence()
    {
        (BlockTreeBuilder builder, ForkChoiceMetadataSpyDb metadataDb) = BuildWithForkChoiceSpy();
        BlockTree blockTree = builder.TestObject;
        bool secondFinishedWhileFirstHeld = true;
        WithBlockedForkChoiceCommit(blockTree, metadataDb, TestItem.KeccakA, TestItem.KeccakA, updates =>
        {
            Task second = StartForkChoiceUpdate(blockTree, TestItem.KeccakB, TestItem.KeccakB);
            updates.Add(second);
            secondFinishedWhileFirstHeld = second.Wait(TimeSpan.FromMilliseconds(300));
        });
        blockTree.ForkChoiceUpdated(TestItem.KeccakB, TestItem.KeccakB);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondFinishedWhileFirstHeld, Is.False);
            Assert.That(metadataDb.OverlappingCommits, Is.Zero);
            Assert.That(metadataDb.ForkChoiceCommits, Has.Count.EqualTo(2));
            AssertPersistedForkChoice(builder, TestItem.KeccakB, TestItem.KeccakB);
        }
    }

    // Readers must never see a pair that is not yet on disk, nor one that a concurrent call has not decided on.
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ForkChoiceUpdated_publishes_hashes_only_after_commit()
    {
        (BlockTreeBuilder builder, ForkChoiceMetadataSpyDb metadataDb) = BuildWithForkChoiceSpy();
        BlockTree blockTree = builder.TestObject;
        Hash256? initialFinalized = blockTree.FinalizedHash;
        Hash256? finalizedDuringCommit = null;
        Hash256? safeDuringCommit = null;
        WithBlockedForkChoiceCommit(blockTree, metadataDb, TestItem.KeccakA, TestItem.KeccakB, _ =>
        {
            finalizedDuringCommit = blockTree.FinalizedHash;
            safeDuringCommit = blockTree.SafeHash;
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(finalizedDuringCommit, Is.EqualTo(initialFinalized));
            Assert.That(safeDuringCommit, Is.Not.EqualTo(TestItem.KeccakB));
            Assert.That(blockTree.FinalizedHash, Is.EqualTo(TestItem.KeccakA));
            Assert.That(blockTree.SafeHash, Is.EqualTo(TestItem.KeccakB));
        }
    }

    // A later call can publish before an earlier call raises its events; each event must still describe its own call.
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ForkChoiceUpdated_event_reports_its_own_finalized_block()
    {
        (BlockTreeBuilder builder, _) = BuildWithForkChoiceSpy(chainLength: 3);
        BlockTree blockTree = builder.TestObject;
        Hash256 first = blockTree.FindHeader(1, BlockTreeLookupOptions.None)!.Hash!;
        Hash256 second = blockTree.FindHeader(2, BlockTreeLookupOptions.None)!.Hash!;

        int finalizedEvents = 0;
        blockTree.BlocksFinalized += (_, _) =>
        {
            // Runs on the first call's thread after it released the lock: let the second call finish meanwhile.
            if (Interlocked.Increment(ref finalizedEvents) == 1)
            {
                Task secondCall = StartForkChoiceUpdate(blockTree, second, second);
                Assert.That(secondCall.Wait(TimeSpan.FromSeconds(10)), Is.True, "second update did not finish");
            }
        };
        List<ulong> reportedFinalized = [];
        blockTree.OnForkChoiceUpdated += (_, args) =>
        {
            lock (reportedFinalized) reportedFinalized.Add(args.Finalized);
        };

        blockTree.ForkChoiceUpdated(first, first);

        Assert.That(reportedFinalized, Is.EqualTo(new ulong[] { 2, 1 }));
    }

    private static void AssertPersistedForkChoice(BlockTreeBuilder builder, Hash256? finalizedHash, Hash256? safeHash)
    {
        BlockTree reloaded = Build.A.BlockTree().WithDatabaseFrom(builder).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.FinalizedHash, Is.EqualTo(finalizedHash));
            Assert.That(reloaded.SafeHash, Is.EqualTo(safeHash));
        }
    }

    private static Task StartForkChoiceUpdate(BlockTree blockTree, Hash256 finalizedHash, Hash256 safeHash) =>
        Task.Factory.StartNew(() => blockTree.ForkChoiceUpdated(finalizedHash, safeHash), TaskCreationOptions.LongRunning);

    private static void WithBlockedForkChoiceCommit(BlockTree blockTree, ForkChoiceMetadataSpyDb metadataDb,
        Hash256 finalizedHash, Hash256 safeHash, Action<List<Task>> whileBlocked)
    {
        using ManualResetEventSlim release = new(false);
        using ManualResetEventSlim entered = new(false);
        metadataDb.BeforeNextCommit = () =>
        {
            entered.Set();
            Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True, "commit was not released");
        };
        List<Task> updates = [StartForkChoiceUpdate(blockTree, finalizedHash, safeHash)];
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(10)), Is.True, "commit did not start");
            whileBlocked(updates);
        }
        finally
        {
            release.Set();
            Assert.That(Task.WaitAll(updates.ToArray(), TimeSpan.FromSeconds(10)), Is.True, "updates did not finish");
        }
    }

    public enum ForkChoiceCommitFault { None, ThrowBeforeApply, ThrowAfterApply }

    private static (BlockTreeBuilder Builder, ForkChoiceMetadataSpyDb MetadataDb) BuildWithForkChoiceSpy(int chainLength = 1)
    {
        ForkChoiceMetadataSpyDb metadataDb = new();
        BlockTreeBuilder builder = Build.A.BlockTree().WithMetadataDb(metadataDb).OfChainLength(chainLength);
        _ = builder.TestObject;
        metadataDb.ResetCommits();
        return (builder, metadataDb);
    }

    /// <summary>
    /// Metadata db that tells direct writes of the finalized/safe keys apart from batched ones, which
    /// <see cref="TestMemDb"/> cannot, and can fail the next batch commit.
    /// </summary>
    private sealed class ForkChoiceMetadataSpyDb : TestMemDb
    {
        public static readonly byte[] BothKeys = [MetadataDbKeys.FinalizedBlockHash, MetadataDbKeys.SafeBlockHash];

        private readonly Lock _lock = new();
        private readonly List<byte[]> _forkChoiceCommits = [];
        private int _directForkChoiceWrites;
        private int _commitsInProgress;
        private int _overlappingCommits;
        public Action? BeforeNextCommit;

        public ForkChoiceCommitFault NextCommitFault { get; set; }

        public int OverlappingCommits => Volatile.Read(ref _overlappingCommits);

        public int DirectForkChoiceWrites => Volatile.Read(ref _directForkChoiceWrites);

        /// <summary>The finalized/safe keys contained in each commit that contained any of them.</summary>
        public IReadOnlyList<byte[]> ForkChoiceCommits
        {
            get
            {
                lock (_lock) return [.. _forkChoiceCommits];
            }
        }

        public void ResetCommits()
        {
            lock (_lock) _forkChoiceCommits.Clear();
            Volatile.Write(ref _directForkChoiceWrites, 0);
        }

        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (IsForkChoiceKey(key)) Interlocked.Increment(ref _directForkChoiceWrites);
            base.Set(key, value, flags);
        }

        public override IWriteBatch StartWriteBatch() => new SpyBatch(this);

        private static bool IsForkChoiceKey(ReadOnlySpan<byte> key) =>
            key.Length == 1 && key[0] is MetadataDbKeys.FinalizedBlockHash or MetadataDbKeys.SafeBlockHash;

        private void Commit(List<(byte[] Key, byte[]? Value, WriteFlags Flags)> writes)
        {
            ForkChoiceCommitFault fault;
            lock (_lock)
            {
                fault = NextCommitFault;
                NextCommitFault = ForkChoiceCommitFault.None;
            }

            if (fault == ForkChoiceCommitFault.ThrowBeforeApply) throw new System.IO.IOException("Injected failure before commit");

            if (Interlocked.Increment(ref _commitsInProgress) > 1) Interlocked.Increment(ref _overlappingCommits);
            try
            {
                Interlocked.Exchange(ref BeforeNextCommit, null)?.Invoke();

                byte[] keys = [.. writes.Where(w => IsForkChoiceKey(w.Key)).Select(static w => w.Key[0]).Order()];
                foreach ((byte[] key, byte[]? value, WriteFlags flags) in writes)
                {
                    base.Set(key, value, flags);
                }

                if (keys.Length > 0)
                {
                    lock (_lock) _forkChoiceCommits.Add(keys);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _commitsInProgress);
            }

            if (fault == ForkChoiceCommitFault.ThrowAfterApply) throw new System.IO.IOException("Injected failure after commit");
        }

        private sealed class SpyBatch(ForkChoiceMetadataSpyDb db) : IWriteBatch
        {
            private readonly List<(byte[] Key, byte[]? Value, WriteFlags Flags)> _writes = [];

            public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) => _writes.Add((key.ToArray(), value, flags));

            public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => throw new NotSupportedException();

            public void Clear() => _writes.Clear();

            public void Dispose() => db.Commit(_writes);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Stores_multiple_blocks_per_level()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block1B = Build.A.Block.WithNumber(1).WithDifficulty(3).WithParent(block0).TestObject;
        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);
        blockTree.SuggestBlock(block1B);

        Block? found = blockTree.FindBlock(block1B.Hash, BlockTreeLookupOptions.None);

        Assert.That(found?.Header.CalculateHash(), Is.EqualTo(block1B.Hash));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_init_head_block_from_db_by_hash()
    {
        Block genesisBlock = Build.A.Block.Genesis.TestObject;
        Block headBlock = genesisBlock;

        BlockStore blockStore = TestTieredBlockDataStore.BlockStoreOver(new MemDb());
        blockStore.Insert(genesisBlock);

        TestMemDb headersDb = new();
        headersDb.Set(genesisBlock.Hash!, Rlp.Encode(genesisBlock.Header));

        TestMemDb blockInfosDb = new();
        blockInfosDb.Set(Keccak.Zero, genesisBlock.Hash!.Bytes);
        ChainLevelInfo level = new(true, new BlockInfo(headBlock.Hash!, headBlock.Difficulty));
        level.BlockInfos[0].WasProcessed = true;

        blockInfosDb.Set(0, Rlp.Encode(level));

        BlockTree blockTree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithBlockStore(blockStore)
            .WithHeadersDb(headersDb)
            .WithBlockInfoDb(blockInfosDb)
            .WithSpecProvider(OlympicSpecProvider.Instance)
            .TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.Head?.Hash, Is.EqualTo(headBlock.Hash), "head");
            Assert.That(blockTree.Genesis?.Hash, Is.EqualTo(headBlock.Hash), "genesis");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Sets_head_block_hash_in_db_on_new_head_block()
    {
        TestMemDb blockInfosDb = new();

        BlockTree blockTree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithBlockInfoDb(blockInfosDb)
            .TestObject;

        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;

        AddToMain(blockTree, block0);
        AddToMain(blockTree, block1);

        Hash256 dec = new(blockInfosDb.Get(Keccak.Zero)!);
        Assert.That(dec, Is.EqualTo(block1.Hash));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_check_if_block_was_processed()
    {
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;

        BlockTree blockTree = BuildBlockTree();
        blockTree.SuggestBlock(block0);
        blockTree.SuggestBlock(block1);
        Assert.That(blockTree.WasProcessed(block1.Number, block1.Hash!), Is.False, "before");
        blockTree.TryUpdateMainChain(block1.Header, true, preloadedBlocks: new[] { block0, block1 });
        Assert.That(blockTree.WasProcessed(block1.Number, block1.Hash!), Is.True, "after");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Best_known_number_is_set()
    {
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;

        BlockTree blockTree = BuildBlockTree();
        blockTree.SuggestBlock(block0);
        blockTree.SuggestBlock(block1);
        Assert.That(blockTree.BestKnownNumber, Is.EqualTo(1L));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Is_main_chain_returns_false_when_on_branch()
    {
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;

        BlockTree blockTree = BuildBlockTree();
        blockTree.SuggestBlock(block0);
        blockTree.SuggestBlock(block1);
        Assert.That(blockTree.IsMainChain(block1.Hash!), Is.False);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Is_main_chain_returns_true_when_on_main()
    {
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;

        BlockTree blockTree = BuildBlockTree();
        blockTree.SuggestBlock(block0);
        blockTree.SuggestBlock(block1);
        blockTree.TryUpdateMainChain(block1.Header, true, preloadedBlocks: new[] { block1 });
        Assert.That(blockTree.IsMainChain(block1.Hash!), Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Pending_returns_head()
    {
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;

        BlockTree blockTree = BuildBlockTree();
        blockTree.SuggestBlock(block0);
        blockTree.SuggestBlock(block1);
        blockTree.TryUpdateMainChain(block0.Header, true, preloadedBlocks: new[] { block0 });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.BestSuggestedHeader, Is.EqualTo(block1.Header));
            Assert.That(blockTree.PendingHash, Is.EqualTo(block0.Hash!));
            Block? pending = ((IBlockFinder)blockTree).FindPendingBlock();
            Assert.That(pending!.Header, Is.SameAs(block0.Header));
            Assert.That(pending.Body, Is.EqualTo(block0.Body));
            Assert.That(((IBlockFinder)blockTree).FindPendingHeader(), Is.SameAs(block0.Header));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Is_main_chain_returns_true_on_fast_sync_block()
    {
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        BlockTree blockTree = BuildBlockTree();
        blockTree.SuggestBlock(block0, BlockTreeSuggestOptions.None);
        Assert.That(blockTree.IsMainChain(block0.Hash!), Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Was_processed_returns_true_on_fast_sync_block()
    {
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        BlockTree blockTree = BuildBlockTree();
        blockTree.SuggestBlock(block0, BlockTreeSuggestOptions.None);
    }

    [Test(Description = "There was a bug where we switched positions and used the index from before the positions were switched"), MaxTime(Timeout.MaxTestTime)]
    public void When_moving_to_main_one_of_the_two_blocks_at_given_level_the_was_processed_check_is_executed_on_the_correct_block_index_regression()
    {
        TestMemDb blockInfosDb = new();

        BlockTree blockTree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithBlockInfoDb(blockInfosDb)
            .TestObject;
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(1).WithDifficulty(3).WithParent(block0).TestObject;

        AddToMain(blockTree, block0);

        blockTree.SuggestBlock(block2);
        blockTree.SuggestBlock(block1);
        blockTree.TryUpdateMainChain(block1.Header, true, preloadedBlocks: new[] { block1 });

        Hash256 storedInDb = new(blockInfosDb.Get(Keccak.Zero)!);
        Assert.That(storedInDb, Is.EqualTo(block1.Hash));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_deleting_invalid_block_sets_head_bestKnown_and_suggested_right()
    {
        BlockTree tree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithDifficulty(3).WithParent(block1).TestObject;
        Block block3 = Build.A.Block.WithNumber(3).WithDifficulty(4).WithParent(block2).TestObject;

        tree.SuggestBlock(block0);
        tree.SuggestBlock(block1);
        tree.SuggestBlock(block2);
        tree.SuggestBlock(block3);

        tree.TryUpdateMainChain(block0.Header, true, preloadedBlocks: new[] { block0 });
        tree.TryUpdateMainChain(block1.Header, true, preloadedBlocks: new[] { block1 });
        tree.DeleteInvalidBlock(block2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.BestKnownNumber, Is.EqualTo(block1.Number));
            Assert.That(tree.Head?.Header, Is.EqualTo(block1.Header));
            Assert.That(tree.BestSuggestedHeader, Is.EqualTo(block1.Header));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task When_deleting_invalid_block_deletes_its_descendants([Values] bool deferBalWrites)
    {
        BlockStore blockStore = TestTieredBlockDataStore.BlockStoreOver(new MemDb());
        MemDb blockInfosDb = new();
        await using DeferredBlockDataWriter deferredWriter = deferBalWrites
            ? DeferredWriteTestHelpers.ManualWriter()
            : DeferredWriteTestHelpers.DisabledWriter();
        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithoutSettingHead
            .WithBlockInfoDb(blockInfosDb)
            .WithBlockStore(blockStore);
        IBlockAccessListStore balStore = builder.BlockAccessListStore = new BlockAccessListStore(TestTieredBlockDataStore.DatabaseOnly(builder.BlockAccessListsDb), deferredWriter: deferredWriter);
        BlockTree tree = builder.TestObject;
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithDifficulty(3).WithParent(block1).TestObject;
        Block block3 = Build.A.Block.WithNumber(3).WithDifficulty(4).WithParent(block2).TestObject;

        tree.SuggestBlock(block0);
        foreach (Block block in new[] { block1, block2, block3 })
        {
            block.EncodedBlockAccessList = Rlp.Encode(new ReadOnlyBlockAccessList());
            tree.SuggestBlock(block);
        }

        tree.TryUpdateMainChain(block0.Header, true, preloadedBlocks: new[] { block0 });
        tree.TryUpdateMainChain(block1.Header, true, preloadedBlocks: new[] { block1 });
        tree.DeleteInvalidBlock(block2);
        // Deferred writes still queued at deletion run afterwards and must not bring the access lists back.
        deferredWriter.Pump();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.BestKnownNumber, Is.EqualTo(1L), "best known");
            Assert.That(tree.Head!.Number, Is.EqualTo(1L), "head");
            Assert.That(tree.BestSuggestedHeader!.Number, Is.EqualTo(1L), "suggested");

            Assert.That(blockStore.Get(block1.Number, block1.Hash!), Is.Not.Null, "block 1");
            Assert.That(blockStore.Get(block2.Number, block2.Hash!), Is.Null, "block 2");
            Assert.That(blockStore.Get(block3.Number, block3.Hash!), Is.Null, "block 3");

            Assert.That(balStore.Exists(block1.Number, block1.Hash!), Is.True, "bal 1");
            Assert.That(balStore.Exists(block2.Number, block2.Hash!), Is.False, "bal 2");
            Assert.That(balStore.Exists(block3.Number, block3.Hash!), Is.False, "bal 3");

            Assert.That(blockInfosDb.Get(1), Is.Not.Null, "level 1");
            Assert.That(blockInfosDb.Get(2), Is.Null, "level 2");
            Assert.That(blockInfosDb.Get(3), Is.Null, "level 3");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_deleting_invalid_block_deletes_its_descendants_even_if_not_first()
    {
        BlockStore blockStore = TestTieredBlockDataStore.BlockStoreOver(new MemDb());
        MemDb blockInfosDb = new();
        ChainLevelInfoRepository repository = new(blockInfosDb);

        BlockTree tree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithBlockInfoDb(blockInfosDb)
            .WithBlockStore(blockStore)
            .TestObject;

        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithDifficulty(3).WithParent(block1).TestObject;
        Block block3 = Build.A.Block.WithNumber(3).WithDifficulty(4).WithParent(block2).TestObject;

        Block block1b = Build.A.Block.WithNumber(1).WithDifficulty(2).WithExtraData(new byte[] { 1 }).WithParent(block0).TestObject;
        Block block2b = Build.A.Block.WithNumber(2).WithDifficulty(3).WithExtraData(new byte[] { 1 }).WithParent(block1b).TestObject;
        Block block3b = Build.A.Block.WithNumber(3).WithDifficulty(4).WithExtraData(new byte[] { 1 }).WithParent(block2b).TestObject;

        tree.SuggestBlock(block0);
        tree.SuggestBlock(block1);
        tree.SuggestBlock(block2);
        tree.SuggestBlock(block3);

        tree.SuggestBlock(block1b);
        tree.SuggestBlock(block2b);
        tree.SuggestBlock(block3b);

        tree.TryUpdateMainChain(block0.Header, true, preloadedBlocks: new[] { block0 });
        tree.TryUpdateMainChain(block1.Header, true, preloadedBlocks: new[] { block1 });
        tree.DeleteInvalidBlock(block1b);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.BestKnownNumber, Is.EqualTo(3L), "best known");
            Assert.That(tree.Head!.Number, Is.EqualTo(1L), "head");
            Assert.That(tree.BestSuggestedHeader!.Number, Is.EqualTo(1L), "suggested");

            Assert.That(blockStore.Get(block1.Number, block1.Hash!), Is.Not.Null, "block 1");
            Assert.That(blockStore.Get(block2.Number, block2.Hash!), Is.Not.Null, "block 2");
            Assert.That(blockStore.Get(block3.Number, block3.Hash!), Is.Not.Null, "block 3");
            Assert.That(blockStore.Get(block1b.Number, block1b.Hash!), Is.Null, "block 1b");
            Assert.That(blockStore.Get(block2b.Number, block2b.Hash!), Is.Null, "block 2b");
            Assert.That(blockStore.Get(block3b.Number, block3b.Hash!), Is.Null, "block 3b");

            Assert.That(blockInfosDb.Get(1), Is.Not.Null, "level 1");
            Assert.That(blockInfosDb.Get(2), Is.Not.Null, "level 2");
            Assert.That(blockInfosDb.Get(3), Is.Not.Null, "level 3");

            Assert.That(repository.LoadLevel(1)!.BlockInfos.Length, Is.EqualTo(1));
            Assert.That(repository.LoadLevel(2)!.BlockInfos.Length, Is.EqualTo(1));
            Assert.That(repository.LoadLevel(3)!.BlockInfos.Length, Is.EqualTo(1));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_deleting_invalid_block_deletes_all_its_descendants([Values] bool levelHasMissingHeader)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2Missing = Build.A.Block.WithNumber(2).WithDifficulty(3).WithExtraData([2]).WithParent(block1).TestObject;
        Block block2a = Build.A.Block.WithNumber(2).WithDifficulty(3).WithParent(block1).TestObject;
        Block block2b = Build.A.Block.WithNumber(2).WithDifficulty(3).WithExtraData([1]).WithParent(block1).TestObject;
        Block block3b = Build.A.Block.WithNumber(3).WithDifficulty(4).WithParent(block2b).TestObject;

        tree.SuggestBlock(block0);
        tree.SuggestBlock(block1);
        if (levelHasMissingHeader)
        {
            tree.SuggestBlock(block2Missing);
            builder.HeaderStore.Delete(block2Missing.Hash!);
        }

        tree.SuggestBlock(block2a);
        tree.SuggestBlock(block2b);
        tree.SuggestBlock(block3b);

        tree.DeleteInvalidBlock(block1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.BestKnownNumber, Is.EqualTo(levelHasMissingHeader ? 2UL : 0UL), "best known");
            foreach (Block deleted in new[] { block1, block2a, block2b, block3b })
            {
                Assert.That(builder.BlockStore.Get(deleted.Number, deleted.Hash!), Is.Null, $"block {deleted.Hash}");
                Assert.That(tree.FindHeader(deleted.Hash!, BlockTreeLookupOptions.None), Is.Null, $"header {deleted.Hash}");
            }

            Assert.That(tree.FindLevel(1), Is.Null, "level 1");
            Assert.That(tree.FindLevel(2)?.BlockInfos.Select(static bi => bi.BlockHash),
                levelHasMissingHeader ? Is.EqualTo(new[] { block2Missing.Hash }) : Is.Null, "level 2");
            Assert.That(tree.FindLevel(3), Is.Null, "level 3");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void After_removing_invalid_block_will_not_accept_it_again()
    {
        BlockTree tree = Build.A.BlockTree()
            .WithoutSettingHead
            .TestObject;

        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithDifficulty(3).WithParent(block1).TestObject;
        Block block3 = Build.A.Block.WithNumber(3).WithDifficulty(4).WithParent(block2).TestObject;

        tree.SuggestBlock(block0);
        tree.SuggestBlock(block1);
        tree.SuggestBlock(block2);
        tree.SuggestBlock(block3);

        tree.DeleteInvalidBlock(block1);
        AddBlockResult result = tree.SuggestBlock(block1);
        Assert.That(result, Is.EqualTo(AddBlockResult.InvalidBlock));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void After_deleting_invalid_block_will_accept_other_blocks()
    {
        BlockTree tree = Build.A.BlockTree()
            .WithoutSettingHead
            .TestObject;

        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithDifficulty(3).WithParent(block1).TestObject;
        Block block3 = Build.A.Block.WithNumber(3).WithDifficulty(4).WithParent(block2).TestObject;

        Block block1B = Build.A.Block.WithNumber(1).WithDifficulty(1).WithParent(block0).TestObject;

        tree.SuggestBlock(block0);
        tree.SuggestBlock(block1);
        tree.SuggestBlock(block2);
        tree.SuggestBlock(block3);

        tree.DeleteInvalidBlock(block1);
        AddBlockResult result = tree.SuggestBlock(block1B);
        Assert.That(result, Is.EqualTo(AddBlockResult.Added));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_deleting_invalid_block_does_not_delete_blocks_that_are_not_its_descendants()
    {
        BlockTree tree = Build.A.BlockTree()
            .WithoutSettingHead
            .TestObject;

        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        Block block2 = Build.A.Block.WithNumber(2).WithDifficulty(3).WithParent(block1).TestObject;
        Block block3 = Build.A.Block.WithNumber(3).WithDifficulty(4).WithParent(block2).TestObject;
        Block block4 = Build.A.Block.WithNumber(4).WithDifficulty(5).WithParent(block3).TestObject;
        Block block5 = Build.A.Block.WithNumber(5).WithDifficulty(6).WithParent(block4).TestObject;

        Block block3bad = Build.A.Block.WithNumber(3).WithDifficulty(1).WithParent(block2).TestObject;

        tree.SuggestBlock(block0);
        tree.SuggestBlock(block1);
        tree.SuggestBlock(block2);
        tree.SuggestBlock(block3);
        tree.SuggestBlock(block4);
        tree.SuggestBlock(block5);

        tree.SuggestBlock(block3bad);

        tree.TryUpdateMainChain(block5.Header, true, preloadedBlocks: new[] { block5 });
        tree.DeleteInvalidBlock(block3bad);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.BestKnownNumber, Is.EqualTo(5L), "best known");
            Assert.That(tree.Head?.Header, Is.EqualTo(block5.Header), "head");
            Assert.That(tree.BestSuggestedHeader!.Hash, Is.EqualTo(block5.Hash), "suggested");
        }
    }

    [Test]
    public void Resuggesting_known_longer_lower_difficulty_block_keeps_best_suggested([Values] bool shouldProcess)
    {
        BlockTreeSuggestOptions options = shouldProcess ? BlockTreeSuggestOptions.ShouldProcess : BlockTreeSuggestOptions.None;
        BlockTree tree = BuildBlockTree();
        Block genesis = Build.A.Block.Genesis.TestObject;
        Block a1 = Build.A.Block.WithDifficulty(1).WithParent(genesis).TestObject;
        Block a2 = Build.A.Block.WithDifficulty(1).WithParent(a1).TestObject;
        Block a3 = Build.A.Block.WithDifficulty(1).WithParent(a2).TestObject;
        Block b1 = Build.A.Block.WithDifficulty(5).WithParent(genesis).WithExtraData([1]).TestObject;

        tree.SuggestBlock(genesis);
        foreach (Block block in new[] { a1, a2, a3, b1 }) tree.SuggestBlock(block, options);
        Assert.That(tree.BestSuggestedHeader!.Hash, Is.EqualTo(b1.Hash), "higher difficulty fork");

        tree.SuggestBlock(a3, options);

        Assert.That(tree.BestSuggestedHeader!.Hash, Is.EqualTo(b1.Hash), "after re-suggesting a3");
    }

    [Test]
    public void Report_bad_block_stores_block_and_does_not_alter_main_chain()
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(3);
        BlockTree blockTree = builder.TestObject;
        BlockHeader originalSuggested = blockTree.BestSuggestedHeader!;
        Block bad = Build.A.Block.WithNumber(4).WithParent(blockTree.Head!).TestObject;

        blockTree.ReportBadBlock(bad);

        Block[] stored = builder.BadBlockStore.GetAll().ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored, Has.Length.EqualTo(1));
            Assert.That(stored[0].Hash, Is.EqualTo(bad.Hash!));
            Assert.That(blockTree.FindHeader(bad.Hash!, BlockTreeLookupOptions.AllowInvalid), Is.Not.Null);
            Assert.That(blockTree.BestSuggestedHeader, Is.EqualTo(originalSuggested),
                "ReportBadBlock must not roll back BestSuggested the way DeleteInvalidBlock does");
        }
    }

    [Test]
    public void Report_bad_block_ignores_block_without_hash()
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(3);
        BlockTree blockTree = builder.TestObject;
        Block badNoHash = new(new BlockHeader(), new BlockBody());

        blockTree.ReportBadBlock(badNoHash);

        Assert.That(builder.BadBlockStore.GetAll(), Is.Empty);
    }

    [Test, MaxTime(Timeout.MaxTestTime), TestCaseSource(nameof(SourceOfBSearchTestCases))]
    public void When_lowestInsertedHeaderWasNotPersisted_useBinarySearchToLoadLowestInsertedHeader(ulong beginIndex, ulong insertedBlocks)
    {
        ulong? expectedResult = insertedBlocks == 0ul ? null : beginIndex - insertedBlocks + 1ul;

        SyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = beginIndex,
        };

        BlockTreeBuilder builder = Build.A
            .BlockTree()
            .WithSyncConfig(syncConfig)
            .WithoutSettingHead;
        BlockTree tree = builder.TestObject;
        tree.SuggestBlock(Build.A.Block.Genesis.TestObject);

        for (ulong k = 0; k < insertedBlocks; k++)
        {
            ulong i = beginIndex - k;
            tree.Insert(Build.A.BlockHeader.WithNumber(i).TestObject, i, BlockTreeInsertHeaderOptions.None);
        }

        builder.MetadataDb.Delete(MetadataDbKeys.LowestInsertedFastHeaderHash);

        tree = Build.A.BlockTree()
            .WithDatabaseFrom(builder)
            .WithSyncConfig(syncConfig)
            .TestObject;

        Assert.That(tree.LowestInsertedHeader?.Number, Is.EqualTo(expectedResult), "tree");
    }

    [Test]
    public void When_lowestInsertedHeaderWasPersisted_doNot_useBinarySearchToLoadLowestInsertedHeader()
    {
        SyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = 105,
        };

        BlockTreeBuilder builder = Build.A
            .BlockTree()
            .WithSyncConfig(syncConfig);
        BlockTree tree = builder.TestObject;
        tree.SuggestBlock(Build.A.Block.Genesis.TestObject);
        tree.RecalculateTreeLevels();

        for (ulong i = 1ul; i < 100ul; i++)
        {
            tree.Insert(Build.A.BlockHeader.WithNumber(i).WithParent(tree.FindHeader(i - 1ul, BlockTreeLookupOptions.None)!).TestObject);
        }

        BlockTree loadedTree = Build.A.BlockTree()
            .WithDatabaseFrom(builder)
            .WithSyncConfig(syncConfig)
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.LowestInsertedHeader?.Number, Is.EqualTo(null));
            Assert.That(loadedTree.LowestInsertedHeader?.Number, Is.EqualTo(null));
        }

        loadedTree.LowestInsertedHeader = tree.FindHeader(50, BlockTreeLookupOptions.None);

        loadedTree = Build.A.BlockTree()
            .WithDatabaseFrom(builder)
            .WithSyncConfig(syncConfig)
            .TestObject;

        Assert.That(loadedTree.LowestInsertedHeader?.Number, Is.EqualTo(50));
    }

    [TestCase(5ul, 10ul)]
    [TestCase(10ul, 10ul)]
    [TestCase(12ul, 0ul)]
    public void Does_not_load_bestKnownNumber_before_syncPivot(ulong syncPivot, ulong expectedBestKnownNumber)
    {
        SyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = syncPivot
        };

        MemDb blockInfosDb = new();
        MemDb headersDb = new();
        MemDb blockDb = new();

        _ = Build.A.BlockTree()
            .WithHeadersDb(headersDb)
            .WithBlockInfoDb(blockInfosDb)
            .WithBlocksDb(blockDb)
            .OfChainLength(11)
            .TestObject;

        BlockTree tree = Build.A.BlockTree()
            .WithSyncConfig(syncConfig)
            .WithHeadersDb(headersDb)
            .WithBlockInfoDb(blockInfosDb)
            .WithBlocksDb(blockDb)
            .TestObject;

        Assert.That(tree.BestKnownNumber, Is.EqualTo(expectedBestKnownNumber));
    }

    private static readonly object[] SourceOfBSearchTestCases =
    {
        new object[] {1ul, 0ul},
        new object[] {1ul, 1ul},
        new object[] {2ul, 0ul},
        new object[] {2ul, 1ul},
        new object[] {2ul, 2ul},
        new object[] {3ul, 0ul},
        new object[] {3ul, 1ul},
        new object[] {3ul, 2ul},
        new object[] {3ul, 3ul},
        new object[] {4ul, 0ul},
        new object[] {4ul, 1ul},
        new object[] {4ul, 2ul},
        new object[] {4ul, 3ul},
        new object[] {4ul, 4ul},
        new object[] {5ul, 0ul},
        new object[] {5ul, 1ul},
        new object[] {5ul, 2ul},
        new object[] {5ul, 3ul},
        new object[] {5ul, 4ul},
        new object[] {5ul, 5ul},
        new object[] {728000ul, 0ul},
        new object[] {7280000ul, 1ul}
    };

    [Test, MaxTime(Timeout.MaxTestTime), TestCaseSource(nameof(SourceOfBSearchTestCases))]
    public void Loads_best_known_correctly_on_inserts(ulong beginIndex, ulong insertedBlocks)
    {
        ulong expectedResult = insertedBlocks == 0ul ? 0ul : beginIndex;

        SyncConfig syncConfig = new()
        {
            PivotNumber = beginIndex,
            FastSync = true,
        };

        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithoutSettingHead
            .WithSyncConfig(syncConfig);

        BlockTree tree = builder.TestObject;

        tree.SuggestBlock(Build.A.Block.Genesis.TestObject);

        for (ulong k = 0; k < insertedBlocks; k++)
        {
            ulong i = beginIndex - k;
            Block block = Build.A.Block.WithNumber(i).TestObject;
            tree.Insert(block.Header, i, BlockTreeInsertHeaderOptions.None);
            tree.Insert(block);
        }

        BlockTree loadedTree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithDatabaseFrom(builder)
            .WithSyncConfig(syncConfig)
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.BestKnownNumber, Is.EqualTo(expectedResult), "tree");
            Assert.That(loadedTree.BestKnownNumber, Is.EqualTo(expectedResult), "loaded tree");
        }
    }

    [Test]
    public void Loads_best_head_up_to_best_persisted_state()
    {
        MemDb metadataDb = new();
        metadataDb.Set(MetadataDbKeys.BeaconSyncPivotNumber, Rlp.Encode(51));

        SyncConfig syncConfig = new()
        {
            PivotNumber = 0,
            FastSync = true,
        };

        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithoutSettingHead
            .WithMetadataDb(metadataDb)
            .WithSyncConfig(syncConfig);

        BlockTree tree = builder.TestObject;
        Block genesis = Build.A.Block.Genesis.TestObject;
        tree.SuggestBlock(genesis);
        Block parent = genesis;

        List<Block> blocks = [genesis];

        for (ulong i = 1ul; i < 100ul; i++)
        {
            Block block = Build.A.Block
                .WithNumber(i)
                .WithParent(parent).TestObject;
            blocks.Add(block);
            parent = block;
            if (i <= 50ul)
            {
                // tree.Insert(block.Header);
                tree.SuggestBlock(block);
            }
            else
            {
                tree.Insert(block, BlockTreeInsertBlockOptions.SaveHeader, BlockTreeInsertHeaderOptions.BeaconBodyMetadata);
            }
        }
        // Blocks above 50 are beacon-inserted (already on the beacon main chain), so a single walk from the
        // tip short-circuits at the first beacon parent. Move exactly the supplied blocks so the whole
        // pre-state is canonical, then assert the reload caps the head at the best persisted state.
        tree.ForceMainChainForTest(blocks);
        builder.StateBoundary.BestPersistedState = 50ul;

        BlockTree loadedTree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithDatabaseFrom(builder)
            .WithSyncConfig(syncConfig)
            .TestObject;

        Assert.That(loadedTree.Head?.Number, Is.EqualTo(50ul));
    }

    [TestCase(null, 90ul, TestName = "Start block: no persisted state falls back to HEAD")]
    [TestCase(50ul, 50ul, TestName = "Start block: persisted state is used when present")]
    [TestCase(95ul, 95ul, TestName = "Start block: persisted state is used even above the HEAD pointer")]
    public void Loads_start_block_from_persisted_state_else_head(ulong? persistedState, ulong expectedHead)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().WithoutSettingHead;
        BlockTree tree = builder.TestObject;
        Block block = Build.A.Block.Genesis.TestObject;
        tree.SuggestBlock(block);
        List<Block> blocks = [block];
        for (ulong i = 1ul; i < 100ul; i++)
        {
            block = Build.A.Block.WithNumber(i).WithParent(block).TestObject;
            blocks.Add(block);
            tree.SuggestBlock(block);
        }
        tree.ForceMainChainForTest(blocks);

        tree.UpdateHeadBlock(blocks[90].Hash!);
        builder.StateBoundary.BestPersistedState = persistedState;

        BlockTree loadedTree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithDatabaseFrom(builder)
            .TestObject;

        Assert.That(loadedTree.Head?.Number, Is.EqualTo(expectedHead));
    }

    private const int SavedStateNumber = 40;

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_saved_state_block_when_its_chain_level_was_lost(
        [Values(1, 30, SavedStateNumber, SavedStateNumber + 1)] int firstLostLevel,
        [Values(20, SavedStateNumber)] int pivotNumber,
        [Values] bool oldHeadersComplete,
        [Values] bool suggestedLevelSurvived)
    {
        (BlockTreeBuilder builder, Block[] chain) = BuildChainWithSavedState(pivotNumber, oldHeadersComplete);
        byte[]?[] levelsBefore = [.. chain.Select(block => builder.BlockInfoDb[LevelKey(block.Number)])];
        LoseLevels(builder, firstLostLevel);
        if (suggestedLevelSurvived)
        {
            // The level of a block is first written when the block is suggested, and again once it is canonical.
            Block suggested = chain[firstLostLevel];
            BlockInfo info = new(suggested.Hash!, builder.BlockTree.GetTotalDifficulty(suggested.Header) ?? UInt256.Zero);
            new ChainLevelInfoRepository(builder.BlockInfoDb).PersistLevel(suggested.Number, new ChainLevelInfo(false, info));
        }

        BlockTree reloaded = Reload(builder);

        bool suggestedAboveSavedState = suggestedLevelSurvived && firstLostLevel > SavedStateNumber;
        ulong best = SavedStateNumber + (suggestedAboveSavedState ? 1ul : 0ul);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.Head?.Hash, Is.EqualTo(chain[SavedStateNumber].Hash), "head");
            Assert.That(reloaded.BestKnownNumber, Is.EqualTo(best), "best known");
            Assert.That(reloaded.BestSuggestedHeader?.Number, Is.EqualTo(best), "best header");
            Assert.That(reloaded.BestSuggestedBody?.Number, Is.EqualTo(best), "best body");
            for (int i = 0; i <= SavedStateNumber; i++)
            {
                Assert.That(builder.BlockInfoDb[LevelKey((ulong)i)], Is.EqualTo(levelsBefore[i]), $"level {i}");
            }
        }
    }

    public enum SiblingOfSavedState
    {
        OtherStateRoot,
        OtherStateRootWithLevel,
        SameStateRoot,
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_saved_state_block_rather_than_its_sibling_when_the_chain_level_was_lost([Values] SiblingOfSavedState sibling)
    {
        (BlockTreeBuilder builder, Block[] chain) = BuildChainWithSavedState(pivotNumber: SavedStateNumber);
        Block other = AddSiblingOfSavedState(builder, chain, sameStateRoot: sibling == SiblingOfSavedState.SameStateRoot);
        LoseLevels(builder, firstLostLevel: 30);
        if (sibling == SiblingOfSavedState.OtherStateRootWithLevel)
        {
            BlockInfo info = new(other.Hash!, UInt256.MaxValue);
            new ChainLevelInfoRepository(builder.BlockInfoDb).PersistLevel(other.Number, new ChainLevelInfo(false, info));
        }

        BlockTree reloaded = Reload(builder);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.Head?.Hash, Is.EqualTo(chain[SavedStateNumber].Hash), "head");
            Assert.That(reloaded.FindLevel(SavedStateNumber)!.MainChainBlock?.BlockHash, Is.EqualTo(chain[SavedStateNumber].Hash), "canonical block");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_saved_state_block_found_by_number_when_its_canonical_levels_cannot_be_rebuilt([Values] bool beaconLevels)
    {
        (BlockTreeBuilder builder, Block[] chain) = BuildChainWithSavedState(pivotNumber: 35);
        AddSiblingOfSavedState(builder, chain, sameStateRoot: true);
        LoseLevels(builder, firstLostLevel: 30);
        ChainLevelInfoRepository repository = new(builder.BlockInfoDb);
        for (int i = beaconLevels ? 30 : SavedStateNumber; i < chain.Length; i++)
        {
            BlockInfo info = new(chain[i].Hash!, builder.BlockTree.GetTotalDifficulty(chain[i].Header) ?? UInt256.Zero);
            if (beaconLevels) info.Metadata = BlockMetadata.BeaconHeader | BlockMetadata.BeaconBody | BlockMetadata.BeaconMainChain;
            repository.PersistLevel(chain[i].Number, new ChainLevelInfo(false, info));
        }

        Assert.That(Reload(builder).Head?.Hash, Is.EqualTo(chain[SavedStateNumber].Hash));
    }

    public enum UnusableHeaders
    {
        SavedStateHeaderLost,
        AncestorHeaderLost,
        BodyLost,
        OtherStateRoot,
        OffThePivotChain,
        TwoBlocksWithTheStateRoot,
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Refuses_to_start_when_the_lost_level_cannot_be_rebuilt_and_sync_would_not_replace_it(
        [Values] UnusableHeaders damage, [Values] bool oldHeadersComplete)
    {
        // The pivot can only tell the two blocks apart at their own height.
        int pivotNumber = damage == UnusableHeaders.TwoBlocksWithTheStateRoot ? SavedStateNumber - 1 : SavedStateNumber;
        (BlockTreeBuilder builder, Block[] chain) = BuildChainWithSavedState(pivotNumber, oldHeadersComplete);
        Block saved = chain[SavedStateNumber];
        switch (damage)
        {
            case UnusableHeaders.SavedStateHeaderLost:
                builder.HeaderStore.Delete(saved.Hash!);
                break;
            case UnusableHeaders.AncestorHeaderLost:
                builder.HeaderStore.Delete(chain[SavedStateNumber - 5].Hash!);
                break;
            case UnusableHeaders.BodyLost:
                builder.BlockStore.Delete(saved.Number, saved.Hash!);
                break;
            case UnusableHeaders.OtherStateRoot:
                builder.StateBoundary.BestPersistedStateRoot = TestItem.KeccakA;
                break;
            case UnusableHeaders.OffThePivotChain:
                AddSiblingOfSavedState(builder, chain, sameStateRoot: true);
                builder.HeaderStore.Delete(saved.Hash!);
                break;
            case UnusableHeaders.TwoBlocksWithTheStateRoot:
                AddSiblingOfSavedState(builder, chain, sameStateRoot: true);
                break;
        }

        LoseLevels(builder, firstLostLevel: 30);

        if (oldHeadersComplete)
        {
            InvalidConfigurationException exception = Assert.Throws<InvalidConfigurationException>(() => Reload(builder))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exception.ExitCode, Is.EqualTo(ExitCodes.DbCorruption));
                Assert.That(exception.Message, Does.Contain($"block {SavedStateNumber}").And.Contain($"'{DbNames.Flat}'"));
            }
        }
        else
        {
            Assert.That(Reload(builder).Head?.Number, Is.Zero, "left to the sync, which replaces the headers");
        }

        for (ulong number = 30; number <= SavedStateNumber; number++)
        {
            Assert.That(builder.BlockInfoDb[LevelKey(number)], Is.Null, $"level {number}");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Leaves_unusable_level_of_saved_state_to_sync_when_it_has_a_header_to_continue_from(
        [Values(20, 29, 30, 31)] int pivotNumber, [Values] bool merged)
    {
        const ulong lastHeader = 29;
        ISpecProvider specProvider = merged ? MainnetSpecProvider.Instance : new TestSpecProvider(London.Instance);
        (BlockTreeBuilder builder, Block[] chain) = BuildChainWithSavedState(pivotNumber);
        builder.HeaderStore.Delete(chain[SavedStateNumber].Hash!);
        LoseLevels(builder, firstLostLevel: 30);

        // Beacon sync needs the pivot itself, other chains also continue from the header below it.
        if ((ulong)pivotNumber <= (merged ? lastHeader : lastHeader + 1))
        {
            Assert.That(Reload(builder, specProvider: specProvider).BestSuggestedHeader?.Number, Is.EqualTo(lastHeader), "header the sync continues from");
        }
        else
        {
            Assert.Throws<InvalidConfigurationException>(() => Reload(builder, specProvider: specProvider));
        }
    }

    [TestCase(false, true, TestName = "Lost chain level of the saved state: full sync is unchanged")]
    [TestCase(true, false, TestName = "Lost chain level of the saved state: a backend without the state root is unchanged")]
    public void Leaves_lost_level_of_saved_state_alone(bool fastSync, bool stateRootKnown)
    {
        (BlockTreeBuilder builder, _) = BuildChainWithSavedState(pivotNumber: SavedStateNumber);
        builder.SyncConfig.FastSync = fastSync;
        if (!stateRootKnown) builder.StateBoundary.BestPersistedStateRoot = null;
        LoseLevels(builder, firstLostLevel: 30);

        BlockTree reloaded = Reload(builder);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.Head?.Number, Is.Zero, "head");
            Assert.That(builder.BlockInfoDb[LevelKey(SavedStateNumber)], Is.Null, "level");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_genesis_when_the_state_was_saved_at_genesis()
    {
        (BlockTreeBuilder builder, Block[] chain) = BuildChainWithSavedState(pivotNumber: SavedStateNumber);
        builder.StateBoundary.BestPersistedState = 0;
        builder.StateBoundary.BestPersistedStateRoot = chain[0].StateRoot!.ValueHash256;
        LoseLevels(builder, firstLostLevel: 1);

        Assert.That(Reload(builder).Head?.Hash, Is.EqualTo(chain[0].Hash));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Rebuild_of_lost_levels_continues_after_an_interruption([Values(0, 1, 6, 10)] int levelsWritten)
    {
        const int firstLostLevel = 30;
        (BlockTreeBuilder builder, Block[] chain) = BuildChainWithSavedState(pivotNumber: SavedStateNumber);
        byte[]?[] levelsBefore = [.. chain.Select(block => builder.BlockInfoDb[LevelKey(block.Number)])];
        LoseLevels(builder, firstLostLevel);

        InterruptedChainLevelInfoRepository interrupted = new(new ChainLevelInfoRepository(builder.BlockInfoDb), levelsWritten);
        Assert.Throws<IOException>(() => Reload(builder, interrupted));

        for (int i = firstLostLevel; i <= SavedStateNumber; i++)
        {
            Assert.That(builder.BlockInfoDb[LevelKey((ulong)i)], i < firstLostLevel + levelsWritten ? Is.Not.Null : Is.Null, $"level {i} after the interruption");
        }

        BlockTree reloaded = Reload(builder);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.Head?.Hash, Is.EqualTo(chain[SavedStateNumber].Hash), "head");
            for (int i = 0; i <= SavedStateNumber; i++)
            {
                Assert.That(builder.BlockInfoDb[LevelKey((ulong)i)], Is.EqualTo(levelsBefore[i]), $"level {i}");
            }
        }
    }

    private static (BlockTreeBuilder Builder, Block[] Chain) BuildChainWithSavedState(int pivotNumber, bool oldHeadersComplete = true)
    {
        Block[] chain = new Block[SavedStateNumber + 3];
        chain[0] = Build.A.Block.Genesis.TestObject;
        for (int i = 1; i < chain.Length; i++)
        {
            chain[i] = Build.A.Block.WithParent(chain[i - 1]).WithDifficulty((UInt256)(i + 1)).WithStateRoot(Keccak.Compute($"state {i}")).TestObject;
        }

        BlockTreeBuilder builder = Build.A.BlockTree().WithoutSettingHead.WithSyncConfig(new SyncConfig
        {
            FastSync = true,
            PivotNumber = (ulong)pivotNumber,
            PivotHash = chain[pivotNumber].Hash!.ToString(),
        });
        BlockTree tree = builder.TestObject;
        foreach (Block block in chain)
        {
            tree.SuggestBlock(block);
            tree.TryUpdateMainChain(block.Header, true, preloadedBlocks: new[] { block });
        }

        tree.LowestInsertedHeader = oldHeadersComplete ? chain[1].Header : null;
        builder.StateBoundary.BestPersistedState = SavedStateNumber;
        builder.StateBoundary.BestPersistedStateRoot = chain[SavedStateNumber].StateRoot!.ValueHash256;
        return (builder, chain);
    }

    private static Block AddSiblingOfSavedState(BlockTreeBuilder builder, Block[] chain, bool sameStateRoot)
    {
        Block saved = chain[SavedStateNumber];
        Block sibling = Build.A.Block
            .WithParent(chain[SavedStateNumber - 1])
            .WithDifficulty(saved.Difficulty)
            .WithExtraData([1])
            .WithStateRoot(sameStateRoot ? saved.StateRoot! : TestItem.KeccakB)
            .TestObject;
        builder.HeaderStore.Insert(sibling.Header);
        builder.BlockStore.Insert(sibling);
        return sibling;
    }

    private static void LoseLevels(BlockTreeBuilder builder, int firstLostLevel)
    {
        for (int i = firstLostLevel; i < SavedStateNumber + 3; i++)
        {
            builder.BlockInfoDb.Remove(LevelKey((ulong)i));
        }
    }

    private static byte[] LevelKey(ulong number) => ((long)number).ToBigEndianByteArrayWithoutLeadingZeros();

    private static BlockTree Reload(BlockTreeBuilder builder, IChainLevelInfoRepository? repository = null, ISpecProvider? specProvider = null)
    {
        BlockTreeBuilder reloaded = Build.A.BlockTree(specProvider).WithoutSettingHead.WithDatabaseFrom(builder).WithSyncConfig(builder.SyncConfig);
        if (repository is not null) reloaded.WithChainLevelInfoRepository(repository);
        return reloaded.TestObject;
    }

    private sealed class InterruptedChainLevelInfoRepository(IChainLevelInfoRepository inner, int remainingWrites) : IChainLevelInfoRepository
    {
        public void Delete(ulong number, BatchWrite? batch = null) => inner.Delete(number, batch);

        public void PersistLevel(ulong number, ChainLevelInfo level, BatchWrite? batch = null)
        {
            if (remainingWrites-- == 0) throw new IOException("Interrupted");
            inner.PersistLevel(number, level, batch);
        }

        public BatchWrite StartBatch() => inner.StartBatch();
        public ChainLevelInfo? LoadLevel(ulong number) => inner.LoadLevel(number);
        public IOwnedReadOnlyList<ChainLevelInfo?> MultiLoadLevel(in ArrayPoolListRef<ulong> blockNumbers) => inner.MultiLoadLevel(blockNumbers);
    }

    [MaxTime(Timeout.MaxTestTime)]
    [Test]
    public void Loads_best_known_correctly_on_inserts_followed_by_suggests([Values(1ul, 2ul, 3ul)] ulong pivotNumber)
    {
        SyncConfig syncConfig = new()
        {
            PivotNumber = pivotNumber,
        };
        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithoutSettingHead
            .WithSyncConfig(syncConfig);

        BlockTree tree = builder.TestObject;
        tree.SuggestBlock(Build.A.Block.Genesis.TestObject);

        Block? pivotBlock = null;
        for (ulong i = pivotNumber; i > 0; i--)
        {
            Block block = Build.A.Block.WithNumber(i).TestObject;
            pivotBlock ??= block;
            tree.Insert(block.Header, i, BlockTreeInsertHeaderOptions.None);
        }

        tree.SuggestHeader(Build.A.BlockHeader.WithNumber(pivotNumber + 1ul).WithParent(pivotBlock!.Header).TestObject);

        BlockTree loadedTree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithDatabaseFrom(builder)
            .WithSyncConfig(syncConfig)
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.BestKnownNumber, Is.EqualTo(pivotNumber + 1ul), "tree");
            Assert.That(loadedTree.BestKnownNumber, Is.EqualTo(pivotNumber + 1ul), "loaded tree");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_best_known_correctly_when_head_before_pivot()
    {
        ulong pivotNumber = 1000ul;
        ulong head = 10ul;
        SyncConfig syncConfig = new()
        {
            PivotNumber = pivotNumber
        };

        BlockTreeBuilder treeBuilder = Build.A.BlockTree().OfChainLength(head + 1);

        BlockTree loadedTree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithDatabaseFrom(treeBuilder)
            .WithSyncConfig(syncConfig)
            .TestObject;

        Assert.That(loadedTree.BestKnownNumber, Is.EqualTo(head), "loaded tree");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Cannot_insert_genesis()
    {
        ulong pivotNumber = 0ul;

        SyncConfig syncConfig = new()
        {
            PivotNumber = pivotNumber,
        };

        BlockTree tree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithSyncConfig(syncConfig)
            .TestObject;

        Block genesis = Build.A.Block.Genesis.TestObject;
        tree.SuggestBlock(genesis);
        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<InvalidOperationException>(() => tree.Insert(genesis));
            Assert.Throws<InvalidOperationException>(() => tree.Insert(genesis.Header));
            Assert.Throws<InvalidOperationException>(() => tree.Insert(genesis.Header, BlockBodyDecoder.Instance.Encode(genesis.Body)));
        }
    }

    [Test]
    public void Insert_of_encoded_body_stores_the_block_and_its_number([Values] bool saveHeader)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(1);
        BlockTree tree = builder.TestObject;
        Block block = Build.A.Block.WithParent(tree.Genesis!).WithTransactions(Build.A.Transaction.Signed().TestObjectNTimes(2)).TestObject;

        AddBlockResult result = tree.Insert(block.Header, BlockBodyDecoder.Instance.Encode(block.Body),
            saveHeader ? BlockTreeInsertBlockOptions.SaveHeader : BlockTreeInsertBlockOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddBlockResult.Added));
            Assert.That(tree.FindHeader(block.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded) is not null, Is.EqualTo(saveHeader));
            Assert.That(builder.HeaderStore.GetBlockNumber(block.Hash!), Is.EqualTo(block.Number));
            Assert.That(tree.FindBlock(block.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded)?.Transactions, Has.Length.EqualTo(2));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Should_set_zero_total_difficulty()
    {
        ulong pivotNumber = 0ul;

        SyncConfig syncConfig = new()
        {
            PivotNumber = pivotNumber,
        };

        CustomSpecProvider specProvider = new(((ForkActivation)0, London.Instance));
        specProvider.UpdateMergeTransitionInfo(null, 0);

        BlockTree tree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithSyncConfig(syncConfig)
            .WithSpecProvider(specProvider)
            .TestObject;

        Block genesis = Build.A.Block.WithDifficulty(0).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.SuggestBlock(genesis), Is.EqualTo(AddBlockResult.Added));
            Assert.That(tree.GetInfo(genesis.Number, genesis.Hash!).Info!.TotalDifficulty, Is.EqualTo(UInt256.Zero));
        }

        Block A = Build.A.Block.WithParent(genesis).WithDifficulty(0).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.SuggestBlock(A), Is.EqualTo(AddBlockResult.Added));
            Assert.That(tree.GetInfo(A.Number, A.Hash!).Info!.TotalDifficulty, Is.EqualTo(UInt256.Zero));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Persists_chain_level_info()
    {
        ulong pivotNumber = 5ul;

        SyncConfig syncConfig = new()
        {
            PivotNumber = pivotNumber,
        };

        IChainLevelInfoRepository chainLevelInfoRepository = Substitute.For<IChainLevelInfoRepository>();

        BlockTree tree = Build.A.BlockTree()
            .WithChainLevelInfoRepository(chainLevelInfoRepository)
            .WithSyncConfig(syncConfig)
            .TestObject;

        tree.SuggestBlock(Build.A.Block.Genesis.TestObject);

        for (ulong i = 5ul; i > 0; i--)
        {
            Block block = Build.A.Block.WithNumber(i).TestObject;
            tree.Insert(block.Header, 1, BlockTreeInsertHeaderOptions.None);
            Received.InOrder(() =>
            {
                chainLevelInfoRepository.PersistLevel(block.Header.Number, Arg.Any<ChainLevelInfo>(), Arg.Any<BatchWrite>());
            });
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Block_loading_is_lazy()
    {
        SyncConfig syncConfig = new()
        {
            PivotNumber = 0ul,
        };

        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithSyncConfig(syncConfig);
        BlockTree tree = builder
            .TestObject;

        Block genesis = Build.A.Block.Genesis.TestObject;
        tree.SuggestBlock(genesis);

        Block previousBlock = genesis;
        for (ulong i = 1ul; i < 10ul; i++)
        {
            Block block = Build.A.Block.WithNumber(i).WithParent(previousBlock).TestObject;
            tree.SuggestBlock(block);
            previousBlock = block;
        }

        Block lastBlock = previousBlock;

        BlockTree loadedTree = Build.A.BlockTree()
            .WithoutSettingHead
            .WithSyncConfig(syncConfig)
            .WithDatabaseFrom(builder)
            .TestObject;
        loadedTree.FindHeader(lastBlock.Hash, BlockTreeLookupOptions.None);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_find_genesis_level()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        ChainLevelInfo info = blockTree.FindLevel(0)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(info.HasBlockOnMainChain, Is.True);
            Assert.That(info.BlockInfos.Length, Is.EqualTo(1));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_find_some_level()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        ChainLevelInfo info = blockTree.FindLevel(1)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(info.HasBlockOnMainChain, Is.True);
            Assert.That(info.BlockInfos.Length, Is.EqualTo(1));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Cannot_find_future_level()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        ChainLevelInfo info = blockTree.FindLevel(1000)!;
        Assert.That(info, Is.Null);
    }

    private sealed class PartialKeyDb : MemDb, IDb
    {
        long IDbMeta.EstimatedCount => 0;
        IEnumerable<byte[]> IDb.GetAllKeys(bool ordered) => [];
    }

    [TestCase(4097UL, false, false, true)]
    [TestCase(7UL, false, false)]
    [TestCase(4097UL, false, false)]
    [TestCase(4097UL, true, false)]
    [TestCase(4097UL, false, true)]
    [TestCase(65_535UL, false, false)]
    [TestCase(65_536UL, false, false)]
    [TestCase(65_537UL, false, false)]
    [TestCase(0x090000UL, false, false)]
    public void Beacon_reorg_clears_stored_levels_across_gaps(ulong high, bool unsorted, bool dense, bool partial = false)
    {
        BlockTreeBuilder builder = Build.A.BlockTree(PostMergeSpecProvider()).WithoutSettingHead;
        using MemDb? unsortedDb = partial ? new PartialKeyDb() : unsorted ? new() : null;
        if (unsortedDb is not null) builder.WithBlockInfoDb(unsortedDb);
        BlockTree tree = builder.TestObject;
        Block[] chain = SuggestProcessedPostMergeChain(tree);
        Block previous = chain[^1];
        BlockInfo[] kept = chain.Skip(1).Select(b =>
            new BlockInfo(b.Hash ?? throw new AssertionException("Missing block hash."), tree.GetTotalDifficulty(b.Header).GetValueOrDefault()) { BlockNumber = b.Number }).ToArray();
        tree.UpdateBeaconMainChain(kept, previous.Number);
        if (dense)
        {
            for (int i = 0; i < 8192; i++) builder.BlockInfoDb[Keccak.Compute(BitConverter.GetBytes(i)).Bytes] = [1];
        }

        Block block5 = Build.A.Block.WithParent(previous).WithNumber(5).WithDifficulty(0).TestObject;
        const BlockTreeInsertHeaderOptions options = BlockTreeInsertHeaderOptions.BeaconBlockInsert | BlockTreeInsertHeaderOptions.MoveToBeaconMainChain;
        tree.Insert(block5, BlockTreeInsertBlockOptions.SaveHeader, options);
        // Two 1024-level chunks after height 4 put the first key of the sparse scan at 2053.
        if (high > 2053) Insert(2053);
        Insert(high);
        Insert(high + 1);
        Assert.That(tree.FindLevel(high)?.BlockInfos[0].IsBeaconMainChain, Is.True);

        tree.UpdateBeaconMainChain([kept[^1]], high);

        using (Assert.EnterMultipleScope())
        {
            foreach (BlockInfo info in kept) Assert.That(tree.FindLevel(info.BlockNumber)?.BlockInfos[0].IsBeaconMainChain, Is.True);
            Assert.That(tree.FindLevel(5)?.BlockInfos[0].IsBeaconMainChain, Is.False);
            if (high > 2053) Assert.That(tree.FindLevel(2053)?.BlockInfos[0].IsBeaconMainChain, Is.False);
            Assert.That(tree.FindLevel(high)?.BlockInfos[0].IsBeaconMainChain, Is.False);
            Assert.That(tree.FindLevel(high + 1)?.BlockInfos[0].IsBeaconMainChain, Is.True);
        }

        void Insert(ulong number)
        {
            Block block = Build.A.Block.WithParent(block5).WithNumber(number).WithDifficulty(0).TestObject;
            tree.Insert(block, BlockTreeInsertBlockOptions.SaveHeader, options);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Level_range_updates_reach_past_one_level_read_chunk()
    {
        const ulong head = 1100;
        const ulong kept = 40;
        BlockTree tree = Build.A.BlockTree().OfHeadersOnly.OfChainLength((int)head + 1).TestObject;

        tree.UpdateBeaconMainChain(BlockInfos(1, head), head);
        tree.UpdateBeaconMainChain(BlockInfos(1, kept), head);
        for (ulong number = 1; number <= head; number++)
            Assert.That(tree.FindLevel(number)!.BlockInfos[0].IsBeaconMainChain, Is.EqualTo(number <= kept), $"beacon level {number}");

        Assert.That(tree.DeleteChainSlice(kept + 1, head), Is.EqualTo((int)(head - kept)));
        for (ulong number = 0; number <= head; number++)
            Assert.That(tree.FindLevel(number), number <= kept ? Is.Not.Null : Is.Null, $"deleted level {number}");

        List<BlockInfo> BlockInfos(ulong from, ulong to)
        {
            List<BlockInfo> infos = [];
            for (ulong number = from; number <= to; number++)
            {
                BlockInfo info = tree.FindLevel(number)!.BlockInfos[0];
                infos.Add(new BlockInfo(info.BlockHash, info.TotalDifficulty) { BlockNumber = number });
            }

            return infos;
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_delete_a_future_slice([Values] bool insertBeaconHeader)
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        Block pending = Build.A.Block.WithParent(blockTree.Head!).TestObject;
        blockTree.SuggestBlock(pending);
        if (insertBeaconHeader)
            blockTree.Insert(Build.A.BlockHeader.WithNumber(1500).TestObject, BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        int deleted = blockTree.DeleteChainSlice(1000, 2000);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleted, Is.EqualTo(insertBeaconHeader ? 1 : 0));
            Assert.That(blockTree.Head!.Number, Is.EqualTo(2));
            Assert.That(blockTree.BestSuggestedHeader!.Hash, Is.EqualTo(pending.Hash));
            Assert.That(blockTree.BestSuggestedBody!.Hash, Is.EqualTo(pending.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_delete_slice()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        blockTree.DeleteChainSlice(2, 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FindBlock(2, BlockTreeLookupOptions.None), Is.Null);
            Assert.That(blockTree.FindHeader(2, BlockTreeLookupOptions.None), Is.Null);
            Assert.That(blockTree.FindLevel(2), Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Does_not_delete_outside_of_the_slice()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        blockTree.DeleteChainSlice(2, 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FindBlock(1, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(blockTree.FindHeader(1, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(blockTree.FindLevel(1), Is.Not.Null);
        }
    }

    [TestCase(null, 1UL, 1)]
    [TestCase(2UL, 3UL, 2)]
    [MaxTime(Timeout.MaxTestTime)]
    public void Delete_slice_sets_best_known_number_to_the_highest_remaining_level(ulong? endNumber, ulong expectedBestKnown, int expectedDeletedBySecondCall)
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(4).TestObject;

        blockTree.DeleteChainSlice(2, endNumber);
        Assert.That(blockTree.BestKnownNumber, Is.EqualTo(expectedBestKnown));

        int deleted = blockTree.DeleteChainSlice(1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleted, Is.EqualTo(expectedDeletedBySecondCall));
            Assert.That(blockTree.BestKnownNumber, Is.EqualTo(0UL));
            Assert.That(blockTree.FindLevel(3), Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Direct_delete_clears_only_removed_execution_header_pointer([Values(2UL, 3UL, 4UL)] ulong pointerLevel)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(5);
        BlockTree tree = builder.TestObject;
        builder.StateBoundary.BestPersistedState = 4;
        tree.ForkChoiceUpdated(tree.Head!.Hash!, tree.Head.Hash!);
        Assert.That(tree.SyncPivot.BlockNumber, Is.EqualTo(4));
        BlockHeader pointer = tree.FindHeader(pointerLevel, BlockTreeLookupOptions.None)!;
        tree.LowestInsertedHeader = pointer;
        byte[]? persistedPointer = builder.MetadataDb.Get(MetadataDbKeys.LowestInsertedFastHeaderHash);
        Assert.That(persistedPointer, Is.Not.Null);
        Hash256 deletedHash = tree.FindHeader(3, BlockTreeLookupOptions.None)!.Hash!;

        Assert.That(tree.DeleteChainSlice(3, 3), Is.EqualTo(1));

        BlockTree reloaded = Build.A.BlockTree().WithDatabaseFrom(builder).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.FindHeader(deletedHash, BlockTreeLookupOptions.None), Is.Null);
            Assert.That(tree.LowestInsertedHeader?.Hash, Is.EqualTo(pointerLevel == 3 ? null : pointer.Hash));
            Assert.That(builder.MetadataDb.Get(MetadataDbKeys.LowestInsertedFastHeaderHash),
                Is.EqualTo(pointerLevel == 3 ? new byte[] { 0x80 } : persistedPointer));
            Assert.That(reloaded.LowestInsertedHeader?.Hash, Is.EqualTo(pointerLevel == 3 ? null : pointer.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Delete_slice_resets_header_only_suggestions([Values] bool beacon)
    {
        BlockTree tree = Build.A.BlockTree().OfChainLength(2).TestObject;
        Block pending = Build.A.Block.WithParent(tree.Head!).TestObject;
        tree.SuggestBlock(pending);
        BlockHeader header = Build.A.BlockHeader.WithParent(pending.Header).TestObject;
        tree.Insert(header, beacon ? BlockTreeInsertHeaderOptions.BeaconHeaderInsert : BlockTreeInsertHeaderOptions.None);

        tree.DeleteChainSlice(3, 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.BestSuggestedHeader!.Hash, Is.EqualTo(tree.BestSuggestedBody!.Hash));
            Assert.That(tree.BestSuggestedBody.Hash, Is.EqualTo(pending.Hash));
            if (beacon)
            {
                Assert.That(tree.BestSuggestedBeaconHeader, Is.Null);
                Assert.That(tree.LowestInsertedBeaconHeader, Is.Null);
                Assert.That(tree.BestKnownBeaconNumber, Is.EqualTo(3));
                Assert.That(tree.IsKnownBeaconBlock(3, header.Hash!), Is.False);
            }
        }
    }

    // Omit (false, true): a gap below a canonical predecessor is never scanned.
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    [MaxTime(Timeout.MaxTestTime)]
    public void Delete_slice_clears_reachable_markers_and_preserves_isolated_markers(bool gapAboveDeletedRange, bool canonicalPredecessor)
    {
        const int oldHead = 6;
        const int deletedLevel = 3;
        const int gapAboveHead = oldHead + 1;
        ulong missingLevel = (ulong)(gapAboveDeletedRange ? deletedLevel + 1 : deletedLevel - 2);
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(oldHead + 1);
        BlockTree tree = builder.TestObject;
        Hash256[] survivingHashes = Enumerable.Range(deletedLevel + 1, oldHead - deletedLevel)
            .Where(level => (ulong)level != missingLevel)
            .Select(level => tree.FindHeader((ulong)level, BlockTreeLookupOptions.RequireCanonical)!.Hash!)
            .ToArray();
        BlockHeader isolatedHeader = Build.A.BlockHeader.WithNumber(gapAboveHead + 1).TestObject;
        tree.Insert(isolatedHeader, 1, BlockTreeInsertHeaderOptions.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.FindLevel(gapAboveHead), Is.Null);
            Assert.That(tree.IsMainChain(isolatedHeader.Hash!), Is.True);
            Assert.That(tree.BestSuggestedHeader!.Hash, Is.EqualTo(isolatedHeader.Hash));
        }
        Hash256 expectedHead = canonicalPredecessor ? tree.FindHeader(deletedLevel - 1, BlockTreeLookupOptions.RequireCanonical)!.Hash! : tree.Genesis!.Hash!;
        builder.ChainLevelInfoRepository.PersistLevel(deletedLevel - 1, new ChainLevelInfo(canonicalPredecessor, tree.FindLevel(deletedLevel - 1)!.BlockInfos));
        builder.ChainLevelInfoRepository.Delete(missingLevel);

        int deleted = tree.DeleteChainSlice(deletedLevel, deletedLevel);
        Assert.That(builder.ChainLevelInfoRepository, Is.InstanceOf<IClearableCache>());
        ((IClearableCache)builder.ChainLevelInfoRepository).ClearCache();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleted, Is.EqualTo(1));
            Assert.That(tree.Head!.Hash, Is.EqualTo(expectedHead));
            Assert.That(tree.BestSuggestedHeader!.Hash, Is.EqualTo(expectedHead));
            Assert.That(tree.BestSuggestedBody!.Hash, Is.EqualTo(expectedHead));
            Assert.That(tree.IsMainChain(isolatedHeader.Hash!), Is.True, "stop at the gap above the old head");
            Assert.That(tree.FindLevel(deletedLevel), Is.Null);
        }
        foreach (Hash256 survivingHash in survivingHashes)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.FindHeader(survivingHash, BlockTreeLookupOptions.None), Is.Not.Null);
                Assert.That(tree.IsMainChain(survivingHash), Is.False);
            }
        }
    }

    public enum SliceHead { CanonicalPredecessor, GenesisFallback, AboveHead }

    private static IEnumerable<TestCaseData> SliceCases()
    {
        foreach (SliceHead head in Enum.GetValues<SliceHead>())
            foreach (bool clearCache in new[] { false, true })
                foreach (ulong end in new[] { 3UL, 4UL })
                    foreach (bool missingLevel in new[] { false, true })
                    {
                        // Above-head deletion does no body lookup; a gap matters to marker clearing only if a later level survives.
                        if ((head == SliceHead.AboveHead && clearCache) || (missingLevel && end == 4)) continue;
                        yield return new TestCaseData(head, clearCache, end, missingLevel)
                            .SetName($"Delete_slice_{head}_{(clearCache ? "Cold" : "Warm")}_End{end}_{(missingLevel ? "Gap" : "Complete")}");
                    }
    }

    [TestCaseSource(nameof(SliceCases)), MaxTime(Timeout.MaxTestTime)]
    public void Delete_slice_resets_deleted_suggestions(SliceHead sliceHead, bool clearBlockCache, ulong endNumber, bool missingLevel)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(sliceHead == SliceHead.AboveHead ? 2 : 5);
        BlockTree blockTree = builder.TestObject;
        if (sliceHead == SliceHead.AboveHead)
        {
            Block pending = blockTree.Head!;
            for (int i = 2; i <= 4; i++)
            {
                pending = Build.A.Block.WithParent(pending).TestObject;
                blockTree.SuggestBlock(pending);
            }
        }
        bool precedingLevelCanonical = sliceHead != SliceHead.GenesisFallback;
        Hash256 expectedHead = precedingLevelCanonical ? blockTree.FindHeader(1, BlockTreeLookupOptions.RequireCanonical)!.Hash! : blockTree.Genesis!.Hash!;
        builder.ChainLevelInfoRepository.PersistLevel(1, new ChainLevelInfo(precedingLevelCanonical, blockTree.FindLevel(1)!.BlockInfos));
        if (clearBlockCache)
        {
            Assert.That(builder.BlockStore, Is.InstanceOf<IClearableCache>());
            ((IClearableCache)builder.BlockStore).ClearCache();
        }

        if (missingLevel) builder.ChainLevelInfoRepository.Delete(3);
        Hash256 lastHash = blockTree.BestSuggestedHeader!.Hash!;
        int deleted = blockTree.DeleteChainSlice(2, endNumber);
        Assert.That(builder.ChainLevelInfoRepository, Is.InstanceOf<IClearableCache>());
        ((IClearableCache)builder.ChainLevelInfoRepository).ClearCache();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleted, Is.EqualTo(endNumber - (missingLevel ? 2UL : 1UL)));
            if (endNumber == 3)
            {
                Assert.That(blockTree.FindHeader(lastHash, BlockTreeLookupOptions.None), Is.Not.Null);
                Assert.That(blockTree.IsMainChain(lastHash), Is.False);
            }
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(expectedHead));
            Assert.That(blockTree.BestSuggestedHeader!.Hash, Is.EqualTo(expectedHead));
            Assert.That(blockTree.BestSuggestedBody!.Hash, Is.EqualTo(expectedHead));
            Assert.That(blockTree.FindBlock(2, BlockTreeLookupOptions.None), Is.Null);
            Assert.That(blockTree.FindLevel(2), Is.Null);
            Assert.That(builder.BlockInfoDb.Get(Keccak.Zero.Bytes), Is.EqualTo(expectedHead.Bytes.ToArray()));
        }

        Block replacement = Build.A.Block.WithParent(blockTree.Head!).WithExtraData([0x42]).TestObject;
        blockTree.SuggestBlock(replacement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.BestSuggestedHeader!.Hash, Is.EqualTo(replacement.Hash));
            Assert.That(blockTree.BestSuggestedBody!.Hash, Is.EqualTo(replacement.Hash));
        }
    }

    public enum DeletionOverlapLookup
    {
        Header,
        Block,
        BloomHeader
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Delete_during_lookup_does_not_leave_deleted_block_cached([Values] DeletionOverlapLookup lookup, [Values] bool invalidBlockDeletion)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(5);
        BlockTree blockTree = builder.TestObject;
        BlockHeader deleted = blockTree.FindHeader(4, BlockTreeLookupOptions.None)!;
        Block invalidBlock = blockTree.FindBlock(3, BlockTreeLookupOptions.None)!;
        ((IClearableCache)builder.BlockStore).ClearCache();
        ((IClearableCache)builder.HeaderStore).ClearCache();
        TestMemDb db = (TestMemDb)(lookup == DeletionOverlapLookup.Block ? builder.BlocksDb : builder.HeadersDb);
        // The lookup reads its value from the database, then the deletion runs before the lookup caches it.
        db.ReadFunc = key =>
        {
            db.ReadFunc = null;
            byte[]? value = db.Get(key);
            if (invalidBlockDeletion) blockTree.DeleteInvalidBlock(invalidBlock);
            else Assert.That(blockTree.DeleteChainSlice(3), Is.EqualTo(2));
            return value!;
        };

        object? found = lookup switch
        {
            DeletionOverlapLookup.Header => blockTree.FindHeader(deleted.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded, deleted.Number),
            DeletionOverlapLookup.Block => blockTree.FindBlock(deleted.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded, deleted.Number),
            _ => blockTree.FindCanonicalHeaderIfBloomMatches(deleted.Number, static _ => true, out _)
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.Not.Null);
            Assert.That(db.ReadFunc, Is.Null, "the deletion must overlap the lookup");
            Assert.That(blockTree.FindBlock(deleted.Hash!, BlockTreeLookupOptions.None), Is.Null);
            Assert.That(blockTree.FindHeader(deleted.Hash!, BlockTreeLookupOptions.None), Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_delete_two_blocks()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        blockTree.DeleteChainSlice(1, 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FindLevel(1), Is.Null);
            Assert.That(blockTree.FindLevel(2), Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_delete_in_the_middle()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        blockTree.DeleteChainSlice(1, 1);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Throws_when_start_after_end()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        Assert.Throws<ArgumentException>(() => blockTree.DeleteChainSlice(2, 1));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Throws_when_start_at_zero()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        Assert.Throws<ArgumentException>(() => blockTree.DeleteChainSlice(0, 1));
    }



    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Cannot_delete_too_many()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        Assert.Throws<ArgumentException>(() => blockTree.DeleteChainSlice(1000, 52001));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Cannot_add_blocks_when_blocked()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        blockTree.BlockAcceptingNewBlocks();
        Assert.That(blockTree.SuggestBlock(Build.A.Block.WithNumber(3).TestObject), Is.EqualTo(AddBlockResult.CannotAccept));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_block_cannot_insert_blocks()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        Assert.That(blockTree.CanAcceptNewBlocks, Is.True);
        blockTree.BlockAcceptingNewBlocks();
        Assert.That(blockTree.CanAcceptNewBlocks, Is.False);
        Block newBlock = Build.A.Block.WithNumber(3).TestObject;
        AddBlockResult result = blockTree.Insert(newBlock);
        Assert.That(result, Is.EqualTo(AddBlockResult.CannotAccept));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_skip_blocked_tree()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        Assert.That(blockTree.CanAcceptNewBlocks, Is.True);
        blockTree.BlockAcceptingNewBlocks();
        Assert.That(blockTree.CanAcceptNewBlocks, Is.False);
        Block newBlock = Build.A.Block.WithNumber(3).TestObject;
        AddBlockResult result = blockTree.Insert(newBlock, BlockTreeInsertBlockOptions.SkipCanAcceptNewBlocks);
        Assert.That(result, Is.EqualTo(AddBlockResult.Added));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_block_and_unblock_adding_blocks()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        Assert.That(blockTree.CanAcceptNewBlocks, Is.True);
        blockTree.BlockAcceptingNewBlocks();
        Assert.That(blockTree.CanAcceptNewBlocks, Is.False);
        blockTree.BlockAcceptingNewBlocks();
        blockTree.ReleaseAcceptingNewBlocks();
        Assert.That(blockTree.CanAcceptNewBlocks, Is.False);
        blockTree.ReleaseAcceptingNewBlocks();
        Assert.That(blockTree.CanAcceptNewBlocks, Is.True);
    }

    [MaxTime(Timeout.MaxTestTime)]
    [TestCase(10ul, false, 10000000ul)]
    [TestCase(4ul, false, 4000000ul)]
    [TestCase(10ul, true, 10000000ul)]
    public void Recovers_total_difficulty(ulong chainLength, bool deleteAllLevels, ulong expectedTotalDifficulty)
    {
        BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree().OfChainLength(chainLength);
        BlockTree blockTree = blockTreeBuilder.TestObject;
        ulong chainLeft = deleteAllLevels ? 0UL : 1UL;
        for (ulong i = chainLength; i > chainLeft;)
        {
            i--;
            blockTreeBuilder.ChainLevelInfoRepository.Delete(i);
        }

        // The recreated level of the head is not on the main chain, so the canonical lookup itself finds nothing.
        blockTree.FindBlock(blockTree.Head!.Hash, BlockTreeLookupOptions.RequireCanonical);
        Assert.That(blockTree.GetTotalDifficulty(blockTree.Head!.Header), Is.EqualTo((UInt256?)new UInt256(expectedTotalDifficulty)));

        for (ulong i = chainLength; i > 0;)
        {
            i--;
            ChainLevelInfo? level = blockTreeBuilder.ChainLevelInfoRepository.LoadLevel(i);

            Assert.That(level, Is.Not.Null);
            Assert.That(level!.BlockInfos.Length, Is.EqualTo(1));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Visitor_can_block_adding_blocks()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        TaskCompletionSource manualResetEvent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task acceptTask = blockTree.Accept(new TestBlockTreeVisitor(manualResetEvent), CancellationToken.None);
        Assert.That(blockTree.CanAcceptNewBlocks, Is.False);
        manualResetEvent.SetResult();
        await acceptTask;
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task SuggestBlockAsync_should_wait_for_blockTree_unlock()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        blockTree.BlockAcceptingNewBlocks();
        ValueTask<AddBlockResult> suggest = blockTree.SuggestBlockAsync(Build.A.Block.WithNumber(3).TestObject);
        Assert.That(suggest.IsCompleted, Is.EqualTo(false));
        blockTree.ReleaseAcceptingNewBlocks();
        await suggest;
        Assert.That(suggest.IsCompleted, Is.EqualTo(true));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task SuggestBlockAsync_works_well_with_multiple_locks_and_unlocks()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        blockTree.BlockAcceptingNewBlocks();        // 1st blockade
        blockTree.ReleaseAcceptingNewBlocks();      // release - access unlocked
        blockTree.BlockAcceptingNewBlocks();        // 1st blockade
        blockTree.BlockAcceptingNewBlocks();        // 2nd blockade
        blockTree.BlockAcceptingNewBlocks();        // 3rd blockade
        ValueTask<AddBlockResult> suggest = blockTree.SuggestBlockAsync(Build.A.Block.WithNumber(3).TestObject);
        Assert.That(suggest.IsCompleted, Is.EqualTo(false));
        blockTree.ReleaseAcceptingNewBlocks();      // 1st release - 2 blockades left
        Assert.That(suggest.IsCompleted, Is.EqualTo(false));
        blockTree.ReleaseAcceptingNewBlocks();      // 2nd release - 1 blockade left
        Assert.That(suggest.IsCompleted, Is.EqualTo(false));
        blockTree.BlockAcceptingNewBlocks();        // 1 more blockade - 2 blockades left
        Assert.That(suggest.IsCompleted, Is.EqualTo(false));
        blockTree.ReleaseAcceptingNewBlocks();      // release - 1 blockade left
        Assert.That(suggest.IsCompleted, Is.EqualTo(false));
        blockTree.ReleaseAcceptingNewBlocks();      // 3rd release - access unlocked
        await suggest;
        Assert.That(suggest.IsCompleted, Is.EqualTo(true));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task SuggestBlockAsync_works_well_when_there_are_no_blockades()
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        ValueTask<AddBlockResult> suggest = blockTree.SuggestBlockAsync(Build.A.Block.WithNumber(3).TestObject);
        await suggest;
        Assert.That(suggest.IsCompleted, Is.EqualTo(true));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void SuggestBlock_should_work_with_zero_difficulty()
    {
        Block genesisWithZeroDifficulty = Build.A.Block.WithDifficulty(0).WithNumber(0).TestObject;
        CustomSpecProvider specProvider = new(((ForkActivation)0, GrayGlacier.Instance));
        specProvider.UpdateMergeTransitionInfo(null, 0);
        BlockTree blockTree = Build.A.BlockTree(genesisWithZeroDifficulty, specProvider).OfChainLength(1).TestObject;

        Block block = Build.A.Block.WithDifficulty(0).WithParent(genesisWithZeroDifficulty).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));
            Assert.That(blockTree.SuggestBlock(Build.A.Block.WithParent(block).WithDifficulty(0).TestObject), Is.EqualTo(AddBlockResult.Added));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void BlockAddedToMain_should_have_updated_Head()
    {
        BlockTree blockTree = BuildBlockTree();
        Block block0 = Build.A.Block.WithNumber(0).WithDifficulty(1).TestObject;
        Block block1 = Build.A.Block.WithNumber(1).WithDifficulty(2).WithParent(block0).TestObject;
        AddToMain(blockTree, block0);

        ulong blockAddedToMainHeadNumber = 0ul;
        blockTree.BlockAddedToMain += (_, _) => { blockAddedToMainHeadNumber = blockTree.Head!.Header.Number; };

        AddToMain(blockTree, block1);

        Assert.That(blockAddedToMainHeadNumber, Is.EqualTo(blockTree.Head!.Number));
    }

    public static IEnumerable<TestCaseData> InvalidBlockTestCases
    {
        get
        {
            BlockHeader? FindHeader(BlockTree b, Hash256? h, BlockTreeLookupOptions o) => b.FindHeader(h, o);
            BlockHeader? FindBlock(BlockTree b, Hash256? h, BlockTreeLookupOptions o) => b.FindBlock(h, o)?.Header;

            IReadOnlyList<BlockTreeLookupOptions> valueCombinations = EnumExtensions.AllValuesCombinations<BlockTreeLookupOptions>();
            foreach (BlockTreeLookupOptions blockTreeLookupOptions in valueCombinations)
            {
                bool allowInvalid = (blockTreeLookupOptions & BlockTreeLookupOptions.AllowInvalid) == BlockTreeLookupOptions.AllowInvalid;
                yield return new TestCaseData((Func<BlockTree, Hash256?, BlockTreeLookupOptions, BlockHeader?>)FindHeader, blockTreeLookupOptions, allowInvalid)
                {
                    TestName = $"InvalidBlock_{nameof(FindHeader)}_({blockTreeLookupOptions})_{(allowInvalid ? "found" : "not_found")}"
                };
                // Only the header of an invalid block is kept, so its body is never found.
                yield return new TestCaseData((Func<BlockTree, Hash256?, BlockTreeLookupOptions, BlockHeader?>)FindBlock, blockTreeLookupOptions, false)
                {
                    TestName = $"InvalidBlock_{nameof(FindBlock)}_({blockTreeLookupOptions})_not_found"
                };
            }
        }
    }

    [TestCaseSource(nameof(InvalidBlockTestCases))]
    public void Find_handles_invalid_blocks(Func<BlockTree, Hash256?, BlockTreeLookupOptions, BlockHeader?> findFunction, BlockTreeLookupOptions lookupOptions, bool foundInvalid)
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        Block invalidBlock = Build.A.Block.WithNumber(4).WithParent(blockTree.Head!).TestObject;
        blockTree.SuggestBlock(invalidBlock);
        blockTree.DeleteInvalidBlock(invalidBlock);
        Assert.That(findFunction(blockTree, invalidBlock.Hash, lookupOptions), Is.EqualTo(foundInvalid ? invalidBlock.Header : null));
    }

    [Test]
    public void On_restart_loads_genesis_only_if_processed([Values] bool wasProcessed)
    {
        TestMemDb blocksDb = new();
        TestMemDb headersDb = new();
        TestMemDb blockNumberDb = new();
        TestMemDb blocksInfosDb = new();
        ChainLevelInfoRepository chainLevelInfoRepository = new(blocksInfosDb);

        // First run
        {
            Hash256 uncleHash = new("0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347");
            BlockTree tree = Build.A.BlockTree(HoodiSpecProvider.Instance)
                .WithBlockStore(new BlockStore(blocksDb, TestTieredBlockDataStore.DatabaseOnly(blocksDb)))
                .WithBlocksNumberDb(blockNumberDb)
                .WithHeadersDb(headersDb)
                .WithChainLevelInfoRepository(chainLevelInfoRepository)
                .WithoutSettingHead
                .TestObject;

            // Holesky genesis
            Block genesis = new(new(
                parentHash: Keccak.Zero,
                unclesHash: uncleHash,
                beneficiary: new Address(Keccak.Zero),
                difficulty: 1,
                number: 0,
                gasLimit: 25000000,
                timestamp: 1695902100,
                extraData: [])
            {
                Bloom = Core.Bloom.Empty,
                StateRoot = Keccak.EmptyTreeHash,
                TxRoot = Keccak.EmptyTreeHash,
                ReceiptsRoot = Keccak.EmptyTreeHash,
                MixHash = Keccak.Zero
            });
            genesis.Header.Hash = genesis.Header.CalculateHash();

            // Second block
            Block second = new(new(
                parentHash: genesis.Header.Hash!,
                unclesHash: uncleHash,
                beneficiary: new Address(Keccak.Zero),
                difficulty: 0,
                number: genesis.Header.Number + 1,
                gasLimit: 25000000,
                timestamp: genesis.Header.Timestamp + 100,
                extraData: [])
            {
                Bloom = Core.Bloom.Empty,
                StateRoot = genesis.Header.Hash,
                TxRoot = Keccak.EmptyTreeHash,
                ReceiptsRoot = Keccak.EmptyTreeHash,
                MixHash = Keccak.Zero
            });
            second.Header.Hash = second.Header.CalculateHash();

            // Third block
            Block third = new(new(
                parentHash: second.Header.Hash!,
                unclesHash: uncleHash,
                beneficiary: new Address(Keccak.Zero),
                difficulty: 0,
                number: second.Header.Number + 1,
                gasLimit: 25000000,
                timestamp: second.Header.Timestamp + 100,
                extraData: [])
            {
                Bloom = Core.Bloom.Empty,
                StateRoot = genesis.Header.Hash,
                TxRoot = Keccak.EmptyTreeHash,
                ReceiptsRoot = Keccak.EmptyTreeHash,
                MixHash = Keccak.Zero
            });
            third.Header.Hash = third.Header.CalculateHash();

            tree.SuggestBlock(genesis);
            Assert.That(tree.Genesis, Is.Not.Null);

            tree.TryUpdateMainChain(genesis.Header, wasProcessed, preloadedBlocks: [genesis]);

            tree.SuggestBlock(second);
            tree.SuggestBlock(third);
        }

        // Assume Nethermind got restarted
        {
            BlockTree tree = Build.A.BlockTree(HoodiSpecProvider.Instance)
                .WithBlockStore(new BlockStore(blocksDb, TestTieredBlockDataStore.DatabaseOnly(blocksDb)))
                .WithBlocksNumberDb(blockNumberDb)
                .WithHeadersDb(headersDb)
                .WithChainLevelInfoRepository(chainLevelInfoRepository)
                .WithoutSettingHead
                .TestObject;

            Assert.That(tree.Genesis, wasProcessed ? Is.Not.Null : Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_insert_headers_in_batch()
    {
        BlockTree blockTree = BuildBlockTree();

        BlockHeader currentHeader = Build.A.BlockHeader.WithDifficulty(1).WithNumber(1).TestObject;
        using ArrayPoolList<BlockHeader> batch = new(1);
        batch.Add(currentHeader);

        for (int i = 0; i < 100; i++)
        {
            currentHeader = Build.A.BlockHeader
                .WithDifficulty(1)
                .WithParent(currentHeader)
                .TestObject;
            batch.Add(currentHeader);
        }

        blockTree.BulkInsertHeader(batch);

        for (ulong i = 1ul; i < 101ul; i++)
        {
            Assert.That(blockTree.FindHeader(i, BlockTreeLookupOptions.None), Is.Not.Null);
        }
    }

    private class TestBlockTreeVisitor(TaskCompletionSource manualResetEvent) : IBlockTreeVisitor
    {
        private readonly TaskCompletionSource _manualResetEvent = manualResetEvent;
        private bool _wait = true;

        public bool PreventsAcceptingNewBlocks => true;
        public ulong StartLevelInclusive => 0;
        public ulong EndLevelExclusive => 3;
        public async Task<LevelVisitOutcome> VisitLevelStart(ChainLevelInfo? chainLevelInfo, ulong levelNumber, CancellationToken cancellationToken)
        {
            if (_wait)
            {
                await _manualResetEvent.Task.WaitAsync(cancellationToken);
                _wait = false;
            }

            return LevelVisitOutcome.None;
        }

        public Task<bool> VisitMissing(Hash256 hash, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<HeaderVisitOutcome> VisitHeader(BlockHeader header, CancellationToken cancellationToken) =>
            Task.FromResult(HeaderVisitOutcome.None);

        public Task<BlockVisitOutcome> VisitBlock(Block block, CancellationToken cancellationToken) =>
            Task.FromResult(BlockVisitOutcome.None);

        public Task<LevelVisitOutcome> VisitLevelEnd(
            ChainLevelInfo? chainLevelInfo, ulong levelNumber, CancellationToken cancellationToken) =>
            Task.FromResult(LevelVisitOutcome.None);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Load_SyncPivot_FromConfig()
    {
        SyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = 999,
            PivotHash = Hash256.Zero.ToString(),
        };
        BlockTree blockTree = Build.A.BlockTree().WithSyncConfig(syncConfig).TestObject;
        Assert.That(blockTree.SyncPivot, Is.EqualTo((999, Hash256.Zero)));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Load_SyncPivot_FromDb()
    {
        SyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = 999,
            PivotHash = Hash256.Zero.ToString(),
        };
        IDb metadataDb = new MemDb();
        BlockTree blockTree = Build.A.BlockTree().WithMetadataDb(metadataDb).WithSyncConfig(syncConfig).TestObject;
        blockTree.SyncPivot = (1000, TestItem.KeccakA);

        blockTree = Build.A.BlockTree().WithMetadataDb(metadataDb).WithSyncConfig(syncConfig).TestObject;
        Assert.That(blockTree.SyncPivot, Is.EqualTo((1000, TestItem.KeccakA)));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void On_UpdateMainBranch_UpdateSyncPivot_ToLowestPersistedHeader()
    {
        ulong pivotNumber = 3ul;

        SyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = pivotNumber,
            PivotHash = TestItem.KeccakA.ToString(),
        };

        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithSyncConfig(syncConfig);
        BlockTree tree = builder.TestObject;

        Assert.That(tree.SyncPivot, Is.EqualTo((pivotNumber, TestItem.KeccakA)));

        Block block = Build.A.Block.Genesis.TestObject;
        Assert.That(tree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));

        for (ulong i = 1ul; i <= 5ul; i++)
        {
            block = Build.A.Block.WithParent(block).TestObject;
            Assert.That(tree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));
            tree.TryUpdateMainChain(block.Header, true, preloadedBlocks: new[] { block });
            tree.ForkChoiceUpdated(block.Hash, block.Hash);
            Assert.That(tree.SyncPivot, Is.EqualTo((pivotNumber, TestItem.KeccakA)));
        }

        builder.StateBoundary.BestPersistedState = 5ul;
        BlockHeader persistedStateHeader = tree.FindHeader(5ul, BlockTreeLookupOptions.RequireCanonical)!;

        for (ulong i = 6ul; i < 10ul; i++)
        {
            block = Build.A.Block.WithParent(block).TestObject;
            tree.SuggestBlock(block);
            tree.TryUpdateMainChain(block.Header, true, preloadedBlocks: new[] { block });
            tree.ForkChoiceUpdated(block.Hash, block.Hash);
            Assert.That(tree.SyncPivot, Is.EqualTo((persistedStateHeader.Number, persistedStateHeader.Hash!)));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void On_ForkChoiceUpdated_UpdateSyncPivot_ToFinalizedHeader_BeforePersistedState()
    {
        ulong pivotNumber = 3ul;

        SyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = pivotNumber,
            PivotHash = TestItem.KeccakA.ToString(),
        };

        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithSyncConfig(syncConfig);
        BlockTree tree = builder.TestObject;

        Assert.That(tree.SyncPivot, Is.EqualTo((pivotNumber, TestItem.KeccakA)));

        Block block = Build.A.Block.Genesis.TestObject;
        Assert.That(tree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));

        for (ulong i = 1ul; i <= 10ul; i++)
        {
            block = Build.A.Block.WithParent(block).TestObject;
            Assert.That(tree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));
            tree.TryUpdateMainChain(block.Header, true, preloadedBlocks: new[] { block });
            Assert.That(tree.SyncPivot, Is.EqualTo((pivotNumber, TestItem.KeccakA)));
        }

        builder.StateBoundary.BestPersistedState = 7ul;
        BlockHeader persistedStateHeader = tree.FindHeader(7ul, BlockTreeLookupOptions.RequireCanonical)!;

        for (ulong i = 4ul; i < 10ul; i++)
        {
            BlockHeader header = tree.FindHeader(i, BlockTreeLookupOptions.RequireCanonical)!;
            tree.ForkChoiceUpdated(header.Hash, header.Hash);
            if (header.Number < persistedStateHeader.Number)
            {
                Assert.That(tree.SyncPivot, Is.EqualTo((header.Number, header.Hash!)));
            }
            else
            {
                Assert.That(tree.SyncPivot, Is.EqualTo((persistedStateHeader.Number, persistedStateHeader.Hash!)));
            }
        }
    }


    [Test, MaxTime(Timeout.MaxTestTime)]
    public void On_UpdateMainBranch_UpdateSyncPivot_ToHeaderUnderReorgDepth()
    {
        ulong pivotNumber = 3ul;

        SyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = pivotNumber,
            PivotHash = TestItem.KeccakA.ToString(),
        };

        BlockTreeBuilder builder = Build.A.BlockTree()
            .WithSyncConfig(syncConfig);
        BlockTree tree = builder.TestObject;

        Assert.That(tree.SyncPivot, Is.EqualTo((pivotNumber, TestItem.KeccakA)));

        Block block = Build.A.Block.Genesis.TestObject;
        Assert.That(tree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));

        for (ulong i = 1ul; i <= 5ul; i++)
        {
            block = Build.A.Block
                .WithParent(block)
                .WithDifficulty(1ul)
                .TestObject;
            Assert.That(tree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));
            tree.TryUpdateMainChain(block.Header, true, preloadedBlocks: new[] { block });
            Assert.That(tree.SyncPivot, Is.EqualTo((pivotNumber, TestItem.KeccakA)));
        }

        for (ulong i = 6ul; i < 100ul; i++)
        {
            block = Build.A.Block
                .WithParent(block)
                .WithDifficulty(1ul)
                .TestObject;
            tree.SuggestBlock(block);
            // Set before TryUpdateMainChain: the pivot recalculation it triggers reads the provider.
            builder.StateBoundary.BestPersistedState = block.Number;
            tree.TryUpdateMainChain(block.Header, true, preloadedBlocks: new[] { block });

            if (block.Number > pivotNumber + Reorganization.MaxDepth)
            {
                BlockHeader reorgDepthHeader = tree.FindHeader(block.Number - Reorganization.MaxDepth, BlockTreeLookupOptions.RequireCanonical)!;
                Assert.That(tree.SyncPivot, Is.EqualTo((reorgDepthHeader.Number, reorgDepthHeader.Hash!)));
            }
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void FindBlock_WhenThirdOfThreeSiblingsIsCanonical_ReturnsThatSibling()
    {
        // Exercises SwapToMain with index > 1 (three blocks at the same height,
        // the third one — index=2 — is made canonical last).
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis();

        Block blockA = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 1 }).TestObject;
        blockTree.SuggestBlock(blockA);
        blockTree.TryUpdateMainChain(blockA.Header, true, preloadedBlocks: new[] { blockA });

        Block blockB = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 2 }).TestObject;
        blockTree.SuggestBlock(blockB);
        blockTree.TryUpdateMainChain(blockB.Header, true, preloadedBlocks: new[] { blockB });

        Block blockC = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 3 }).TestObject;
        blockTree.SuggestBlock(blockC);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FindHeader(blockA.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(blockTree.FindHeader(blockB.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
        }
        blockTree.TryUpdateMainChain(blockC.Header, true, preloadedBlocks: new[] { blockC });

        using (Assert.EnterMultipleScope())
        {
            // C (the third sibling, originally at index 2) must now be canonical
            Block? byNumber = blockTree.FindBlock(1, BlockTreeLookupOptions.RequireCanonical);
            Assert.That(byNumber, Is.Not.Null, "RequireCanonical lookup must find C");
            Assert.That(byNumber!.Hash, Is.EqualTo(blockC.Hash!), "C is the last canonical, SwapToMain must have moved it to index 0");

            // A and B must not be canonical
            Assert.That(blockTree.FindBlock(blockA.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Null, "A must not be canonical after C was set");
            Assert.That(blockTree.FindBlock(blockB.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Null, "B must not be canonical after C was set");
            Assert.That(blockTree.FindHeader(blockA.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Null);
            Assert.That(blockTree.FindHeader(blockB.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Null);
            Assert.That(blockTree.FindHeader(blockC.Hash!, BlockTreeLookupOptions.RequireCanonical)?.Hash, Is.EqualTo(blockC.Hash));

            // All three are still findable by hash (non-canonical lookup)
            Assert.That(blockTree.FindBlock(blockA.Hash!, BlockTreeLookupOptions.None), Is.Not.Null, "A findable by hash");
            Assert.That(blockTree.FindBlock(blockB.Hash!, BlockTreeLookupOptions.None), Is.Not.Null, "B findable by hash");
            Assert.That(blockTree.FindBlock(blockC.Hash!, BlockTreeLookupOptions.None), Is.Not.Null, "C findable by hash");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_WhenCalledWithWereProcessedFalse_MarksBlockCanonical()
    {
        // wereProcessed=false is used during sync to set canonical without updating Head.
        // The canonical marker (HasBlockOnMainChain / BlockInfos[0]) must be set regardless.
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis();

        Block blockA = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 1 }).TestObject;
        blockTree.SuggestBlock(blockA);
        blockTree.TryUpdateMainChain(blockA.Header, wereProcessed: true, preloadedBlocks: new[] { blockA });

        Block blockB = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 2 }).TestObject;
        blockTree.SuggestBlock(blockB);

        // Reorg to B with wereProcessed=false (sync path)
        blockTree.TryUpdateMainChain(blockB.Header, wereProcessed: false, preloadedBlocks: new[] { blockB });

        using (Assert.EnterMultipleScope())
        {
            // Canonical marker must be updated even without wereProcessed
            Assert.That(blockTree.FindBlock(1, BlockTreeLookupOptions.RequireCanonical)!.Hash, Is.EqualTo(blockB.Hash!), "B must be canonical at height 1 even when TryUpdateMainChain was called with wereProcessed=false");

            Assert.That(blockTree.IsMainChain(blockB.Header), Is.True, "B is canonical");
            Assert.That(blockTree.IsMainChain(blockA.Header), Is.False, "A is no longer canonical");
        }
    }

    [TestCase(1ul, false, TestName = "SingleDescendant")]
    [TestCase(3ul, false, TestName = "MultipleDescendants")]
    [TestCase(3ul, true, TestName = "MultipleDescendantsWithGap")]
    [MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_WhenBeaconSyncMarksThenReorgsToSibling_ClearsStaleMarkers(ulong descendantCount, bool simulateGap)
    {
        // Beacon sync marks N descendants canonical (wereProcessed=false, Head stays stale at H=1).
        // FCU reorgs to sibling at the same height. All stale markers must be cleared.
        // When simulateGap=true, a concurrent MoveToMain clears one intermediate marker,
        // creating a gap that the bounded scan must handle.
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis(forceUpdateHead: true);

        Block headBlock = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData([0xAA]).TestObject;
        blockTree.SuggestBlock(headBlock);

        Block[] descendants = BuildAndSuggestChain(blockTree, headBlock, (int)descendantCount);

        // FCU sets Head to headBlock at H=1
        blockTree.TryUpdateMainChain(headBlock.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { headBlock });
        Assert.That(blockTree.Head!.Hash, Is.EqualTo(headBlock.Hash!));

        // Beacon sync: mark descendants canonical without advancing Head
        foreach (Block d in descendants)
        {
            blockTree.TryUpdateMainChain(d.Header, wereProcessed: false, preloadedBlocks: new[] { d });
        }

        Assert.That(blockTree.Head!.Number, Is.EqualTo(1), "Head must stay at H=1 — wereProcessed=false");
        foreach (Block d in descendants)
        {
            Assert.That(blockTree.IsMainChain(d.Header), Is.True, $"precondition: block at H={d.Number} canonical via beacon sync");
        }

        if (simulateGap && descendantCount >= 3)
        {
            // Simulate race: concurrent MoveToMain clears middle marker, creating a gap
            ChainLevelInfo? gapLevel = blockTree.FindLevel(descendants[1].Number);
            gapLevel!.HasBlockOnMainChain = false;
            Assert.That(blockTree.IsMainChain(descendants[1].Header), Is.False, "precondition: gap exists");
        }

        // FCU reorg to sibling at H=1
        Block sibling = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 0xBB }).TestObject;
        blockTree.SuggestBlock(sibling);
        blockTree.TryUpdateMainChain(sibling.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { sibling });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(sibling.Hash!));
            Assert.That(blockTree.IsMainChain(sibling.Header), Is.True, "sibling must be canonical");
        }
        foreach (Block d in descendants)
        {
            Assert.That(blockTree.IsMainChain(d.Header), Is.False, $"block at H={d.Number} must be de-canonicalized after reorg");
        }

        // FindCanonicalBlockInfo must return null for all orphaned heights
        for (ulong h = 2; h <= descendantCount + 1; h++)
        {
            Assert.That(blockTree.FindCanonicalBlockInfo(h), Is.Null, $"H={h} must return null — orphaned after reorg");
        }

        // Canonical lookup at H=1 must return sibling
        BlockInfo? infoAt1 = blockTree.FindCanonicalBlockInfo(1ul);
        Assert.That(infoAt1, Is.Not.Null);
        Assert.That(infoAt1!.BlockHash, Is.EqualTo(sibling.Hash!), "H=1 must return sibling's hash");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_WhenFcuToAncestorWithStaleBeaconSyncedDescendants_ClearsAll()
    {
        // ePBS scenario: FCU can reorg to an ancestor (not just a sibling at the same height).
        // If head is stale because beacon sync marked descendants canonical without updating Head,
        // a subsequent FCU to an ancestor must clear ALL canonical markers above the ancestor —
        // including beacon-synced blocks above the stale head that the IF branch cannot reach.
        //
        // Scenario:
        //   genesis → b1(H=1) → b2(H=2) → b3(H=3) → b4(H=4)
        //
        //   TryUpdateMainChain([b1], wereProcessed: true)   — FCU(b1): head = b1 at H=1.
        //   TryUpdateMainChain([b2], wereProcessed: false)  — beacon sync: b2 canonical, head stays at b1.
        //   TryUpdateMainChain([b3], wereProcessed: false)  — beacon sync: b3 canonical, head stays at b1.
        //   TryUpdateMainChain([b4], wereProcessed: false)  — beacon sync: b4 canonical, head stays at b1.
        //   TryUpdateMainChain([genesis], wereProcessed: true) — ePBS FCU to ancestor at H=0:
        //     previousHeadNumber(1) > lastNumber(0) → IF branch clears H=1 only.
        //     b2, b3, b4 are NOT cleared — they are above the stale head and invisible to the IF branch.
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis();

        Block[] chain = BuildAndSuggestChain(blockTree, genesis, 4);

        // FCU(b1): head = b1 at H=1.
        blockTree.TryUpdateMainChain(chain[0].Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { chain[0] });

        // Beacon sync: b2, b3, b4 marked canonical without updating Head.
        for (int i = 1; i < chain.Length; i++)
        {
            blockTree.TryUpdateMainChain(chain[i].Header, wereProcessed: false, preloadedBlocks: new[] { chain[i] });
        }

        // Preconditions: head stale at b1, b2-b4 canonical via beacon sync.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(chain[0].Hash!), "precondition: head stale at b1");
            Assert.That(blockTree.FindBlock(chain[1].Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Not.Null, "precondition: b2 beacon-synced canonical");
            Assert.That(blockTree.FindBlock(chain[3].Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Not.Null, "precondition: b4 beacon-synced canonical");
        }

        // ePBS FCU to ancestor: reorg back to genesis at H=0.
        blockTree.TryUpdateMainChain(genesis.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { genesis });

        Assert.That(blockTree.FindBlock(genesis.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Not.Null, "genesis must be canonical");
        foreach (Block b in chain)
        {
            Assert.That(blockTree.FindBlock(b.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Null, $"b{b.Number} must be de-canonicalized");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_WhenHeadRewinds_RaisesBlockRemovedFromMainForEachLevelAbove()
    {
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis();
        Block[] chain = BuildAndSuggestChain(blockTree, genesis, 4);
        blockTree.TryUpdateMainChain(chain[3].Header, wereProcessed: true, forceUpdateHeadBlock: true);

        List<(Hash256?, bool Added)> events = [];
        blockTree.BlockRemovedFromMain += (_, e) => events.Add((e.Header.Hash, false));
        blockTree.BlockAddedToMain += (_, e) => events.Add((e.Block.Hash, true));

        blockTree.TryUpdateMainChain(chain[0].Header, wereProcessed: true, forceUpdateHeadBlock: true);

        Assert.That(events, Is.EqualTo(new[] { (chain[3].Hash, false), (chain[2].Hash, false), (chain[1].Hash, false), (chain[0].Hash, true) }));
    }

    /// <summary>A head moved back to its parent is reported once, by its removal; the sibling that later takes its
    /// level replaces nothing, so subscribers must not rely on <see cref="BlockReplacementEventArgs.PreviousBlock"/> alone.</summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_WhenHeadMovesBackToParentThenSiblingAdded_ReportsOldHeadOnlyAsRemoved()
    {
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis();
        Block[] chain = BuildAndSuggestChain(blockTree, genesis, 2);
        blockTree.TryUpdateMainChain(chain[1].Header, wereProcessed: true, forceUpdateHeadBlock: true);
        Block sibling = Build.A.Block.WithParent(chain[0]).WithExtraData([1]).TestObject;
        blockTree.SuggestBlock(sibling);

        List<(Hash256?, Hash256? Previous, bool Added)> events = [];
        blockTree.BlockRemovedFromMain += (_, e) => events.Add((e.Header.Hash, null, false));
        blockTree.BlockAddedToMain += (_, e) => events.Add((e.Block.Hash, e.PreviousBlock?.Hash, true));

        blockTree.TryUpdateMainChain(chain[0].Header, wereProcessed: true, forceUpdateHeadBlock: true);
        blockTree.TryUpdateMainChain(sibling.Header, wereProcessed: true, forceUpdateHeadBlock: true);

        Assert.That(events, Is.EqualTo(new[] { (chain[1].Hash, (Hash256?)null, false), (chain[0].Hash, null, true), (sibling.Hash, null, true) }));
    }

    [TestCase(new[] { "a1", "b1" }, 1L, TestName = "SiblingReplacesHead")]
    [TestCase(new[] { "a1", "genesis", "b1" }, 1L, TestName = "HeadMovesBackToParentThenSibling")]
    [TestCase(new[] { "a1", "a2" }, 0L, TestName = "HeadExtended")]
    [TestCase(new[] { "a2", "b1" }, 1L, TestName = "DeeperHeadReplacedByLowerSibling")]
    [NonParallelizable, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_counts_a_reorganization_each_time_the_head_stops_being_canonical(string[] forkChoices, long expectedReorganizations)
    {
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis(forceUpdateHead: true);
        Block a1 = Build.A.Block.WithParent(genesis).WithExtraData([0xA]).TestObject;
        Block a2 = Build.A.Block.WithParent(a1).TestObject;
        Block b1 = Build.A.Block.WithParent(genesis).WithExtraData([0xB]).TestObject;
        Dictionary<string, Block> blocks = new() { ["genesis"] = genesis, ["a1"] = a1, ["a2"] = a2, ["b1"] = b1 };
        foreach (Block block in new[] { a1, a2, b1 }) blockTree.SuggestBlock(block);

        long reorganizationsBefore = Metrics.Reorganizations;
        foreach (string forkChoice in forkChoices)
            blockTree.TryUpdateMainChain(blocks[forkChoice].Header, wereProcessed: true, forceUpdateHeadBlock: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(blocks[forkChoices[^1]].Hash));
            Assert.That(Metrics.Reorganizations - reorganizationsBefore, Is.EqualTo(expectedReorganizations));
        }
    }

    [Test, NonParallelizable, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_does_not_count_loading_genesis_into_an_empty_tree_as_a_reorganization()
    {
        BlockTree blockTree = BuildBlockTree();
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        blockTree.SuggestBlock(genesis);

        long reorganizationsBefore = Metrics.Reorganizations;
        blockTree.TryUpdateMainChain(genesis.Header, wereProcessed: true, preloadedBlocks: new[] { genesis });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(genesis.Hash));
            Assert.That(Metrics.Reorganizations - reorganizationsBefore, Is.Zero);
        }
    }

    [Test, NonParallelizable, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_does_not_count_a_sibling_made_canonical_while_the_head_stays()
    {
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis(forceUpdateHead: true);
        Block a1 = Build.A.Block.WithParent(genesis).WithExtraData([0xA]).TestObject;
        Block b1 = Build.A.Block.WithParent(genesis).WithExtraData([0xB]).TestObject;
        blockTree.SuggestBlock(a1);
        blockTree.SuggestBlock(b1);
        blockTree.TryUpdateMainChain(a1.Header, wereProcessed: true, forceUpdateHeadBlock: true);

        long reorganizationsBefore = Metrics.Reorganizations;
        // BlockDownloader marks downloaded blocks canonical before they are processed.
        blockTree.TryUpdateMainChain(b1.Header, wereProcessed: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.IsMainChain(b1.Header), Is.True);
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(a1.Hash));
            Assert.That(Metrics.Reorganizations - reorganizationsBefore, Is.Zero);
        }
    }

    [TestCase(1, TestName = "SingleStaleLevel")]
    [TestCase(3, TestName = "MultipleStaleLevel")]
    [MaxTime(Timeout.MaxTestTime)]
    public void HealCanonicalChain_WhenStaleLevelsAboveHead_ClearsAll(int staleLevelCount)
    {
        // Sync (wereProcessed=false) marks N levels above head canonical without updating Head.
        // HealCanonicalChain must scan upward and clear all stale markers.
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis();

        Block head = Build.A.Block.WithNumber(1).WithParent(genesis).TestObject;
        blockTree.SuggestBlock(head);

        Block[] descendants = BuildAndSuggestChain(blockTree, head, staleLevelCount);

        // FCU: head at H=1
        blockTree.TryUpdateMainChain(head.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { head });

        // Sync marks descendants canonical without updating Head
        foreach (Block d in descendants)
        {
            blockTree.TryUpdateMainChain(d.Header, wereProcessed: false, preloadedBlocks: new[] { d });
        }

        blockTree.HealCanonicalChain(head.Hash!, maxBlockDepth: 10);

        foreach (Block d in descendants)
        {
            Assert.That(blockTree.FindBlock(d.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Null, $"H={d.Number} stale marker must be cleared");
        }

        Assert.That(blockTree.FindBlock(head.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Not.Null, "head must remain canonical");
    }

    private BlockTree BuildRewindTree(ILogManager? logManager = null)
    {
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new TestNethermindModule(Frontier.Instance));
        if (logManager is not null) builder.AddSingleton(logManager);
        _rewindContainer = builder.Build();
        return (BlockTree)_rewindContainer.Resolve<IBlockTree>();
    }

    private (BlockTree blockTree, Block genesis) BuildRewindTreeWithGenesis()
    {
        BlockTree blockTree = BuildRewindTree();
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        blockTree.SuggestBlock(genesis);
        blockTree.TryUpdateMainChain(genesis.Header, wereProcessed: true, forceUpdateHeadBlock: true, genesis);
        return (blockTree, genesis);
    }

    [Test]
    public void TryRewindHead_StatelessTree_is_unsupported()
    {
        IBlockTree blockTree = new StatelessBlockTree([]);
        Assert.That(() => blockTree.TryRewindHead(TestItem.KeccakA), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void TryRewindHead_missing_parent_releases_the_mutation_window()
    {
        (BlockTree tree, Block[] chain) = BuildCanonicalChain(3);
        _rewindContainer!.Resolve<Nethermind.Blockchain.Headers.IHeaderStore>().Delete(chain[0].Hash!);
        Assert.That(tree.TryRewindHead(chain[1].Hash!), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.CanAcceptNewBlocks, Is.True);
            Assert.That(tree.Head!.Hash, Is.EqualTo(chain[^1].Hash));
        }
        Assert.That(tree.TryRewindHead(chain[^1].Hash!), Is.True);
    }

    [Test]
    public void BlockTreeOverlay_rewinds_only_the_overlay()
    {
        (BlockTree baseTree, Block[] baseChain) = BuildCanonicalChain(3);
        using IContainer overlayContainer = new ContainerBuilder().AddModule(new TestNethermindModule(Frontier.Instance)).Build();
        BlockTree overlayTree = (BlockTree)overlayContainer.Resolve<IBlockTree>();
        Block genesis = baseTree.FindBlock(0, BlockTreeLookupOptions.None)!;
        overlayTree.SuggestBlock(genesis);
        Assert.That(overlayTree.TryUpdateMainChain(genesis.Header, true, true, genesis), Is.True);
        Block[] overlayChain = baseChain;
        foreach (Block block in overlayChain)
        {
            overlayTree.SuggestBlock(block);
            Assert.That(overlayTree.TryUpdateMainChain(block.Header, true, true, block), Is.True);
        }
        BlockTreeOverlay overlay = new(baseTree.AsReadOnly(), overlayTree);
        Assert.That(overlay.TryRewindHead(overlayChain[0].Hash!), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(overlayTree.Head!.Hash, Is.EqualTo(overlayChain[0].Hash));
            Assert.That(baseTree.Head!.Hash, Is.EqualTo(baseChain[^1].Hash));
        }
    }

    private (BlockTree blockTree, Block[] chain) BuildCanonicalChain(int length)
    {
        (BlockTree blockTree, Block genesis) = BuildRewindTreeWithGenesis();
        Block[] chain = BuildAndSuggestChain(blockTree, genesis, length);
        blockTree.TryUpdateMainChain(chain[^1].Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: chain);
        Assert.That(blockTree.Head!.Hash, Is.EqualTo(chain[^1].Hash!), "precondition: head sits on the tip");
        return (blockTree, chain);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryRewindHead_MovesTheHeadBackAndDeCanonicalizesTheBlocksAbove([Values(0UL, 2UL)] ulong targetNumber)
    {
        (BlockTree blockTree, Block[] chain) = BuildCanonicalChain(5);

        Block target = blockTree.FindBlock(targetNumber, BlockTreeLookupOptions.None)!;
        Assert.That(blockTree.TryRewindHead(target.Hash!), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(target.Hash!));
            foreach (Block above in chain.Where(block => block.Number > targetNumber))
            {
                Assert.That(blockTree.IsMainChain(above.Header), Is.False, $"H={above.Number} must lose its canonical marker");
                Assert.That(blockTree.FindCanonicalBlockInfo(above.Number), Is.Null, $"H={above.Number} must have no canonical block");
            }

            Assert.That(blockTree.BestSuggestedHeader!.Hash, Is.EqualTo(target.Hash!));
            Assert.That(blockTree.BestSuggestedBody!.Hash, Is.EqualTo(target.Hash!));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryRewindHead_KeepsTheBlocksAboveSoTheMoveCanBeUndone()
    {
        (BlockTree blockTree, Block[] chain) = BuildCanonicalChain(5);

#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(blockTree.TryRewindHead(chain[1].Hash!), Is.True);
#pragma warning restore NUnit2045
        Assert.That(blockTree.Head!.Hash, Is.EqualTo(chain[1].Hash!), "precondition: the head actually moved");
        foreach (Block above in chain[2..])
        {
            Assert.That(blockTree.FindBlock(above.Hash!, BlockTreeLookupOptions.None), Is.Not.Null, $"H={above.Number} body must survive the rewind");
        }

        blockTree.TryUpdateMainChain(chain[^1].Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: chain);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(chain[^1].Hash!));
            foreach (Block above in chain[2..])
            {
                Assert.That(blockTree.IsMainChain(above.Header), Is.True, $"H={above.Number} must be canonical again");
            }
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryRewindHead_AnnouncesTheNewHead()
    {
        (BlockTree blockTree, Block[] chain) = BuildCanonicalChain(5);
        List<Hash256> announced = [];
        blockTree.NewHeadBlock += (_, e) => announced.Add(e.Block.Hash!);

#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(blockTree.TryRewindHead(chain[1].Hash!), Is.True);
#pragma warning restore NUnit2045

        Assert.That(announced, Is.EqualTo(new[] { chain[1].Hash! }));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryRewindHead_AtTheCurrentHead_ResetsSuggestionsAndStaysSilent([Values] bool suggestionsAhead)
    {
        (BlockTree blockTree, Block[] chain) = BuildCanonicalChain(3);
        Block[] ahead = suggestionsAhead ? BuildAndSuggestChain(blockTree, chain[^1], 2) : [];
        foreach (Block block in ahead)
        {
            blockTree.TryUpdateMainChain(block.Header, wereProcessed: false, preloadedBlocks: new[] { block });
        }
        int announced = 0;
        blockTree.NewHeadBlock += (_, _) => announced++;

        Assert.That(blockTree.TryRewindHead(chain[^1].Hash!), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(chain[^1].Hash!));
            Assert.That(announced, Is.Zero);
            Assert.That(blockTree.BestSuggestedHeader!.Hash, Is.EqualTo(chain[^1].Hash));
            Assert.That(blockTree.BestSuggestedBody!.Hash, Is.EqualTo(chain[^1].Hash));
            foreach (Block block in ahead)
            {
                Assert.That(blockTree.FindCanonicalBlockInfo(block.Number), Is.Null);
            }
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryRewindHead_RefusesACanonicalBlockWhenThereIsNoHead()
    {
        TestLogger logger = new();
        BlockTree blockTree = BuildRewindTree(new OneLoggerLogManager(new(logger)));
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        blockTree.SuggestBlock(genesis);
        Block block = Build.A.Block.WithNumber(1).WithParent(genesis).TestObject;
        blockTree.SuggestBlock(block);
        blockTree.TryUpdateMainChain(block.Header, wereProcessed: false, preloadedBlocks: new[] { block });

#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(blockTree.Head, Is.Null, "precondition: nothing has been processed into a head");
#pragma warning restore NUnit2045
        Assert.That(blockTree.IsMainChain(block.Header), Is.True, "precondition: the target is canonical");

        Assert.That(blockTree.TryRewindHead(block.Hash!), Is.False);
        Assert.That(logger.LogList, Does.Contain($"Cannot rewind the head to {block.ToString(Block.Format.Short)} - there is no current head."));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryRewindHead_RefusesAnUnknownBlock()
    {
        (BlockTree blockTree, Block[] chain) = BuildCanonicalChain(3);

        bool rewound = blockTree.TryRewindHead(TestItem.KeccakA);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rewound, Is.False);
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(chain[^1].Hash!));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryRewindHead_RefusesACanonicalBlockAboveTheHead()
    {
        (BlockTree blockTree, Block genesis) = BuildRewindTreeWithGenesis();
        Block[] chain = BuildAndSuggestChain(blockTree, genesis, 3);
        blockTree.TryUpdateMainChain(chain[0].Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { chain[0] });
        foreach (Block above in chain[1..])
        {
            blockTree.TryUpdateMainChain(above.Header, wereProcessed: false, preloadedBlocks: new[] { above });
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(chain[0].Hash!), "precondition: the head stays behind");
            Assert.That(blockTree.IsMainChain(chain[^1].Header), Is.True, "precondition: the target is canonical");
        }

        bool rewound = blockTree.TryRewindHead(chain[^1].Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rewound, Is.False);
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(chain[0].Hash!));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryRewindHead_LetsTheReplacementBranchBecomeBestSuggested()
    {
        (BlockTree blockTree, Block[] chain) = BuildCanonicalChain(5);
        Assert.That(blockTree.TryRewindHead(chain[0].Hash!), Is.True);

        Block replacement = Build.A.Block.WithNumber(2).WithParent(chain[0]).WithExtraData([0xDD]).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.SuggestBlock(replacement), Is.EqualTo(AddBlockResult.Added));

            Assert.That(blockTree.FindBestSuggestedHeader()!.Hash, Is.EqualTo(replacement.Hash!));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryRewindHead_LeavesTheTreeAcceptingNewBlocks()
    {
        (BlockTree blockTree, Block[] chain) = BuildCanonicalChain(3);
        Assert.That(blockTree.TryRewindHead(chain[0].Hash!), Is.True);

        Block next = Build.A.Block.WithNumber(2).WithParent(chain[0]).WithExtraData([0xCC]).TestObject;
        Assert.That(blockTree.SuggestBlock(next), Is.EqualTo(AddBlockResult.Added));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryRewindHead_RefusesABlockOffTheMainChain([Values(2UL, 3UL)] ulong targetNumber)
    {
        (BlockTree blockTree, Block[] chain) = BuildCanonicalChain(3);
        Block parent = blockTree.FindBlock(targetNumber - 1, BlockTreeLookupOptions.None)!;
        Block sibling = Build.A.Block.WithParent(parent).WithExtraData([0xBB]).TestObject;
        blockTree.SuggestBlock(sibling);

        bool rewound = blockTree.TryRewindHead(sibling.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rewound, Is.False);
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(chain[^1].Hash!));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ClearStaleMarkersAbove_DoesNotScanPastBestKnownNumber()
    {
        // Regression: scan must cap at Max(BestKnownNumber, BestKnownBeaconNumber) so a corrupted
        // DB cannot drive an unbounded loop. A stray marker far above must survive the heal.
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis();

        Block head = Build.A.Block.WithNumber(1).WithParent(genesis).TestObject;
        blockTree.SuggestBlock(head);
        blockTree.TryUpdateMainChain(head.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { head });

        const long strayHeight = 1_000_000L;
        ChainLevelInfoRepository repo = new(_blocksInfosDb);
        ChainLevelInfo strayLevel = new(true, [new BlockInfo(TestItem.KeccakA, UInt256.One)]);
        repo.PersistLevel(strayHeight, strayLevel);

        blockTree.HealCanonicalChain(head.Hash!, maxBlockDepth: 10);

        ChainLevelInfo? afterHeal = new ChainLevelInfoRepository(_blocksInfosDb).LoadLevel(strayHeight);
        Assert.That(afterHeal, Is.Not.Null, "stray level must remain in DB — bounded scan must not reach it");
        Assert.That(afterHeal!.HasBlockOnMainChain, Is.True, "scan must not have cleared markers beyond BestKnownNumber");
    }

    public enum LevelsAboveHeadScenario
    {
        Rewind,
        ShorterForkReorg,
        BeaconSyncCatchUp
    }

    private static (BlockTreeBuilder Builder, BlockTree Tree, Block Genesis, Block[] Chain) BuildPostMergeTreeWithCanonicalPrefix(
        BatchReadMemDb blockInfoDb, int prefixLength)
    {
        BlockTreeBuilder builder = Build.A.BlockTree(PostMergeSpecProvider())
            .WithBlockInfoDb(blockInfoDb)
            .WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block genesis = Build.A.Block.WithNumber(0).WithDifficulty(0).TestObject;
        tree.SuggestBlock(genesis);
        tree.TryUpdateMainChain(genesis.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [genesis]);

        Block[] chain = BuildAndSuggestChain(tree, genesis, prefixLength);
        if (chain.Length > 0)
        {
            tree.TryUpdateMainChain(chain[^1].Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: chain);
        }

        return (builder, tree, genesis, chain);
    }

    private static BlockHeader[] BuildBeaconHeaders(BlockHeader parent, int count)
    {
        BlockHeader[] headers = new BlockHeader[count];
        BlockHeader previous = parent;
        for (int i = 0; i < count; i++)
        {
            previous = Build.A.BlockHeader
                .WithNumber(previous.Number + 1)
                .WithParent(previous)
                .WithDifficulty(0)
                .TestObject;
            headers[i] = previous;
        }

        return headers;
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_ForcedHeadUpdatesAfterRewindReorgOrBeaconSync_SkipScanningLevelsAboveHead(
        [Values] LevelsAboveHeadScenario scenario)
    {
        const int headHeight = 5;
        const int levelsAboveHead = 64;
        const int catchUpSteps = 5;

        BatchReadMemDb blockInfoDb = new();
        int initialLength = scenario == LevelsAboveHeadScenario.BeaconSyncCatchUp ? headHeight : headHeight + levelsAboveHead;
        (BlockTreeBuilder builder, BlockTree tree, Block genesis, Block[] initialChain) = BuildPostMergeTreeWithCanonicalPrefix(blockInfoDb, initialLength);

        Block parentForCatchUp;
        if (scenario == LevelsAboveHeadScenario.BeaconSyncCatchUp)
        {
            parentForCatchUp = initialChain[^1];
            tree.BulkInsertHeader(BuildBeaconHeaders(parentForCatchUp.Header, levelsAboveHead), BlockTreeInsertHeaderOptions.BeaconHeaderInsert);
        }
        else if (scenario == LevelsAboveHeadScenario.Rewind)
        {
            Assert.That(tree.TryRewindHead(initialChain[headHeight - 1].Hash!), Is.True);
            parentForCatchUp = initialChain[headHeight - 1];
        }
        else
        {
            Block[] shorterFork = new Block[headHeight];
            Block parent = genesis;
            for (int i = 0; i < headHeight; i++)
            {
                shorterFork[i] = Build.A.Block
                    .WithNumber((ulong)(i + 1))
                    .WithParent(parent)
                    .WithExtraData([0xBB])
                    .TestObject;
                tree.SuggestBlock(shorterFork[i]);
                parent = shorterFork[i];
            }

            Assert.That(tree.TryUpdateMainChain(shorterFork[^1].Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: shorterFork), Is.True);
            parentForCatchUp = shorterFork[^1];
        }

        Assert.That(Math.Max(tree.BestKnownNumber, tree.BestKnownBeaconNumber), Is.EqualTo((ulong)(headHeight + levelsAboveHead)), "precondition: levels exist above head");

        ((IClearableCache)builder.ChainLevelInfoRepository).ClearCache();

        long readsBefore = blockInfoDb.ReadsCount;
        int batchReadsBefore = blockInfoDb.BatchReads;

        Block current = parentForCatchUp;
        for (int i = 0; i < catchUpSteps; i++)
        {
            current = Build.A.Block
                .WithNumber(current.Number + 1)
                .WithParent(current)
                .WithExtraData([0xCC])
                .TestObject;
            tree.SuggestBlock(current);
            Assert.That(tree.TryUpdateMainChain(current.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [current]), Is.True);
        }

        long readsDuringCatchUp = blockInfoDb.ReadsCount - readsBefore;
        int batchReadsDuringCatchUp = blockInfoDb.BatchReads - batchReadsBefore;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.Head!.Hash, Is.EqualTo(current.Hash));
            Assert.That(batchReadsDuringCatchUp, Is.Zero, "steady-state forced FCUs must not run upward scans");
            // Each SuggestBlock reads at most its own level when evicted/uncached, never all levels above head.
            Assert.That(readsDuringCatchUp, Is.LessThanOrEqualTo(catchUpSteps * 2), "must not rescan remaining levels above head on each FCU");
            Assert.That(tree.FindCanonicalBlockInfo((ulong)(headHeight + levelsAboveHead)), Is.Null, "highest level above head must remain non-canonical");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ClearStaleMarkersAbove_AfterRestartWithLevelsAboveHead_SweepsOnceInBatchesWithoutPollutingCache()
    {
        const int headHeight = 16;
        const int levelsAboveHead = 600; // Exceeds the 512-entry ChainLevelInfoRepository cache.

        BatchReadMemDb blockInfoDb = new();
        (BlockTreeBuilder builder, _, _, Block[] canonicalPrefix) = BuildPostMergeTreeWithCanonicalPrefix(blockInfoDb, headHeight);

        ChainLevelInfoRepository seedRepo = new(blockInfoDb);
        ulong firstStaleHeight = (ulong)(headHeight + 10);
        ulong lastStaleHeight = (ulong)(headHeight + levelsAboveHead);
        for (ulong number = (ulong)(headHeight + 1); number <= lastStaleHeight; number++)
        {
            bool staleCanonical = number == firstStaleHeight || number == lastStaleHeight;
            seedRepo.PersistLevel(number, new ChainLevelInfo(staleCanonical, new BlockInfo(TestItem.KeccakA, UInt256.Zero)));
        }

        // Simulate restart: new BlockTree with fresh cache initializes _highestCanonicalLevel to Max(BestKnownNumber, BestKnownBeaconNumber).
        BlockTree reloaded = Build.A.BlockTree(PostMergeSpecProvider())
            .WithDatabaseFrom(builder)
            .WithoutSettingHead
            .TestObject;

        // Warm recent levels around head in the repository cache.
        for (ulong number = 0; number <= (ulong)headHeight; number++)
        {
            Assert.That(reloaded.FindLevel(number), Is.Not.Null);
        }

        Block next1 = Build.A.Block.WithNumber((ulong)(headHeight + 1)).WithParent(canonicalPrefix[^1]).WithExtraData([0x11]).TestObject;
        reloaded.SuggestBlock(next1);

        int batchReadsBeforeFirstFcu = blockInfoDb.BatchReads;
        Assert.That(reloaded.TryUpdateMainChain(next1.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [next1]), Is.True);
        int batchReadsDuringFirstFcu = blockInfoDb.BatchReads - batchReadsBeforeFirstFcu;

        // Verify the 600-level sweep did not evict the cached head window.
        long readsBeforeCacheCheck = blockInfoDb.ReadsCount;
        for (ulong number = 0; number < (ulong)headHeight; number++)
        {
            Assert.That(reloaded.FindLevel(number), Is.Not.Null);
        }
        long cacheCheckReads = blockInfoDb.ReadsCount - readsBeforeCacheCheck;

        // Second FCU after the clean sweep must do zero upward scan reads.
        Block next2 = Build.A.Block.WithNumber((ulong)(headHeight + 2)).WithParent(next1).WithExtraData([0x22]).TestObject;
        reloaded.SuggestBlock(next2);
        int batchReadsBeforeSecondFcu = blockInfoDb.BatchReads;
        long readsBeforeSecondFcu = blockInfoDb.ReadsCount;
        Assert.That(reloaded.TryUpdateMainChain(next2.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [next2]), Is.True);
        int batchReadsDuringSecondFcu = blockInfoDb.BatchReads - batchReadsBeforeSecondFcu;
        long readsDuringSecondFcu = blockInfoDb.ReadsCount - readsBeforeSecondFcu;

        ChainLevelInfoRepository verifier = new(blockInfoDb);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(batchReadsDuringFirstFcu, Is.GreaterThan(0).And.LessThan(16), "first startup sweep must use chunked batched reads");
            Assert.That(cacheCheckReads, Is.Zero, "batched sweep must not pollute the level cache");
            Assert.That(batchReadsDuringSecondFcu, Is.Zero, "high-water mark must clamp after a clean sweep");
            Assert.That(readsDuringSecondFcu, Is.Zero, "subsequent FCU must do zero DB reads");
            Assert.That(verifier.LoadLevel(firstStaleHeight)!.HasBlockOnMainChain, Is.False, "stale marker near head must be cleared");
            Assert.That(verifier.LoadLevel(lastStaleHeight)!.HasBlockOnMainChain, Is.False, "stale marker at tip must be cleared");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void HealCanonicalChain_BypassesHighWaterMarkAndUsesBatchedReadsWithoutPollutingCache()
    {
        const int headHeight = 16;
        const int levelsAboveHead = 600; // Exceeds the 512-entry ChainLevelInfoRepository cache.

        BatchReadMemDb blockInfoDb = new();
        (BlockTreeBuilder builder, BlockTree tree, _, Block[] canonicalPrefix) = BuildPostMergeTreeWithCanonicalPrefix(blockInfoDb, headHeight);

        // Insert beacon headers with NotOnMainChain so _highestCanonicalLevel stays at headHeight while BestKnownBeaconNumber advances.
        BlockHeader[] beaconHeaders = BuildBeaconHeaders(canonicalPrefix[^1].Header, levelsAboveHead);
        tree.BulkInsertHeader(beaconHeaders, BlockTreeInsertHeaderOptions.BeaconHeaderInsert);

        // Simulate external/corrupt canonical marker above _highestCanonicalLevel and drop any cached copy of it.
        ulong corruptedHeight = (ulong)(headHeight + levelsAboveHead - 5);
        new ChainLevelInfoRepository(blockInfoDb).PersistLevel(
            corruptedHeight,
            new ChainLevelInfo(true, new BlockInfo(beaconHeaders[^6].Hash!, UInt256.Zero)));
        ((IClearableCache)builder.ChainLevelInfoRepository).ClearCache();

        // Warm recent levels around head in the repository cache.
        for (ulong number = 0; number <= (ulong)headHeight; number++)
        {
            Assert.That(tree.FindLevel(number), Is.Not.Null);
        }

        int batchReadsBefore = blockInfoDb.BatchReads;
        tree.HealCanonicalChain(canonicalPrefix[^1].Hash!, maxBlockDepth: 5);
        int batchReadsDuringHeal = blockInfoDb.BatchReads - batchReadsBefore;

        long readsBeforeCacheCheck = blockInfoDb.ReadsCount;
        for (ulong number = 0; number < (ulong)headHeight; number++)
        {
            Assert.That(tree.FindLevel(number), Is.Not.Null);
        }
        long cacheCheckReads = blockInfoDb.ReadsCount - readsBeforeCacheCheck;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(batchReadsDuringHeal, Is.GreaterThan(0).And.LessThan(16), "explicit heal must use chunked batched reads");
            Assert.That(cacheCheckReads, Is.Zero, "explicit heal must not pollute the level cache");
            Assert.That(new ChainLevelInfoRepository(blockInfoDb).LoadLevel(corruptedHeight)!.HasBlockOnMainChain, Is.False, "explicit heal must bypass high-water mark and clear corrupted marker");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ClearStaleMarkersAbove_WhenGapStopsSweepEarly_DoesNotPrematurelyClampHighWaterMark()
    {
        BatchReadMemDb blockInfoDb = new();
        (BlockTreeBuilder builder, BlockTree tree, Block genesis, _) = BuildPostMergeTreeWithCanonicalPrefix(blockInfoDb, prefixLength: 1);

        // Leave level 2 missing (gap), and insert canonical headers at levels 3 and 4 via BulkInsertHeader.
        BlockHeader isolated3 = Build.A.BlockHeader.WithNumber(3).WithDifficulty(0).TestObject;
        BlockHeader isolated4 = Build.A.BlockHeader.WithNumber(4).WithParent(isolated3).WithDifficulty(0).TestObject;
        tree.BulkInsertHeader([isolated3, isolated4], BlockTreeInsertHeaderOptions.None);

        // First forced FCU at height 1 hits the missing level 2 and must stop early without clamping _highestCanonicalLevel.
        Block block1B = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData([0xBB]).TestObject;
        tree.SuggestBlock(block1B);
        Assert.That(tree.TryUpdateMainChain(block1B.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [block1B]), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.IsMainChain(isolated3), Is.True, "isolated marker beyond gap survives the stopped sweep");
            Assert.That(tree.IsMainChain(isolated4), Is.True, "isolated marker beyond gap survives the stopped sweep");
        }

        // Fill the gap at level 2 and advance head via FCU: sweep must now reach and clear levels 3 and 4, then clamp.
        Block block2B = Build.A.Block.WithNumber(2).WithParent(block1B).WithExtraData([0xBB]).TestObject;
        tree.SuggestBlock(block2B);
        Assert.That(tree.TryUpdateMainChain(block2B.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [block2B]), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.IsMainChain(isolated3), Is.False, "marker above filled gap must be cleared");
            Assert.That(tree.IsMainChain(isolated4), Is.False, "marker above filled gap must be cleared");
        }

        // Once the sweep completes cleanly, the next FCU must skip scanning even with a cold level cache.
        Block block3B = Build.A.Block.WithNumber(3).WithParent(block2B).WithExtraData([0xBB]).TestObject;
        tree.SuggestBlock(block3B);
        ((IClearableCache)builder.ChainLevelInfoRepository).ClearCache();
        int batchReadsBefore = blockInfoDb.BatchReads;
        bool updated = tree.TryUpdateMainChain(block3B.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [block3B]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated, Is.True);
            Assert.That(blockInfoDb.BatchReads - batchReadsBefore, Is.Zero, "clean sweep must clamp high-water mark");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void DeleteChainSlice_AcrossChunkBoundaries_ClearsSurvivingMarkersAndClampsHighWaterMark()
    {
        const int chainLength = 60;
        const ulong deleteStart = 20;
        const ulong deleteEnd = 25;

        BatchReadMemDb blockInfoDb = new();
        BlockTreeBuilder builder = Build.A.BlockTree(PostMergeSpecProvider())
            .WithBlockInfoDb(blockInfoDb)
            .OfChainLength(chainLength);
        BlockTree tree = builder.TestObject;

        // Make predecessor canonical explicitly false so newHead falls back to genesis and ClearStaleMarkersAbove scans both
        // before and after deletedRange across the 16-level initial chunk boundary.
        ChainLevelInfo predecessorLevel = tree.FindLevel(deleteStart - 1)!;
        builder.ChainLevelInfoRepository.PersistLevel(deleteStart - 1, new ChainLevelInfo(false, predecessorLevel.BlockInfos));

        int deleted = tree.DeleteChainSlice(deleteStart, deleteEnd);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleted, Is.EqualTo((int)(deleteEnd - deleteStart + 1)));
            Assert.That(tree.Head!.Number, Is.EqualTo(0UL));
            Assert.That(tree.FindCanonicalBlockInfo(1), Is.Null, "markers before deleted range must be cleared");
            Assert.That(tree.FindCanonicalBlockInfo(deleteStart - 2), Is.Null, "markers immediately before deleted range must be cleared");
            Assert.That(tree.FindCanonicalBlockInfo(deleteEnd + 1), Is.Null, "markers after deleted range must be cleared");
            Assert.That(tree.FindCanonicalBlockInfo((ulong)(chainLength - 1)), Is.Null, "markers at tip must be cleared");
        }

        // After a clean slice deletion, advancing from genesis must not rescan the cleared levels above head.
        Block next = Build.A.Block.WithNumber(1).WithParent(tree.Head!).WithExtraData([0xEE]).TestObject;
        tree.SuggestBlock(next);
        ((IClearableCache)builder.ChainLevelInfoRepository).ClearCache();
        int batchReadsBefore = blockInfoDb.BatchReads;
        bool updated = tree.TryUpdateMainChain(next.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [next]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated, Is.True);
            Assert.That(blockInfoDb.BatchReads - batchReadsBefore, Is.Zero, "clean DeleteChainSlice sweep must clamp high-water mark");
        }
    }

    public enum ClampGuardScenario
    {
        DeleteInvalidBlock,
        NonForcedShorterReorg,
        DeleteChainSliceBelowHighWater
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ClampGuards_WhenCanonicalMarkersExistAboveAffectedRange_PreserveHighWaterMark(
        [Values] ClampGuardScenario scenario)
    {
        BatchReadMemDb blockInfoDb = new();
        BlockTree tree = Build.A.BlockTree()
            .WithBlockInfoDb(blockInfoDb)
            .WithoutSettingHead
            .TestObject;

        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        tree.SuggestBlock(genesis);
        tree.TryUpdateMainChain(genesis.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [genesis]);

        int canonicalLength = scenario == ClampGuardScenario.DeleteChainSliceBelowHighWater ? 5 : 10;
        Block[] chain = BuildAndSuggestChain(tree, genesis, 10);
        tree.TryUpdateMainChain(chain[canonicalLength - 1].Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: chain[..canonicalLength]);

        BlockHeader[] headersAbove = BuildBeaconHeaders(chain[^1].Header, 5);
        tree.BulkInsertHeader(headersAbove, BlockTreeInsertHeaderOptions.None);
        Assert.That(tree.IsMainChain(headersAbove[^1]), Is.True, "precondition: level 15 is marked canonical");

        Block fcuHead;
        Block[] fcuBranch;
        if (scenario == ClampGuardScenario.DeleteInvalidBlock)
        {
            Block side5 = Build.A.Block.WithNumber(5).WithParent(chain[3]).WithExtraData([0xBB]).TestObject;
            tree.SuggestBlock(side5);
            tree.DeleteInvalidBlock(side5);

            fcuHead = Build.A.Block.WithNumber(11).WithParent(chain[^1]).WithExtraData([0xCC]).TestObject;
            tree.SuggestBlock(fcuHead);
            fcuBranch = [fcuHead];
        }
        else if (scenario == ClampGuardScenario.NonForcedShorterReorg)
        {
            Block block6B = Build.A.Block.WithNumber(6).WithParent(chain[4]).WithDifficulty(10_000_000).WithExtraData([0xBB]).TestObject;
            Block block7B = Build.A.Block.WithNumber(7).WithParent(block6B).WithDifficulty(10_000_000).WithExtraData([0xBB]).TestObject;
            tree.SuggestBlock(block6B);
            tree.SuggestBlock(block7B);
            Assert.That(tree.TryUpdateMainChain(block7B.Header, wereProcessed: true, forceUpdateHeadBlock: false, preloadedBlocks: [block6B, block7B]), Is.True);

            fcuHead = Build.A.Block.WithNumber(8).WithParent(block7B).WithDifficulty(10_000_000).WithExtraData([0xCC]).TestObject;
            tree.SuggestBlock(fcuHead);
            fcuBranch = [fcuHead];
        }
        else
        {
            Assert.That(tree.DeleteChainSlice(6, 10), Is.EqualTo(5));

            fcuBranch = new Block[5];
            Block parent = chain[4];
            for (int i = 0; i < fcuBranch.Length; i++)
            {
                parent = Build.A.Block.WithNumber(parent.Number + 1).WithParent(parent).WithExtraData([0xCC]).TestObject;
                tree.SuggestBlock(parent);
                fcuBranch[i] = parent;
            }

            fcuHead = fcuBranch[^1];
        }

        Assert.That(tree.TryUpdateMainChain(fcuHead.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: fcuBranch), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.Head!.Hash, Is.EqualTo(fcuHead.Hash));
            Assert.That(tree.IsMainChain(headersAbove[^1]), Is.False, "forced FCU must still sweep and clear level 15");
            Assert.That(tree.FindCanonicalBlockInfo(15), Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ClearStaleMarkersAbove_WhenInsertOverlapsSweep_OnlyCanonicalRaiseInvalidatesClamp([Values] bool setAsMain)
    {
        BatchReadMemDb blockInfoDb = new();
        ChainLevelInfoRepository innerRepo = new(blockInfoDb);
        InterceptingChainLevelInfoRepository repo = new(innerRepo);

        BlockTree tree = Build.A.BlockTree(PostMergeSpecProvider())
            .WithBlockInfoDb(blockInfoDb)
            .WithChainLevelInfoRepository(repo)
            .WithoutSettingHead
            .TestObject;

        Block genesis = Build.A.Block.WithNumber(0).WithDifficulty(0).TestObject;
        tree.SuggestBlock(genesis);
        tree.TryUpdateMainChain(genesis.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [genesis]);

        Block block1A = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData([0xAA]).TestObject;
        tree.SuggestBlock(block1A);
        tree.TryUpdateMainChain(block1A.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [block1A]);

        // Seed non-canonical levels 2..9 and a canonical marker at level 10 so _highestCanonicalLevel == 10.
        BlockHeader[] nonCanonicalAbove = BuildBeaconHeaders(block1A.Header, 8);
        tree.BulkInsertHeader(nonCanonicalAbove, BlockTreeInsertHeaderOptions.BeaconHeaderInsert);
        BlockHeader canonical10 = Build.A.BlockHeader
            .WithNumber(10)
            .WithParent(nonCanonicalAbove[^1])
            .WithDifficulty(0)
            .TestObject;
        tree.Insert(canonical10, BlockTreeInsertHeaderOptions.None);

        // Drop cache so MultiLoadLevel decodes fresh instances from DB before the overlapping Insert runs.
        ((IClearableCache)innerRepo).ClearCache();

        // For setAsMain=true, insert a canonical marker at level 5 (<= high-water mark 10) right after MultiLoadLevel
        // already read level 5 as non-canonical. For setAsMain=false, add a non-canonical sibling at already-canonical
        // level 1 to verify that persisting an existing canonical level without setting it canonical does not bump the generation.
        BlockHeader overlapping = setAsMain
            ? Build.A.BlockHeader
                .WithNumber(5)
                .WithParent(nonCanonicalAbove[2])
                .WithDifficulty(0)
                .WithExtraData([0x55])
                .TestObject
            : Build.A.BlockHeader
                .WithNumber(1)
                .WithParent(genesis.Header)
                .WithDifficulty(0)
                .WithExtraData([0x55])
                .TestObject;
        BlockTreeInsertHeaderOptions insertOptions = setAsMain
            ? BlockTreeInsertHeaderOptions.None
            : BlockTreeInsertHeaderOptions.NotOnMainChain;

        repo.OnAfterMultiLoadLevel = () => tree.Insert(overlapping, insertOptions);

        Block block1B = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData([0xBB]).TestObject;
        tree.SuggestBlock(block1B);
        Assert.That(tree.TryUpdateMainChain(block1B.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [block1B]), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.IsMainChain(canonical10), Is.False, "level 10 must be cleared by the first sweep");
            Assert.That(tree.IsMainChain(overlapping), Is.EqualTo(setAsMain), "overlapping canonical insert landed after MultiLoadLevel read level 5");
        }

        // A canonical raise must invalidate the first sweep's clamp so the next FCU sweeps and clears level 5;
        // a non-canonical insert must leave the clamp intact so the next FCU skips scanning immediately.
        Block block2B = Build.A.Block.WithNumber(2).WithParent(block1B).WithExtraData([0xBB]).TestObject;
        tree.SuggestBlock(block2B);
        int batchReadsBeforeSecondFcu = blockInfoDb.BatchReads;
        bool updated2 = tree.TryUpdateMainChain(block2B.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [block2B]);
        int batchReadsDuringSecondFcu = blockInfoDb.BatchReads - batchReadsBeforeSecondFcu;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated2, Is.True);
            Assert.That(tree.IsMainChain(overlapping), Is.False, "overlapping marker must not remain canonical");
            Assert.That(batchReadsDuringSecondFcu, setAsMain ? Is.GreaterThan(0) : Is.Zero,
                setAsMain ? "canonical raise must invalidate clamp" : "non-canonical insert must not invalidate clamp");
        }

        // After the clean sweep, subsequent FCUs must skip scanning in both cases.
        Block block3B = Build.A.Block.WithNumber(3).WithParent(block2B).WithExtraData([0xBB]).TestObject;
        tree.SuggestBlock(block3B);
        int batchReadsBeforeThirdFcu = blockInfoDb.BatchReads;
        bool updated3 = tree.TryUpdateMainChain(block3B.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [block3B]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated3, Is.True);
            Assert.That(blockInfoDb.BatchReads - batchReadsBeforeThirdFcu, Is.Zero, "clean sweep must clamp high-water mark");
        }
    }

    private sealed class InterceptingChainLevelInfoRepository(IChainLevelInfoRepository inner) : IChainLevelInfoRepository
    {
        public Action? OnAfterMultiLoadLevel { get; set; }

        public void Delete(ulong number, BatchWrite? batch = null) => inner.Delete(number, batch);

        public void PersistLevel(ulong number, ChainLevelInfo level, BatchWrite? batch = null) => inner.PersistLevel(number, level, batch);

        public BatchWrite StartBatch() => inner.StartBatch();

        public ChainLevelInfo? LoadLevel(ulong number) => inner.LoadLevel(number);

        public ChainLevelInfo? LoadLevelWithoutCaching(ulong number) => inner.LoadLevelWithoutCaching(number);

        public bool TryGetMainChainBlockWithoutCaching(ulong number, out ValueHash256 blockHash, out UInt256 totalDifficulty) =>
            inner.TryGetMainChainBlockWithoutCaching(number, out blockHash, out totalDifficulty);

        public void GetMainChainBlocksWithoutCaching(ReadOnlyMemory<ulong> blockNumbers, Memory<(ValueHash256 BlockHash, UInt256 TotalDifficulty)> blocks) =>
            inner.GetMainChainBlocksWithoutCaching(blockNumbers, blocks);

        public void GetMainChainBlockHashesWithoutCaching(ReadOnlySpan<ulong> blockNumbers, Span<ValueHash256?> blockHashes) =>
            inner.GetMainChainBlockHashesWithoutCaching(blockNumbers, blockHashes);

        public IOwnedReadOnlyList<ChainLevelInfo?> MultiLoadLevel(in ArrayPoolListRef<ulong> blockNumbers)
        {
            IOwnedReadOnlyList<ChainLevelInfo?> levels = inner.MultiLoadLevel(blockNumbers);
            Action? callback = OnAfterMultiLoadLevel;
            OnAfterMultiLoadLevel = null;
            callback?.Invoke();
            return levels;
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void HealCanonicalChain_WhenWrongBlockIsMarkedCanonical_FixesMarker()
    {
        // Scenario: A and B are siblings at H=1. B was swapped to index 0 by accident
        // (e.g. a stale write), but the real canonical chain goes through A.
        // HealCanonicalChain walking from A must swap A back to index 0.
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis();

        Block blockA = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 1 }).TestObject;
        Block blockB = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 2 }).TestObject;

        blockTree.SuggestBlock(blockA);
        blockTree.SuggestBlock(blockB);

        // Make A canonical first, then B (leaving B at index 0, A at index 1)
        blockTree.TryUpdateMainChain(blockA.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { blockA });
        blockTree.TryUpdateMainChain(blockB.Header, wereProcessed: false, preloadedBlocks: new[] { blockB }); // B wrongly becomes canonical

        Assert.That(blockTree.FindBlock(1, BlockTreeLookupOptions.RequireCanonical)!.Hash, Is.EqualTo(blockB.Hash!), "precondition: B is wrongly canonical");

        blockTree.HealCanonicalChain(blockA.Hash!, maxBlockDepth: 10);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FindBlock(1, BlockTreeLookupOptions.RequireCanonical)!.Hash, Is.EqualTo(blockA.Hash!), "A must be canonical after heal");
            Assert.That(blockTree.IsMainChain(blockB.Header), Is.False, "B must not be canonical");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void HealCanonicalChain_WhenChainIsAlreadyConsistent_MakesNoChanges()
    {
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis();

        Block[] chain = BuildAndSuggestChain(blockTree, genesis, 2);
        blockTree.TryUpdateMainChain(chain[^1].Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: chain);

        blockTree.HealCanonicalChain(chain[1].Hash!, maxBlockDepth: 10);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FindBlock(chain[1].Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Not.Null, "b2 must remain canonical");
            Assert.That(blockTree.FindBlock(chain[0].Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Not.Null, "b1 must remain canonical");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void HealCanonicalChain_WhenStartHashIsUnknown_DoesNothing()
    {
        (BlockTree blockTree, _) = BuildBlockTreeWithGenesis();

        // Should not throw — unknown hash is treated as a no-op.
        Assert.That(() => blockTree.HealCanonicalChain(TestItem.KeccakA, maxBlockDepth: 10), Throws.Nothing);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void HealCanonicalChain_WhenStaleMarkersAboveAndIncorrectMarkersBelow_FixesBothDirections()
    {
        // Combined scenario: wrong canonical at H=1 AND stale markers at H=2,3 above head.
        // This is the realistic production scenario: FCU moved head to B at H=1,
        // but C (child of A) was left canonical at H=2 by sync, and A is still canonical at H=1
        // when it shouldn't be.
        //
        //   genesis → A(H=1) → C(H=2)   ← sync left C canonical, A at H=1
        //           → B(H=1)             ← heal starts from B, the correct head
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis();

        Block blockA = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 1 }).TestObject;
        Block blockB = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 2 }).TestObject;
        Block blockC = Build.A.Block.WithNumber(2).WithParent(blockA).TestObject;

        blockTree.SuggestBlock(blockA);
        blockTree.SuggestBlock(blockB);
        blockTree.SuggestBlock(blockC);

        // FCU(A): A is canonical at H=1, B is known but not canonical.
        // Sync marks C canonical at H=2 without updating Head.
        // No FCU for B — the heal is told B is the correct head (e.g. via the CL reorg).
        blockTree.TryUpdateMainChain(blockA.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { blockA });
        blockTree.TryUpdateMainChain(blockC.Header, wereProcessed: false, preloadedBlocks: new[] { blockC }); // sync: C canonical at H=2, head stays A

        // Preconditions: A canonical at H=1, C stale-canonical at H=2, B suggested but not canonical
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FindBlock(1, BlockTreeLookupOptions.RequireCanonical)!.Hash, Is.EqualTo(blockA.Hash!), "precondition: A is canonical at H=1");
            Assert.That(blockTree.FindBlock(blockC.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Not.Null, "precondition: C is stale-canonical at H=2");
        }

        // Heal from B — the CL says B is the correct head.
        // Must both: clear C at H=2 (upward scan) and swap B to index 0 at H=1 (downward walk).
        blockTree.HealCanonicalChain(blockB.Hash!, maxBlockDepth: 10);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FindBlock(1, BlockTreeLookupOptions.RequireCanonical)!.Hash, Is.EqualTo(blockB.Hash!), "B must be canonical at H=1 after heal");
            Assert.That(blockTree.FindBlock(blockC.Hash!, BlockTreeLookupOptions.RequireCanonical), Is.Null, "C must not be canonical — it was orphaned when B replaced A");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void HealCanonicalChain_WhenDepthExceedsMaxBlockDepth_StopsAtLimit()
    {
        // maxBlockDepth=0 repairs only the start block; maxBlockDepth=N repairs start + N parents.
        // A broken marker one level below start must NOT be repaired when maxBlockDepth=0.
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis();

        Block b1 = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 1 }).TestObject;
        Block b1Alt = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData(new byte[] { 2 }).TestObject;
        Block b2 = Build.A.Block.WithNumber(2).WithParent(b1).TestObject;

        blockTree.SuggestBlock(b1);
        blockTree.SuggestBlock(b1Alt);
        blockTree.SuggestBlock(b2);

        // b1Alt wrongly canonical at H=1, b2 canonical at H=2 (head)
        blockTree.TryUpdateMainChain(b1.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { b1 });
        blockTree.TryUpdateMainChain(b2.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { b2 });
        blockTree.TryUpdateMainChain(b1Alt.Header, wereProcessed: false, preloadedBlocks: new[] { b1Alt }); // breaks H=1

        Assert.That(blockTree.FindBlock(1, BlockTreeLookupOptions.RequireCanonical)!.Hash, Is.EqualTo(b1Alt.Hash!), "precondition: H=1 is broken");

        // Heal from b2 with depth=0: only checks b2, does not reach H=1
        blockTree.HealCanonicalChain(b2.Hash!, maxBlockDepth: 0);

        Assert.That(blockTree.FindBlock(1, BlockTreeLookupOptions.RequireCanonical)!.Hash, Is.EqualTo(b1Alt.Hash!), "H=1 must remain broken — it is beyond maxBlockDepth");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_WhenBeaconSyncAndFcuCycleRepeatedTwice_ClearsStaleMarkersEachRound()
    {
        // Two full beacon-sync + FCU cycles at the same head height (H=1).
        // Each round: beacon sync marks descendants canonical, then FCU reorgs to a new sibling.
        // After each FCU, all stale markers from that round must be cleared before the next round.
        //
        // Round 1:
        //   FCU(head): head=H=1
        //   Beacon sync: desc1[0] (H=2), desc1[1] (H=3) marked canonical without updating Head.
        //   FCU(sibling1): reorg to sibling1 at H=1 — stale desc1 markers must be cleared.
        //
        // Round 2 (starting from sibling1 as new head):
        //   Beacon sync: desc2[0] (H=2), desc2[1] (H=3) from sibling1's chain, marked canonical.
        //   FCU(sibling2): reorg to sibling2 at H=1 — stale desc2 markers must be cleared.
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis(forceUpdateHead: true);

        Block head = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData([0xAA]).TestObject;
        blockTree.SuggestBlock(head);
        blockTree.TryUpdateMainChain(head.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { head });

        // Round 1 — beacon sync marks two descendants of head canonical
        Block[] desc1 = BuildAndSuggestChain(blockTree, head, 2);
        foreach (Block d in desc1)
        {
            blockTree.TryUpdateMainChain(d.Header, wereProcessed: false, preloadedBlocks: new[] { d });
        }

        Assert.That(blockTree.Head!.Hash, Is.EqualTo(head.Hash!), "precondition: head stale at H=1 after round-1 beacon sync");
        foreach (Block d in desc1)
        {
            Assert.That(blockTree.IsMainChain(d.Header), Is.True, $"precondition: round-1 desc at H={d.Number} canonical via beacon sync");
        }

        // Round 1 FCU — reorg to sibling1 at H=1
        Block sibling1 = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData([0xBB]).TestObject;
        blockTree.SuggestBlock(sibling1);
        blockTree.TryUpdateMainChain(sibling1.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { sibling1 });

        Assert.That(blockTree.Head!.Hash, Is.EqualTo(sibling1.Hash!), "after round-1 FCU head must be sibling1");
        foreach (Block d in desc1)
        {
            Assert.That(blockTree.IsMainChain(d.Header), Is.False, $"round-1 stale marker at H={d.Number} must be cleared after FCU to sibling1");
        }

        // Round 2 — beacon sync marks two descendants of sibling1 canonical
        Block[] desc2 = BuildAndSuggestChain(blockTree, sibling1, 2);
        foreach (Block d in desc2)
        {
            blockTree.TryUpdateMainChain(d.Header, wereProcessed: false, preloadedBlocks: new[] { d });
        }

        Assert.That(blockTree.Head!.Hash, Is.EqualTo(sibling1.Hash!), "precondition: head stale at sibling1 after round-2 beacon sync");
        foreach (Block d in desc2)
        {
            Assert.That(blockTree.IsMainChain(d.Header), Is.True, $"precondition: round-2 desc at H={d.Number} canonical via beacon sync");
        }

        // Round 2 FCU — reorg to sibling2 at H=1
        Block sibling2 = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData([0xCC]).TestObject;
        blockTree.SuggestBlock(sibling2);
        blockTree.TryUpdateMainChain(sibling2.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { sibling2 });

        Assert.That(blockTree.Head!.Hash, Is.EqualTo(sibling2.Hash!), "after round-2 FCU head must be sibling2");
        foreach (Block d in desc2)
        {
            Assert.That(blockTree.IsMainChain(d.Header), Is.False, $"round-2 stale marker at H={d.Number} must be cleared after FCU to sibling2");
        }

        // Sibling2 is canonical at H=1; head, sibling1 are orphaned
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.IsMainChain(sibling2.Header), Is.True, "sibling2 must be canonical at H=1");
            Assert.That(blockTree.IsMainChain(head.Header), Is.False, "original head must be orphaned");
            Assert.That(blockTree.IsMainChain(sibling1.Header), Is.False, "sibling1 must be orphaned");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_WhenForwardProcessingWithBeaconSyncedDescendants_DoesNotClearMarkers()
    {
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis(forceUpdateHead: true);

        Block[] chain = BuildAndSuggestChain(blockTree, genesis, 4);
        blockTree.TryUpdateMainChain(chain[0].Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { chain[0] });
        for (int i = 1; i < chain.Length; i++)
            blockTree.TryUpdateMainChain(chain[i].Header, wereProcessed: false, preloadedBlocks: new[] { chain[i] });

        // Forward processing H=2 (forceUpdateHeadBlock: false) must not clear H=3, H=4
        blockTree.TryUpdateMainChain(chain[1].Header, wereProcessed: true, forceUpdateHeadBlock: false, preloadedBlocks: new[] { chain[1] });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.IsMainChain(chain[2].Header), Is.True, "H=3 marker must survive");
            Assert.That(blockTree.IsMainChain(chain[3].Header), Is.True, "H=4 marker must survive");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void TryUpdateMainChain_WhenFcuForwardReorgToLongerChain_ClearsStaleMarkersAboveNewHead()
    {
        (BlockTree blockTree, Block genesis) = BuildBlockTreeWithGenesis(forceUpdateHead: true);

        Block[] chainA = BuildAndSuggestChain(blockTree, genesis, 4);
        blockTree.TryUpdateMainChain(chainA[0].Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { chainA[0] });
        for (int i = 1; i < chainA.Length; i++)
            blockTree.TryUpdateMainChain(chainA[i].Header, wereProcessed: false, preloadedBlocks: new[] { chainA[i] });

        // FCU to chain B at H=3 (forceUpdateHeadBlock: true) must clear A4
        Block b1 = Build.A.Block.WithNumber(1).WithParent(genesis).WithExtraData([0xBB]).TestObject;
        Block b2 = Build.A.Block.WithNumber(2).WithParent(b1).WithExtraData([0xBB]).TestObject;
        Block b3 = Build.A.Block.WithNumber(3).WithParent(b2).WithExtraData([0xBB]).TestObject;
        blockTree.SuggestBlock(b1);
        blockTree.SuggestBlock(b2);
        blockTree.SuggestBlock(b3);
        blockTree.TryUpdateMainChain(b3.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: new[] { b1, b2, b3 });

        Assert.That(blockTree.IsMainChain(chainA[3].Header), Is.False, "A4 stale marker must be cleared");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void FindBlock_WhenBlockOrphanedAfterReorgInPoS_ReturnsNull()
    {
        // In PoS all blocks share the same cumulative TotalDifficulty (difficulty=0 per block).
        // The PoW-era "best difficulty" fallback in GetBlockHashOnMainOrBestDifficultyHash
        // fires when HasBlockOnMainChain=false and returns whichever block it finds first —
        // which after a reorg is the now-orphaned block. FindBlock(height, None) must return
        // null for a decanonized height in PoS, not the orphaned block.
        CustomSpecProvider specProvider = new(((ForkActivation)0, London.Instance))
        {
            TerminalTotalDifficulty = UInt256.Zero  // pure PoS from genesis (e.g. Gnosis)
        };

        _blocksDb = new TestMemDb();
        _headersDb = new TestMemDb();
        _blocksInfosDb = new TestMemDb();
        BlockTree blockTree = Build.A.BlockTree(specProvider)
            .WithBlocksDb(_blocksDb)
            .WithHeadersDb(_headersDb)
            .WithBlockInfoDb(_blocksInfosDb)
            .WithoutSettingHead
            .TestObject;

        Block genesis = Build.A.Block.WithNumber(0).WithDifficulty(0).TestObject;
        blockTree.SuggestBlock(genesis);
        blockTree.TryUpdateMainChain(genesis.Header, true, preloadedBlocks: new[] { genesis });

        // Old chain: genesis → A1 → A2 (head at height 2)
        Block a1 = Build.A.Block.WithNumber(1).WithDifficulty(0).WithParent(genesis).WithExtraData(new byte[] { 1 }).TestObject;
        blockTree.SuggestBlock(a1);
        Block a2 = Build.A.Block.WithNumber(2).WithDifficulty(0).WithParent(a1).WithExtraData(new byte[] { 1 }).TestObject;
        blockTree.SuggestBlock(a2);
        blockTree.TryUpdateMainChain(a2.Header, true, preloadedBlocks: new[] { a1, a2 });

        // Reorg: genesis → B1 (head drops from height 2 to height 1, different block)
        Block b1 = Build.A.Block.WithNumber(1).WithDifficulty(0).WithParent(genesis).WithExtraData(new byte[] { 2 }).TestObject;
        blockTree.SuggestBlock(b1);
        blockTree.TryUpdateMainChain(b1.Header, true, preloadedBlocks: new[] { b1 });

        using (Assert.EnterMultipleScope())
        {
            // Height 2 was orphaned: must return null, not the stale A2
            Assert.That(blockTree.FindBlock(2, BlockTreeLookupOptions.None), Is.Null, "orphaned height 2 must return null after reorg in PoS — not the stale A2 block");

            // Height 1 must return the new canonical B1
            Assert.That(blockTree.FindBlock(1, BlockTreeLookupOptions.None)!.Hash, Is.EqualTo(b1.Hash!), "height 1 must return B1 after reorg");
        }
    }

    [Test]
    public void RecalculateTreeLevels_WhenKnownHeadersSitBelowLowestInsertedBeaconHeader_MovesPointerOnlyOverStoredLevels([Values] bool levelsStored)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(5);
        BlockTree tree = builder.TestObject;
        BlockTreeInsertHeaderOptions beaconInsert = BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded;

        BlockHeader header5 = Build.A.BlockHeader.WithNumber(5).WithParent(tree.Head!.Header).TestObject;
        BlockHeader header6 = Build.A.BlockHeader.WithNumber(6).WithParent(header5).TestObject;
        BlockHeader header7 = Build.A.BlockHeader.WithNumber(7).WithParent(header6).TestObject;
        foreach (BlockHeader header in (BlockHeader[])[header5, header6])
        {
            if (levelsStored)
            {
                tree.Insert(header, beaconInsert);
            }
            else
            {
                // An interrupted bulk insert stores headers without their levels.
                builder.HeaderStore.Insert(header);
            }
        }
        tree.Insert(header7, beaconInsert);
        // An interrupted backfill persists the pointer above headers it already inserted.
        tree.LowestInsertedBeaconHeader = header7;

        tree.RecalculateTreeLevels();

        Assert.That(tree.LowestInsertedBeaconHeader?.Number, Is.EqualTo(levelsStored ? 5UL : 7UL));
    }

    [Test]
    public void Insert_WhenLevelWriteFails_KeepsLowestInsertedBeaconHeader([Values] bool bulk)
    {
        TestMemDb blockInfoDb = new();
        BlockTree tree = Build.A.BlockTree().WithBlockInfoDb(blockInfoDb).OfChainLength(5).TestObject;
        BlockTreeInsertHeaderOptions beaconInsert = BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded;

        BlockHeader header5 = Build.A.BlockHeader.WithNumber(5).WithParent(tree.Head!.Header).TestObject;
        BlockHeader header6 = Build.A.BlockHeader.WithNumber(6).WithParent(header5).TestObject;
        tree.Insert(header6, beaconInsert);
        blockInfoDb.WriteFunc = static (_, _) => throw new System.IO.IOException("Simulated crash before the level write");

        Assert.Throws<System.IO.IOException>(() =>
        {
            if (bulk) tree.BulkInsertHeader([header5], beaconInsert);
            else tree.Insert(header5, beaconInsert);
        });

        Assert.That(tree.LowestInsertedBeaconHeader, Is.SameAs(header6));
    }

    [Test]
    public void BulkInsertHeader_MovesLowestInsertedBeaconHeaderOnlyDownToBatchMinimum()
    {
        BlockTree tree = Build.A.BlockTree().OfChainLength(5).TestObject;
        BlockTreeInsertHeaderOptions beaconInsert = BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded;

        BlockHeader header5 = Build.A.BlockHeader.WithNumber(5).WithParent(tree.Head!.Header).TestObject;
        BlockHeader header6 = Build.A.BlockHeader.WithNumber(6).WithParent(header5).TestObject;
        BlockHeader header7 = Build.A.BlockHeader.WithNumber(7).WithParent(header6).TestObject;
        BlockHeader header8 = Build.A.BlockHeader.WithNumber(8).WithParent(header7).TestObject;
        tree.Insert(header7, beaconInsert);

        tree.BulkInsertHeader([header6, header5], beaconInsert);
        Assert.That(tree.LowestInsertedBeaconHeader, Is.SameAs(header5));

        tree.BulkInsertHeader([header8], beaconInsert);
        Assert.That(tree.LowestInsertedBeaconHeader, Is.SameAs(header5));
    }

    [Test]
    public void BulkInsertHeader_KeepsLowerLowestInsertedBeaconHeaderStoredDuringLevelWrite()
    {
        TestMemDb blockInfoDb = new();
        BlockTree tree = Build.A.BlockTree().WithBlockInfoDb(blockInfoDb).OfChainLength(5).TestObject;
        BlockTreeInsertHeaderOptions beaconInsert = BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded;

        BlockHeader header5 = Build.A.BlockHeader.WithNumber(5).WithParent(tree.Head!.Header).TestObject;
        BlockHeader header6 = Build.A.BlockHeader.WithNumber(6).WithParent(header5).TestObject;
        BlockHeader header7 = Build.A.BlockHeader.WithNumber(7).WithParent(header6).TestObject;
        tree.Insert(header7, beaconInsert);
        blockInfoDb.WriteFunc = (_, _) =>
        {
            blockInfoDb.WriteFunc = null;
            tree.Insert(header5, beaconInsert);
            return true;
        };

        tree.BulkInsertHeader([header6], beaconInsert);

        Assert.That(tree.LowestInsertedBeaconHeader, Is.SameAs(header5));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task LowestInsertedBeaconHeader_ConcurrentUpdates_KeepMemoryAndMetadataEqual()
    {
        using ManualResetEventSlim writePaused = new();
        using ManualResetEventSlim releaseWrite = new();
        PausingMetadataDb metadataDb = new(writePaused, releaseWrite);
        BlockTree tree = Build.A.BlockTree().WithMetadataDb(metadataDb).OfChainLength(5).TestObject;
        BlockHeader header5 = Build.A.BlockHeader.WithNumber(5).WithParent(tree.Head!.Header).TestObject;
        BlockHeader header6 = Build.A.BlockHeader.WithNumber(6).WithParent(header5).TestObject;

        metadataDb.PauseNextWrite = true;
        Task first = Task.Run(() => tree.LowestInsertedBeaconHeader = header6);
        Assert.That(writePaused.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Task second = Task.Run(() => tree.LowestInsertedBeaconHeader = header5);
        await Task.WhenAny(second, Task.Delay(200));
        releaseWrite.Set();
        await Task.WhenAll(first, second);

        Assert.That(metadataDb.Get(MetadataDbKeys.LowestInsertedBeaconHeaderHash),
            Is.EqualTo(Rlp.Encode(tree.LowestInsertedBeaconHeader!.Hash)));
    }

    /// <summary>A metadata db that can pause one write without holding a lock of its own.</summary>
    private sealed class PausingMetadataDb(ManualResetEventSlim writePaused, ManualResetEventSlim releaseWrite) : MemDb
    {
        public volatile bool PauseNextWrite;

        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (PauseNextWrite)
            {
                PauseNextWrite = false;
                writePaused.Set();
                releaseWrite.Wait(TimeSpan.FromSeconds(10));
            }

            base.Set(key, value, flags);
        }
    }

    [Test]
    public void RecalculateTreeLevels_WhenBeaconHeaderParentIsUnknown_KeepsPointer()
    {
        BlockTree tree = Build.A.BlockTree().OfChainLength(5).TestObject;

        BlockHeader detached = Build.A.BlockHeader.WithNumber(7).WithParentHash(TestItem.KeccakA).TestObject;
        tree.Insert(detached, BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);

        tree.RecalculateTreeLevels();

        Assert.That(tree.LowestInsertedBeaconHeader?.Number, Is.EqualTo(7UL));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void RecalculateTreeLevels_WhenBeaconSegmentOverlapsBestSuggested_MovesPointerToBeaconJunction()
    {
        // The beacon fork overlaps the best-suggested level: a stop bound anchored on the
        // BestSuggestedHeader number would refuse the walk entirely, while an unanchored
        // walk would descend past the junction into the synced chain.
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        _blocksDb = new TestMemDb();
        _headersDb = new TestMemDb();
        _blocksInfosDb = new TestMemDb();
        BlockTree tree = Build.A.BlockTree(specProvider)
            .WithBlocksDb(_blocksDb)
            .WithHeadersDb(_headersDb)
            .WithBlockInfoDb(_blocksInfosDb)
            .WithoutSettingHead
            .TestObject;

        Block previous = SuggestProcessedPostMergeChain(tree)[^1];

        Block block5 = Build.A.Block.WithNumber(5).WithDifficulty(0).WithParent(previous).TestObject;
        tree.SuggestBlock(block5);

        BlockHeader beacon5 = Build.A.BlockHeader.WithParent(previous.Header).WithExtraData(new byte[] { 2 }).TestObject;
        BlockHeader beacon6 = Build.A.BlockHeader.WithParent(beacon5).TestObject;
        BlockTreeInsertHeaderOptions beaconInsert = BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded;
        tree.Insert(beacon5, beaconInsert);
        tree.Insert(beacon6, beaconInsert);
        tree.LowestInsertedBeaconHeader = beacon6;

        tree.RecalculateTreeLevels();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.LowestInsertedBeaconHeader?.Number, Is.EqualTo(5UL), "lowest beacon");
            Assert.That(tree.BestSuggestedHeader?.Hash, Is.EqualTo(block5.Hash), "suggested header");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_best_suggested_post_merge_when_suggested_blocks_sit_ahead_of_head()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block previous = SuggestProcessedPostMergeChain(tree)[^1];

        Block block5 = Build.A.Block.WithNumber(5).WithDifficulty(0).WithParent(previous).TestObject;
        Block block6 = Build.A.Block.WithNumber(6).WithDifficulty(0).WithParent(block5).TestObject;
        tree.SuggestBlock(block5);
        tree.SuggestBlock(block6);

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithoutSettingHead
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.Head?.Number, Is.EqualTo(4UL), "head");
            Assert.That(reloaded.BestSuggestedHeader?.Hash, Is.EqualTo(block6.Hash), "suggested header");
            Assert.That(reloaded.BestSuggestedBody?.Hash, Is.EqualTo(block6.Hash), "suggested body");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_latest_suggested_sibling_post_merge_when_level_has_competing_payloads()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block previous = SuggestProcessedPostMergeChain(tree)[^1];

        Block olderSibling = Build.A.Block.WithNumber(5).WithDifficulty(0).WithParent(previous).WithExtraData(new byte[] { 1 }).TestObject;
        Block latestSibling = Build.A.Block.WithNumber(5).WithDifficulty(0).WithParent(previous).WithExtraData(new byte[] { 2 }).TestObject;
        tree.SuggestBlock(olderSibling);
        tree.SuggestBlock(latestSibling);
        Assert.That(tree.BestSuggestedHeader?.Hash, Is.EqualTo(latestSibling.Hash), "runtime pointer");

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithoutSettingHead
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.BestSuggestedHeader?.Hash, Is.EqualTo(latestSibling.Hash), "suggested header");
            Assert.That(reloaded.BestSuggestedBody?.Hash, Is.EqualTo(latestSibling.Hash), "suggested body");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_best_suggested_post_merge_when_header_sits_ahead_of_body()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block previous = SuggestProcessedPostMergeChain(tree)[^1];

        Block block5 = Build.A.Block.WithNumber(5).WithDifficulty(0).WithParent(previous).TestObject;
        Block block6 = Build.A.Block.WithNumber(6).WithDifficulty(0).WithParent(block5).TestObject;
        tree.SuggestBlock(block5);
        tree.SuggestHeader(block6.Header);

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithoutSettingHead
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.BestSuggestedHeader?.Hash, Is.EqualTo(block6.Hash), "suggested header");
            Assert.That(reloaded.BestSuggestedBody?.Hash, Is.EqualTo(block5.Hash), "suggested body");
        }
    }

    public enum BeaconDeletion { None, Header, Body }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_beacon_suggestions_and_updates_them_after_deletion([Values] BeaconDeletion deletion)
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block previous = SuggestProcessedPostMergeChain(tree)[^1];

        Block block5 = Build.A.Block.WithNumber(5).WithDifficulty(0).WithParent(previous).TestObject;
        Block block6 = Build.A.Block.WithNumber(6).WithDifficulty(0).WithParent(block5).TestObject;
        tree.Insert(block5, BlockTreeInsertBlockOptions.SaveHeader, BlockTreeInsertHeaderOptions.BeaconBlockInsert);
        tree.Insert(block6, BlockTreeInsertBlockOptions.SaveHeader, BlockTreeInsertHeaderOptions.BeaconBlockInsert);

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithoutSettingHead
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.BestSuggestedBeaconHeader?.Hash, Is.EqualTo(block6.Hash), "beacon header");
            Assert.That(reloaded.BestSuggestedBeaconBody?.Hash, Is.EqualTo(block6.Hash), "beacon body");
        }
        if (deletion != BeaconDeletion.None)
        {
            BlockHeader header7 = Build.A.BlockHeader.WithParent(block6.Header).WithDifficulty(0).TestObject;
            reloaded.Insert(header7, BlockTreeInsertHeaderOptions.BeaconHeaderInsert);
            reloaded.DeleteChainSlice(deletion == BeaconDeletion.Body ? 6UL : 7UL, 7);
            using (Assert.EnterMultipleScope())
            {
                Hash256? expectedSuggestion = deletion == BeaconDeletion.Body ? null : block6.Hash;
                Assert.That(reloaded.BestSuggestedBeaconHeader?.Hash, Is.EqualTo(expectedSuggestion));
                Assert.That(reloaded.BestSuggestedBeaconBody?.Hash, Is.EqualTo(expectedSuggestion));
            }
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_best_suggested_beacon_from_beacon_entry_when_level_also_has_canonical_block()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block[] chain = SuggestProcessedPostMergeChain(tree);

        // beacon fork at the head's level: the canonical lookup would resolve the main-chain sibling
        BlockHeader beaconSibling = Build.A.BlockHeader.WithParent(chain[3].Header).WithExtraData(new byte[] { 2 }).TestObject;
        tree.Insert(beaconSibling, BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithoutSettingHead
            .TestObject;

        Assert.That(reloaded.BestSuggestedBeaconHeader?.Hash, Is.EqualTo(beaconSibling.Hash));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_best_suggested_non_beacon_header_when_level_also_has_beacon_body_entry()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block previous = SuggestProcessedPostMergeChain(tree)[^1];
        Block regularBlock = Build.A.Block.WithNumber(5).WithDifficulty(0).WithParent(previous).TestObject;
        Block beaconBody = Build.A.Block.WithNumber(5).WithDifficulty(0).WithParent(previous).WithExtraData(new byte[] { 2 }).TestObject;
        tree.Insert(regularBlock, BlockTreeInsertBlockOptions.SaveHeader);
        tree.Insert(beaconBody, BlockTreeInsertBlockOptions.SaveHeader,
            BlockTreeInsertHeaderOptions.BeaconBodyMetadata | BlockTreeInsertHeaderOptions.NotOnMainChain);

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithoutSettingHead
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.BestSuggestedHeader?.Hash, Is.EqualTo(regularBlock.Hash), "suggested header");
            Assert.That(reloaded.BestSuggestedBody?.Hash, Is.EqualTo(regularBlock.Hash), "suggested body");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_best_suggested_body_from_canonical_entry_when_header_only_beacon_body_is_stored()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block[] chain = SuggestProcessedPostMergeChain(tree);
        Block beaconBody = Build.A.Block.WithNumber(5).WithDifficulty(0).WithParent(chain[^1]).TestObject;
        tree.Insert(beaconBody, BlockTreeInsertBlockOptions.SaveHeader, BlockTreeInsertHeaderOptions.BeaconHeaderInsert);

        BlockInfo beaconInfo = tree.FindLevel(beaconBody.Number)!.BlockInfos[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(beaconInfo.IsBeaconHeader, Is.True, "beacon header metadata");
            Assert.That(beaconInfo.IsBeaconBody, Is.False, "beacon body metadata");
        }

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithoutSettingHead
            .TestObject;

        Assert.That(reloaded.BestSuggestedBody?.Hash, Is.EqualTo(chain[^1].Hash));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Beacon_body_reinsert_preserves_processed_metadata_after_reload()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block[] chain = SuggestProcessedPostMergeChain(tree);
        Block beaconBlock = Build.A.Block.WithNumber(5).WithDifficulty(0).WithParent(chain[^1]).TestObject;
        tree.Insert(beaconBlock, BlockTreeInsertBlockOptions.SaveHeader, BlockTreeInsertHeaderOptions.BeaconHeaderInsert);
        Assert.That(tree.TryUpdateMainChain(beaconBlock.Header, true, preloadedBlocks: new[] { beaconBlock }), Is.True, "test setup");
        BlockInfo? canonicalBlockInfo = tree.FindCanonicalBlockInfo(beaconBlock.Number);
        Assert.That(canonicalBlockInfo, Is.Not.Null, "test setup");
        Assert.That(canonicalBlockInfo!.BlockNumber, Is.EqualTo(beaconBlock.Number), "test setup");

        BlockTreeInsertHeaderOptions bodyReinsert = BlockTreeInsertHeaderOptions.BeaconBodyMetadata | BlockTreeInsertHeaderOptions.NotOnMainChain;
        tree.Insert(beaconBlock, BlockTreeInsertBlockOptions.SaveHeader, bodyReinsert);

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithoutSettingHead
            .TestObject;

        BlockInfo reloadedInfo = reloaded.FindLevel(beaconBlock.Number)!.BlockInfos[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloadedInfo.Metadata,
                Is.EqualTo(BlockMetadata.BeaconHeader | BlockMetadata.BeaconBody | BlockMetadata.BeaconMainChain), "beacon metadata");
            Assert.That(reloadedInfo.WasProcessed, Is.True, "processed metadata");
            Assert.That(reloaded.Head?.Hash, Is.EqualTo(beaconBlock.Hash), "head");
            Assert.That(reloaded.BestSuggestedBeaconBody?.Hash, Is.EqualTo(beaconBlock.Hash), "beacon body");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Beacon_header_reinsert_keeps_body_metadata_so_load_sees_no_corruption()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block previous = SuggestProcessedPostMergeChain(tree)[^1];

        // engine_newPayload while syncing stores the tip blocks with header + body beacon metadata
        Block block5 = Build.A.Block.WithNumber(5).WithDifficulty(0).WithParent(previous).TestObject;
        Block block6 = Build.A.Block.WithNumber(6).WithDifficulty(0).WithParent(block5).TestObject;
        Block block7 = Build.A.Block.WithNumber(7).WithDifficulty(0).WithParent(block6).TestObject;
        tree.Insert(block5, BlockTreeInsertBlockOptions.SaveHeader, BlockTreeInsertHeaderOptions.BeaconBlockInsert);
        tree.Insert(block6, BlockTreeInsertBlockOptions.SaveHeader, BlockTreeInsertHeaderOptions.BeaconBlockInsert);
        tree.Insert(block7, BlockTreeInsertBlockOptions.SaveHeader, BlockTreeInsertHeaderOptions.BeaconBlockInsert);

        // a beacon pivot update / beacon-headers backfill re-inserts the same headers without a body flag
        BlockTreeInsertHeaderOptions headerReinsert = BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded;
        tree.Insert(block5.Header, headerReinsert);
        tree.Insert(block6.Header, headerReinsert);
        tree.Insert(block7.Header, headerReinsert);

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithoutSettingHead
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.FindLevel(7)!.BlockInfos[0].Metadata,
                Is.EqualTo(BlockMetadata.BeaconHeader | BlockMetadata.BeaconBody | BlockMetadata.BeaconMainChain), "beacon metadata");
            Assert.That(reloaded.BestSuggestedBeaconBody?.Hash, Is.EqualTo(block7.Hash), "beacon body");
            Assert.That(reloaded.BestSuggestedBody?.Number, Is.EqualTo(4UL), "suggested body");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_with_bodies_ahead_of_lost_headers_recovers_persisted_candidate_without_persisted_ceiling()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block genesis = Build.A.Block.WithNumber(0).WithDifficulty(0).TestObject;
        tree.SuggestBlock(genesis);
        tree.TryUpdateMainChain(genesis.Header, true, preloadedBlocks: new[] { genesis });

        // an unexpected shutdown lost the header tail while the bodies survived
        Block[] chain = InsertBlocks(tree, genesis, 7);
        DeleteHeaders(builder, chain, firstLostHeaderIndex: 4);

        Assert.That(builder.StateBoundary.BestPersistedState, Is.Null, "test setup");
        TestLogger logger = new();

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithLogManager(new OneLoggerLogManager(new(logger)))
            .WithoutSettingHead
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.Head?.Hash, Is.EqualTo(chain[3].Hash), "head");
            Assert.That(reloaded.BestSuggestedHeader?.Number, Is.EqualTo(4UL), "suggested header");
            Assert.That(reloaded.BestSuggestedBody?.Number, Is.EqualTo(4UL), "suggested body clamped to header");
            Assert.That(logger.LogList, Has.None.Contains("persisted ceiling is unavailable"), "recovery info");
            Assert.That(logger.LogList, Has.None.Contains("Failed attempt to fix 'header < body' corruption"), "recovery error");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_with_bodies_ahead_of_lost_headers_recovers_processed_candidate_without_persisted_ceiling()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block[] canonicalChain = SuggestProcessedPostMergeChain(tree);
        Block processedCandidate = canonicalChain[^1];
        Block[] bodiesAhead = InsertBlocks(tree, processedCandidate, 3);
        tree.UpdateHeadBlock(canonicalChain[0].Hash!);
        DeleteHeaders(builder, bodiesAhead, firstLostHeaderIndex: 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(builder.StateBoundary.BestPersistedState, Is.Null, "test setup");
            Assert.That(tree.FindLevel(processedCandidate.Number)!.MainChainBlock!.WasProcessed, Is.True, "test setup");
        }

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithoutSettingHead
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.Head?.Hash, Is.EqualTo(processedCandidate.Hash), "head");
            Assert.That(reloaded.BestSuggestedHeader?.Hash, Is.EqualTo(processedCandidate.Hash), "suggested header");
            Assert.That(reloaded.BestSuggestedBody?.Hash, Is.EqualTo(processedCandidate.Hash), "suggested body clamped to header");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_with_bodies_ahead_of_lost_headers_logs_error_when_known_persisted_candidate_is_unprocessed()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block genesis = Build.A.Block.WithNumber(0).WithDifficulty(0).TestObject;
        tree.SuggestBlock(genesis);
        tree.TryUpdateMainChain(genesis.Header, true, preloadedBlocks: new[] { genesis });

        Block[] chain = InsertBlocks(tree, genesis, 7);
        Block unprocessedCandidate = chain[3];
        DeleteHeaders(builder, chain, firstLostHeaderIndex: 4);
        builder.StateBoundary.BestPersistedState = unprocessedCandidate.Number;

        Assert.That(tree.FindLevel(unprocessedCandidate.Number)!.MainChainBlock!.WasProcessed, Is.False, "test setup");
        TestLogger logger = new();

        BlockTree reloaded = Build.A.BlockTree(specProvider)
            .WithDatabaseFrom(builder)
            .WithLogManager(new OneLoggerLogManager(new(logger)))
            .WithoutSettingHead
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.BestSuggestedHeader?.Hash, Is.EqualTo(unprocessedCandidate.Hash), "suggested header");
            Assert.That(logger.LogList, Has.Some.Contains("Failed attempt to fix 'header < body' corruption"), "recovery error");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Loads_with_bodies_ahead_of_lost_headers_logs_error_without_throwing_when_processed_candidate_body_is_missing()
    {
        CustomSpecProvider specProvider = PostMergeSpecProvider();

        BlockTreeBuilder builder = Build.A.BlockTree(specProvider).WithoutSettingHead;
        BlockTree tree = builder.TestObject;

        Block[] canonicalChain = SuggestProcessedPostMergeChain(tree);
        Block processedCandidate = canonicalChain[^1];
        Block[] bodiesAhead = InsertBlocks(tree, processedCandidate, 3);
        builder.BlockStore.Delete(processedCandidate.Number, processedCandidate.Hash!);
        DeleteHeaders(builder, bodiesAhead, firstLostHeaderIndex: 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(builder.StateBoundary.BestPersistedState, Is.Null, "test setup");
            Assert.That(tree.FindLevel(processedCandidate.Number)!.MainChainBlock!.WasProcessed, Is.True, "test setup");
        }
        TestLogger logger = new();
        BlockTree? reloaded = null;

        Assert.DoesNotThrow(() =>
            reloaded = Build.A.BlockTree(specProvider)
                .WithDatabaseFrom(builder)
                .WithLogManager(new OneLoggerLogManager(new(logger)))
                .WithoutSettingHead
                .TestObject);

        Assert.That(reloaded, Is.Not.Null, "reloaded tree");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded!.Head?.Hash, Is.EqualTo(canonicalChain[0].Hash), "safe head");
            Assert.That(reloaded.BestSuggestedHeader?.Hash, Is.EqualTo(processedCandidate.Hash), "suggested header");
            Assert.That(reloaded.BestSuggestedBody, Is.Null, "suggested body");
            Assert.That(logger.LogList, Has.Some.Contains("Failed attempt to fix 'header < body' corruption"), "recovery error");
        }
    }

    private static Block[] InsertBlocks(BlockTree tree, Block parent, int count)
    {
        Block[] blocks = new Block[count];
        for (int i = 0; i < count; i++)
        {
            Block block = Build.A.Block.WithNumber(parent.Number + 1).WithDifficulty(0).WithParent(parent).TestObject;
            tree.Insert(block, BlockTreeInsertBlockOptions.SaveHeader);
            blocks[i] = block;
            parent = block;
        }

        return blocks;
    }

    private static void DeleteHeaders(BlockTreeBuilder builder, IReadOnlyList<Block> blocks, int firstLostHeaderIndex)
    {
        for (int i = firstLostHeaderIndex; i < blocks.Count; i++)
        {
            builder.HeaderStore.Delete(blocks[i].Hash!);
        }
    }

    private static CustomSpecProvider PostMergeSpecProvider() => new(((ForkActivation)0, London.Instance))
    {
        TerminalTotalDifficulty = UInt256.Zero
    };

    private static Block[] SuggestProcessedPostMergeChain(BlockTree tree)
    {
        Block[] chain = new Block[5];
        Block previous = chain[0] = Build.A.Block.WithNumber(0).WithDifficulty(0).TestObject;
        tree.SuggestBlock(previous);
        tree.TryUpdateMainChain(previous.Header, true, preloadedBlocks: new[] { previous });
        for (int i = 1; i <= 4; i++)
        {
            Block block = chain[i] = Build.A.Block.WithNumber((ulong)i).WithDifficulty(0).WithParent(previous).TestObject;
            tree.SuggestBlock(block);
            tree.TryUpdateMainChain(block.Header, true, preloadedBlocks: new[] { block });
            previous = block;
        }

        return chain;
    }

    private static void AssertSuggestNotifications(AddBlockResult result, bool hasNotified, bool hasNotifiedNewSuggested)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasNotified, Is.True, "notification");
            Assert.That(result, Is.EqualTo(AddBlockResult.Added), "result");
            Assert.That(hasNotifiedNewSuggested, Is.True, "NewSuggestedBlock");
        }
    }

    private sealed class AlternatePolicyBlockTree(BlockTreeBuilder builder) : BlockTree(
        builder.BlockStore,
        builder.HeaderStore,
        builder.BlockInfoDb,
        builder.MetadataDb,
        builder.BadBlockStore,
        builder.BlockAccessListStore,
        builder.ChainLevelInfoRepository,
        MainnetSpecProvider.Instance,
        builder.SyncConfig,
        builder.SyncPivotStore,
        builder.StateBoundary,
        LimboLogs.Instance,
        new BlockTreeMutationLock())
    {
        protected override bool BestSuggestedImprovementRequirementsSatisfied(BlockHeader header) => true;

        protected override bool IsLighterPreMergeThanBestSuggestedHeader(UInt256 totalDifficulty) => false;

        protected override bool IsKnownBlockAtOrBelowBestSuggestedHeader(BlockHeader header, bool isKnown) => false;
    }
}
