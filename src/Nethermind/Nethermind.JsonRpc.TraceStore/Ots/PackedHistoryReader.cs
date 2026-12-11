// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db.LogIndex;
using static Nethermind.JsonRpc.TraceStore.Ots.PackedHistoryDb;

namespace Nethermind.JsonRpc.TraceStore.Ots;

/// <summary>Reads certified positions directly, without P1 proofs or TraceStore blob reads.</summary>
/// <remarks>The snapshot must remain immutable after independent converter verification. Completion is not a substitute for that verification.</remarks>
internal sealed class PackedHistoryReader : IDisposable
{
    internal const string PathSetting = "Nethermind.Ots.PackedHistoryPath";
    internal const int ChunkCount = 4096;
    private readonly PackedHistoryDb _db;
    internal TraceAddressIndex.Checkpoint Coverage { get; }
    private readonly Hash256 _firstParent;

    internal PackedHistoryReader(string path)
    {
        _db = new(path);
        try
        {
            byte[] schema = _db.Get("Meta", "pk64/v1/schema"u8.ToArray());
            Coverage = ReadBinding(schema, _db.Get("Meta", "pk64/v1/complete"u8.ToArray()));
            Require(_db.Get("Meta", "pk64/v1/canonical-copied"u8.ToArray()).AsSpan().SequenceEqual(schema), "Packed canonical binding");
            byte[] next = _db.Get("Meta", "pk64/v1/canonical-next"u8.ToArray(), 8);
            Require(next.Length == 8 && BinaryPrimitives.ReadUInt64LittleEndian(next) == (ulong)Coverage.To + 1, "Packed canonical completion");
            byte[] first = Identity(Coverage.From), terminal = Identity(Coverage.To);
            Require(new Hash256(terminal.AsSpan(0, 32)) == Coverage.Hash, "Packed terminal identity");
            _firstParent = new(first.AsSpan(32));
            if (Coverage.From == 1) Require(_firstParent == Coverage.Genesis, "Packed first parent");
            if (Coverage.From == 0) Require(new Hash256(first.AsSpan(0, 32)) == Coverage.Genesis, "Packed genesis identity");
        }
        catch { _db.Dispose(); throw; }
    }

    internal static TraceAddressIndex.Checkpoint ReadBinding(byte[] schema, byte[] complete)
    {
        using JsonDocument binding = JsonDocument.Parse(schema);
        using JsonDocument completion = JsonDocument.Parse(complete);
        JsonElement b = binding.RootElement, c = completion.RootElement;
        byte[] checkpoint = Convert.FromHexString(RequiredString(b, "checkpointHex"));
        byte[] sourceSchema = Convert.FromHexString(RequiredString(b, "schemaHex"));
        byte[] progress = Convert.FromHexString(RequiredString(b, "progressHex"));
        Require(checkpoint.Length == 72 && sourceSchema.Length == 52 && progress.Length == 40, "Packed source anchor widths");
        int from = BinaryPrimitives.ReadInt32LittleEndian(checkpoint), to = BinaryPrimitives.ReadInt32LittleEndian(checkpoint.AsSpan(4));
        Require(from >= 0 && to >= from && to < int.MaxValue && b.GetProperty("from").GetInt32() == from && b.GetProperty("through").GetInt32() == to, "Packed coverage");
        Require(b.GetProperty("format").GetString() == "PK64v1" && b.GetProperty("codec").GetString() == "p4nd1enc128v32"
            && b.GetProperty("chunkCount").GetInt32() == ChunkCount && b.GetProperty("residualMax").GetInt64() == int.MaxValue, "Packed schema/codec");
        Require(sourceSchema.AsSpan(0, 4).SequenceEqual("OTP1"u8) && BinaryPrimitives.ReadInt32LittleEndian(sourceSchema.AsSpan(4)) == 2
            && BinaryPrimitives.ReadInt32LittleEndian(sourceSchema.AsSpan(8)) == 1
            && sourceSchema.AsSpan(12, 32).SequenceEqual(checkpoint.AsSpan(8, 32))
            && BinaryPrimitives.ReadInt32LittleEndian(sourceSchema.AsSpan(44)) == from
            && BinaryPrimitives.ReadInt32LittleEndian(sourceSchema.AsSpan(48)) >= 0, "Packed source schema");
        Require(BinaryPrimitives.ReadUInt64LittleEndian(progress) == (ulong)to + 1 && progress.AsSpan(8).SequenceEqual(checkpoint.AsSpan(40)), "Packed source progress");
        Require(b.GetProperty("genesisHex").GetString() == Convert.ToHexString(checkpoint.AsSpan(8, 32))
            && b.GetProperty("terminalHex").GetString() == Convert.ToHexString(checkpoint.AsSpan(40, 32)), "Packed source hashes");
        Require(b.GetProperty("scope").GetString() is { Length: >= 1 and <= 128 }
            && Path.IsPathFullyQualified(RequiredString(b, "sourcePath")), "Packed source scope/path binding");
        string inventory = RequiredString(b, "sourceFilesMetaSha256");
        Require(inventory.Length == 0 || Convert.FromHexString(inventory).Length == 32, "Packed source inventory");
        Require(c.GetProperty("format").GetString() == "PK64v1"
            && c.GetProperty("bindingSha256").GetString() == Convert.ToHexString(SHA256.HashData(schema)), "Packed completion binding");
        foreach ((string expected, string actual) in new[] { ("expectedR", "records"), ("expectedG", "groups"), ("expectedP", "postings") })
        {
            long count = b.GetProperty(expected).GetInt64();
            Require(count >= 0 && c.GetProperty(actual).GetInt64() == count && (expected != "expectedP" || count <= long.MaxValue / 28), "Packed completion counts");
        }
        Require(c.GetProperty("chunks").GetInt64() >= 0 && c.GetProperty("rawEncodedBytes").GetInt64() >= 0, "Packed completion sizes");
        return new(from, to, new(checkpoint.AsSpan(8, 32)), new(checkpoint.AsSpan(40, 32)));
    }

