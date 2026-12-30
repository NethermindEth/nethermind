// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Network.Enr;

namespace Nethermind.Network.Discovery;

/// <summary>Stands in for <see cref="NodeRecordProvider"/> when discovery is disabled and the node has no record.</summary>
public sealed class NullNodeRecordProvider : INodeRecordProvider
{
    public static NullNodeRecordProvider Instance { get; } = new();

    private NullNodeRecordProvider() { }

    public ValueTask<NodeRecord> GetCurrentAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromException<NodeRecord>(new InvalidOperationException("No node record: discovery is disabled."));
}
