// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks.Dataflow;

namespace Nethermind.RpcTests.Generator;

public static class TestGenerator
{
    public static async Task<int> GenerateAsync(ExecutionArgs args, CancellationToken ct)
    {
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        return args.Client is { } client
            ? await GenerateViaClientAsync(args, client, cancellation)
            : await GenerateFromReportAsync(args, cancellation);
    }

    private static async Task<int> GenerateFromReportAsync(ExecutionArgs args, CancellationTokenSource cancellation)
    {
        Filter filter = new(args);
        await using TestWriter writer = new(filter, args.OutputPath);

        BufferBlock<TestCase> requestsBuffer = new(new DataflowBlockOptions
        {
            BoundedCapacity = 100_000
        });

        ActionBlock<TestCase> writerBlock = new(
            writer.WriteAsync,
            new ExecutionDataflowBlockOptions { MaxDegreeOfParallelism = 1, BoundedCapacity = 10_000 }
        );

        requestsBuffer.LinkTo(writerBlock, new DataflowLinkOptions { PropagateCompletion = true });

        ReportProcessor processor = new(args.Sources, requestsBuffer, filter);
        await ProcessAsync(processor, writerBlock.Completion, cancellation);

        return writer.OutputCount;
    }

    private static async Task<int> GenerateViaClientAsync(ExecutionArgs args, Uri client, CancellationTokenSource cancellation)
    {
        using HttpClient httpClient = new();
        httpClient.Timeout = TimeSpan.FromMinutes(5);

        Filter filter = new(args);
        RequestSender sender = new(client, httpClient);
        await using TestWriter writer = new(filter, args.OutputPath);

        CancellationToken ct = cancellation.Token;
        BufferBlock<TestInfo> requestsBuffer = new(new DataflowBlockOptions
        {
            BoundedCapacity = 100_000
        });

        TransformBlock<TestInfo, TestCase> senderBlock = new(
            info => sender.SendAsync(info, ct),
            new ExecutionDataflowBlockOptions
            {
                MaxDegreeOfParallelism = args.Parallelism,
                BoundedCapacity = args.Parallelism,
                CancellationToken = ct
            }
        );

        ActionBlock<TestCase> writerBlock = new(
            writer.WriteAsync,
            new ExecutionDataflowBlockOptions { MaxDegreeOfParallelism = 1, BoundedCapacity = 10_000 }
        );

        requestsBuffer.LinkTo(senderBlock, new DataflowLinkOptions { PropagateCompletion = true });
        senderBlock.LinkTo(writerBlock, new DataflowLinkOptions { PropagateCompletion = true });

        RequestProcessor processor = new(args.Sources, requestsBuffer, filter);
        await ProcessAsync(processor, writerBlock.Completion, cancellation);
        return writer.OutputCount;
    }

    private static async Task ProcessAsync<T>(JsonlProcessor<T> processor, Task writerCompletion, CancellationTokenSource cancellation)
    {
        Task processing = processor.ProcessAllAsync(cancellation.Token);
        if (await Task.WhenAny(processing, writerCompletion) == writerCompletion && !writerCompletion.IsCompletedSuccessfully)
        {
            // A faulted writer stops draining the bounded input queue.
            await cancellation.CancelAsync();
            await processing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        else
        {
            await processing;
        }

        await writerCompletion;
    }
}
