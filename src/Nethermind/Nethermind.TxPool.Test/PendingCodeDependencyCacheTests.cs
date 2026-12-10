// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Tracing;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

public class PendingCodeDependencyCacheTests
{
    private static readonly FrameTxCodeDependency PayFrameDependency = new(TestItem.AddressE, TestItem.KeccakA, InPaymasterFrame: true);
    private static readonly FrameTxCodeDependency VerifyFrameDependency = PayFrameDependency with { InPaymasterFrame = false };

    // The paymaster's pending limit is what bounds a shared slot, so with no capped paymaster (it is the sender, or it
    // has no code) a pay-frame dependency takes the per-transaction slot, when reserving, holding and re-judging it.
    [Test]
    public void Pay_frame_dependency_without_a_paymaster_takes_a_per_transaction_slot()
    {
        PendingCodeDependencyCache cache = new();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TryReserve(TestItem.KeccakA, [VerifyFrameDependency], paymaster: null, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakB, [PayFrameDependency], paymaster: null, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.False);
            Assert.That(cache.TryReserve(TestItem.KeccakC, [PayFrameDependency], TestItem.AddressD, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.True, "the paymaster slots are a separate set");
        }

        cache.Release(TestItem.KeccakA);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TryReserve(TestItem.KeccakB, [PayFrameDependency], paymaster: null, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.True, "the release must return the per-transaction slot");
            Assert.That(cache.TryReserve(TestItem.KeccakD, [VerifyFrameDependency], paymaster: null, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.False, "the pay-frame dependency must hold the per-transaction slot");
            Assert.That(cache.TryUpdate(TestItem.KeccakB, [PayFrameDependency], paymaster: null, cap: 1, otherDigestCap: 1, out _), Is.True, "revalidation must count the slot the transaction holds");
        }
    }

