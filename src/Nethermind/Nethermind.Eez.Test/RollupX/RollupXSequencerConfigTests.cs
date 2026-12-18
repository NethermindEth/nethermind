// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Google.Protobuf;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.KeyStore.Config;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXSequencerConfigTests
{
    /// <summary>A native chain on 12 s L1 slots of six 2 s blocks.</summary>
    private static readonly EezChainRules NativeRollupX = EezChainRules.NativeRollupX(
        new RollupXSchedule(2, 6, new RollupXL1Reference(10200, 1, TestItem.KeccakA, 0, TestItem.KeccakB), 0), TestItem.AddressD);

    private static readonly ValueHash256 VerificationKey = Keccak.Compute("verification key").ValueHash256;

    [Test]
    public void EnsureSequencerConfig_RollupX_AppliesNoRollup0TimingOrCalldataBudget()
    {
        EezConfig config = SequencerConfig();
        (config.L1BlockTimeMs, config.L2BlockTimeSeconds, config.MaxPostBatchGas) = (5_000, 7, 100_000);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => EezTestProfiles.EnsureSequencerConfig(config, new KeyStoreConfig(), NativeRollupX), Throws.Nothing,
                "RollupX takes its grid from the genesis schedule and posts blobs, not calldata (rX:crates/eez-driver/src/timing.rs:204)");
            Assert.That(() => EezTestProfiles.EnsureSequencerConfig(config, new KeyStoreConfig(), EezChainRules.Rollup0),
                Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("timing"), "Rollup0 keeps its own slot timing rules");
        }
    }

    [TestCase("start", "start position", TestName = "EnsureSequencerConfig_RollupXWithoutStartPosition_RefusesToStart")]
    [TestCase("delay", "start delay", TestName = "EnsureSequencerConfig_RollupXDelayPastOneBlock_RefusesToStart")]
    [TestCase("proof", "proof time", TestName = "EnsureSequencerConfig_RollupXProofPastTheSlot_RefusesToStart")]
    [TestCase("builder", nameof(IEezConfig.L1BuilderRpcUrl), TestName = "EnsureSequencerConfig_RollupXWithoutBuilder_RefusesToStart")]
    [TestCase("poster", nameof(IEezConfig.PosterAddress), TestName = "EnsureSequencerConfig_RollupXWithoutPoster_RefusesWithTheCommonRule")]
    [TestCase("batch", "obsolete", TestName = "EnsureSequencerConfig_RollupXMaxBlocksPerBatch_IsObsolete")]
    [TestCase("mode", nameof(IEezConfig.SettlementPureL2Mode), TestName = "EnsureSequencerConfig_RollupXWithoutPureL2Mode_RefusesToStart")]
    [TestCase("MODE", nameof(IEezConfig.SettlementPureL2Mode), TestName = "EnsureSequencerConfig_RollupXPureL2ModeIsCaseSensitive")]
    [TestCase("interval", nameof(IEezConfig.SettlementPureL2IntervalMs), TestName = "EnsureSequencerConfig_RollupXIntervalWithoutMs_RefusesToStart")]
    [TestCase("general", nameof(IEezConfig.SettlementMaxUnsettledL2Blocks), TestName = "EnsureSequencerConfig_RollupXWithoutMaxUnsettled_RefusesToStart")]
    [TestCase("fullness", nameof(IEezConfig.SettlementBlobFullnessBps), TestName = "EnsureSequencerConfig_RollupXFullnessPastAllBlobs_RefusesToStart")]
    [TestCase("depth", "at least 155", TestName = "EnsureSequencerConfig_RollupXDepthBelowTheGeneralTrigger_RefusesToStart")]
    [TestCase("overflow", "overflowing", TestName = "EnsureSequencerConfig_RollupXOverflowingMaxUnsettled_RefusesToStart")]
    public void EnsureSequencerConfig_RollupXInvalid_RefusesToStart(string spoil, string rule)
    {
        EezConfig config = SequencerConfig();
        switch (spoil)
        {
            case "start": config.SettlementStartAfterBlock = 0; break;
            case "delay": config.SettlementStartDelayMs = 2_000; break;
            case "proof": config.ProofTimeMs = 12_000; break;
            case "builder": config.L1BuilderRpcUrl = null; break;
            case "poster": config.PosterAddress = null; break;
            case "batch": config.MaxBlocksPerBatch = 300; break;
            case "mode": config.SettlementPureL2Mode = null; break;
            case "MODE": config.SettlementPureL2Mode = "ALWAYS"; break;
            case "interval": config.SettlementPureL2Mode = "interval"; break;
            case "general": config.SettlementMaxUnsettledL2Blocks = 0; break;
            case "fullness": config.SettlementBlobFullnessBps = 10_001; break;
            case "depth": config.MaxSpeculativeDepth = 154; break;
            case "overflow": config.SettlementMaxUnsettledL2Blocks = ulong.MaxValue; break;
        }

        Assert.That(() => EezTestProfiles.EnsureSequencerConfig(config, new KeyStoreConfig(), NativeRollupX),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(rule),
            "EEZ_SETTLEMENT_START_AFTER_BLOCK and EEZ_L1_BUILDER_RPC_URL are required (rX:crates/eez-driver/src/timing.rs:219, rX:crates/eez-l1/src/config.rs:315)");
    }

    [TestCase(0UL, "always", 0UL, (ushort)0, TestName = "EnsureSequencerConfig_RollupXDepthZero_IsUnbounded")]
    [TestCase(155UL, "interval", 900_000UL, (ushort)10_000, TestName = "EnsureSequencerConfig_RollupXIntervalAndFullFullness_Start")]
    public void EnsureSequencerConfig_RollupXPolicy_Starts(ulong depth, string mode, ulong interval, ushort fullness)
    {
        EezConfig config = SequencerConfig();
        (config.MaxSpeculativeDepth, config.SettlementPureL2Mode, config.SettlementPureL2IntervalMs, config.SettlementBlobFullnessBps) = (depth, mode, interval, fullness);
        Assert.That(() => EezTestProfiles.EnsureSequencerConfig(config, new KeyStoreConfig(), NativeRollupX), Throws.Nothing,
            "rX:crates/eez-composer/src/settlement_policy/config.rs:39");
    }

    [Test]
    public void ValidateRoles_RollupXSequencer_LeavesTheTimingToTheSequencerCheck() =>
        Assert.That(() => EezTestProfiles.ValidateRoles(new EezConfig
        {
            FollowerEnabled = true,
            SequencerEnabled = true,
            L1ChainConfigPath = "l1.json",
            L1BeaconUrl = "http://127.0.0.1:5052",
            L1ChainId = 10200
        }, NativeRollupX), Throws.Nothing,
            "the sequencer's timing is checked with the rest of its configuration");

    [TestCase(true)]
    [TestCase(false)]
    public void ValidateRoles_CrossChain_RequiresTheSequencer(bool sequencer) =>
        Assert.That(() => EezTestProfiles.ValidateRoles(new EezConfig
        {
            FollowerEnabled = true,
            SequencerEnabled = sequencer,
            CrossChainEnabled = true,
            L1ChainConfigPath = "l1.json",
            L1BeaconUrl = "http://127.0.0.1:5052",
            L1ChainId = 10200
        }, NativeRollupX), sequencer
            ? Throws.Nothing
            : Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("CrossChainEnabled requires SequencerEnabled"));

    [Test]
    public void PublicInputsHash_RollupX_BindsTheBlobsAndThePostingBlock()
    {
        ProveRequest request = Request(RollupXPublicInputs.Instance, Blobs());
        BlobSettlement blobs = request.Blobs!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.PublicInputsHash(VerificationKey),
                Is.EqualTo(RollupXPostBatchProfile.PublicInputsHash(request.Batch, request.RollupId, VerificationKey, blobs.BlobHashes, blobs.Target)));
            Assert.That(() => Request(RollupXPublicInputs.Instance, null).PublicInputsHash(VerificationKey), Throws.TypeOf<EezSequencerException>(),
                "a RollupX window without blobs has no public inputs to sign");
        }
    }

    [Test]
    public void PublicInputsHash_Rollup0_IsChosenByTheSpecNotByTheBlobs()
    {
        PostBatch batch = AnchorBatch.Build(1, Keccak.Zero, TestItem.KeccakC.ValueHash256, [new DaBlock(Address.Zero, [], [])], []);
        ProveRequest request = new(1, 1, 1, batch, new Begin(), [], Rollup0PublicInputs.Instance, Blobs());
        Assert.That(request.PublicInputsHash(VerificationKey), Is.EqualTo(PostBatchProfile.PublicInputsHash(batch, 1, VerificationKey)),
            "a calldata profile binds no blobs, even when a request carries some");
    }

    private static ProveRequest Request(IPublicInputsProfile profile, BlobSettlement? blobs) =>
        new(1, 1, 6, RollupXAnchorBatch.Build(1, Keccak.Zero, TestItem.KeccakC, 1, [TestItem.AddressA]), new Begin(), [], profile, blobs);

    private static BlobSettlement Blobs() =>
        new(new ShardBlobNetworkWrapper([new byte[1]], [], [], ProofVersion.V1), [Keccak.Compute("blob")],
            new L1PostingContext { TargetTimestamp = 24, ParentNumber = 7, ParentHash = ByteString.CopyFrom(TestItem.KeccakB.Bytes) });

    private static EezConfig SequencerConfig() => new()
    {
        FollowerEnabled = true,
        SequencerEnabled = true,
        L1RpcUrl = "http://127.0.0.1:8545",
        L1ChainId = 10200,
        RegistryAddress = "0x5fbdb2315678afecb367f032d93f642f64180aa3",
        RegistryDeployBlock = 1,
        RollupId = 1,
        Provers = ["http://127.0.0.1:50061=0x70997970c51812dc3a010c7d01b50e0d17dc79c8=0xe7f1725e7734ce288f8367e1bb143e90bb3f0512"],
        PosterAddress = "0xf39fd6e51aad88f6f4ce6ab8827279cfffb92266",
        PosterPasswordFile = "poster.pass",
        L1BuilderRpcUrl = "http://127.0.0.1:18999",
        SettlementStartAfterBlock = 3,
        SettlementPureL2Mode = "always",
        SettlementMaxUnsettledL2Blocks = 150,
        MaxSpeculativeDepth = 155,
    };
}
