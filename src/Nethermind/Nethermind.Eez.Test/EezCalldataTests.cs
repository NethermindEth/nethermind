// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Int256;
using NUnit.Framework;
using static Nethermind.Eez.Test.TestWords;

namespace Nethermind.Eez.Test;

public class EezCalldataTests
{
    private const string Window84 = StatelessFixtures.Window84;
    private const string Call = "(uint16,bool,uint64,address,uint64,address,uint256,bytes)";
    private const string ExpectedCall = "(bytes32," + Call + "[],bytes32,bool,bytes)";
    private const string L2Entry = "(bytes32," + Call + "[]," + ExpectedCall + "[],bytes32,bool,bytes)";
    private const string L2StaticEntry = "(uint256,bytes32," + Call + "[],bytes32,bool,bytes)";
    private const string Entry = "((uint64,int192,bytes32,bytes32)[],bytes32," + Call + "[]," + ExpectedCall + "[],bytes32,uint64,bool,bytes)";
    private const string StaticEntry = "((uint64,bytes32)[],bytes32," + Call + "[],bytes32,uint64,bool,bytes)";

    [TestCase(EezCalldata.PostAndVerifyBatchSelector,
        "postAndVerifyBatch(((uint64,bytes32)[]," + Entry + "[]," + StaticEntry + "[],uint256,uint256,address[],(uint64,uint64[])[],uint256[],bytes,bytes[],uint64,bool))",
        TestName = "PostAndVerifyBatch")]
    [TestCase(EezCalldata.ExecuteIncomingCrossChainCallSelector,
        "executeIncomingCrossChainCall(" + L2Entry + "[]," + L2StaticEntry + "[])",
        TestName = "ExecuteIncomingCrossChainCall")]
    [TestCase(EezCalldata.LoadExecutionTableSelector, "loadExecutionTable(" + L2Entry + "[]," + L2StaticEntry + "[])", TestName = "LoadExecutionTable")]
    public void Selector_MatchesTheSignatureTheTypesDescribe(uint selector, string signature) =>
        Assert.That(BinaryPrimitives.ReadUInt32BigEndian(Keccak.Compute(Encoding.ASCII.GetBytes(signature)).Bytes), Is.EqualTo(selector),
            "the selector commits to the field order and widths the codec writes");

    [Test]
    public void DecodePostAndVerifyBatch_RecordedBatch_ReproducesTheSignedPublicInputsHash()
    {
        JsonElement oracle = StatelessFixtures.ReadJson(Window84, "oracle.json");
        PostBatch batch = EezCalldata.DecodePostAndVerifyBatch(StatelessFixtures.ReadPostBatch(Window84));
        ValueHash256 vkey = new(oracle.GetProperty("proof_system_vkey").GetString()!);
        RollupProofAssignment[] assignments = [new(oracle.GetProperty("rollup_id").GetUInt64(), [0], [vkey], [])];
        ValueHash256[] hashes = PublicInputs.Compute([EezCalldata.EntryHash(batch.Entries[0])], [], [], batch.CallData, assignments, 1, Address.Zero);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(batch.ProofSystems, Is.EqualTo(new[] { new Address(oracle.GetProperty("proof_system").GetString()!) }),
            "precondition: the batch is verified by the recorded proof system");
        Assert.That(batch.Entries, Has.Length.EqualTo(1), "precondition: the recorded window settles one anchor entry");
        Assert.That(hashes[0], Is.EqualTo(new ValueHash256(oracle.GetProperty("public_inputs_hash").GetString()!)),
            "decoding, entry hashing and public-input hashing reproduce the hash the signer signed on the devnet");
        Assert.That(batch.Entries[0].RollingHash,
            Is.EqualTo(RollingHash.SeedL1([new StateCommitment(1, batch.Entries[0].RollupUpdates[0].CurrentRoot)], default)),
            "an anchor entry's rolling hash is the L1 seed of its state update with no proxy entry");
    }

