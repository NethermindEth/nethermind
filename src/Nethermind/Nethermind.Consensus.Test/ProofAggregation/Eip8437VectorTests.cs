// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.ProofAggregation;

/// <summary>The EIP-8437 conformance vectors (Marchhill/EIPs#29 at c9e56e57, <c>assets/eip-8437</c>): wrapper encoding,
/// announcement hints and flags, transaction hashes, compact references, normalization of a complete transaction, and the
/// pinned leanVM aggregate.</summary>
public class Eip8437VectorTests
{
    private static readonly string Directory = Path.Combine(TestContext.CurrentContext.TestDirectory, "ProofAggregation", "Eip8437Vectors");

    // EIP8288-ISSUE: the pinned vectors predate the 36-byte leanSPHINCS public key and leanVM protocol 6; regenerate upstream.
    private const string StaleVectors = "The EIP-8437 vectors encode 32-byte key hashes and a leanVM protocol 1 aggregate";


    public static IEnumerable<string> WrapperVectors() => ["aggregate", "mixed_blob"];

    [Ignore(StaleVectors)]
    [TestCaseSource(nameof(WrapperVectors))]
    public void Wrapper_DecodesAndMatchesItsAnnouncement(string name)
    {
        JsonElement vector = Load("wrapper-vectors.json").GetProperty(name);
        byte[] item = Hex(vector, "wrapper_rlp");

        ProofWrapperCodec.Verdict verdict = ProofWrapperCodec.TryDecode(item, null, ProofWrapperCodec.MaxWrapperBytes, out ProofWrapper? wrapper, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verdict, Is.EqualTo(ProofWrapperCodec.Verdict.Valid), error);
            Assert.That(Announcement(wrapper!), Is.EqualTo(Hex(vector, "announcement_rlp")));
            Assert.That(ProofWrapperCodec.Encode(wrapper!.EncodedTransactions, wrapper.Deps, wrapper.Proof), Is.EqualTo(item), "re-encodes canonically");
        }
    }

    [Ignore(StaleVectors)]
    [TestCaseSource(nameof(WrapperVectors))]
    public void PooledTransaction_NormalizesToTheWrappersEncoding_UnderItsTxId(string name)
    {
        JsonElement vector = Load("wrapper-vectors.json").GetProperty(name);
        ProofWrapperCodec.TryDecode(Hex(vector, "wrapper_rlp"), null, ProofWrapperCodec.MaxWrapperBytes, out ProofWrapper? wrapper, out _);
        MempoolTransaction pooled = MempoolTxDecoder.Instance.DecodeCompleteNotNull(Hex(vector, "pooled_transaction"), RlpBehaviors.SkipTypedWrapping);

        byte[] normalized = ProofWrapperCodec.Normalize(pooled)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrapper!.EncodedTransactions.Select(static e => ProofWrapperCodec.EncodingHash(e)), Contains.Item(ProofWrapperCodec.EncodingHash(normalized)));
            Assert.That(wrapper.Manifest, Contains.Item(FrameTxId.Compute(pooled.Transaction, stable: true)), "the complete form has the aggregate form's hash");
        }
    }

    /// <summary>A compact item's references resolve to the full wrapper's encodings and reconstruct the same wrapper; with
    /// none resolvable, it is a cache miss to retry in full.</summary>
    [Ignore(StaleVectors)]
    [TestCaseSource(nameof(WrapperVectors))]
    public void CompactResponse_ReconstructsTheWrapper_OrMissesTheCache(string name)
    {
        JsonElement vector = Load("wrapper-vectors.json").GetProperty(name);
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
    [Ignore(StaleVectors)]
    [Test]
    public void ElidedBlobField_AsAnEmptyByteString_IsMalformed()
    {
        JsonElement vector = Load("wrapper-vectors.json").GetProperty("mixed_blob");
        ProofWrapperCodec.TryDecode(Hex(vector, "wrapper_rlp"), null, ProofWrapperCodec.MaxWrapperBytes, out ProofWrapper? wrapper, out _);
        byte[][] encodings = [.. wrapper!.EncodedTransactions.Select(static e => (byte[])e.Clone())];
        byte[] blobTx = encodings.Single(static e => SidecarBlobField(e) is { } field && e[field] == 0xc0);
        blobTx[SidecarBlobField(blobTx)!.Value] = 0x80;

        ProofWrapperCodec.Verdict verdict = ProofWrapperCodec.TryDecode(ProofWrapperCodec.Encode(encodings, wrapper.Deps, wrapper.Proof), null,
            ProofWrapperCodec.MaxWrapperBytes, out _, out string? error);

        Assert.That(verdict, Is.Not.EqualTo(ProofWrapperCodec.Verdict.Valid), error);
    }

    /// <summary>The position of the blob field in a blob-carrying network encoding, <c>FRAME_TX_TYPE || [tx, version, blobs,
    /// commitments, cell_proofs]</c>, or <see langword="null"/> for the plain typed payload.</summary>
    private static int? SidecarBlobField(byte[] encoded)
    {
        int position = 1;
        Enter(encoded, ref position);
        if (encoded[position] < 0xc0) return null;
        Skip(encoded, ref position);
        Skip(encoded, ref position);
        return position;
    }

    [Test]
    public void Announcements_AreTheWrappersHints()
    {
        JsonElement wrappers = Load("wrapper-vectors.json");
        string[] expected = [.. WrapperVectors().Select(n => wrappers.GetProperty(n).GetProperty("announcement_rlp").GetString()!)];

        string[] announced = [.. Load("announcement-vectors.json").EnumerateArray().Select(static v => v.GetProperty("announcement_rlp").GetString()!)];

        Assert.That(announced, Is.EquivalentTo(expected));
    }

    /// <summary>The genuine leanVM aggregate verifies against its exact claims and its one-byte mutation does not; both match
    /// their announcements, as the transport checks run before proof verification.</summary>
    [Ignore(StaleVectors)]
    [Test]
    public void ProofVectors_VerifyWithThePinnedBackend()
    {
        JsonElement vectors = Load("proof-vectors.json").GetProperty("vectors");
        JsonElement valid = vectors[0];
        JsonElement mutated = vectors[1];
        ProofWrapperCodec.TryDecode(Hex(valid, "body"), null, ProofWrapperCodec.MaxWrapperBytes, out ProofWrapper? wrapper, out string? error);
        Assert.That(wrapper, Is.Not.Null, error);
        byte[] changed = (byte[])wrapper!.Proof.Clone();
        changed[mutated.GetProperty("proof_byte_offset").GetInt32()] ^= (byte)mutated.GetProperty("xor").GetInt32();
        ProofWrapper corrupted = ProofWrapperCodec.Create(wrapper.EncodedTransactions, wrapper.Transactions, [.. wrapper.Deps], changed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Announcement(wrapper), Is.EqualTo(Hex(valid, "announcement_rlp")));
            Assert.That(Announcement(corrupted), Is.EqualTo(Hex(mutated, "announcement_rlp")));
        }

        try
        {
            NativeLeanProofVerifier.Instance.EnsureAvailable();
        }
        catch (NativeLeanBackendException exception)
        {
            Assume.That(false, exception.Message);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ProofWrapperCodec.VerifyProof(wrapper, NativeLeanProofVerifier.Instance), Is.True);
            Assert.That(ProofWrapperCodec.VerifyProof(corrupted, NativeLeanProofVerifier.Instance), Is.False);
        }
    }

    private static JsonElement Load(string file) => JsonDocument.Parse(File.ReadAllText(Path.Combine(Directory, file))).RootElement;

    private static byte[] Hex(JsonElement vector, string property) => Bytes.FromHexString(vector.GetProperty(property).GetString()!);

    private static byte[] Announcement(ProofWrapper wrapper)
    {
        byte[] content = [.. Rlp.Encode(wrapper.Length), .. Rlp.Encode(wrapper.Hash), .. Rlp.Encode(new Hash256(wrapper.DepsHash)),
            .. Rlp.Encode(new Hash256(wrapper.TxsHash)), .. Rlp.Encode((ulong)wrapper.Flags)];
        byte[] announcement = new byte[Rlp.LengthOfSequence(content.Length)];
        content.CopyTo(announcement, Rlp.StartSequence(announcement, 0, content.Length));
        return announcement;
    }

    /// <summary>The single <c>[hash, item]</c> entry's item of a <c>ProofWrappers [request-id, [[hash, item]]]</c> response.</summary>
    private static byte[] ResponseItem(byte[] response)
    {
        int position = 0;
        Enter(response, ref position);
        Skip(response, ref position);
        Enter(response, ref position);
        Enter(response, ref position);
        Skip(response, ref position);
        int start = position;
        Skip(response, ref position);
        return response[start..position];
    }

    private static (int Header, int Length) Header(byte[] rlp, int position)
    {
        byte prefix = rlp[position];
        return prefix switch
        {
            < 0x80 => (0, 1),
            <= 0xb7 => (1, prefix - 0x80),
            < 0xc0 => (1 + prefix - 0xb7, BigLength(rlp, position + 1, prefix - 0xb7)),
            <= 0xf7 => (1, prefix - 0xc0),
            _ => (1 + prefix - 0xf7, BigLength(rlp, position + 1, prefix - 0xf7)),
        };
    }

    private static int BigLength(byte[] rlp, int position, int bytes)
    {
        int length = 0;
        for (int i = 0; i < bytes; i++) length = (length << 8) | rlp[position + i];
        return length;
    }

    private static void Enter(byte[] rlp, ref int position) => position += Header(rlp, position).Header;

    private static void Skip(byte[] rlp, ref int position)
    {
        (int header, int length) = Header(rlp, position);
        position += header + length;
    }
}
