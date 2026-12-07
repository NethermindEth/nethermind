// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.JsonRpc;

/// <summary>
/// Implemented by result objects that can write themselves directly to a <see cref="PipeWriter"/>,
/// bypassing <see cref="System.Text.Json.Utf8JsonWriter"/> to avoid extra buffer copies.
/// </summary>
public interface IStreamableResult
{
    ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken);
}

/// <summary>A streamable result of bounded size that HTTP sends in one piece rather than streams.</summary>
/// <remarks>
/// Streaming flushes the body as it is written so that unbounded results do not have to be held in memory, but each
/// flush of a multi-megabyte body costs more than holding it: writing the whole body first and sending it with a
/// <c>Content-Length</c> halves the latency of a getBlobs or getPayload response with a few blobs.
/// Implement it only for results whose size the request bounds.
/// </remarks>
public interface IBoundedStreamableResult : IStreamableResult { }

/// <summary>A result whose execution can still produce an RPC error while its JSON is being written.</summary>
internal interface IDeferredExecutionResult : IStreamableResult { }

internal interface IBatchAwareStreamableResult : IStreamableResult
{
    ValueTask WriteToAsync(PipeWriter writer, bool isBatch, CancellationToken cancellationToken);
}

public enum StreamableResultStatus
{
    Complete,
    Timeout,
    Truncated,
    Cancelled,
    Failed
}

internal interface IStreamableResultWithStatus : IStreamableResult
{
    ValueTask<StreamableResultStatus> WriteToWithStatusAsync(PipeWriter writer, CancellationToken cancellationToken);
}

internal interface IBatchAwareStreamableResultWithStatus : IStreamableResultWithStatus, IBatchAwareStreamableResult
{
    ValueTask<StreamableResultStatus> WriteToWithStatusAsync(PipeWriter writer, bool isBatch, CancellationToken cancellationToken);
}
