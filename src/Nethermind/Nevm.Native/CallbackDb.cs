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

namespace Nevm.Native;

/// <summary>A state source that reads accounts, storage and code through the host's <c>nevm_state_callbacks</c>.</summary>
/// <remarks>
/// Writes go to a local overlay that later reads see first; nothing is written back to the host. Accounts and storage
/// are read from the host every time they are not in the overlay, since the host may change its state between calls;
/// code is cached by its hash, which it is checked against. The host gives no storage roots, so they are reported as
/// not authoritative and the world state asks for every slot it needs. Callback failures throw a
/// <see cref="NativeException"/> with <see cref="NevmStatus.Callback"/>, which ends the transaction. Host memory is
/// copied before the callback's reply is used and never kept.
/// </remarks>
internal sealed unsafe class CallbackDb : IWorldStateScopeProvider, INativeState
{
    /// <summary>Caps the code a callback may return, far above any fork's contract size limit.</summary>
    private const int MaxCodeLength = 16 * 1024 * 1024;

    private const int WordSize = 32;

    private readonly void* _context;
    private readonly delegate* unmanaged<void*, byte*, NativeAccount*, int> _getAccount;
    private readonly delegate* unmanaged<void*, byte*, byte*, byte*, int> _getStorage;
    private readonly delegate* unmanaged<void*, byte*, byte**, nuint*, int> _getCode;
    private readonly Dictionary<AddressAsKey, Account?> _accounts = [];
    private readonly Dictionary<AddressAsKey, Slots> _storage = [];
    private readonly Dictionary<ValueHash256, byte[]> _code = [];
    private readonly Scope _scope;

    public CallbackDb(in NativeStateCallbacks callbacks)
    {
        if (callbacks.GetAccount is null || callbacks.GetStorage is null || callbacks.GetCode is null)
            throw NativeException.InvalidArgument("callbacks: get_account, get_storage and get_code are all required.");

        _context = callbacks.Context;
        _getAccount = callbacks.GetAccount;
        _getStorage = callbacks.GetStorage;
        _getCode = callbacks.GetCode;
        _scope = new Scope(this);
    }

    public IWorldStateScopeProvider Provider => this;

    public Account? GetAccount(Address address) => _accounts.TryGetValue(address, out Account? account) ? account : ReadAccount(address);

    public UInt256 GetStorage(Address address, in UInt256 index)
    {
        if (_storage.TryGetValue(address, out Slots? slots))
        {
            if (slots.Values.TryGetValue(index, out UInt256 value))
                return value;
            if (slots.Cleared)
                return UInt256.Zero;
        }

        return ReadStorage(address, index);
    }

    public void SetAccount(Address address, in UInt256 balance, ulong nonce) =>
        _accounts[address] = GetAccount(address) is { } existing
            ? existing.WithChangedBalance(balance).WithChangedNonce(nonce)
            : new Account(nonce, balance);

    public void SetCode(Address address, byte[] code)
    {
        ValueHash256 codeHash = ValueKeccak.Compute(code);
        _code[codeHash] = code;
        _accounts[address] = (GetAccount(address) ?? Account.TotallyEmpty).WithChangedCodeHash(new Hash256(codeHash));
    }

    public void SetStorage(Address address, in UInt256 index, in UInt256 value)
    {
        if (GetAccount(address) is null)
            _accounts[address] = Account.TotallyEmpty;

        // A zero is kept rather than removed: it hides the host's value.
        GetOrCreateSlots(address).Values[index] = value;
    }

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

    private Account? ReadAccount(Address address)
    {
        // The callback gets copies, so a misbehaving host cannot write into the engine's keys.
        byte* key = stackalloc byte[Address.Size];
        address.Bytes.CopyTo(new Span<byte>(key, Address.Size));
        NativeAccount account = default;
        int rc = _getAccount(_context, key, &account);
        return rc switch
        {
            0 => null,
            1 => new Account(account.Nonce, new UInt256(new ReadOnlySpan<byte>(account.Balance, WordSize), isBigEndian: true),
                Keccak.EmptyTreeHash, ToCodeHash(new ReadOnlySpan<byte>(account.CodeHash, WordSize))),
            _ => throw NativeException.Callback($"get_account returned {rc} for {address}."),
        };
    }

    private static Hash256 ToCodeHash(ReadOnlySpan<byte> codeHash) =>
        codeHash.IndexOfAnyExcept((byte)0) < 0 ? Keccak.OfAnEmptyString : new Hash256(codeHash);

    private UInt256 ReadStorage(Address address, in UInt256 index)
    {
        byte* buffer = stackalloc byte[Address.Size + 2 * WordSize];
        Span<byte> span = new(buffer, Address.Size + 2 * WordSize);
        address.Bytes.CopyTo(span);
        index.ToBigEndian(span.Slice(Address.Size, WordSize));
        Span<byte> value = span[(Address.Size + WordSize)..];
        value.Clear();
        int rc = _getStorage(_context, buffer, buffer + Address.Size, buffer + Address.Size + WordSize);
        return rc == 0
            ? new UInt256(value, isBigEndian: true)
            : throw NativeException.Callback($"get_storage returned {rc} for slot {index} of {address}.");
    }

