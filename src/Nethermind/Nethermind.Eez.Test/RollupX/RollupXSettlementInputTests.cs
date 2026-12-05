// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Eez.Prove.V2;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXSettlementInputTests
{
    private const ulong Disabled = 2_000_000_000;
    private readonly EezSettlementContext _context = new(NativeReplay.RollupId, NativeReplay.L2ChainId, NativeReplay.ProofSystem,
        NativeReplay.VerificationKey, 2);
    private NativeReplay _replay = null!;
    private NativeL1Rules _rules = null!;
    private NativeNetworkProfile.Inputs _profile;
    private SettlementInput _input = null!;
    private NativeOfflineContext _offline = null!;
    private ulong _timestamp;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _replay = new NativeReplay();
        _rules = NativeReplay.L1Rules();
        _profile = _rules.Profile(NativeReplay.L2Genesis());
        Assert.That(_replay.Batches, Has.Length.EqualTo(4), "precondition: all independently accepted batches are present");
        await KzgPolynomialCommitments.InitializeAsync();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown() => _replay.Dispose();

    [SetUp]
    public void SetUp() => _input = Recorded(0, out _, out _, out _offline, out _timestamp);

    [Test]
    public void Decode_RecordedPhysicalBlobs_BindsOriginalHashesAndAcceptedProof([Range(0, 3)] int index)
    {
        SettlementInput input = Recorded(index, out Hash256[] expected, out byte[] proof, out NativeOfflineContext offline, out ulong timestamp);
        RollupXSettlementInput decoded = RollupXSettlementInput.Decode(input, _context, _rules, offline, timestamp, CancellationToken.None);
        ValueHash256 hash = RollupXPostBatchProfile.PublicInputsHash(decoded.Batch, _context.RollupId, _context.VerificationKey, decoded.BlobHashes, decoded.Target);
        Address? signer = new EthereumEcdsa(0).RecoverAddress(new Signature(proof.AsSpan(0, 64), proof[64] - 27), in hash);
        EezL1Block block = _replay.Batches[index].Block;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.BlobHashes, Is.EqualTo(expected), "each exact physical blob derives the transaction's independently recorded versioned hash");
            Assert.That(signer, Is.EqualTo(NativeReplay.Attester), "the independently accepted proof binds this byte array, order and posting domain");
            Assert.That(decoded.Operations.BlockCount, Is.GreaterThan(0), "the original native stream carries a valid operations payload");
            Assert.That(decoded.L1ParentNumber, Is.EqualTo(block.Number - 1), "the selected posting predecessor is the offline anchor");
            Assert.That(decoded.Target, Is.EqualTo(new L1PostingTarget(block.Timestamp, block.ParentHash)), "the posting domain comes from the offline anchor");
        }
    }

    [Test]
    public void Decode_ProoflessCarrier_PreservesPublicInputs([Values(0, 1)] int slots)
    {
        RollupXSettlementInput original = Decode(_input);
        Rewrite(_input, batch => batch with { Proofs = slots == 0 ? [] : [[]] });
        RollupXSettlementInput decoded = Decode(_input);
        ValueHash256 expected = RollupXPostBatchProfile.PublicInputsHash(original.Batch, _context.RollupId, _context.VerificationKey, original.BlobHashes, original.Target);
        ValueHash256 actual = RollupXPostBatchProfile.PublicInputsHash(decoded.Batch, _context.RollupId, _context.VerificationKey, decoded.BlobHashes, decoded.Target);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Batch.Proofs.Length, Is.EqualTo(slots), "proofless input arity is preserved");
            Assert.That(actual, Is.EqualTo(expected), "empty input proof carriers do not change the signed execution commitment");
        }
    }

    [TestCaseSource(nameof(InvalidInputs))]
    public void Decode_MalformedPhysicalInput_IsInvalidArgument(Action<SettlementInput> mutate)
    {
        mutate(_input);
        Invalid(_input);
    }

    [TestCaseSource(nameof(InvalidClaims))]
    public void Decode_CanonicalSettlementClaimMismatch_IsFailedPrecondition(Action<SettlementInput> mutate)
    {
        mutate(_input);
        RpcException error = Assert.Throws<RpcException>(() => Decode(_input))!;
        Assert.That(error.StatusCode, Is.EqualTo(StatusCode.FailedPrecondition), "a canonical but unsupported settlement claim is not malformed encoding");
    }

    [TestCaseSource(nameof(InvalidIndices))]
    public void Decode_BlobSelectionOutsideCompleteOrder_IsInvalidArgument(ulong[] indices)
    {
        SettlementInput input = TwoBlobs();
        Rewrite(input, batch => batch with { BlobIndices = [.. indices.Select(static index => (UInt256)index)] });
        Invalid(input);
    }

    [Test]
    public void Decode_TrustedBlobAllowanceExceeded_IsInvalidArgument() =>
        Invalid(TwoBlobs(), L1Rules(static config =>
        {
            config["blobSchedule"]!["cancun"]!["target"] = 1;
            config["blobSchedule"]!["cancun"]!["max"] = 1;
            config["pragueTime"] = Disabled;
            config["osakaTime"] = Disabled;
            config["bpo1Time"] = Disabled;
        }));

    [Test]
    public void Decode_L1Before4844_IsInvalidArgument() =>
        Invalid(_input, L1Rules(static config =>
        {
            config["cancunTime"] = Disabled;
            config["pragueTime"] = Disabled;
            config["osakaTime"] = Disabled;
            config["bpo1Time"] = Disabled;
        }));

    [Test]
    public void Decode_AtTimestampFork_UsesTargetTimestampAllowance()
    {
        EezL1Block block = _replay.Batches[0].Block;
        NativeL1Rules rules = L1Rules(config =>
        {
            config["blobSchedule"]!["cancun"]!["target"] = 1;
            config["blobSchedule"]!["cancun"]!["max"] = 1;
            config["pragueTime"] = block.Timestamp;
            config["osakaTime"] = Disabled;
            config["bpo1Time"] = Disabled;
        });
        SettlementInput input = TwoBlobs();
        Assert.That(rules.PostingBlobLimit(block.Timestamp - 1, block.Number - 1), Is.EqualTo(1),
            "precondition: the operator profile limits the earlier target to one blob");
        Invalid(input, rules, Offline(block, block.Timestamp - 1));
        Assert.That(RollupXSettlementInput.Decode(input, _context, rules, Offline(block, block.Timestamp), _timestamp, CancellationToken.None).BlobHashes.Length,
            Is.EqualTo(2), "the new trusted fork activates at the exact target timestamp");
    }

    [Test]
    public void Decode_CoreHistoricalAnchorBeforeCancun_UsesConfiguredBlobAllowance()
    {
        JsonObject genesis = JsonNode.Parse(File.ReadAllBytes(StatelessFixtures.PathOf(UpstreamVectors.RollupXSigner + "native-offline-bidirectional", "l1-genesis.json")))!.AsObject();
        genesis["config"]!["cancunTime"] = Disabled;
        genesis["config"]!["pragueTime"] = Disabled;
        genesis["config"]!["osakaTime"] = Disabled;
        NativeL1Rules rules = NativeL1Rules.LoadEthereum(JsonSerializer.SerializeToUtf8Bytes(genesis));
        JsonElement vector = StatelessFixtures.ReadJson("rollupx/native-profile-v3", "offline-context.json");
        NativeL1Header endpoint = NativeL1Header.Decode(Bytes.FromHexString(vector.GetProperty("endpointRlp").GetString()!), new(null, null, null, null, null));
        Assert.That(rules.Specs.GetSpec(endpoint.Number, endpoint.Timestamp).IsEip4844Enabled, Is.False,
            "precondition: the historical anchor precedes blob activation");
        NativeNetworkProfile.Inputs profile = new(rules.Specs.ChainId, _context.ChainId, TestItem.KeccakB.ValueHash256, 120, 1, 5, 0,
            rules.ConfigHash, TestItem.AddressC);
        NativeEvidenceAnchor anchor = new(endpoint.Number, endpoint.Hash, null);
        NativeOfflineContext offline = new(in profile, TestItem.AddressA, TestItem.AddressB, _context.RollupId, in anchor, endpoint);
        Rewrite(_input, batch => batch with
        {
            BlockNumber = endpoint.Number,
            ExpectedRoots = [new ExpectedRoot(_context.RollupId, TestItem.KeccakC.ValueHash256)]
        });
        RollupXSettlementInput decoded = RollupXSettlementInput.Decode(_input, _context, rules, offline, endpoint.Timestamp, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.BlobHashes, Has.Length.EqualTo(1), "historical mode uses configured blob maxima rather than anchor-time activation");
            Assert.That(decoded.Batch.ExpectedRoots[0].Root, Is.EqualTo(TestItem.KeccakC.ValueHash256),
                "the unsigned root pin is preserved and does not choose the execution parent");
        }
    }

    [Test]
    public void Decode_OriginalWireMutatedAfterwards_RetainsOwnedInputFacts()
    {
        RollupXSettlementInput decoded = Decode(_input);
        byte[] operations = decoded.Stream.Operations.ToArray();
        int blobs = decoded.BlobHashes.Length;
        _input.AbiCalldata = ByteString.Empty;
        _input.Blobs.Clear();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Stream.Operations.ToArray(), Is.EqualTo(operations), "the parsed stream retains its own logical backing buffer");
            Assert.That(decoded.BlobHashes.Length, Is.EqualTo(blobs), "later protobuf mutation cannot replace committed input facts");
        }
    }

    [Test]
    public void Decode_PaddedOuterLengthVarint_PreservesOperationsAndChangesPhysicalHash()
    {
        byte[] operations = Operations();
        byte[] stream = NativeStream.Encode(_context.RollupId, operations, []);
        Assert.That(stream[10], Is.LessThan(128), "precondition: the outer operations length occupies one byte");
        SettlementInput original = StreamInput(stream);
        RollupXSettlementInput originalDecoded = Decode(original);
        byte[] padded = [.. stream.AsSpan(0, 10), (byte)(stream[10] | 0x80), 0, .. stream.AsSpan(11)];
        RollupXSettlementInput decoded = Decode(StreamInput(padded));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Stream.Operations.ToArray(), Is.EqualTo(operations), "the outer EEZ framing permits non-minimal varints");
            Assert.That(decoded.BlobHashes[0], Is.Not.EqualTo(originalDecoded.BlobHashes[0]), "commitments bind physical bytes even when decoded operations match");
        }
    }

    [Test]
    public void Decode_StreamAcrossPhysicalBlobBoundary_PreservesTheWholeOperation()
    {
        Transaction transaction = Build.A.Transaction.WithData(new byte[BlobStream.DataBytesPerBlob + 100]).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        byte[] encoded = TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
        byte[] operations = OperationsPayload.Encode([new OperationsRun(1, TestItem.AddressA, ReadOnlyMemory<byte>.Empty, [encoded])]);
        SettlementInput input = StreamInput(NativeStream.Encode(_context.RollupId, operations, []));
        Assert.That(input.Blobs.Count, Is.EqualTo(2), "precondition: one operations message spans two physical blobs");
        RollupXSettlementInput decoded = Decode(input);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Stream.Operations.ToArray(), Is.EqualTo(operations), "the stream concatenates physical blobs before decoding messages");
            Assert.That(decoded.Operations.TransactionCount, Is.EqualTo(1), "the canonical ordinary transaction is parsed across the boundary");
            Assert.That(decoded.BlobHashes.Length, Is.EqualTo(2), "both transaction-order blobs contribute a derived commitment");
        }
    }

    [TestCaseSource(nameof(InvalidStreams))]
    public void Decode_MalformedNativeStream_IsInvalidArgument(byte[] stream) => Invalid(StreamInput(stream));

    [Test]
    public void Decode_AlreadyCancelled_DoesNotValidateOrHash() =>
        Assert.That(() => RollupXSettlementInput.Decode(new SettlementInput(), _context, _rules, _offline, _timestamp, new CancellationToken(true)),
            Throws.TypeOf<OperationCanceledException>(), "cancellation wins before malformed-input parsing or native commitment work");

    private RollupXSettlementInput Decode(SettlementInput input) =>
        RollupXSettlementInput.Decode(input, _context, _rules, _offline, _timestamp, CancellationToken.None);

    private void Invalid(SettlementInput input, NativeL1Rules? rules = null, NativeOfflineContext? offline = null)
    {
        RpcException error = Assert.Throws<RpcException>(() =>
            RollupXSettlementInput.Decode(input, _context, rules ?? _rules, offline ?? _offline, _timestamp, CancellationToken.None))!;
        Assert.That(error.StatusCode, Is.EqualTo(StatusCode.InvalidArgument), "malformed input cannot become a proof or an accepted-parent claim");
    }

    private SettlementInput Recorded(int index, out Hash256[] expected, out byte[] proof, out NativeOfflineContext offline, out ulong timestamp)
    {
        NativeReplay.Batch record = _replay.Batches[index];
        PostBatch batch = EezCalldata.DecodePostAndVerifyBatch(record.Transaction.Input);
        proof = batch.Proofs.Single();
        expected = record.Transaction.BlobVersionedHashes!;
        byte[][]? selected = BlobSelection.Select(BlobSelection.ByVersionedHash(record.SlotBlobs), expected);
        Assert.That(selected, Is.Not.Null, "precondition: recorded slot bytes match all independent transaction blob hashes");
        SettlementInput input = new() { AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch with { Proofs = [[]] })) };
        input.Blobs.AddRange(selected!.Select(static blob => ByteString.CopyFrom(blob)));
        offline = Offline(record.Block, record.Block.Timestamp);
        timestamp = record.Block.Timestamp;
        return input;
    }

    private NativeOfflineContext Offline(EezL1Block block, ulong target)
    {
        NativeEvidenceAnchor anchor = new(block.Number - 1, block.ParentHash.ValueHash256, target);
        return new NativeOfflineContext(in _profile, NativeReplay.Registry, EezConstants.RollupXEezl2Address, NativeReplay.RollupId, in anchor,
            _replay.L1Header(block.Number - 1, _rules));
    }

    private static NativeL1Rules L1Rules(Action<JsonNode> configure)
    {
        JsonObject genesis = JsonNode.Parse(File.ReadAllBytes(StatelessFixtures.PathOf(NativeReplay.Fixture, "l1-genesis.json")))!.AsObject();
        configure(genesis["config"]!);
        return NativeL1Rules.LoadEthereum(JsonSerializer.SerializeToUtf8Bytes(genesis));
    }

    private SettlementInput TwoBlobs()
    {
        SettlementInput input = StreamInput(NativeStream.Encode(_context.RollupId, Operations(), []));
        input.Blobs.Add(ByteString.CopyFrom(new byte[BlobStream.BytesPerBlob]));
        Rewrite(input, batch => batch with { BlobIndices = [0, 1] });
        return input;
    }

    private SettlementInput StreamInput(byte[] stream)
    {
        SettlementInput input = _input.Clone();
        input.Blobs.Clear();
        input.Blobs.AddRange(BlobStream.Pack(stream).Select(static blob => ByteString.CopyFrom(blob)));
        Rewrite(input, batch => batch with { BlobIndices = [.. Enumerable.Range(0, input.Blobs.Count).Select(static index => (UInt256)index)] });
        return input;
    }

    private static byte[] Operations() => OperationsPayload.Encode([new OperationsRun(1, TestItem.AddressA, ReadOnlyMemory<byte>.Empty, [])]);

    private static void Rewrite(SettlementInput input, Func<PostBatch, PostBatch> mutate) =>
        input.AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(mutate(EezCalldata.DecodePostAndVerifyBatch(input.AbiCalldata.Span))));

    private static IEnumerable<TestCaseData> InvalidInputs()
    {
        yield return Case("NoBlobs", static input => input.Blobs.Clear());
        yield return Case("ShortPhysicalBlob", static input => input.Blobs[0] = ByteString.CopyFrom(new byte[BlobStream.BytesPerBlob - 1]));
        yield return Case("LongPhysicalBlob", static input => input.Blobs[0] = ByteString.CopyFrom(new byte[BlobStream.BytesPerBlob + 1]));
        yield return Case("NonzeroFirstTopByte", static input => SetTopByte(input, 0));
        yield return Case("NonzeroLastTopByte", static input => SetTopByte(input, BlobStream.BytesPerBlob - 32));
        yield return Case("MissingAbi", static input => input.AbiCalldata = ByteString.Empty);
        yield return Case("TruncatedAbi", static input => input.AbiCalldata = ByteString.CopyFrom(input.AbiCalldata.Span[..^1]));
        yield return Case("TrailingAbiByte", static input => input.AbiCalldata = ByteString.CopyFrom([.. input.AbiCalldata.Span, 0]));
        yield return Case("PopulatedProof", static input => Rewrite(input, static batch => batch with { Proofs = [[1]] }));
        yield return Case("ExtraProofSlot", static input => Rewrite(input, static batch => batch with { Proofs = [[], []] }));
        yield return Case("CalldataTail", static input => Rewrite(input, static batch => batch with { CallData = [1] }));
    }

    private static IEnumerable<TestCaseData> InvalidClaims()
    {
        yield return Claim("HistoricalSelector", static batch => batch with { BlockNumber = 0 });
        yield return Claim("MissingRootPin", static batch => batch with { ExpectedRoots = [] });
        yield return Claim("ZeroRootPin", static batch => batch with { ExpectedRoots = [new ExpectedRoot(NativeReplay.RollupId, default)] });
        yield return Claim("OtherRollupRootPin", static batch => batch with { ExpectedRoots = [new ExpectedRoot(2, TestItem.KeccakA.ValueHash256)] });
        yield return Claim("SenderBound", static batch => batch with { BindMsgSenderInPublicInput = true });
        yield return Claim("WrongVerifier", static batch => batch with { ProofSystems = [TestItem.AddressA] });
        yield return Claim("WrongRollup", static batch => batch with { RollupIdsWithProofSystems = [new RollupProofSystems(2, [0])] });
    }

    private static TestCaseData Claim(string name, Func<PostBatch, PostBatch> mutate) =>
        new TestCaseData((Action<SettlementInput>)(input => Rewrite(input, mutate))).SetName("Decode_" + name + "_IsFailedPrecondition");

    private static void SetTopByte(SettlementInput input, int offset)
    {
        byte[] blob = input.Blobs[0].ToByteArray();
        blob[offset] = 1;
        input.Blobs[0] = ByteString.CopyFrom(blob);
    }

    private static TestCaseData Case(string name, Action<SettlementInput> mutate) => new TestCaseData(mutate).SetName("Decode_" + name + "_IsInvalidArgument");

    private static IEnumerable<TestCaseData> InvalidIndices()
    {
        yield return new TestCaseData(new ulong[] { 0 }).SetName("Decode_MissingBlobIndex_IsInvalidArgument");
        yield return new TestCaseData(new ulong[] { 1, 0 }).SetName("Decode_ReorderedBlobIndices_IsInvalidArgument");
        yield return new TestCaseData(new ulong[] { 0, 0 }).SetName("Decode_DuplicateBlobIndices_IsInvalidArgument");
        yield return new TestCaseData(new ulong[] { 0, 2 }).SetName("Decode_BlobIndexGap_IsInvalidArgument");
        yield return new TestCaseData(new ulong[] { 0, 1, 2 }).SetName("Decode_ExtraBlobIndex_IsInvalidArgument");
        yield return new TestCaseData(new ulong[] { 1, 2 }).SetName("Decode_MissingZeroBlobIndex_IsInvalidArgument");
    }

    private static IEnumerable<TestCaseData> InvalidStreams()
    {
        byte[] valid = NativeStream.Encode(1, Operations(), []);
        yield return new TestCaseData(Array.Empty<byte>()).SetName("Decode_EmptyNativeStream_IsInvalidArgument");
        yield return new TestCaseData(new byte[] { 255 }).SetName("Decode_UnknownNativeVersion_IsInvalidArgument");
        yield return new TestCaseData(NativeStream.Encode(2, Operations(), [])).SetName("Decode_WrongNativeRollup_IsInvalidArgument");
        yield return new TestCaseData(valid[..^1]).SetName("Decode_MissingNativeClose_IsInvalidArgument");
        yield return new TestCaseData(new byte[] { 0, 3 }).SetName("Decode_MissingChainOperation_IsInvalidArgument");
        yield return new TestCaseData(new byte[] { 0, 2 }).SetName("Decode_TruncatedNativeHeader_IsInvalidArgument");
        yield return new TestCaseData(new byte[] { 0 }).SetName("Decode_TruncatedNativeFrame_IsInvalidArgument");
        yield return new TestCaseData(new byte[] { 0, 2, 1, 0, 0, 0, 0, 0, 0, 0 }).SetName("Decode_MissingOperationsLength_IsInvalidArgument");
        yield return new TestCaseData(new byte[] { 0, 2, 1, 0, 0, 0, 0, 0, 0, 0, 127 }).SetName("Decode_TruncatedOperationsBytes_IsInvalidArgument");
        yield return new TestCaseData((byte[])[.. valid.AsSpan(0, valid.Length - 1), 10, 1]).SetName("Decode_FinishWithoutTransaction_IsInvalidArgument");
        yield return new TestCaseData(NativeStream.Encode(1, [], [])).SetName("Decode_EmptyOperations_IsInvalidArgument");
        yield return new TestCaseData(NativeStream.Encode(1, [255], [])).SetName("Decode_UnknownOperationsVersion_IsInvalidArgument");
        yield return new TestCaseData(NativeStream.Encode(1, [0], [])).SetName("Decode_TruncatedOperations_IsInvalidArgument");
        byte[] tail = [.. valid, 1];
        yield return new TestCaseData(tail).SetName("Decode_NonzeroNativePadding_IsInvalidArgument");
        byte[] operations = Operations();
        byte[] paddedInner = [operations[0], (byte)(operations[1] | 0x80), 0, .. operations.AsSpan(2)];
        yield return new TestCaseData(NativeStream.Encode(1, paddedInner, [])).SetName("Decode_NonMinimalInnerVarint_IsInvalidArgument");
    }
}
