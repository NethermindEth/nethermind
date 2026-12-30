// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.ValidatorApi;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.BeaconChain.ValidatorClient;
using Nethermind.BeaconChain.ValidatorClient.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorClient.AttesterDuties;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.Extensions;
using static Nethermind.BeaconChain.Test.Api.BeaconApiTestHost;

namespace Nethermind.BeaconChain.Test.ValidatorClient;

// Exact process-wide metric deltas require fixture isolation.
[NonParallelizable]
public class AttesterDutyRunnerTests
{
    private static readonly BeaconChainSpec Spec = BeaconChainSpec.Mainnet;
    private static readonly ulong Epoch = Spec.FuluForkEpoch + 10;
    /// <summary>The last slot of <see cref="Epoch"/>.</summary>
    private static readonly ulong LastSlot = (Epoch + 1) * Spec.SlotsPerEpoch - 1;
    private static readonly ulong FailingSlot = LastSlot - 5;
    private static readonly long AttestationDueMs = (long)Spec.GetSlotComponentMilliseconds(GloasTiming.AttestationDueBps);
    private static readonly long AggregateDueMs = (long)Spec.GetSlotComponentMilliseconds(GloasTiming.AggregateDueBps);

    /// <summary>The length of every committee the harness serves, of which <c>is_aggregator</c> selects one member in eight.</summary>
    private const int CommitteeLength = 128;
    private static readonly TimeSpan RunBound = TimeSpan.FromSeconds(30);

