// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.ProofAggregation;

/// <summary>The EIP-8437 conformance vectors: the pinned aggregate proof of Marchhill/EIPs#29 (<c>assets/eip-8437</c> at
/// e5fc95cae), whose statement does not depend on the core transaction form, and this client's proof-frame instantiation of
/// its wrapper vectors (<c>proof-frame-vectors.json</c>).</summary>
/// <remarks>The specification's wrapper vectors carry transactions in the claims form of kevaundray/EIPs#7, which proof frames
/// replace, so only their form-independent parts are checked here: the dependency statement, its hint and the proof.</remarks>
[NonParallelizable] // Enables the process-wide FrameTxId.IsEnabled.
public class Eip8437VectorTests
{
    private const string ProofFrameVectors = "proof-frame-vectors.json";

    private static readonly string Directory = Path.Combine(TestContext.CurrentContext.TestDirectory, "ProofAggregation", "Eip8437Vectors");

    private bool _idWasEnabled;

    [SetUp]
    public void EnableTheId()
    {
        _idWasEnabled = FrameTxId.IsEnabled;
        FrameTxId.IsEnabled = true;
    }

    [TearDown]
    public void RestoreTheId() => FrameTxId.IsEnabled = _idWasEnabled;

    public static IEnumerable<string> WrapperVectors() => ["aggregate", "mixed_blob"];

