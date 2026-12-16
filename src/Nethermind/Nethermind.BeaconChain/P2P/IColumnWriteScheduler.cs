// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.BeaconChain.P2P;

/// <summary>Runs the data column sidecar store writes one after another, in the order they are posted.</summary>
public interface IColumnWriteScheduler
{
    /// <summary>Queues <paramref name="write"/> behind every earlier one.</summary>
    void Post(Action write);

    /// <summary>Completes once every write posted before this call has run.</summary>
    Task WaitDrain(CancellationToken cancellationToken);
}
