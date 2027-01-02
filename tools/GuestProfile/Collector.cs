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

    /// <summary>How many times in a row a bounded run asks for the head before it takes the node for broken.</summary>
    private const int MaxHeadAttempts = 20;

    /// <summary>A block as a worker fetched it: its ZisK input and witness codes, or why there are none.</summary>
    private readonly record struct Fetched(long Number, byte[]? Input, byte[][]? Codes, string? Error);

    public static async Task<int> Run(
        Uri url, long? from, long? to, string statsPath, int parallel, int saveEvery, int keepEvery, string? keepDir,
        CancellationToken cancellationToken)
    {
        if (keepEvery < 0 || (keepEvery > 0 && keepDir is null))
        {
            Console.Error.WriteLine("--keep-every takes a positive number together with --keep-dir, where the kept inputs go");
            return 1;
        }

        ProfileStats stats = ProfileStats.Load(statsPath);
        Console.WriteLine($"Statistics {statsPath}: {stats.Blocks} blocks, {stats.Codes.Count} codes so far");

        // The node's JSON-RPC errors, such as a method it lacks, come through the log.
        EthereumJsonSerializer serializer = new([new OwnedReadOnlyListConverter()]);
        using BasicJsonRpcClient client = new(url, serializer, new SimpleConsoleLogManager(LogLevel.Error));
        ISpecProvider specProvider;
        long start;
        try
        {
            ulong chainId = await Post<ulong?>(client, cancellationToken, "eth_chainId") ?? throw new InvalidOperationException($"{url} reports no chain id");
            specProvider = InputGenerator.GetSpecProvider(chainId);
            start = from ?? await Head(client, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("Interrupted before the first block");
            return 1;
        }

        if (start > to)
        {
            Console.Error.WriteLine($"Nothing to collect: the range starts at {start}{(from is null ? ", the head," : "")} and ends at {to}");
            return 1;
        }

        Channel<Fetched> fetched = Channel.CreateBounded<Fetched>(parallel * 2);
        Task producer = Produce(client, specProvider, start, to, parallel, [.. stats.BlockNumbers], fetched.Writer, cancellationToken);

        int sinceSave = 0, profiled = 0, kept = 0, failed = 0;
        bool interrupted = false;
        try
        {
            await foreach (Fetched block in fetched.Reader.ReadAllAsync(cancellationToken))
            {
                long number = block.Number;
                if (block.Input is not { } input)
                {
                    Console.WriteLine($"{number}: {block.Error}");
                    failed++;
                    continue;
                }

                PcCensus census = new();
                bool valid;
                try
                {
                    valid = StatelessExecutor.Trace(input, census, census);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"{number}: failed to run: {ex.Message}");
                    failed++;
                    continue;
                }

                if (!valid)
                {
                    Console.WriteLine($"{number}: the guest finds the block invalid; left out");
                    failed++;
                    continue;
                }

                // A kept block tests the profile, so it stays out of what the profile is selected from.
                if (keepDir is not null && keepEvery > 0 && number % keepEvery == 0)
                {
                    Directory.CreateDirectory(keepDir);
                    // Through a temporary file, as a resumed run keeps the block again: interrupted, it leaves the earlier input whole.
                    string keptPath = Path.Join(keepDir, $"{number}.ssz");
                    await File.WriteAllBytesAsync(keptPath + ".tmp", ZiskFrame.Wrap(input), cancellationToken);
                    File.Move(keptPath + ".tmp", keptPath, overwrite: true);
                    Console.WriteLine($"{number}: kept for testing, not profiled");
                    kept++;
                    continue;
                }

                if (!stats.BlockNumbers.Add(number))
                {
                    Console.WriteLine($"{number}: already in the statistics; left out");
                    continue;
                }

                census.AddTo(stats);
                HashSet<byte[]> distinct = [with(ByteArrayEquality.Instance)];
                foreach (byte[] code in block.Codes!)
                {
                    if (distinct.Add(code)) stats.GetOrAdd(ValueKeccak.Compute(code), code).WitnessBlocks++;
                }

                stats.Blocks++;
                profiled++;

                Console.WriteLine($"{number}: {block.Codes!.Length} witness codes; {stats.Blocks} blocks profiled");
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
            interrupted = true;
        }
        finally
        {
            stats.Save(statsPath);
            Console.WriteLine($"Saved {statsPath}: {stats.Blocks} blocks, {stats.Codes.Count} codes; " +
                $"this run profiled {profiled}, kept {kept}, failed on {failed}");
        }

        if (interrupted)
        {
            // Stopping is how a run along the head ends, while a bounded one has blocks left.
            if (to is null) return 0;
            Console.Error.WriteLine($"Interrupted before the end of the range at {to}");
            await producer.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (producer.Exception is { } fault) Console.Error.WriteLine($"Fetching failed: {fault.GetBaseException().Message}");
            return 1;
        }

        // A bounded run that gets no block from the node is broken, such as on a node without the debug methods.
        if (to is not null && profiled == 0 && kept == 0 && failed > 0)
        {
            Console.Error.WriteLine($"No block of the range could be profiled or kept: all {failed} failed");
            return 1;
        }

        return 0;
    }

    /// <summary>Fetches the blocks from <paramref name="from"/> to <paramref name="to"/>, or on
    /// along the head if unset, <paramref name="parallel"/> at a time, leaving out those in <paramref name="done"/>.</summary>
    /// <remarks>A failed block is passed on with its error, so the collector reports it among the others.</remarks>
    private static async Task Produce(
        BasicJsonRpcClient client, ISpecProvider specProvider, long from, long? to, int parallel, HashSet<long> done,
        ChannelWriter<Fetched> writer, CancellationToken cancellationToken)
    {
        using SemaphoreSlim slots = new(parallel);
        List<Task> running = [];
        try
        {
            long head = -1;
            long next = from;
            int headFailures = 0;
            long skipped = 0;
            while (to is null || next <= to)
            {
                // A bounded run asks for the head again only once it needs a block past the last one it saw.
                if (to is not null && done.Contains(next))
                {
                    next++;
                    skipped++;
                    continue;
                }

                if (to is null || next > head)
                {
                    try
                    {
                        head = await Head(client, cancellationToken);
                        headFailures = 0;
                    }
                    // A node that restarts must not end a run along the head.
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested && (to is null || headFailures + 1 < MaxHeadAttempts))
                    {
                        headFailures++;
                        Console.WriteLine($"No head from the node, asking again: {ex.Message}");
                        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                        continue;
                    }
                }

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

                long number = next++;
                if (done.Contains(number))
                {
                    skipped++;
                    continue;
                }

                await slots.WaitAsync(cancellationToken);
                running.Add(Task.Run(async () =>
                {
                    try
                    {
                        Fetched block;
                        try
                        {
                            block = await Fetch(client, specProvider, number, cancellationToken);
                        }
                        // A request's own timeout cancels it too; only the collector's token stops the run.
                        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            block = new Fetched(number, null, null, $"failed to fetch: {ex.Message}");
                        }

                        await writer.WriteAsync(block, cancellationToken);
                    }
                    finally
                    {
                        slots.Release();
                    }
                }, cancellationToken));

                // Awaiting a finished worker surfaces what it threw rather than dropping it.
                for (int i = running.Count - 1; i >= 0; i--)
                {
                    if (!running[i].IsCompleted) continue;
                    await running[i];
                    running.RemoveAt(i);
                }
            }

            await Task.WhenAll(running);
            if (skipped > 0) Console.WriteLine($"Left out {skipped} blocks the statistics already hold");
        }
        finally
        {
            // The workers use the slots and the client, so none outlives this.
            await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            writer.TryComplete();
        }
    }

    /// <remarks>The client takes no token, so a cancelled request is left behind, for the client's disposal to end. One that
    /// completes all the same has its result disposed, as a witness holds pooled lists.</remarks>
    private static async Task<T?> Post<T>(BasicJsonRpcClient client, CancellationToken cancellationToken, string method, params object?[] parameters)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<T?> request = client.Post<T>(method, parameters);
        try
        {
            return await request.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = request.ContinueWith(static completed =>
            {
                if (completed.IsCompletedSuccessfully) (completed.Result as IDisposable)?.Dispose();
                else _ = completed.Exception; // Observed, so it is not reported as unhandled.
            }, TaskScheduler.Default);
            throw;
        }
    }

    private static async Task<long> Head(BasicJsonRpcClient client, CancellationToken cancellationToken) =>
        await Post<string>(client, cancellationToken, "eth_blockNumber") is { Length: > 2 } hex
            ? long.Parse(hex.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : throw new InvalidOperationException("the node returned no block number from eth_blockNumber");

    private static async Task<Fetched> Fetch(
        BasicJsonRpcClient client, ISpecProvider specProvider, long number, CancellationToken cancellationToken)
    {
        string hex = $"0x{number:x}";
        string? rlpHex = await Post<string>(client, cancellationToken, "debug_getRawBlock", hex);
        if (string.IsNullOrEmpty(rlpHex)) return new Fetched(number, null, null, "the node returned no block from debug_getRawBlock");

        Block? block = DecodeBlock(Convert.FromHexString(rlpHex[2..]));
        if (block is null) return new Fetched(number, null, null, "the block does not decode");
        // Under the wrong number it could count twice, or be both profiled and kept for testing.
        if ((long)block.Number != number) return new Fetched(number, null, null, $"the node returned block {block.Number} instead");

        using Witness? witness = await Post<Witness>(client, cancellationToken, "debug_executionWitness", hex);
        if (witness is null) return new Fetched(number, null, null, "the node returned no witness from debug_executionWitness");

        // Copied before the witness, which owns them, is disposed.
        byte[][] codes = witness.Codes.AsSpan().ToArray();
        byte[]? input = await InputGenerator.EncodeInput(block, witness, specProvider, cancellationToken);
        return input is null
            ? new Fetched(number, null, null, "the block and witness do not make a stateless input")
            : new Fetched(number, input, codes, null);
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