    [TestCaseSource(nameof(WrapperVectors))]
    public void Wrapper_DecodesAndMatchesItsAnnouncementAndManifest(string name)
    {
        JsonElement vector = Load(ProofFrameVectors).GetProperty(name);
        byte[] item = Hex(vector, "wrapper_rlp");

        ProofWrapperCodec.Verdict verdict = ProofWrapperCodec.TryDecode(item, null, ProofWrapperCodec.MaxWrapperBytes, out ProofWrapper? wrapper, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verdict, Is.EqualTo(ProofWrapperCodec.Verdict.Valid), error);
            Assert.That(Announcement(wrapper!), Is.EqualTo(Hex(vector, "announcement_rlp")));
            Assert.That(ManifestResponse(wrapper!), Is.EqualTo(Hex(vector, "manifest_response_rlp")));
            Assert.That(ProofWrapperCodec.Encode(wrapper!.EncodedTransactions, wrapper.Deps, wrapper.Proof), Is.EqualTo(item), "re-encodes canonically");
        }
    }

    /// <summary>A complete transaction normalizes to its aggregate form in the wrapper, under the same <c>tx-id</c>.</summary>
    [TestCaseSource(nameof(WrapperVectors))]
    public void CompleteTransaction_NormalizesToTheWrappersEncoding(string name)
    {
        JsonElement vector = Load(ProofFrameVectors).GetProperty(name);
        ProofWrapperCodec.TryDecode(Hex(vector, "wrapper_rlp"), null, ProofWrapperCodec.MaxWrapperBytes, out ProofWrapper? wrapper, out _);
        Transaction complete = TxDecoder.Instance.DecodeCompleteNotNull(Hex(vector, "complete_transaction"), RlpBehaviors.InMempoolForm | RlpBehaviors.SkipTypedWrapping);

        byte[] normalized = ProofWrapperCodec.Normalize(complete)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrapper!.EncodedTransactions.Select(static e => ProofWrapperCodec.EncodingHash(e)), Contains.Item(ProofWrapperCodec.EncodingHash(normalized)));
            Assert.That(wrapper.Manifest, Contains.Item(complete.Hash));
        }
    }

    /// <summary>A compact item's references resolve to the full wrapper's encodings and reconstruct the same wrapper; with
    /// none resolvable, it is a cache miss to retry in full.</summary>
    [TestCaseSource(nameof(WrapperVectors))]
    public void CompactResponse_ReconstructsTheWrapper_OrMissesTheCache(string name)
    {
        JsonElement vector = Load(ProofFrameVectors).GetProperty(name);
        ProofWrapperCodec.TryDecode(Hex(vector, "wrapper_rlp"), null, ProofWrapperCodec.MaxWrapperBytes, out ProofWrapper? full, out _);
        Dictionary<ValueHash256, byte[]> cache = full!.EncodedTransactions.ToDictionary(static e => ProofWrapperCodec.EncodingHash(e), static e => e);
        byte[] compactItem = ResponseItem(Hex(vector, "compact_response_rlp"));

        ProofWrapperCodec.Verdict resolved = ProofWrapperCodec.TryDecode(compactItem, h => cache.GetValueOrDefault(h), full.Length, out ProofWrapper? reconstructed, out string? error);
        ProofWrapperCodec.Verdict missed = ProofWrapperCodec.TryDecode(compactItem, static _ => null, full.Length, out _, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.EqualTo(ProofWrapperCodec.Verdict.Valid), error);
            Assert.That(reconstructed!.Hash, Is.EqualTo(full.Hash));
            Assert.That(missed, Is.EqualTo(ProofWrapperCodec.Verdict.CacheMiss));
        }
    }

    /// <summary>The elided blob field is the empty list; an empty byte string in its place is malformed.</summary>
    [Test]
    public void ElidedBlobField_AsAnEmptyByteString_IsMalformed()
    {
        JsonElement vector = Load(ProofFrameVectors).GetProperty("mixed_blob");
        ProofWrapperCodec.TryDecode(Hex(vector, "wrapper_rlp"), null, ProofWrapperCodec.MaxWrapperBytes, out ProofWrapper? wrapper, out _);
        byte[][] encodings = [.. wrapper!.EncodedTransactions.Select(static e => (byte[])e.Clone())];
        byte[] blobTx = encodings.Single(static e => SidecarBlobField(e) is not null);
        int field = SidecarBlobField(blobTx)!.Value;
        Assert.That(blobTx[field], Is.EqualTo(0xc0), "precondition: the elided blob field is the empty list");
        blobTx[field] = 0x80;

        ProofWrapperCodec.Verdict verdict = ProofWrapperCodec.TryDecode(ProofWrapperCodec.Encode(encodings, wrapper.Deps, wrapper.Proof), null,
            ProofWrapperCodec.MaxWrapperBytes, out _, out string? error);

        Assert.That(verdict, Is.Not.EqualTo(ProofWrapperCodec.Verdict.Valid), error);
    }

    /// <summary>The pinned proof's statement is form-independent: its triples hash to the <c>deps-hash</c> both of the
    /// specification's announcements give, and the proof-frame wrapper of the same claim announces that hint.</summary>
    [Test]
    public void ProofVectors_StatementMatchesTheirDepsHashHint()
    {
        JsonElement vectors = Load("proof-vectors.json");
        ValueHash256 depsHash = Eip8288Dependencies.ComputeDepsHash(StatementDependencies(vectors));

        using (Assert.EnterMultipleScope())
        {
            foreach (JsonElement vector in vectors.GetProperty("vectors").EnumerateArray())
            {
                Assert.That(AnnouncedDepsHash(Hex(vector, "announcement_rlp")), Is.EqualTo(depsHash), vector.GetProperty("name").GetString());
            }

            Assert.That(ProofFrameWrapper(vectors, BodyStark(vectors)).DepsHash, Is.EqualTo(depsHash));
        }
    }

    /// <summary>The genuine aggregate proof verifies for the proof-frame wrapper of its claim under the pinned recursive key,
    /// and its one-byte mutation does not.</summary>
    [Test]
    public void ProofVectors_VerifyWithThePinnedBackend()
    {
        JsonElement vectors = Load("proof-vectors.json");
        JsonElement mutated = vectors.GetProperty("vectors")[1];
        byte[] stark = BodyStark(vectors);
        byte[] changed = (byte[])stark.Clone();
        changed[mutated.GetProperty("proof_byte_offset").GetInt32()] ^= (byte)mutated.GetProperty("xor").GetInt32();
        ProofWrapper wrapper = ProofFrameWrapper(vectors, stark);
        ProofWrapper corrupted = ProofFrameWrapper(vectors, changed);
        Assert.That(ProofWrapperCodec.TryDecode(wrapper.Encoded, null, wrapper.Length, out _, out string? error), Is.EqualTo(ProofWrapperCodec.Verdict.Valid), error);

        try
        {
            NativeLeanProofVerifier.Instance.EnsureAvailable();
        }
        catch (InvalidOperationException exception)
        {
            Assume.That(false, exception.Message);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ProofWrapperCodec.VerifyProof(wrapper, NativeLeanProofVerifier.Instance), Is.True);
            Assert.That(ProofWrapperCodec.VerifyProof(corrupted, NativeLeanProofVerifier.Instance), Is.False);
        }
    }

    /// <summary>Writes <c>proof-frame-vectors.json</c> to the test work directory; copy it over the checked-in file when the
    /// core encoding changes.</summary>
    [Test]
    [Explicit("Regenerates the checked-in vectors")]
    public void WriteProofFrameVectors()
    {
        Dictionary<string, Dictionary<string, string>> vectors = new()
        {
            ["aggregate"] = Vector([
                FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: true, (TestItem.KeccakA, TestItem.KeccakB), (TestItem.KeccakA, TestItem.KeccakB)),
                FrameTxTestFrames.LeanSphincsTx(1, withSecp256k1Claim: false, (TestItem.KeccakC, TestItem.KeccakD))]),
            ["mixed_blob"] = Vector([
                FrameTxTestFrames.LeanSphincsTx(2, withSecp256k1Claim: false, (TestItem.KeccakE, TestItem.KeccakF)),
                FrameTxTestFrames.LeanSphincsBlobTx(3, proofFill: 7)]),
        };

        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, ProofFrameVectors);
        File.WriteAllText(path, JsonSerializer.Serialize(vectors, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        TestContext.Out.WriteLine(path);
    }

    private static Dictionary<string, string> Vector(Transaction[] transactions)
    {
        byte[] complete = TxDecoder.Instance.Encode(transactions[0], RlpBehaviors.InMempoolForm | RlpBehaviors.SkipTypedWrapping);
        ProofWrapper wrapper = ProofWrapperTests.Wrapper(new FakeLeanProofVerifier(), transactions);
        return new()
        {
            ["wrapper_rlp"] = wrapper.Encoded.ToHexString(),
            ["announcement_rlp"] = Announcement(wrapper).ToHexString(),
            ["compact_response_rlp"] = WrappersResponse(wrapper.Hash, ProofWrapperCodec.Encode(wrapper.EncodedTransactions, wrapper.Deps, wrapper.Proof, static _ => true)).ToHexString(),
            ["manifest_response_rlp"] = ManifestResponse(wrapper).ToHexString(),
            ["complete_transaction"] = complete.ToHexString(),
        };
    }

    /// <summary>A wrapper of one proof-frame transaction claiming each of the pinned statement's dependencies, proven by
    /// <paramref name="stark"/>.</summary>
    private static ProofWrapper ProofFrameWrapper(JsonElement vectors, byte[] stark)
    {
        List<AggregatedDependency> deps = StatementDependencies(vectors);
        TxFrame[] frames = new TxFrame[deps.Count + 1];
        for (int i = 0; i < deps.Count; i++)
        {
            (ValueHash256 key, ValueHash256 msg) = (deps[i].PublicKey, deps[i].Message);
            frames[i] = FrameTxTestFrames.LeanSphincsProof(key.Bytes, msg.Bytes);
        }

        frames[^1] = FrameTxTestFrames.SelfVerify();
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA, frames);
        tx.ChainId = TestBlockchainIds.ChainId;
        tx.Hash = tx.CalculateHash();
        return ProofWrapperCodec.Create([ProofWrapperCodec.Normalize(tx)!], [tx], Eip8288Dependencies.Canonicalize(ProofWrapperCodec.AggregatedDependencies(tx)), stark);
    }

    private static List<AggregatedDependency> StatementDependencies(JsonElement vectors)
    {
        byte[] scheme = new byte[32];
        scheme[^1] = Eip8288Constants.LeanSphincsScheme;
        List<AggregatedDependency> deps = [];
        foreach (JsonElement triple in vectors.GetProperty("statement_triples").EnumerateArray())
        {
            byte[] bytes = Bytes.FromHexString(triple.GetString()!);
            Assert.That(bytes[..32], Is.EqualTo(scheme), "a leanSPHINCS triple");
            deps.Add(new AggregatedDependency(new ValueHash256(bytes.AsSpan(32, 32)), new ValueHash256(bytes.AsSpan(64, 32))));
        }

        return deps;
    }

    /// <summary>The STARK of the specification's valid proof vector: the last item of its <c>[transactions, deps,
    /// recursive-stark]</c> body.</summary>
    private static byte[] BodyStark(JsonElement vectors)
    {
        RlpReader reader = new(Hex(vectors.GetProperty("vectors")[0], "body"));
        RlpReader content = reader.EnterSequence(out _);
        content.SkipItem();
        content.SkipItem();
        return content.ReadBytes().ToArray();
    }

    private static ValueHash256 AnnouncedDepsHash(byte[] announcement)
    {
        RlpReader reader = new(announcement);
        RlpReader fields = reader.EnterSequence(out _);
        fields.SkipItem();
        fields.SkipItem();
        return new ValueHash256(fields.ReadBytes());
    }

    private static JsonElement Load(string file) => JsonDocument.Parse(File.ReadAllText(Path.Combine(Directory, file))).RootElement;

    private static byte[] Hex(JsonElement vector, string property) => Bytes.FromHexString(vector.GetProperty(property).GetString()!);

    private static byte[] Announcement(ProofWrapper wrapper) =>
        Sequence([.. Rlp.Encode(wrapper.Length), .. Rlp.Encode(wrapper.Hash), .. Rlp.Encode(new Hash256(wrapper.DepsHash)),
            .. Rlp.Encode(new Hash256(wrapper.TxsHash))]);

    /// <summary><c>ProofWrappers [request-id = 1, [[hash, item]]]</c>.</summary>
    private static byte[] WrappersResponse(Hash256 hash, byte[] item) =>
        Sequence([.. Rlp.Encode(1), .. Sequence(Sequence([.. Rlp.Encode(hash), .. item]))]);

    /// <summary><c>ProofWrapperManifests [request-id = 1, [[hash, [tx-id, ...]]]]</c>.</summary>
    private static byte[] ManifestResponse(ProofWrapper wrapper) =>
        Sequence([.. Rlp.Encode(1), .. Sequence(Sequence([.. Rlp.Encode(wrapper.Hash),
            .. Sequence([.. wrapper.Manifest.SelectMany(static h => Rlp.Encode(h))])]))]);

    private static byte[] Sequence(byte[] content)
    {
        byte[] sequence = new byte[Rlp.LengthOfSequence(content.Length)];
        content.CopyTo(sequence, Rlp.StartSequence(sequence, 0, content.Length));
        return sequence;
    }

    /// <summary>The single <c>[hash, item]</c> entry's item of a <c>ProofWrappers [request-id, [[hash, item]]]</c> response.</summary>
    private static byte[] ResponseItem(byte[] response)
    {
        RlpReader reader = new(response);
        RlpReader message = reader.EnterSequence(out _);
        message.SkipItem();
        RlpReader entries = message.EnterSequence(out _);
        RlpReader entry = entries.EnterSequence(out _);
        entry.SkipItem();
        return entry.ReadEncodedItem().ToArray();
    }

    /// <summary>The offset of the blob field in a blob-carrying network encoding, <c>FRAME_TX_TYPE || [tx, version, blobs,
    /// commitments, cell_proofs]</c>, or <see langword="null"/> for another form.</summary>
    private static int? SidecarBlobField(byte[] encoded)
    {
        RlpReader reader = new(encoded.AsSpan(1));
        RlpReader fields = reader.EnterSequence(out _);
        if (!fields.IsNextSequence) return null;
        fields.SkipItem();
        if (!fields.IsNextSequence) fields.SkipItem();
        return encoded.Length - fields.ReadEncodedItem().Length - RemainingAfter(fields);
    }

    private static int RemainingAfter(RlpReader fields)
    {
        int remaining = 0;
        while (fields.HasNext) remaining += fields.ReadEncodedItem().Length;
        return remaining;
    }
}
