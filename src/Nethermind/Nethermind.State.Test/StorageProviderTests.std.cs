// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Runtime.CompilerServices;
using Nethermind.Blockchain.Blocks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NUnit.Framework;
using CoreCollectionExtensions = Nethermind.Core.Collections.CollectionExtensions;

namespace Nethermind.Store.Test;

public partial class StorageProviderTests
{
    private static readonly IReleaseSpec[] DirectBlockhashWriteSpecs = [Prague.Instance, Osaka.Instance];

    [Test]
    public void Replayed_history_contract_write_preserves_the_slot_and_transaction_original(
        [ValueSource(nameof(DirectBlockhashWriteSpecs))] IReleaseSpec spec, [Values] bool zeroHash)
    {
        using Context ctx = new(UseFlat, setInitialState: false);
        WorldState state = BuildStorageProvider(ctx);
        StorageCell cell = new(Eip2935Constants.BlockHashHistoryAddress, 0);
        BlockHeader parent;
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            state.CreateAccount(cell.Address, 1);
            state.InsertCode(cell.Address, Eip2935TestConstants.CodeHash, Eip2935TestConstants.Code, spec);
            state.Set(cell, 17);
            state.Commit(spec);
            state.CommitTree(0);
            parent = Build.A.BlockHeader.WithStateRoot(state.StateRoot).TestObject;
        }

        Hash256 hash = zeroHash ? Keccak.Zero : TestItem.KeccakA;
        BlockHeader child = Build.A.BlockHeader.WithNumber(1).WithParentHash(hash).TestObject;
        WorldState.PreExecutionChanges? changes;
        using (state.BeginScope(parent))
        {
            new BlockhashStore(state).ApplyBlockhashStateChanges(child, spec);
            state.Commit(spec, commitRoots: false);
            changes = state.CapturePreExecutionChanges(16);
            Assert.That(changes, Is.Not.Null);
        }

        using (state.BeginScope(parent))
        {
            changes!.Apply(state);
            state.Commit(spec, commitRoots: false);
            state.TakeSnapshot(newTransactionStart: true);
            state.Get(cell, out _);
            state.GetOriginal(cell, out UInt256 original);
            Assert.That(original, Is.EqualTo(hash.ToUInt256()));
            state.Commit(spec);
            state.CommitTree(1);
            child.StateRoot = state.StateRoot;
        }

