#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
//
// Write one shard of the guest inputs in a tests-zkevm fixtures archive.
//
//   inputs.cs --archive <fixtures_zkevm.tar.gz> --shard <i> --shards <n> --format <zisk|raw> --out <dir> --manifest <file>
//             [--select <all|first-rejected>]
//
// Every block of `blockchain_tests` and `blockchain_tests_engine` that carries `statelessInputBytes` is
// a guest input. The engine fixtures repeat almost all of the others' inputs, so inputs are
// deduplicated, and each input's shard comes from its hash: duplicates land in the same shard and every
// shard selects its inputs without a shared index. Both sets must carry inputs, so a change of the
// archive's layout fails rather than drops a set. `zisk` writes the ZisK framing
// (`len u64le | data | zero padding to 8`), `raw` the bare input that OpenVM and SP1 read.
//
// `first-rejected` keeps only the first rejected block of each test function, a test name without its
// parameters, in fixture order. It selects before deduplicating, so a function keeps its block even when
// another function carries the same input.
//
// The manifest is `{ "unique": <selected inputs in the archive>, "inputs": [{ "input", "id", "output", "digest" }] }`,
// naming for each input the first test that carries it, the expected output and its keccak256, which
// is what OpenVM publishes.
#:property PublishAot=false
#:package BouncyCastle.Cryptography

using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Digests;

const int ZiskAlignment = 8;

Dictionary<string, string> options = [];
for (var i = 0; i < args.Length; i += 2)
{
    if (!args[i].StartsWith("--") || i + 1 >= args.Length)
        return Usage();
    options[args[i][2..]] = args[i + 1];
}

foreach (var name in (string[])["archive", "shard", "shards", "format", "out", "manifest"])
{
    if (!options.ContainsKey(name))
        return Usage();
}

if (!int.TryParse(options["shards"], out var shards) || shards <= 0 ||
    !int.TryParse(options["shard"], out var shard) || shard < 0 || shard >= shards)
{
    Console.Error.WriteLine("error: --shard must be in [0, --shards)");
    return 2;
}

if (options["format"] is not ("zisk" or "raw"))
    return Usage();
var framed = options["format"] == "zisk";

var selection = options.GetValueOrDefault("select", "all");
if (selection is not ("all" or "first-rejected"))
    return Usage();
var firstRejected = selection == "first-rejected";
HashSet<string> functionsSelected = [];

Dictionary<string, int> inputsPerSet = new() { ["blockchain_tests"] = 0, ["blockchain_tests_engine"] = 0 };
HashSet<string> unique = [];
SortedDictionary<string, (string Id, string Input, string Output)> selected = [with(StringComparer.Ordinal)];

using (var archive = File.OpenRead(options["archive"]))
using (GZipStream gzip = new(archive, CompressionMode.Decompress))
using (TarReader tar = new(gzip))
{
    while (tar.GetNextEntry() is { } entry)
    {
        if (entry.DataStream is null || !entry.Name.EndsWith(".json", StringComparison.Ordinal))
            continue;

        var set = entry.Name.Contains("/blockchain_tests_engine/", StringComparison.Ordinal) ? "blockchain_tests_engine"
            : entry.Name.Contains("/blockchain_tests/", StringComparison.Ordinal) ? "blockchain_tests"
            : null;
        if (set is null)
            continue;

        var blocksProperty = set == "blockchain_tests" ? "blocks" : "engineNewPayloads";

        using var document = JsonDocument.Parse(entry.DataStream);
        foreach (var test in document.RootElement.EnumerateObject())
        {
            if (!test.Value.TryGetProperty(blocksProperty, out var blocks))
                continue;

            foreach (var block in blocks.EnumerateArray())
            {
                if (!block.TryGetProperty("statelessInputBytes", out var inputElement) || inputElement.ValueKind != JsonValueKind.String)
                    continue;

                inputsPerSet[set]++;
                var input = HexBody(inputElement.GetString()!, test.Name);
                var output = HexBody(block.GetProperty("statelessOutputBytes").GetString()!, test.Name);
                // Byte 32 of the result is the verdict, 00 for a rejected block
                if (firstRejected && (output.AsSpan(64, 2) is not "00" || !functionsSelected.Add(test.Name.Split('[')[0])))
                    continue;

                var hash = SHA256.HashData(MemoryMarshal.AsBytes(input.AsSpan()));
                var key = Convert.ToHexStringLower(hash.AsSpan(0, 8));
                unique.Add(key);

                if (BinaryPrimitives.ReadUInt32LittleEndian(hash) % (uint)shards != shard)
                    continue;

                if (selected.TryGetValue(key, out var existing))
                {
                    if (existing.Input != input)
                    {
                        Console.Error.WriteLine($"error: {existing.Id} and {test.Name} have different inputs with the same key {key}");
                        return 1;
                    }

                    if (existing.Output != output)
                    {
                        Console.Error.WriteLine($"error: {existing.Id} and {test.Name} expect different outputs for the same input");
                        return 1;
                    }

                    continue;
                }

                selected[key] = (test.Name, input, output);
            }
        }
    }
}

foreach (var (set, count) in inputsPerSet)
{
    if (count == 0)
    {
        Console.Error.WriteLine($"error: no test in {set} carries a guest input");
        return 1;
    }
}

Directory.CreateDirectory(options["out"]);
var lengthPrefix = new byte[sizeof(ulong)];
var padding = new byte[ZiskAlignment];

using var manifestStream = File.Create(options["manifest"]);
using Utf8JsonWriter manifest = new(manifestStream, new JsonWriterOptions { Indented = true });
manifest.WriteStartObject();
manifest.WriteNumber("unique", unique.Count);
manifest.WriteStartArray("inputs");

foreach (var (key, (id, input, output)) in selected)
{
    var data = Convert.FromHexString(input);
    var name = framed ? $"{key}.ssz" : $"{key}.raw";
    using (var stream = File.Create(Path.Combine(options["out"], name)))
    {
        if (framed)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(lengthPrefix, (ulong)data.Length);
            stream.Write(lengthPrefix);
        }

        stream.Write(data);
        if (framed)
            stream.Write(padding, 0, (ZiskAlignment - data.Length % ZiskAlignment) % ZiskAlignment);
    }

    manifest.WriteStartObject();
    manifest.WriteString("input", name);
    manifest.WriteString("id", id);
    manifest.WriteString("output", output);
    manifest.WriteString("digest", Keccak256(Convert.FromHexString(output)));
    manifest.WriteEndObject();
}

manifest.WriteEndArray();
manifest.WriteEndObject();
Console.Error.WriteLine($"Wrote {selected.Count} of {unique.Count} unique inputs for shard {shard + 1}/{shards}");
return 0;

static string HexBody(string value, string test) =>
    value.StartsWith("0x", StringComparison.Ordinal) ? value[2..] : throw new FormatException($"{test}: a hex field lacks the 0x prefix");

static string Keccak256(byte[] data)
{
    KeccakDigest keccak = new(256);
    keccak.BlockUpdate(data, 0, data.Length);
    var hash = new byte[keccak.GetDigestSize()];
    keccak.DoFinal(hash, 0);
    return Convert.ToHexStringLower(hash);
}

static int Usage()
{
    Console.Error.WriteLine("usage: inputs.cs --archive <fixtures_zkevm.tar.gz> --shard <i> --shards <n> --format <zisk|raw> --out <dir> --manifest <file> [--select <all|first-rejected>]");
    return 2;
}
