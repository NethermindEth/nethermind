// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Test;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Synchronization;
using Nethermind.Xdc.RPC;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Test.Helpers;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test.ModuleTests;

[TestFixture, Parallelizable(ParallelScope.All)]
public class XdcExtendedRpcModuleTests
{
    private const ulong MergeSignRange = 2;

    // The active forks are what XDPoSChain's ChainConfig.ActiveForks reports for TestnetChainConfig and
    // XDCMainnetChainConfig at the activation block, the fork ids what XdcForkIdConformanceTests pins.
    private static IEnumerable<TestCaseData> ConfigCases()
    {
        yield return new TestCaseData("xdc-testnet.json", XdcForkIdConformanceTests.TestnetGenesisHash, 90_000_000UL,
            84_733_000UL, "0x74a32537", null, null,
            new[]
            {
                "Berlin", "Byzantium", "Cancun", "Constantinople", "Denylist", "DynamicGasLimit", "EIP1559", "EIP158", "Gas2500x",
                "Gas50x", "Homestead", "Istanbul", "London", "Merge", "Petersburg", "Prague", "Shanghai", "SpuriousDragon",
                "TIP2019", "TIPFixedReward", "TIPIncreaseMasternodes", "TIPNoHalvingMNReward", "TIPProportionalReward",
                "TIPRandomize", "TIPSigning", "TIPTRC21Fee", "TIPUpgradePenalty", "TIPXDCX", "TIPXDCXCancellationFee",
                "TIPXDCXLending", "TangerineWhistle", "XDCxDisable", "XDPoSV2",
            },
            new[]
            {
                "ECREC", "SHA256", "RIPEMD160", "ID", "MODEXP", "BN256_ADD", "BN256_MUL", "BN256_PAIRING", "BLAKE2F",
                "KZG_POINT_EVALUATION", "BLS12_G1ADD", "BLS12_G1MSM", "BLS12_G2ADD", "BLS12_G2MSM", "BLS12_PAIRING_CHECK",
                "BLS12_MAP_FP_TO_G1", "BLS12_MAP_FP2_TO_G2",
            },
            new[] { "MASTERNODE_VOTING_SMC", "RANDOMIZE_SMC", "HISTORY_STORAGE_ADDRESS" })
            .SetName("Apothem past every fork");
        yield return new TestCaseData("xdc.json", XdcForkIdConformanceTests.MainnetGenesisHash, 80_370_000UL,
            80_370_000UL, "0x3c70f2df", 80_370_900UL, 98_802_000UL,
            new[]
            {
                "Berlin", "Byzantium", "Constantinople", "Denylist", "EIP158", "Gas50x", "Homestead", "Istanbul", "London",
                "Merge", "Petersburg", "Shanghai", "SpuriousDragon", "TIP2019", "TIPIncreaseMasternodes",
                "TIPNoHalvingMNReward", "TIPRandomize", "TIPSigning", "TIPTRC21Fee", "TIPXDCX", "TIPXDCXCancellationFee",
                "TIPXDCXLending", "TIPXDCXReceiver", "TangerineWhistle", "XDCxDisable", "XDPoSV2",
            },
            new[] { "ECREC", "SHA256", "RIPEMD160", "ID", "MODEXP", "BN256_ADD", "BN256_MUL", "BN256_PAIRING", "BLAKE2F" },
            new[]
            {
                "MASTERNODE_VOTING_SMC", "RANDOMIZE_SMC", "XDCX_ADDRESS", "TRADING_STATE_ADDRESS", "XDCX_LENDING_ADDRESS",
                "XDCX_LENDING_FINALIZED_TRADE_ADDRESS",
            })
            .SetName("Mainnet at the XDPoS 2.0 switch");
    }

