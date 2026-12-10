// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.CrossChain;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX.CrossChain;

public class HeldPoolTests
{
    private static readonly HeldPoolLimits Unbounded = new(int.MaxValue, int.MaxValue, long.MaxValue);
    private static readonly Address SenderA = Address.FromNumber(0xa);
    private static readonly Address SenderB = Address.FromNumber(0xb);

    [Test]
    public void Take_AdmittedInOrder_DrainsFifo()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Tx(1), 1);
        Hold(pool, Tx(2), 2);
        Hold(pool, Tx(3), 3);

        HeldTransaction[] drained = pool.Take(int.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(drained.Select(static t => t.Hash), Is.EqualTo(new[] { Hash(1), Hash(2), Hash(3) }), "rX:crates/eez-composer/src/held_pool.rs:1450");
            Assert.That(pool.Count, Is.Zero);
        }
    }

    [Test]
    public void Admit_SameHash_IsIdempotentQueuedAndClaimed()
    {
        HeldPool pool = new(Unbounded);
        HeldTransaction original = Tx(1);
        Hold(pool, original, 1);
        HeldAdmissionResult queued = pool.Admit(original, 1);
        HeldTransaction[] drained = pool.Take(int.MaxValue);
        HeldAdmissionResult claimed = pool.Admit(original, 1);
        HeldAdmissionResult other = pool.Admit(original with { Hash = Hash(9) }, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((queued.Kind, claimed.Kind), Is.EqualTo((HeldAdmission.Duplicate, HeldAdmission.Duplicate)), "rX:crates/eez-composer/src/held_pool.rs:1535");
            Assert.That(other, Is.EqualTo(new HeldAdmissionResult(HeldAdmission.Nonce, 2, 1)), "a claimed nonce is never replaced");
            Assert.That(drained, Has.Length.EqualTo(1));
        }
    }

    [Test]
    public void OutboundNonce_IsReservedUntilClaimIsReleased()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        bool inboundReserved = pool.OwnsOutboundNonce(SenderA, 0);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Outbound, 2), 0);
        bool queuedReserved = pool.OwnsOutboundNonce(SenderA, 0);
        HeldTransaction[] batch = pool.Take(2);
        bool claimedReserved = pool.OwnsOutboundNonce(SenderA, 0);
        pool.Release(batch);

        Assert.That((inboundReserved, queuedReserved, claimedReserved, pool.OwnsOutboundNonce(SenderA, 0)),
            Is.EqualTo((false, true, true, false)));
    }

    [Test]
    public void Defer_MovesOutboundChainBehindAnotherSender()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Outbound, 1), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Outbound, 2), 0);
        Hold(pool, Chain(SenderB, 0, CrossChainDirection.Outbound, 3), 0);

        pool.Defer(pool.Take(1));

        Assert.That(pool.Candidates().Select(static transaction => transaction.Hash),
            Is.EqualTo(new[] { Hash(3), Hash(1), Hash(2) }));
    }

    [Test]
    public void Admit_Replacement_BumpsBothFees()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Tx(1) with { MaxFeePerGas = 100, PriorityFeePerGas = 10 }, 1);
        HeldTransaction replacement = Tx(1) with { Hash = Hash(9), MaxFeePerGas = 110, PriorityFeePerGas = 10 };

        HeldAdmissionResult tipNotBumped = pool.Admit(replacement, 1);
        HeldAdmissionResult capNotBumped = pool.Admit(replacement with { MaxFeePerGas = 109, PriorityFeePerGas = 11 }, 1);
        HeldAdmissionResult bumped = pool.Admit(replacement with { PriorityFeePerGas = 11 }, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tipNotBumped, Is.EqualTo(new HeldAdmissionResult(HeldAdmission.UnderpricedReplacement, RequiredMaxFee: 110, RequiredPriorityFee: 11)),
                "rX:crates/eez-composer/src/held_pool.rs:1557");
            Assert.That(capNotBumped.Kind, Is.EqualTo(HeldAdmission.UnderpricedReplacement));
            Assert.That(bumped.Kind, Is.EqualTo(HeldAdmission.Replaced));
            Assert.That(pool.Candidates().Single().Hash, Is.EqualTo(Hash(9)));
        }
    }

    [TestCase(0UL, 1UL)]
    [TestCase(9UL, 10UL)]
    [TestCase(100UL, 110UL)]
    public void MinReplacementFee_TenPercentAndAtLeastOne(ulong replaced, ulong required) =>
        Assert.That(HeldPool.MinReplacementFee(replaced), Is.EqualTo((UInt256)required), "rX:crates/eez-composer/src/held_pool.rs:110");

    [Test]
    public void MinReplacementFee_Saturates() =>
        Assert.That(HeldPool.MinReplacementFee(UInt256.MaxValue), Is.EqualTo(UInt256.MaxValue));

    [Test]
    public void Evict_OneDirection_LeavesTheOtherChain()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 2), 0);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Outbound, 3), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Outbound, 4), 0);

        HeldTransaction[] evicted = pool.Evict(SenderA, CrossChainDirection.Outbound, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(evicted.Select(static t => t.Hash), Is.EqualTo(new[] { Hash(4) }), "rX:crates/eez-composer/src/held_pool.rs:1591");
            Assert.That(pool.Candidates().Select(static t => t.Hash), Is.EqualTo(new[] { Hash(1), Hash(2), Hash(3) }));
        }
    }

    [Test]
    public void Admit_QueuedReplacement_KeepsItsPositionAndSuffix()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        Hold(pool, Chain(SenderB, 0, CrossChainDirection.Inbound, 10), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 2), 0);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Outbound, 20), 0);
        Hold(pool, Chain(SenderA, 2, CrossChainDirection.Inbound, 3), 0);
        Hold(pool, Chain(SenderB, 1, CrossChainDirection.Inbound, 11), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Outbound, 21), 0);

        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 9), 0);

        Assert.That(pool.Take(int.MaxValue).Select(static t => t.Hash), Is.EqualTo(new[] { Hash(1), Hash(10), Hash(9), Hash(20), Hash(3), Hash(11), Hash(21) }),
            "rX:crates/eez-composer/src/held_pool.rs:1634");
    }

    [Test]
    public void Admit_ClaimedLowerNonce_AllowsQueuedReplacementButNotOfTheClaim()
    {
        HeldPool pool = new(Unbounded);
        for (ulong nonce = 0; nonce <= 2; nonce++) Hold(pool, Chain(SenderA, nonce, CrossChainDirection.Inbound, (byte)(nonce + 1)), 0);
        HeldTransaction[] drained = pool.Take(1);

        HeldAdmissionResult queued = pool.Admit(Chain(SenderA, 1, CrossChainDirection.Inbound, 9), 0);
        HeldAdmissionResult claimed = pool.Admit(Chain(SenderA, 0, CrossChainDirection.Inbound, 8), 0);
        HeldAdmissionResult last = pool.Admit(Chain(SenderA, 2, CrossChainDirection.Inbound, 7), 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(drained.Single().Nonce, Is.Zero);
            Assert.That((queued.Kind, last.Kind), Is.EqualTo((HeldAdmission.Replaced, HeldAdmission.Replaced)), "rX:crates/eez-composer/src/held_pool.rs:1684");
            Assert.That(claimed, Is.EqualTo(new HeldAdmissionResult(HeldAdmission.Nonce, 3, 0)));
            Assert.That(pool.Candidates().Select(static t => t.Hash), Is.EqualTo(new[] { Hash(9), Hash(7) }));
        }
    }

    [Test]
    public void Admit_LandedButStillClaimed_IsNotCountedTwice()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        HeldTransaction[] drained = pool.Take(1);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 2), 0);
        Hold(pool, Chain(SenderA, 2, CrossChainDirection.Inbound, 3), 1);

        Assert.That(pool.Admit(Chain(SenderA, 4, CrossChainDirection.Inbound, 4), 1), Is.EqualTo(new HeldAdmissionResult(HeldAdmission.Nonce, 3, 1)),
            "rX:crates/eez-composer/src/held_pool.rs:1721");
        pool.Release(drained);
    }

    [Test]
    public void Admit_MaximumNonce_ReplaceableQueuedButNotClaimed()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, ulong.MaxValue, CrossChainDirection.Inbound, 1), ulong.MaxValue);
        Hold(pool, Chain(SenderA, ulong.MaxValue, CrossChainDirection.Inbound, 2), ulong.MaxValue);
        HeldTransaction[] drained = pool.Take(int.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(drained.Single().Hash, Is.EqualTo(Hash(2)));
            Assert.That(pool.Admit(Chain(SenderA, ulong.MaxValue, CrossChainDirection.Inbound, 3), ulong.MaxValue),
                Is.EqualTo(new HeldAdmissionResult(HeldAdmission.Nonce, ulong.MaxValue, ulong.MaxValue)), "rX:crates/eez-composer/src/held_pool.rs:1761");
        }
    }

    [Test]
    public void Evict_RemovesQueuedAndClaimedSuffixAtOnce()
    {
        HeldPool pool = new(Unbounded);
        for (ulong nonce = 0; nonce <= 3; nonce++) Hold(pool, Chain(SenderA, nonce, CrossChainDirection.Inbound, (byte)(nonce + 1)), 0);
        HeldTransaction[] drained = pool.Take(3);

        HeldTransaction[] evicted = pool.Evict(SenderA, CrossChainDirection.Inbound, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(drained.Select(static t => t.Nonce), Is.EqualTo(new[] { 0UL, 1UL, 2UL }));
            Assert.That(evicted.Select(static t => t.Nonce), Is.EqualTo(new[] { 3UL }), "rX:crates/eez-composer/src/held_pool.rs:1790");
            Assert.That(pool.ClaimedCount, Is.EqualTo(1), "the root's own claim is released too");
            Assert.That(pool.Admit(Chain(SenderA, 1, CrossChainDirection.Inbound, 5), 0).Kind, Is.EqualTo(HeldAdmission.Held));
        }
    }

    [Test]
    public void Requeue_NewerReplacementWins_DiscardsTheRecoveredSuffix()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 2), 0);
        HeldTransaction[] batch = pool.Take(2);
        HeldTransaction replacement = Chain(SenderA, 0, CrossChainDirection.Inbound, 9);
        pool.Evict(SenderA, CrossChainDirection.Inbound, 0);
        Hold(pool, replacement, 0);

        pool.Requeue(batch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.Candidates().Select(static t => t.Hash), Is.EqualTo(new[] { Hash(9) }), "rX:crates/eez-composer/src/held_pool.rs:1936");
            Assert.That(pool.ClaimedCount, Is.Zero);
        }
    }

    [Test]
    public void Requeue_ClaimedBatchReplacedAtItsRoot_DiscardsTheRecoveredRootAndSuffix()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 2), 0);
        Hold(pool, Chain(SenderB, 0, CrossChainDirection.Inbound, 3), 0);
        HeldTransaction[] batch = pool.Take(3);
        pool.Release([batch[0]]);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 9), 0);

        pool.Requeue(batch);

        Assert.That(pool.Candidates().Select(static t => t.Hash), Is.EqualTo(new[] { Hash(3), Hash(9) }),
            "a newer replacement at a recovered nonce wins and the recovered successors go (rX:crates/eez-composer/src/held_pool.rs:282)");
    }

    [Test]
    public void Requeue_Twice_IsIdempotent()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Tx(1), 1);
        HeldTransaction[] drained = pool.Take(1);

        pool.Requeue(drained);
        pool.Requeue(drained);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.Candidates().Select(static t => t.Hash), Is.EqualTo(new[] { Hash(1) }), "rX:crates/eez-composer/src/held_pool.rs:1969");
            Assert.That(pool.ClaimedCount, Is.Zero);
        }
    }

    [Test]
    public void Requeue_AfterNewerSuccessorsArrived_KeepsNonceOrderAheadOfThem()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        Hold(pool, Chain(SenderB, 0, CrossChainDirection.Inbound, 2), 0);
        HeldTransaction[] drained = pool.Take(1);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 3), 0);

        pool.Requeue(drained);

        Assert.That(pool.Candidates().Select(static t => t.Hash), Is.EqualTo(new[] { Hash(1), Hash(2), Hash(3) }), "rX:crates/eez-composer/src/held_pool.rs:366");
    }

    [Test]
    public void Take_DrainsTheFifoPrefix()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 2), 0);
        Hold(pool, Chain(SenderA, 2, CrossChainDirection.Inbound, 3), 0);
        Hold(pool, Chain(SenderB, 0, CrossChainDirection.Inbound, 4), 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.Take(3).Select(static t => t.Hash), Is.EqualTo(new[] { Hash(1), Hash(2), Hash(3) }), "rX:crates/eez-composer/src/held_pool.rs:1985");
            Assert.That(pool.Take(int.MaxValue).Single().Hash, Is.EqualTo(Hash(4)));
        }
    }

    [Test]
    public void Claim_SnapshotReplacedSinceIt_IsRefused()
    {
        HeldPool pool = new(Unbounded);
        HeldTransaction original = Tx(1);
        Hold(pool, original, 1);
        HeldTransaction[] snapshot = pool.Candidates();
        HeldTransaction replacement = original with { Hash = Hash(99), MaxFeePerGas = 100, PriorityFeePerGas = 100 };
        Hold(pool, replacement, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.Claim(snapshot[0]), Is.False, "rX:crates/eez-composer/src/held_pool.rs:2019");
            Assert.That(pool.Claim(replacement), Is.True);
            Assert.That(pool.Claim(replacement), Is.True, "a claimed transaction stays claimed for recomposition");
            Assert.That(pool.ClaimedCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Claim_PredecessorArrivedSinceTheSnapshot_IsRefusedUntilItIsClaimed()
    {
        HeldPool pool = new(Unbounded);
        HeldTransaction successor = Tx(1) with { Nonce = 2 };
        Hold(pool, successor, 2);
        HeldTransaction[] snapshot = pool.Candidates();
        HeldTransaction predecessor = successor with { Nonce = 1, Hash = Hash(33) };
        Hold(pool, predecessor, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.Claim(snapshot[0]), Is.False, "rX:crates/eez-composer/src/held_pool.rs:2045");
            Assert.That(pool.Claim(predecessor), Is.True);
            Assert.That(pool.Claim(successor), Is.True);
        }
    }

    [Test]
    public void Admit_Caps_BoundThePoolTheChainAndTheBytes()
    {
        HeldPool pool = new(new HeldPoolLimits(3, 2, long.MaxValue));
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 2), 0);
        HeldAdmissionResult chainFull = pool.Admit(Chain(SenderA, 2, CrossChainDirection.Inbound, 3), 0);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Outbound, 4), 0);
        HeldAdmissionResult poolFull = pool.Admit(Chain(SenderB, 0, CrossChainDirection.Inbound, 5), 0);
        HeldPool small = new(new HeldPoolLimits(10, 10, 40));
        Hold(small, Tx(1), 1);
        HeldAdmissionResult bytesFull = small.Admit(Tx(2), 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainFull.Kind, Is.EqualTo(HeldAdmission.SenderFull));
            Assert.That(poolFull.Kind, Is.EqualTo(HeldAdmission.PoolFull), "claimed transactions count until released");
            Assert.That(bytesFull.Kind, Is.EqualTo(HeldAdmission.PoolFull));
            Assert.That(pool.Admit(Chain(SenderA, 1, CrossChainDirection.Inbound, 9), 0).Kind, Is.EqualTo(HeldAdmission.Replaced), "a replacement does not grow the pool");
        }

        pool.Release(pool.Take(1));
        Assert.That(pool.Admit(Chain(SenderB, 0, CrossChainDirection.Inbound, 5), 0).Kind, Is.EqualTo(HeldAdmission.Held), "a release frees its place");
    }

    [Test]
    public void OwnsPredecessor_QueuedOrClaimedLowerNonce()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 2), 0);
        pool.Take(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.OwnsPredecessor(SenderA, CrossChainDirection.Inbound, 1), Is.True, "rX:crates/eez-composer/src/held_pool.rs:986");
            Assert.That(pool.OwnsPredecessor(SenderA, CrossChainDirection.Outbound, 1), Is.False);
            Assert.That(pool.OwnsPredecessor(SenderA, CrossChainDirection.Inbound, 0), Is.False);
            Assert.That((pool.Owns(Hash(1)), pool.Owns(Hash(2)), pool.Owns(Hash(3))), Is.EqualTo((true, true, false)));
        }
    }

    [TestCase((int)HeldCharge.Refused, HeldPool.MaxRefusedAttempts, TestName = "RefusedEvictsAtThree")]
    [TestCase((int)HeldCharge.Settlement, HeldPool.MaxSettlementAttempts, TestName = "LandedWithoutSettlingEvictsAtSix")]
    [TestCase((int)HeldCharge.ExcludedSlot, HeldPool.MaxExcludedSlots, TestName = "ExcludedSlotsEvictAtTwelve")]
    public void Requeue_ChargedToItsBound_EvictsTheTransactionAndItsHigherNonces(int chargeValue, int bound)
    {
        HeldCharge charge = (HeldCharge)chargeValue;
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 2), 0);
        Hold(pool, Chain(SenderB, 0, CrossChainDirection.Inbound, 3), 0);

        for (int i = 1; i < bound; i++) Assert.That(pool.Requeue(pool.Take(1), charge), Is.Empty, $"episode {i} stays under the bound");
        HeldStatus? charged = pool.Status(Hash(1));
        HeldTransaction[] evicted = pool.Requeue(pool.Take(1), charge);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(charged?.Location, Is.EqualTo(HeldLocation.Queued), "a charged transaction keeps its place at the front of the FIFO");
            Assert.That(charge == HeldCharge.ExcludedSlot ? charged?.ExcludedSlots : charged?.Attempts, Is.EqualTo(bound - 1));
            Assert.That(evicted.Select(static t => t.Hash), Is.EqualTo(new[] { Hash(1), Hash(2) }), "rX:crates/eez-composer/src/optimistic.rs:596-628");
            Assert.That(pool.Status(Hash(1))?.Terminal?.Reason, Is.EqualTo(HeldTerminalReason.AttemptsExhausted));
            Assert.That(pool.Status(Hash(2))?.Terminal?.Reason, Is.EqualTo(HeldTerminalReason.NonceGap));
            Assert.That(pool.Candidates().Select(static t => t.Hash), Is.EqualTo(new[] { Hash(3) }), "another chain is not touched");
            Assert.That(pool.Admit(Chain(SenderA, 0, CrossChainDirection.Inbound, 4), 0).Kind, Is.EqualTo(HeldAdmission.Held), "the evicted nonce is free again");
        }
    }

    [Test]
    public void Requeue_RefusalsAndLandedFailures_ShareOneCounter()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Tx(1), 1);
        pool.Requeue(pool.Take(1), HeldCharge.Refused);
        pool.Requeue(pool.Take(1), HeldCharge.Refused);
        pool.Requeue(pool.Take(1), HeldCharge.ExcludedSlot);

        for (int i = 2; i < HeldPool.MaxSettlementAttempts - 1; i++) pool.Requeue(pool.Take(1), HeldCharge.Settlement);
        HeldStatus? beforeLast = pool.Status(Hash(1));
        HeldTransaction[] evicted = pool.Requeue(pool.Take(1), HeldCharge.Settlement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((beforeLast?.Attempts, beforeLast?.ExcludedSlots), Is.EqualTo((HeldPool.MaxSettlementAttempts - 1, 1)), "rX:crates/eez-composer/src/composer.rs:425-429");
            Assert.That(evicted, Has.Length.EqualTo(1));
        }
    }

    [Test]
    public void Requeue_Blocked_GoesBehindTheOtherChains_AndLeavesAfterItsSlots()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 2), 0);
        Hold(pool, Chain(SenderB, 0, CrossChainDirection.Inbound, 3), 0);
        HeldTransaction[] claimed = pool.Take(1);

        HeldTransaction[] firstEvicted = pool.Requeue(claimed, HeldCharge.Blocked);
        Hash256[] order = pool.Candidates().Select(static t => t.Hash).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstEvicted, Is.Empty);
            Assert.That(order, Is.EqualTo(new[] { Hash(3), Hash(1), Hash(2) }), "a blocked transaction no longer holds the front; its chain stays in order");
            Assert.That(pool.Status(Hash(1))?.ExcludedSlots, Is.EqualTo(1));
        }

        for (int i = 1; i < HeldPool.MaxExcludedSlots - 1; i++) Assert.That(pool.Requeue([Claim(pool, Hash(1))], HeldCharge.Blocked), Is.Empty);
        HeldTransaction[] evicted = pool.Requeue([Claim(pool, Hash(1))], HeldCharge.Blocked);

        Assert.That(evicted.Select(static t => t.Hash), Is.EqualTo(new[] { Hash(1), Hash(2) }), "a transaction blocked for twelve slots leaves with its chain");
    }

    [Test]
    public void Requeue_Uncharged_KeepsTheCounters()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Tx(1), 1);
        pool.Requeue(pool.Take(1), HeldCharge.Refused);

        HeldTransaction[] evicted = pool.Requeue(pool.Take(1), HeldCharge.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(evicted, Is.Empty);
            Assert.That(pool.Status(Hash(1)), Is.EqualTo(new HeldStatus(HeldLocation.Queued, null, 1, 0)), "a skipped slot or a reorganization costs the sources nothing");
        }
    }

    [Test]
    public void Release_KeepsABoundedHistoryOfSettledTransactions()
    {
        HeldPool pool = new(Unbounded);
        for (int i = 0; i <= HeldPool.TerminalHistory; i++)
        {
            HeldTransaction transaction = Chain(SenderA, (ulong)i, CrossChainDirection.Inbound, 1) with { Hash = Keccak.Compute(i.ToString()) };
            Hold(pool, transaction, (ulong)i);
            pool.Release(pool.Take(1), (ulong)i + 10);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.Status(Keccak.Compute("0")), Is.Null, "the oldest departure is forgotten first");
            Assert.That(pool.Status(Keccak.Compute("1"))?.Terminal, Is.EqualTo(new HeldTerminal(HeldTerminalReason.Settled, 0, 0, 11)));
            Assert.That(pool.Status(Keccak.Compute(HeldPool.TerminalHistory.ToString()))?.Terminal?.SyncBlock, Is.EqualTo((ulong)HeldPool.TerminalHistory + 10));
        }
    }

    [Test]
    public void Evict_RecordsTheRejectionAndTheGapItLeaves()
    {
        HeldPool pool = new(Unbounded);
        Hold(pool, Chain(SenderA, 0, CrossChainDirection.Inbound, 1), 0);
        Hold(pool, Chain(SenderA, 1, CrossChainDirection.Inbound, 2), 0);
        pool.Take(1);

        pool.Evict(SenderA, CrossChainDirection.Inbound, 0);

        Assert.That((pool.Status(Hash(1))?.Terminal?.Reason, pool.Status(Hash(2))?.Terminal?.Reason),
            Is.EqualTo((HeldTerminalReason.Rejected, HeldTerminalReason.NonceGap)));
    }

    private static HeldTransaction Claim(HeldPool pool, Hash256 hash)
    {
        HeldTransaction queued = pool.Candidates().Single(t => t.Hash == hash);
        Assert.That(pool.Claim(queued), Is.True);
        return queued;
    }

    private static void Hold(HeldPool pool, HeldTransaction transaction, ulong onChain) =>
        Assert.That(pool.Admit(transaction, onChain).Accepted, Is.True, $"precondition: {transaction.Hash} is held");

    private static HeldTransaction Tx(byte value) => new(Enumerable.Repeat(value, 32).ToArray(), Hash(value), Address.FromNumber(value), value,
        CrossChainDirection.Inbound, value, value);

    private static HeldTransaction Chain(Address sender, ulong nonce, CrossChainDirection direction, byte value) =>
        Tx(value) with { Sender = sender, Nonce = nonce, Direction = direction };

    private static Hash256 Hash(byte value) => new(Enumerable.Repeat(value, 32).ToArray());
}
