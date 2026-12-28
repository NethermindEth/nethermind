// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Test.Helpers;
using Nethermind.Xdc.Types;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test.ModuleTests;

internal class PenaltyTests
{
    private const int EpochLength = 90;
    private const long MergeSignRange = 15;
    private const int TestMasternodeCount = 20;

    [Test]
    public async Task TestHookPenaltyV2Comeback()
    {
        XdcTestBlockchain chain = await XdcTestBlockchain.Create(blocksToAdd: 0, withPenalty: true);
        ConfigureFastPenaltySpec(chain);

        PenaltyHandler penaltyHandler = CreatePenaltyHandler(chain);
        ISigningTxCache signingTxCache = chain.Container.Resolve<ISigningTxCache>();
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec((XdcBlockHeader)chain.BlockTree.Head!.Header);
        await chain.AddBlocks(spec.EpochLength * 3);

        spec = chain.SpecProvider.GetXdcSpec((XdcBlockHeader)chain.BlockTree.Head!.Header);
        ulong epoch = spec.EpochLength;
        ulong targetHeight = spec.SwitchBlock + epoch * 3;

        XdcBlockHeader firstEpochHeader = (XdcBlockHeader)chain.BlockTree.FindHeader(spec.SwitchBlock + epoch + 1UL)!;
        EpochSwitchInfo? epochInfo = chain.EpochSwitchManager.GetEpochSwitchInfo(firstEpochHeader);
        Assert.That(epochInfo, Is.Not.Null);
        Address[] masternodes = epochInfo!.Masternodes;

        XdcBlockHeader targetHeader = (XdcBlockHeader)chain.BlockTree.FindHeader(targetHeight)!;
        Address[] penalties = penaltyHandler.HandlePenalties(targetHeader.Number, targetHeader.ParentHash!, masternodes);
        Assert.That(penalties, Has.Length.EqualTo(1));
        PrivateKey penaltyHistorySigner = GetPenaltyHistorySigner(chain, penalties[0]);

        XdcBlockHeader signedHeader = (XdcBlockHeader)chain.BlockTree.FindHeader(targetHeader.Number - spec.MergeSignRange)!;
        Transaction tx = BuildSigningTx(spec, signedHeader.Number, signedHeader.Hash!, penaltyHistorySigner);
        tx.SenderAddress = null; // to test sender recovery
        signingTxCache.SetSigningTransactions(signedHeader.Hash!, [tx]);

        penalties = penaltyHandler.HandlePenalties(targetHeader.Number, targetHeader.ParentHash!, masternodes);
        Assert.That(penalties, Is.Empty);
    }

    [Test]
    public async Task TestHookPenaltyV2Jump()
    {
        XdcTestBlockchain chain = await XdcTestBlockchain.Create(blocksToAdd: 0, withPenalty: true);
        ConfigureFastPenaltySpec(chain);

        PenaltyHandler penaltyHandler = CreatePenaltyHandler(chain);
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec((XdcBlockHeader)chain.BlockTree.Head!.Header);
        await chain.AddBlocks(spec.EpochLength * 3);

        spec = chain.SpecProvider.GetXdcSpec((XdcBlockHeader)chain.BlockTree.Head!.Header);
        ulong epoch = spec.EpochLength;
        ulong targetHeight = spec.SwitchBlock + epoch * 3 - spec.MergeSignRange;

        XdcBlockHeader firstEpochHeader = (XdcBlockHeader)chain.BlockTree.FindHeader(spec.SwitchBlock + epoch + 1UL)!;
        Address[] masternodes = chain.EpochSwitchManager.GetEpochSwitchInfo(firstEpochHeader)!.Masternodes;

        XdcBlockHeader targetHeader = (XdcBlockHeader)chain.BlockTree.FindHeader(targetHeight)!;

        Address[] penalties = penaltyHandler.HandlePenalties(targetHeader.Number, targetHeader.ParentHash!, masternodes);
        Assert.That(penalties, Has.Length.EqualTo(1));
    }