    [TestCaseSource(nameof(ConfigCases))]
    public void XDPoS_getConfig_reports_the_configuration_active_at_the_head(
        string chainSpecFile, Hash256 genesisHash, ulong head,
        ulong expectedActivation, string expectedForkId, ulong? expectedNext, ulong? expectedLast,
        string[] expectedForks, string[] expectedPrecompiles, string[] expectedSystemContracts)
    {
        IXdcExtendedRpcModule module = CreateConfigModule(chainSpecFile, genesisHash, head);

        JsonNode config = module.XDPoS_getConfig().Data;

        JsonNode current = config["current"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(current["activationBlock"]!.GetValue<string>(), Is.EqualTo($"0x{expectedActivation:x}"));
            Assert.That(current["forkId"]!.GetValue<string>(), Is.EqualTo(expectedForkId));
            Assert.That(current["activeForks"]!.AsArray().Select(static fork => fork!.GetValue<string>()), Is.EqualTo(expectedForks));
            Assert.That(current["precompiles"]!.AsObject().Select(static p => p.Key), Is.EqualTo(expectedPrecompiles));
            Assert.That(current["systemContracts"]!.AsObject().Select(static c => c.Key), Is.EqualTo(expectedSystemContracts));
            Assert.That(config["next"]?["activationBlock"]?.GetValue<string>(), Is.EqualTo(expectedNext is { } next ? $"0x{next:x}" : null));
            Assert.That(config["last"]?["activationBlock"]?.GetValue<string>(), Is.EqualTo(expectedLast is { } last ? $"0x{last:x}" : null));
            Assert.That(config.AsObject().ContainsKey("next") && config.AsObject().ContainsKey("last"), Is.True, "next and last are always present");
        }
    }

    [Test]
    public async Task XDPoS_getSigningTxCountByEpoch_counts_each_signer_once_per_sign_slot_of_the_epoch()
    {
        // Epoch switches at 0, 6 and 10; with a merge sign range of 2 the epoch before block 10 has sign slots 8 and 6,
        // the previous epoch switch, which the walk includes as XDPoSChain does.
        SigningChain chain = new(lastBlock: 10, epochSwitches: [0, 6, 10]);
        chain.Sign(inBlock: 9, signedBlock: 8, TestItem.AddressA, TestItem.AddressB, TestItem.AddressA);
        chain.Sign(inBlock: 7, signedBlock: 6, TestItem.AddressA);
        // Block 4 is not in the epoch, and block 5, before the previous epoch switch, is not walked.
        chain.Sign(inBlock: 6, signedBlock: 4, TestItem.AddressC);
        chain.Sign(inBlock: 5, signedBlock: 8, TestItem.AddressC);
        // Block 10 opens the next epoch, so what it carries is not counted.
        chain.Sign(inBlock: 10, signedBlock: 8, TestItem.AddressC);

        string json = await RpcTest.TestSerializedRequest(chain.CreateModule(), "XDPoS_getSigningTxCountByEpoch", "0xa");

        JsonNode counts = JsonNode.Parse(json)!["result"]!;
        Assert.That(counts.AsObject().ToDictionary(static c => c.Key, static c => c.Value!.ToString()), Is.EquivalentTo(new Dictionary<string, string>
        {
            [TestItem.AddressA.ToString()] = "0x2",
            [TestItem.AddressB.ToString()] = "0x1",
        }), json);
    }

