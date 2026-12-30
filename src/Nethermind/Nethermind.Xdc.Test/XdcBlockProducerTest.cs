// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using NSubstitute;
using NUnit.Framework;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Xdc.RLP;
using Nethermind.Xdc.Test.Helpers;

namespace Nethermind.Xdc.Test;

internal class XdcBlockProducerTest
{
    [Test]
    public async Task BuildBlock_HasCorrectQC_ProducesValidHeader()
    {
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        xdcReleaseSpec.MinePeriod.Returns(2UL);
        xdcReleaseSpec.EpochLength.Returns(900UL);
        xdcReleaseSpec.GasLimitBoundDivisor.Returns(1UL);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        IEpochSwitchManager epochManager = Substitute.For<IEpochSwitchManager>();
        IWorldState stateProvider = Substitute.For<IWorldState>();
        stateProvider.HasStateForTargetBlock(Arg.Any<BlockHeader>()).Returns(true);

        PrivateKey[] masterNodes = XdcTestHelper.GeneratePrivateKeys(108);
        epochManager
            .GetEpochSwitchInfo(Arg.Any<XdcBlockHeader>())
            .Returns(new Types.EpochSwitchInfo(masterNodes.Select(m => m.Address).ToArray(), [], [], new Types.BlockRoundInfo(Hash256.Zero, 0, 0)));

        ISealer sealer = new XdcSealer(new Signer(0, new ProtectedPrivateKey(masterNodes[1], ""), NullLogManager.Instance), new XdcHeaderDecoder(), NullLogManager.Instance);

        XdcBlockHeader parent = Build.A.XdcBlockHeader().TestObject;

        XdcConsensusContext xdcContext = new();
        xdcContext.SetNewRound(1);
        xdcContext.HighestQC = XdcTestHelper.CreateQc(new Types.BlockRoundInfo(parent.Hash!, 0, parent.Number), 0, masterNodes);

        IQuorumCertificateManager quorumCertificateManager = Substitute.For<IQuorumCertificateManager>();
        quorumCertificateManager.VerifyCertificate(Arg.Any<QuorumCertificate>(), Arg.Any<XdcBlockHeader>(), out _).Returns(true);

        IBlockchainProcessor processor = Substitute.For<IBlockchainProcessor>();
        processor.Process(Arg.Any<Block>(), Arg.Any<ProcessingOptions>(), Arg.Any<IBlockTracer>()).Returns(args => args.ArgAt<Block>(0));

        XdcBlockProducer producer = new(
            epochManager,
            Substitute.For<IMasternodesCalculator>(),
            xdcContext,
            Substitute.For<ITxSource>(),
            processor,
            sealer,
            Substitute.For<IBlockTree>(),
            stateProvider,
            new XdcGasLimitCalculator(specProvider, Substitute.For<IBlocksConfig>()),
            Substitute.For<ITimestamper>(),
            specProvider,
            Substitute.For<ILogManager>(),
            Substitute.For<IDifficultyCalculator>(),
            Substitute.For<IBlocksConfig>());
        XdcHeaderValidator headerValidator = new(Substitute.For<IBlockTree>(), quorumCertificateManager, new XdcSealValidator(Substitute.For<IMasternodesCalculator>(), epochManager, specProvider), specProvider, Timestamper.Default, NullLogManager.Instance);

        Block? block = await producer.BuildBlock(parent);

        Assert.That(block, Is.Not.Null);
        bool actual = headerValidator.Validate(block!.Header, parent, false, out string? error);
        Assert.That(actual, Is.True);
    }
}
