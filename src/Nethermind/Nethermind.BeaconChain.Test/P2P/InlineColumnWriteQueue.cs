// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P;

namespace Nethermind.BeaconChain.Test.P2P;

/// <summary>Runs each store write on the caller, so it is done when the addition returns.</summary>
public sealed class InlineColumnWriteQueue : IColumnWriteQueue
{
    public static readonly InlineColumnWriteQueue Instance = new();

    public void Post(Action write) => write();

    public Task WhenWritten() => Task.CompletedTask;
}
