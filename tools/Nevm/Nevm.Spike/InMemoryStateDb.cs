// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nevm.Spike;

/// <summary>
/// Dictionary-backed state source: the Nethermind analogue of revm's <c>InMemoryDB</c>.
/// Implements the narrow <see cref="IWorldStateScopeProvider"/> seam (account / storage / code reads + write batch);
/// journaling, snapshots, transient storage and original values come from the <c>WorldState</c> on top of it.
/// No trie: roots are reported as the empty tree hash.
/// </summary>
public sealed class InMemoryStateDb : IWorldStateScopeProvider, IWorldStateScopeProvider.IScope, IWorldStateScopeProvider.ICodeDb
{
    private readonly Dictionary<AddressAsKey, Account> _accounts = [];
    private readonly Dictionary<AddressAsKey, Dictionary<UInt256, UInt256>> _storage = [];
    private readonly Dictionary<ValueHash256, byte[]> _code = [];

    // Provider
    public bool HasRoot(BlockHeader? baseBlock) => true;
    public bool HasStateForTargetBlock(BlockHeader targetBlock) => true;

    public bool TryBeginScopeAtTarget(BlockHeader targetBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        scope = this;
        return true;
    }

    public bool TryBeginScope(BlockHeader? baseBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        scope = this;
        return true;
    }

    // Scope
    public Hash256 RootHash => Keccak.EmptyTreeHash;
    public void UpdateRootHash() { }
    public Account? Get(Address address) => _accounts.TryGetValue(address, out Account? account) ? account : null;
    public void HintGet(Address address, Account? account) { }
    public IWorldStateScopeProvider.ICodeDb CodeDb => this;
    public IWorldStateScopeProvider.IStorageTree CreateStorageTree(Address address) => new StorageView(this, address);
    public IWorldStateScopeProvider.IWorldStateWriteBatch StartWriteBatch(int estimatedAccountNum) => new WriteBatch(this);
    public void Commit(ulong blockNumber) { }
    public Task HintBal(ReadOnlyBlockAccessList bal, IWorldStateScopeProvider.IAsyncBalReaderSink? sink = null) => Task.CompletedTask;
    public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public void Dispose() { }

    // Code
    public ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash) => _code.TryGetValue(codeHash, out byte[]? code) ? code : default;
    public IWorldStateScopeProvider.ICodeSetter BeginCodeWrite() => new CodeSetter(this);
    public bool ContainsCode(in ValueHash256 codeHash) => _code.ContainsKey(codeHash);

    private UInt256 GetSlot(Address address, in UInt256 index) =>
        _storage.TryGetValue(address, out Dictionary<UInt256, UInt256>? slots) && slots.TryGetValue(index, out UInt256 value) ? value : UInt256.Zero;

    private sealed class StorageView(InMemoryStateDb db, Address address) : IWorldStateScopeProvider.IStorageTree
    {
        public Hash256 RootHash => Keccak.EmptyTreeHash;
        public void Get(in UInt256 index, out UInt256 value) => value = db.GetSlot(address, index);
        public void HintSet(in UInt256 index) { }
    }

    private sealed class WriteBatch(InMemoryStateDb db) : IWorldStateScopeProvider.IWorldStateWriteBatch
    {
        public event EventHandler<IWorldStateScopeProvider.AccountUpdated>? OnAccountUpdated { add { } remove { } }

        public void Set(Address key, Account? account)
        {
            if (account is null)
            {
                db._accounts.Remove(key);
                db._storage.Remove(key);
            }
            else
            {
                db._accounts[key] = account;
            }
        }

        public IWorldStateScopeProvider.IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries)
        {
            if (!db._storage.TryGetValue(key, out Dictionary<UInt256, UInt256>? slots))
            {
                db._storage[key] = slots = [with(estimatedEntries)];
            }
            return new StorageWriteBatch(slots);
        }

        public void Dispose() { }
    }

    private sealed class StorageWriteBatch(Dictionary<UInt256, UInt256> slots) : IWorldStateScopeProvider.IStorageWriteBatch
    {
        public void Set(in UInt256 index, in UInt256 value)
        {
            if (value.IsZero) slots.Remove(index);
            else slots[index] = value;
        }

        public void Clear() => slots.Clear();
        public void Dispose() { }
    }

    private sealed class CodeSetter(InMemoryStateDb db) : IWorldStateScopeProvider.ICodeSetter
    {
        public void Set(in ValueHash256 codeHash, ReadOnlySpan<byte> code) => db._code[codeHash] = code.ToArray();
        public void Dispose() { }
    }
}