    [Test]
    public async Task Attests_every_duty_once_at_a_third_of_its_slot_across_an_epoch_boundary()
    {
        // Validators 1 and 2 attest in the epoch's last slot and 1 again in the next epoch's first slot; 3 enters the registry by then.
        Harness harness = new(Spec, [(1, LastSlot), (2, LastSlot), (1, LastSlot + 1), (3, LastSlot + 2)]);
        int lookups = 0;
        harness.Node.Configure().GetValidators(default!, default).ReturnsForAnyArgs(call => ++lookups == 1
            ? throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, "The head state is not captured yet.")
            : new ValueTask<IReadOnlyList<ValidatorSummary>>(Registered(call.ArgAt<IReadOnlyList<BlsPublicKey>>(0), lookups == 2 ? 2UL : 3UL)));
        // Validator 1 cannot sign before validator 2 is asked, so a sequential signer loop never finishes.
        TaskCompletionSource<BlsSignature> firstSignature = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Signer.Configure().SignAttestation(Key(1), Arg.Is<AttestationData>(data => data.Target!.Epoch == Epoch), Arg.Any<CancellationToken>()).Returns(new ValueTask<BlsSignature>(firstSignature.Task));
        harness.Signer.Configure().SignAttestation(Key(2), Arg.Any<AttestationData>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            firstSignature.SetResult(SignatureOf(1));
            return new ValueTask<BlsSignature>(SignatureOf(2));
        });
        ulong submittedBefore = Metrics.BeaconChainValidatorAttestationsSubmitted;

        await harness.RunFrom(LastSlot - 1, until: LastSlot + 3);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Submitted, Is.EqualTo(new[]
        {
            new[] { Attestation(LastSlot, 1), Attestation(LastSlot, 2) },
            [Attestation(LastSlot + 1, 1)],
            [Attestation(LastSlot + 2, 3)],
        }));
        Assert.That(harness.Produced, Is.EqualTo(new[] { LastSlot, LastSlot + 1, LastSlot + 2 }.Select(static slot => (slot, 0UL, SlotStartMs(slot) + AttestationDueMs))));
        Assert.That(lookups, Is.EqualTo(3), "a refused lookup is retried next slot, and a key not yet registered is looked up again next epoch");
        Assert.That(harness.AskedBeyondNextEpoch, Is.False, "the node refuses duties after the epoch following the wall clock's");
        Assert.That(Metrics.BeaconChainValidatorAttestationsSubmitted - submittedBefore, Is.EqualTo(4UL));
    }

    /// <param name="firstSigningFails">Whether validator 1's first request fails in transit, when the signer may still have signed it.</param>
    [Test]
    public async Task A_reorg_that_moves_duties_within_their_epoch_is_followed_without_signing_a_target_twice([Values] bool firstSigningFails)
    {
        Harness harness = new(Spec, [(1, FailingSlot), (2, FailingSlot + 2)]);
        // The duties move while the next slot waits for its attestation deadline.
        harness.AfterDelay = () =>
        {
            if (harness.Clock.CurrentSlot == FailingSlot) return;
            harness.Duties = [(1, FailingSlot + 1), (2, FailingSlot + 1)];
            harness.DependentRoot = FilledHash(0x02);
        };
        if (firstSigningFails)
            harness.Signer.Configure().SignAttestation(Key(1), Arg.Any<AttestationData>(), Arg.Any<CancellationToken>()).Throws(new ValidatorSignerException("timed out", refused: false, innerException: null));
        long alreadySignedBefore = Skipped("AlreadySigned");

        await harness.RunFrom(FailingSlot, until: FailingSlot + 3);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Submitted, Is.EqualTo(firstSigningFails
            ? new[] { new[] { Attestation(FailingSlot + 1, 2) } }
            : [[Attestation(FailingSlot, 1)], [Attestation(FailingSlot + 1, 2)]]));
        Assert.That(harness.Signer.ReceivedCalls().Count(static call => call.GetMethodInfo().Name == nameof(IValidatorSigner.SignAttestation)), Is.EqualTo(2));
        Assert.That(Skipped("AlreadySigned") - alreadySignedBefore, Is.EqualTo(1));
    }

    [Test]
    public async Task A_slot_that_passes_while_preparing_is_skipped_as_late_and_the_runner_resumes_at_the_current_slot()
    {
        Harness harness = new(Spec, [(1, FailingSlot), (2, FailingSlot + 1), (3, FailingSlot + 2)]);
        int dutyFetches = 0;
        harness.Node.When(static node => node.GetAttesterDuties(Arg.Any<ulong>(), Arg.Any<IReadOnlyList<ulong>>(), Arg.Any<CancellationToken>()))
            .Do(_ => { if (++dutyFetches == 1) harness.Time.Add(TimeSpan.FromSeconds(2 * Spec.SecondsPerSlot)); });
        long lateBefore = Skipped("Late");

        await harness.RunFrom(FailingSlot, until: FailingSlot + 3);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Submitted, Is.EqualTo(new[] { new[] { Attestation(FailingSlot + 2, 3) } }));
        Assert.That(harness.Produced.Select(static produced => produced.Slot), Is.EqualTo(new[] { FailingSlot + 2 }));
        Assert.That(Skipped("Late") - lateBefore, Is.EqualTo(1));
    }

    [Test]
    public async Task Submits_in_bounded_calls_retrying_a_busy_node_and_counts_each_lost_duty_under_one_reason()
    {
        Harness harness = new(Spec, [(1, FailingSlot), (2, FailingSlot), (3, FailingSlot)]) { MaxAttestationsPerSubmission = 1 };
        harness.Signer.Configure().SignAttestation(Key(3), Arg.Any<AttestationData>(), Arg.Any<CancellationToken>()).Throws(new ValidatorSignerException("slashable", refused: true, innerException: null));
        List<int> submissionSizes = [];
        harness.Node.When(static node => node.SubmitAttestations(Arg.Any<IReadOnlyList<SingleAttestation>>(), Arg.Any<CancellationToken>())).Do(call =>
        {
            submissionSizes.Add(call.ArgAt<IReadOnlyList<SingleAttestation>>(0).Count);
            if (submissionSizes.Count == 1) throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, "The node is already verifying an attestation submission. Retry later.");
        });
        harness.Node.Configure().SubmitAttestations(Arg.Is<IReadOnlyList<SingleAttestation>>(static batch => batch[0].AttesterIndex == 2), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("a bug"));
        (long notReadyBefore, long signerRefusedBefore, long failedBefore, ulong submittedBefore) = (Skipped("NotReady"), Skipped("SignerRefused"), Skipped("Failed"), Metrics.BeaconChainValidatorAttestationsSubmitted);

        await harness.RunFrom(FailingSlot, until: FailingSlot + 1);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(submissionSizes, Is.EqualTo(new[] { 1, 1, 1 }));
        Assert.That(harness.Submitted, Is.EqualTo(new[] { new[] { Attestation(FailingSlot, 1) } }));
        Assert.That(Skipped("NotReady") - notReadyBefore, Is.Zero);
        Assert.That(Skipped("SignerRefused") - signerRefusedBefore, Is.EqualTo(1));
        Assert.That(Skipped("Failed") - failedBefore, Is.EqualTo(1));
        Assert.That(Metrics.BeaconChainValidatorAttestationsSubmitted - submittedBefore, Is.EqualTo(1UL));
    }

    [Test]
    public async Task A_duty_whose_index_now_holds_another_key_is_skipped_and_the_key_looked_up_again()
    {
        Harness harness = new(Spec, [(1, FailingSlot), (2, FailingSlot)]) { KeyAt = static index => index == 2 ? FilledPubkey(0xee) : Key(index) };
        List<BlsPublicKey[]> lookedUp = [];
        harness.Node.When(static node => node.GetValidators(Arg.Any<IReadOnlyList<BlsPublicKey>>(), Arg.Any<CancellationToken>()))
            .Do(call => lookedUp.Add([.. call.ArgAt<IReadOnlyList<BlsPublicKey>>(0)]));
        long reassignedBefore = Skipped("IndexReassigned");

        await harness.RunFrom(FailingSlot, until: FailingSlot + 2);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Submitted, Is.EqualTo(new[] { new[] { Attestation(FailingSlot, 1) } }));
        Assert.That(lookedUp, Is.EqualTo(new[] { new[] { Key(1), Key(2), Key(3) }, [Key(2)] }));
        Assert.That(Skipped("IndexReassigned") - reassignedBefore, Is.EqualTo(1));
        Assert.That(harness.Signer.ReceivedCalls().Count(static call => call.GetMethodInfo().Name == nameof(IValidatorSigner.SignAttestation)), Is.EqualTo(1));
    }

    [Test]
    public async Task A_key_not_yet_scheduled_for_activation_is_looked_up_each_epoch_until_its_index_is_final()
    {
        // Key 2 is pending at index 2, which never has a duty; a re-org moves it to index 4, where it is then scheduled.
        Harness harness = new(Spec, [(4, LastSlot + 1)]) { KeyAt = static index => index == 4 ? Key(2) : Key(index) };
        List<BlsPublicKey[]> lookedUp = [];
        harness.Node.Configure().GetValidators(default!, default).ReturnsForAnyArgs(call =>
        {
            lookedUp.Add([.. call.ArgAt<IReadOnlyList<BlsPublicKey>>(0)]);
            return new ValueTask<IReadOnlyList<ValidatorSummary>>(lookedUp.Count == 1
                ? [.. Registered(lookedUp[0], 3).Select(static validator => validator.ValidatorIndex == 2 ? validator with { ActivationEpoch = Presets.FarFutureEpoch } : validator)]
                : [new ValidatorSummary(Key(2), 4, Epoch + 1, Presets.FarFutureEpoch, Slashed: false)]);
        });

        await harness.RunFrom(LastSlot, until: LastSlot + Spec.SlotsPerEpoch + 2);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Submitted, Is.EqualTo(new[] { new[] { (LastSlot + 1, 4UL, 4UL, SignatureOf(2)) } }));
        Assert.That(lookedUp, Is.EqualTo(new[] { new[] { Key(1), Key(2), Key(3) }, [Key(2)] }));
        await harness.Node.DidNotReceive().GetAttesterDuties(Arg.Any<ulong>(), Arg.Is<IReadOnlyList<ulong>>(static indices => indices.Contains(2UL)), Arg.Any<CancellationToken>());
    }

    private static IEnumerable<TestCaseData> FailedDuties()
    {
        yield return Failure("Syncing", static harness => harness.Node.Configure().GetSyncingStatus(default).ReturnsForAnyArgs(_ => Status(syncing: harness.Clock.CurrentSlot == FailingSlot, optimistic: false)));
        yield return Failure("Optimistic", static harness => harness.Node.Configure().GetSyncingStatus(default).ReturnsForAnyArgs(_ => Status(syncing: false, optimistic: harness.Clock.CurrentSlot == FailingSlot)));
        yield return Failure("NotReady", static harness => harness.Node.Configure().ProduceAttestationData(FailingSlot, Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Throws(new BeaconNodeApiException(BeaconNodeApiError.NotReady, "syncing")));
        yield return Failure("NotSupported", static harness => harness.Node.Configure().ProduceAttestationData(FailingSlot, Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Throws(new BeaconNodeApiException(BeaconNodeApiError.NotSupported, "Gloas")));
        yield return Failure("Failed", static harness => harness.Node.Configure().ProduceAttestationData(FailingSlot, Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("a bug")));
        yield return Failure("SignerRefused", static harness => harness.Signer.Configure().SignAttestation(Key(1), Arg.Any<AttestationData>(), Arg.Any<CancellationToken>()).Throws(new ValidatorSignerException("slashable", refused: true, innerException: null)));
        yield return Failure("SignerUnreachable", static harness => harness.Signer.Configure().SignAttestation(Key(1), Arg.Any<AttestationData>(), Arg.Any<CancellationToken>()).Throws(new ValidatorSignerException("timed out", refused: false, innerException: null)));
        // An exception the signer client does not wrap, such as for a response charset it cannot decode.
        yield return Failure("SignerFailed", static harness => harness.Signer.Configure().SignAttestation(Key(1), Arg.Any<AttestationData>(), Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("The character set provided in ContentType is invalid.")));
        yield return Failure("RefusedOnSubmit", static harness => harness.Node.Configure().SubmitAttestations(Arg.Is<IReadOnlyList<SingleAttestation>>(batch => batch[0].Data!.Slot == FailingSlot), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IReadOnlyList<SubmissionFailure>>([new SubmissionFailure(0, "The signature is invalid.")])));

        static TestCaseData Failure(string reason, Action<Harness> arrange) => new TestCaseData(reason, arrange).SetName($"Skipped as {reason}");
    }

    [TestCaseSource(nameof(FailedDuties))]
    public async Task A_failed_duty_is_skipped_with_its_reason_and_the_next_slot_still_attests(string reason, Action<Harness> arrange)
    {
        Harness harness = new(Spec, [(1, FailingSlot), (2, FailingSlot + 1)]);
        arrange(harness);
        (long skippedBefore, ulong signerFailuresBefore, ulong submittedBefore) = (Skipped(reason), Metrics.BeaconChainValidatorSignerFailures, Metrics.BeaconChainValidatorAttestationsSubmitted);

        await harness.RunFrom(FailingSlot, until: FailingSlot + 2);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Submitted[^1], Is.EqualTo(new[] { Attestation(FailingSlot + 1, 2) }));
        Assert.That(Skipped(reason) - skippedBefore, Is.EqualTo(1));
        Assert.That(Metrics.BeaconChainValidatorSignerFailures - signerFailuresBefore, Is.EqualTo(reason.StartsWith("Signer", StringComparison.Ordinal) ? 1UL : 0UL));
        Assert.That(Metrics.BeaconChainValidatorAttestationsSubmitted - submittedBefore, Is.EqualTo(1UL));
    }

    [Test]
    public async Task Aggregates_two_thirds_into_the_slot_for_the_validators_their_selection_proof_selects_after_telling_the_node_ahead()
    {
        // Validators 1 and 2 attest in the epoch's last slot in committees 1 and 2; only validator 1's selection proof selects it.
        Harness harness = new(Spec, [(1, LastSlot), (2, LastSlot)]);
        harness.Signer.Configure().SignAggregationSlot(Key(1), LastSlot, Arg.Any<CancellationToken>()).Returns(new ValueTask<BlsSignature>(SelectionProof(aggregates: true)));
        ulong submittedBefore = Metrics.BeaconChainValidatorAggregatesSubmitted;

        await harness.RunFrom(LastSlot - 1, until: LastSlot + 1);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Subscriptions, Is.EqualTo(new[]
        {
            new[] { new BeaconCommitteeSubscription(1, 1, 64, LastSlot, IsAggregator: true), new BeaconCommitteeSubscription(2, 2, 64, LastSlot, IsAggregator: false) },
        }), "every duty is subscribed once, a slot ahead, with whether it aggregates");
        Assert.That(harness.AggregatesAsked, Is.EqualTo(new[] { (LastSlot, SszRoots.HashTreeRoot(Harness.DataOf(Spec, LastSlot)), 1UL, SlotStartMs(LastSlot) + AggregateDueMs) }));
        Assert.That(harness.SubmittedAggregates, Is.EqualTo(new[] { new[] { Aggregate(LastSlot, 1) } }));
        Assert.That(Metrics.BeaconChainValidatorAggregatesSubmitted - submittedBefore, Is.EqualTo(1UL));
    }

    [Test]
    public async Task A_refused_subscription_is_sent_again_next_slot_without_signing_the_selection_proofs_again()
    {
        Harness harness = new(Spec, [(1, LastSlot), (2, LastSlot)]);
        harness.Signer.Configure().SignAggregationSlot(Key(1), LastSlot, Arg.Any<CancellationToken>()).Returns(new ValueTask<BlsSignature>(SelectionProof(aggregates: true)));
        harness.Node.Configure().SubscribeToBeaconCommittees(default!, default).ReturnsForAnyArgs(call =>
        {
            harness.Subscriptions.Add([.. call.ArgAt<IReadOnlyList<BeaconCommitteeSubscription>>(0)]);
            return harness.Subscriptions.Count == 1 ? throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, "busy") : ValueTask.CompletedTask;
        });

        await harness.RunFrom(LastSlot - 2, until: LastSlot + 1);

        BeaconCommitteeSubscription[] subscriptions = [new(1, 1, 64, LastSlot, IsAggregator: true), new(2, 2, 64, LastSlot, IsAggregator: false)];
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Subscriptions, Is.EqualTo(new[] { subscriptions, subscriptions }));
        Assert.That(harness.Signer.ReceivedCalls().Count(static call => call.GetMethodInfo().Name == nameof(IValidatorSigner.SignAggregationSlot)), Is.EqualTo(2), "a selection proof never changes");
        Assert.That(harness.SubmittedAggregates, Is.EqualTo(new[] { new[] { Aggregate(LastSlot, 1) } }));
    }

    [Test]
    public async Task A_selection_proof_the_signer_fails_to_give_is_asked_again_next_slot_and_the_other_duties_go_on()
    {
        Harness harness = new(Spec, [(1, LastSlot), (2, LastSlot)]);
        int selectionProofsAsked = 0;
        harness.Signer.Configure().SignAggregationSlot(Key(1), LastSlot, Arg.Any<CancellationToken>()).Returns(_ => ++selectionProofsAsked == 1
            ? throw new InvalidOperationException("The character set provided in ContentType is invalid.")
            : new ValueTask<BlsSignature>(SelectionProof(aggregates: true)));

        await harness.RunFrom(LastSlot - 2, until: LastSlot + 1);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Subscriptions, Is.EqualTo(new[]
        {
            new[] { new BeaconCommitteeSubscription(2, 2, 64, LastSlot, IsAggregator: false) },
            new[] { new BeaconCommitteeSubscription(1, 1, 64, LastSlot, IsAggregator: true) },
        }), "the duty whose selection proof failed is subscribed a slot later");
        Assert.That(harness.Submitted[^1], Is.EqualTo(new[] { Attestation(LastSlot, 1), Attestation(LastSlot, 2) }));
        Assert.That(harness.SubmittedAggregates, Is.EqualTo(new[] { new[] { Aggregate(LastSlot, 1) } }));
    }

    private static IEnumerable<TestCaseData> FailedAggregations()
    {
        yield return Failure("NotFound", static harness => harness.Node.Configure().GetAggregateAttestation(FailingSlot, Arg.Any<Hash256>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Throws(new BeaconNodeApiException(BeaconNodeApiError.NotFound, "no attestation held")));
        yield return Failure("Failed", static harness => harness.Node.Configure().GetAggregateAttestation(FailingSlot, Arg.Any<Hash256>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("a bug")));
        yield return Failure("NoAttestationData", static harness => harness.Node.Configure().ProduceAttestationData(FailingSlot, Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Throws(new BeaconNodeApiException(BeaconNodeApiError.NotReady, "syncing")));
        yield return Failure("SignerUnreachable", static harness => harness.Signer.Configure().SignAggregateAndProof(Key(1), Arg.Any<AggregateAndProof>(), Arg.Any<CancellationToken>())
            .Throws(new ValidatorSignerException("timed out", refused: false, innerException: null)));
        yield return Failure("NotSubscribed", static harness => harness.Node.Configure().SubscribeToBeaconCommittees(Arg.Is<IReadOnlyList<BeaconCommitteeSubscription>>(batch => batch.Any(static subscription => subscription.Slot == FailingSlot)), Arg.Any<CancellationToken>())
            .Throws(new BeaconNodeApiException(BeaconNodeApiError.NotReady, "busy")));
        yield return Failure("RefusedOnSubmit", static harness => harness.Node.Configure().SubmitAggregateAndProofs(Arg.Is<IReadOnlyList<SignedAggregateAndProof>>(batch => batch[0].Message!.AggregatorIndex == 1), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IReadOnlyList<SubmissionFailure>>([new SubmissionFailure(0, "The aggregate fails a beacon_aggregate_and_proof gossip rule.")])));

        static TestCaseData Failure(string reason, Action<Harness> arrange) => new TestCaseData(reason, arrange).SetName($"Aggregation skipped as {reason}");
    }

    [TestCaseSource(nameof(FailedAggregations))]
    public async Task A_failed_aggregation_is_skipped_with_its_reason_and_the_next_slot_still_aggregates(string reason, Action<Harness> arrange)
    {
        Harness harness = new(Spec, [(1, FailingSlot), (2, FailingSlot + 1)]);
        harness.Signer.Configure().SignAggregationSlot(default, default, default).ReturnsForAnyArgs(new ValueTask<BlsSignature>(SelectionProof(aggregates: true)));
        arrange(harness);
        (long skippedBefore, ulong submittedBefore) = (SkippedAggregations(reason), Metrics.BeaconChainValidatorAggregatesSubmitted);

        await harness.RunFrom(FailingSlot, until: FailingSlot + 2);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.SubmittedAggregates[^1], Is.EqualTo(new[] { Aggregate(FailingSlot + 1, 2) }));
        Assert.That(SkippedAggregations(reason) - skippedBefore, Is.EqualTo(1));
        Assert.That(Metrics.BeaconChainValidatorAggregatesSubmitted - submittedBefore, Is.EqualTo(1UL));
    }

    [Test]
    public async Task Duties_go_on_through_the_Gloas_fork_and_move_to_its_deadlines()
    {
        Harness harness = new(Spec with { GloasForkEpoch = Epoch + 1 }, [(1, LastSlot), (1, LastSlot + 1)]);
        harness.Signer.Configure().SignAggregationSlot(default, default, default).ReturnsForAnyArgs(new ValueTask<BlsSignature>(SelectionProof(aggregates: true)));

        await harness.RunFrom(LastSlot, until: LastSlot + 2);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Submitted, Is.EqualTo(new[] { new[] { Attestation(LastSlot, 1) }, [Attestation(LastSlot + 1, 1)] }));
        Assert.That(harness.Produced.Select(static produced => produced.AtMs), Is.EqualTo(new[] { SlotStartMs(LastSlot) + AttestationDueMs, SlotStartMs(LastSlot + 1) + 3000 }), "gloas/validator.md: attestations are due a quarter into the slot");
        Assert.That(harness.AggregatesAsked.Select(static asked => asked.AtMs), Is.EqualTo(new[] { SlotStartMs(LastSlot) + AggregateDueMs, SlotStartMs(LastSlot + 1) + 6000 }), "gloas/validator.md: aggregates are due half into the slot");
    }

    [Test]
    public async Task Stops_promptly_when_the_driver_stands_down_or_the_node_shuts_down([Values] bool driverStandsDown)
    {
        Harness harness = new(Spec, [(1, FailingSlot)]);
        harness.Time.Set(DateTimeOffset.FromUnixTimeMilliseconds(SlotStartMs(FailingSlot)).UtcDateTime);
        using CancellationTokenSource driverStopping = new();
        using AttesterDutyRunner runner = harness.Runner(static (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken));

        Task run = runner.Start(driverStopping.Token);
        if (driverStandsDown) await driverStopping.CancelAsync();
        else await runner.StopAsync();

        Assert.That(async () => await run.WaitAsync(RunBound), Throws.Nothing);
        await harness.Node.DidNotReceiveWithAnyArgs().ProduceAttestationData(default, default, default);
    }

    private static long SlotStartMs(ulong slot) => (long)(Spec.GenesisTime + slot * Spec.SecondsPerSlot) * 1000;

    /// <summary>The key of the validator at registry index <paramref name="index"/>.</summary>
    private static BlsPublicKey Key(ulong index) => FilledPubkey((byte)(0xa0 + index));

    private static BlsSignature SignatureOf(ulong index) => FilledSignature((byte)(0xb0 + index));

    /// <summary>What validator <paramref name="index"/> submits for <paramref name="slot"/>; its committee index is its validator index.</summary>
    private static (ulong Slot, ulong Validator, ulong Committee, BlsSignature Signature) Attestation(ulong slot, ulong index) => (slot, index, index, SignatureOf(index));

    private static long Skipped(string reason) => Metrics.BeaconChainValidatorAttestationsSkipped.GetValueOrDefault(new StringLabel(reason));

    private static long SkippedAggregations(string reason) => Metrics.BeaconChainValidatorAggregationsSkipped.GetValueOrDefault(new StringLabel(reason));

    /// <summary>A selection proof that <c>is_aggregator</c> does or does not select in a committee of <see cref="CommitteeLength"/>.</summary>
    private static BlsSignature SelectionProof(bool aggregates) =>
        Enumerable.Range(0, 256).Select(static fill => FilledSignature((byte)fill)).First(proof => BeaconStateAccessors.IsAggregator(CommitteeLength, proof) == aggregates);

    private static BlsSignature AggregateSignatureOf(ulong index) => FilledSignature((byte)(0xc0 + index));

    /// <summary>What aggregator <paramref name="index"/> submits for <paramref name="slot"/>: the node's aggregate of its committee, signed.</summary>
    private static (ulong Aggregator, ulong Slot, ulong Committee, BlsSignature SelectionProof, BlsSignature Signature) Aggregate(ulong slot, ulong index) =>
        (index, slot, index, SelectionProof(aggregates: true), AggregateSignatureOf(index));

    private static ValueTask<SyncingStatus> Status(bool syncing, bool optimistic) => new(new SyncingStatus(0, syncing ? 64UL : 0UL, syncing, optimistic, ExecutionLayerOffline: false));

    /// <returns>The entries of <paramref name="keys"/> among validators 1 to <paramref name="registeredCount"/>.</returns>
    private static IReadOnlyList<ValidatorSummary> Registered(IReadOnlyList<BlsPublicKey> keys, ulong registeredCount)
    {
        List<ValidatorSummary> found = [];
        for (ulong index = 1; index <= registeredCount; index++)
        {
            if (keys.Contains(Key(index))) found.Add(new ValidatorSummary(Key(index), index, 0, Presets.FarFutureEpoch, Slashed: false));
        }

        return found;
    }

    /// <summary>A node and signer that serve <see cref="Duties"/> to validators 1 to 3, on a clock that only moves when the runner waits.</summary>
    public sealed class Harness
    {
        private readonly BeaconChainSpec _spec;
        private long _endMs;

        public Harness(BeaconChainSpec spec, (ulong Validator, ulong Slot)[] duties)
        {
            _spec = spec;
            Duties = duties;
            Clock = new SlotClock(spec, Time);
            Node.GetSyncingStatus(default).ReturnsForAnyArgs(Status(syncing: false, optimistic: false));
            Node.GetValidators(default!, default).ReturnsForAnyArgs(call => new ValueTask<IReadOnlyList<ValidatorSummary>>(Registered(call.ArgAt<IReadOnlyList<BlsPublicKey>>(0), 3)));
            Node.GetAttesterDuties(default, default!, default).ReturnsForAnyArgs(call =>
            {
                AskedBeyondNextEpoch |= call.ArgAt<ulong>(0) > Clock.CurrentEpoch + 1;
                return new ValueTask<DutiesResult<AttesterDuty>>(DutiesOf(call.ArgAt<ulong>(0), call.ArgAt<IReadOnlyList<ulong>>(1)));
            });
            Node.ProduceAttestationData(default, default, default).ReturnsForAnyArgs(call =>
            {
                ulong slot = call.ArgAt<ulong>(0);
                Produced.Add((slot, call.ArgAt<ulong>(1), Time.UtcNowOffset.ToUnixTimeMilliseconds()));
                return new ValueTask<AttestationData>(DataOf(spec, slot));
            });
            Node.SubmitAttestations(default!, default).ReturnsForAnyArgs(call =>
            {
                Submitted.Add([.. call.ArgAt<IReadOnlyList<SingleAttestation>>(0).Select(static attestation => (attestation.Data!.Slot, attestation.AttesterIndex, attestation.CommitteeIndex, attestation.Signature))]);
                return new ValueTask<IReadOnlyList<SubmissionFailure>>([]);
            });
            Signer.SignAttestation(default, default!, default).ReturnsForAnyArgs(call => new ValueTask<BlsSignature>(SignatureOf(call.ArgAt<BlsPublicKey>(0).Bytes[0] - 0xa0UL)));
            Signer.SignAggregationSlot(default, default, default).ReturnsForAnyArgs(new ValueTask<BlsSignature>(SelectionProof(aggregates: false)));
            Signer.SignAggregateAndProof(default, default!, default).ReturnsForAnyArgs(call => new ValueTask<BlsSignature>(AggregateSignatureOf(call.ArgAt<AggregateAndProof>(1).AggregatorIndex)));
            Node.SubscribeToBeaconCommittees(default!, default).ReturnsForAnyArgs(call =>
            {
                Subscriptions.Add([.. call.ArgAt<IReadOnlyList<BeaconCommitteeSubscription>>(0)]);
                return ValueTask.CompletedTask;
            });
            Node.GetAggregateAttestation(default, default!, default, default).ReturnsForAnyArgs(call =>
            {
                (ulong slot, Hash256 dataRoot, ulong committeeIndex) = (call.ArgAt<ulong>(0), call.ArgAt<Hash256>(1), call.ArgAt<ulong>(2));
                AggregatesAsked.Add((slot, dataRoot, committeeIndex, Time.UtcNowOffset.ToUnixTimeMilliseconds()));
                return new ValueTask<Attestation>(new Attestation { Data = DataOf(spec, slot), CommitteeBits = new BitArray(Presets.MaxCommitteesPerSlot) { [(int)committeeIndex] = true } });
            });
            Node.SubmitAggregateAndProofs(default!, default).ReturnsForAnyArgs(call =>
            {
                SubmittedAggregates.Add([.. call.ArgAt<IReadOnlyList<SignedAggregateAndProof>>(0).Select(static signed => (signed.Message!.AggregatorIndex, signed.Message.Aggregate!.Data!.Slot,
                    (ulong)signed.Message.Aggregate.CommitteeBits!.Cast<bool>().ToList().IndexOf(true), signed.Message.SelectionProof, signed.Signature))]);
                return new ValueTask<IReadOnlyList<SubmissionFailure>>([]);
            });
        }

        public ManualTimestamper Time { get; } = new();
        public SlotClock Clock { get; }
        public IValidatorApis Node { get; } = Substitute.For<IValidatorApis>();
        public IValidatorSigner Signer { get; } = Substitute.For<IValidatorSigner>();
        public (ulong Validator, ulong Slot)[] Duties { get; set; }
        public Hash256 DependentRoot { get; set; } = FilledHash(0x01);
        public Action? AfterDelay { get; set; }
        /// <summary>The key the duties name for a validator index, which the registry lookup does not see.</summary>
        public Func<ulong, BlsPublicKey> KeyAt { get; set; } = Key;
        public int MaxAttestationsPerSubmission { get; init; } = AttesterApi.MaxAttestationsPerRequest;
        public bool AskedBeyondNextEpoch { get; private set; }
        public List<(ulong Slot, ulong CommitteeIndex, long AtMs)> Produced { get; } = [];
        public List<(ulong Slot, ulong Validator, ulong Committee, BlsSignature Signature)[]> Submitted { get; } = [];
        public List<BeaconCommitteeSubscription[]> Subscriptions { get; } = [];
        public List<(ulong Slot, Hash256 DataRoot, ulong CommitteeIndex, long AtMs)> AggregatesAsked { get; } = [];
        public List<(ulong Aggregator, ulong Slot, ulong Committee, BlsSignature SelectionProof, BlsSignature Signature)[]> SubmittedAggregates { get; } = [];

        /// <summary>The attestation data the node produces for <paramref name="slot"/>.</summary>
        public static AttestationData DataOf(BeaconChainSpec spec, ulong slot) => new()
        {
            Slot = slot,
            BeaconBlockRoot = FilledHash(0x10),
            Source = new Checkpoint { Epoch = spec.GetEpoch(slot) - 1, Root = FilledHash(0x11) },
            Target = new Checkpoint { Epoch = spec.GetEpoch(slot), Root = FilledHash(0x12) },
        };

        public AttesterDutyRunner Runner(Func<TimeSpan, CancellationToken, Task> delay) =>
            new(new ValidatorClientConfig { Enabled = true, PublicKeys = [Key(1).ToString(), Key(2).ToString(), Key(3).ToString()] }, Node, Node,
                new Attester(Node, Node, Signer, _spec, Clock, LimboLogs.Instance) { Delay = delay, MaxAttestationsPerSubmission = MaxAttestationsPerSubmission },
                new Aggregator(Node, Node, Signer, Clock, LimboLogs.Instance), _spec, Clock, LimboLogs.Instance)
            {
                Delay = delay,
            };

        /// <summary>Runs from the start of <paramref name="from"/> until the clock reaches the start of <paramref name="until"/>.</summary>
        public async Task RunFrom(ulong from, ulong until)
        {
            Time.Set(DateTimeOffset.FromUnixTimeMilliseconds(SlotStartMs(from)).UtcDateTime);
            _endMs = SlotStartMs(until);
            using CancellationTokenSource driverStopping = new();
            using AttesterDutyRunner runner = Runner((delay, cancellationToken) =>
            {
                Time.Add(delay);
                AfterDelay?.Invoke();
                if (Time.UtcNowOffset.ToUnixTimeMilliseconds() >= _endMs) driverStopping.Cancel();
                return cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;
            });
            await runner.Start(driverStopping.Token).WaitAsync(RunBound);
        }

        private DutiesResult<AttesterDuty> DutiesOf(ulong epoch, IReadOnlyList<ulong> validatorIndices)
        {
            List<AttesterDuty> duties = [];
            foreach ((ulong validator, ulong slot) in Duties)
            {
                if (_spec.GetEpoch(slot) == epoch && validatorIndices.Contains(validator))
                    duties.Add(new AttesterDuty(KeyAt(validator), validator, validator, CommitteeLength, 64, 0, slot));
            }

            return new DutiesResult<AttesterDuty>(DependentRoot, ExecutionOptimistic: false, duties);
        }
    }
}