    private static string RequiredString(JsonElement value, string name) => value.GetProperty(name).GetString()
        ?? throw new InvalidDataException($"Missing packed history binding: {name}");

    internal bool IsCanonical(IBlockFinder blocks) => blocks.GenesisHash == Coverage.Genesis
        && blocks.FindBlockHash((ulong)Coverage.To) == Coverage.Hash;

    internal TraceAddressIndex.Candidates Find(Address address, ulong from, ulong to, bool backwards, int pageSize, IBlockFinder blocks, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Require(IsCanonical(blocks), "Packed history canonical checkpoint changed");
        ulong lower = Math.Max(from, (ulong)Coverage.From) << 16;
        ulong upper = (Math.Min(to, (ulong)Coverage.To) << 16) | ushort.MaxValue;
        (int Block, int[] Positions)[] groups = SelectBlocks(ReadChunks(), lower, upper, backwards, pageSize, Coverage, ct);
        int[] numbers = new int[groups.Length];
        int[][] positions = new int[groups.Length][];
        Hash256[] hashes = new Hash256[groups.Length];
        for (int i = 0; i < groups.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            numbers[i] = groups[i].Block;
            positions[i] = groups[i].Positions;
            hashes[i] = new(Identity(numbers[i]).AsSpan(0, 32));
            Require(blocks.FindBlockHash((ulong)numbers[i]) == hashes[i], "Packed history canonical block changed");
        }
        Require(IsCanonical(blocks), "Packed history canonical checkpoint changed");
        return new(Coverage, numbers, hashes, _firstParent, positions);

        IEnumerable<ulong[]> ReadChunks()
        {
            foreach ((byte[] key, byte[] value) in _db.Chunks(address.Bytes.ToArray(), lower, upper, backwards, ct))
            {
                ct.ThrowIfCancellationRequested();
                ulong[] decoded = Decode(value);
                Require(BinaryPrimitives.ReadUInt64BigEndian(key.AsSpan(20)) == decoded[0], "Packed chunk key/base mismatch");
                yield return decoded;
            }
        }
    }

    internal static int CompressionCapacity(int count) => checked(5 * count + (count + 127) / 128 + 1 + LogIndexStorage.CompressionAlgorithm.CompressedDataOverwrite);

