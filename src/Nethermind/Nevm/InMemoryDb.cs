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

namespace Nevm;

/// <summary>A dictionary-backed state source for <see cref="NevmEngine"/>, holding accounts, code and storage in memory.</summary>
/// <remarks>
/// Keeps no trie, so it computes no state or storage roots: the state root is always the empty tree hash, and a
/// storage root is the empty tree hash when the account has no storage and a non-empty placeholder when it has some.
/// Not thread-safe; use it from the thread that runs the engine over it.
/// </remarks>
public sealed class InMemoryDb : IWorldStateScopeProvider
{
    /// <summary>Stands in for the root of a non-empty storage trie, which this source does not compute.</summary>
    private static readonly Hash256 NonEmptyStorageRoot = Keccak.Zero;

    private readonly Dictionary<AddressAsKey, Account> _accounts = [];
    private readonly Dictionary<AddressAsKey, Dictionary<UInt256, UInt256>> _storage = [];
    private readonly Dictionary<ValueHash256, byte[]> _code = [];
    private readonly Scope _scope;

    /// <summary>Creates an empty state.</summary>
    public InMemoryDb() => _scope = new Scope(this);

    /// <summary>Sets the balance and nonce of <paramref name="address"/>, creating the account if it does not exist.</summary>
    /// <returns>This instance, for chaining.</returns>
    public InMemoryDb WithAccount(Address address, in UInt256 balance, ulong nonce = 0)
    {
        Account account = _accounts.TryGetValue(address, out Account? existing)
            ? existing.WithChangedBalance(balance).WithChangedNonce(nonce)
            : new Account(nonce, balance);
        SetAccount(address, account);
        return this;
    }

    /// <summary>Sets the code of <paramref name="address"/>, creating the account if it does not exist.</summary>
    /// <remarks>Keeps a copy of <paramref name="code"/>, so changing the array afterwards changes neither the code nor its hash.</remarks>
    /// <returns>This instance, for chaining.</returns>
    public InMemoryDb WithCode(Address address, byte[] code)
    {
        ValueHash256 codeHash = ValueKeccak.Compute(code);
        _code[codeHash] = code.AsSpan().ToArray();
        SetAccount(address, GetOrCreate(address).WithChangedCodeHash(new Hash256(codeHash)));
        return this;
    }

    /// <summary>Sets a storage slot of <paramref name="address"/>, creating the account if it does not exist.</summary>
    /// <remarks>Setting a slot to zero removes it.</remarks>
    /// <returns>This instance, for chaining.</returns>
    public InMemoryDb WithStorage(Address address, in UInt256 index, in UInt256 value)
    {
        Account account = GetOrCreate(address);
        SetSlot(GetOrCreateSlots(address), index, value);
        SetAccount(address, account);
        return this;
    }

    /// <summary>Gets the account at <paramref name="address"/>.</summary>
    /// <returns>The account, or <c>null</c> when it does not exist.</returns>
    public Account? GetAccount(Address address) => _accounts.GetValueOrDefault(address);

    /// <summary>Gets the code of the account at <paramref name="address"/>.</summary>
    /// <returns>The code, or empty when the account does not exist or has none.</returns>
    public ReadOnlyMemory<byte> GetCode(Address address) =>
        _accounts.TryGetValue(address, out Account? account) && _code.TryGetValue(account.CodeHash.ValueHash256, out byte[]? code) ? code : ReadOnlyMemory<byte>.Empty;

    /// <summary>Gets a storage slot of the account at <paramref name="address"/>.</summary>
    /// <returns>The slot value, zero when it was never set.</returns>
    public UInt256 GetStorage(Address address, in UInt256 index) =>
        _storage.TryGetValue(address, out Dictionary<UInt256, UInt256>? slots) && slots.TryGetValue(index, out UInt256 value) ? value : UInt256.Zero;

    /// <summary>Enumerates every account in the state.</summary>
    /// <remarks>Do not modify the state while enumerating.</remarks>
    public IEnumerable<KeyValuePair<Address, Account>> Accounts
    {
        get
        {
            foreach (KeyValuePair<AddressAsKey, Account> entry in _accounts)
                yield return new(entry.Key, entry.Value);
        }
    }

    /// <summary>Enumerates the non-zero storage slots of the account at <paramref name="address"/>.</summary>
    /// <remarks>Do not modify the state while enumerating.</remarks>
    public IEnumerable<KeyValuePair<UInt256, UInt256>> EnumerateStorage(Address address) =>
        _storage.TryGetValue(address, out Dictionary<UInt256, UInt256>? slots) ? slots : [];

    /// <inheritdoc/>
    bool IWorldStateScopeProvider.HasRoot(BlockHeader? baseBlock) => true;