    /// <summary>The code with <paramref name="codeHash"/>, which an account in the state has, so the host must know it.</summary>
    private byte[] GetCode(in ValueHash256 codeHash) =>
        TryGetCode(codeHash) ?? throw NativeException.Callback($"get_code does not know the code with hash {codeHash}, which an account has.");

    /// <returns>The code, or <c>null</c> when neither the overlay nor the host knows it.</returns>
    private byte[]? TryGetCode(in ValueHash256 codeHash)
    {
        if (_code.TryGetValue(codeHash, out byte[]? code))
            return code;
        if (codeHash == ValueKeccak.OfAnEmptyString)
            return [];

        code = ReadCode(codeHash);
        if (code is not null)
            _code[codeHash] = code;

        return code;
    }

    /// <returns>The code, or <c>null</c> when the host does not know it.</returns>
    private byte[]? ReadCode(in ValueHash256 codeHash)
    {
        byte* key = stackalloc byte[WordSize];
        codeHash.Bytes.CopyTo(new Span<byte>(key, WordSize));
        byte* code = null;
        nuint length = 0;
        int rc = _getCode(_context, key, &code, &length);
        if (rc != 0)
            throw NativeException.Callback($"get_code returned {rc} for code hash {codeHash}.");
        if (length == 0)
            return null;
        if (code is null)
            throw NativeException.Callback($"get_code returned NULL code of length {length} for code hash {codeHash}.");
        if (length > MaxCodeLength)
            throw NativeException.Callback($"get_code returned {length} bytes for code hash {codeHash}, more than the {MaxCodeLength} allowed.");

        byte[] copy = new ReadOnlySpan<byte>(code, (int)length).ToArray();
        if (ValueKeccak.Compute(copy) != codeHash)
            throw NativeException.Callback($"get_code returned code that does not hash to {codeHash}.");

        return copy;
    }

    private Slots GetOrCreateSlots(Address address)
    {
        if (!_storage.TryGetValue(address, out Slots? slots))
            _storage[address] = slots = new Slots();

        return slots;
    }

    /// <summary>The overlay storage of one account.</summary>
    private sealed class Slots
    {
        /// <summary>Local writes; a zero is kept, since it hides the host's value.</summary>
        public Dictionary<UInt256, UInt256> Values { get; } = [];

        /// <summary>Whether the storage was cleared locally, so a slot missing from <see cref="Values"/> is zero rather than the host's.</summary>
        public bool Cleared { get; private set; }

        public void Clear()
        {
            Values.Clear();
            Cleared = true;
        }
    }

    private sealed class Scope(CallbackDb db) : IWorldStateScopeProvider.IScope, IWorldStateScopeProvider.ICodeDb
    {
        public Hash256 RootHash => Keccak.EmptyTreeHash;
        public bool StorageRootsAreAuthoritative => false;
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

        public ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash) => db.GetCode(codeHash);
        public IWorldStateScopeProvider.ICodeSetter BeginCodeWrite() => new CodeSetter(db);
        public bool ContainsCode(in ValueHash256 codeHash) => db.TryGetCode(codeHash) is not null;
    }

    private sealed class StorageTree(CallbackDb db, Address address) : IWorldStateScopeProvider.IStorageTree
    {
        public Hash256 RootHash => Keccak.EmptyTreeHash;
        public void Get(in UInt256 index, out UInt256 value) => value = db.GetStorage(address, index);
        public void HintSet(in UInt256 index) { }
    }

    private sealed class WriteBatch(CallbackDb db) : IWorldStateScopeProvider.IWorldStateWriteBatch
    {
        public event EventHandler<IWorldStateScopeProvider.AccountUpdated>? OnAccountUpdated { add { } remove { } }

        public void Set(Address key, Account? account)
        {
            db._accounts[key] = account;
            if (account is null)
                db.GetOrCreateSlots(key).Clear();
        }

        public IWorldStateScopeProvider.IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries) =>
            new StorageWriteBatch(db.GetOrCreateSlots(key));

        public void Dispose() { }
    }

    private sealed class StorageWriteBatch(Slots slots) : IWorldStateScopeProvider.IStorageWriteBatch
    {
        public void Set(in UInt256 index, in UInt256 value) => slots.Values[index] = value;
        public void Clear() => slots.Clear();
        public void Dispose() { }
    }

    private sealed class CodeSetter(CallbackDb db) : IWorldStateScopeProvider.ICodeSetter
    {
        public void Set(in ValueHash256 codeHash, ReadOnlySpan<byte> code) => db._code[codeHash] = code.ToArray();
        public void Dispose() { }
    }
}