    private static int DecodeCount(byte[] value)
    {
        Require(value.Length > 12, "Packed chunk header");
        int count = BinaryPrimitives.ReadInt32LittleEndian(value.AsSpan(8));
        Require(count is > 0 and <= ChunkCount && value.Length - 12 <= CompressionCapacity(count), "Packed chunk count/length");
        return count;
    }

    internal static ulong[] Decode(byte[] value)
    {
        ulong[] result = new ulong[DecodeCount(value)];
        Decode(value, result);
        return result;
    }

    internal static int Decode(byte[] value, Span<ulong> result)
    {
        int count = DecodeCount(value);
        Require(result.Length >= count, "Packed decode destination capacity");
        // Reserve the codec's full worst-case input, not just its overread, before decoding a potentially truncated payload.
        int capacity = CompressionCapacity(count) + LogIndexStorage.CompressionAlgorithm.CompressedDataOverread;
        using ArrayPoolListRef<byte> padded = new(capacity, capacity);
        value.AsSpan(12).CopyTo(padded.AsSpan());
        int residualCapacity = count + LogIndexStorage.CompressionAlgorithm.DecompressionOverrun;
        using ArrayPoolListRef<int> residuals = new(residualCapacity, residualCapacity);
        nuint consumed = LogIndexStorage.CompressionAlgorithm.Supported["p4nd1enc128v32"].Decompress(padded.AsSpan(), (nuint)count, residuals.AsSpan());
        Require(consumed == (nuint)(value.Length - 12), "Packed codec trailing/truncated data");
        ulong first = BinaryPrimitives.ReadUInt64LittleEndian(value);
        for (int i = 0; i < count; i++)
        {
            Require(residuals[i] >= 0 && (i != 0 || residuals[i] == 0) && (i == 0 || residuals[i] > residuals[i - 1]), "Packed decoded residual order");
            result[i] = checked(first + (uint)residuals[i]);
        }
        return count;
    }

    internal static (int Block, int[] Positions)[] SelectBlocks(IEnumerable<ulong[]> chunks, ulong lower, ulong upper, bool backwards,
        int pageSize, TraceAddressIndex.Checkpoint coverage, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Require(pageSize > 0, "Packed page size");
        List<(int Block, int[] Positions)> result = [];
        List<int> positions = [];
        int current = -1, matched = 0;
        bool lookahead = false;
        ulong[]? previous = null;
        foreach (ulong[] chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            Require(chunk.Length is > 0 and <= ChunkCount && chunk[^1] >= chunk[0] && chunk[^1] - chunk[0] <= int.MaxValue, "Packed chunk span/count");
            for (int i = 0; i < chunk.Length; i++)
                Require((i == 0 || chunk[i] > chunk[i - 1]) && chunk[i] >> 16 >= (ulong)coverage.From && chunk[i] >> 16 <= (ulong)coverage.To, "Packed chunk order/coverage");
            if (previous is not null)
            {
                ulong[] left = backwards ? chunk : previous, right = backwards ? previous : chunk;
                Require(left[^1] < right[0] && (left.Length == ChunkCount || right[0] - left[0] > int.MaxValue), "Packed overlapping/nonmaximal chunks");
            }
            previous = chunk;
            for (int j = 0; j < chunk.Length; j++)
            {
                ct.ThrowIfCancellationRequested();
                ulong id = chunk[backwards ? chunk.Length - j - 1 : j];
                if (id < lower || id > upper) continue;
                int block = checked((int)(id >> 16));
                if (block != current)
                {
                    if (current >= 0)
                    {
                        result.Add((current, positions.ToArray()));
                        if (lookahead) return result.ToArray();
                        matched += positions.Count;
                        lookahead = matched >= pageSize;
                    }
                    current = block;
                    positions.Clear();
                }
                positions.Add((int)(id & ushort.MaxValue));
            }
        }
        if (current >= 0) result.Add((current, positions.ToArray()));
        return result.ToArray();
    }

    private byte[] Identity(int number)
    {
        byte[] key = new byte[5];
        key[0] = (byte)'b';
        BinaryPrimitives.WriteInt32BigEndian(key.AsSpan(1), number);
        byte[] identity = _db.Get("Meta", key, 64);
        Require(identity.Length == 64, "Packed canonical identity width");
        return identity;
    }

    public void Dispose() => _db.Dispose();
}
