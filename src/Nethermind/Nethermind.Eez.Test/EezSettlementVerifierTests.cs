// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Profiles;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezSettlementVerifierTests
{
    private const string Window84 = StatelessFixtures.Window84;

    private const ulong BlockTimeSeconds = 2;
    private static readonly Lazy<ISpecProvider> Spec = new(static () => StatelessFixtures.ReadSpecProvider(Window84, "chain-config.json"));
    private static readonly Lazy<EezStatelessBlockResult[]> Window = new(Execute);

    [Test]
    public void Verify_RecordedWindow_ReturnsAndSignsThePublicInputsHashTheAttesterSigned()
    {
        JsonElement oracle = Oracle();
        ValueHash256 publicInputsHash = EezSettlementVerifier.Verify(RecordedBatch(), Window.Value, Context(), Spec.Value, EezChainRules.Rollup0);
        byte[] signature = new EezAttestationSigner(AttesterServer.AttesterKey).Sign(publicInputsHash);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(publicInputsHash, Is.EqualTo(new ValueHash256(oracle.GetProperty("public_inputs_hash").GetString()!)),
        "every check passes on the recorded window and the public inputs hash is the one signed on the devnet");
        Assert.That(signature.ToHexString(true), Is.EqualTo(oracle.GetProperty("expected_test_signature").GetString()),
            "the attestation is the recorded attester's signature, byte for byte");
    }

    [Test]
    public void Signer_Address_IsTheRecordedAttester() =>
        Assert.That(new EezAttestationSigner(AttesterServer.AttesterKey).Address, Is.EqualTo(new Address(Oracle().GetProperty("attester").GetString()!)));

    [Test]
    public void Signer_Signature_HasLowSAndRecoverableV()
    {
        EezAttestationSigner signer = new(AttesterServer.AttesterKey);
        byte[] halfOrder = Bytes.FromHexString("7fffffffffffffffffffffffffffffff5d576e7357a4501ddfe92f46681b20a0");
        for (int i = 0; i < 64; i++)
        {
            ValueHash256 digest = Keccak.Compute([(byte)i]).ValueHash256;
            byte[] signature = signer.Sign(digest);
            Signature recoverable = new(signature.AsSpan(0, 64), signature[64] - 27);
            using IDisposable scope = Assert.EnterMultipleScope();
            Assert.That(signature[64], Is.AnyOf(27, 28), "the verifier accepts only v of 27 or 28");
            Assert.That(signature.AsSpan(32, 32).SequenceCompareTo(halfOrder), Is.LessThanOrEqualTo(0), "the verifier rejects a high s");
            Assert.That(new EthereumEcdsa(0).RecoverAddress(recoverable, in digest), Is.EqualTo(signer.Address),
                "the raw digest is signed, without a message prefix");
        }
    }

    [TestCaseSource(nameof(TamperedBatches))]
    public void Verify_TamperedBatch_Throws(Func<PostBatch, PostBatch> tamper, string rule) =>
        Assert.That(Rejects(Tampered(tamper)).Message, Does.Contain(rule));

    [TestCase("empty-window", EezSettlementFailure.InternalInvariant, TestName = "Verify_EmptyWindow_IsTheCallersFault")]
    [TestCase("calldata", EezSettlementFailure.InvalidPostBatch, TestName = "Verify_MalformedCalldata_IsInvalidPostBatch")]
    [TestCase("da", EezSettlementFailure.InvalidDaPayload, TestName = "Verify_MalformedDaPayload_IsInvalidDaPayload")]
    public void Verify_MalformedInput_ReportsItsFailure(string input, EezSettlementFailure failure) =>
        Assert.That((input switch
        {
            "empty-window" => Rejects(window: []),
            "calldata" => Rejects(RecordedBatch()[..^1]),
            _ => Rejects(Tampered(static b => b with { CallData = [.. b.CallData, 0x03] })),
        }).Failure, Is.EqualTo(failure));

    [TestCaseSource(nameof(UnderivableHeaders))]
    public void Verify_HeaderDerivationCannotRebuild_Throws(Action<BlockHeader> tamper, string rule)
    {
        EezStatelessBlockResult[] window = [.. Window.Value];
        BlockHeader header = window[^1].Block.Header.Clone();
        tamper(header);
        window[^1] = window[^1] with { Block = new Block(header, window[^1].Block.Body) };
        EezSettlementException e = Rejects(window: window);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(e.Failure, Is.EqualTo(EezSettlementFailure.Rejected));
        Assert.That(e.Message, Does.Contain(rule));
    }

    [Test]
    public void Verify_RulesWithAnotherEezl2_RejectsItsEventBeforeTheSettlingBlock()
    {
        Address otherEezl2 = new("0x00000000000000000000000000000000000Ee702");
        EezStatelessBlockResult[] window = [.. Window.Value];
        window[0] = window[0] with
        {
            Receipts = [new TxReceipt { StatusCode = 1, Logs = [SyncSettlementFixture.EventLog(SyncSettlementFixture.EventCallHash, emitter: otherEezl2)] }],
        };

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(EezSettlementVerifier.Verify(RecordedBatch(), window, Context(), Spec.Value, EezChainRules.Rollup0),
            Is.EqualTo(new ValueHash256(Oracle().GetProperty("public_inputs_hash").GetString()!)), "another emitter is not EEZL2 under the default rules");
        Assert.That(() => EezSettlementVerifier.Verify(RecordedBatch(), window, Context(), Spec.Value, Rollup0ExecutionProfile.Instance.Create(eezl2Address: otherEezl2)),
            Throws.TypeOf<EezSettlementException>().With.Message.Contains("calls out of L2"));
    }

    [TestCase(false, "timestamp", TestName = "Verify_OtherBlockTime_Throws")]
    [TestCase(true, "gas limit", TestName = "Verify_OtherGasLimit_Throws")]
    public void Verify_OtherContext_Throws(bool gasLimit, string rule) =>
        Assert.That(Rejects(context: gasLimit
            ? Context() with { GasLimit = EezChainRules.Rollup0BlockGasLimit - 1 }
            : Context() with { BlockTimeSeconds = BlockTimeSeconds + 1 }).Message, Does.Contain(rule));

    [Test]
    public void Verify_WithdrawalsWhereDerivationHasNone_Throws()
    {
        EezStatelessBlockResult[] window = [.. Window.Value];
        Block settling = window[^1].Block;
        window[^1] = window[^1] with { Block = new Block(settling.Header, settling.Transactions, settling.Uncles, null) };
        Assert.That(Rejects(window: window).Message, Does.Contain("withdrawals"));
    }

    private static TestCaseData[] UnderivableHeaders() =>
    [
        Header(static h => h.Timestamp += 1, "timestamp", "LaterTimestamp"),
        Header(static h => h.GasLimit -= 1, "gas limit", "OtherGasLimit"),
        Header(static h => h.MixHash = Keccak.OfAnEmptyString, "prevRandao", "ChosenPrevRandao"),
        Header(static h => h.ParentBeaconBlockRoot = Keccak.OfAnEmptyString, "beacon block root", "ChosenBeaconRoot"),
        Header(static h => h.ParentBeaconBlockRoot = null, "beacon block root", "NoBeaconRoot"),
        Header(static h => h.Difficulty = 1, "proof-of-work", "Difficulty"),
        Header(static h => h.Nonce = 1, "proof-of-work", "Nonce"),
        Header(static h => h.UnclesHash = Keccak.Zero, "proof-of-work", "UnclesHash"),
    ];

    private static TestCaseData Header(Action<BlockHeader> tamper, string rule, string name) => new(tamper, rule) { TestName = name };

    [Test]
    public void Verify_ContextForL1_Throws()
    {
        (byte[] batch, EezStatelessBlockResult[] window, EezSettlementContext context) = Recorded();
        Assert.Throws<ArgumentOutOfRangeException>(() => EezSettlementVerifier.Verify(batch, window, context with { RollupId = 0 }, Spec.Value, EezChainRules.Rollup0));
    }

    [Test]
    [NonParallelizable]
    public void Verify_EffectBeforeTheSettlingBlock_Throws()
    {
        SyncSettlementFixture fixture = new();
        EezStatelessBlockResult[] window =
        [
            new(fixture.Settling, fixture.PrecedingBlock.Header, fixture.SettlingReceipts(), []),
            new(fixture.PrecedingBlock, Build.A.BlockHeader.TestObject, [new TxReceipt { StatusCode = 1, Logs = [] }], []),
        ];
        PostBatch recorded = EezCalldata.DecodePostAndVerifyBatch(RecordedBatch());
        RollupUpdate chain = new(1, fixture.Settling.ParentHash!.ValueHash256, fixture.PrecedingBlock.Hash!.ValueHash256, Int256.Int256.Zero);
        PostBatch batch = recorded with { Entries = [recorded.Entries[0] with { RollupUpdates = [chain] }] };
        Assert.That(Rejects(EezCalldata.EncodePostAndVerifyBatch(batch), window).Message, Does.Contain("only the settling block"));
    }

    [Test]
    public void Verify_WindowMissingItsFirstBlock_Throws()
    {
        (byte[] batch, EezStatelessBlockResult[] window, EezSettlementContext context) = Recorded();
        Assert.Throws<EezSettlementException>(() => EezSettlementVerifier.Verify(batch, window[1..], context, Spec.Value, EezChainRules.Rollup0),
            "the batch starts at the parent of the window's first block");
    }

    private static TestCaseData[] TamperedBatches() =>
    [
        Case(static b => b with { CallData = DaWithBeneficiary(b.CallData, 0xff) }, "another beneficiary", "DaClaimsAnotherBeneficiary"),
        Case(static b => b with { CallData = [.. b.CallData, 0x03] }, "truncated", "DaWithTrailingBytes"),
        Case(static b => b with { BlockNumber = 1 }, "block number", "OutsideTheProfile"),
        Case(static b => b with { Entries = [b.Entries[0] with { RollupUpdates = [b.Entries[0].RollupUpdates[0] with { NewRoot = default }] }] }, "window's last block",
            "ClaimsAnotherEnd"),
    ];

    private static byte[] DaWithBeneficiary(byte[] payload, byte value)
    {
        DaPayload decoded = DaPayloadCodec.Decode(payload);
        DaBlock[] blocks = SettlementFixtures.Blocks(decoded.Span);
        blocks[0] = blocks[0] with { Beneficiary = new Address(Enumerable.Repeat(value, Address.Size).ToArray()) };
        return DaPayloadCodec.Encode(decoded.RollupId, blocks, decoded.Actions);
    }

    private static TestCaseData Case(Func<PostBatch, PostBatch> tamper, string rule, string name) => new(tamper, rule) { TestName = name };

    private static EezSettlementException Rejects(byte[]? calldata = null, EezStatelessBlockResult[]? window = null, EezSettlementContext? context = null)
    {
        (byte[] recordedBatch, EezStatelessBlockResult[] recordedWindow, EezSettlementContext recordedContext) = Recorded();
        return Assert.Throws<EezSettlementException>(() =>
            EezSettlementVerifier.Verify(calldata ?? recordedBatch, window ?? recordedWindow, context ?? recordedContext, Spec.Value, EezChainRules.Rollup0))!;
    }

    private static (byte[] Batch, EezStatelessBlockResult[] Window, EezSettlementContext Context) Recorded() => (RecordedBatch(), Window.Value, Context());

    private static byte[] Tampered(Func<PostBatch, PostBatch> tamper) =>
        EezCalldata.EncodePostAndVerifyBatch(tamper(EezCalldata.DecodePostAndVerifyBatch(RecordedBatch())));

    private static EezSettlementContext Context() => SettlementFixtures.Context(Window84, BlockTimeSeconds);

    private static EezStatelessBlockResult[] Execute()
    {
        EezStatelessExecutor executor = new(Spec.Value, EezChainRules.Rollup0, LimboLogs.Instance);
        EezStatelessBlock[] blocks = Enumerable.Range(79, 6).Select(static n => StatelessFixtures.ReadBlock(Window84, $"block-{n}.rlp.hex", $"witness-{n}.json")).ToArray();
        return executor.Execute(blocks, SettlingBlock.CheckpointsOf(EezStatelessExecutor.DecodeBlock(blocks[^1].Rlp), EezConstants.Eezl2Address));
    }

    private static JsonElement Oracle() => StatelessFixtures.ReadJson(Window84, "oracle.json");

    private static byte[] RecordedBatch() => StatelessFixtures.ReadPostBatch(Window84);
}