    [Test]
    public async Task TestGetPenalties()
    {
        XdcTestBlockchain chain = await XdcTestBlockchain.Create(blocksToAdd: 0, withPenalty: true);
        ConfigureFastPenaltySpec(chain);
        PenaltyHandler penaltyHandler = CreatePenaltyHandler(chain);
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec((XdcBlockHeader)chain.BlockTree.Head!.Header);
        await chain.AddBlocks(spec.EpochLength * 3);

        spec = chain.SpecProvider.GetXdcSpec((XdcBlockHeader)chain.BlockTree.Head!.Header);
        ulong epoch = spec.EpochLength;

        XdcBlockHeader headerBeforeThirdEpochSwitch = (XdcBlockHeader)chain.BlockTree.FindHeader(spec.SwitchBlock + epoch * 3 - 1UL)!;
        XdcBlockHeader headerAfterSecondEpochSwitch = (XdcBlockHeader)chain.BlockTree.FindHeader(spec.SwitchBlock + epoch * 2 + 1UL)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(penaltyHandler.GetPenalties(headerBeforeThirdEpochSwitch), Has.Length.EqualTo(1));
            Assert.That(penaltyHandler.GetPenalties(headerAfterSecondEpochSwitch), Has.Length.EqualTo(1));
        }
    }

    [Test]
    public void TestHookPenaltyParolee()
    {
        MockedPenaltyContext context = CreateMockedPenaltyContext(
            targetEpoch: EpochLength * 3UL,
            limitPenaltyEpoch: 2,
            shouldPenalizeAtSwitch: _ => true);
        ulong secondEpoch = EpochLength * 2UL;
        ulong thirdEpoch = EpochLength * 3UL;

        // Parole logic is not yet active, only the "not mining enough" penalty applies
        Address[] penaltiesAtSecondEpoch = context.PenaltyHandler.HandlePenalties(secondEpoch, context.BlockHeaders[(int)(secondEpoch - 1)].Hash!, context.MasternodesAddress);
        Assert.That(penaltiesAtSecondEpoch, Has.Length.EqualTo(1));
        Assert.That(penaltiesAtSecondEpoch[0], Is.EqualTo(context.MasternodesAddress.Last()));

        // Parole logic runs: `signer` has been penalized for 2 epochs but has 0 signing txs
        // Fails parole, so signer stays penalized
        Address[] penaltiesAtThirdEpoch = context.PenaltyHandler.HandlePenalties(thirdEpoch, context.BlockHeaders[(int)(thirdEpoch - 1)].Hash!, context.MasternodesAddress);
        Assert.That(penaltiesAtThirdEpoch, Has.Length.EqualTo(2));

        // Insert signing tx into cache
        // Signer still has only 1 signing tx, so still fails parole
        CacheSigningTxAt(context, thirdEpoch - MergeSignRange);
        penaltiesAtThirdEpoch = context.PenaltyHandler.HandlePenalties(thirdEpoch, context.BlockHeaders[(int)(thirdEpoch - 1)].Hash!, context.MasternodesAddress);
        Assert.That(penaltiesAtThirdEpoch, Has.Length.EqualTo(2));

        // Insert another signing transaction
        // Signer now has 2 signing txs and has been penalized for 2 epochs
        // Parole conditions are met; signer is removed from penalties
        CacheSigningTxAt(context, thirdEpoch - MergeSignRange * 2, nonce: 1);
        penaltiesAtThirdEpoch = context.PenaltyHandler.HandlePenalties(thirdEpoch, context.BlockHeaders[(int)(thirdEpoch - 1)].Hash!, context.MasternodesAddress);
        Assert.That(penaltiesAtThirdEpoch, Has.Length.EqualTo(1));
    }

    [Test]
    public void TestHookPenaltyParoleeRepeatedSignature()
    {
        MockedPenaltyContext context = CreateMockedPenaltyContext(
            targetEpoch: EpochLength * 3UL,
            limitPenaltyEpoch: 2,
            shouldPenalizeAtSwitch: _ => true);
        ulong thirdEpoch = EpochLength * 3UL;
        ulong signedBlock = thirdEpoch - MergeSignRange * 2;

        // Two signing txs, but both for the same block, so they count once and the signer fails parole
        CacheSigningTxAt(context, signedBlock);
        CacheSigningTxAt(context, signedBlock, nonce: 1, includedAt: thirdEpoch - MergeSignRange);

        Address[] penalties = context.PenaltyHandler.HandlePenalties(thirdEpoch, context.BlockHeaders[(int)(thirdEpoch - 1)].Hash!, context.MasternodesAddress);
        Assert.That(penalties, Does.Contain(context.PenaltySigner.Address));
    }

    [Test]
    public void TestHookPenaltyParoleeCreditsEachSigner()
    {
        MockedPenaltyContext context = CreateMockedPenaltyContext(
            targetEpoch: EpochLength * 3UL,
            limitPenaltyEpoch: 2,
            shouldPenalizeAtSwitch: _ => true);
        ulong thirdEpoch = EpochLength * 3UL;

        // Another signer signs each block first, which must not take the parolee's credit for it
        for (ulong i = 1; i <= context.Spec.MinimumSigningTx; i++)
        {
            XdcBlockHeader signedHeader = context.BlockHeaders[(int)(thirdEpoch - MergeSignRange * i)];
            context.SigningTxCache.SetSigningTransactions(
                signedHeader.Hash!,
                [
                    BuildSigningTx(context.Spec, signedHeader.Number, signedHeader.Hash!, TestItem.PrivateKeyB, nonce: i),
                    BuildSigningTx(context.Spec, signedHeader.Number, signedHeader.Hash!, context.PenaltySigner, nonce: i)
                ]);
        }

        Address[] penalties = context.PenaltyHandler.HandlePenalties(thirdEpoch, context.BlockHeaders[(int)(thirdEpoch - 1)].Hash!, context.MasternodesAddress);
        Assert.That(penalties, Does.Not.Contain(context.PenaltySigner.Address));
    }

    [Test]
    public void TestHookPenaltyParoleeCustomized()
    {
        MockedPenaltyContext context = CreateMockedPenaltyContext(
            targetEpoch: EpochLength * 7UL,
            limitPenaltyEpoch: 4,
            shouldPenalizeAtSwitch: switchBlock => switchBlock != EpochLength * 4UL);
        ulong targetEpoch = EpochLength * 7UL;

        CacheSigningTxAt(context, targetEpoch - MergeSignRange);
        CacheSigningTxAt(context, targetEpoch - MergeSignRange * 2, nonce: 1);

        Address[] penalties = context.PenaltyHandler.HandlePenalties(targetEpoch, context.BlockHeaders[(int)(targetEpoch - 1)].Hash!, context.MasternodesAddress);
        // Signer is not parolee due to one-epoch gap (at 360), plus one stable non-mining masternode.
        Assert.That(penalties, Has.Length.EqualTo(2));
    }

    [Test]
    public void TestHookPenaltyUpgradeAppliesFromTheEpochSwitchBlock()
    {
        ulong thirdEpoch = EpochLength * 3UL;
        MockedPenaltyContext context = CreateMockedPenaltyContext(
            targetEpoch: thirdEpoch,
            limitPenaltyEpoch: 2,
            shouldPenalizeAtSwitch: _ => true,
            penaltyUpgradeBlock: thirdEpoch);
        CacheSigningTxAt(context, thirdEpoch - MergeSignRange);
        CacheSigningTxAt(context, thirdEpoch - MergeSignRange * 2, nonce: 1);

        // The upgrade activates at the switch block itself, so its parole rules apply rather than the parent's.
        Address[] penalties = context.PenaltyHandler.HandlePenalties(thirdEpoch, context.BlockHeaders[(int)(thirdEpoch - 1)].Hash!, context.MasternodesAddress);
        Assert.That(penalties, Has.Length.EqualTo(1));
    }

    private static PenaltyHandler CreatePenaltyHandler(XdcTestBlockchain chain)
    {
        ISigningTxCache signingTxCache = chain.Container.Resolve<ISigningTxCache>();
        return new PenaltyHandler(chain.BlockTree, chain.SpecProvider, chain.EpochSwitchManager, signingTxCache);
    }

    private static void ConfigureFastPenaltySpec(XdcTestBlockchain chain, bool activatePenaltyUpgrade = false) =>
        chain.ChangeReleaseSpec(spec =>
        {
            spec.EpochLength = EpochLength;
            spec.IsTipUpgradePenaltyEnabled = activatePenaltyUpgrade;
            spec.RangeReturnSigner = 150;
            spec.LimitPenaltyEpoch = 2;
        });

    private static PrivateKey GetPenaltyHistorySigner(XdcTestBlockchain chain, Address penaltyAddress) =>
        chain.MasterNodeCandidates.First(k => k.Address == penaltyAddress);

    private static Transaction BuildSigningTx(IXdcReleaseSpec spec, ulong blockNumber, Hash256 blockHash, PrivateKey signer, ulong nonce = 0) =>
        Build.A.Transaction
            .WithChainId(0)
            .WithNonce(nonce)
            .WithGasLimit(200000)
            .WithXdcSigningData(blockNumber, blockHash)
            .ToBlockSignerContract(spec)
            .SignedAndResolved(signer)
            .TestObject;

    private static MockedPenaltyContext CreateMockedPenaltyContext(
        ulong targetEpoch,
        int limitPenaltyEpoch,
        System.Func<ulong, bool> shouldPenalizeAtSwitch,
        ulong penaltyUpgradeBlock = 0)
    {
        PrivateKey[] masternodes = XdcTestHelper.GeneratePrivateKeys(TestMasternodeCount);
        Address[] masternodesAddress = masternodes.Select(privateKey => privateKey.Address).ToArray();
        PrivateKey penaltySigner = masternodes.First();

        IBlockTree blockTree = Substitute.For<IBlockTree>();
        int chainSize = (int)(targetEpoch + 1);

        XdcBlockHeader[] blockHeaders = new XdcBlockHeader[chainSize];
        Dictionary<Hash256, XdcBlockHeader> hashToHeader = [];
        Dictionary<Hash256, Block> hashToBlock = [];
        Block[] blocks = new Block[chainSize];

        for (int i = 0; i < chainSize; i++)
        {
            Hash256 parentHash = i == 0 ? Hash256.Zero : blockHeaders[i - 1].Hash!;
            blockHeaders[i] = Build.A.XdcBlockHeader()
                .WithNumber((ulong)i)
                .WithParentHash(parentHash)
                .WithValidators(masternodesAddress)
                .WithExtraConsensusData(new ExtraFieldsV2((ulong)i, Build.A.QuorumCertificate().TestObject))
                .WithPenalties([penaltySigner.Address])
                .TestObject;

            blockHeaders[i].Beneficiary = masternodes[i % (masternodes.Length - 1)].Address;
            if (!shouldPenalizeAtSwitch((ulong)i)) blockHeaders[i].Penalties = [];
            Hash256 hash = blockHeaders[i].Hash ?? blockHeaders[i].CalculateHash().ToHash256();
            hashToHeader[hash] = blockHeaders[i];
            blocks[i] = new Block(blockHeaders[i]);
            hashToBlock[hash] = blocks[i];
        }

        blockTree.FindHeader(Arg.Any<Hash256>(), Arg.Any<ulong?>())
            .Returns(ci => hashToHeader[ci.ArgAt<Hash256>(0)]);
        blockTree.FindBlock(Arg.Any<Hash256>(), Arg.Any<ulong?>())
            .Returns(ci => hashToBlock.TryGetValue(ci.ArgAt<Hash256>(0), out Block? block) ? block : null);
        blockTree.Head.Returns(blocks.Last());

        IXdcReleaseSpec xdcSpec = CreatePenaltySpec(limitPenaltyEpoch, isPenaltyUpgradeEnabled: true);
        IXdcReleaseSpec preUpgradeSpec = CreatePenaltySpec(limitPenaltyEpoch, isPenaltyUpgradeEnabled: false);

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>())
            .Returns(ci => ci.ArgAt<ForkActivation>(0).BlockNumber >= penaltyUpgradeBlock ? xdcSpec : preUpgradeSpec);

        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager.IsEpochSwitchAtBlock(Arg.Any<XdcBlockHeader>())
            .Returns(ci => ((XdcBlockHeader)ci.Args()[0]).Number % EpochLength == 0);
        epochSwitchManager.FindEpochSwitchHeader(Arg.Any<XdcBlockHeader>())
            .Returns(ci => blockHeaders[(int)(ci.ArgAt<XdcBlockHeader>(0).Number / EpochLength * EpochLength)]);
        // As after a fast sync, where only the epoch being closed has its snapshot: epochs older than the newest one
        // queried have no info, so earlier penalties must be read without it.
        ulong newestSwitchQueried = 0;
        epochSwitchManager.GetEpochSwitchInfo(Arg.Any<Hash256>()).Returns(ci =>
        {
            XdcBlockHeader header = hashToHeader[(Hash256)ci.Args()[0]];
            ulong switchEpoch = header.Number / EpochLength * EpochLength;
            if (switchEpoch < newestSwitchQueried) return null;
            newestSwitchQueried = switchEpoch;
            return new EpochSwitchInfo(
                masternodesAddress,
                [],
                blockHeaders[(int)switchEpoch].PenaltiesAddress?.ToArray() ?? [],
                new BlockRoundInfo(blockHeaders[(int)switchEpoch].Hash!, switchEpoch, switchEpoch));
        });

        ISigningTxCache signingTxCache = new SigningTxCache(blockTree, specProvider);
        PenaltyHandler penaltyHandler = new(blockTree, specProvider, epochSwitchManager, signingTxCache);
        return new MockedPenaltyContext(blockHeaders, masternodesAddress, penaltySigner, xdcSpec, signingTxCache, penaltyHandler);
    }

    private static IXdcReleaseSpec CreatePenaltySpec(int limitPenaltyEpoch, bool isPenaltyUpgradeEnabled)
    {
        IXdcReleaseSpec spec = Substitute.For<IXdcReleaseSpec>();
        spec.EpochLength.Returns((ulong)EpochLength);
        spec.SwitchBlock.Returns(0UL);
        spec.MergeSignRange.Returns((ulong)MergeSignRange);
        spec.IsTipUpgradePenaltyEnabled.Returns(isPenaltyUpgradeEnabled);
        spec.LimitPenaltyEpoch.Returns((ulong)limitPenaltyEpoch);
        spec.MinimumSigningTx.Returns(2UL);
        spec.MinimumMinerBlockPerEpoch.Returns(1UL);
        return spec;
    }

    private static void CacheSigningTxAt(MockedPenaltyContext context, ulong signedBlockNumber, ulong nonce = 0, ulong? includedAt = null)
    {
        XdcBlockHeader signedHeader = context.BlockHeaders[(int)signedBlockNumber];
        context.SigningTxCache.SetSigningTransactions(
            context.BlockHeaders[(int)(includedAt ?? signedBlockNumber)].Hash!,
            [BuildSigningTx(context.Spec, signedHeader.Number, signedHeader.Hash!, context.PenaltySigner, nonce)]);
    }

    private sealed record MockedPenaltyContext(
        XdcBlockHeader[] BlockHeaders,
        Address[] MasternodesAddress,
        PrivateKey PenaltySigner,
        IXdcReleaseSpec Spec,
        ISigningTxCache SigningTxCache,
        PenaltyHandler PenaltyHandler);
}
