// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Nevm.Native;

/// <summary>Maps the opaque handles given to C callers to the objects behind them.</summary>
/// <remarks>
/// A handle is a sequence number rather than an address, so an unknown, destroyed or forged handle is reported
/// instead of being dereferenced. Numbers are shared by every table and never reused.
/// </remarks>
internal static class HandleTable<T> where T : class
{
    private static readonly ConcurrentDictionary<nint, T> Items = new();

    public static nint Add(T item)
    {
        nint handle = HandleSequence.Next();
        Items[handle] = item;
        return handle;
    }

    public static bool TryGet(nint handle, [NotNullWhen(true)] out T? item) => Items.TryGetValue(handle, out item);

    public static bool TryRemove(nint handle, [NotNullWhen(true)] out T? item) => Items.TryRemove(handle, out item);
}

internal static class HandleSequence
{
    private static long _last;

    public static nint Next() => (nint)Interlocked.Increment(ref _last);
}
