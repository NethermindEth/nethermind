// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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
        WorldState.PreExecutionChanges changes;
        using (state.BeginScope(parent))
        {
            new BlockhashStore(state).ApplyBlockhashStateChanges(child, spec);
            state.Commit(spec, commitRoots: false);
            changes = state.CapturePreExecutionChanges(16);
            Assert.That(changes, Is.Not.Null);
        }

        using (state.BeginScope(parent))
        {
            changes.Apply(state);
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

        WorldState.PreExecutionChanges preExecution = null;
        WorldState.TransactionChanges prefix;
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
                preExecution.Apply(state);
                Assert.That(metrics.StorageTreeReads, Is.Zero);
                state.Commit(Frontier.Instance, commitRoots: false);
            }
            prefix.Apply(state);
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
    public void Commit_reports_first_reads_in_order_across_contracts_and_rounds()
    {
        using Context ctx = new(UseFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell[] reads = [new(ctx.Address1, 7), new(TestItem.AddressB, 8), new(ctx.Address1, 1)];
        for (int round = 0; round < 2; round++)
        {
            foreach (StorageCell cell in reads) provider.Get(in cell, out _);
            provider.Get(in reads[0], out _);
            ReadCollectingStorageTracer tracer = new();
            provider.Commit(Frontier.Instance, tracer);
            Assert.That(tracer.Reads, Is.EqualTo(reads));
            Array.Reverse(reads);
        }
    }
}
