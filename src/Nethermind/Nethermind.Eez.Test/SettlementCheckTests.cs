// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Linq;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Profiles;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Eez.Test.Fork;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class SettlementCheckTests
{
    private const string Window = "captured-devnet-anchor-402";
    private static readonly Address OtherEezl2 = new("0x00000000000000000000000000000000000Ee702");

    /// <summary>
    /// The mined anchor batch carries the independent signer's proof. The local check runs the same window
    /// and binds its result to the recorded public inputs hash.
    /// </summary>
    [Test]
    public void Run_RecordedAnchorWindow_ReturnsThePublicInputsHashTheReferenceSigned()
    {
        (SettlementCheck check, byte[] calldata, EezStatelessBlock[] blocks, (Hash256, Hash256)[] claims, ulong from) = Setup();
        ValueHash256 publicInputsHash = check.Verify(calldata, check.Execute(calldata, blocks, claims, from));
        Assert.That(publicInputsHash, Is.EqualTo(new ValueHash256(Oracle().GetProperty("public_inputs_hash").GetString()!)),
            "the check a composer runs locally reaches the hash the reference signer signed for the same window");
    }

    [Test]
    public void Execute_ClaimedHashDiffers_IsRejected()
    {
        (SettlementCheck check, byte[] calldata, EezStatelessBlock[] blocks, (Hash256 Hash, Hash256 ParentHash)[] claims, ulong from) = Setup();
        claims[^1] = (Keccak.Compute("another block"), claims[^1].ParentHash);
        EezStatelessException e = Assert.Throws<EezStatelessException>(() => check.Execute(calldata, blocks, claims, from))!;
        Assert.That(e.Failure, Is.EqualTo(EezStatelessFailure.Rejected), "a window that is not the claimed one is the composer's fault");
    }

    [Test]
    public void Verify_BatchSettlingAnotherBlock_IsRejected()
    {
        (SettlementCheck check, byte[] calldata, EezStatelessBlock[] blocks, (Hash256, Hash256)[] claims, ulong from) = Setup();
        PostBatch batch = EezCalldata.DecodePostAndVerifyBatch(calldata);
        RollupUpdate update = batch.Entries[0].RollupUpdates[0] with { NewRoot = Keccak.Compute("not the settling block").ValueHash256 };
        byte[] tampered = EezCalldata.EncodePostAndVerifyBatch(batch with
        {
            Entries = [batch.Entries[0] with { RollupUpdates = [update], RollingHash = RollingHash.SeedL1(update, default) }],
        });
        Assert.Throws<EezSettlementException>(() => check.Verify(tampered, check.Execute(tampered, blocks, claims, from)),
            "a batch that settles a block the window does not end at is caught before any attester sees it");
    }

    [TestCase(0UL, TestName = "WindowStartsAtF")]
    [TestCase(1UL, TestName = "WindowStartsBelowF")]
    public void Execute_ForkWindowAtOrBelowF_IsRejected(ulong blocksAboveFrom)
    {
        (_, byte[] calldata, EezStatelessBlock[] blocks, (Hash256 Hash, Hash256 ParentHash)[] claims, ulong from) = Setup();
        EezChainRules rules = EezChainRules.Rollup0.WithFork(ForkChainFixture.Anchor with { Number = from + blocksAboveFrom });
        (SettlementCheck check, _, _, _, _) = Setup(rules);

        EezStatelessException e = Assert.Throws<EezStatelessException>(() => check.Execute(calldata, blocks, claims, from))!;

        Assert.That(e.Message, Does.Contain("not above the fork block"), "a fork chain settles only era blocks");
    }

    [Test]
    [NonParallelizable]
    public void Execute_RulesWithAnotherEezl2_GroupsTheSettlingBlockAroundIt()
    {
        EezChainRules rules = Rollup0ExecutionProfile.Instance.Create(eezl2Address: OtherEezl2);
        (SettlementCheck check, byte[] calldata, EezStatelessBlock[] blocks, (Hash256, Hash256)[] claims, ulong from) = Setup(rules);
        byte[] selector = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(selector, EezCalldata.ExecuteIncomingCrossChainCallSelector);
        Transaction delivery = new()
        {
            Type = EezConstants.NativeSystemTxType,
            ChainId = 1,
            ExtensionData = Keccak.Compute("native source"),
            To = OtherEezl2,
            GasLimit = 100_000,
            Data = selector,
            SenderAddress = Address.SystemUser,
        };
        using NativeDecoderScope decoders = new(rules);
        blocks[^1] = new EezStatelessBlock(new BlockDecoder().Encode(new Block(Build.A.BlockHeader.TestObject, new BlockBody([delivery], [], null))),
            blocks[^1].Witness);
        PostBatch batch = EezCalldata.DecodePostAndVerifyBatch(calldata);
        byte[] noEffects = EezCalldata.EncodePostAndVerifyBatch(batch with { Entries = [batch.Entries[0]] });

        Assert.That(() => check.Execute(noEffects, blocks, claims, from),
            Throws.TypeOf<EezSettlementException>().With.Message.EqualTo("The batch claims 0 effects for a settling block with 1."),
            "the delivery to the rules' EEZL2 address ends one effect");
    }

    private static (SettlementCheck, byte[], EezStatelessBlock[], (Hash256 Hash, Hash256 ParentHash)[], ulong) Setup(EezChainRules? rules = null)
    {
        JsonElement oracle = Oracle();
        ulong rollupId = oracle.GetProperty("rollup_id").GetUInt64();
        Address proofSystem = new(oracle.GetProperty("proof_system").GetString()!);
        PostBatch mined = EezCalldata.DecodePostAndVerifyBatch(StatelessFixtures.ReadPostBatch(Window));
        Assert.That(mined.ProofSystems, Does.Contain(proofSystem), "precondition: the reference signer is one of the batch's proof systems");
        byte[] calldata = EezCalldata.EncodePostAndVerifyBatch(mined with
        { ProofSystems = [proofSystem], RollupIdsWithProofSystems = [new RollupProofSystems(rollupId, [0])], Proofs = [] });
        JsonElement[] entries = [.. StatelessFixtures.ReadJson(Window, "blocks.json").EnumerateArray()];
        EezStatelessBlock[] blocks = entries.Select(static e => e.GetProperty("number").GetUInt64())
            .Select(static n => StatelessFixtures.ReadBlock(Window, $"block-{n}.rlp.hex", $"witness-{n}.json")).ToArray();
        (Hash256, Hash256)[] claims = entries.Select(static e => (new Hash256(e.GetProperty("hash").GetString()!), new Hash256(e.GetProperty("parent_hash").GetString()!))).ToArray();
        return (new SettlementCheck(StatelessFixtures.ReadSpecProvider(Window, "chain-config.json"), SettlementFixtures.Context(Window), LimboLogs.Instance,
            rules ?? EezChainRules.Rollup0), calldata, blocks, claims,
            entries[0].GetProperty("number").GetUInt64());
    }

    private static JsonElement Oracle() => StatelessFixtures.ReadJson(Window, "oracle.json");
}
