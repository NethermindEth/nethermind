// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using Nethermind.Core.Collections;
using Nethermind.Zkvm.Abstractions;

namespace Nethermind.Consensus.Stateless;

/// <summary>The witness state nodes as the SSZ list of them where the input holds it, whose nodes libziskos's tries
/// copy and key, with the nodes available to managed consumers on demand.</summary>
/// <remarks>ZisK only: its input lasts the whole run, so the list is still there when the nodes are read.
/// <paramref name="attached"/> tells that decoding the input attached the list to the tries. Where it did not, the tries
/// had no memory for the nodes, and the guest frees none, so a second attempt would only hold memory the managed tries
/// need.</remarks>
internal sealed class ZiskWitnessNodes(int count, bool attached, Func<byte[][]> readNodes)
    : IOwnedReadOnlyList<byte[]>
{
    private byte[][]? _items;
    private byte[][] Items => _items ??= readNodes();
    /// <summary>Whether decoding handed the list to libziskos's tries; see <see cref="Accelerators.ZiskMptAttach"/>.</summary>
    public bool TryAttach() => attached;
    public int Count => count;
    public byte[] this[int index] => Items[index];
    public ReadOnlySpan<byte[]> AsSpan() => Items;
    public IEnumerator<byte[]> GetEnumerator() => ((IEnumerable<byte[]>)Items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Dispose() { }
}
