// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using static Nethermind.BeaconChain.Test.StateTransition.GloasTestFixtures;

namespace Nethermind.BeaconChain.Test.StateTransition;

[HardTimeout(60_000)]
public class GloasEpochProcessingTests
{
    private static readonly ulong SlotsPerEpoch = Presets.SlotsPerEpoch;

    [Test]
    public void Churn_rejects_epoch_overflow([Values] bool consolidation)
    {
        BeaconStateGloas state = StateWithRegistry(8192, 2048);
        state.EarliestExitEpoch = ulong.MaxValue;
        state.EarliestConsolidationEpoch = ulong.MaxValue;
        state.ExitBalanceToConsume = 0;
        state.ConsolidationBalanceToConsume = 0;
        EpochCache cache = new();

        Assert.That(() => consolidation
            ? state.ComputeConsolidationEpochAndUpdateChurn(Gwei, cache)
            : state.ComputeExitEpochAndUpdateChurn(Gwei, cache), Throws.TypeOf<BeaconStateException>());
    }

    [Test]
    public void A_bid_at_the_same_slot_in_epoch_as_an_unsettled_payment_from_the_previous_epoch_lands_beside_it_not_on_top_of_it()
    {
        BeaconStateGloas state = CreateGloasState(out Bls.SecretKey builderSk, out _);
        EpochCache cache = new();
        const ulong firstBidValue = 4 * Gwei;
        const ulong secondBidValue = 6 * Gwei;

        // Slot 32: a builder bid commits a real payment at slot-in-epoch 0 (upper-half index 32).
        ApplyBlock(state, MinimalBlock(state, ValidBuilderBid(state, builderSk, builderIndex: 0, value: firstBidValue)), cache);
        // Slot 33: a self-build declaring the slot-32 payload undelivered, so nothing settles it.
        GloasSlotProcessing.ProcessSlots(state, 33, cache);
        ApplyBlock(state, MinimalBlock(state, SelfBuildBid(state, parentBlockHash: state.LatestBlockHash!, blockHash: Hash(0x9A))), cache);
        Assert.That(state.BuilderPendingPayments![32].Withdrawal!.Amount, Is.EqualTo(firstBidValue), "fixture bug: the first payment must still be unsettled");

        // Cross the epoch boundary: the rotation moves the unsettled payment to the lower half.
        GloasSlotProcessing.ProcessSlots(state, 2 * SlotsPerEpoch, cache);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.BuilderPendingPayments[0].Withdrawal!.Amount, Is.EqualTo(firstBidValue), "the rotation must carry the unsettled payment into the previous-epoch half");
            Assert.That(state.BuilderPendingPayments[32].Withdrawal!.Amount, Is.EqualTo(0ul), "the rotation must clear the current-epoch half");
        }

        // Slot 64, slot-in-epoch 0 again: a second real payment at the same address as the first.
        SignedExecutionPayloadBid secondBid = ValidBuilderBid(state, builderSk, builderIndex: 0, value: secondBidValue, blockHashFill: 0x8B);
        Assert.DoesNotThrow(() => ApplyBlock(state, MinimalBlock(state, secondBid), cache));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.BuilderPendingPayments[32].Withdrawal!.Amount, Is.EqualTo(secondBidValue));
        Assert.That(state.BuilderPendingPayments[0].Withdrawal!.Amount, Is.EqualTo(firstBidValue), "the second payment must not destroy the first");
    }

    [Test]
    public void A_payload_committed_in_the_previous_epoch_is_settled_through_the_rotated_lower_half_and_paid()
    {
        BeaconStateGloas state = CreateGloasState(out Bls.SecretKey builderSk, out ulong builderStartingBalance);
        EpochCache cache = new();
        const ulong bidValue = 4 * Gwei;

        // Slot 62 (slot-in-epoch 30): the bid commits a payment at upper-half index 62.
        GloasSlotProcessing.ProcessSlots(state, 62, cache);
        SignedExecutionPayloadBid bid = ValidBuilderBid(state, builderSk, builderIndex: 0, value: bidValue);
        ApplyBlock(state, MinimalBlock(state, bid), cache);
        Assert.That(state.BuilderPendingPayments![62].Withdrawal!.Amount, Is.EqualTo(bidValue));

        // Slot 64: the child block declares the slot-62 payload delivered. Its parent's epoch is now
        // the previous epoch, so settlement reads the lower-half address the rotation moved it to.
        GloasSlotProcessing.ProcessSlots(state, 64, cache);
        Assert.That(state.BuilderPendingPayments[30].Withdrawal!.Amount, Is.EqualTo(bidValue), "fixture bug: the rotation must have moved the payment to index 30");
        ApplyBlock(state, MinimalBlock(state, SelfBuildBid(state, parentBlockHash: bid.Message!.BlockHash!, blockHash: Hash(0x9B))), cache);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.LatestBlockHash, Is.EqualTo(bid.Message.BlockHash));
        Assert.That(state.BuilderPendingPayments[30].Withdrawal!.Amount, Is.EqualTo(0ul), "settling must clear the previous-epoch address");
        Assert.That(state.BuilderPendingWithdrawals, Is.Empty, "the settled withdrawal must be paid out by the same block's withdrawals step");
        Assert.That(state.Builders![0].Balance, Is.EqualTo(builderStartingBalance - bidValue), "the builder must actually have been paid");
    }

    [Test]
    public void A_payload_committed_more_than_one_epoch_ago_is_paid_from_the_bid_itself_after_its_window_entry_was_evicted()
    {
        BeaconStateGloas state = CreateGloasState(out Bls.SecretKey builderSk, out ulong builderStartingBalance);
        EpochCache cache = new();
        const ulong bidValue = 4 * Gwei;

        // Slot 32: the bid commits a payment; then two whole epochs pass with no block.
        SignedExecutionPayloadBid bid = ValidBuilderBid(state, builderSk, builderIndex: 0, value: bidValue);
        ApplyBlock(state, MinimalBlock(state, bid), cache);
        GloasSlotProcessing.ProcessSlots(state, 3 * SlotsPerEpoch, cache);

        // Rotated once into the lower half, then evicted unpaid (weight 0 is below any quorum).
        Assert.That(state.GetPendingBalanceToWithdrawForBuilder(0), Is.EqualTo(0ul), "fixture bug: the window entry must have been evicted, not queued");

        // Slot 96: the child declares the slot-32 payload delivered; only the bid remembers the amount.
        ApplyBlock(state, MinimalBlock(state, SelfBuildBid(state, parentBlockHash: bid.Message!.BlockHash!, blockHash: Hash(0x9C))), cache);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.LatestBlockHash, Is.EqualTo(bid.Message.BlockHash));
        Assert.That(state.Builders![0].Balance, Is.EqualTo(builderStartingBalance - bidValue), "an evicted payment is still owed and must be paid from the bid's own value");
        Assert.That(state.BuilderPendingWithdrawals, Is.Empty);
    }

    [Test]
    public void Builder_payment_quorum_is_sixty_percent_of_a_slots_share_of_the_active_balance()
    {
        BeaconStateGloas state = StateWithRegistry(2048, 32);

        Assert.That(state.GetBuilderPaymentQuorumThreshold(new EpochCache()), Is.EqualTo(1228_800_000_000UL));
    }

    [Test]
    public void ProcessBuilderPendingPayments_queues_only_quorum_reaching_previous_epoch_payments_and_rotates_the_window([Values] bool reachesQuorum)
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        EpochCache cache = new();
        ulong quorum = state.GetBuilderPaymentQuorumThreshold(cache);
        Assert.That(quorum, Is.GreaterThan(1ul), "fixture bug: a quorum this small cannot distinguish reaching it from missing it");

        BuilderPendingPayment reaching = Payment(weight: reachesQuorum ? quorum : quorum - 1, amount: 3 * Gwei, feeRecipientFill: 0xA1);
        BuilderPendingPayment justShort = Payment(weight: quorum - 1, amount: 5 * Gwei, feeRecipientFill: 0xA2);
        BuilderPendingPayment currentEpoch = Payment(weight: 0, amount: 7 * Gwei, feeRecipientFill: 0xA3);
        BuilderPendingWithdrawal[] queued = [justShort.Withdrawal!];
        state.BuilderPendingWithdrawals = queued;
        state.BuilderPendingPayments![3] = reaching;
        state.BuilderPendingPayments[5] = justShort;
        state.BuilderPendingPayments[40] = currentEpoch;

        GloasEpochProcessing.ProcessBuilderPendingPayments(state, cache);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        if (reachesQuorum)
            Assert.That(state.BuilderPendingWithdrawals, Is.EqualTo(new[] { queued[0], reaching.Withdrawal }));
        else
            Assert.That(state.BuilderPendingWithdrawals, Is.SameAs(queued));
        Assert.That(state.BuilderPendingPayments[8], Is.SameAs(currentEpoch), "the current-epoch half becomes the previous-epoch half");
        Assert.That(state.BuilderPendingPayments.Take(32).Where((p, i) => i != 8).Select(p => p.Withdrawal!.Amount), Has.All.EqualTo(0ul));
        Assert.That(state.BuilderPendingPayments.Skip(32).Select(p => p.Withdrawal!.Amount), Has.All.EqualTo(0ul), "the new current-epoch half is zeroed");
        Assert.That(state.BuilderPendingPayments, Has.Length.EqualTo((int)Presets.BuilderPendingPaymentsLength));
    }

    [Test]
    public void ProcessPtcWindow_shifts_one_epoch_and_fills_the_last_with_the_committees_the_fork_transition_would_compute()
    {
        BeaconStateFulu pre = CreateFuluStateAtBoundary(ValidatorCount);
        BeaconStateGloas state = GloasForkTransition.UpgradeToGloas(pre, SyntheticSpec());
        PayloadTimelinessCommittee[] before = (PayloadTimelinessCommittee[])state.PtcWindow!.Clone();
        int slots = (int)SlotsPerEpoch;

        GloasEpochProcessing.ProcessPtcWindow(state);

        // The Fulu-typed initializer computes epochs (currentEpoch, currentEpoch + 1) from the same
        // validators and mixes; asking it for epoch 2 onward yields the epoch-3 committees the Gloas
        // rotation must have produced. The shared initializer is a consistency check, not an independent PTC oracle.
        PayloadTimelinessCommittee[] expected = GloasForkTransition.InitializePtcWindow(pre, state.GetCurrentEpoch() + 1);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.PtcWindow.Take(2 * slots), Is.EqualTo(before.Skip(slots)).AsCollection, "the first two epochs shift down by one epoch");
        for (int i = 0; i < slots; i++)
        {
            ulong[] gloas = state.PtcWindow[2 * slots + i].Indices!;
            ulong[] fulu = expected[2 * slots + i].Indices!;
            Assert.That(gloas, Has.Length.EqualTo((int)Presets.PtcSize));
            Assert.That(gloas, Is.EqualTo(fulu).AsCollection, $"PTC for slot-in-epoch {i} of the newly filled epoch");
        }
        Assert.That(state.PtcWindow.Skip(2 * slots).Select(c => c.Indices!.Distinct().Count()), Has.Some.GreaterThan(1),
            "a real committee draws from many validators; an all-equal committee means the seed or candidate list is wrong");
    }

    [Test]
    public void GetBeaconProposerIndices_never_selects_a_slashed_validator()
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        Validator[] validators = state.Validators!;
        for (int i = 1; i < validators.Length; i++)
            validators[i].Slashed = true;

        ulong[] proposerIndices = GloasEpochProcessing.GetBeaconProposerIndices(state, state.GetCurrentEpoch());

        Assert.That(proposerIndices, Has.All.EqualTo(0ul), "validator 0 is the only unslashed candidate, so every slot must land on it");
    }

    private static readonly BlsPublicKey[] SyncCommitteeKeys = [.. Enumerable.Range(0, 4).Select(i => new BlsPublicKey(new Bls.P1(ValidatorKey(i)).Compress()))];

    private static IEnumerable<TestCaseData> InvalidSyncCommitteeKeys()
    {
        byte[] infinity = G1PointAtInfinity();
        // ethereum/bls12-381-tests deserialization_fails_not_in_G1: decodes on-curve and non-infinity, outside the prime-order subgroup.
        byte[] notInG1 = Bytes.FromHexString("0x8123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
        foreach (bool gloas in new[] { false, true })
        {
            string fork = gloas ? "Gloas" : "Fulu";
            yield return new TestCaseData(gloas, infinity).SetArgDisplayNames(fork, "infinity");
            yield return new TestCaseData(gloas, notInG1).SetArgDisplayNames(fork, "not in G1");
        }
    }

    [TestCaseSource(nameof(InvalidSyncCommitteeKeys))]
    public void Sync_committee_rotation_fails_when_a_member_pubkey_fails_KeyValidate(bool gloas, byte[] invalidPubkey)
    {
        BlsPublicKey invalid = new(invalidPubkey);

        Assert.That(() => RotateSyncCommittee(gloas, validators =>
        {
            for (int i = 0; i < validators.Length; i += 2)
                validators[i].Pubkey = invalid;
        }), Throws.TypeOf<BeaconStateException>());
    }

    [Test]
    public void Sync_committee_rotation_aggregates_valid_member_pubkeys([Values] bool gloas)
    {
        SyncCommittee committee = RotateSyncCommittee(gloas, static _ => { });

        BlsSigner.AggregatedPublicKey expected = new();
        foreach (BlsPublicKey pubkey in committee.Pubkeys!)
            Assert.That(expected.TryAggregate(pubkey.Bytes, out _), Is.True);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(committee.Pubkeys, Has.Length.EqualTo(Presets.SyncCommitteeSize));
        Assert.That(committee.Pubkeys.Distinct(), Is.EquivalentTo(SyncCommitteeKeys), "members come from the registry, and every registry key is sampled");
        Assert.That(committee.AggregatePubkey.Bytes.ToArray(), Is.EqualTo(expected.PublicKey.Compress()));
    }

    [Test]
    public void Sync_committee_rotation_fails_with_no_active_validator([Values] bool gloas) =>
        Assert.That(() => RotateSyncCommittee(gloas, static validators =>
        {
            foreach (Validator validator in validators)
                validator.ExitEpoch = 1;
        }), Throws.TypeOf<BeaconStateException>());

    private static SyncCommittee RotateSyncCommittee(bool gloas, Action<Validator[]> configure)
    {
        ulong slot = (Presets.EpochsPerSyncCommitteePeriod - 1) * SlotsPerEpoch;
        BeaconStateFulu fulu = CreateFuluState(ValidatorCount);
        for (int i = 0; i < fulu.Validators!.Length; i++)
            fulu.Validators[i].Pubkey = SyncCommitteeKeys[i % SyncCommitteeKeys.Length];

        if (!gloas)
        {
            configure(fulu.Validators);
            fulu.Slot = slot;
            EpochProcessing.ProcessSyncCommitteeUpdates(fulu);
            return fulu.NextSyncCommittee!;
        }

        // Configured after the upgrade, which itself samples committees from the active set.
        BeaconStateGloas state = GloasForkTransition.UpgradeToGloas(fulu, SyntheticSpec());
        configure(state.Validators!);
        state.Slot = slot;
        GloasEpochProcessing.ProcessSyncCommitteeUpdates(state);
        return state.NextSyncCommittee!;
    }

    [Test]
    public void Crossing_an_epoch_boundary_produces_the_same_validator_balance_and_lookahead_updates_as_the_fulu_pipeline()
    {
        BeaconStateFulu pre = CreateFuluStateAtBoundary(ValidatorCount);
        // Give the epoch something to do: uneven balances so effective balances move under hysteresis,
        // and participation so rewards, penalties and justification all have non-trivial inputs.
        for (int i = 0; i < pre.Validators!.Length; i++)
        {
            pre.Balances![i] = (ulong)(31 + i % 3) * Gwei + (ulong)i * 1_000_000;
            pre.PreviousEpochParticipation![i] = (byte)(i % 4 == 0 ? 0 : 0b111);
            pre.CurrentEpochParticipation![i] = (byte)(i % 5 == 0 ? 0 : 0b011);
        }
        BeaconStateFulu fulu = pre.Clone();
        BeaconStateGloas gloas = GloasForkTransition.UpgradeToGloas(pre, SyntheticSpec());
        ulong target = 2 * SlotsPerEpoch;

        SlotProcessing.ProcessSlots(fulu, target, new EpochCache());
        GloasSlotProcessing.ProcessSlots(gloas, target, new EpochCache());

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(gloas.Slot, Is.EqualTo(target));
        Assert.That(gloas.Balances, Is.EqualTo(fulu.Balances).AsCollection);
        Assert.That(gloas.Validators!.Select(v => v.EffectiveBalance), Is.EqualTo(fulu.Validators!.Select(v => v.EffectiveBalance)).AsCollection);
        Assert.That(gloas.Validators!.Select(v => v.EffectiveBalance).Distinct().Count(), Is.GreaterThan(1), "fixture bug: effective balances must actually have been updated to differ");
        Assert.That(gloas.InactivityScores, Is.EqualTo(fulu.InactivityScores).AsCollection);
        Assert.That(gloas.ProposerLookahead, Is.EqualTo(fulu.ProposerLookahead).AsCollection);
        Assert.That(gloas.ProposerLookahead!.Distinct().Count(), Is.GreaterThan(1), "fixture bug: the lookahead must hold real proposers");
        Assert.That(gloas.RandaoMixes![2], Is.EqualTo(fulu.RandaoMixes![2]), "the next epoch's mix is seeded from the current one");
        Assert.That(gloas.PreviousEpochParticipation, Is.EqualTo(fulu.PreviousEpochParticipation).AsCollection);
        Assert.That(gloas.CurrentEpochParticipation, Is.EqualTo(fulu.CurrentEpochParticipation).AsCollection);
        Assert.That(gloas.CurrentJustifiedCheckpoint!.Epoch, Is.EqualTo(fulu.CurrentJustifiedCheckpoint!.Epoch));
        Assert.That(gloas.FinalizedCheckpoint!.Epoch, Is.EqualTo(fulu.FinalizedCheckpoint!.Epoch));
        Assert.That(gloas.JustificationBits!.Cast<bool>(), Is.EqualTo(fulu.JustificationBits!.Cast<bool>()).AsCollection);
        Assert.That(gloas.Slashings, Is.EqualTo(fulu.Slashings).AsCollection);
        Assert.That(gloas.Eth1DataVotes, Is.EqualTo(fulu.Eth1DataVotes).AsCollection);
    }

    [Test]
    public void ProcessSlot_marks_the_next_slot_payload_unavailable_until_a_child_block_declares_it_delivered()
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        BitArray availability = state.ExecutionPayloadAvailability!;
        Assert.That(availability[33], Is.True, "fixture bug: the upgrade marks all history available");

        GloasSlotProcessing.ProcessSlots(state, 34);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(availability[33], Is.False, "process_slot at slot 32 unsets slot 33");
        Assert.That(availability[34], Is.False, "process_slot at slot 33 unsets slot 34");
        Assert.That(availability[32], Is.False, "upgrade_to_gloas unsets the fork slot, as process_slot would have under Gloas rules");
    }

    [TestCase(3ul, 1ul, 2ul, new[] { true, true, false, false }, false, 2ul, 0xA2, 1ul, 0xB1, new[] { false, true, true, false },
        TestName = "bits_1_and_2_finalize_the_old_previous_justified_two_epochs_back")]
    [TestCase(4ul, 1ul, 2ul, new[] { false, true, true, false }, false, 3ul, 0xA3, 1ul, 0xB1, new[] { false, true, true, true },
        TestName = "bits_1_2_and_3_finalize_the_old_previous_justified_three_epochs_back")]
    [TestCase(4ul, 0ul, 2ul, new[] { false, true, false, false }, true, 4ul, 0xA4, 2ul, 0xB2, new[] { true, true, true, false },
        TestName = "bits_0_1_and_2_finalize_the_old_current_justified_two_epochs_back")]
    [TestCase(3ul, 1ul, 2ul, new[] { true, true, false, false }, true, 3ul, 0xA3, 2ul, 0xB2, new[] { true, true, true, false },
        TestName = "bits_0_and_1_finalize_the_old_current_justified_one_epoch_back")]
    public void ComputeJustificationAndFinalization_is_what_the_epoch_transition_applies_and_leaves_the_state_alone(
        ulong currentEpoch,
        ulong oldPreviousJustifiedEpoch,
        ulong oldCurrentJustifiedEpoch,
        bool[] oldBits,
        bool currentEpochParticipates,
        ulong expectedJustifiedEpoch,
        byte expectedJustifiedRootFill,
        ulong expectedFinalizedEpoch,
        byte expectedFinalizedRootFill,
        bool[] expectedBits)
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        state.Slot = currentEpoch * SlotsPerEpoch + 5;
        for (ulong epoch = 1; epoch <= currentEpoch; epoch++)
        {
            state.BlockRoots![epoch * SlotsPerEpoch] = Hash((byte)(0xA0 + epoch));
        }

        state.PreviousJustifiedCheckpoint = new Checkpoint { Epoch = oldPreviousJustifiedEpoch, Root = Hash((byte)(0xB0 + oldPreviousJustifiedEpoch)) };
        state.CurrentJustifiedCheckpoint = new Checkpoint { Epoch = oldCurrentJustifiedEpoch, Root = Hash((byte)(0xB0 + oldCurrentJustifiedEpoch)) };
        state.FinalizedCheckpoint = new Checkpoint { Epoch = 0, Root = Hash(0xF0) };
        state.JustificationBits = new BitArray(oldBits);
        byte timelyTarget = (byte)(1 << Presets.TimelyTargetFlagIndex);
        Array.Fill(state.PreviousEpochParticipation!, timelyTarget);
        Array.Fill(state.CurrentEpochParticipation!, currentEpochParticipates ? timelyTarget : (byte)0);
        Hash256 rootBefore = SszRoots.HashTreeRoot(state);

        JustificationAndFinalizationState computed = GloasEpochProcessing.ComputeJustificationAndFinalization(state, new EpochCache());
        Hash256 rootAfterCompute = SszRoots.HashTreeRoot(state);
        GloasEpochProcessing.ProcessJustificationAndFinalization(state, new EpochCache());

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(rootAfterCompute, Is.EqualTo(rootBefore), "computing the pulled-up tip must not touch the post-state");
        Assert.That(computed.CurrentJustifiedCheckpoint.Epoch, Is.EqualTo(expectedJustifiedEpoch));
        Assert.That(computed.CurrentJustifiedCheckpoint.Root, Is.EqualTo(Hash(expectedJustifiedRootFill)));
        Assert.That(computed.PreviousJustifiedCheckpoint.Root, Is.EqualTo(Hash((byte)(0xB0 + oldCurrentJustifiedEpoch))), "the old current checkpoint becomes the previous one");
        Assert.That(computed.FinalizedCheckpoint.Epoch, Is.EqualTo(expectedFinalizedEpoch));
        Assert.That(computed.FinalizedCheckpoint.Root, Is.EqualTo(Hash(expectedFinalizedRootFill)));
        Assert.That(computed.JustificationBits.Cast<bool>(), Is.EqualTo(expectedBits).AsCollection);

        Assert.That(CheckpointRef.From(state.CurrentJustifiedCheckpoint!), Is.EqualTo(CheckpointRef.From(computed.CurrentJustifiedCheckpoint)));
        Assert.That(CheckpointRef.From(state.PreviousJustifiedCheckpoint!), Is.EqualTo(CheckpointRef.From(computed.PreviousJustifiedCheckpoint)));
        Assert.That(CheckpointRef.From(state.FinalizedCheckpoint!), Is.EqualTo(CheckpointRef.From(computed.FinalizedCheckpoint)));
        Assert.That(state.JustificationBits!.Cast<bool>(), Is.EqualTo(expectedBits).AsCollection);
    }

    [TestCase(2048, 32UL, 128UL, 128UL)] // 65,536 ETH / 2^15 is under the 128 ETH floor
    [TestCase(8192, 1001UL, 250UL, 250UL)] // 8,200,192 ETH / 2^15 = 250.25 ETH, floored to a whole increment
    [TestCase(8192, 2048UL, 512UL, 256UL)] // over the 256 ETH activation cap; the exit churn is uncapped
    public void GetActivationChurnLimit_is_the_exit_churn_capped_at_256_eth(int validatorCount, ulong effectiveBalanceEth, ulong expectedExitEth, ulong expectedActivationEth)
    {
        BeaconStateGloas state = StateWithRegistry(validatorCount, effectiveBalanceEth);
        EpochCache cache = new();

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.GetExitChurnLimit(cache), Is.EqualTo(expectedExitEth * Gwei));
        Assert.That(state.GetActivationChurnLimit(cache), Is.EqualTo(expectedActivationEth * Gwei));
    }

    [Test]
    public void ComputeExitEpochAndUpdateChurn_draws_on_the_uncapped_exit_churn()
    {
        BeaconStateGloas state = StateWithRegistry(8192, 2048);
        EpochCache cache = new();
        state.EarliestExitEpoch = 0;
        state.ExitBalanceToConsume = 0;
        Assert.That(state.GetExitChurnLimit(cache), Is.GreaterThan(state.GetActivationChurnLimit(cache)), "fixture bug: the exit churn must exceed the activation cap");

        ulong exitEpoch = state.ComputeExitEpochAndUpdateChurn(400 * Gwei, cache);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(exitEpoch, Is.EqualTo(BeaconStateAccessors.ComputeActivationExitEpoch(state.GetCurrentEpoch())));
        Assert.That(state.ExitBalanceToConsume, Is.EqualTo(112 * Gwei));
    }

    private static BeaconStateGloas StateWithRegistry(int validatorCount, ulong effectiveBalanceEth)
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        Validator[] validators = new Validator[validatorCount];
        for (int i = 0; i < validators.Length; i++)
        {
            validators[i] = CreateActiveValidator(Pubkey((byte)i));
            validators[i].EffectiveBalance = effectiveBalanceEth * Gwei;
        }
        state.Validators = validators;
        return state;
    }

    [Test]
    public void ProcessPendingDeposits_stops_at_the_first_deposit_over_the_activation_churn_and_carries_the_remainder_forward()
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        EpochCache cache = new();
        Assert.That(state.GetActivationChurnLimit(cache), Is.EqualTo(128 * Gwei), "fixture bug: 2048 validators at 32 ETH must sit on the churn floor");
        PendingDeposit first = TopUpDeposit(state, 3, 100 * Gwei, BoundarySlot);
        PendingDeposit second = TopUpDeposit(state, 5, 100 * Gwei, BoundarySlot);
        PendingDeposit third = TopUpDeposit(state, 7, 10 * Gwei, BoundarySlot);
        state.PendingDeposits = [first, second, third];

        GloasEpochProcessing.ProcessPendingDeposits(state, cache);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.Balances![3], Is.EqualTo(132 * Gwei));
            Assert.That(state.Balances[5], Is.EqualTo(32 * Gwei), "the deposit that overflows the churn is not applied");
            Assert.That(state.Balances[7], Is.EqualTo(32 * Gwei), "the queue stops at the first overflow; a later deposit that would fit is not pulled ahead of it");
            Assert.That(state.PendingDeposits, Is.EqualTo(new[] { second, third }).AsCollection);
            Assert.That(state.DepositBalanceToConsume, Is.EqualTo(28 * Gwei), "the churn the stopped deposit left unused carries over");
        }

        GloasEpochProcessing.ProcessPendingDeposits(state, cache);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.Balances![5], Is.EqualTo(132 * Gwei), "the carried-over 28 ETH plus a fresh 128 ETH covers both remaining deposits");
        Assert.That(state.Balances[7], Is.EqualTo(42 * Gwei));
        Assert.That(state.PendingDeposits, Is.Empty);
        Assert.That(state.DepositBalanceToConsume, Is.Zero, "nothing carries over when the queue drains under budget");
    }

    [Test]
    public void ProcessPendingDeposits_postpones_an_exiting_validators_deposit_to_the_tail_without_charging_the_churn()
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        state.Validators![3].ExitEpoch = 5;
        PendingDeposit exiting = TopUpDeposit(state, 3, 100 * Gwei, BoundarySlot);
        PendingDeposit active = TopUpDeposit(state, 5, 100 * Gwei, BoundarySlot);
        PendingDeposit unfinalized = TopUpDeposit(state, 7, 1 * Gwei, BoundarySlot + 1);
        state.PendingDeposits = [exiting, active, unfinalized];

        GloasEpochProcessing.ProcessPendingDeposits(state, new EpochCache());

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.Balances![3], Is.EqualTo(32 * Gwei), "a deposit for an exiting validator waits until it is withdrawable");
        Assert.That(state.Balances[5], Is.EqualTo(132 * Gwei), "the postponed 100 ETH must not count against the 128 ETH churn");
        Assert.That(state.PendingDeposits, Is.EqualTo(new[] { unfinalized, exiting }).AsCollection, "postponed deposits go behind the unprocessed head of the queue");
        Assert.That(state.DepositBalanceToConsume, Is.Zero);
    }

    [TestCase(1ul, true, TestName = "ProcessPendingDeposits_credits_a_withdrawn_validators_deposit_outside_the_churn")]
    [TestCase(0ul, false, TestName = "ProcessPendingDeposits_postpones_the_deposit_of_a_validator_withdrawable_at_the_next_epoch")]
    public void ProcessPendingDeposits_credits_a_withdrawn_validators_deposit_outside_the_churn(ulong epochsBeforeNextEpoch, bool withdrawn)
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        state.Validators![3].ExitEpoch = 0;
        state.Validators[3].WithdrawableEpoch = state.GetCurrentEpoch() + 1 - epochsBeforeNextEpoch;
        PendingDeposit exited = TopUpDeposit(state, 3, 100 * Gwei, BoundarySlot);
        PendingDeposit active = TopUpDeposit(state, 5, 100 * Gwei, BoundarySlot);
        state.PendingDeposits = [exited, active];

        GloasEpochProcessing.ProcessPendingDeposits(state, new EpochCache());

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.Balances![3], Is.EqualTo((withdrawn ? 132UL : 32UL) * Gwei), "credited for withdrawal rather than queued behind the churn");
        Assert.That(state.Balances[5], Is.EqualTo(132 * Gwei), "200 ETH exceeds the churn, so the exited validator's deposit must not have been charged");
        Assert.That(state.PendingDeposits, withdrawn ? Is.Empty : Is.EqualTo(new[] { exited }).AsCollection);
        Assert.That(state.DepositBalanceToConsume, Is.Zero);
    }

    [Test]
    public void ProcessPendingDeposits_applies_deposits_up_to_the_finalized_slot_and_leaves_newer_ones_queued()
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        Assert.That(BeaconStateAccessors.ComputeStartSlotAtEpoch(state.FinalizedCheckpoint!.Epoch), Is.EqualTo(BoundarySlot), "fixture bug: the boundary slot must be exactly the finalized slot");
        PendingDeposit finalized = TopUpDeposit(state, 3, 1 * Gwei, BoundarySlot);
        PendingDeposit unfinalized = TopUpDeposit(state, 5, 1 * Gwei, BoundarySlot + 1);
        state.PendingDeposits = [finalized, unfinalized];

        GloasEpochProcessing.ProcessPendingDeposits(state, new EpochCache());

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.Balances![3], Is.EqualTo(33 * Gwei), "a deposit at the finalized slot itself is processable");
        Assert.That(state.Balances[5], Is.EqualTo(32 * Gwei));
        Assert.That(state.PendingDeposits, Is.EqualTo(new[] { unfinalized }).AsCollection);
        Assert.That(state.DepositBalanceToConsume, Is.Zero, "waiting on finality is not a churn stop");
    }

    [Test]
    public void ProcessPendingDeposits_applies_at_most_MaxPendingDepositsPerEpoch_deposits()
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        state.PendingDeposits = [.. Enumerable.Range(0, Presets.MaxPendingDepositsPerEpoch + 1).Select(_ => TopUpDeposit(state, 3, 1 * Gwei, BoundarySlot))];
        PendingDeposit last = state.PendingDeposits[^1];

        GloasEpochProcessing.ProcessPendingDeposits(state, new EpochCache());

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.Balances![3], Is.EqualTo((32 + (ulong)Presets.MaxPendingDepositsPerEpoch) * Gwei));
        Assert.That(state.PendingDeposits, Has.Length.EqualTo(1));
        Assert.That(state.PendingDeposits![0], Is.SameAs(last));
        Assert.That(state.DepositBalanceToConsume, Is.Zero, "the count bound is not a churn stop, so nothing carries over");
    }

    [Test]
    public void ProcessPendingDeposits_admits_a_new_pubkey_only_with_a_valid_deposit_signature([Values] bool explicitSpec, [Values] bool throughEpoch)
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        byte[] genesisVersion = explicitSpec ? Bytes.FromHexString("0x10761968") : BeaconChainSpec.Mainnet.GenesisForkVersion;
        EpochCache cache = new();
        if (explicitSpec)
            state.GenesisValidatorsRoot = new Hash256(Enumerable.Repeat((byte)0xAB, 32).ToArray());
        BeaconChainSpec spec = UpgradeEpochSpec() with
        {
            GenesisValidatorsRoot = state.GenesisValidatorsRoot!,
            Forks = [new(genesisVersion, 0), .. BeaconChainSpec.Mainnet.Forks[1..]],
        };
        int registrySize = state.Validators!.Length;
        PendingDeposit signed = NewValidatorDeposit(keyIndex: 300, 32 * Gwei, BoundarySlot, genesisForkVersion: genesisVersion);
        PendingDeposit forged = NewValidatorDeposit(keyIndex: 301, 32 * Gwei, BoundarySlot, signerKeyIndex: 302, genesisForkVersion: genesisVersion);
        state.PendingDeposits = [signed, forged, signed];

        if (throughEpoch)
        {
            SignedBeaconBlockGloas block = Nethermind.BeaconChain.Test.Types.SignedBeaconBlockBuilders.CreateMinimalGloasBlock(2 * SlotsPerEpoch);
            block.Message!.ProposerIndex = state.ProposerLookahead![(int)SlotsPerEpoch];
            Assert.That(() => ForkedStateTransition.Apply(new ForkedBeaconState.OfGloas(state), new ForkedSignedBeaconBlock.OfGloas(block), cache,
                    new Nethermind.BeaconChain.Crypto.PubkeyCache(), new AcceptingNotifier(), spec, validateResult: false, verifySignatures: false),
                Throws.TypeOf<BeaconStateException>().With.Message.Contains("does not match latest header root"));
        }
        else
        {
            if (explicitSpec) cache.SigningSpec = spec;
            GloasEpochProcessing.ProcessPendingDeposits(state, cache);
        }

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.Validators, Has.Length.EqualTo(registrySize + 1), "the forged deposit is consumed without adding a validator");
        Assert.That(state.Validators![^1].Pubkey, Is.EqualTo(signed.Pubkey));
        Assert.That(state.Validators[^1].EffectiveBalance, Is.EqualTo(32 * Gwei));
        Assert.That(state.Balances, Has.Length.EqualTo(registrySize + 1));
        Assert.That(state.Balances![^1], Is.EqualTo(64 * Gwei), "the later deposit tops up the newly staged validator without changing its initial effective balance");
        Assert.That(state.PendingDeposits, Is.Empty);
    }

    private static BuilderPendingPayment Payment(ulong weight, ulong amount, byte feeRecipientFill) => new()
    {
        Weight = weight,
        Withdrawal = new BuilderPendingWithdrawal { Amount = amount, BuilderIndex = 0, FeeRecipient = new Core.Address(BuilderWithdrawalCredentials(feeRecipientFill).Bytes[12..]) },
        ProposerIndex = 0,
    };
}
