// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Int256;

namespace Nethermind.Core;

/// <summary>A storage slot index as an <see cref="Collections.OptimizedDictionary{TKey, TValue}"/> key.</summary>
/// <remarks>
/// The guest's map hashes a key through its own <see cref="GetHashCode"/> and takes no custom comparer, so the key
/// carries the hash <see cref="UInt256Comparer"/> gives slot indexes. On the host, the map then calls hash and equality
/// directly rather than through an interface call per probe.
/// </remarks>
internal readonly struct StorageSlotKey(in UInt256 index) : IEquatable<StorageSlotKey>
{
    public readonly UInt256 Index = index;

    /// <summary>Reads <paramref name="index"/> as a key, in place, where the implicit conversion copies it into a temporary.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref readonly StorageSlotKey Of(in UInt256 index) => ref Unsafe.As<UInt256, StorageSlotKey>(ref Unsafe.AsRef(in index));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(StorageSlotKey other) => Index.Equals(in other.Index);

    public override bool Equals(object? obj) => obj is StorageSlotKey other && Equals(other);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetHashCode() => UInt256Comparer.Instance.GetHashCode(Index);

    public static implicit operator StorageSlotKey(in UInt256 index) => new(in index);

    public static implicit operator UInt256(in StorageSlotKey key) => key.Index;
}
