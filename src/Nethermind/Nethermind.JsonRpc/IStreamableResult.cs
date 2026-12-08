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

/// <summary>Marks a size-bounded result eligible for buffering on authenticated single-response HTTP requests.</summary>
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
