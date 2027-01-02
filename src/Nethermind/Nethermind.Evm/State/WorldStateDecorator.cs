// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Specs;
using Nethermind.Evm.Tracing.State;
using Nethermind.Int256;

namespace Nethermind.Evm.State;

public abstract class WorldStateDecorator(IWorldState state) : IWorldState
{
    protected readonly IWorldState State = state;
    internal IWorldState InnerState => State;

    public Hash256 StateRoot => State.StateRoot;
    public bool IsInScope => State.IsInScope;
    public IWorldStateScopeProvider ScopeProvider => State.ScopeProvider;

    public bool TryBeginScope(BlockHeader? baseBlock, [NotNullWhen(true)] out IDisposable? scopeCloser)
        => State.TryBeginScope(baseBlock, out scopeCloser);

    public bool TryBeginScopeAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IDisposable? scopeCloser)
        => State.TryBeginScopeAtTarget(targetBlock, out scopeCloser);

    public bool HasStateForTargetBlock(BlockHeader targetBlock)
        => State.HasStateForTargetBlock(targetBlock);

    public Task HintBal(ReadOnlyBlockAccessList bal)
        => State.HintBal(bal);

    public bool SupportsPrefetch => State.SupportsPrefetch;

    public bool IsTrieBacked => State.IsTrieBacked;
    public bool IsStateRootKnown => State.IsStateRootKnown;

    /// <inheritdoc/>
    /// <remarks>Decorators that supply storage outside the wrapped state must account for those values here.</remarks>
    public virtual bool MayHavePendingStorage(Address address) => State.MayHavePendingStorage(address);

    public void Prefetch(Span<Address> accounts, Span<StorageCell> slots, CancellationToken cancellationToken)
        => State.Prefetch(accounts, slots, cancellationToken);

    public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken cancellationToken = default)
        => State.ApplyBal(bal, cancellationToken);

    public bool HasStateForBlock(BlockHeader? baseBlock)
        => State.HasStateForBlock(baseBlock);

    public virtual bool TryGetAccount(Address address, out AccountStruct account)
        => State.TryGetAccount(address, out account);

    public virtual ulong GetNonce(Address address)
        => State.GetNonce(address);

    public virtual ref readonly UInt256 GetBalance(Address address)
        => ref State.GetBalance(address);

    public virtual ref readonly ValueHash256 GetCodeHash(Address address)
        => ref State.GetCodeHash(address);

    public virtual ReadOnlyMemory<byte> GetCode(Address address)
        => State.GetCode(address);

    public virtual ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash)
        => State.GetCode(in codeHash);

    public virtual bool IsContract(Address address)
        => State.IsContract(address);

    public virtual bool AccountExists(Address address)
        => State.AccountExists(address);

    public virtual bool IsDeadAccount(Address address)
        => State.IsDeadAccount(address);

    public virtual void GetOriginal(in StorageCell storageCell, out UInt256 value)
        => State.GetOriginal(in storageCell, out value);

    public virtual UInt256 GetOriginalBalance(Address address)
        => State.GetOriginalBalance(address);

    public virtual void Get(in StorageCell storageCell, out UInt256 value)
        => State.Get(in storageCell, out value);

    public virtual void Set(in StorageCell storageCell, in UInt256 newValue)
        => State.Set(in storageCell, newValue);

    /// <inheritdoc/>
    /// <remarks>Preserves interception by decorators that only override the ordinary write.</remarks>
    public virtual void Set(in StorageCell storageCell, in UInt256 newValue, in UInt256 currentValue)
        => Set(in storageCell, in newValue);

    public virtual void GetTransientState(in StorageCell storageCell, out UInt256 value)
        => State.GetTransientState(in storageCell, out value);

    public virtual void SetTransientState(in StorageCell storageCell, in UInt256 newValue)
        => State.SetTransientState(in storageCell, newValue);

    public virtual void Reset(bool resetBlockChanges = true)
        => State.Reset(resetBlockChanges);

    public virtual Snapshot TakeSnapshot(bool newTransactionStart = false)
        => State.TakeSnapshot(newTransactionStart);

    public virtual void Restore(Snapshot snapshot)
        => State.Restore(snapshot);

    public void WarmUp(AccessList? accessList, CancellationToken cancellationToken = default)
        => State.WarmUp(accessList, cancellationToken);

    public virtual bool TryApplyAccountOverlay(IStateReadOverlay overlay) => State.TryApplyAccountOverlay(overlay);

    public void WarmUp(Address address)
        => State.WarmUp(address);

    public virtual void ClearStorage(Address address)
        => State.ClearStorage(address);

    public virtual bool TryGetStorageBeforeClear(in StorageCell storageCell, out UInt256 value)
        => State.TryGetStorageBeforeClear(in storageCell, out value);

    public virtual void RecalculateStateRoot()
        => State.RecalculateStateRoot();

    public virtual void DeleteAccount(Address address)
        => State.DeleteAccount(address);

    public virtual void CreateAccount(Address address, in UInt256 balance, in ulong nonce = default)
        => State.CreateAccount(address, in balance, in nonce);

    public virtual void CreateAccountIfNotExists(Address address, in UInt256 balance, in ulong nonce = default)
        => State.CreateAccountIfNotExists(address, in balance, in nonce);

    public virtual void CreateEmptyAccountIfDeleted(Address address)
        => State.CreateEmptyAccountIfDeleted(address);

    public virtual bool InsertCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec, bool isGenesis = false)
        => State.InsertCode(address, in codeHash, code, spec, isGenesis);

    public virtual void InsertTransientCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec)
        => State.InsertTransientCode(address, in codeHash, code, spec);

    public virtual void DiscardTransientCode()
        => State.DiscardTransientCode();

    public virtual bool AdoptCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec)
        => State.AdoptCode(address, in codeHash, code, spec);

    public virtual void AddToBalance(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
        => State.AddToBalance(address, in balanceChange, spec, out oldBalance);

    public virtual bool AddToBalanceAndCreateIfNotExists(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
        => State.AddToBalanceAndCreateIfNotExists(address, in balanceChange, spec, out oldBalance);

    public virtual void SubtractFromBalance(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
        => State.SubtractFromBalance(address, in balanceChange, spec, out oldBalance);

    public virtual void IncrementNonce(Address address, ulong delta, out ulong oldNonce)
        => State.IncrementNonce(address, delta, out oldNonce);

    public virtual void DecrementNonce(Address address, ulong delta)
        => State.DecrementNonce(address, delta);

    public virtual void SetNonce(Address address, in ulong nonce)
        => State.SetNonce(address, in nonce);

    // Split, so a subclass that records either call sees both changes.
    public virtual void SubtractFromBalanceAndSetNonce(Address address, in UInt256 balanceChange, ulong nonce, IReleaseSpec spec)
    {
        SubtractFromBalance(address, in balanceChange, spec, out _);
        SetNonce(address, nonce);
    }

    public virtual void Commit(IReleaseSpec releaseSpec, IWorldStateTracer tracer, bool isGenesis = false, bool commitRoots = true)
        => State.Commit(releaseSpec, tracer, isGenesis, commitRoots);

    public void CommitTree(ulong blockNumber)
        => State.CommitTree(blockNumber);

    public virtual ArrayPoolList<AddressAsKey>? GetAccountChanges()
        => State.GetAccountChanges();

    public virtual void ResetTransient()
        => State.ResetTransient();

    public virtual void RemoveEmptyAccounts(in Snapshot snapshot)
        => State.RemoveEmptyAccounts(in snapshot);

    public virtual void AddAccountRead(Address address)
        => State.AddAccountRead(address);

    public virtual void RecordAccountAccess(Address address)
        => State.RecordAccountAccess(address);

    public virtual void RecordBytecodeAccess(Address address)
        => State.RecordBytecodeAccess(address);

    public virtual void NoteMinimumBalance(Address address, in UInt256 minimum)
        => State.NoteMinimumBalance(address, in minimum);

    public virtual IDisposable? BeginSystemAccountReadSuppression()
        => State.BeginSystemAccountReadSuppression();
}
