// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;

namespace Nevm.Native;

/// <summary>An engine behind a <c>nevm_engine</c> handle, with the guard that keeps it to one call at a time.</summary>
internal sealed class NativeEngine(NevmEngine engine, INativeState state)
{
    private int _busy;

    public NevmEngine Engine { get; } = engine;

    public INativeState State { get; } = state;

    /// <summary>Claims the engine for one call; fails while another call, on any thread or from a callback, holds it.</summary>
    public bool TryEnter() => Interlocked.Exchange(ref _busy, 1) == 0;

    public void Exit() => Volatile.Write(ref _busy, 0);
}
