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

namespace Nethermind.Eez.CrossChain;

/// <summary>
/// L1 state for simulating cross-chain transactions: the state at a pinned L1 block, read on demand, with every committed
/// write of the simulation kept over it, so later transactions of a Sync slot see the changes of earlier ones.
/// </summary>
/// <remarks>
/// The scope never rehashes: its root stays the pinned block's state root and storage roots are not authoritative.
/// A read the source cannot serve throws <see cref="L1SimulationException"/>, which makes the slot's simulation transient.
/// </remarks>
internal sealed class L1SimulationState(IL1StateReader source) : IWorldStateScopeProvider
{
    private readonly Overlay _overlay = new(source);

    /// <summary>The block whose state the simulation starts from.</summary>
    public Hash256 StateRoot => source.StateRoot;

    public bool HasRoot(BlockHeader? baseBlock) => baseBlock?.StateRoot == source.StateRoot;

    public bool HasStateForTargetBlock(BlockHeader targetBlock) => false;

    public bool TryBeginScopeAtTarget(BlockHeader targetBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        scope = null;
        return false;
    }

    public bool TryBeginScope(BlockHeader? baseBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        scope = HasRoot(baseBlock) ? _overlay : null;
        return scope is not null;
    }

    private sealed class Overlay(IL1StateReader source) : IWorldStateScopeProvider.IScope, IWorldStateScopeProvider.ICodeDb
    {
        private readonly Dictionary<ValueHash256, byte[]> _newCode = [];
        private readonly Dictionary<ValueHash256, Address> _codeOwners = [];
        private readonly Dictionary<Address, Account?> _writtenAccounts = [];
        private readonly Dictionary<Address, WrittenStorage> _writtenStorage = [];

        public Hash256 RootHash => source.StateRoot;
        public bool StorageRootsAreAuthoritative => false;
        public IWorldStateScopeProvider.ICodeDb CodeDb => this;

        public Account? Get(Address address) => _writtenAccounts.TryGetValue(address, out Account? written) ? written : Read(address);

        private Account? Read(Address address)
        {
            Account? account = source.Account(address);
            if (account is { HasCode: true }) _codeOwners.TryAdd(account.CodeHash.ValueHash256, address);
            return account;
        }

        public void HintGet(Address address, Account? account) { }

        public IWorldStateScopeProvider.IStorageTree CreateStorageTree(Address address)
        {
            _writtenStorage.TryGetValue(address, out WrittenStorage? written);
            Hash256 root = written?.Cleared == true ? Keccak.EmptyTreeHash : Read(address)?.StorageRoot ?? Keccak.EmptyTreeHash;
            return new Storage(source, address, root, written);
        }

        public ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash)
        {
            if (_newCode.TryGetValue(codeHash, out byte[]? staged)) return staged;
            if (codeHash == ValueKeccak.OfAnEmptyString) return Array.Empty<byte>();
            if (!_codeOwners.TryGetValue(codeHash, out Address? owner))
                throw new L1SimulationException($"L1 code {codeHash} has no account the simulation read.");
            byte[] code = source.Code(owner);
            if (ValueKeccak.Compute(code) != codeHash) throw new L1SimulationException($"L1 returned code for {owner} that differs from its code hash.");
            return code;
        }

        public IWorldStateScopeProvider.ICodeSetter BeginCodeWrite() => new CodeSetter(_newCode);
        public IWorldStateScopeProvider.IWorldStateWriteBatch StartWriteBatch(int estimatedAccountNum) => new WriteBatch(this);
        public void UpdateRootHash() { }
        public void Commit(ulong blockNumber) { }
        public Task HintBal(ReadOnlyBlockAccessList bal, IWorldStateScopeProvider.IAsyncBalReaderSink? sink = null) => Task.CompletedTask;
        public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Dispose() { }

        private WrittenStorage GetOrCreateStorage(Address address)
        {
            if (!_writtenStorage.TryGetValue(address, out WrittenStorage? written)) _writtenStorage[address] = written = new();
            return written;
        }

        private sealed class WriteBatch(Overlay overlay) : IWorldStateScopeProvider.IWorldStateWriteBatch
        {
            public event EventHandler<IWorldStateScopeProvider.AccountUpdated>? OnAccountUpdated;

            public void Set(Address key, Account? account)
            {
                overlay._writtenAccounts[key] = account;
                if (account is null) overlay.GetOrCreateStorage(key).Clear();
                OnAccountUpdated?.Invoke(this, new(key, account));
            }

            public IWorldStateScopeProvider.IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries) =>
                new StorageWriteBatch(overlay.GetOrCreateStorage(key));

            public void Dispose() { }
        }

        private sealed class StorageWriteBatch(WrittenStorage written) : IWorldStateScopeProvider.IStorageWriteBatch
        {
            public void Set(in UInt256 index, in UInt256 value) => written.Slots[index] = value;
            public void Clear() => written.Clear();
            public void Dispose() { }
        }

        private sealed class CodeSetter(Dictionary<ValueHash256, byte[]> codes) : IWorldStateScopeProvider.ICodeSetter
        {
            public void Set(in ValueHash256 codeHash, ReadOnlySpan<byte> code) => codes[codeHash] = code.ToArray();
            public void Dispose() { }
        }
    }

    private sealed class WrittenStorage
    {
        public bool Cleared { get; private set; }
        public Dictionary<UInt256, UInt256> Slots { get; } = [];

        public void Clear()
        {
            Cleared = true;
            Slots.Clear();
        }
    }

    /// <param name="rootHash">The account's storage root at the pinned block, or the empty root once the simulation cleared it.</param>
    private sealed class Storage(IL1StateReader source, Address address, Hash256 rootHash, WrittenStorage? written) : IWorldStateScopeProvider.IStorageTree
    {
        public Hash256 RootHash => rootHash;

        public void Get(in UInt256 index, out UInt256 value)
        {
            if (written is not null && written.Slots.TryGetValue(index, out value)) return;
            value = rootHash == Keccak.EmptyTreeHash ? UInt256.Zero : source.Storage(address, in index);
        }

        public void HintSet(in UInt256 index) { }
    }
}

/// <summary>The L1 state of one pinned block, read synchronously from inside the EVM.</summary>
internal interface IL1StateReader
{
    Hash256 StateRoot { get; }

    /// <returns>The account, or <see langword="null"/> when it is empty at the pinned block.</returns>
    Account? Account(Address address);

    UInt256 Storage(Address address, in UInt256 index);

    byte[] Code(Address address);
}

/// <summary>An L1 read the simulation could not make; the Sync slot's cross-chain simulation is transient, not the transaction's fault.</summary>
internal sealed class L1SimulationException(string message, Exception? inner = null) : Exception(message, inner);
