// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Sequencer;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class OptimisticLedgerTests
{
    private OptimisticLedger _ledger = null!;

    [SetUp]
    public void SetUp() => _ledger = new OptimisticLedger();

    [Test]
    public void Blocks_BatchAboveTheCursorSettledByItsObserver_StillBlocks()
    {
        _ledger.Begin(Batch(12));
        _ledger.MarkSettled(12, 20);
        Assert.That(_ledger.Blocks(6), Is.True, "only the cursor passing the batch lets the next one start from it");
    }

    [Test]
    public void ConfirmThrough_CursorPassesTheBatch_Unblocks()
    {
        _ledger.Begin(Batch(12));
        _ledger.ConfirmThrough(12);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_ledger.Blocks(12), Is.False, "a batch the cursor settled is settled whatever its observer said");
        Assert.That(_ledger.TakeFailed(12), Is.Null, "and it is not recovered");
    }

    [Test]
    public void TakeFailed_FailedBatchAboveTheCursor_IsTakenOnce()
    {
        _ledger.Begin(Batch(12));
        _ledger.MarkFailed(12, slotSkipped: true);
        (PostedBatch Batch, bool SlotSkipped)? failed = _ledger.TakeFailed(6);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((failed?.Batch.SyncHeight, failed?.SlotSkipped), Is.EqualTo(((ulong?)12, (bool?)true)), "the failed batch and why it failed");
        Assert.That(_ledger.TakeFailed(6), Is.Null, "a batch is recovered once");
        Assert.That(_ledger.Blocks(6), Is.False, "recovery reopens the gate");
    }

    [Test]
    public void MarkFailed_AfterSettled_KeepsTheVerdict()
    {
        _ledger.Begin(Batch(12));
        _ledger.MarkSettled(12, 20);
        _ledger.MarkFailed(12, slotSkipped: false);
        Assert.That(_ledger.TakeFailed(6), Is.Null, "a late failure report never overrides a settlement");
    }

    [TestCase(true, false, TestName = "SettledByItsObserver")]
    [TestCase(false, true, TestName = "StillPending")]
    public void RollBack_L1ReorganizedTheCursorBelowABatch_ForgetsItOnlyIfSettled(bool settled, bool blocks)
    {
        _ledger.Begin(Batch(12));
        if (settled) _ledger.MarkSettled(12, 20);
        _ledger.RollBack(6);
        Assert.That(_ledger.Blocks(6), Is.EqualTo(blocks), "a settled batch the reorganization took out is posted again; a pending one is left to its observer");
    }

    [TestCase(20UL, true, TestName = "FollowerReadTheBlock")]
    [TestCase(19UL, false, TestName = "FollowerNotThereYet")]
    public void ExpireUnconfirmed_SettledInABlockTheCursorNeverReached_FailsItOnceTheFollowerReadThatBlock(ulong followed, bool expired)
    {
        _ledger.Begin(Batch(12));
        _ledger.MarkSettled(12, 20);
        _ledger.ExpireUnconfirmed(6, followed);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_ledger.TakeFailed(6).HasValue, Is.EqualTo(expired), "the block it settled in left the chain before the follower read it, so it is recovered");
        Assert.That(_ledger.Blocks(6), Is.EqualTo(!expired), "once recovered it no longer holds the next batch back");
    }

    [Test]
    public void ExpireUnconfirmed_StillPending_IsLeftToItsObserver()
    {
        _ledger.Begin(Batch(12));
        _ledger.ExpireUnconfirmed(6, 100);
        Assert.That(_ledger.Blocks(6), Is.True, "a batch the observer has not seen settle may still land");
    }

    [Test]
    public void Release_PendingBatch_StopsHoldingTheNextOneBackAndIsNotRecovered()
    {
        _ledger.Begin(Batch(12));
        bool released = _ledger.Release(12);
        _ledger.MarkFailed(12, slotSkipped: true);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(released, Is.True);
        Assert.That(_ledger.Blocks(6), Is.False, "a replacement may be posted (rX:crates/eez-composer/src/optimistic.rs:772)");
        Assert.That(_ledger.TakeFailed(6), Is.Null, "the replacement already reposts its blocks");
        Assert.That(_ledger.Outstanding(6), Is.Null);
    }

    [TestCase(true, TestName = "Release_SettledBatch_IsRefused")]
    [TestCase(false, TestName = "Release_UnknownBatch_IsRefused")]
    public void Release_NotPending_IsRefused(bool settled)
    {
        _ledger.Begin(Batch(12));
        if (settled) _ledger.MarkSettled(12, 20);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_ledger.Release(settled ? 12UL : 18UL), Is.False, "rX:crates/eez-composer/src/optimistic.rs:337");
        Assert.That(_ledger.Blocks(6), Is.True);
    }

    [Test]
    public void Outstanding_LowestPendingBatchAboveTheCursor()
    {
        _ledger.Begin(Batch(12));
        _ledger.Begin(Batch(18));
        _ledger.MarkSettled(12, 20);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_ledger.Outstanding(6)?.SyncHeight, Is.EqualTo(18UL), "a batch the observer saw settle has no outcome left to wait for");
        Assert.That(_ledger.Outstanding(18), Is.Null);
    }

    private static PostedBatch Batch(ulong height) =>
        new(height, Keccak.Compute($"postBatch {height}"), Build.A.BlockHeader.WithNumber(height - 1).TestObject, new BundleTarget(20, 240));
}
