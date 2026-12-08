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
/// <remarks>ZisK only: its input lasts the whole run, so the list is still there when the tries are attached and
/// when the nodes are read. <paramref name="attached"/> tells that decoding the input attached the list already.</remarks>
internal sealed unsafe class ZiskWitnessNodes(byte* list, int length, int count, bool attached, Func<byte[][]> readNodes)
    : IOwnedReadOnlyList<byte[]>
{
    private byte[][]? _items;
    private byte[][] Items => _items ??= readNodes();
    /// <summary>Hands the list to libziskos's tries, unless decoding has; see <see cref="Accelerators.ZiskMptAttach"/>.</summary>
    public bool TryAttach() => attached || Accelerators.ZiskMptAttach(list, (uint)length) == Accelerators.ZiskMptAttachResult.Attached;
    public int Count => count;
    public byte[] this[int index] => Items[index];
    public ReadOnlySpan<byte[]> AsSpan() => Items;
    public IEnumerator<byte[]> GetEnumerator() => ((IEnumerable<byte[]>)Items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Dispose() { }
}
