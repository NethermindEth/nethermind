// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Rewards;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Db;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.JsonRpc.Test;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.State;
using Nethermind.Xdc.Contracts;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Test.Helpers;
using Nethermind.Xdc.Types;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Nethermind.Xdc.Test.ModuleTests;

[NonParallelizable]
public class RewardTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void Accounting_reads_previous_totals_from_the_parent_epoch(bool zeroTotals)
    {
        XdcReleaseSpec spec = new() { SwitchEpoch = 1, EpochLength = 10 };
        IWorldState state = Substitute.For<IWorldState>();
        state.GetNonce(Arg.Any<Address>()).Returns(1UL);
        UInt256 previousMintedSlot = UInt256.Parse("0x0100000000000000000000000000000000000000000000000000000000000003");
        UInt256 previousRewardBlockSlot = UInt256.Parse("0x0300000000000000000000000000000000000000000000000000000000000003");
        state.When(s => s.Get(Arg.Any<StorageCell>(), out Arg.Any<UInt256>()))
            .Do(call =>
            {
                UInt256 slot = call.ArgAt<StorageCell>(0).Index;
                call[1] = slot == previousMintedSlot && !zeroTotals ? (UInt256)12
                    : slot == previousRewardBlockSlot ? (UInt256)12
                    : slot == UInt256.One ? UInt256.One
                    : UInt256.Zero;
            });
        XdcTransactionProcessor processor = CreateXdcTransactionProcessor(
            Substitute.For<ISpecProvider>(), Substitute.For<IMasternodeVotingContract>(), state);
        QuorumCertificate parent = Build.A.QuorumCertificate()
            .WithBlockInfo(new BlockRoundInfo(TestItem.KeccakA, 20, 12)).TestObject;
        XdcBlockHeader header = Build.A.XdcBlockHeader()
            .WithNumber(13)
            .WithExtraConsensusData(new ExtraFieldsV2(40, parent)).TestObject;

        new MintedRecordContract().UpdateAccounting(processor, header, null, spec, 4, 0);

        state.Received(1).Get(Arg.Is<StorageCell>(cell => cell.Index == previousMintedSlot), out Arg.Any<UInt256>());
        state.Received(zeroTotals ? 4 : 3).Get(Arg.Any<StorageCell>(), out Arg.Any<UInt256>());
    }

    [TestCase(false, 3)]
    [TestCase(true, 0)]
    public void GetRewardMasternodes_GenesisHeader_UsesExpectedValidatorSource(bool isSubnet, int expectedCount)
    {
        Address[] extraDataMasternodes =
        [
            Address.FromNumber(1),
            Address.FromNumber(2),
            Address.FromNumber(3),
        ];
        XdcBlockHeaderBuilder builder = isSubnet
            ? Build.A.XdcSubnetBlockHeader()
            : Build.A.XdcBlockHeader();
        builder.WithNumber(0);
        builder.WithValidators(Array.Empty<Address>());
        builder.WithExtraData(XdcTestHelper.BuildV1ExtraData(extraDataMasternodes));
        XdcBlockHeader checkpointHeader = builder.TestObject;
        IXdcReleaseSpec spec = Substitute.For<IXdcReleaseSpec>();
        spec.SwitchBlock.Returns(0UL);
        XdcRewardCalculator rewardCalculator = CreateRewardCalculator(isSubnet,
            CreateXdcTransactionProcessor(Substitute.For<ISpecProvider>(), Substitute.For<IMasternodeVotingContract>()));

        HashSet<Address> masternodes = rewardCalculator.GetRewardMasternodes(checkpointHeader, spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rewardCalculator, isSubnet ? Is.TypeOf<XdcSubnetRewardCalculator>() : Is.TypeOf<XdcRewardCalculator>());
            Assert.That(masternodes, Has.Count.EqualTo(expectedCount));
        }
        if (!isSubnet)
        {
            Assert.That(masternodes, Is.EquivalentTo(extraDataMasternodes));
        }
    }

    // Test ported from XDC reward_test :
    // https://github.com/XinFinOrg/XDPoSChain/blob/af4178b2c7f9d668d8ba1f3a0244606a20ce303d/consensus/tests/engine_v2_tests/reward_test.go#L18
    [Test]
    public async Task TestHookRewardV2()
    {
        using XdcTestBlockchain chain = await XdcTestBlockchain.Create();
        IMasternodeVotingContract masternodeVotingContract = Substitute.For<IMasternodeVotingContract>();
        SigningTxCache signingTxCache = new(chain.BlockTree, chain.SpecProvider);
        chain.ChangeReleaseSpec(spec =>
        {
            spec.EpochLength = 50;
            spec.MergeSignRange = 5;
            spec.MergeSignRange = Math.Min(spec.MergeSignRange, spec.EpochLength / 2);
            if (spec.MergeSignRange < 1) spec.MergeSignRange = 1;
        });

        masternodeVotingContract
            .GetCandidateOwner(Arg.Any<IWorldState>(), Arg.Any<Address>())
            .Returns(ci => ci.ArgAt<Address>(1));

        XdcRewardCalculator rewardCalculator = new(
            chain.EpochSwitchManager,
            chain.SpecProvider,
            chain.BlockTree,
            masternodeVotingContract,
            Substitute.For<IMintedRecordContract>(),
            signingTxCache,
            CreateXdcTransactionProcessor(chain.SpecProvider, masternodeVotingContract, chain.MainWorldState),
            chain.Container.Resolve<IReadOnlyTxProcessingEnvFactory>()
        );

        XdcBlockHeader head = (XdcBlockHeader)chain.BlockTree.Head!.Header;
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec(head, chain.XdcContext.CurrentRound);

        ulong epochLength = spec.EpochLength;
        ulong mergeSignRange = spec.MergeSignRange;

        ulong initialHeadNumber = chain.BlockTree.Head!.Number;

        // --- Part 1: create signing tx for header (E + mergeSignRange) included in next block ---

        ulong targetSignedHeaderNumberEPlusMerge = epochLength + mergeSignRange;
        await chain.AddBlocks(targetSignedHeaderNumberEPlusMerge - initialHeadNumber);

        XdcBlockHeader? signedHeaderEPlusMerge = chain.BlockTree.Head!.Header as XdcBlockHeader;
        Assert.That(signedHeaderEPlusMerge, Is.Not.Null);

        // Note: SubmitTransactionSign signs with DI `ISigner`, not necessarily `chain.Signer`
        await chain.AddBlock(BuildSigningTx(
            spec,
            signedHeaderEPlusMerge!.Number,
            signedHeaderEPlusMerge.Hash ?? signedHeaderEPlusMerge.CalculateHash().ToHash256(),
            chain.Signer.Key!,
            chain.ReadOnlyState.GetNonce(chain.Signer.Address)));

        // --- Move to header (3E - mergeSignRange) to sign it later in Part 2 ---

        ulong blockNumberAfterIncludingSignTx = chain.BlockTree.Head!.Number;
        ulong targetSignedHeader3EMinusMerge = 3 * epochLength - mergeSignRange;
        await chain.AddBlocks(targetSignedHeader3EMinusMerge - blockNumberAfterIncludingSignTx);

        XdcBlockHeader? signedHeader3EMinusMerge = chain.BlockTree.Head!.Header as XdcBlockHeader;
        Assert.That(signedHeader3EMinusMerge, Is.Not.Null);

        // --- Evaluate rewards at checkpoint (3E) ---

        ulong headBeforeCheckpoint = chain.BlockTree.Head!.Number;
        ulong checkpoint3E = 3 * epochLength;
        await chain.AddBlocks(checkpoint3E - headBeforeCheckpoint);

        Block block3E = chain.BlockTree.Head!;
        XdcBlockHeader? header3E = block3E.Header as XdcBlockHeader;
        Assert.That(header3E, Is.Not.Null);

        BlockReward[] rewardsAt3E = rewardCalculator.CalculateRewards(block3E);

        Address foundation = spec.FoundationWallet;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundation, Is.Not.Null);

            Assert.That(rewardsAt3E, Has.Length.EqualTo(2));
        }

        UInt256 totalAt3E = rewardsAt3E.Aggregate(UInt256.Zero, (acc, r) => acc + r.Value);
        UInt256 foundationRewardAt3E = rewardsAt3E.Single(r => r.Address == foundation).Value;
        UInt256 ownerRewardAt3E = rewardsAt3E.Single(r => r.Address != foundation).Value;

        // Check 90/10 split on totals
        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundationRewardAt3E, Is.EqualTo(totalAt3E / 10));
            Assert.That(ownerRewardAt3E, Is.EqualTo(totalAt3E * 90 / 100));
        }

        // === Part 2: signing hash in a different epoch still counts ===

        // Place signing tx for the previously captured (3E - mergeSignRange) header in block (3E + mergeSignRange + 1)
        ulong targetIncludingBlockForSecondSign = 3 * epochLength + mergeSignRange + 1;
        ulong current = chain.BlockTree.Head!.Number;
        await chain.AddBlocks(targetIncludingBlockForSecondSign - current - 1); // move so AddBlockMayHaveExtraTx produces the target

        // For 4E reward calculation, the masternodes come from the second epoch switch found
        // when walking backwards from 4E. The signed header (3E - mergeSignRange) is in the
        // range [2E+1, 3E), so its epoch switch info provides the relevant masternodes.
        // Use a masternode from that epoch to ensure the signature is counted.
        EpochSwitchInfo? epochSwitchInfoFor2E = chain.EpochSwitchManager.GetEpochSwitchInfo(signedHeader3EMinusMerge!);
        Assert.That(epochSwitchInfoFor2E, Is.Not.Null);
        PrivateKey signerForPart2 = chain.MasterNodeCandidates.First(k => k.Address == epochSwitchInfoFor2E!.Masternodes[0]);

        // Set the chain's signer to our chosen masternode - required because
        // SignTransactionFilter rejects signing txs from non-current-signers
        chain.Signer.SetSigner(signerForPart2);

        await chain.AddBlock(BuildSigningTx(
            spec,
            signedHeader3EMinusMerge!.Number,
            signedHeader3EMinusMerge.Hash ?? signedHeader3EMinusMerge.CalculateHash().ToHash256(),
            signerForPart2,
            chain.ReadOnlyState.GetNonce(signerForPart2.Address)));

        // --- Evaluate rewards at checkpoint (4E) ---
        ulong checkpoint4E = 4 * epochLength;
        current = chain.BlockTree.Head!.Number;
        await chain.AddBlocks(checkpoint4E - current);

        Block block4E = chain.BlockTree.Head!;
        XdcBlockHeader? header4E = block4E.Header as XdcBlockHeader;
        Assert.That(header4E, Is.Not.Null);

        BlockReward[] rewardsAt4E = rewardCalculator.CalculateRewards(block4E);
        Assert.That(rewardsAt4E, Has.Length.EqualTo(2));

        UInt256 totalAt4E = rewardsAt4E.Aggregate(UInt256.Zero, (acc, r) => acc + r.Value);
        UInt256 foundationRewardAt4E = rewardsAt4E.Single(r => r.Address == foundation).Value;
        UInt256 ownerRewardAt4E = rewardsAt4E.Single(r => r.Address != foundation).Value;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundationRewardAt4E, Is.EqualTo(totalAt4E / 10));
            Assert.That(ownerRewardAt4E, Is.EqualTo(totalAt4E * 90 / 100));
        }

        // === Part 3: if no signing tx, reward should be empty ===

        ulong checkpoint5E = 5 * epochLength;
        current = chain.BlockTree.Head!.Number;
        await chain.AddBlocks(checkpoint5E - current);

        Block block5E = chain.BlockTree.Head!;
        BlockReward[] rewardsAt5E = rewardCalculator.CalculateRewards(block5E);
        Assert.That(rewardsAt5E, Is.Empty);
    }

    // Test ported from XDC reward_test :
    // https://github.com/XinFinOrg/XDPoSChain/blob/af4178b2c7f9d668d8ba1f3a0244606a20ce303d/consensus/tests/engine_v2_tests/reward_test.go#L99
    [Test]
    public async Task TestHookRewardV2SplitReward()
    {
        XdcTestBlockchain chain = await XdcTestBlockchain.Create();
        IMasternodeVotingContract masternodeVotingContract = Substitute.For<IMasternodeVotingContract>();
        SigningTxCache signingTxCache = new(chain.BlockTree, chain.SpecProvider);
        masternodeVotingContract
            .GetCandidateOwner(Arg.Any<IWorldState>(), Arg.Any<Address>())
            .Returns(ci => ci.ArgAt<Address>(1));

        XdcRewardCalculator rewardCalculator = new(
            chain.EpochSwitchManager,
            chain.SpecProvider,
            chain.BlockTree,
            masternodeVotingContract,
            Substitute.For<IMintedRecordContract>(),
            signingTxCache,
            CreateXdcTransactionProcessor(chain.SpecProvider, masternodeVotingContract, chain.MainWorldState),
            chain.Container.Resolve<IReadOnlyTxProcessingEnvFactory>()
        );

        XdcBlockHeader head = (XdcBlockHeader)chain.BlockTree.Head!.Header;
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec(head, chain.XdcContext.CurrentRound);

        ulong epochLength = spec.EpochLength;
        ulong mergeSignRange = spec.MergeSignRange;

        // - Insert 1 signing tx for header (E + mergeSignRange) signed by signerA into block (E + mergeSignRange + 1)
        // - Insert 2 signing txs (one for header (E + mergeSignRange), one for header (2E - mergeSignRange)) signed by signerB into block (2E - 1)
        // - Verify: rewards at (3E) split 1:2 between A:B with 90/10 owner/foundation

        ulong initialHeadNumber = chain.BlockTree.Head!.Number;
        ulong targetHeaderEPlusMerge = epochLength + mergeSignRange;
        await chain.AddBlocks(targetHeaderEPlusMerge - initialHeadNumber);

        XdcBlockHeader headerEPlusMerge = (XdcBlockHeader)chain.BlockTree.Head!.Header;

        EpochSwitchInfo? epochInfoAtEPlusMerge = chain.EpochSwitchManager.GetEpochSwitchInfo(headerEPlusMerge);
        Assert.That(epochInfoAtEPlusMerge, Is.Not.Null);
        _ = chain.TakeRandomMasterNodes(spec, epochInfoAtEPlusMerge!);

        PrivateKey signerA = chain.Signer.Key!;
        Address ownerA = signerA.Address;

        // Insert 1 signing tx for header (E + mergeSignRange) in block (E + mergeSignRange + 1)
        Transaction txA = BuildSigningTx(
            spec,
            headerEPlusMerge.Number,
            headerEPlusMerge.Hash ?? headerEPlusMerge.CalculateHash().ToHash256(),
            signerA);

        await chain.AddBlock(txA); // advances by 1

        ulong targetHeader2EMinusMerge = 2 * epochLength - mergeSignRange;
        ulong currentHeadNumber = chain.BlockTree.Head!.Number;
        await chain.AddBlocks(targetHeader2EMinusMerge - currentHeadNumber);

        XdcBlockHeader header2EMinusMerge = (XdcBlockHeader)chain.BlockTree.Head!.Header;

        // Create a block (2E - 1) containing 2 signing txs from signerB.
        // Move to (2E - 2) so that AddBlock puts us at (2E - 1).
        ulong targetBlock2EMinus1 = 2 * epochLength - 1;
        ulong targetBlock2EMinus2 = targetBlock2EMinus1 - 1;

        currentHeadNumber = chain.BlockTree.Head!.Number;
        await chain.AddBlocks(targetBlock2EMinus2 - currentHeadNumber);

        PrivateKey signerB = chain.Signer.Key!;
        Address ownerB = signerB.Address;

        Assert.That(ownerA, Is.Not.EqualTo(ownerB));

        Transaction txBForEPlusMerge = BuildSigningTx(
            spec,
            headerEPlusMerge.Number,
            headerEPlusMerge.Hash!,
            signerB);

        Transaction txBFor2EMinusMerge = BuildSigningTx(
            spec,
            header2EMinusMerge.Number,
            header2EMinusMerge.Hash!,
            signerB,
            nonce: 1);

        await chain.AddBlock(txBForEPlusMerge, txBFor2EMinusMerge); // now at (2E - 1)

        ulong checkpoint3E = 3 * epochLength;
        currentHeadNumber = chain.BlockTree.Head!.Number;
        await chain.AddBlocks(checkpoint3E - currentHeadNumber);

        Block block3E = chain.BlockTree.Head!;
        BlockReward[] rewards = rewardCalculator.CalculateRewards(block3E);

        Address foundation = spec.FoundationWallet;
        Assert.That(rewards.Length, Is.EqualTo(3));

        UInt256 totalRewards = (UInt256)spec.Reward * Unit.Ether;

        UInt256 signerAReward = totalRewards / 3;
        UInt256 ownerAReward = signerAReward * 90 / 100;
        UInt256 foundationReward = signerAReward / 10;
        UInt256 signerBReward = totalRewards / 3 * 2;
        UInt256 ownerBReward = signerBReward * 90 / 100;
        foundationReward += signerBReward / 10;

        foreach (BlockReward reward in rewards)
        {
            if (reward.Address == ownerA) Assert.That(reward.Value, Is.EqualTo(ownerAReward));
            if (reward.Address == ownerB) Assert.That(reward.Value, Is.EqualTo(ownerBReward));
            if (reward.Address == foundation) Assert.That(reward.Value, Is.EqualTo(foundationReward));
        }
    }

    // Test to check calculated rewards against precalculated values from :
    // https://github.com/XinFinOrg/XDPoSChain/blob/af4178b2c7f9d668d8ba1f3a0244606a20ce303d/consensus/tests/engine_v2_tests/reward_test.go#L147
    // When the foundation owns signerB, its 10% replaces signerB's owner share before the tiered reward fork.
    [Test]
    public void RewardCalculator_SplitReward_MatchesRounding([Values] bool foundationOwnsSignerB)
    {
        const ulong epochLength = 45;
        const ulong totalRewardInEther = 250;

        const ulong mergeSignRange = 15;
        const ulong firstSignedBlockNumber = mergeSignRange;
        const ulong secondSignedBlockNumber = 2 * mergeSignRange;
        const ulong firstIncludedTxBlockNumber = firstSignedBlockNumber + 1;
        const ulong secondIncludedTxBlockNumber = secondSignedBlockNumber + 1;

        PrivateKey[] masternodes = XdcTestHelper.GeneratePrivateKeys(2);
        PrivateKey signerA = masternodes.First();
        PrivateKey signerB = masternodes.Last();

        Address foundationWalletAddr = new("0x0000000000000000000000000000000000000068");
        Address blockSignerContract = new("0x0000000000000000000000000000000000000089");

        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager.IsEpochSwitchAtBlock(Arg.Any<XdcBlockHeader>())
            .Returns(ci => ((XdcBlockHeader)ci.Args()[0]!).Number % epochLength == 0);

        IXdcReleaseSpec xdcSpec = Substitute.For<IXdcReleaseSpec>();
        xdcSpec.EpochLength.Returns(epochLength);
        xdcSpec.FoundationWallet.Returns(foundationWalletAddr);
        xdcSpec.BlockSignerContract.Returns(blockSignerContract);
        xdcSpec.Reward.Returns(totalRewardInEther);
        xdcSpec.SwitchBlock.Returns(0UL);
        xdcSpec.MergeSignRange.Returns(mergeSignRange);
        xdcSpec.IsTipUpgradeRewardEnabled.Returns(false);

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcSpec);

        IBlockTree tree = Substitute.For<IBlockTree>();
        ulong chainSize = 2 * epochLength + 1;

        XdcBlockHeader[] blockHeaders = new XdcBlockHeader[chainSize];
        Block[] blocks = new Block[chainSize];
        Address[] masternodeAddresses = masternodes.Select(m => m.Address).ToArray();
        for (ulong i = 0; i <= epochLength * 2; i++)
        {
            XdcBlockHeaderBuilder builder = Build.A.XdcBlockHeader()
                .WithNumber(i)
                .WithValidators(masternodeAddresses);
            // Block 0 is the v1 genesis (SwitchBlock=0), so ExtraData must use v1 format
            if (i == 0)
                builder.WithExtraData(XdcTestHelper.BuildV1ExtraData(masternodeAddresses));
            else
                builder.WithExtraConsensusData(new ExtraFieldsV2((ulong)i, Build.A.QuorumCertificate().TestObject));
            blockHeaders[i] = builder.TestObject;
            blocks[i] = new Block(blockHeaders[i]);
        }

        // SignerA signs blocks `mergeSignRange` and `2*mergeSignRange`
        // SignerB signs block `mergeSignRange`
        List<Transaction> txsAtFirstIncludedBlock =
        [
            BuildSigningTx(xdcSpec, firstSignedBlockNumber, blockHeaders[firstSignedBlockNumber].Hash!, signerA, nonce: 1),
            BuildSigningTx(xdcSpec, firstSignedBlockNumber, blockHeaders[firstSignedBlockNumber].Hash!, signerB, nonce: 2),
        ];

        List<Transaction> txsAtSecondIncludedBlock =
        [
            BuildSigningTx(xdcSpec, secondSignedBlockNumber, blockHeaders[secondSignedBlockNumber].Hash!, signerA, nonce: 3),
        ];

        blocks[firstIncludedTxBlockNumber] = new Block(blockHeaders[firstIncludedTxBlockNumber], new BlockBody(txsAtFirstIncludedBlock.ToArray(), null, null));
        blocks[secondIncludedTxBlockNumber] = new Block(blockHeaders[secondIncludedTxBlockNumber], new BlockBody(txsAtSecondIncludedBlock.ToArray(), null, null));

        tree.FindHeader(Arg.Any<Hash256>(), Arg.Any<ulong?>())
            .Returns(ci => blockHeaders[(int)ci.ArgAt<ulong?>(1)!]);
        tree.FindBlock(Arg.Any<Hash256>(), Arg.Any<ulong?>())
            .Returns(ci => blocks[(int)ci.ArgAt<ulong?>(1)!]);

        IMasternodeVotingContract votingContract = Substitute.For<IMasternodeVotingContract>();
        votingContract.GetCandidateOwner(Arg.Any<IWorldState>(), Arg.Any<Address>())
            .Returns(ci => foundationOwnsSignerB && ci.ArgAt<Address>(1) == signerB.Address ? foundationWalletAddr : ci.ArgAt<Address>(1));

        SigningTxCache signingTxCache = new(tree, specProvider);
        XdcRewardCalculator rewardCalculator = new(epochSwitchManager, specProvider, tree, votingContract, Substitute.For<IMintedRecordContract>(), signingTxCache, CreateXdcTransactionProcessor(specProvider, votingContract), CreateParentStateFactory());
        BlockReward[] rewards = rewardCalculator.CalculateRewards(blocks.Last());

        Assert.That(rewards, Has.Length.EqualTo(3));

        UInt256 aOwnerExpected = UInt256.Parse("149999999999999999999");
        UInt256 aFoundExpected = UInt256.Parse("16666666666666666666");
        UInt256 bOwnerExpected = UInt256.Parse("74999999999999999999");
        UInt256 bFoundExpected = UInt256.Parse("8333333333333333333");

        Dictionary<Address, UInt256> expectedRewards = new()
        {
            [signerA.Address] = aOwnerExpected,
            [signerB.Address] = foundationOwnsSignerB ? UInt256.Zero : bOwnerExpected,
            [foundationWalletAddr] = aFoundExpected + bFoundExpected,
        };
        Assert.That(SumByAddress(rewards), Is.EquivalentTo(expectedRewards.Where(r => !r.Value.IsZero)));
    }

    // The rewarded epoch 901..1799 holds 59 sign slots (915, 930, ..., 1785). A fixed payout gives every signer its
    // full tier reward; a proportional one scales it by the slots signed, e.g. 500 * 2 / 59 = 16 for signer2.
    // A V1 checkpoint has no standby nodes, so only its masternodes are paid.
    // When the foundation owns signer2, it receives signer2's owner and foundation shares together.
    [TestCase(false, false, 450, 450, 360, 360, 270, 210, 2100, false)]
    [TestCase(false, false, 450, 450, 360, 360, 270, 210, 2100, true)]
    [TestCase(true, false, 7, 14, 5, 11, 4, 2, 43, false)]
    [TestCase(false, true, 450, 450, 0, 0, 0, 100, 1000, false)]
    public void TestHookRewardAfterUpgrade(bool proportional, bool rewardedCheckpointIsSwitchBlock, int signer1Reward,
        int signer2Reward, int protector1Reward, int protector2Reward, int observer1Reward, int foundationReward,
        int expectedTotalMinted, bool foundationOwnsSigner2)
    {
        const ulong epochLength = 900;
        const ulong mergeSignRange = 15;
        const ulong checkpointNumber = 2700;

        PrivateKey[] keys = XdcTestHelper.GeneratePrivateKeys(11);
        PrivateKey[] masternodeKeys = [keys[0], keys[1], keys[2], keys[3], keys[4]];
        PrivateKey signer1 = masternodeKeys.First();
        PrivateKey signer2 = masternodeKeys.Last();
        PrivateKey protector1 = keys[5];
        PrivateKey protector2 = keys[6];
        PrivateKey observer1 = keys[7];
        PrivateKey observer2 = keys[8];
        PrivateKey candidateAfterRewardedEpoch = keys[9];
        PrivateKey standbyBeyondObserverCap = keys[10];

        Address[] masternodes = masternodeKeys.Select(key => key.Address).ToArray();

        Address foundationWalletAddr = Address.FromNumber(0x68);
        Address blockSignerContract = Address.FromNumber(0x89);

        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager.IsEpochSwitchAtBlock(Arg.Any<XdcBlockHeader>())
            .Returns(ci => ((XdcBlockHeader)ci.Args()[0]!).Number % epochLength == 0);

        IXdcReleaseSpec xdcSpec = Substitute.For<IXdcReleaseSpec>();
        xdcSpec.EpochLength.Returns(epochLength);
        xdcSpec.FoundationWallet.Returns(foundationWalletAddr);
        xdcSpec.BlockSignerContract.Returns(blockSignerContract);
        ulong switchBlock = rewardedCheckpointIsSwitchBlock ? epochLength : 0;
        xdcSpec.SwitchBlock.Returns(switchBlock);
        xdcSpec.MergeSignRange.Returns(mergeSignRange);
        xdcSpec.IsTipUpgradeRewardEnabled.Returns(true);
        xdcSpec.IsTipProportionalRewardEnabled.Returns(proportional);
        xdcSpec.MaxProtectorNodes.Returns(2);
        xdcSpec.MaxObserverNodes.Returns(1);
        xdcSpec.MasternodeReward.Returns((UInt256)500);
        xdcSpec.ProtectorReward.Returns((UInt256)400);
        xdcSpec.ObserverReward.Returns((UInt256)300);

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcSpec);

        IBlockTree tree = Substitute.For<IBlockTree>();
        ulong chainSize = checkpointNumber + 1;
        XdcBlockHeader[] blockHeaders = new XdcBlockHeader[chainSize];
        Block[] blocks = new Block[chainSize];

        for (ulong i = 0; i < chainSize; i++)
        {
            XdcBlockHeaderBuilder builder = Build.A.XdcBlockHeader()
                .WithNumber(i)
                .WithValidators(masternodes);
            if (i <= switchBlock)
            {
                builder.WithExtraData(XdcTestHelper.BuildV1ExtraData(masternodes));
            }
            else
            {
                builder.WithExtraConsensusData(new ExtraFieldsV2((ulong)i, Build.A.QuorumCertificate().TestObject));
            }

            if (i == epochLength)
            {
                builder.WithPenalties([observer2.Address]);
            }

            blockHeaders[i] = builder.TestObject;
            blocks[i] = new Block(blockHeaders[i]);
        }

        Transaction[] txsAt916 =
        [
            BuildSigningTx(xdcSpec, 915, blockHeaders[915].Hash!, signer1, nonce: 1),
        ];

        Transaction[] txsAt1799 =
        [
            BuildSigningTx(xdcSpec, 915, blockHeaders[915].Hash!, signer2, nonce: 2),
            BuildSigningTx(xdcSpec, 1785, blockHeaders[1785].Hash!, signer2, nonce: 3),
            BuildSigningTx(xdcSpec, 1785, blockHeaders[1785].Hash!, protector1, nonce: 4),
            BuildSigningTx(xdcSpec, 915, blockHeaders[915].Hash!, protector2, nonce: 5),
            BuildSigningTx(xdcSpec, 1785, blockHeaders[1785].Hash!, protector2, nonce: 6),
            BuildSigningTx(xdcSpec, 1785, blockHeaders[1785].Hash!, observer1, nonce: 7),
            BuildSigningTx(xdcSpec, 1785, blockHeaders[1785].Hash!, observer2, nonce: 8),
            BuildSigningTx(xdcSpec, 1785, blockHeaders[1785].Hash!, candidateAfterRewardedEpoch, nonce: 9),
            BuildSigningTx(xdcSpec, 1785, blockHeaders[1785].Hash!, standbyBeyondObserverCap, nonce: 10),
        ];

        blocks[916] = new Block(blockHeaders[916], new BlockBody(txsAt916, null, null));
        blocks[1799] = new Block(blockHeaders[1799], new BlockBody(txsAt1799, null, null));

        tree.FindHeader(Arg.Any<Hash256>(), Arg.Any<ulong?>())
            .Returns(ci => blockHeaders[(int)ci.ArgAt<ulong?>(1)!]);
        tree.FindBlock(Arg.Any<Hash256>(), Arg.Any<ulong?>())
            .Returns(ci => blocks[(int)ci.ArgAt<ulong?>(1)!]);

        // The rewarded epoch's standby nodes, which the current candidates no longer match.
        XdcBlockHeader rewardedCheckpoint = blockHeaders[epochLength];
        epochSwitchManager.GetEpochSwitchInfo(rewardedCheckpoint).Returns(new EpochSwitchInfo(
            masternodes,
            [protector1.Address, protector2.Address, observer1.Address, standbyBeyondObserverCap.Address],
            [observer2.Address],
            new BlockRoundInfo(rewardedCheckpoint.Hash!, epochLength, epochLength)));

        IMasternodeVotingContract votingContract = Substitute.For<IMasternodeVotingContract>();
        votingContract.GetCandidateOwner(Arg.Any<IWorldState>(), Arg.Any<Address>())
            .Returns(ci => foundationOwnsSigner2 && ci.ArgAt<Address>(1) == signer2.Address ? foundationWalletAddr : ci.ArgAt<Address>(1));
        Address[] currentCandidates =
        [
            ..masternodes,
            candidateAfterRewardedEpoch.Address,
            protector1.Address,
            protector2.Address,
            observer1.Address,
            observer2.Address,
        ];
        votingContract.GetCandidates(Arg.Any<ITransactionProcessor>(), Arg.Any<BlockHeader>()).Returns(currentCandidates);
        votingContract.GetCandidateStake(Arg.Any<ITransactionProcessor>(), Arg.Any<BlockHeader>(), Arg.Any<Address>()).Returns(UInt256.One);

        IWorldState worldState = TestWorldStateFactory.CreateForTest(TestMemDbProvider.Init(), LimboLogs.Instance);
        using IDisposable _ = worldState.BeginScope(IWorldState.PreGenesis);
        IMintedRecordContract mintedRecordContract = new MintedRecordContract();
        ITransactionProcessor transactionProcessor = new XdcTransactionProcessor(
            Substitute.For<ITransactionProcessor.IBlobBaseFeeCalculator>(),
            specProvider,
            worldState,
            Substitute.For<IVirtualMachine>(),
            Substitute.For<ICodeInfoRepository>(),
            LimboLogs.Instance,
            votingContract);
        ISigningTxCache signingTxCache = new SigningTxCache(tree, specProvider);
        XdcRewardCalculator rewardCalculator = new(
            epochSwitchManager,
            specProvider,
            tree,
            votingContract,
            mintedRecordContract,
            signingTxCache,
            transactionProcessor,
            CreateParentStateFactory());

        BlockReward[] rewards = rewardCalculator.CalculateRewards(blocks[(int)checkpointNumber]);

        Dictionary<Address, UInt256> expectedRewards = new()
        {
            [signer1.Address] = (UInt256)signer1Reward,
            [signer2.Address] = foundationOwnsSigner2 ? UInt256.Zero : (UInt256)signer2Reward,
            [protector1.Address] = (UInt256)protector1Reward,
            [protector2.Address] = (UInt256)protector2Reward,
            [observer1.Address] = (UInt256)observer1Reward,
            [foundationWalletAddr] = (UInt256)(foundationReward + (foundationOwnsSigner2 ? signer2Reward : 0)),
        };
        Assert.That(SumByAddress(rewards), Is.EquivalentTo(expectedRewards.Where(r => !r.Value.IsZero)));

        // Validate minted-record accounting side effects produced by the reward upgrade path.
        UInt256 epochNumber = 3;
        UInt256 mintedRecordPostMintedBase = UInt256.Parse("0x0100000000000000000000000000000000000000000000000000000000000000");
        UInt256 mintedRecordPostBurnedBase = UInt256.Parse("0x0200000000000000000000000000000000000000000000000000000000000000");
        UInt256 mintedRecordPostRewardBlockBase = UInt256.Parse("0x0300000000000000000000000000000000000000000000000000000000000000");
        Address mintedRecordAddress = Address.FromNumber(0x9a);

        UInt256 totalMinted = ReadStorageUInt256(worldState, mintedRecordAddress, mintedRecordPostMintedBase + epochNumber);
        UInt256 rewardBlock = ReadStorageUInt256(worldState, mintedRecordAddress, mintedRecordPostRewardBlockBase + epochNumber);
        UInt256 onsetBlock = ReadStorageUInt256(worldState, mintedRecordAddress, (UInt256)2);
        UInt256 totalBurned = ReadStorageUInt256(worldState, mintedRecordAddress, mintedRecordPostBurnedBase + epochNumber);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(totalMinted, Is.EqualTo((UInt256)expectedTotalMinted));
            Assert.That(rewardBlock, Is.EqualTo((UInt256)checkpointNumber));
            Assert.That(onsetBlock, Is.EqualTo((UInt256)checkpointNumber));
            Assert.That(totalBurned, Is.EqualTo(UInt256.Zero));
        }
    }

    // Regression test: CalculateRewards must always recalculate, even when the header already
    // carries a ProcessedRewards from a previous processing pass (e.g. a block reprocessed after
    // a reorg). A previous version short-circuited on a non-null ProcessedRewards and returned the
    // cached BlockRewards, which also skipped IMintedRecordContract.UpdateAccounting.
    [Test]
    public void CalculateRewards_CalledTwiceOnSameHeader_RecalculatesInsteadOfReturningCachedProcessedRewards()
    {
        const ulong epochLength = 4;
        const ulong checkpointNumber = 2 * epochLength;

        Address[] masternodes = [Address.FromNumber(1), Address.FromNumber(2)];
        Address foundationWalletAddr = Address.FromNumber(0x68);
        Address blockSignerContract = Address.FromNumber(0x89);

        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager.IsEpochSwitchAtBlock(Arg.Any<XdcBlockHeader>())
            .Returns(ci => ((XdcBlockHeader)ci.Args()[0]!).Number % epochLength == 0);

        IXdcReleaseSpec xdcSpec = Substitute.For<IXdcReleaseSpec>();
        xdcSpec.EpochLength.Returns(epochLength);
        xdcSpec.FoundationWallet.Returns(foundationWalletAddr);
        xdcSpec.BlockSignerContract.Returns(blockSignerContract);
        xdcSpec.SwitchBlock.Returns(0UL);
        xdcSpec.MergeSignRange.Returns(1UL);
        xdcSpec.IsTipUpgradeRewardEnabled.Returns(true);
        xdcSpec.MaxProtectorNodes.Returns(0);
        xdcSpec.MaxObserverNodes.Returns(0);
        xdcSpec.MasternodeReward.Returns((UInt256)100);

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcSpec);

        IBlockTree tree = Substitute.For<IBlockTree>();
        XdcBlockHeader[] blockHeaders = new XdcBlockHeader[checkpointNumber + 1];
        for (ulong i = 0; i <= checkpointNumber; i++)
        {
            XdcBlockHeaderBuilder builder = Build.A.XdcBlockHeader()
                .WithNumber(i)
                .WithValidators(masternodes);
            if (i == 0)
                builder.WithExtraData(XdcTestHelper.BuildV1ExtraData(masternodes));
            else
                builder.WithExtraConsensusData(new ExtraFieldsV2(i, Build.A.QuorumCertificate().TestObject));
            blockHeaders[i] = builder.TestObject;
        }

        tree.FindHeader(Arg.Any<Hash256>(), Arg.Any<ulong?>())
            .Returns(ci => blockHeaders[(int)ci.ArgAt<ulong?>(1)!]);

        IMasternodeVotingContract votingContract = Substitute.For<IMasternodeVotingContract>();
        ISigningTxCache signingTxCache = Substitute.For<ISigningTxCache>();
        signingTxCache.GetSigningTransactions(Arg.Any<Hash256>(), Arg.Any<ulong>(), Arg.Any<IXdcReleaseSpec>())
            .Returns([]);
        IMintedRecordContract mintedRecordContract = Substitute.For<IMintedRecordContract>();

        XdcRewardCalculator rewardCalculator = new(
            epochSwitchManager,
            specProvider,
            tree,
            votingContract,
            mintedRecordContract,
            signingTxCache,
            CreateXdcTransactionProcessor(specProvider, votingContract),
            CreateParentStateFactory());

        XdcBlockHeader checkpointHeader = blockHeaders[checkpointNumber];
        Block block = new(checkpointHeader);

        BlockReward[] rewardsFirstPass = rewardCalculator.CalculateRewards(block);

        Assert.That(rewardsFirstPass, Is.Empty);
        mintedRecordContract.Received(1).UpdateAccounting(
            Arg.Any<ITransactionProcessor>(), checkpointHeader, Arg.Any<XdcBlockHeader?>(), xdcSpec, Arg.Any<UInt256>(), Arg.Any<UInt256>());
        mintedRecordContract.ClearReceivedCalls();

        // Simulate a stale cached result left over from an earlier processing pass.
        checkpointHeader.ProcessedRewards = new XdcProcessedRewards(
            [new BlockReward(foundationWalletAddr, (UInt256)999)],
            XdcEpochRewards.Empty);

        BlockReward[] rewardsSecondPass = rewardCalculator.CalculateRewards(block);

        Assert.That(rewardsSecondPass, Is.Empty, "the stale cached reward must not be returned - CalculateRewards must always recalculate");
        mintedRecordContract.Received(1).UpdateAccounting(
            Arg.Any<ITransactionProcessor>(), checkpointHeader, Arg.Any<XdcBlockHeader?>(), xdcSpec, Arg.Any<UInt256>(), Arg.Any<UInt256>());
    }

    [Test]
    public void RewardCalculator_CalculateRewardsForSignersAndHolders_MatchesExpectedValues()
    {
        IMasternodeVotingContract masternodeVotingContract = Substitute.For<IMasternodeVotingContract>();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        ISigningTxCache signingTxCache = new SigningTxCache(blockTree, specProvider);
        XdcRewardCalculator rewardCalculator = new(
            Substitute.For<IEpochSwitchManager>(),
            specProvider,
            blockTree,
            masternodeVotingContract,
            Substitute.For<IMintedRecordContract>(),
            signingTxCache,
            CreateXdcTransactionProcessor(specProvider, masternodeVotingContract),
            CreateParentStateFactory());

        UInt256 totalReward = UInt256.Parse("171000000000000000000");
        ulong totalSigner = 177, sign = 59;
        UInt256 expectedReward = UInt256.Parse("56999999999999999983");

        Assert.That(rewardCalculator.CalculateProportionalReward(sign, totalSigner, totalReward), Is.EqualTo(expectedReward));

        UInt256 expectedAmountOwner = UInt256.Parse(("51299999999999999984"));
        UInt256 expectedAmountFoundationWallet = UInt256.Parse(("5699999999999999998"));
        bool ok = Address.TryParse("0x68d1e2F85e4583BeCc610b47Dd1b857850a4025A", out Address? signer);
        Assert.That(ok, Is.True);
        Address foundationWalletAddr = Address.FromNumber(0x68);
        masternodeVotingContract.GetCandidateOwner(Arg.Any<IWorldState>(), signer!).Returns(signer!);
        (BlockReward holderReward, UInt256 foundationWalletReward) = rewardCalculator.DistributeRewards(Substitute.For<IWorldState>(), signer!, expectedReward, foundationWalletAddr, isTieredReward: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(holderReward.Value, Is.EqualTo(expectedAmountOwner));
            Assert.That(foundationWalletReward, Is.EqualTo(expectedAmountFoundationWallet));
        }
    }

    // The reference client overwrites the owner's 90% with the foundation's 10% before the tiered reward fork, and
    // credits the sum of both from it.
    [TestCase(false, "66666666666666663")]
    [TestCase(true, "666666666666666632")]
    public void DistributeRewards_OwnerIsFoundation_MatchesReferenceBehavior(bool isTieredReward, string expectedOwnerReward)
    {
        IMasternodeVotingContract masternodeVotingContract = Substitute.For<IMasternodeVotingContract>();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        ISigningTxCache signingTxCache = new SigningTxCache(blockTree, specProvider);
        XdcRewardCalculator rewardCalculator = new(
            Substitute.For<IEpochSwitchManager>(),
            specProvider,
            blockTree,
            masternodeVotingContract,
            Substitute.For<IMintedRecordContract>(),
            signingTxCache,
            CreateXdcTransactionProcessor(specProvider, masternodeVotingContract),
            CreateParentStateFactory());

        Address signer = new("0x80b329b66ddfe2180904d6ae737283a3f1860b83");
        Address foundationWalletAddr = new("0x5cb041be27deb4a506ad63d082c6043b4a5c6898");
        UInt256 reward = UInt256.Parse("666666666666666633");
        masternodeVotingContract.GetCandidateOwner(Arg.Any<IWorldState>(), signer).Returns(foundationWalletAddr);

        (BlockReward holderReward, UInt256 foundationWalletReward) = rewardCalculator.DistributeRewards(Substitute.For<IWorldState>(), signer, reward, foundationWalletAddr, isTieredReward);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(holderReward.Address, Is.EqualTo(foundationWalletAddr));
            Assert.That(holderReward.Value, Is.EqualTo(UInt256.Parse(expectedOwnerReward)));
            Assert.That(foundationWalletReward, Is.EqualTo(UInt256.Zero));
        }
    }

    private static Transaction BuildSigningTx(IXdcReleaseSpec spec, ulong blockNumber, Hash256 blockHash, PrivateKey signer, ulong nonce = 0)
    {
        // These are protocol constants (not "test magic numbers"):
        const int signingTxGasLimit = 200_000;
        const int chainId = 0;

        return Build.A.Transaction
            .WithChainId(chainId)
            .WithNonce(nonce)
            .WithGasLimit(signingTxGasLimit)
            .WithXdcSigningData(blockNumber, blockHash)
            .ToBlockSignerContract(spec)
            .SignedAndResolved(signer)
            .TestObject;
    }

    private static XdcRewardCalculator CreateRewardCalculator(bool isSubnet, ITransactionProcessor transactionProcessor)
    {
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IMasternodeVotingContract masternodeVotingContract = Substitute.For<IMasternodeVotingContract>();
        IMintedRecordContract mintedRecordContract = Substitute.For<IMintedRecordContract>();
        ISigningTxCache signingTxCache = Substitute.For<ISigningTxCache>();
        return isSubnet
            ? new XdcSubnetRewardCalculator(epochSwitchManager, specProvider, blockTree, masternodeVotingContract, mintedRecordContract, signingTxCache, transactionProcessor, CreateParentStateFactory())
            : new XdcRewardCalculator(epochSwitchManager, specProvider, blockTree, masternodeVotingContract, mintedRecordContract, signingTxCache, transactionProcessor, CreateParentStateFactory());
    }

    [Test]
    public async Task TraceOfHistoricalCheckpoint_ReportsTheRewardsTheChainPaid()
    {
        const ulong epochLength = 50;
        // A signature of a block in the second epoch is rewarded at the checkpoint ending the third. Earlier
        // checkpoints would count signatures back to the test genesis, which carries no V1 masternodes.
        const ulong checkpoint = 3 * epochLength;
        IMasternodeVotingContract votingContract = Substitute.For<IMasternodeVotingContract>();
        votingContract.GetCandidateOwner(Arg.Any<IWorldState>(), Arg.Any<Address>()).Returns(ci => ci.ArgAt<Address>(1));
        using XdcTestBlockchain chain = await XdcTestBlockchain.Create(configurer: builder => builder
            // The RPC modules need a fork id, which the test chain spec cannot provide.
            .AddSingleton(Substitute.For<IForkInfo>())
            .AddScoped<IRewardCalculator>(ctx => new FromBlockRewardCalculator(checkpoint, new XdcRewardCalculator(
                ctx.Resolve<IEpochSwitchManager>(),
                ctx.Resolve<ISpecProvider>(),
                ctx.Resolve<IBlockTree>(),
                votingContract,
                ctx.Resolve<IMintedRecordContract>(),
                ctx.Resolve<ISigningTxCache>(),
                ctx.Resolve<ITransactionProcessor>(),
                ctx.Resolve<IReadOnlyTxProcessingEnvFactory>()))));
        chain.ChangeReleaseSpec(spec =>
        {
            spec.EpochLength = epochLength;
            spec.MergeSignRange = 5;
        });
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec((XdcBlockHeader)chain.BlockTree.Head!.Header, chain.XdcContext.CurrentRound);

        await chain.AddBlocks(spec.EpochLength + spec.MergeSignRange - chain.BlockTree.Head!.Number);
        BlockHeader signedHeader = chain.BlockTree.Head!.Header;
        await chain.AddBlock(BuildSigningTx(spec, signedHeader.Number, signedHeader.Hash!, chain.Signer.Key!,
            chain.ReadOnlyState.GetNonce(chain.Signer.Address)));
        await chain.AddBlocks(checkpoint + 2 - chain.BlockTree.Head!.Number);

        BlockHeader checkpointHeader = chain.BlockTree.FindHeader(checkpoint)!;
        BlockHeader parentHeader = chain.BlockTree.FindHeader(checkpoint - 1)!;
        UInt256 foundationReward = chain.StateReader.GetBalance(checkpointHeader, spec.FoundationWallet)
            - chain.StateReader.GetBalance(parentHeader, spec.FoundationWallet);
        Assert.That(foundationReward, Is.Not.EqualTo(UInt256.Zero), "precondition: the checkpoint pays rewards");

        ITraceRpcModule trace = chain.Container.Resolve<IRpcModuleFactory<ITraceRpcModule>>().Create();
        string traceResponse = await RpcTest.TestSerializedRequest(trace, "trace_block", $"0x{checkpoint:x}");
        IDebugRpcModule debug = chain.Container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        string debugResponse = await RpcTest.TestSerializedRequest(debug, "debug_traceBlockByNumber", $"0x{checkpoint:x}");

        JToken[] rewards = [.. JToken.Parse(traceResponse)["result"]!.Where(t => (string?)t["type"] == "reward")];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(debugResponse)["error"], Is.Null, debugResponse);
            Assert.That(rewards, Has.Length.EqualTo(2), traceResponse);
            Assert.That(rewards
                    .Where(r => (string?)r["action"]!["author"] == spec.FoundationWallet.ToString())
                    .Select(r => new UInt256(Bytes.FromHexString((string)r["action"]!["value"]!), isBigEndian: true)),
                Is.EqualTo(new[] { foundationReward }), traceResponse);
        }
    }

    // A resigned signer re-proposed by another owner inside the checkpoint block must still pay the owner it had
    // before the block's transactions, as the reference client reads owners from parentState. Transfers in the
    // checkpoint block and its parent stand in for owner changes: the stubbed contract reports a different owner for
    // the state before the parent's transfer, the parent's state and the state after the checkpoint's transfer.
    [Test]
    public async Task CheckpointReward_PaysTheOwnerFromTheParentState()
    {
        const ulong epochLength = 50;
        const ulong checkpoint = 3 * epochLength;
        Address olderStateOwner = TestItem.AddressD;
        Address parentStateOwner = TestItem.AddressE;
        Address postTransactionsOwner = TestItem.AddressF;
        UInt256 parentStateBalance = UInt256.MaxValue;
        IMasternodeVotingContract votingContract = Substitute.For<IMasternodeVotingContract>();
        votingContract.GetCandidateOwner(Arg.Any<IWorldState>(), Arg.Any<Address>()).Returns(ci =>
        {
            UInt256 balance = ci.ArgAt<IWorldState>(0).GetBalance(XdcTestBlockchain.AccountB);
            return balance < parentStateBalance ? olderStateOwner
                : balance == parentStateBalance ? parentStateOwner
                : postTransactionsOwner;
        });
        using XdcTestBlockchain chain = await XdcTestBlockchain.Create(configurer: builder => builder
            .AddScoped<IRewardCalculator>(ctx => new FromBlockRewardCalculator(checkpoint, new XdcRewardCalculator(
                ctx.Resolve<IEpochSwitchManager>(),
                ctx.Resolve<ISpecProvider>(),
                ctx.Resolve<IBlockTree>(),
                votingContract,
                ctx.Resolve<IMintedRecordContract>(),
                ctx.Resolve<ISigningTxCache>(),
                ctx.Resolve<ITransactionProcessor>(),
                ctx.Resolve<IReadOnlyTxProcessingEnvFactory>()))));
        chain.ChangeReleaseSpec(spec =>
        {
            spec.EpochLength = epochLength;
            spec.MergeSignRange = 5;
        });
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec((XdcBlockHeader)chain.BlockTree.Head!.Header, chain.XdcContext.CurrentRound);

        await chain.AddBlocks(spec.EpochLength + spec.MergeSignRange - chain.BlockTree.Head!.Number);
        BlockHeader signedHeader = chain.BlockTree.Head!.Header;
        await chain.AddBlock(BuildSigningTx(spec, signedHeader.Number, signedHeader.Hash!, chain.Signer.Key!,
            chain.ReadOnlyState.GetNonce(chain.Signer.Address)));
        await chain.AddBlocks(checkpoint - 2 - chain.BlockTree.Head!.Number);

        UInt256 olderStateBalance = chain.ReadOnlyState.GetBalance(XdcTestBlockchain.AccountB);
        Block parentBlock = await chain.AddBlock(TransferToAccountB());
        parentStateBalance = chain.ReadOnlyState.GetBalance(XdcTestBlockchain.AccountB);
        Block checkpointBlock = await chain.AddBlock(TransferToAccountB());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpointBlock.Number, Is.EqualTo(checkpoint));
            Assert.That(parentStateBalance, Is.GreaterThan(olderStateBalance), "precondition: the parent block changes the owner");
            Assert.That(chain.StateReader.GetBalance(checkpointBlock.Header, XdcTestBlockchain.AccountB), Is.GreaterThan(parentStateBalance),
                "precondition: the checkpoint block changes the owner");
            Assert.That(chain.StateReader.GetBalance(checkpointBlock.Header, parentStateOwner)
                - chain.StateReader.GetBalance(parentBlock.Header, parentStateOwner), Is.Not.EqualTo(UInt256.Zero));
            Assert.That(chain.StateReader.GetBalance(checkpointBlock.Header, olderStateOwner), Is.EqualTo(UInt256.Zero));
            Assert.That(chain.StateReader.GetBalance(checkpointBlock.Header, postTransactionsOwner), Is.EqualTo(UInt256.Zero));
        }

        Transaction TransferToAccountB() => chain.CreateTransactionBuilder()
            .WithValue(1)
            .WithNonce(chain.ReadOnlyState.GetNonce(TestItem.AddressA))
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
    }

    [Test]
    public void UpdateAccounting_CarriesTotalsFromParentEpoch_WhenRoundIsFarAhead()
    {
        const ulong epochLength = 900;
        IXdcReleaseSpec spec = Substitute.For<IXdcReleaseSpec>();
        spec.EpochLength.Returns(epochLength);
        IWorldState worldState = TestWorldStateFactory.CreateForTest(TestMemDbProvider.Init(), LimboLogs.Instance);
        using IDisposable _ = worldState.BeginScope(IWorldState.PreGenesis);
        XdcTransactionProcessor transactionProcessor = CreateXdcTransactionProcessor(
            Substitute.For<ISpecProvider>(), Substitute.For<IMasternodeVotingContract>(), worldState);
        MintedRecordContract contract = new();
        XdcBlockHeader onset = HeaderAtRound(1, 3 * epochLength);
        contract.UpdateAccounting(transactionProcessor, onset, null, spec, 100, 10);

        // A block replayed without header validation can claim any round; its real parent is the onset block.
        const ulong craftedRound = ulong.MaxValue - 1;
        contract.UpdateAccounting(transactionProcessor, HeaderAtRound(2, craftedRound), onset, spec, 5, 1);

        MintedRecordAccounting accounting = contract.GetEpochAccounting(worldState, craftedRound / epochLength);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(accounting.Minted, Is.EqualTo((UInt256)105));
            Assert.That(accounting.Burned, Is.EqualTo((UInt256)11));
        }

        static XdcBlockHeader HeaderAtRound(ulong number, ulong round) => Build.A.XdcBlockHeader()
            .WithNumber(number)
            .WithExtraConsensusData(new ExtraFieldsV2(round, Build.A.QuorumCertificate().TestObject))
            .TestObject;
    }

    private sealed class FromBlockRewardCalculator(ulong firstBlock, IRewardCalculator inner) : IRewardCalculator
    {
        public BlockReward[] CalculateRewards(Block block) => block.Number < firstBlock ? [] : inner.CalculateRewards(block);
    }

    private static XdcTransactionProcessor CreateXdcTransactionProcessor(
        ISpecProvider specProvider,
        IMasternodeVotingContract masternodeVotingContract,
        IWorldState? worldState = null) => new(
            Substitute.For<ITransactionProcessor.IBlobBaseFeeCalculator>(),
            specProvider,
            worldState ?? Substitute.For<IWorldState>(),
            Substitute.For<IVirtualMachine>(),
            Substitute.For<ICodeInfoRepository>(),
            LimboLogs.Instance,
            masternodeVotingContract);

    private static Dictionary<Address, UInt256> SumByAddress(BlockReward[] rewards) =>
        rewards.GroupBy(r => r.Address).ToDictionary(g => g.Key, g => g.Aggregate(UInt256.Zero, (sum, r) => sum + r.Value));

    private static IReadOnlyTxProcessingEnvFactory CreateParentStateFactory()
    {
        IReadOnlyTxProcessingScope scope = Substitute.For<IReadOnlyTxProcessingScope>();
        IReadOnlyTxProcessorSource source = Substitute.For<IReadOnlyTxProcessorSource>();
        source.TryBuildAtTarget(Arg.Any<BlockHeader>(), out Arg.Any<IReadOnlyTxProcessingScope?>())
            .Returns(ci =>
            {
                ci[1] = scope;
                return true;
            });
        IReadOnlyTxProcessingEnvFactory factory = Substitute.For<IReadOnlyTxProcessingEnvFactory>();
        factory.Create().Returns(source);
        return factory;
    }

    private static UInt256 ReadStorageUInt256(IWorldState worldState, Address address, in UInt256 slot)
    {
        worldState.Get(new StorageCell(address, slot), out UInt256 value);
        return value;
    }
}
