// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Test;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Xdc.RLP;
using Nethermind.Xdc.RPC;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Test.Helpers;
using Nethermind.Xdc.Types;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test.ModuleTests;

[TestFixture, NonParallelizable]
public class RpcModuleTests
{
    private const ulong FinalizedBlockNumber = 98;
    private const ulong HeadBlockNumber = 100;

    private IBlockTree _blockTree = null!;
    private ISnapshotManager _snapshotManager = null!;
    private ISpecProvider _specProvider = null!;
    private IEpochSwitchManager _epochSwitchManager = null!;
    private IVotesManager _votesManager = null!;
    private ITimeoutCertificateManager _timeoutCertificateManager = null!;
    private IRewardsStore _rewardsStore = null!;
    private XdcRpcModule _rpcModule = null!;


    private EpochSwitchInfo[] GenerateEpochSwitchInfos(ulong begin, ulong end, ulong switchEpoch, ulong epochLength)
    {
        List<EpochSwitchInfo> epochSwitchInfos = [];
        for (ulong blockNum = begin; blockNum <= end; blockNum += epochLength)
        {
            ulong epochNumber = blockNum / epochLength;
            if (epochNumber >= switchEpoch)
            {
                epochSwitchInfos.Add(new EpochSwitchInfo(
                    Array.Empty<Address>(),
                    Array.Empty<Address>(),
                    Array.Empty<Address>(),
                    new BlockRoundInfo(TestItem.KeccakA, 100, blockNum)));
            }
        }
        return epochSwitchInfos.ToArray();
    }

    [SetUp]
    public void Setup()
    {
        _blockTree = Substitute.For<IBlockTree>();
        _snapshotManager = Substitute.For<ISnapshotManager>();
        _specProvider = Substitute.For<ISpecProvider>();
        _epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        _votesManager = Substitute.For<IVotesManager>();
        _timeoutCertificateManager = Substitute.For<ITimeoutCertificateManager>();
        _rewardsStore = Substitute.For<IRewardsStore>();

        _rpcModule = CreateRpcModule(new XdcHeaderDecoder());
    }

    private XdcRpcModule CreateRpcModule(IHeaderDecoder headerDecoder) => new(
        _blockTree,
        _snapshotManager,
        _specProvider,
        _epochSwitchManager,
        _votesManager,
        _timeoutCertificateManager,
        _rewardsStore,
        headerDecoder);

