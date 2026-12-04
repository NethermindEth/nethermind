// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.JsonRpc.Client;
using Nethermind.Serialization.Json;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;
using ExecutionWitness = Nethermind.Eez.Prove.ExecutionWitness;

namespace Nethermind.Eez.Proving;

/// <summary>The augmented execution witness a RollupX composer front serves.</summary>
internal sealed record FrontWitness(byte[][] State, byte[][] Codes, byte[][] Keys, byte[][] Headers);

/// <summary>Reads a window's witnesses sequentially, with a byte and item budget per reply.</summary>
internal sealed class FrontWitnessReader(HttpClient front)
{
    public const string Method = "eez_executionWitnessByBlockHash";

    private readonly WitnessArrayConverter _converter = new();
    private readonly Lock _decodeLock = new();
    private JsonSerializerOptions? _options;

    /// <param name="maxBytes">The most bytes of the reply read, so an oversized witness is refused before it is decoded.</param>
    /// <param name="maxItems">The most witness values decoded across the four lists.</param>
    /// <returns>The witness, or <see langword="null"/> when the front does not hold the block.</returns>
    /// <exception cref="HttpRequestException">The front failed, or its reply exceeds <paramref name="maxBytes"/>.</exception>
    /// <exception cref="InvalidDataException">The front answered with an error or not as JSON-RPC.</exception>
    /// <remarks>The client's timeout bounds reading the body too, which <see cref="HttpCompletionOption.ResponseHeadersRead"/> leaves out.</remarks>
    public async Task<FrontWitness?> Read(Hash256 hash, long maxBytes, int maxItems, CancellationToken token)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(front.Timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromSeconds(100) : front.Timeout);
        using HttpRequestMessage request = new(HttpMethod.Post, "")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = Method, @params = new[] { hash.ToString() } }),
        };
        using HttpResponseMessage response = await front.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(maxBytes, deadline.Token);
        using Stream body = await response.Content.ReadAsStreamAsync(deadline.Token);
        JsonRpcResponse<FrontWitness?>? reply = Decode(body, maxItems);
        return reply is null || reply.Id is not 1L || reply.JsonRpc != "2.0" ? throw new InvalidDataException($"The witness RPC answered block {hash} not as JSON-RPC.")
            : reply.Error is { } error ? throw new InvalidDataException($"The witness RPC refused block {hash}: {error.Message}")
            : reply.Result is { } witness && (witness.State is null || witness.Codes is null || witness.Keys is null || witness.Headers is null)
                ? throw new InvalidDataException($"The witness RPC omitted a witness list for block {hash}.")
                : reply.Result;
    }

    private JsonRpcResponse<FrontWitness?>? Decode(Stream body, int maxItems)
    {
        lock (_decodeLock)
        {
            if (_options is null)
            {
                _options = new JsonSerializerOptions(EthereumJsonSerializer.JsonOptions);
                _options.Converters.Insert(0, _converter);
            }

            // The body is buffered. Keep the four arrays on the same budget for this synchronous decode.
            _converter.Remaining = maxItems;
            return JsonSerializer.Deserialize<JsonRpcResponse<FrontWitness?>>(body, _options);
        }
    }

    private sealed class WitnessArrayConverter : JsonConverter<byte[][]>
    {
        public int Remaining { private get; set; }

        public override byte[][] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray || !reader.Read()) throw new JsonException();
            if (reader.TokenType == JsonTokenType.EndArray) return [];

            using ArrayPoolListRef<byte[]> items = new(Math.Clamp(Remaining, 1, 16));
            while (reader.TokenType != JsonTokenType.EndArray)
            {
                if (Remaining == 0) throw new HttpRequestException("The witness reply exceeds the remaining witness item limit.");
                Remaining--;
                if (reader.TokenType != JsonTokenType.String) throw new JsonException("Witness items must be hex strings.");
                items.Add(ByteArrayConverter.Convert(ref reader) ?? throw new JsonException("Missing witness item."));
                if (!reader.Read()) throw new JsonException();
            }

            return items.ToArray();
        }

        public override void Write(Utf8JsonWriter writer, byte[][] value, JsonSerializerOptions options) =>
            throw new NotSupportedException("The witness converter only reads replies.");
    }
}

/// <summary>Builds the per-block <c>ProveStream</c> evidence of a span.</summary>
internal static class StreamingEvidence
{
    /// <summary>The L1 headers each block carries, as inclusive number ranges; an empty range has <c>From &gt; To</c>.</summary>
    /// <param name="endpoint">The last L1 block the anchor's history imported.</param>
    /// <param name="through">The L1 block the terminal block's chain must reach: the posting parent or the historical anchor.</param>
    /// <remarks>
    /// Every block starts at its parent's history endpoint and runs to the last block its 0x46 import names; a block
    /// joining its predecessor drops the shared endpoint, and the terminal block bridges on to <paramref name="through"/>.
    /// </remarks>
    public static (ulong From, ulong To)[] L1Ranges(ulong endpoint, IReadOnlyList<Block> span, ulong through)
    {
        (ulong From, ulong To)[] ranges = new (ulong, ulong)[span.Count];
        ulong next = endpoint;
        for (int i = 0; i < ranges.Length; i++)
        {
            ulong imported = span[i].Transactions is [NativeHistoryTransaction history, ..] ? history.Envelope.Blocks[^1].Number : endpoint;
            if (imported < endpoint)
            {
                throw new InvalidOperationException($"Block {span[i].Number} imports L1 history back to {imported} below {endpoint}.");
            }

            endpoint = imported;
            ulong to = i == ranges.Length - 1 ? through : endpoint;
            if (to < endpoint)
            {
                throw new InvalidOperationException($"The L1 chain must reach {through}, below the imported {endpoint}.");
            }

            ranges[i] = (next, to);
            next = to + 1;
        }

        return ranges;
    }

    public static BlockWitness Block(Block block, byte[] rlp, FrontWitness witness, IEnumerable<ReadOnlyMemory<byte>> l1Headers)
    {
        ExecutionWitness wire = new();
        Add(wire.State, witness.State);
        Add(wire.Codes, witness.Codes);
        Add(wire.Keys, witness.Keys);
        Add(wire.Headers, witness.Headers);
        foreach (ReadOnlyMemory<byte> header in l1Headers)
        {
            wire.L1HeadersRlp.Add(ByteString.CopyFrom(header.Span));
        }

        return new BlockWitness
        {
            Number = (ulong)block.Number,
            Hash = ByteString.CopyFrom(block.Hash!.Bytes),
            ParentHash = ByteString.CopyFrom(block.ParentHash!.Bytes),
            Rlp = UnsafeByteOperations.UnsafeWrap(rlp),
            Witness = wire,
        };
    }

    public static BlockWitness Block(ProvedBlock block)
    {
        ExecutionWitness witness = new();
        Add(witness.State, block.Witness.State);
        Add(witness.Codes, block.Witness.Codes);
        Add(witness.Keys, block.Witness.Keys);
        Add(witness.Headers, block.Witness.Headers);
        return new BlockWitness
        {
            Number = block.Number,
            Hash = UnsafeByteOperations.UnsafeWrap(block.Hash.BytesToArray()),
            ParentHash = UnsafeByteOperations.UnsafeWrap(block.ParentHash.BytesToArray()),
            Rlp = UnsafeByteOperations.UnsafeWrap(block.Rlp),
            Witness = witness,
        };
    }

    private static void Add(Google.Protobuf.Collections.RepeatedField<ByteString> target, IReadOnlyList<byte[]> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            target.Add(UnsafeByteOperations.UnsafeWrap(items[i]));
        }
    }
}