        using (state.BeginScope(child))
        {
            state.Get(cell, out UInt256 persisted);
            Assert.That(persisted, Is.EqualTo(hash.ToUInt256()));
        }
    }

    [Test]
    public void Replayed_storage_writes_preserve_transaction_originals_without_reading_parent_slots([Values] bool systemWrite)
    {
        using Context ctx = new(UseFlat, setInitialState: false);
        WorldState state = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);
        BlockHeader parent;
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            state.CreateAccount(cell.Address, 1);
            state.Set(cell, 17);
            state.Commit(Frontier.Instance);
            state.CommitTree(0);
            parent = Build.A.BlockHeader.WithStateRoot(state.StateRoot).TestObject;
        }

        WorldState.PreExecutionChanges? preExecution = null;
        WorldState.TransactionChanges? prefix;
        using (state.BeginScope(parent))
        {
            if (systemWrite)
            {
                state.Get(cell, out _);
                state.Set(cell, 19);
                state.Commit(Frontier.Instance, commitRoots: false);
                preExecution = state.CapturePreExecutionChanges(16);
                Assert.That(preExecution, Is.Not.Null);
            }
            Snapshot start = state.TakeSnapshot(newTransactionStart: true);
            state.Get(cell, out _);
            state.Set(cell, 25);
            prefix = state.CaptureTransactionChanges(start, 16);
            Assert.That(prefix, Is.Not.Null);
        }

        using (state.BeginScope(parent))
        {
            LocalMetrics metrics = (LocalMetrics)GetPrivateField(state, "_localMetrics");
            if (systemWrite)
            {
                preExecution!.Apply(state);
                Assert.That(metrics.StorageTreeReads, Is.Zero);
                state.Commit(Frontier.Instance, commitRoots: false);
            }
            prefix!.Apply(state);
            state.GetOriginal(cell, out UInt256 firstOriginal);
            state.TakeSnapshot(newTransactionStart: true);
            state.Set(cell, 17);
            state.GetOriginal(cell, out UInt256 suffixOriginal);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstOriginal, Is.EqualTo((UInt256)(systemWrite ? 19 : 17)));
                Assert.That(suffixOriginal, Is.EqualTo((UInt256)25));
                Assert.That(metrics.StorageTreeReads, Is.Zero);
            }
        }
    }

    [Test]
    public void Commit_ReadOnlyRounds_ReusesPendingBuffer([Values(2, 2048)] int slotCount)
    {
        using Context ctx = new(UseFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        provider.Get(new StorageCell(ctx.Address1, UInt256.Zero), out _);
        provider.Commit(Frontier.Instance);
        object? buffer = null;
        for (int round = 0; round < 3; round++)
        {
            for (int i = 1; i <= slotCount; i++)
            {
                provider.Get(new StorageCell(ctx.Address1, (UInt256)i), out _);
            }

            object currentBuffer = GetPrivateField(provider._persistentStorageProvider, "_pendingOriginalValues");
            buffer ??= currentBuffer;
            Assert.That(currentBuffer, Is.SameAs(buffer));
            provider.Commit(Frontier.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetPrivateField(provider._persistentStorageProvider, "_pendingOriginalValues"), Is.SameAs(buffer));
                Assert.That(((System.Collections.ICollection)buffer).Count, Is.Zero);
            }
        }
    }

    [Test]
    public void Commit_OversizedPendingBuffer_ReleasesBuffer()
    {
        using Context ctx = new(UseFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        provider.Get(new StorageCell(ctx.Address1, UInt256.Zero), out _);
        provider.Commit(Frontier.Instance);
        for (int i = 1; i <= CoreCollectionExtensions.DefaultTrimAboveCapacity + 1; i++)
        {
            provider.Get(new StorageCell(ctx.Address1, (UInt256)i), out _);
        }

        Assert.That(GetPrivateField(provider._persistentStorageProvider, "_pendingOriginalValues"), Is.Not.Null);
        provider.Commit(Frontier.Instance);
        Assert.That(GetPrivateField(provider._persistentStorageProvider, "_pendingOriginalValues"), Is.Null);
    }

    [Test]
    public void EndScope_PendingBuffer_ReleasedOnlyWhenGrown([Values(1, PersistentStorageProvider.RetainedPendingCapacity + 1)] int slotCount)
    {
        using Context ctx = new(UseFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.Get(new StorageCell(TestItem.AddressA, UInt256.Zero), out _);
            provider.Commit(Frontier.Instance);
            for (int i = 1; i <= slotCount; i++)
            {
                provider.Get(new StorageCell(TestItem.AddressA, (UInt256)i), out _);
            }

            Assert.That(GetPrivateField(provider._persistentStorageProvider, "_pendingOriginalValues"), Is.Not.Null);
        }

        bool grown = slotCount > PersistentStorageProvider.RetainedPendingCapacity;
        Assert.That(GetPrivateField(provider._persistentStorageProvider, "_pendingOriginalValues"), grown ? Is.Null : Is.Not.Null);
    }

    /// <remarks>Only debug builds report an undisposed list, from its finalizer, so release builds pass trivially.</remarks>
    [Test]
    [NonParallelizable]
    public void EndScope_KeptPendingBuffer_IsNotReportedAsLeaked()
    {
        TextWriter stderr = Console.Error;
        using StringWriter captured = new();
        Console.SetError(captured);
        try
        {
            KeepPendingBufferAndDropProvider();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            Console.SetError(stderr);
        }

        Assert.That(captured.ToString(), Does.Not.Contain(nameof(PersistentStorageProvider)));

        [MethodImpl(MethodImplOptions.NoInlining)]
        void KeepPendingBufferAndDropProvider()
        {
            using Context ctx = new(UseFlat, setInitialState: false);
            WorldState provider = BuildStorageProvider(ctx);
            using (provider.BeginScope(IWorldState.PreGenesis))
            {
                provider.Get(new StorageCell(TestItem.AddressA, UInt256.Zero), out _);
            }

            Assert.That(GetPrivateField(provider._persistentStorageProvider, "_pendingOriginalValues"), Is.Not.Null);
        }
    }
}
