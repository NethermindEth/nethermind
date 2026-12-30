// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.ValidatorApi;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.PtcDuties;
using Nethermind.BeaconChain.ValidatorClient;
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
public class PtcDutyRunnerTests
{
    private static readonly BeaconChainSpec Spec = BeaconChainSpec.Mainnet with { GloasForkEpoch = BeaconChainSpec.Mainnet.FuluForkEpoch + 10 };
    private static readonly ulong ForkSlot = Spec.GloasForkEpoch * Spec.SlotsPerEpoch;
    private static readonly ulong FailingSlot = ForkSlot + 5;
    private static readonly Hash256 BlockRoot = FilledHash(0x10);
    private static readonly TimeSpan RunBound = TimeSpan.FromSeconds(30);

    [Test]
    public async Task Votes_three_quarters_into_each_Gloas_slot_with_the_validators_in_its_committee()
    {
        Harness harness = new((1, ForkSlot - 1), (1, ForkSlot), (2, ForkSlot), (3, ForkSlot + 2));
        ulong submittedBefore = Metrics.BeaconChainValidatorPayloadAttestationsSubmitted;

        await harness.RunFrom(ForkSlot - 1, until: ForkSlot + 3);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Submitted, Is.EqualTo(new[] { new[] { Vote(ForkSlot, 1), Vote(ForkSlot, 2) }, [Vote(ForkSlot + 2, 3)] }), "no slot before the fork has a committee");
        Assert.That(harness.DataAskedAtMs, Is.EqualTo(new[] { SlotStartMs(ForkSlot) + 9000, SlotStartMs(ForkSlot + 2) + 9000 }));
        Assert.That(Metrics.BeaconChainValidatorPayloadAttestationsSubmitted - submittedBefore, Is.EqualTo(3UL));
    }

    private static IEnumerable<TestCaseData> FailedVotes()
    {
        yield return Failure("Syncing", static harness => harness.Node.Configure().GetSyncingStatus(default).ReturnsForAnyArgs(_ => Status(syncing: harness.Clock.CurrentSlot == FailingSlot, optimistic: false)));
        yield return Failure("Optimistic", static harness => harness.Node.Configure().GetSyncingStatus(default).ReturnsForAnyArgs(_ => Status(syncing: false, optimistic: harness.Clock.CurrentSlot == FailingSlot)));
        yield return Failure("NoBlock", static harness => harness.Node.Configure().ProducePayloadAttestationData(FailingSlot, Arg.Any<CancellationToken>()).Returns(new ValueTask<PayloadAttestationData?>((PayloadAttestationData?)null)));
        yield return Failure("NotReady", static harness => harness.Node.Configure().ProducePayloadAttestationData(FailingSlot, Arg.Any<CancellationToken>())
            .Throws(new BeaconNodeApiException(BeaconNodeApiError.NotReady, "no head yet")));
        yield return Failure("Failed", static harness => harness.Node.Configure().ProducePayloadAttestationData(FailingSlot, Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("a bug")));
        yield return Failure("SignerUnreachable", static harness => harness.Signer.Configure().SignPayloadAttestation(Key(1), Arg.Is<PayloadAttestationData>(data => data.Slot == FailingSlot), Arg.Any<CancellationToken>())
            .Throws(new ValidatorSignerException("timed out", refused: false, innerException: null)));
        yield return Failure("RefusedOnSubmit", static harness => harness.Node.Configure().SubmitPayloadAttestations(Arg.Is<IReadOnlyList<PayloadAttestationMessage>>(batch => batch[0].Data!.Slot == FailingSlot), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IReadOnlyList<SubmissionFailure>>([new SubmissionFailure(0, "The signature is invalid.")])));

        static TestCaseData Failure(string reason, Action<Harness> arrange) => new TestCaseData(reason, arrange).SetName($"Payload attestation skipped as {reason}");
    }

    [TestCaseSource(nameof(FailedVotes))]
    public async Task A_failed_vote_is_skipped_with_its_reason_and_the_next_slot_still_votes(string reason, Action<Harness> arrange)
    {
        Harness harness = new((1, FailingSlot), (2, FailingSlot + 1));
        arrange(harness);
        (long skippedBefore, ulong submittedBefore) = (Skipped(reason), Metrics.BeaconChainValidatorPayloadAttestationsSubmitted);

        await harness.RunFrom(FailingSlot, until: FailingSlot + 2);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(harness.Submitted, Is.EqualTo(new[] { new[] { Vote(FailingSlot + 1, 2) } }));
        Assert.That(Skipped(reason) - skippedBefore, Is.EqualTo(1));
        Assert.That(Metrics.BeaconChainValidatorPayloadAttestationsSubmitted - submittedBefore, Is.EqualTo(1UL));
    }

    [Test]
    public async Task Stops_promptly_when_the_driver_stands_down_or_the_node_shuts_down([Values] bool driverStandsDown)
    {
        Harness harness = new((1, FailingSlot));
        harness.Time.Set(DateTimeOffset.FromUnixTimeMilliseconds(SlotStartMs(FailingSlot)).UtcDateTime);
        using CancellationTokenSource driverStopping = new();
        using PtcDutyRunner runner = harness.Runner(static (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken));

        Task run = runner.Start(driverStopping.Token);
        if (driverStandsDown) await driverStopping.CancelAsync();
        else await runner.StopAsync();

        Assert.That(async () => await run.WaitAsync(RunBound), Throws.Nothing);
        Assert.That(harness.DataAskedAtMs, Is.Empty);
    }

    private static long SlotStartMs(ulong slot) => (long)(Spec.GenesisTime + slot * Spec.SecondsPerSlot) * 1000;

    /// <summary>The key of the validator at registry index <paramref name="index"/>.</summary>
    private static BlsPublicKey Key(ulong index) => FilledPubkey((byte)(0xa0 + index));

    private static BlsSignature SignatureOf(ulong index) => FilledSignature((byte)(0xb0 + index));

    /// <summary>What validator <paramref name="index"/> submits for <paramref name="slot"/>: the node's data, signed.</summary>
    private static (ulong Slot, ulong Validator, Hash256 BlockRoot, bool PayloadPresent, bool BlobDataAvailable, BlsSignature Signature) Vote(ulong slot, ulong index) =>
        (slot, index, BlockRoot, true, false, SignatureOf(index));

    private static long Skipped(string reason) => Metrics.BeaconChainValidatorPayloadAttestationsSkipped.GetValueOrDefault(new StringLabel(reason));

    private static ValueTask<SyncingStatus> Status(bool syncing, bool optimistic) => new(new SyncingStatus(0, syncing ? 64UL : 0UL, syncing, optimistic, ExecutionLayerOffline: false));

    /// <summary>A node and signer that serve the given duties of validators 1 to 3, on a clock that only moves when the runner waits.</summary>
    public sealed class Harness
    {
        public Harness(params (ulong Validator, ulong Slot)[] duties)
        {
            Clock = new SlotClock(Spec, Time);
            Node.GetSyncingStatus(default).ReturnsForAnyArgs(Status(syncing: false, optimistic: false));
            Node.GetValidators(default!, default).ReturnsForAnyArgs(call => new ValueTask<IReadOnlyList<ValidatorSummary>>(
                [.. call.ArgAt<IReadOnlyList<BlsPublicKey>>(0).Select(static key => new ValidatorSummary(key, key.Bytes[0] - 0xa0UL, 0, Presets.FarFutureEpoch, Slashed: false))]));
            Node.GetPtcDuties(default, default!, default).ReturnsForAnyArgs(call => new ValueTask<DutiesResult<PtcDuty>>(new DutiesResult<PtcDuty>(BlockRoot, ExecutionOptimistic: false,
                [.. duties.Where(duty => Spec.GetEpoch(duty.Slot) == call.ArgAt<ulong>(0) && call.ArgAt<IReadOnlyList<ulong>>(1).Contains(duty.Validator))
                    .Select(static duty => new PtcDuty(Key(duty.Validator), duty.Validator, duty.Slot))])));
            Node.ProducePayloadAttestationData(default, default).ReturnsForAnyArgs(call =>
            {
                DataAskedAtMs.Add(Time.UtcNowOffset.ToUnixTimeMilliseconds());
                return new ValueTask<PayloadAttestationData?>(new PayloadAttestationData { BeaconBlockRoot = BlockRoot, Slot = call.ArgAt<ulong>(0), PayloadPresent = true, BlobDataAvailable = false });
            });
            Node.SubmitPayloadAttestations(default!, default).ReturnsForAnyArgs(call =>
            {
                Submitted.Add([.. call.ArgAt<IReadOnlyList<PayloadAttestationMessage>>(0).Select(static vote =>
                    (vote.Data!.Slot, vote.ValidatorIndex, vote.Data.BeaconBlockRoot!, vote.Data.PayloadPresent, vote.Data.BlobDataAvailable, vote.Signature))]);
                return new ValueTask<IReadOnlyList<SubmissionFailure>>([]);
            });
            Signer.SignPayloadAttestation(default, default!, default).ReturnsForAnyArgs(call => new ValueTask<BlsSignature>(SignatureOf(call.ArgAt<BlsPublicKey>(0).Bytes[0] - 0xa0UL)));
        }

        public ManualTimestamper Time { get; } = new();
        public SlotClock Clock { get; }
        public IValidatorApis Node { get; } = Substitute.For<IValidatorApis>();
        public IValidatorSigner Signer { get; } = Substitute.For<IValidatorSigner>();
        public List<long> DataAskedAtMs { get; } = [];
        public List<(ulong Slot, ulong Validator, Hash256 BlockRoot, bool PayloadPresent, bool BlobDataAvailable, BlsSignature Signature)[]> Submitted { get; } = [];

        public PtcDutyRunner Runner(Func<TimeSpan, CancellationToken, Task> delay) =>
            new(new ValidatorClientConfig { Enabled = true, PublicKeys = [Key(1).ToString(), Key(2).ToString(), Key(3).ToString()] }, Node, Node, Signer, Spec, Clock, LimboLogs.Instance)
            {
                Delay = delay,
            };

        /// <summary>Runs from the start of <paramref name="from"/> until the clock reaches the start of <paramref name="until"/>.</summary>
        public async Task RunFrom(ulong from, ulong until)
        {
            Time.Set(DateTimeOffset.FromUnixTimeMilliseconds(SlotStartMs(from)).UtcDateTime);
            using CancellationTokenSource driverStopping = new();
            using PtcDutyRunner runner = Runner((delay, cancellationToken) =>
            {
                Time.Add(delay);
                if (Time.UtcNowOffset.ToUnixTimeMilliseconds() >= SlotStartMs(until)) driverStopping.Cancel();
                return cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;
            });
            await runner.Start(driverStopping.Token).WaitAsync(RunBound);
        }
    }
}