    /// <inheritdoc/>
    bool IWorldStateScopeProvider.HasStateForTargetBlock(BlockHeader targetBlock) => true;

    /// <inheritdoc/>
    bool IWorldStateScopeProvider.TryBeginScopeAtTarget(BlockHeader targetBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        scope = _scope;
        return true;
    }

    /// <inheritdoc/>
    bool IWorldStateScopeProvider.TryBeginScope(BlockHeader? baseBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        scope = _scope;
        return true;
    }

    private Account GetOrCreate(Address address) => _accounts.TryGetValue(address, out Account? account) ? account : Account.TotallyEmpty;

    private Dictionary<UInt256, UInt256> GetOrCreateSlots(Address address)
    {
        if (!_storage.TryGetValue(address, out Dictionary<UInt256, UInt256>? slots))
            _storage[address] = slots = [];
        return slots;
    }

    private static void SetSlot(Dictionary<UInt256, UInt256> slots, in UInt256 index, in UInt256 value)
    {
        if (value.IsZero) slots.Remove(index);
        else slots[index] = value;
    }

    private Hash256 StorageRoot(Address address) =>
        _storage.TryGetValue(address, out Dictionary<UInt256, UInt256>? slots) && slots.Count > 0 ? NonEmptyStorageRoot : Keccak.EmptyTreeHash;

    /// <summary>Stores <paramref name="account"/> with a storage root that reflects whether it has storage.</summary>
    /// <remarks>
    /// The world state writes accounts with the storage root it last read and never recomputes it, so the root is
    /// fixed up here; it decides whether the world state reads the account's slots from this source at all.
    /// </remarks>
    private void SetAccount(Address address, Account account)
    {
        Hash256 storageRoot = StorageRoot(address);
        _accounts[address] = account.StorageRoot == storageRoot ? account : account.WithChangedStorageRoot(storageRoot);
    }

    private void SyncStorageRoot(Address address)
    {
        if (_accounts.TryGetValue(address, out Account? account))
            SetAccount(address, account);
    }

    private sealed class Scope(InMemoryDb db) : IWorldStateScopeProvider.IScope, IWorldStateScopeProvider.ICodeDb
    {
        public Hash256 RootHash => Keccak.EmptyTreeHash;
        public void UpdateRootHash() { }
        public Account? Get(Address address) => db.GetAccount(address);
        public void HintGet(Address address, Account? account) { }
        public IWorldStateScopeProvider.ICodeDb CodeDb => this;
        public IWorldStateScopeProvider.IStorageTree CreateStorageTree(Address address) => new StorageTree(db, address);
        public IWorldStateScopeProvider.IWorldStateWriteBatch StartWriteBatch(int estimatedAccountNum) => new WriteBatch(db);
        public void Commit(ulong blockNumber) { }
        public Task HintBal(ReadOnlyBlockAccessList bal, IWorldStateScopeProvider.IAsyncBalReaderSink? sink = null) => Task.CompletedTask;
        public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Dispose() { }

        public ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash) => db._code.TryGetValue(codeHash, out byte[]? code) ? code : default;
        public IWorldStateScopeProvider.ICodeSetter BeginCodeWrite() => new CodeSetter(db);
        public bool ContainsCode(in ValueHash256 codeHash) => db._code.ContainsKey(codeHash);
    }

    private sealed class StorageTree(InMemoryDb db, Address address) : IWorldStateScopeProvider.IStorageTree
    {
        public Hash256 RootHash => db.StorageRoot(address);
        public void Get(in UInt256 index, out UInt256 value) => value = db.GetStorage(address, index);
        public void HintSet(in UInt256 index) { }
    }

    private sealed class WriteBatch(InMemoryDb db) : IWorldStateScopeProvider.IWorldStateWriteBatch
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
                db.SetAccount(key, account);
            }
        }

        public IWorldStateScopeProvider.IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries) =>
            new StorageWriteBatch(db, key, db.GetOrCreateSlots(key));

        public void Dispose() { }
    }

    private sealed class StorageWriteBatch(InMemoryDb db, Address address, Dictionary<UInt256, UInt256> slots) : IWorldStateScopeProvider.IStorageWriteBatch
    {
        public void Set(in UInt256 index, in UInt256 value) => SetSlot(slots, index, value);
        public void Clear() => slots.Clear();
        public void Dispose() => db.SyncStorageRoot(address);
    }

    private sealed class CodeSetter(InMemoryDb db) : IWorldStateScopeProvider.ICodeSetter
    {
        public void Set(in ValueHash256 codeHash, ReadOnlySpan<byte> code) => db._code[codeHash] = code.ToArray();
        public void Dispose() { }
    }
}
