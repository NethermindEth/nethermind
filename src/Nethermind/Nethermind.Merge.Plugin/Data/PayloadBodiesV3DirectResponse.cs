// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.JsonRpc;

namespace Nethermind.Merge.Plugin.Data;

/// <summary>Wraps payload body V3 results and writes JSON directly into a <see cref="PipeWriter"/>.</summary>
/// <param name="bodies">Bodies created with their dependency proof, which this response owns.</param>
public sealed class PayloadBodiesV3DirectResponse(PayloadBodiesV2DirectResponse bodies)
    : IStreamableResult, IReadOnlyList<ExecutionPayloadBodyV3Result?>, IDisposable
{
    public int Count => bodies.Count;

    public ExecutionPayloadBodyV3Result? this[int index] => (ExecutionPayloadBodyV3Result?)bodies[index];

    public ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken) => bodies.WriteToAsync(writer, cancellationToken);

    public IEnumerator<ExecutionPayloadBodyV3Result?> GetEnumerator()
    {
        for (int i = 0, count = Count; i < count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose() => bodies.Dispose();
}