    [TestCase(0UL, MergeSignRange, TestName = "XDPoS_getSigningTxCountByEpoch_is_empty_for_genesis")]
    [TestCase(10UL, 0UL, TestName = "XDPoS_getSigningTxCountByEpoch_is_empty_without_sign_slots")]
    public void XDPoS_getSigningTxCountByEpoch_is_empty(ulong epochBlock, ulong mergeSignRange)
    {
        SigningChain chain = new(lastBlock: epochBlock, epochSwitches: [0, epochBlock], mergeSignRange);
        if (epochBlock > 0) chain.Sign(inBlock: epochBlock - 1, signedBlock: epochBlock - 2, TestItem.AddressA);

        ResultWrapper<Dictionary<Address, ulong>> result = chain.CreateModule().XDPoS_getSigningTxCountByEpoch(new BlockParameter(epochBlock));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Empty);
        }
    }

    [Test]
    public void XDPoS_getSigningTxCountByEpoch_fails_for_a_block_that_is_not_an_epoch_switch()
    {
        SigningChain chain = new(lastBlock: 10, epochSwitches: [0, 5, 10]);

        ResultWrapper<Dictionary<Address, ulong>> result = chain.CreateModule().XDPoS_getSigningTxCountByEpoch(new BlockParameter(9UL));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.Result.Error, Is.EqualTo("block 9 is not an epoch switch block"));
        }
    }

    [Test]
    public void XDPoS_getSigningTxCountByEpoch_reports_unavailable_history_for_a_missing_body()
    {
        SigningChain chain = new(lastBlock: 10, epochSwitches: [0, 5, 10]);
        chain.DropBody(7);

        ResultWrapper<Dictionary<Address, ulong>> result = chain.CreateModule().XDPoS_getSigningTxCountByEpoch(new BlockParameter(10UL));

        Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.PrunedHistoryUnavailable));
    }

    private static IXdcExtendedRpcModule CreateConfigModule(string chainSpecFile, Hash256 genesisHash, ulong head)
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile(chainSpecFile);
        XdcChainSpecEngineParameters engineParameters =
            chainSpec.EngineChainSpecParametersProvider.GetChainSpecParameters<XdcChainSpecEngineParameters>();
        XdcChainSpecBasedSpecProvider specProvider = new(chainSpec, engineParameters, LimboLogs.Instance);

        BlockHeader genesis = Build.A.BlockHeader.WithNumber(0).TestObject;
        genesis.Hash = genesisHash;
        ISyncServer syncServer = Substitute.For<ISyncServer>();
        syncServer.Genesis.Returns(genesis);

        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.WithHeader(Build.A.XdcBlockHeader().WithNumber(head).TestObject).TestObject);

        return new XdcExtendedRpcModule(
            blockTree,
            specProvider,
            new XdcForkInfo(specProvider, syncServer, engineParameters),
            engineParameters,
            Substitute.For<IEpochSwitchManager>(),
            Substitute.For<ISigningTxCache>(),
            Substitute.For<IEthereumEcdsa>());
    }

    /// <summary>A chain of headers whose signing transactions the test states block by block.</summary>
    private sealed class SigningChain
    {
        private readonly XdcBlockHeader[] _headers;
        private readonly Dictionary<ulong, List<Transaction>> _signingTxs = [];
        private readonly IBlockTree _blockTree = Substitute.For<IBlockTree>();
        private readonly IEpochSwitchManager _epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        private readonly ISpecProvider _specProvider = Substitute.For<ISpecProvider>();
        private readonly IXdcReleaseSpec _spec = XdcTestHelper.CreateXdcReleaseSpec();

        public SigningChain(ulong lastBlock, ulong[] epochSwitches, ulong mergeSignRange = MergeSignRange)
        {
            _headers = new XdcBlockHeader[lastBlock + 1];
            for (ulong number = 0; number <= lastBlock; number++)
            {
                XdcBlockHeaderBuilder builder = Build.A.XdcBlockHeader().WithNumber(number);
                if (number > 0) builder.WithParentHash(_headers[number - 1].Hash!);
                XdcBlockHeader header = builder.TestObject;
                header.Hash = Keccak.Compute(number.ToBigEndianByteArrayWithoutLeadingZeros());
                _headers[number] = header;

                _blockTree.FindHeader(header.Hash, number).Returns(header);
                ulong blockNumber = number;
                _blockTree.FindBlock(header.Hash, number).Returns(_ => new Block(header,
                    new BlockBody(_signingTxs.TryGetValue(blockNumber, out List<Transaction>? txs) ? txs.ToArray() : [], [])));
                _epochSwitchManager.IsEpochSwitchAtBlock(header).Returns(epochSwitches.Contains(number));
            }

            _blockTree.Head.Returns(Build.A.Block.WithHeader(_headers[^1]).TestObject);
            _blockTree.FindHeader(Arg.Any<BlockParameter>(), Arg.Any<bool>())
                .Returns(call => _headers[(ulong)call.Arg<BlockParameter>().BlockNumber!.Value]);

            _spec.MergeSignRange = mergeSignRange;
            _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(_spec);
        }

        public void DropBody(ulong number) => _blockTree.FindBlock(_headers[number].Hash!, number).Returns((Block?)null);

        public void Sign(ulong inBlock, ulong signedBlock, params Address[] signers)
        {
            foreach (Address signer in signers)
            {
                Transaction tx = Build.A.Transaction
                    .To(_spec.BlockSignerContract)
                    .WithData(Bytes.Concat(XdcConstants.SignMethod, new byte[32], _headers[signedBlock].Hash!.BytesToArray()))
                    .TestObject;
                tx.SenderAddress = signer;
                (_signingTxs.TryGetValue(inBlock, out List<Transaction>? txs) ? txs : _signingTxs[inBlock] = []).Add(tx);
            }
        }

        public IXdcExtendedRpcModule CreateModule() => new XdcExtendedRpcModule(
            _blockTree,
            _specProvider,
            Substitute.For<IForkInfo>(),
            new XdcChainSpecEngineParameters(),
            _epochSwitchManager,
            new SigningTxCache(_blockTree, _specProvider),
            Substitute.For<IEthereumEcdsa>());
    }
}
