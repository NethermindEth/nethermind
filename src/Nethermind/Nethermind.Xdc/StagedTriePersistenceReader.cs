// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.Trie;

namespace Nethermind.Xdc;

/// <summary>Reads a state that a state sync staged on the patricia trie, before any of it is in flat.</summary>
/// <remarks>
/// Reports <see cref="MigrationCursor.Start"/>, so every account and slot is read by walking the trie from
/// <see cref="CurrentState"/>'s root, and serves the trie nodes of that walk from the trie store by path and hash. Nothing
/// is read flat: the flat columns hold no part of the staged state.
/// </remarks>
internal sealed class StagedTriePersistenceReader(INodeStorage nodeStorage, StateId stateId) : IPersistence.IPersistenceReader
{
    private readonly NoopPersistenceReader _flat = new();

    public StateId CurrentState { get; } = stateId;

    public bool IsPreimageMode => false;

    public MigrationCursor? GetMigrationCursor() => MigrationCursor.Start;

    public Account? GetAccount(Address address) => null;

    public bool TryGetSlot(Address address, in UInt256 slot, ref UInt256 outValue) => false;

    public bool TryLoadStateRlp<TArg>(in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct =>
        nodeStorage.TryGet(null, path, hash, flags, action, arg);

    public bool TryLoadStorageRlp<TArg>(in ValueHash256 address, in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct =>
        nodeStorage.TryGet(address, path, hash, flags, action, arg);

    public bool TryLoadStateRlp<TArg>(in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => false;

    public bool TryLoadStorageRlp<TArg>(Hash256 address, in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => false;

    public byte[]? GetAccountRaw(in ValueHash256 addrHash) => null;

    public bool TryGetStorageRaw(in ValueHash256 addrHash, in ValueHash256 slotHash, ref UInt256 value) => false;

    public IPersistence.IFlatIterator CreateAccountIterator(in ValueHash256 startKey, in ValueHash256 endKey) => _flat.CreateAccountIterator(startKey, endKey);

    public IPersistence.IFlatIterator CreateStorageIterator(in ValueHash256 accountKey, in ValueHash256 startSlotKey, in ValueHash256 endSlotKey) =>
        _flat.CreateStorageIterator(accountKey, startSlotKey, endSlotKey);

    public void Dispose() { }
}
