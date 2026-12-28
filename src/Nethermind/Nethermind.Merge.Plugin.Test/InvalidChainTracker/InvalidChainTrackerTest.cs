// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Messages;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

[TestFixture]
public class InvalidChainTrackerTest
{
    private InvalidChainTracker.InvalidChainTracker _tracker = null!;

    [SetUp]
    public void Setup()
    {
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        BlockCacheService blockCacheService = new();

        _tracker = new(NoPoS.Instance, blockFinder, blockCacheService, new TestLogManager());
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Child_inherits_only_permanent_seal_failures(bool retryable)
    {
        BlockHeader parent = Build.A.BlockHeader.TestObject;
        BlockHeader terminal = Build.A.BlockHeader.WithParent(parent).TestObject;
        BlockHeader child = Build.A.BlockHeader.WithParent(terminal).TestObject;
        ITimeDependentSealValidator seals = Substitute.For<ITimeDependentSealValidator>();
        seals.ValidateParams(parent, terminal, false, out Arg.Any<bool>())
            .Returns(call => { call[3] = retryable; return false; }, call => { call[3] = false; return true; });
        MergeSealValidator merge = new(NoPoS.Instance, seals);
        InvalidChainTracker.InvalidHeaderSealInterceptor validator = new(merge, _tracker, LimboLogs.Instance);
        Assert.That(validator.ValidateParams(parent, terminal), Is.False);
        if (retryable) Assert.That(validator.ValidateParams(parent, terminal), Is.True);

        Hash256 terminalHash = terminal.Hash ?? throw new AssertionException("Missing terminal hash.");
        Hash256 childHash = child.Hash ?? throw new AssertionException("Missing child hash.");
        _tracker.SetChildParent(childHash, terminalHash);
        Assert.That(_tracker.IsOnKnownInvalidChain(childHash, out _), Is.EqualTo(!retryable));
    }

    [Test]
    public void Uncle_error_only_marks_the_child_invalid_for_a_permanent_failure([Values] bool temporary)
    {
        IBlockTree tree = Build.A.BlockTree().OfChainLength(3).TestObject;
        BlockHeader parent = tree.FindHeader(2, BlockTreeLookupOptions.None) ?? throw new AssertionException("Missing parent.");
        BlockHeader grandparent = tree.FindHeader(1, BlockTreeLookupOptions.None) ?? throw new AssertionException("Missing grandparent.");
        Block uncle = Build.A.Block.WithParent(grandparent).WithExtraData([1]).TestObject;
        Block block = Build.A.Block.WithParent(parent).WithUncles(uncle.Header).TestObject;
        Block child = Build.A.Block.WithParent(block).TestObject;
        ManualTimestamper clock = new(DateTime.UnixEpoch);
        IHeaderValidator headers = Substitute.For<IHeaderValidator>();
        headers.Validate(Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), true, out Arg.Any<string?>())
            .Returns(call =>
            {
                if (temporary && clock.UnixTime.Seconds > 0) return true;
                call[3] = temporary ? BlockErrorMessages.FutureSealParameters : BlockErrorMessages.InvalidSealParameters;
                return false;
            });
        MergeUnclesValidator uncles = new(NoPoS.Instance, new UnclesValidator(tree, headers, Always.Valid, LimboLogs.Instance));
        BlockValidator validator = new(Always.Valid, Always.Valid, uncles, new TestSingleReleaseSpecProvider(Byzantium.Instance), LimboLogs.Instance);
        InvalidChainTracker.InvalidBlockInterceptor interceptor = new(validator, _tracker, LimboLogs.Instance);

        bool valid = interceptor.ValidateSuggestedBlock(block, parent, out string? error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False);
            Assert.That(error, Is.EqualTo(temporary ? BlockErrorMessages.FutureSealParameters : BlockErrorMessages.InvalidUncle));
        }
        clock.Add(TimeSpan.FromSeconds(1));
        if (temporary) Assert.That(interceptor.ValidateSuggestedBlock(block, parent, out error), Is.True, error);
        _tracker.SetChildParent(child.GetOrCalculateHash(), block.GetOrCalculateHash());
        Assert.That(_tracker.IsOnKnownInvalidChain(child.GetOrCalculateHash(), out _), Is.EqualTo(!temporary));
    }

    private List<Hash256> MakeChain(int n, bool connectInReverse = false)
    {
        List<Hash256> hashList = [];
        for (int i = 0; i < n; i++)
        {
            Hash256 newHash = Keccak.Compute(Random.Shared.NextInt64().ToString());
            hashList.Add(newHash);
        }

        if (connectInReverse)
        {
            for (int i = hashList.Count - 2; i >= 0; i--)
            {
                _tracker.SetChildParent(hashList[i + 1], hashList[i]);
            }
        }
        else
        {
            for (int i = 0; i < hashList.Count - 1; i++)
            {
                _tracker.SetChildParent(hashList[i + 1], hashList[i]);
            }
        }

        return hashList;
    }

    [Test]
    public void given_aChainOfLength5_when_originBlockIsInvalid_then_otherBlockIsInvalid([Values] bool connectInReverse)
    {
        List<Hash256> hashes = MakeChain(5, connectInReverse);
        AssertValid(hashes[1]);
        AssertValid(hashes[2]);
        AssertValid(hashes[3]);
        AssertValid(hashes[4]);

        _tracker.OnInvalidBlock(hashes[2], hashes[1]);
        AssertValid(hashes[1]);
        AssertInvalid(hashes[2]);
        AssertInvalid(hashes[3]);
        AssertInvalid(hashes[4], hashes[1]);
    }

    [Test]
    public void given_aChainOfLength5_when_aLastValidHashIsInvalidated_then_lastValidHashShouldBeForwarded([Values] bool connectInReverse)
    {
        List<Hash256> hashes = MakeChain(5, connectInReverse);

        _tracker.OnInvalidBlock(hashes[3], hashes[2]);
        AssertInvalid(hashes[3], hashes[2]);

        _tracker.OnInvalidBlock(hashes[2], hashes[1]);
        AssertInvalid(hashes[2], hashes[1]);

        // It should return 1 instead of 2 now
        AssertInvalid(hashes[3], hashes[1]);
    }

    [Test]
    public void given_aTreeWith3Branch_trackerShouldDetectCorrectValidChain([Values] bool connectInReverse)
    {
        List<Hash256> mainChain = MakeChain(20, connectInReverse);
        List<Hash256> branchAt5 = MakeChain(10, connectInReverse);
        List<Hash256> branchAt10 = MakeChain(10, connectInReverse);
        List<Hash256> branchAt15 = MakeChain(10, connectInReverse);
        List<Hash256> branchAt15_butConnectOnItem5 = MakeChain(10, connectInReverse);
        List<Hash256> branchAt11_butConnectLater = MakeChain(10, connectInReverse);
        List<Hash256> branchAt5_butConnectLater = MakeChain(10, connectInReverse);

        _tracker.SetChildParent(mainChain[1], mainChain[0]);
        _tracker.SetChildParent(mainChain[1], mainChain[0]);

        _tracker.SetChildParent(branchAt5[0], mainChain[5]);
        _tracker.SetChildParent(branchAt10[0], mainChain[10]);
        _tracker.SetChildParent(branchAt15[0], mainChain[15]);
        _tracker.SetChildParent(branchAt15_butConnectOnItem5[5], mainChain[15]);

        _tracker.OnInvalidBlock(mainChain[10], mainChain[9]);

        _tracker.SetChildParent(branchAt11_butConnectLater[0], mainChain[11]);
        _tracker.SetChildParent(branchAt5_butConnectLater[0], mainChain[5]);

        AssertValid(branchAt5[5]);

        AssertInvalid(branchAt10[0], mainChain[9]);
        AssertInvalid(branchAt10[5], mainChain[9]);

        AssertInvalid(branchAt15[5], mainChain[9]);
        AssertInvalid(branchAt15[9], mainChain[9]);

        AssertInvalid(branchAt15_butConnectOnItem5[9], mainChain[9]);
        AssertInvalid(branchAt15_butConnectOnItem5[5], mainChain[9]);

        AssertValid(branchAt15_butConnectOnItem5[4]);
        AssertInvalid(branchAt11_butConnectLater[0], mainChain[9]);
        AssertInvalid(branchAt11_butConnectLater[9], mainChain[9]);

        AssertValid(branchAt5_butConnectLater[9]);
    }

    [Test]
    public void whenCreatingACycle_itShouldNotThrow_whenSettingInvalidation([Values] bool connectInReverse)
    {
        List<Hash256> chain1 = MakeChain(50, connectInReverse);
        List<Hash256> chain2 = MakeChain(50, connectInReverse);
        List<Hash256> chain3 = MakeChain(50, connectInReverse);

        _tracker.SetChildParent(chain2[0], chain1[5]);
        _tracker.SetChildParent(chain3[0], chain2[5]);
        _tracker.SetChildParent(chain1[0], chain2[40]);

        _tracker.OnInvalidBlock(chain2[40], Keccak.Zero);
        AssertInvalid(chain1[3]);
    }

    [Test]
    public void givenAnInvalidBlock_whenAttachingLater_trackingShouldStillBeCorrect([Values] bool connectInReverse)
    {
        List<Hash256> mainChain = MakeChain(50, connectInReverse);
        List<Hash256> secondChain = MakeChain(50, connectInReverse);
        Hash256 invalidBlockParent = Keccak.Compute(Random.Shared.NextInt64().ToString());
        Hash256 invalidBlock = Keccak.Compute(Random.Shared.NextInt64().ToString());

        _tracker.OnInvalidBlock(invalidBlock, invalidBlockParent);
        AssertInvalid(invalidBlock);

        AssertValid(mainChain[40]);
        AssertValid(secondChain[40]);

        _tracker.SetChildParent(mainChain[0], invalidBlock);
        _tracker.SetChildParent(secondChain[0], invalidBlock);

        AssertInvalid(mainChain[40]);
        AssertInvalid(secondChain[40]);
    }

    [Test]
    public void givenAnInvalidBlock_ifParentIsNotPostMerge_thenLastValidHashShouldBeZero()
    {
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        IBlockCacheService blockCacheService = new BlockCacheService();

        Hash256 invalidBlock = Keccak.Compute("A");
        BlockHeader parentBlockHeader = new BlockHeaderBuilder().TestObject;

        blockCacheService.TryAddBlock(new Block(parentBlockHeader));

        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        poSSwitcher.IsPostMerge(parentBlockHeader).Returns(false);

        _tracker = new(poSSwitcher, blockFinder, blockCacheService, new TestLogManager()); // Small max section size, to make sure things propagate correctly
        _tracker.OnInvalidBlock(invalidBlock, parentBlockHeader.Hash);

        AssertInvalid(invalidBlock, Keccak.Zero);
    }

    [Test]
    public void givenAnInvalidBlock_WithUnknownParent_thenGetParentFromCache()
    {
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        IBlockCacheService blockCacheService = new BlockCacheService();

        BlockHeader parentBlockHeader = new BlockHeaderBuilder()
            .TestObject;
        BlockHeader blockHeader = new BlockHeaderBuilder()
            .WithParentHash(parentBlockHeader.GetOrCalculateHash()).TestObject;

        blockCacheService.TryAddBlock(new Block(blockHeader));
        blockCacheService.TryAddBlock(new Block(parentBlockHeader));

        IPoSSwitcher alwaysPos = Substitute.For<IPoSSwitcher>();
        alwaysPos.IsPostMerge(Arg.Any<BlockHeader>()).Returns(true);

        _tracker = new(alwaysPos, blockFinder, blockCacheService, new TestLogManager()); // Small max section size, to make sure things propagate correctly
        _tracker.OnInvalidBlock(blockHeader.GetOrCalculateHash(), null);

        AssertInvalid(blockHeader.GetOrCalculateHash(), parentBlockHeader.Hash);
    }

    [Test]
    public void givenAnInvalidBlock_whenParentIsAlreadyInvalid_thenLastValidHashIsTheParents(
        [Values] bool alreadyLinked, [Values] bool zeroLastValidHash)
    {
        Hash256 lastValid = zeroLastValidHash ? Keccak.Zero : Keccak.Compute("A");
        Hash256 parent = Keccak.Compute("B");
        Hash256 invalidBlock = Keccak.Compute("C");
        Hash256 descendant = Keccak.Compute("D");

        _tracker.OnInvalidBlock(parent, lastValid);
        if (alreadyLinked) _tracker.SetChildParent(invalidBlock, parent);
        _tracker.SetChildParent(descendant, invalidBlock);

        _tracker.OnInvalidBlock(invalidBlock, parent);

        using (Assert.EnterMultipleScope())
        {
            AssertInvalid(invalidBlock, lastValid);
            AssertInvalid(descendant, lastValid);
        }
    }

    [Test]
    public void queryingValidHashes_shouldNotEvictRecordedInvalidChainNode()
    {
        List<Hash256> hashes = MakeChain(3);
        _tracker.OnInvalidBlock(hashes[1], hashes[0]);
        AssertInvalid(hashes[1]);

        for (int i = 0; i < 4096; i++)
        {
            _tracker.IsOnKnownInvalidChain(Keccak.Compute($"valid-{i}"), out _);
        }

        AssertInvalid(hashes[1]);
    }

    [Test]
    public void invalidBlockWithUnexecutedParent_hasUnknownLastValidHash_untilRecordedWithItsParentExecuted()
    {
        List<Hash256> hashes = MakeChain(4);
        _tracker.OnInvalidBlock(hashes[2], hashes[1], parentExecuted: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_tracker.IsOnKnownInvalidChain(hashes[2], out Hash256? lastValidHash), Is.True);
            Assert.That(lastValidHash, Is.Null);
            Assert.That(_tracker.IsOnKnownInvalidChain(hashes[3], out Hash256? descendantLastValidHash), Is.True);
            Assert.That(descendantLastValidHash, Is.Null);
            AssertValid(hashes[1]);
        }

        _tracker.OnInvalidBlock(hashes[2], hashes[1]);
        AssertInvalid(hashes[3], hashes[1]);
    }

    private void AssertValid(Hash256 hash) =>
        Assert.That(_tracker.IsOnKnownInvalidChain(hash, out _), Is.False);

    private void AssertInvalid(Hash256 hash, Hash256? expectedLsatValidHash = null)
    {
        Assert.That(_tracker.IsOnKnownInvalidChain(hash, out Hash256? lastValidHash), Is.True);
        if (expectedLsatValidHash is not null)
        {
            Assert.That(lastValidHash, Is.EqualTo(expectedLsatValidHash));
        }
    }
}