    [TestCase(1 << 25, 128, 0, TestName = "CountBeyondTheData")]
    [TestCase(1, 1, int.MaxValue, TestName = "CountBeyondTheMemoryLimit")]
    public void ReadCount_OverLimit_IsRejected(int count, int minWords, int tokenSize)
    {
        byte[] data = new byte[1 << 25];
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(28, 4), (uint)count);
        Assert.That(() => new AbiReader(data).ReadCount(0, minWords, tokenSize), Throws.TypeOf<EezAbiException>(),
            "upstream rejects a count whose element heads overrun the data or whose tokens exceed its 1 GiB decode memory limit");
    }

    [TestCase("baseline_static_batch.hex", TestName = "PostAndVerifyBatch_UpstreamStaticBatch_RoundTripsFrozenBytes")]
    [TestCase("baseline_terminal_source.hex", TestName = "PostAndVerifyBatch_UpstreamTerminalSource_RoundTripsFrozenBytes")]
    public void PostAndVerifyBatch_UpstreamCallPatternBatch_RoundTripsFrozenBytes(string file)
    {
        string path = UpstreamVectors.PathOf(UpstreamVectors.RollupX + "crates/eez-protocol/tests/call_patterns/fixtures/" + file);
        byte[] body = Convert.FromHexString(File.ReadAllText(path).Trim());
        byte[] calldata = new byte[sizeof(uint) + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(calldata, EezCalldata.PostAndVerifyBatchSelector);
        body.CopyTo(calldata, sizeof(uint));
        Assert.That(EezCalldata.EncodePostAndVerifyBatch(EezCalldata.DecodePostAndVerifyBatch(calldata)), Is.EqualTo(calldata),
            "the frozen upstream batch decodes canonically and encodes to the same bytes");
    }

    [Test]
    public void DecodePostAndVerifyBatch_UpstreamLegacyInboundCalldata_IsRejected()
    {
        JsonElement batch = StatelessFixtures.ReadJson(UpstreamVectors.Rollup0 + "crates/eez-proof-signer/tests/fixtures/fresh-chain-inbound-2175", "postbatch.json");
        byte[] calldata = Convert.FromHexString(batch.GetProperty("abi_calldata").GetString()![2..]);
        Assert.That(calldata[..4], Is.EqualTo(new byte[] { 0x8b, 0x1a, 0x09, 0x5a }), "precondition: the superseded postBatch selector");
        Assert.That(() => EezCalldata.DecodePostAndVerifyBatch(calldata), Throws.TypeOf<EezAbiException>(),
            "upstream keeps this recording to prove the target ABI rejects superseded calldata before signing");
    }

    [Test]
    public void DecodeAliasedProofs_ScanDecodesBelowTheMemoryLimit_SignerRejectsBeforeItAllocates()
    {
        byte[] calldata = AliasedProofs(1024);
        Assert.That(EezCalldata.DecodePostedBatch(calldata, validate: false).Proofs, Has.Length.EqualTo(1024),
            "the upstream scan decodes 32 MiB of aliased proofs below its memory limit");
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<EezAbiException>(() => EezCalldata.DecodePostAndVerifyBatch(calldata));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(4L * calldata.Length), "a canonical decode stops once it would hold more than its data");
        Assert.That(() => EezCalldata.DecodePostedBatch(AliasedProofs(32768), validate: false), Throws.TypeOf<EezAbiException>(),
            "upstream rejects aliased proofs whose copies exceed its 1 GiB memory limit");
    }

    [Test]
    public void ReadCount_ChargesAccumulate_UpToTheMemoryLimit()
    {
        byte[] data = new byte[64];
        data[31] = 1;
        Assert.That(new AbiReader(data).ReadCount(0, 1, 1 << 30), Is.EqualTo(1), "upstream rejects only memory use above its limit");
        AbiReader reader = new(data);
        reader.ReadCount(0, 1, 1 << 29);
        reader.ReadCount(0, 1, 1 << 29);
        bool rejected = false;
        try { reader.ReadCount(0, 1, 1); }
        catch (EezAbiException) { rejected = true; }
        Assert.That(rejected, Is.True, "upstream charges every token of one decode to the same 1 GiB limit");
    }

    [Test]
    public void DecodePostedBatch_FalseBoolWithDirtyHighByte_DecodesTrueUnlessValidated()
    {
        byte[] calldata = EezCalldata.EncodePostAndVerifyBatch(EveryShapeBatch() with { BindMsgSenderInPublicInput = false });
        calldata[Batch(calldata) + 11 * WordSize] = 0x01;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(EezCalldata.DecodePostedBatch(calldata, validate: false).BindMsgSenderInPublicInput, Is.True,
            "upstream abi_decode reads a bool as true when any bit of its word is set");
        Assert.That(() => EezCalldata.DecodePostedBatch(calldata, validate: true), Throws.TypeOf<EezAbiException>(),
            "upstream abi_decode_validate accepts only 0 and 1");
    }

    [TestCaseSource(nameof(UpstreamLayouts))]
    public void DecodePostedBatch_NonCanonicalLayout_DecodesLikeTheUpstreamL1Scan(Func<byte[], byte[]> mutate)
    {
        byte[] canonical = EezCalldata.EncodePostAndVerifyBatch(EveryShapeBatch());
        byte[] mutated = mutate(canonical);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(EezCalldata.EncodePostAndVerifyBatch(EezCalldata.DecodePostedBatch(mutated, validate: false)), Is.EqualTo(canonical),
            "the upstream L1 scan decodes through offsets and ignores padding and trailing bytes");
        Assert.That(EezCalldata.EncodePostAndVerifyBatch(EezCalldata.DecodePostedBatch(mutated, validate: true)), Is.EqualTo(canonical),
            "upstream validation checks value words only, not the layout");
        Assert.That(() => EezCalldata.DecodePostAndVerifyBatch(mutated), Throws.TypeOf<EezAbiException>(),
            "the upstream signer accepts only the canonical encoding");
    }

    [TestCaseSource(nameof(UpstreamDirtyValues))]
    public void DecodePostedBatch_DirtyValueWord_TruncatesUnlessValidated(Func<byte[], byte[]> mutate)
    {
        byte[] canonical = EezCalldata.EncodePostAndVerifyBatch(EveryShapeBatch());
        byte[] mutated = mutate(canonical);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(EezCalldata.EncodePostAndVerifyBatch(EezCalldata.DecodePostedBatch(mutated, validate: false)), Is.EqualTo(canonical),
            "upstream abi_decode reads a value from the bits of its type and ignores the rest of the word");
        Assert.That(() => EezCalldata.DecodePostedBatch(mutated, validate: true), Throws.TypeOf<EezAbiException>(),
            "upstream abi_decode_validate rejects a value word with unclean unused bits");
        Assert.That(() => EezCalldata.DecodePostAndVerifyBatch(mutated), Throws.TypeOf<EezAbiException>(),
            "the upstream signer accepts only the canonical encoding");
    }

    [TestCaseSource(nameof(RejectedBatches))]
    public void DecodePostedBatch_InvalidCalldata_IsRejected(Func<byte[], byte[]> mutate) =>
        Assert.That(() => EezCalldata.DecodePostedBatch(mutate(EezCalldata.EncodePostAndVerifyBatch(EveryShapeBatch())), validate: false),
            Throws.TypeOf<EezAbiException>(), "upstream rejects a wrong selector and offsets or lengths that are not a usize inside the data");

    [Test]
    public void EntryHash_PinnedEntries_MatchTheContract()
    {
        ExecutionEntry entry = new([new RollupUpdate(1, Word(0x1111), Word(0x2222), Int256.Int256.Zero)], Word(0x3333), [], [], Word(0x4444), 1, true,
            [0xde, 0xad, 0xbe, 0xef]);
        StaticExecutionEntry staticEntry = new([new ExpectedRoot(1, Word(0x1111))], Word(0x5555), [], Word(0x6666), 1, true, [0xca, 0xfe]);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(EezCalldata.EntryHash(entry), Is.EqualTo(new ValueHash256("0x752aa6c5ddc53a6bfdfec261248ee29246f6e831c59d3567d2c22d80dbf93dc1")),
            "an entry hash is keccak256 of the abi-encoded entry, leading offset word included");
        Assert.That(EezCalldata.StaticEntryHash(staticEntry), Is.EqualTo(new ValueHash256("0x1a63bcaad1cc1d18331cee8e48f0074de3a9f1f887255d3dfdf44f62a08036c3")),
            "a static entry hash is keccak256 of the abi-encoded static entry");
    }

    [Test]
    public void EncodeDecode_BatchWithEveryDynamicShape_RoundTrips()
    {
        PostBatch batch = EveryShapeBatch();
        byte[] encoded = EezCalldata.EncodePostAndVerifyBatch(batch);
        PostBatch decoded = EezCalldata.DecodePostAndVerifyBatch(encoded);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(EezCalldata.EncodePostAndVerifyBatch(decoded), Is.EqualTo(encoded), "decoding then encoding reproduces the calldata");
        Assert.That(decoded.Entries[0].RollupUpdates[0].EtherDelta, Is.EqualTo(new Int256.Int256(-5)), "a negative ether delta survives as two's complement");
        Assert.That(decoded.Entries[0].RollupUpdates[1], Is.EqualTo(batch.Entries[0].RollupUpdates[1]), "static tuple arrays step by the tuple size");
        Assert.That(decoded.ExpectedRoots[1], Is.EqualTo(batch.ExpectedRoots[1]), "static tuple arrays step by the tuple size");
        Assert.That(decoded.Entries[0].ExpectedCalls[0].Calls, Has.Length.EqualTo(2), "nested dynamic arrays decode in order");
    }

    [TestCase("00000000000000007fffffffffffffffffffffffffffffffffffffffffffffff", "00000000000000007fffffffffffffffffffffffffffffffffffffffffffffff", true,
        TestName = "LargestPositive")]
    [TestCase("ffffffffffffffff800000000000000000000000000000000000000000000000", "ffffffffffffffff800000000000000000000000000000000000000000000000", true,
        TestName = "SmallestNegative")]
    [TestCase("0000000000000001800000000000000000000000000000000000000000000000", "ffffffffffffffff800000000000000000000000000000000000000000000000", false,
        TestName = "PositiveBeyondTheWidth")]
    [TestCase("ffffffffffffffff7fffffffffffffffffffffffffffffffffffffffffffffff", "00000000000000007fffffffffffffffffffffffffffffffffffffffffffffff", false,
        TestName = "NegativeNotSignExtended")]
    [TestCase("00000000000000017fffffffffffffffffffffffffffffffffffffffffffffff", "00000000000000007fffffffffffffffffffffffffffffffffffffffffffffff", false,
        TestName = "PositiveWithTheLowestExtensionBitSet")]
    public void ReadInt192_Word_SignExtendsBit191(string word, string value, bool valid)
    {
        byte[] data = Convert.FromHexString(word);
        Int256.Int256 expected = new(new UInt256(Convert.FromHexString(value), isBigEndian: true));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(new AbiReader(data).ReadInt192(0), Is.EqualTo(expected), "upstream reads the low 192 bits and sign-extends bit 191");
        Assert.That(() => new AbiReader(data, validate: true).ReadInt192(0), valid ? Throws.Nothing : Throws.TypeOf<EezAbiException>().With.Message.Contains("int192"),
            "upstream validation rejects a word whose top bytes do not sign-extend bit 191");
    }

    [Test]
    public void EncodeDecode_L2Calldata_RoundTrips()
    {
        CrossChainCall call = new(0, false, 0, new Address("0x00000000000000000000000000000000000000bb"), 0, EezConstants.Eezl2Address, 1, [4, 5]);
        L2ExecutionEntry entry = new(Word(1), [call], [new ExpectedCall(Word(2), [call], Word(3), true, [6])], Word(4), true, [7]);
        L2StaticExecutionEntry staticEntry = new(1, Word(5), [call], Word(6), false, []);
        IncomingCrossChainCall incoming = new([entry], [staticEntry]);
        ExecutionTable table = new([entry, entry], [staticEntry]);
        byte[] incomingCalldata = EezCalldata.EncodeExecuteIncomingCrossChainCall(incoming);
        byte[] tableCalldata = EezCalldata.EncodeLoadExecutionTable(table);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(EezCalldata.EncodeExecuteIncomingCrossChainCall(EezCalldata.DecodeExecuteIncomingCrossChainCall(incomingCalldata)), Is.EqualTo(incomingCalldata),
            "an inbound delivery decodes and re-encodes identically");
        Assert.That(EezCalldata.EncodeLoadExecutionTable(EezCalldata.DecodeLoadExecutionTable(tableCalldata)), Is.EqualTo(tableCalldata),
            "an execution table decodes and re-encodes identically");
        Assert.That(() => EezCalldata.DecodeLoadExecutionTable(incomingCalldata), Throws.TypeOf<EezAbiException>(),
            "calldata of one entry point is not decoded as another");
        Assert.That(() => EezCalldata.DecodeLoadExecutionTable([.. tableCalldata, 1]), Throws.TypeOf<EezAbiException>(),
            "the upstream signer accepts only the canonical encoding of a system call");
    }

    private const int Selector = 4;
    private const int WordSize = 32;

    private static TestCaseData[] UpstreamLayouts() =>
    [
        Case(static b => [.. b, .. Enumerable.Repeat((byte)0xff, WordSize)], "TrailingBytes"),
        Case(static b => SetWord([.. b[..(Selector + WordSize)], .. new byte[WordSize], .. b[(Selector + WordSize)..]], Selector, 2 * WordSize), "OuterOffsetNotCanonical"),
        Case(static b => RelocateCallData(b, padding: []), "BytesWithoutPadding"),
        Case(static b => RelocateCallData(b, padding: Enumerable.Repeat((byte)0xff, 31).ToArray()), "BytesWithNonZeroPadding"),
        Case(static b => SetWord(b, Tail(b, Batch(b), 9) + 2 * WordSize, ReadWord(b, Tail(b, Batch(b), 9) + WordSize)), "AliasedTailAndUnreadBytes"),
    ];

    private static TestCaseData[] UpstreamDirtyValues() =>
    [
        Case(static b => Set(b, Batch(b) + 10 * WordSize, 0x01), "Uint64HighBits"),
        Case(static b => Set(b, Batch(b) + 11 * WordSize, 0x01), "BoolHighBits"),
        Case(static b => Set(b, Batch(b) + 11 * WordSize + 31, 0x02), "BoolOutOfRange"),
        Case(static b => Set(b, Batch(b) + 10 * WordSize + 23, 0x01), "Uint64Byte23"),
        Case(static b => Set(b, CrossChainCall(b) + 29, 0x01), "Uint16Byte29"),
        Case(static b => Set(b, Tail(b, Batch(b), 5) + WordSize + 11, 0x01), "AddressByte11"),
        Case(static b => Set(b, Tail(b, Batch(b), 5) + WordSize, 0x01), "AddressHighBits"),
        Case(static b => Set(b, EtherDelta(b), 0x00), "Int192HighBits"),
        Case(static b => Set(b, CrossChainCall(b), 0x01), "Uint16HighBits"),
    ];

    private static TestCaseData[] RejectedBatches() =>
    [
        Case(static b => b[..^WordSize], "Truncated"),
        Case(static b => Set(b, 0, 0x00), "WrongSelector"),
        Case(static b => SetWord(b, Selector, b.Length), "OffsetPastTheData"),
        Case(static b => Set(b, Selector, 0x01), "OffsetWithHighBits"),
        Case(static b => Set(b, Selector + 23, 0x01), "OffsetByte23"),
        Case(static b => Set(b, Tail(b, Batch(b), 8) + 23, 0x01), "LengthByte23"),
        Case(static b => Set(b, Tail(b, Batch(b), 8), 0x01), "LengthWithHighBits"),
        Case(static b => SetWord(b, Tail(b, Batch(b), 8), b.Length), "LengthPastTheData"),
        Case(static b => SetWord(b, Tail(b, Batch(b), 1), b.Length / WordSize), "CountPastTheData"),
    ];

    private static TestCaseData Case(Func<byte[], byte[]> mutate, string name) => new(mutate) { TestName = name };

    private static PostBatch EveryShapeBatch()
    {
        CrossChainCall call = new(2, true, 7, new Address("0x00000000000000000000000000000000000000bb"), 3, new Address("0x00000000000000000000000000000000000000aa"),
            UInt256.MaxValue, [1, 2, 3]);
        return new PostBatch(
            [new ExpectedRoot(4, Word(0x10)), new ExpectedRoot(5, Word(0x11))],
            [new ExecutionEntry([new RollupUpdate(1, Word(1), Word(2), new Int256.Int256(-5)), new RollupUpdate(2, Word(0x12), Word(0x13), new Int256.Int256(6))], Word(3), [call],
                [new ExpectedCall(Word(4), [call, call], Word(5), false, [9])], Word(6), 1, false, new byte[33])],
            [new StaticExecutionEntry([new ExpectedRoot(1, Word(7))], Word(8), [call], Word(9), 1, true, [])],
            5, 6, [new Address("0x00000000000000000000000000000000000000cc")], [new RollupProofSystems(1, [0, 2])], [7], new byte[65], [[1], [1]],
            ulong.MaxValue, true);
    }

    private static byte[] AliasedProofs(int count)
    {
        byte[][] proofs = new byte[count][];
        proofs[0] = new byte[32 * 1024];
        for (int i = 1; i < count; i++) proofs[i] = [];
        byte[] calldata = EezCalldata.EncodePostAndVerifyBatch(EveryShapeBatch() with { Proofs = proofs });
        int elements = Tail(calldata, Batch(calldata), 9) + WordSize;
        for (int i = 1; i < count; i++) calldata.AsSpan(elements, WordSize).CopyTo(calldata.AsSpan(elements + i * WordSize));
        return calldata;
    }

    private static int Batch(byte[] calldata) => Selector + ReadWord(calldata, Selector);

    private static int Tail(byte[] calldata, int tupleStart, int field) => tupleStart + ReadWord(calldata, tupleStart + field * WordSize);

    private static int Element(byte[] calldata, int array) => array + WordSize + ReadWord(calldata, array + WordSize);

    private static int EtherDelta(byte[] calldata) => Tail(calldata, Element(calldata, Tail(calldata, Batch(calldata), 1)), 0) + 2 * WordSize;

    private static int CrossChainCall(byte[] calldata) => Element(calldata, Tail(calldata, Element(calldata, Tail(calldata, Batch(calldata), 1)), 2));

    private static int ReadWord(byte[] calldata, int position) => (int)BinaryPrimitives.ReadUInt64BigEndian(calldata.AsSpan(position + WordSize - sizeof(ulong)));

    private static byte[] RelocateCallData(byte[] calldata, byte[] padding)
    {
        int batch = Batch(calldata);
        int callData = Tail(calldata, batch, 8);
        int length = ReadWord(calldata, callData);
        return SetWord([.. calldata, .. calldata.AsSpan(callData, WordSize + length), .. padding], batch + 8 * WordSize, calldata.Length - batch);
    }

    private static byte[] Set(byte[] bytes, int index, byte value)
    {
        byte[] copy = (byte[])bytes.Clone();
        copy[index] = value;
        return copy;
    }

    private static byte[] SetWord(byte[] bytes, int position, int value)
    {
        byte[] copy = (byte[])bytes.Clone();
        copy.AsSpan(position, WordSize).Clear();
        BinaryPrimitives.WriteInt32BigEndian(copy.AsSpan(position + WordSize - sizeof(int)), value);
        return copy;
    }
}
