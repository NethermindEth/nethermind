// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Xdc.Spec;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

/// <summary>
/// Pins what our chain specs produce for the XDCX special-transaction path on both networks.
/// </summary>
[TestFixture, Parallelizable(ParallelScope.All)]
public class XdcChainSpecTests
{
    [Test]
    public void System_contract_addresses_are_deserialized([Values("xdc.json", "xdc-testnet.json")] string chainSpecFile)
    {
        XdcChainSpecEngineParameters engineParameters = EngineParameters(LoadChainSpec(chainSpecFile));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(engineParameters.MasternodeVotingContract, Is.EqualTo(new Address("0x0000000000000000000000000000000000000088")));
            Assert.That(engineParameters.BlockSignerContract, Is.EqualTo(new Address("0x0000000000000000000000000000000000000089")));
            Assert.That(engineParameters.RandomizeSMCBinary, Is.EqualTo(new Address("0x0000000000000000000000000000000000000090")));
            Assert.That(engineParameters.XDCXAddressBinary, Is.EqualTo(new Address("0x0000000000000000000000000000000000000091")));
            Assert.That(engineParameters.TradingStateAddressBinary, Is.EqualTo(new Address("0x0000000000000000000000000000000000000092")));
            Assert.That(engineParameters.XDCXLendingAddressBinary, Is.EqualTo(new Address("0x0000000000000000000000000000000000000093")));
            Assert.That(engineParameters.XDCXLendingFinalizedTradeAddressBinary, Is.EqualTo(new Address("0x0000000000000000000000000000000000000094")));
        }
    }

    [Test]
    public void XDCX_flags_flip_on_their_own_blocks([Values("xdc.json", "xdc-testnet.json")] string chainSpecFile)
    {
        ChainSpec chainSpec = LoadChainSpec(chainSpecFile);
        XdcChainSpecEngineParameters engineParameters = EngineParameters(chainSpec);
        XdcChainSpecBasedSpecProvider specProvider = new(chainSpec, engineParameters, LimboLogs.Instance);

        ulong activation = engineParameters.TipXDCX!.Value;
        ulong minerDisable = engineParameters.TIPXDCXMinerDisable!.Value;
        ulong receiverDisable = engineParameters.TIPXDCXReceiverDisable!.Value;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(specProvider.GetXdcSpec(activation - 1).IsTIPXDCXMiner, Is.False);
            Assert.That(specProvider.GetXdcSpec(activation).IsTIPXDCXMiner, Is.True);
            Assert.That(specProvider.GetXdcSpec(minerDisable - 1).IsTIPXDCXMiner, Is.True);
            Assert.That(specProvider.GetXdcSpec(minerDisable).IsTIPXDCXMiner, Is.False);

            Assert.That(specProvider.GetXdcSpec(activation - 1).IsTIPXDCXReceiver, Is.False);
            Assert.That(specProvider.GetXdcSpec(activation).IsTIPXDCXReceiver, Is.True);
            Assert.That(specProvider.GetXdcSpec(receiverDisable - 1).IsTIPXDCXReceiver, Is.True);
            Assert.That(specProvider.GetXdcSpec(receiverDisable).IsTIPXDCXReceiver, Is.False);
        }
    }

    // Apothem sets the post-TIPUpgradePenalty parole window in its v2 config and mainnet does not, where
    // PenaltyHandler falls back to a single epoch. Both feed a consensus rule, so pin what the files resolve to.
    [TestCase("xdc-testnet.json", 5UL)]
    [TestCase("xdc.json", 0UL)]
    public void Penalty_window_is_taken_from_the_v2_config(string chainSpecFile, ulong expectedLimitPenaltyEpoch)
    {
        ChainSpec chainSpec = LoadChainSpec(chainSpecFile);
        XdcChainSpecEngineParameters engineParameters = EngineParameters(chainSpec);
        XdcChainSpecBasedSpecProvider specProvider = new(chainSpec, engineParameters, LimboLogs.Instance);

        ulong latestRound = engineParameters.V2Configs[^1].SwitchRound;
        IXdcReleaseSpec spec = specProvider.GetXdcSpec(engineParameters.SwitchBlock + 1, latestRound);

        Assert.That(spec.LimitPenaltyEpoch, Is.EqualTo(expectedLimitPenaltyEpoch));
    }

    // The reference client's TestnetV2Configs: from round 27,400,500 Apothem admits up to 108 masternodes, which its
    // 102-validator epoch switch needs.
    [TestCase(27_400_499UL, 25, 3, 2)]
    [TestCase(27_400_500UL, 108, 432, 99999)]
    public void Apothem_node_caps_follow_the_v2_config(ulong round, int masternodes, int protectors, int observers)
    {
        ChainSpec chainSpec = LoadChainSpec("xdc-testnet.json");
        XdcChainSpecEngineParameters engineParameters = EngineParameters(chainSpec);
        XdcChainSpecBasedSpecProvider specProvider = new(chainSpec, engineParameters, LimboLogs.Instance);
        IXdcReleaseSpec spec = specProvider.GetXdcSpec(engineParameters.SwitchBlock + 1, round);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.MaxMasternodes, Is.EqualTo(masternodes));
            Assert.That(spec.MaxProtectorNodes, Is.EqualTo(protectors));
            Assert.That(spec.MaxObserverNodes, Is.EqualTo(observers));
        }
    }

    // The reference client's MainnetV2Configs: from round 17,579,700 mainnet waits 60 seconds before timing out a round.
    [TestCase(17_579_699UL, 10)]
    [TestCase(17_579_700UL, 60)]
    [TestCase(30_000_000UL, 60)]
    public void Mainnet_timeout_period_follows_the_v2_config(ulong round, int timeoutPeriod)
    {
        ChainSpec chainSpec = LoadChainSpec("xdc.json");
        XdcChainSpecEngineParameters engineParameters = EngineParameters(chainSpec);
        XdcChainSpecBasedSpecProvider specProvider = new(chainSpec, engineParameters, LimboLogs.Instance);
        IXdcReleaseSpec spec = specProvider.GetXdcSpec(engineParameters.SwitchBlock + 1, round);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.TimeoutPeriod, Is.EqualTo(timeoutPeriod));
            Assert.That(spec.CertificateThreshold, Is.EqualTo(0.667));
            Assert.That(spec.TimeoutSyncThreshold, Is.EqualTo(3));
            Assert.That(spec.MaxMasternodes, Is.EqualTo(108));
            Assert.That(spec.MinePeriod, Is.EqualTo(2UL));
        }
    }

    // The reference client's TestnetChainConfig.PragueBlock. Its PrecompiledContractsPrague adds EIP-2537 at 0x0b-0x11
    // and the point evaluation stub at 0x0a, which no earlier set has, EIP-4844 or not.
    [TestCase("xdc-testnet.json", 71_551_800UL, false)]
    [TestCase("xdc-testnet.json", 84_332_999UL, false)]
    [TestCase("xdc-testnet.json", 84_333_000UL, true)]
    [TestCase("xdc.json", 98_802_000UL, false)]
    public void Prague_activates_at_the_reference_block(string chainSpecFile, ulong block, bool prague)
    {
        ChainSpec chainSpec = LoadChainSpec(chainSpecFile);
        XdcChainSpecBasedSpecProvider specProvider = new(chainSpec, EngineParameters(chainSpec), LimboLogs.Instance);
        IReleaseSpec spec = specProvider.GetXdcSpec(block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.IsEip2028Enabled, Is.EqualTo(prague));
            Assert.That(spec.IsEip2537Enabled, Is.EqualTo(prague));
            Assert.That(spec.IsEip2935Enabled, Is.EqualTo(prague));
            Assert.That(spec.IsEip7623Enabled, Is.EqualTo(prague));
            Assert.That(spec.IsEip7702Enabled, Is.EqualTo(prague));
            for (byte precompile = 0x0a; precompile <= 0x11; precompile++)
            {
                Assert.That(spec.IsPrecompile(new Address($"0x{precompile:x40}")), Is.EqualTo(prague), $"precompile 0x{precompile:x2}");
            }
        }
    }

    // The reference client gates EIP-2565 modexp pricing, the London signer (typed transactions) and coinbase warming
    // on its EIP1559Block, not on Berlin, London or Shanghai, so these must flip together with EIP-1559.
    [TestCase("xdc.json", 98_800_200UL)]
    [TestCase("xdc-testnet.json", 71_550_000UL)]
    public void Berlin_and_Shanghai_eips_activate_with_eip1559(string chainSpecFile, ulong eip1559Block)
    {
        ChainSpec chainSpec = LoadChainSpec(chainSpecFile);
        XdcChainSpecBasedSpecProvider specProvider = new(chainSpec, EngineParameters(chainSpec), LimboLogs.Instance);

        using (Assert.EnterMultipleScope())
        {
            foreach ((ulong block, bool active) in new[] { (eip1559Block - 1, false), (eip1559Block, true) })
            {
                IReleaseSpec spec = specProvider.GetXdcSpec(block);
                Assert.That(spec.IsEip1559Enabled, Is.EqualTo(active), $"EIP-1559 at {block}");
                Assert.That(spec.IsEip2565Enabled, Is.EqualTo(active), $"EIP-2565 at {block}");
                Assert.That(spec.IsEip2930Enabled, Is.EqualTo(active), $"EIP-2930 at {block}");
                Assert.That(spec.IsEip3541Enabled, Is.EqualTo(active), $"EIP-3541 at {block}");
                Assert.That(spec.IsEip3651Enabled, Is.EqualTo(active), $"EIP-3651 at {block}");
            }
        }
    }

    // The reference client's TestnetChainConfig.TIPProportionalRewardBlock; mainnet has not scheduled it.
    [TestCase("xdc-testnet.json", 84_732_999UL, false)]
    [TestCase("xdc-testnet.json", 84_733_000UL, true)]
    [TestCase("xdc.json", 98_802_000UL, false)]
    public void Proportional_reward_activates_at_the_reference_block(string chainSpecFile, ulong block, bool proportional)
    {
        ChainSpec chainSpec = LoadChainSpec(chainSpecFile);
        XdcChainSpecBasedSpecProvider specProvider = new(chainSpec, EngineParameters(chainSpec), LimboLogs.Instance);

        Assert.That(specProvider.GetXdcSpec(block).IsTipProportionalRewardEnabled, Is.EqualTo(proportional));
    }

    // The reference client's TestnetChainConfig.TIPBaseFeeBurnBlock; mainnet has not scheduled it.
    [TestCase("xdc-testnet.json", 87_064_999UL, false)]
    [TestCase("xdc-testnet.json", 87_065_000UL, true)]
    [TestCase("xdc.json", 98_802_000UL, false)]
    public void Base_fee_burn_activates_at_the_reference_block(string chainSpecFile, ulong block, bool burned)
    {
        ChainSpec chainSpec = LoadChainSpec(chainSpecFile);
        XdcChainSpecBasedSpecProvider specProvider = new(chainSpec, EngineParameters(chainSpec), LimboLogs.Instance);

        Assert.That(specProvider.GetXdcSpec(block).IsTipBaseFeeBurnEnabled, Is.EqualTo(burned));
    }

    [Test]
    public void Base_fee_burn_requires_its_prerequisite_forks(
        [Values("eip1559Transition", "TipTrc21Fee", "Gas50xBlock")] string prerequisite,
        [Values(null, 87_064_999UL, 87_065_000UL, 87_065_001UL)] ulong? block)
    {
        JsonNode chainSpec = JsonNode.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "chainspec", "xdc-testnet.json")))!;
        JsonObject forks = (prerequisite == "eip1559Transition"
            ? chainSpec["params"]!
            : chainSpec["engine"]![XdcConstants.XDPoS]!["params"]!).AsObject();
        Assert.That(forks.Remove(prerequisite), Is.True);
        if (block is not null) forks[prerequisite] = block;

        using MemoryStream stream = new(Encoding.UTF8.GetBytes(chainSpec.ToJsonString()));
        ChainSpecLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);

        if (block <= 87_065_000UL)
            Assert.That(() => loader.Load(stream), Throws.Nothing);
        else
            Assert.That(() => loader.Load(stream), Throws.TypeOf<InvalidDataException>().With.Message.Contains("Unsupported fork ordering"));
    }

    [Test]
    public void Foundation_wallet_and_validator_order_forks_activate_at_their_blocks()
    {
        ChainSpec chainSpec = LoadTestnetWith(("TIPFoundationWallet", 90_000_000UL), ("newFoundationWalletAddr", NewFoundationWallet), ("TIPValidatorOrder", 91_000_000UL));
        XdcChainSpecEngineParameters parameters = EngineParameters(chainSpec);
        XdcChainSpecBasedSpecProvider specProvider = new(chainSpec, parameters, LimboLogs.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(specProvider.GetXdcSpec(89_999_999UL).FoundationWallet, Is.EqualTo(parameters.FoundationWalletAddr));
            Assert.That(specProvider.GetXdcSpec(90_000_000UL).FoundationWallet, Is.EqualTo(new Address(NewFoundationWallet)));
            Assert.That(specProvider.GetXdcSpec(90_999_999UL).IsTipValidatorOrderEnabled, Is.False);
            Assert.That(specProvider.GetXdcSpec(91_000_000UL).IsTipValidatorOrderEnabled, Is.True);
        }
    }

    // The proportional reward fork is at 84,733,000 and the current foundation wallet is 0x7462...cd5c.
    [TestCase(84_733_000UL, NewFoundationWallet, true)]
    [TestCase(84_732_999UL, NewFoundationWallet, false)]
    [TestCase(90_000_000UL, null, false)]
    [TestCase(90_000_000UL, "0x0000000000000000000000000000000000000000", false)]
    [TestCase(90_000_000UL, "0x746249c61f5832c5eed53172776b460491bdcd5c", false)]
    public void Foundation_wallet_fork_requires_a_new_address_and_the_reference_order(ulong block, string? newWallet, bool valid) =>
        Assert.That(() => LoadTestnetWith(("TIPFoundationWallet", block), ("newFoundationWalletAddr", newWallet)),
            valid ? Throws.Nothing : Throws.TypeOf<InvalidDataException>());

    private const string NewFoundationWallet = "0x00000000000000000000000000000000000000f1";

    private static ChainSpec LoadTestnetWith(params (string Name, JsonNode? Value)[] engineParameters)
    {
        JsonNode chainSpec = JsonNode.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "chainspec", "xdc-testnet.json")))!;
        JsonObject target = chainSpec["engine"]![XdcConstants.XDPoS]!["params"]!.AsObject();
        foreach ((string name, JsonNode? value) in engineParameters)
        {
            if (value is not null) target[name] = value;
        }

        using MemoryStream stream = new(Encoding.UTF8.GetBytes(chainSpec.ToJsonString()));
        return new ChainSpecLoader(new EthereumJsonSerializer(), LimboLogs.Instance).Load(stream);
    }

    private static ChainSpec LoadChainSpec(string chainSpecFile) =>
        new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile(chainSpecFile);

    private static XdcChainSpecEngineParameters EngineParameters(ChainSpec chainSpec) =>
        chainSpec.EngineChainSpecParametersProvider.GetChainSpecParameters<XdcChainSpecEngineParameters>();
}
