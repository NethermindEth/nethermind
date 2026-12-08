// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks.Dataflow;

namespace Nethermind.RpcTests.Generator;

public static class TestGenerator
{
    public static async Task<int> GenerateAsync(ExecutionArgs args, CancellationToken ct)
    {
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken token = cancellation.Token;
        Filter filter = new(args);
        await using TestWriter writer = new(filter, args.OutputPath);
        ActionBlock<TestCase> writerBlock = new(
            test => writer.WriteAsync(test, token),
            new ExecutionDataflowBlockOptions { BoundedCapacity = args.WriterCapacity, CancellationToken = token }
        );

        DataflowBlockOptions inputOptions = new() { BoundedCapacity = args.InputCapacity, CancellationToken = token };
        DataflowLinkOptions linkOptions = new() { PropagateCompletion = true };

        if (args.Client is { } client)
        {
            using HttpClient httpClient = new() { Timeout = TimeSpan.FromMinutes(5) };
            RequestSender sender = new(client, httpClient);
            BufferBlock<TestInfo> requestsBuffer = new(inputOptions);
            TransformBlock<TestInfo, TestCase> senderBlock = new(
                info => sender.SendAsync(info, token),
                new ExecutionDataflowBlockOptions
                {
                    MaxDegreeOfParallelism = args.Parallelism,
                    BoundedCapacity = args.Parallelism,
                    CancellationToken = token
                }
            );

            requestsBuffer.LinkTo(senderBlock, linkOptions);
            senderBlock.LinkTo(writerBlock, linkOptions);

            RequestProcessor processor = new(args.Sources, requestsBuffer, filter);
            await ProcessAsync(processor.ProcessAllAsync(token), writerBlock.Completion, cancellation, senderBlock.Completion);
        }
        else
        {
            BufferBlock<TestCase> requestsBuffer = new(inputOptions);
            requestsBuffer.LinkTo(writerBlock, linkOptions);

            ReportProcessor processor = new(args.Sources, requestsBuffer, filter);
            await ProcessAsync(processor.ProcessAllAsync(token), writerBlock.Completion, cancellation, Task.CompletedTask);
        }

        return writer.OutputCount;
    }

    private static async Task ProcessAsync(Task producer, Task writer, CancellationTokenSource cancellation, Task sender)
    {
        try
        {
            // Completion propagates downstream only. A failed writer can leave the producer blocked in SendAsync.
            Task first = await Task.WhenAny(producer, writer);
            await first;
            await Task.WhenAll(producer, writer);
        }
        catch
        {
            await cancellation.CancelAsync();
            await Task.WhenAll(producer, sender, writer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
    }
}
