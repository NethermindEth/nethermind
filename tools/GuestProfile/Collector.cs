// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Globalization;
using System.Threading.Channels;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc.Client;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Stateless.Execution;
using Nethermind.StatelessInputGen;

namespace Nethermind.GuestProfile;

/// <summary>Fetches blocks with their witnesses from a node, runs them as the guest does and adds what ran to the statistics.</summary>
internal static class Collector
{
    /// <summary>How far behind the head a node keeps the state a witness needs, less a margin: a follower further behind skips ahead.</summary>
    private const long FollowWindow = 96;

    public static async Task<int> Run(
        Uri url, long? from, long? to, string statsPath, int parallel, int saveEvery, int keepEvery, string? keepDir,
        CancellationToken cancellationToken)
    {
        EthereumJsonSerializer serializer = new([new OwnedReadOnlyListConverter()]);
        using BasicJsonRpcClient client = new(url, serializer, NullLogManager.Instance);
        ulong chainId = await client.Post<ulong?>("eth_chainId") ?? throw new InvalidOperationException($"{url} reports no chain id");
        ISpecProvider specProvider = InputGenerator.GetSpecProvider(chainId);
        ProfileStats stats = ProfileStats.Load(statsPath);
        Console.WriteLine($"Statistics {statsPath}: {stats.Blocks} blocks, {stats.Codes.Count} codes so far");

        Channel<(long Number, byte[] Input, IReadOnlyList<byte[]> Codes)> fetched =
            Channel.CreateBounded<(long, byte[], IReadOnlyList<byte[]>)>(parallel * 2);
        Task producer = Produce(client, specProvider, from, to, parallel, fetched.Writer, cancellationToken);

        int sinceSave = 0;
        try
        {
            await foreach ((long number, byte[] input, IReadOnlyList<byte[]> codes) in fetched.Reader.ReadAllAsync(cancellationToken))
            {
                PcCensus census = new();
                bool valid;
                try
                {
                    valid = StatelessExecutor.Trace(input, census);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"{number}: failed to run: {ex.Message}");
                    continue;
                }

                if (!valid)
                {
                    Console.WriteLine($"{number}: the guest finds the block invalid; left out");
                    continue;
                }

                // A kept block tests the profile, so it stays out of what the profile is selected from.
                if (keepDir is not null && keepEvery > 0 && number % keepEvery == 0)
                {
                    Directory.CreateDirectory(keepDir);
                    await File.WriteAllBytesAsync(Path.Join(keepDir, $"{number}.ssz"), ZiskFrame.Wrap(input), cancellationToken);
                    Console.WriteLine($"{number}: kept for testing, not profiled");
                    continue;
                }

                census.AddTo(stats);
                foreach (byte[] code in codes.Distinct(ByteArrayEquality.Instance))
                    stats.GetOrAdd(ValueKeccak.Compute(code), code).WitnessBlocks++;
                stats.Blocks++;

                Console.WriteLine($"{number}: {codes.Count} witness codes; {stats.Blocks} blocks profiled");
                if (++sinceSave >= saveEvery)
                {
                    stats.Save(statsPath);
                    sinceSave = 0;
                }
            }

            await producer;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            stats.Save(statsPath);
            Console.WriteLine($"Saved {statsPath}: {stats.Blocks} blocks, {stats.Codes.Count} codes");
        }

        return 0;
    }

    /// <summary>Fetches the blocks from <paramref name="from"/> (the head if unset) to <paramref name="to"/>, or on
    /// along the head if unset, <paramref name="parallel"/> at a time.</summary>
    private static async Task Produce(
        BasicJsonRpcClient client, ISpecProvider specProvider, long? from, long? to, int parallel,
        ChannelWriter<(long, byte[], IReadOnlyList<byte[]>)> writer, CancellationToken cancellationToken)
    {
        using SemaphoreSlim slots = new(parallel);
        List<Task> running = [];
        try
        {
            long next = from ?? await Head(client);
            while (to is null || next <= to)
            {
                long head = await Head(client);
                if (to is null && head - next > FollowWindow)
                {
                    Console.WriteLine($"Behind the head by {head - next} blocks: skipping to {head - FollowWindow / 2}");
                    next = head - FollowWindow / 2;
                }

                if (next > head)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                    continue;
                }

                await slots.WaitAsync(cancellationToken);
                long number = next++;
                running.Add(Task.Run(async () =>
                {
                    try
                    {
                        (long, byte[], IReadOnlyList<byte[]>)? item = await Fetch(client, specProvider, number, cancellationToken);
                        if (item is { } fetched) await writer.WriteAsync(fetched, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Console.WriteLine($"{number}: failed to fetch: {ex.Message}");
                    }
                    finally
                    {
                        slots.Release();
                    }
                }, cancellationToken));
                running.RemoveAll(t => t.IsCompleted);
            }

            await Task.WhenAll(running);
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private static async Task<long> Head(BasicJsonRpcClient client) =>
        long.Parse((await client.Post<string>("eth_blockNumber"))![2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static async Task<(long, byte[], IReadOnlyList<byte[]>)?> Fetch(
        BasicJsonRpcClient client, ISpecProvider specProvider, long number, CancellationToken cancellationToken)
    {
        string hex = $"0x{number:x}";
        string? rlpHex = await client.Post<string>("debug_getRawBlock", hex);
        if (string.IsNullOrEmpty(rlpHex)) return null;

        Block? block = DecodeBlock(Convert.FromHexString(rlpHex[2..]));
        if (block is null) return null;

        using Witness? witness = await client.Post<Witness>("debug_executionWitness", hex);
        if (witness is null)
        {
            Console.WriteLine($"{number}: the node has no witness");
            return null;
        }

        IReadOnlyList<byte[]> codes = witness.Codes.ToArray();
        byte[]? input = await InputGenerator.EncodeInput(block, witness, specProvider, cancellationToken);
        return input is null ? null : (number, input, codes);
    }

    private static Block? DecodeBlock(byte[] rlp)
    {
        RlpReader reader = new(rlp);
        Block? block = Rlp.GetDecoderOrThrow<Block>().Decode(ref reader, RlpBehaviors.None);
        reader.CheckEnd();
        return block;
    }

    private sealed class ByteArrayEquality : IEqualityComparer<byte[]>
    {
        public static readonly ByteArrayEquality Instance = new();
        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);
        public int GetHashCode(byte[] obj) => HashCode.Combine(obj.Length, obj.Length > 0 ? obj[0] : 0, obj.Length > 8 ? BitConverter.ToInt64(obj, obj.Length - 8) : 0);
    }
}