    [Test]
    public void BuildRpcSnapshot_ShouldUseSnapshotIdentity()
    {
        const long snapshotNumber = 104_357_250;
        Snapshot snapshot = new(snapshotNumber, TestItem.KeccakA, [TestItem.AddressA, TestItem.AddressB, TestItem.AddressA]);

        PublicApiSnapshot result = snapshot.BuildRpcSnapshot();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Number, Is.EqualTo((ulong)snapshotNumber));
            Assert.That(result.Hash, Is.EqualTo(TestItem.KeccakA));
            Assert.That(result.Signers.Keys, Is.EquivalentTo(new[] { TestItem.AddressA, TestItem.AddressB }));
        }
    }

    /// <remarks>The reference client's signers are a <c>map[common.Address]struct{}</c>, a JSON object rather than an array.</remarks>
    [Test]
    public void BuildRpcSnapshot_ShouldSerializeSignersAsObjectKeyedByAddress()
    {
        Snapshot snapshot = new(1, TestItem.KeccakA, [TestItem.AddressA, TestItem.AddressB]);

        using JsonDocument json = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(snapshot.BuildRpcSnapshot()));
        JsonElement signers = json.RootElement.GetProperty("signers");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(signers.ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(signers.GetProperty(TestItem.AddressA.ToString()).ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(signers.GetProperty(TestItem.AddressB.ToString()).EnumerateObject(), Is.Empty);
        }
    }

    [Test]
    public void CalculateBlockInfoByV1EpochNum_ShouldReturnFail_WhenV1EpochIsRequested()
    {
        // Act
        ResultWrapper<EpochNumInfo> result = _rpcModule.XDPoS_calculateBlockInfoByV1EpochNum(1);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }


    [Test]
    public void GetBlockInfoByV2EpochNum_ShouldReturnSuccess_WhenEpochExists()
    {
        // Arrange
        ulong epochNumber = 5;
        Hash256 expectedHash = TestItem.KeccakA;
        ulong expectedRound = 100;
        ulong expectedBlockNumber = 500;

        BlockRoundInfo blockRoundInfo = new(expectedHash, expectedRound, expectedBlockNumber);
        _epochSwitchManager.GetBlockByEpochNumber(epochNumber).Returns(blockRoundInfo);

        BlockRoundInfo nextBlockRoundInfo = new(TestItem.KeccakB, 120, 600);
        _epochSwitchManager.GetBlockByEpochNumber(epochNumber + 1).Returns(nextBlockRoundInfo);

        // Act
        ResultWrapper<EpochNumInfo> result = _rpcModule.XDPoS_getBlockInfoByV2EpochNum(epochNumber);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data!.EpochBlockHash, Is.EqualTo(expectedHash));
            Assert.That(result.Data.EpochRound, Is.EqualTo((UInt256)expectedRound));
            Assert.That(result.Data.EpochFirstBlockNumber, Is.EqualTo((UInt256)expectedBlockNumber));
            Assert.That(result.Data.EpochLastBlockNumber, Is.EqualTo((UInt256)(nextBlockRoundInfo.BlockNumber - 1)));
            Assert.That(result.Data.EpochConsensusVersion, Is.EqualTo("v2"));
        }
    }

    [Test]
    public void GetBlockInfoByV2EpochNum_ShouldReturnSuccess_WhenNextEpochDoesNotExist()
    {
        // Arrange
        ulong epochNumber = 5;
        Hash256 expectedHash = TestItem.KeccakA;
        ulong expectedRound = 100;
        ulong expectedBlockNumber = 500;

        BlockRoundInfo blockRoundInfo = new(expectedHash, expectedRound, expectedBlockNumber);
        _epochSwitchManager.GetBlockByEpochNumber(epochNumber).Returns(blockRoundInfo);
        _epochSwitchManager.GetBlockByEpochNumber(epochNumber + 1).Returns((BlockRoundInfo?)null);

        // Act
        ResultWrapper<EpochNumInfo> result = _rpcModule.XDPoS_getBlockInfoByV2EpochNum(epochNumber);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        Assert.That(result.Data!.EpochLastBlockNumber, Is.Null);
    }

    [Test]
    public void GetBlockInfoByV2EpochNum_ShouldReturnFail_WhenEpochNotFound()
    {
        // Arrange
        ulong epochNumber = 999;
        _epochSwitchManager.GetBlockByEpochNumber(epochNumber).Returns((BlockRoundInfo?)null);

        // Act
        ResultWrapper<EpochNumInfo> result = _rpcModule.XDPoS_getBlockInfoByV2EpochNum(epochNumber);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }


    [Test]
    public void GetBlockInfoByEpochNum_ShouldReturnFail_WhenEpochNumberBelowSwitchEpoch()
    {
        // Arrange
        ulong epochNumber = 3;
        ulong headNumber = 100;
        ulong switchEpoch = 5;

        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        header.Number = headNumber;
        _blockTree.Head.Returns(Build.A.Block.WithHeader(header).TestObject);

        IXdcReleaseSpec spec = XdcTestHelper.CreateXdcReleaseSpec(switchEpoch: switchEpoch, configsCount: (int)epochNumber);
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

        // Act
        ResultWrapper<EpochNumInfo> result = _rpcModule.XDPoS_getBlockInfoByEpochNum(epochNumber);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetBlockInfoByEpochNum_ShouldCallV2Method_WhenEpochNumberAboveOrEqualSwitchEpoch()
    {
        // Arrange
        ulong epochNumber = 10;
        ulong headNumber = 100;
        ulong switchEpoch = 5;

        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        header.Number = headNumber;
        _blockTree.Head.Returns(Build.A.Block.WithHeader(header).TestObject);

        IXdcReleaseSpec spec = XdcTestHelper.CreateXdcReleaseSpec(switchEpoch: switchEpoch, configsCount: (int)epochNumber);
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

        BlockRoundInfo blockRoundInfo = new(TestItem.KeccakA, 100, 500);
        _epochSwitchManager.GetBlockByEpochNumber(epochNumber).Returns(blockRoundInfo);

        // Act
        ResultWrapper<EpochNumInfo> result = _rpcModule.XDPoS_getBlockInfoByEpochNum(epochNumber);

        // Assert
        Assert.That(result.Result, Is.EqualTo(Result.Success));
        _epochSwitchManager.Received(1).GetBlockByEpochNumber(epochNumber);
    }

    /// <remarks>
    /// The reference client takes epoch numbers as a Go <c>uint64</c>, so its callers send a plain JSON number, which
    /// strict hex parsing alone would reject.
    /// </remarks>
    [Test]
    public async Task EpochNumberMethods_ShouldAcceptPlainNumberOrHex_UnderStrictHexFormat(
        [Values("XDPoS_getBlockInfoByV2EpochNum", "XDPoS_getBlockInfoByEpochNum")] string method,
        [Values("10", "\"0xa\"")] string epochJson)
    {
        const ulong epochNumber = 10;
        _blockTree.Head.Returns(Build.A.Block.WithHeader(Build.A.XdcBlockHeader().WithNumber(100).TestObject).TestObject);
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(XdcTestHelper.CreateXdcReleaseSpec(switchEpoch: 5, configsCount: (int)epochNumber));
        _epochSwitchManager.GetBlockByEpochNumber(epochNumber).Returns(new BlockRoundInfo(TestItem.KeccakA, 100, 500));

        using JsonDocument response = await SendUnderStrictHexFormat(method, epochJson);
        Assert.That(response.RootElement.GetProperty("result").GetProperty("epochFirstBlockNumber").GetString(), Is.EqualTo("0x1f4"));
    }

    [Test]
    public async Task CalculateBlockInfoByV1EpochNum_ShouldBindPlainNumberOrHex_UnderStrictHexFormat(
        [Values("10", "\"0xa\"")] string epochJson)
    {
        using JsonDocument response = await SendUnderStrictHexFormat("XDPoS_calculateBlockInfoByV1EpochNum", epochJson);

        JsonElement error = response.RootElement.GetProperty("error");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InternalError));
            Assert.That(error.GetProperty("message").GetString(), Is.EqualTo("V1 epoch is not supported"));
        }
    }

    private async Task<JsonDocument> SendUnderStrictHexFormat(string method, string epochJson)
    {
        bool strictHexFormat = EthereumJsonSerializer.StrictHexFormat;
        EthereumJsonSerializer.StrictHexFormat = true;
        try
        {
            using JsonDocument epoch = JsonDocument.Parse(epochJson);
            return JsonDocument.Parse(await RpcTest.TestSerializedRequest<IXdcRpcModule>(_rpcModule, method, epoch.RootElement));
        }
        finally
        {
            EthereumJsonSerializer.StrictHexFormat = strictHexFormat;
        }
    }


    [Test]
    public void GetEpochNumbersBetween_ShouldReturnSuccess_WhenValidRange()
    {
        // Arrange
        ulong begin = 100;
        ulong end = 200;

        XdcBlockHeader beginHeader = Build.A.XdcBlockHeader().TestObject;
        beginHeader.Number = begin;

        XdcBlockHeader endHeader = Build.A.XdcBlockHeader().TestObject;
        endHeader.Number = end;

        _blockTree.FindHeader(begin).Returns(beginHeader);
        _blockTree.FindHeader(end).Returns(endHeader);

        EpochSwitchInfo[] epochSwitchInfos = new[]
        {
            new EpochSwitchInfo(Array.Empty<Address>(), Array.Empty<Address>(), Array.Empty<Address>(), new BlockRoundInfo(TestItem.KeccakA, 10, 100)),
            new EpochSwitchInfo(Array.Empty<Address>(), Array.Empty<Address>(), Array.Empty<Address>(), new BlockRoundInfo(TestItem.KeccakB, 20, 150))
        };

        _epochSwitchManager.GetEpochSwitchInfoBetween(beginHeader, endHeader).Returns(epochSwitchInfos);

        // Act
        ResultWrapper<ulong[]> result = _rpcModule.XDPoS_getEpochNumbersBetween(begin, end);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Has.Length.EqualTo(2));
        }
        Assert.That(result.Data, Is.EqualTo(new[] { 100UL, 150UL }));
    }

    [Test]
    public void GetEpochNumbersBetween_ShouldReturnFail_WhenBeginHeaderNotFound()
    {
        // Arrange
        ulong begin = 100;
        ulong end = 200;

        _blockTree.FindHeader(begin).Returns((BlockHeader?)null);

        // Act
        ResultWrapper<ulong[]> result = _rpcModule.XDPoS_getEpochNumbersBetween(begin, end);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetEpochNumbersBetween_ShouldReturnFail_WhenEndHeaderNotFound()
    {
        // Arrange
        ulong begin = 100;
        ulong end = 200;

        XdcBlockHeader beginHeader = Build.A.XdcBlockHeader().TestObject;
        beginHeader.Number = begin;

        _blockTree.FindHeader(begin).Returns(beginHeader);
        _blockTree.FindHeader(end).Returns((BlockHeader?)null);

        // Act
        ResultWrapper<ulong[]> result = _rpcModule.XDPoS_getEpochNumbersBetween(begin, end);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetEpochNumbersBetween_ShouldReturnFail_WhenBeginGreaterThanEnd()
    {
        // Arrange
        ulong begin = 200;
        ulong end = 100;

        XdcBlockHeader beginHeader = Build.A.XdcBlockHeader().TestObject;
        beginHeader.Number = begin;

        XdcBlockHeader endHeader = Build.A.XdcBlockHeader().TestObject;
        endHeader.Number = end;

        _blockTree.FindHeader(begin).Returns(beginHeader);
        _blockTree.FindHeader(end).Returns(endHeader);

        // Act
        ResultWrapper<ulong[]> result = _rpcModule.XDPoS_getEpochNumbersBetween(begin, end);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetEpochNumbersBetween_ShouldReturnFail_WhenRangeExceedsLimit()
    {
        // Arrange
        ulong begin = 100;
        ulong end = 50_101;

        XdcBlockHeader beginHeader = Build.A.XdcBlockHeader().TestObject;
        beginHeader.Number = begin;

        XdcBlockHeader endHeader = Build.A.XdcBlockHeader().TestObject;
        endHeader.Number = end;

        _blockTree.FindHeader(begin).Returns(beginHeader);
        _blockTree.FindHeader(end).Returns(endHeader);

        // Act
        ResultWrapper<ulong[]> result = _rpcModule.XDPoS_getEpochNumbersBetween(begin, end);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetEpochNumbersBetween_ShouldReturnFail_WhenHeadersAreNotXdcHeaders()
    {
        // Arrange
        ulong begin = 100;
        ulong end = 200;

        BlockHeader beginHeader = Build.A.BlockHeader.TestObject;
        beginHeader.Number = begin;

        BlockHeader endHeader = Build.A.BlockHeader.TestObject;
        endHeader.Number = end;

        _blockTree.FindHeader(begin).Returns(beginHeader);
        _blockTree.FindHeader(end).Returns(endHeader);

        // Act
        ResultWrapper<ulong[]> result = _rpcModule.XDPoS_getEpochNumbersBetween(begin, end);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }


    /// <summary>
    /// Sets up a head block whose vote pool holds a single entry signed by two of three masternodes,
    /// and returns that entry's reference-client pool key.
    /// </summary>
    private string ArrangeLatestPoolStatus()
    {
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        header.Number = 100;

        _blockTree.Head.Returns(Build.A.Block.WithHeader(header).TestObject);

        Address[] masternodes = new[] { TestItem.AddressA, TestItem.AddressB, TestItem.AddressC };
        EpochSwitchInfo epochSwitchInfo = new(
            masternodes,
            Array.Empty<Address>(),
            Array.Empty<Address>(),
            new BlockRoundInfo(TestItem.KeccakA, 10, 100));

        _epochSwitchManager.GetEpochSwitchInfo(header).Returns(epochSwitchInfo);

        Dictionary<(ulong Round, Hash256 Hash), Dictionary<Address, Vote>> receivedVotes = [];
        Dictionary<Address, Vote> voteList = [];
        Vote vote1 = new(new BlockRoundInfo(TestItem.KeccakA, 10, 100), 0) { Signer = TestItem.AddressA };
        Vote vote2 = new(new BlockRoundInfo(TestItem.KeccakA, 10, 100), 0) { Signer = TestItem.AddressB };
        voteList[TestItem.AddressA] = vote1;
        voteList[TestItem.AddressB] = vote2;
        receivedVotes[(10UL, TestItem.KeccakA)] = voteList;

        _votesManager.GetReceivedVotes().Returns(receivedVotes);
        _timeoutCertificateManager.GetReceivedTimeouts().Returns(new Dictionary<(ulong, Hash256), Dictionary<Address, Timeout>>());

        return $"10:0:100:{TestItem.KeccakA}";
    }

    [Test]
    public void GetLatestPoolStatus_ShouldReturnSuccess_WhenValidState()
    {
        // Arrange
        ArrangeLatestPoolStatus();

        // Act
        ResultWrapper<PoolStatus> result = _rpcModule.XDPoS_getLatestPoolStatus();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data!.Vote, Is.Not.Null);
            Assert.That(result.Data.Timeout, Is.Not.Null);
        }
    }

    /// <summary>
    /// The response must carry the same structure as the reference client, which keys each bucket by its
    /// <c>PoolKey()</c> and returns only <c>vote</c> and <c>timeout</c>. Member names stay camelCase per
    /// this serializer's convention rather than the reference's PascalCase.
    /// </summary>
    [Test]
    public void GetLatestPoolStatus_ShouldMatchReferenceClientStructure_WhenPoolIsNotEmpty()
    {
        // Arrange
        string poolKey = ArrangeLatestPoolStatus();

        // Act
        PoolStatus poolStatus = _rpcModule.XDPoS_getLatestPoolStatus().Data;
        string json = new EthereumJsonSerializer().Serialize(poolStatus);

        // Assert
        //Serializing at all is the regression: a ValueTuple key threw and truncated the response mid-write
        Assert.That(json, Does.Contain($"\"{poolKey}\":"));

        using JsonDocument document = JsonDocument.Parse(json);
        List<string> members = [];
        foreach (JsonProperty member in document.RootElement.EnumerateObject())
        {
            members.Add(member.Name);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(members, Is.EquivalentTo(new[] { "vote", "timeout" }));

            Assert.That(poolStatus.Vote!.Keys, Is.EquivalentTo(new[] { poolKey }));
        }
        SignerTypes bucket = poolStatus.Vote[poolKey];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bucket.CurrentNumber, Is.EqualTo(2));
            Assert.That(bucket.CurrentSigners, Is.EquivalentTo(new[] { TestItem.AddressA, TestItem.AddressB }));
            Assert.That(bucket.MissingSigners, Is.EquivalentTo(new[] { TestItem.AddressC }));
            Assert.That(poolStatus.Timeout, Is.Empty);
        }
    }

    [Test]
    public void GetLatestPoolStatus_ShouldReturnFail_WhenNoHead()
    {
        // Arrange
        _blockTree.Head.Returns((Block?)null);

        // Act
        ResultWrapper<PoolStatus> result = _rpcModule.XDPoS_getLatestPoolStatus();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetLatestPoolStatus_ShouldReturnFail_WhenHeaderIsNotXdcHeader()
    {
        // Arrange
        BlockHeader header = Build.A.BlockHeader.TestObject;
        _blockTree.Head.Returns(Build.A.Block.WithHeader(header).TestObject);

        // Act
        ResultWrapper<PoolStatus> result = _rpcModule.XDPoS_getLatestPoolStatus();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetLatestPoolStatus_ShouldReturnFail_WhenEpochSwitchInfoIsNull()
    {
        // Arrange
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        _blockTree.Head.Returns(Build.A.Block.WithHeader(header).TestObject);
        _epochSwitchManager.GetEpochSwitchInfo(header).Returns((EpochSwitchInfo?)null);

        // Act
        ResultWrapper<PoolStatus> result = _rpcModule.XDPoS_getLatestPoolStatus();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }


    [Test]
    public void GetMasternodesByNumber_ShouldReturnSuccess_WithLatestBlockParameter()
    {
        // Arrange
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        header.Number = 100;
        QuorumCertificate qc = new(new BlockRoundInfo(TestItem.KeccakA, 50, 100), null, 50);
        header.ExtraConsensusData = new ExtraFieldsV2(50, qc);

        _blockTree.Head.Returns(Build.A.Block.WithHeader(header).TestObject);

        IXdcReleaseSpec spec = XdcTestHelper.CreateXdcReleaseSpec(switchEpoch: 5, epochLength: 10, configsCount: 200);
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

        Address[] masternodes = new[] { TestItem.AddressA, TestItem.AddressB };
        Address[] penalties = new[] { TestItem.AddressC };
        Address[] standbynodes = new[] { TestItem.AddressD };

        EpochSwitchInfo epochSwitchInfo = new(
            masternodes,
            standbynodes,
            penalties,
            new BlockRoundInfo(TestItem.KeccakA, 50, 100));

        _epochSwitchManager.GetEpochSwitchInfo(header).Returns(epochSwitchInfo);

        // Act
        ResultWrapper<MasternodesStatus> result = _rpcModule.XDPoS_getMasternodesByNumber(BlockParameter.Latest);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data!.Masternodes, Is.EquivalentTo(masternodes));
            Assert.That(result.Data.Penalty, Is.EquivalentTo(penalties));
            Assert.That(result.Data.Standbynodes, Is.EquivalentTo(standbynodes));
            Assert.That(result.Data.Number, Is.EqualTo(100));
            Assert.That(result.Data.Round, Is.EqualTo((UInt256)50));
        }
    }

    /// <remarks>
    /// Once the per-role reward tiers are active the stake-descending standby pool splits into protectors, observers
    /// and the remaining standby nodes, with the caps of the block's round, and each empty tier is omitted as in
    /// XDPoSChain's <c>omitempty</c>. Before that the protector and observer fields are absent and the standby
    /// fields are always present.
    /// </remarks>
    [TestCase(false, 4, 0, 0, 4)]
    [TestCase(false, 0, 0, 0, 0)]
    [TestCase(true, 4, 2, 1, 1)]
    [TestCase(true, 2, 2, 0, 0)]
    [TestCase(true, 0, 0, 0, 0)]
    public void GetMasternodesByNumber_ShouldSplitStandbyPool_OnlyWhenRewardTiersAreActive(
        bool tiersActive, int poolSize, int protectorCount, int observerCount, int standbyCount)
    {
        XdcBlockHeader header = Build.A.XdcBlockHeader()
            .WithNumber(100)
            .WithExtraConsensusData(new ExtraFieldsV2(50, Build.A.QuorumCertificate().TestObject))
            .TestObject;
        _blockTree.Head.Returns(Build.A.Block.WithHeader(header).TestObject);

        IXdcReleaseSpec spec = XdcTestHelper.CreateXdcReleaseSpec(switchEpoch: 5, epochLength: 10);
        spec.V2Configs =
        [
            new V2ConfigParams { SwitchRound = 0, MaxMasternodes = 108, MaxProtectorNodes = 1, MaxObserverNodes = 0 },
            new V2ConfigParams { SwitchRound = 40, MaxMasternodes = 108, MaxProtectorNodes = 2, MaxObserverNodes = 1 },
        ];
        spec.IsTipUpgradeRewardEnabled = tiersActive;
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

        Address[] standbyPool = new[] { TestItem.AddressC, TestItem.AddressD, TestItem.AddressE, TestItem.AddressF }[..poolSize];
        _epochSwitchManager.GetEpochSwitchInfo(header).Returns(new EpochSwitchInfo(
            [TestItem.AddressA], standbyPool, [TestItem.AddressB], new BlockRoundInfo(header.Hash!, 50, 100)));

        ResultWrapper<MasternodesStatus> result = _rpcModule.XDPoS_getMasternodesByNumber(BlockParameter.Latest);

        using JsonDocument json = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(result.Data));
        AssertTier(json.RootElement, "protectorLen", "protectornodes", standbyPool[..protectorCount], protectorCount > 0);
        AssertTier(json.RootElement, "observerLen", "observernodes",
            standbyPool[protectorCount..(protectorCount + observerCount)], observerCount > 0);
        AssertTier(json.RootElement, "standbynodesLen", "standbynodes",
            standbyPool[(protectorCount + observerCount)..], !tiersActive || standbyCount > 0);

        static void AssertTier(JsonElement root, string lengthKey, string nodesKey, Address[] expected, bool present)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(root.TryGetProperty(lengthKey, out JsonElement length), Is.EqualTo(present), lengthKey);
                Assert.That(root.TryGetProperty(nodesKey, out JsonElement nodes), Is.EqualTo(present), nodesKey);
                if (present)
                {
                    Assert.That(length.GetInt32(), Is.EqualTo(expected.Length), lengthKey);
                    Assert.That(nodes.EnumerateArray().Select(static node => node.GetString()), Is.EqualTo(expected.Select(static address => address.ToString())), nodesKey);
                }
            }
        }
    }

    [Test]
    public void GetMasternodesByNumber_ShouldResolveFinalizedBlock_FromTheCommittedTip()
    {
        XdcBlockHeader finalizedHeader = ArrangeChainWithFinalizedTip()[FinalizedBlockNumber];

        IXdcReleaseSpec spec = XdcTestHelper.CreateXdcReleaseSpec(switchEpoch: 5, epochLength: 10, configsCount: 200);
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

        Address[] masternodes = new[] { TestItem.AddressA };
        EpochSwitchInfo epochSwitchInfo = new(
            masternodes,
            Array.Empty<Address>(),
            Array.Empty<Address>(),
            new BlockRoundInfo(finalizedHeader.Hash!, FinalizedBlockNumber, (long)FinalizedBlockNumber));

        _epochSwitchManager.GetEpochSwitchInfo(finalizedHeader).Returns(epochSwitchInfo);

        ResultWrapper<MasternodesStatus> result = _rpcModule.XDPoS_getMasternodesByNumber(BlockParameter.Finalized);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data!.Number, Is.EqualTo(FinalizedBlockNumber));
            Assert.That(result.Data.Round, Is.EqualTo((UInt256)FinalizedBlockNumber));
            Assert.That(result.Data.Masternodes, Is.EquivalentTo(masternodes));
        }
    }

    [Test]
    public void BlockNumberMethods_ShouldReturnFail_WhenFinalizedBlockNotFound()
    {
        _blockTree.FinalizedHash.Returns((Hash256?)null);

        IResultWrapper[] results =
        [
            _rpcModule.XDPoS_getMasternodesByNumber(BlockParameter.Finalized),
            _rpcModule.XDPoS_getV2BlockByNumber(BlockParameter.Finalized),
            _rpcModule.XDPoS_getMissedRoundsInEpochByBlockNum(BlockParameter.Finalized)
        ];

        using (Assert.EnterMultipleScope())
        {
            foreach (IResultWrapper result in results)
            {
                Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
                Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
            }
        }
    }

    [Test]
    public void GetMasternodesByNumber_ShouldReturnFail_WhenInvalidBlockNumber()
    {
        // Arrange
        BlockParameter blockParameter = new(ulong.MaxValue);

        // Act
        ResultWrapper<MasternodesStatus> result = _rpcModule.XDPoS_getMasternodesByNumber(blockParameter);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetMasternodesByNumber_ShouldReturnFail_WhenHeaderNotFound()
    {
        // Arrange
        BlockParameter blockParameter = new(100);
        _blockTree.FindHeader(100).Returns((BlockHeader?)null);

        // Act
        ResultWrapper<MasternodesStatus> result = _rpcModule.XDPoS_getMasternodesByNumber(blockParameter);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetMasternodesByNumber_ShouldReturnFail_WhenHeaderIsNotXdcHeader()
    {
        // Arrange
        BlockParameter blockParameter = new(100);
        BlockHeader header = Build.A.BlockHeader.TestObject;
        header.Number = 100;
        _blockTree.FindHeader(100).Returns(header);

        // Act
        ResultWrapper<MasternodesStatus> result = _rpcModule.XDPoS_getMasternodesByNumber(blockParameter);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetMasternodesByNumber_ShouldReturnFail_WhenNoConsensusData()
    {
        // Arrange
        BlockParameter blockParameter = new(100);
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        header.Number = 100;
        header.ExtraConsensusData = null;

        _blockTree.FindHeader(100).Returns(header);

        // Act
        ResultWrapper<MasternodesStatus> result = _rpcModule.XDPoS_getMasternodesByNumber(blockParameter);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }


    [TestCase(null, false)]
    [TestCase(100UL, false)]
    [TestCase(99UL, false)]
    [TestCase(98UL, true)]
    [TestCase(97UL, true)]
    public void GetV2BlockByNumber_ShouldReportCommitted_OnlyUpToFinalizedBlock(ulong? blockNumber, bool expectedCommitted)
    {
        ArrangeChainWithFinalizedTip();

        ResultWrapper<V2BlockInfo> result = _rpcModule.XDPoS_getV2BlockByNumber(
            blockNumber is null ? BlockParameter.Latest : new BlockParameter(blockNumber.Value));

        AssertCommitted(result, expectedCommitted);
    }

    /// <remarks>
    /// The XDC relayer reads the checkpoint tip with <c>XDPoS_getV2BlockByNumber("committed")</c>, so the tag has to
    /// survive the JSON-RPC parameter parsing, not only the module call.
    /// </remarks>
    [TestCase("committed", FinalizedBlockNumber)]
    [TestCase("finalized", FinalizedBlockNumber)]
    [TestCase("latest", HeadBlockNumber)]
    [TestCase("0x61", FinalizedBlockNumber - 1)]
    public async Task GetV2BlockByNumber_ShouldResolveBlockTag_OverJsonRpc(string blockTag, ulong expectedNumber)
    {
        ArrangeChainWithFinalizedTip();
        XdcBlockParameterConverter.Register();

        string json = await RpcTest.TestSerializedRequest<IXdcRpcModule>(_rpcModule, "XDPoS_getV2BlockByNumber", blockTag);

        using JsonDocument response = JsonDocument.Parse(json);
        JsonElement result = response.RootElement.GetProperty("result");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("number").GetString(), Is.EqualTo($"0x{expectedNumber:x}"));
            Assert.That(result.GetProperty("committed").GetBoolean(), Is.EqualTo(expectedNumber <= FinalizedBlockNumber));
        }
    }

    [TestCase(null, false)]
    [TestCase(99UL, false)]
    [TestCase(98UL, true)]
    public void GetV2BlockByHash_ShouldReportCommitted_OnlyUpToFinalizedBlock(ulong? blockNumber, bool expectedCommitted)
    {
        Dictionary<ulong, XdcBlockHeader> headers = ArrangeChainWithFinalizedTip();

        ResultWrapper<V2BlockInfo> result = _rpcModule.XDPoS_getV2BlockByHash(
            blockNumber is null ? BlockParameter.Latest : new BlockParameter(headers[blockNumber.Value].Hash!));

        AssertCommitted(result, expectedCommitted);
    }

    /// <remarks>The reference client reports the miner as <c>Coinbase.Hash()</c>: the address left-padded to 32 bytes.</remarks>
    [Test]
    public void GetV2BlockByNumber_ShouldReportMinerAsLeftPaddedHash()
    {
        XdcBlockHeader head = ArrangeChainWithFinalizedTip()[HeadBlockNumber];
        Address miner = TestItem.AddressA;
        head.Beneficiary = miner;

        ResultWrapper<V2BlockInfo> result = _rpcModule.XDPoS_getV2BlockByNumber(BlockParameter.Latest);

        Assert.That(result.Data?.Miner, Is.EqualTo(new Hash256(Bytes.Concat(new byte[12], miner.Bytes))));
    }

    [TestCase("xdc.json", "0x8c0faeb5C6bEd2129b8674F262Fd45c4e9468bee", "0xDE34dD0f536170993E8CFF639DdFfCF1A85D3E53", "0x16c63b79f9C8784168103C0b74E6A59EC2de4a02", "0x7d761afd7ff65a79e4173897594a194e3c506e57")]
    [TestCase("xdc-testnet.json", "0x0E2C88753131CE01c7551B726b28BFD04e44003F", "0x14B2Bf043b9c31827A472CE4F94294fE9a6277e0", "0xA1996F69f47ba14Cb7f661010A7C31974277958c", "0x28d7fC2Cf5c18203aaCD7459EFC6Af0643C97bE8")]
    public void NetworkInformation_ShouldReportRegistrationContracts_FromChainSpec(
        string chainSpecFile, string xdczAddress, string xdcxListingAddress, string relayerRegistrationAddress, string lendingAddress)
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance)
            .LoadEmbeddedOrFromFile($"chainspec/{chainSpecFile}");
        XdcChainSpecEngineParameters engineParameters =
            chainSpec.EngineChainSpecParametersProvider.GetChainSpecParameters<XdcChainSpecEngineParameters>();
        _specProvider = new XdcChainSpecBasedSpecProvider(chainSpec, engineParameters, LimboLogs.Instance);

        NetworkInformation info = CreateRpcModule(new XdcHeaderDecoder()).XDPoS_networkInformation().Data;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(info.XDCValidatorAddress, Is.EqualTo(new Address("0x0000000000000000000000000000000000000088")));
            Assert.That(info.XDCZAddress, Is.EqualTo(new Address(xdczAddress)));
            Assert.That(info.XDCXListingAddress, Is.EqualTo(new Address(xdcxListingAddress)));
            Assert.That(info.RelayerRegistrationAddress, Is.EqualTo(new Address(relayerRegistrationAddress)));
            Assert.That(info.LendingAddress, Is.EqualTo(new Address(lendingAddress)));
        }
    }

    [Test]
    public void NetworkInformation_ShouldReportZeroAddress_ForUnsetRegistrationContracts()
    {
        IXdcReleaseSpec spec = XdcTestHelper.CreateXdcReleaseSpec();
        spec.TRC21IssuerSMC = TestItem.AddressA;
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

        NetworkInformation info = _rpcModule.XDPoS_networkInformation().Data;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(info.XDCZAddress, Is.EqualTo(TestItem.AddressA));
            Assert.That(info.XDCXListingAddress, Is.EqualTo(Address.Zero));
            Assert.That(info.RelayerRegistrationAddress, Is.EqualTo(Address.Zero));
            Assert.That(info.LendingAddress, Is.EqualTo(Address.Zero));
        }
    }

    [Test]
    public void GetV2BlockByHash_ShouldNotReportCommitted_ForBlockOffTheCanonicalChain()
    {
        ArrangeChainWithFinalizedTip();

        XdcBlockHeader forkHeader = Build.A.XdcBlockHeader()
            .WithNumber(FinalizedBlockNumber)
            .WithParentHash(TestItem.KeccakA)
            .WithExtraConsensusData(new ExtraFieldsV2(FinalizedBlockNumber, Build.A.QuorumCertificate().TestObject))
            .TestObject;

        _blockTree.FindHeader(forkHeader.Hash!).Returns(forkHeader);
        _blockTree.IsMainChain(forkHeader).Returns(false);

        ResultWrapper<V2BlockInfo> result = _rpcModule.XDPoS_getV2BlockByHash(new BlockParameter(forkHeader.Hash!));

        AssertCommitted(result, false);
    }

    [Test]
    public void GetV2BlockByNumber_ShouldReturnError_WhenNoFinalizedBlock()
    {
        ArrangeChainWithFinalizedTip();
        _blockTree.FinalizedHash.Returns((Hash256?)null);

        ResultWrapper<V2BlockInfo> result = _rpcModule.XDPoS_getV2BlockByNumber(BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data!.Committed, Is.False);
            Assert.That(result.Data.Error, Is.Not.Null);
        }
    }

    /// <remarks>
    /// The XDC checkpoint contract hashes <c>EncodedRLP</c> as the block hash, so a subnet node must encode with the
    /// subnet layout, which carries <c>NextValidators</c>.
    /// </remarks>
    [Test]
    public void GetV2BlockByNumber_ShouldEncodeSubnetHeaderMatchingItsHash()
    {
        XdcSubnetBlockHeader header = Build.A.XdcSubnetBlockHeader()
            .WithNextValidators([TestItem.AddressA, TestItem.AddressB])
            .WithGeneratedExtraConsensusData(1)
            .TestObject;
        header.Hash = header.CalculateHash().ToHash256();
        _blockTree.FindHeader(header.Number).Returns(header);
        _blockTree.IsMainChain(header).Returns(true);
        _blockTree.FinalizedHash.Returns(header.Hash);
        _blockTree.LastFinalizedBlockLevel.Returns(header.Number);

        ResultWrapper<V2BlockInfo> result = CreateRpcModule(new XdcSubnetHeaderDecoder())
            .XDPoS_getV2BlockByNumber(new BlockParameter(header.Number));

#pragma warning disable NUnit2045 // The nullable value must be checked before accessing its contents.
        Assert.That(result.Data?.EncodedRLP, Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(Keccak.Compute(Convert.FromBase64String(result.Data!.EncodedRLP!)), Is.EqualTo(header.Hash));
    }

    /// <summary>
    /// Sets up a chain whose head is two rounds ahead of the committed (finalized) tip, as the XDPoS 2.0 commit rule
    /// leaves it. Each header carries its own block number as its round.
    /// </summary>
    /// <returns>The headers of the chain, keyed by block number.</returns>
    private Dictionary<ulong, XdcBlockHeader> ArrangeChainWithFinalizedTip()
    {
        Dictionary<ulong, XdcBlockHeader> headers = [];
        for (ulong number = FinalizedBlockNumber - 1; number <= HeadBlockNumber; number++)
        {
            XdcBlockHeader header = Build.A.XdcBlockHeader()
                .WithNumber(number)
                .WithExtraConsensusData(new ExtraFieldsV2(number, Build.A.QuorumCertificate().TestObject))
                .TestObject;

            headers[number] = header;
            _blockTree.FindHeader(number).Returns(header);
            _blockTree.FindHeader(header.Hash!).Returns(header);
            _blockTree.FindHeader(header.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded).Returns(header);
            _blockTree.IsMainChain(header).Returns(true);
        }

        _blockTree.Head.Returns(Build.A.Block.WithHeader(headers[HeadBlockNumber]).TestObject);
        _blockTree.FinalizedHash.Returns(headers[FinalizedBlockNumber].Hash);
        _blockTree.LastFinalizedBlockLevel.Returns(FinalizedBlockNumber);

        return headers;
    }

    private static void AssertCommitted(ResultWrapper<V2BlockInfo> result, bool expectedCommitted)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data!.Committed, Is.EqualTo(expectedCommitted));
            Assert.That(result.Data.Error, Is.Null);
        }
    }

    [Test]
    public void GetSigners_ShouldReturnSuccess_WithLatestBlockParameter()
    {
        // Arrange
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        header.Number = 100;
        header.Hash = Keccak.OfAnEmptySequenceRlp;

        _blockTree.Head.Returns(Build.A.Block.WithHeader(header).TestObject);

        IXdcReleaseSpec spec = XdcTestHelper.CreateXdcReleaseSpec(switchEpoch: 5, epochLength: 10, configsCount: 200);
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

        Address[] expectedSigners = new[] { TestItem.AddressA, TestItem.AddressB };
        Snapshot snapshot = new(header.Number, header.Hash!, expectedSigners);

        _snapshotManager.GetSnapshotByBlockNumber(100, spec).Returns(snapshot);

        // Act
        ResultWrapper<Address[]> result = _rpcModule.XDPoS_getSigners(BlockParameter.Latest);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.EquivalentTo(expectedSigners));
        }
    }

    [Test]
    public void GetSigners_ShouldReturnSuccess_WithSpecificBlockNumber()
    {
        // Arrange
        BlockParameter blockParameter = new(50);
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        header.Number = 50;
        header.Hash = Keccak.OfAnEmptySequenceRlp;

        _blockTree.FindHeader(50).Returns(header);

        IXdcReleaseSpec spec = XdcTestHelper.CreateXdcReleaseSpec(switchEpoch: 5, epochLength: 10, configsCount: 200);
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

        Address[] expectedSigners = new[] { TestItem.AddressA };
        Snapshot snapshot = new(header.Number, header.Hash!, expectedSigners);

        _snapshotManager.GetSnapshotByBlockNumber(50, spec).Returns(snapshot);

        // Act
        ResultWrapper<Address[]> result = _rpcModule.XDPoS_getSigners(blockParameter);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.EquivalentTo(expectedSigners));
        }
    }

    [Test]
    public void GetSigners_ShouldReturnFail_WhenInvalidBlockNumber()
    {
        // Arrange
        BlockParameter blockParameter = new(ulong.MaxValue);

        // Act
        ResultWrapper<Address[]> result = _rpcModule.XDPoS_getSigners(blockParameter);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetSigners_ShouldReturnFail_WhenHeaderNotFound()
    {
        // Arrange
        BlockParameter blockParameter = new(100);
        _blockTree.FindHeader(100).Returns((BlockHeader?)null);

        // Act
        ResultWrapper<Address[]> result = _rpcModule.XDPoS_getSigners(blockParameter);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }


    [Test]
    public void GetMissedRoundsInEpochByBlockNum_RoundGap_ReturnsOnlySkippedRounds([Values] bool byFinalizedTag)
    {
        const long epochBlockNumber = 1800;
        const ulong epochRound = 900;
        XdcBlockHeader epochHeader = BuildHeader(epochBlockNumber, epochRound, Hash256.Zero);
        XdcBlockHeader block1801 = BuildHeader(1801, 901, epochHeader.Hash!);
        XdcBlockHeader block1802 = BuildHeader(1802, 902, block1801.Hash!);
        XdcBlockHeader block1803 = BuildHeader(1803, 905, block1802.Hash!);
        Address[] masternodes = [TestItem.AddressA, TestItem.AddressB, TestItem.AddressC];

        _blockTree.FindHeader(1803).Returns(block1803);
        _blockTree.FinalizedHash.Returns(block1803.Hash);
        _blockTree.FindHeader(block1803.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded).Returns(block1803);
        _blockTree.FindHeader(block1802.Hash!).Returns(block1802);
        _blockTree.FindHeader(block1801.Hash!).Returns(block1801);
        _blockTree.FindHeader(epochHeader.Hash!).Returns(epochHeader);
        _epochSwitchManager.GetEpochSwitchInfo(block1803).Returns(new EpochSwitchInfo(
            masternodes,
            [],
            [],
            new BlockRoundInfo(epochHeader.Hash!, epochRound, epochBlockNumber)));
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(XdcTestHelper.CreateXdcReleaseSpec(epochLength: 900));

        ResultWrapper<PublicApiMissedRoundsMetadata> result =
            _rpcModule.XDPoS_getMissedRoundsInEpochByBlockNum(byFinalizedTag ? BlockParameter.Finalized : new BlockParameter(1803));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        PublicApiMissedRoundsMetadata data = result.Data!;
        Assert.That(data.MissedRounds, Is.Not.Null);
        MissedRoundInfo[] missedRounds = data.MissedRounds!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(data.EpochRound, Is.EqualTo(epochRound));
            Assert.That(data.EpochBlockNumber, Is.EqualTo((UInt256)epochBlockNumber));
            Assert.That(missedRounds, Has.Length.EqualTo(2));
            Assert.That(missedRounds[0].Round, Is.EqualTo(903));
            Assert.That(missedRounds[0].Miner, Is.EqualTo(TestItem.AddressA));
            Assert.That(missedRounds[0].CurrentBlockHash, Is.EqualTo(block1803.Hash));
            Assert.That(missedRounds[0].CurrentBlockNum, Is.EqualTo((UInt256)1803));
            Assert.That(missedRounds[0].ParentBlockHash, Is.EqualTo(block1802.Hash));
            Assert.That(missedRounds[0].ParentBlockNum, Is.EqualTo((UInt256)1802));
            Assert.That(missedRounds[1].Round, Is.EqualTo(904));
            Assert.That(missedRounds[1].Miner, Is.EqualTo(TestItem.AddressB));
            Assert.That(missedRounds[1].CurrentBlockHash, Is.EqualTo(block1803.Hash));
            Assert.That(missedRounds[1].CurrentBlockNum, Is.EqualTo((UInt256)1803));
            Assert.That(missedRounds[1].ParentBlockHash, Is.EqualTo(block1802.Hash));
            Assert.That(missedRounds[1].ParentBlockNum, Is.EqualTo((UInt256)1802));
        }
    }

    [Test]
    public void GetMissedRoundsInEpochByBlockNum_FirstEpoch_TreatsSwitchBlockWithoutExtraDataAsRoundZero()
    {
        XdcBlockHeader genesis = Build.A.XdcBlockHeader().WithNumber(0).TestObject;
        XdcBlockHeader block1 = BuildHeader(1, 2, genesis.Hash!);
        XdcBlockHeader block2 = BuildHeader(2, 3, block1.Hash!);
        Address[] masternodes = [TestItem.AddressA, TestItem.AddressB, TestItem.AddressC];

        _blockTree.FindHeader(2).Returns(block2);
        _blockTree.FindHeader(block1.Hash!).Returns(block1);
        _blockTree.FindHeader(genesis.Hash!).Returns(genesis);
        _epochSwitchManager.GetEpochSwitchInfo(block2).Returns(new EpochSwitchInfo(
            masternodes,
            [],
            [],
            new BlockRoundInfo(genesis.Hash!, 0, 0)));
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(XdcTestHelper.CreateXdcReleaseSpec(epochLength: 900, switchBlock: 0));

        ResultWrapper<PublicApiMissedRoundsMetadata> result =
            _rpcModule.XDPoS_getMissedRoundsInEpochByBlockNum(new BlockParameter(2));

        Assert.That(result.Result, Is.EqualTo(Result.Success));
        MissedRoundInfo[] missedRounds = result.Data!.MissedRounds!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(missedRounds, Has.Length.EqualTo(1));
            Assert.That(missedRounds[0].Round, Is.EqualTo(1));
            Assert.That(missedRounds[0].Miner, Is.EqualTo(TestItem.AddressB));
            Assert.That(missedRounds[0].ParentBlockHash, Is.EqualTo(genesis.Hash));
        }
    }

    private static XdcBlockHeader BuildHeader(ulong number, ulong round, Hash256 parentHash) =>
        Build.A.XdcBlockHeader()
            .WithNumber(number)
            .WithParentHash(parentHash)
            .WithExtraConsensusData(new ExtraFieldsV2(round, Build.A.QuorumCertificate().TestObject))
            .TestObject;

    [Test]
    public void GetMissedRoundsInEpochByBlockNum_ShouldReturnFail_WhenInvalidBlockNumber()
    {
        // Arrange
        BlockParameter blockParameter = new(ulong.MaxValue);

        // Act
        ResultWrapper<PublicApiMissedRoundsMetadata> result = _rpcModule.XDPoS_getMissedRoundsInEpochByBlockNum(blockParameter);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetMissedRoundsInEpochByBlockNum_ShouldReturnFail_WhenHeaderNotFound()
    {
        // Arrange
        BlockParameter blockParameter = new(100);
        _blockTree.FindHeader(100).Returns((BlockHeader?)null);

        // Act
        ResultWrapper<PublicApiMissedRoundsMetadata> result = _rpcModule.XDPoS_getMissedRoundsInEpochByBlockNum(blockParameter);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetMissedRoundsInEpochByBlockNum_ShouldReturnFail_WhenHeaderIsNotXdcHeader()
    {
        // Arrange
        BlockParameter blockParameter = new(100);
        BlockHeader header = Build.A.BlockHeader.TestObject;
        header.Number = 100;
        _blockTree.FindHeader(100).Returns(header);

        // Act
        ResultWrapper<PublicApiMissedRoundsMetadata> result = _rpcModule.XDPoS_getMissedRoundsInEpochByBlockNum(blockParameter);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetRewardByAccount_ShouldReturnSuccess_WhenRewardsExist()
    {
        // Arrange
        Address account = TestItem.AddressA;
        Address owner = TestItem.AddressB;
        Address foundation = TestItem.AddressC;
        const ulong begin = 100;
        const ulong end = 200;
        const ulong epoch1 = 120;
        const ulong epoch2 = 180;

        XdcBlockHeader beginHeader = Build.A.XdcBlockHeader().WithNumber(begin).TestObject;
        XdcBlockHeader endHeader = Build.A.XdcBlockHeader().WithNumber(end).TestObject;

        _blockTree.FindHeader(begin).Returns(beginHeader);
        _blockTree.FindHeader(end).Returns(endHeader);

        EpochSwitchInfo[] epochSwitchInfos =
        [
            new EpochSwitchInfo(Array.Empty<Address>(), Array.Empty<Address>(), Array.Empty<Address>(), new BlockRoundInfo(TestItem.KeccakA, 1, (long)epoch1)),
            new EpochSwitchInfo(Array.Empty<Address>(), Array.Empty<Address>(), Array.Empty<Address>(), new BlockRoundInfo(TestItem.KeccakB, 2, (long)epoch2)),
        ];

        XdcEpochRewards emptyEpochBreakdown = new()
        {
            Signers = new()
            {
                [owner.ToString()] = new XdcRewardLog
                {
                    Reward = "99",
                    Sign = 1,
                },
            },
        };
        XdcEpochRewards rewardedEpochBreakdown = new()
        {
            Signers = new()
            {
                [account.ToString()] = new XdcRewardLog
                {
                    Reward = "20",
                    Sign = 5,
                },
            },
            Rewards = new()
            {
                [account.ToString()] = new()
                {
                    [owner.ToString()] = "18",
                    [foundation.ToString()] = "2",
                },
            },
        };

        _epochSwitchManager.GetEpochSwitchInfoBetween(beginHeader, endHeader).Returns(epochSwitchInfos);
        _rewardsStore.TryGetEpochRewards(TestItem.KeccakA, out Arg.Any<XdcEpochRewards?>())
            .Returns(callInfo =>
            {
                callInfo[1] = emptyEpochBreakdown;
                return true;
            });
        _rewardsStore.TryGetEpochRewards(TestItem.KeccakB, out Arg.Any<XdcEpochRewards?>())
            .Returns(callInfo =>
            {
                callInfo[1] = rewardedEpochBreakdown;
                return true;
            });

        // Act
        ResultWrapper<AccountRewardResponse> result = _rpcModule.XDPoS_getRewardByAccount(account, begin, end);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
#pragma warning disable NUnit2045 // The nullable value must be checked before accessing its contents.
        Assert.That(result.Data!.EpochRewards, Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(result.Data.EpochRewards!.Length, Is.EqualTo(2));
        Assert.That(result.Data.Total, Is.Not.Null);
        Assert.That(result.Data.EpochRewards![1].DelegatedReward, Is.Not.Null);
        Assert.That(result.Data.Total!.TotalDelegatedReward, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.EpochRewards[0].AccountStatus, Is.EqualTo(""));
            Assert.That(result.Data.EpochRewards[0].AccountReward, Is.Null);
            Assert.That(result.Data.EpochRewards[1].AccountStatus, Is.EqualTo(XdcConstants.RpcAccountStatusMasternode));
            Assert.That(result.Data.EpochRewards[1].AccountReward, Is.EqualTo((UInt256)20));
            Assert.That(result.Data.EpochRewards[1].DelegatedReward![owner.ToString()], Is.EqualTo((UInt256)18));
            Assert.That(result.Data.EpochRewards[1].DelegatedReward![foundation.ToString()], Is.EqualTo((UInt256)2));
            Assert.That(result.Data.Total!.Address, Is.EqualTo(account));
            Assert.That(result.Data.Total.TotalAccountReward, Is.EqualTo((UInt256)20));
            Assert.That(result.Data.Total.TotalDelegatedReward![owner.ToString()], Is.EqualTo((UInt256)18));
            Assert.That(result.Data.Total.TotalDelegatedReward![foundation.ToString()], Is.EqualTo((UInt256)2));
        }
    }

    [TestCase(
        nameof(XdcEpochRewards.Signers),
        nameof(XdcEpochRewards.Rewards),
        XdcConstants.RpcAccountStatusMasternode)]
    [TestCase(
        nameof(XdcEpochRewards.SignersProtector),
        nameof(XdcEpochRewards.RewardsProtector),
        XdcConstants.RpcAccountStatusProtector)]
    [TestCase(
        nameof(XdcEpochRewards.SignersObserver),
        nameof(XdcEpochRewards.RewardsObserver),
        XdcConstants.RpcAccountStatusObserver)]
    public void BuildAccountEpochReward_Signer_ReturnsSignerAndDelegatedRewards(
        string signerSection,
        string rewardSection,
        string expectedStatus)
    {
        Address validator = Address.FromNumber(1);
        Address owner = Address.FromNumber(2);
        Address foundation = Address.FromNumber(3);
        const ulong epoch = 1795;

        XdcEpochRewards epochRewardData = new();
        GetSignerSection(epochRewardData, signerSection)[validator.ToString()] = new XdcRewardLog
        {
            Reward = "57000000000000000000",
            Sign = 59,
        };
        GetRewardSection(epochRewardData, rewardSection)[validator.ToString()] = new()
        {
            [owner.ToString()] = "51300000000000000000",
            [foundation.ToString()] = "5700000000000000000",
        };

        AccountEpochReward epochReward = epochRewardData.BuildAccountEpochReward(validator, epoch);

        Assert.That(epochReward.DelegatedReward, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(epochReward.EpochBlockNum, Is.EqualTo(epoch));
            Assert.That(epochReward.Address, Is.EqualTo(validator));
            Assert.That(epochReward.AccountStatus, Is.EqualTo(expectedStatus));
            Assert.That(epochReward.AccountReward, Is.EqualTo(UInt256.Parse("57000000000000000000")));
            Assert.That(epochReward.DelegatedReward![owner.ToString()], Is.EqualTo(UInt256.Parse("51300000000000000000")));
            Assert.That(epochReward.DelegatedReward![foundation.ToString()], Is.EqualTo(UInt256.Parse("5700000000000000000")));
        }
    }

    [Test]
    public void BuildAccountEpochReward_DelegateOnly_ReturnsEmptyEpochReward()
    {
        Address validator = Address.FromNumber(1);
        Address owner = Address.FromNumber(2);
        const ulong epoch = 1795;

        XdcEpochRewards epochRewardData = new()
        {
            Signers = new()
            {
                [validator.ToString()] = new XdcRewardLog
                {
                    Reward = "57000000000000000000",
                    Sign = 59,
                },
            },
            Rewards = new()
            {
                [validator.ToString()] = new()
                {
                    [owner.ToString()] = "51300000000000000000",
                },
            },
        };

        AccountEpochReward epochReward = epochRewardData.BuildAccountEpochReward(owner, epoch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(epochReward.EpochBlockNum, Is.EqualTo(epoch));
            Assert.That(epochReward.Address, Is.EqualTo(owner));
            Assert.That(epochReward.AccountStatus, Is.EqualTo(""));
            Assert.That(epochReward.AccountReward, Is.Null);
            Assert.That(epochReward.DelegatedReward, Is.Empty);
        }
    }

    [Test]
    public void GetRewardByAccount_ShouldReturnFail_WhenRewardsMissingForEpoch()
    {
        // Arrange
        Address account = TestItem.AddressA;
        const ulong begin = 100;
        const ulong end = 200;
        const ulong epoch = 120;

        XdcBlockHeader beginHeader = Build.A.XdcBlockHeader().WithNumber(begin).TestObject;
        XdcBlockHeader endHeader = Build.A.XdcBlockHeader().WithNumber(end).TestObject;

        _blockTree.FindHeader(begin).Returns(beginHeader);
        _blockTree.FindHeader(end).Returns(endHeader);

        EpochSwitchInfo[] epochSwitchInfos =
        [
            new EpochSwitchInfo(Array.Empty<Address>(), Array.Empty<Address>(), Array.Empty<Address>(), new BlockRoundInfo(TestItem.KeccakA, 1, (long)epoch)),
        ];

        _epochSwitchManager.GetEpochSwitchInfoBetween(beginHeader, endHeader).Returns(epochSwitchInfos);
        _rewardsStore.TryGetEpochRewards(TestItem.KeccakA, out Arg.Any<XdcEpochRewards?>())
            .Returns(false);

        // Act
        ResultWrapper<AccountRewardResponse> result = _rpcModule.XDPoS_getRewardByAccount(account, begin, end);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public void GetRewardByAccount_ShouldReturnFail_WhenHeaderIsNotXdcHeader()
    {
        // Arrange
        Address account = TestItem.AddressA;
        const ulong begin = 100;
        const ulong end = 200;

        BlockHeader beginHeader = Build.A.BlockHeader.WithNumber(begin).TestObject;
        BlockHeader endHeader = Build.A.BlockHeader.WithNumber(end).TestObject;

        _blockTree.FindHeader(begin).Returns(beginHeader);
        _blockTree.FindHeader(end).Returns(endHeader);

        // Act
        ResultWrapper<AccountRewardResponse> result = _rpcModule.XDPoS_getRewardByAccount(account, begin, end);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.Not.EqualTo(Result.Success));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    private static Dictionary<string, XdcRewardLog> GetSignerSection(XdcEpochRewards rewards, string section) =>
        section switch
        {
            nameof(XdcEpochRewards.Signers) => rewards.Signers,
            nameof(XdcEpochRewards.SignersProtector) => rewards.SignersProtector,
            nameof(XdcEpochRewards.SignersObserver) => rewards.SignersObserver,
            _ => throw new ArgumentOutOfRangeException(nameof(section), section, null)
        };

    private static Dictionary<string, Dictionary<string, string>> GetRewardSection(XdcEpochRewards rewards, string section) =>
        section switch
        {
            nameof(XdcEpochRewards.Rewards) => rewards.Rewards,
            nameof(XdcEpochRewards.RewardsProtector) => rewards.RewardsProtector,
            nameof(XdcEpochRewards.RewardsObserver) => rewards.RewardsObserver,
            _ => throw new ArgumentOutOfRangeException(nameof(section), section, null)
        };
}