    // Transactions of one paymaster share its slot, at admission and at revalidation, even with the set full.
    [Test]
    public void Pay_frame_dependency_shares_its_paymaster_slot()
    {
        PendingCodeDependencyCache cache = new();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TryReserve(TestItem.KeccakA, [PayFrameDependency], TestItem.AddressD, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakB, [PayFrameDependency], TestItem.AddressD, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakC, [PayFrameDependency], TestItem.AddressF, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.False);
            Assert.That(cache.TryUpdate(TestItem.KeccakC, [PayFrameDependency], TestItem.AddressD, cap: 1, otherDigestCap: 1, out _), Is.True);
        }
    }

    // A replaced transaction's paymaster slot frees a place in the set only when no other transaction shares it.
    [Test]
    public void Replacement_counts_the_replaced_paymaster_slot_free_only_without_other_sharers([Values] bool shared)
    {
        PendingCodeDependencyCache cache = new();
        Assert.That(cache.TryReserve(TestItem.KeccakA, [PayFrameDependency], TestItem.AddressD, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.True);
        if (shared) Assert.That(cache.TryReserve(TestItem.KeccakC, [PayFrameDependency], TestItem.AddressD, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.True);

        Assert.That(cache.TryReserve(TestItem.KeccakB, [PayFrameDependency], TestItem.AddressF, replaced: TestItem.KeccakA, cap: 1, otherDigestCap: 1, out _), Is.EqualTo(!shared));
    }

    [Test]
    public void Signers_recovered_over_other_digests_cannot_take_the_canonical_share()
    {
        PendingCodeDependencyCache cache = new();
        FrameTxCodeDependency other = Signer(FrameTxCodeDependencyKind.Signer);
        FrameTxCodeDependency canonical = Signer(FrameTxCodeDependencyKind.CanonicalSigner);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TryReserve(TestItem.KeccakA, [other], paymaster: null, replaced: null, cap: 2, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakB, [other], paymaster: null, replaced: null, cap: 2, otherDigestCap: 1, out _), Is.False);
            Assert.That(cache.TryReserve(TestItem.KeccakC, [canonical], paymaster: null, replaced: null, cap: 2, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakD, [canonical], paymaster: null, replaced: null, cap: 2, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakE, [canonical], paymaster: null, replaced: null, cap: 2, otherDigestCap: 1, out _), Is.False);
            Assert.That(cache.GetPendingCount(TestItem.AddressE, FrameTxCodeDependencyKind.Signer), Is.EqualTo(1));
            Assert.That(cache.GetPendingCount(TestItem.AddressE, FrameTxCodeDependencyKind.CanonicalSigner), Is.EqualTo(2));
        }
    }

    [Test]
    public void Signer_share_is_kept_apart_from_code_hash_dependencies_on_the_same_account()
    {
        PendingCodeDependencyCache cache = new();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TryReserve(TestItem.KeccakA, [VerifyFrameDependency], paymaster: null, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakB, [Signer(FrameTxCodeDependencyKind.CanonicalSigner)], paymaster: null, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakC, [Signer(FrameTxCodeDependencyKind.Signer)], paymaster: null, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakD, [VerifyFrameDependency], paymaster: null, replaced: null, cap: 1, otherDigestCap: 1, out _), Is.False);
        }

        cache.Release(TestItem.KeccakB);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.GetPendingCount(TestItem.AddressE, FrameTxCodeDependencyKind.CanonicalSigner), Is.Zero);
            Assert.That(cache.GetPendingCount(TestItem.AddressE), Is.EqualTo(1));
        }
    }

    [Test]
    public void Pay_frame_signer_recoveries_count_once_per_paymaster_in_their_share()
    {
        PendingCodeDependencyCache cache = new();
        FrameTxCodeDependency payFrameOther = Signer(FrameTxCodeDependencyKind.Signer) with { InPaymasterFrame = true };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TryReserve(TestItem.KeccakA, [payFrameOther], TestItem.AddressD, replaced: null, cap: 4, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakB, [payFrameOther], TestItem.AddressD, replaced: null, cap: 4, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakC, [payFrameOther], TestItem.AddressF, replaced: null, cap: 4, otherDigestCap: 1, out _), Is.False);
            Assert.That(cache.TryReserve(TestItem.KeccakD, [payFrameOther with { Kind = FrameTxCodeDependencyKind.CanonicalSigner }], TestItem.AddressF, replaced: null, cap: 4, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.GetPaymasterSlotCount(TestItem.AddressE, FrameTxCodeDependencyKind.Signer), Is.EqualTo(1));
            Assert.That(cache.GetPaymasterSlotCount(TestItem.AddressE, FrameTxCodeDependencyKind.CanonicalSigner), Is.EqualTo(1));
        }
    }

    [Test]
    public void Revalidation_judges_a_signer_moved_to_another_digest_against_that_share()
    {
        PendingCodeDependencyCache cache = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TryReserve(TestItem.KeccakA, [Signer(FrameTxCodeDependencyKind.Signer)], paymaster: null, replaced: null, cap: 2, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryReserve(TestItem.KeccakB, [Signer(FrameTxCodeDependencyKind.CanonicalSigner)], paymaster: null, replaced: null, cap: 2, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.TryUpdate(TestItem.KeccakB, [Signer(FrameTxCodeDependencyKind.Signer)], paymaster: null, cap: 2, otherDigestCap: 1, out _), Is.False);
            Assert.That(cache.TryUpdate(TestItem.KeccakA, [Signer(FrameTxCodeDependencyKind.CanonicalSigner)], paymaster: null, cap: 2, otherDigestCap: 1, out _), Is.True);
            Assert.That(cache.GetPendingCount(TestItem.AddressE, FrameTxCodeDependencyKind.Signer), Is.Zero);
            Assert.That(cache.GetPendingCount(TestItem.AddressE, FrameTxCodeDependencyKind.CanonicalSigner), Is.EqualTo(2));
        }
    }

    private static FrameTxCodeDependency Signer(FrameTxCodeDependencyKind kind) =>
        new(TestItem.AddressE, ValueKeccak.OfAnEmptyString, Kind: kind);
}
