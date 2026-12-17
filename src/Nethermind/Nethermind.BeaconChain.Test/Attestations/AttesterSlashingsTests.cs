// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.P2P.Gossip;
using Nethermind.BeaconChain.Test.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using NSubstitute;
using G1Affine = Nethermind.Crypto.Bls.P1Affine;

namespace Nethermind.BeaconChain.Test.Attestations;

public class AttesterSlashingsTests
{
    [Test]
    public void Indices_are_marked_seen_only_after_fork_choice_applies_the_slashing([Values] bool applies, [Values] bool gloas)
    {
        Fixture fixture = new(gloas) { Applies = applies };

        List<MessageValidity> first = fixture.Deliver([1, 2], [2, 3], secondSource: 2);
        MessageValidity[] givenBeforeWork = [.. first];
        fixture.RunQueued();
        List<MessageValidity> sameIndex = fixture.Deliver([2, 4], [2, 5], secondSource: 3);
        List<MessageValidity> otherIndex = fixture.Deliver([1, 4], [1, 5], secondSource: 3);
        fixture.RunQueued();

        MessageValidity expected = applies ? MessageValidity.Accepted : MessageValidity.Ignored;
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(givenBeforeWork, Is.Empty, "the verdict waits for fork choice");
        Assert.That((first.Single(), sameIndex.Single(), otherIndex.Single()), Is.EqualTo((expected, MessageValidity.Ignored, expected)));
        Assert.That(fixture.Router.GetDropCount(GossipDropReason.Duplicate), Is.EqualTo(applies ? 1 : 0), "only an applied slashing marks its intersecting index");
        Assert.That(fixture.Received, Is.EqualTo(applies ? new[] { (2UL, gloas), (1UL, gloas) } : [(2UL, gloas), (2UL, gloas), (1UL, gloas)]),
            "each slashing not seen reaches fork choice in its topic's container");
    }

    [Test]
    public void Slashing_seen_while_queued_is_ignored_without_reaching_fork_choice([Values] bool gloas)
    {
        Fixture fixture = new(gloas);

        List<MessageValidity> first = fixture.Deliver([1, 2], [2, 3], secondSource: 2);
        List<MessageValidity> second = fixture.Deliver([2, 4], [2, 5], secondSource: 3);
        fixture.RunQueued();

        Assert.That((first.Single(), second.Single(), fixture.Received.Count), Is.EqualTo((MessageValidity.Accepted, MessageValidity.Ignored, 1)));
    }

    [Test]
    public void Slashing_a_full_queue_refuses_is_throttled_and_checked_again([Values] bool gloas)
    {
        Fixture fixture = new(gloas) { QueueFull = true };

        List<MessageValidity> refused = fixture.Deliver([1, 2], [2, 3], secondSource: 2);
        fixture.QueueFull = false;
        List<MessageValidity> retried = fixture.Deliver([1, 2], [2, 3], secondSource: 2);
        fixture.RunQueued();

        Assert.That((refused.Single(), retried.Single()), Is.EqualTo((MessageValidity.Throttled, MessageValidity.Accepted)));
    }

    private sealed class Fixture
    {
        private readonly bool _gloas;
        private readonly BeaconStateFulu _state = UnsignedChain.Create().Anchor.AnchorState;
        private readonly Queue<Action<IForkChoiceState>> _queued = [];
        private readonly IForkChoiceState _forkChoice = Substitute.For<IForkChoiceState>();

        public Fixture(bool gloas)
        {
            _gloas = gloas;
            Router = GossipRouterTests.CreateRouter();
            PubkeyCache pubkeys = new() { SignatureVerifier = new AcceptingSignatureVerifier() };
            pubkeys.Build(_state.Validators!);
            IBeaconSyncOrchestrator orchestrator = BeaconTestServices.CreateWorker(work =>
            {
                if (!QueueFull) _queued.Enqueue(work);
                return !QueueFull;
            });
            _forkChoice.GetHeldHeadState().Returns(new ForkedBeaconState.OfFulu(_state));
            _forkChoice.GetHeldJustifiedState().Returns(new ForkedBeaconState.OfFulu(_state));
            _forkChoice.When(static state => state.OnAttesterSlashing(Arg.Any<AttesterSlashing>(), Arg.Any<bool>())).Do(call =>
                Apply(call.Arg<AttesterSlashing>().Attestation1!.AttestingIndices!, call.Arg<AttesterSlashing>().Attestation2!.AttestingIndices!, gloas: false));
            _forkChoice.When(static state => state.OnAttesterSlashing(Arg.Any<AttesterSlashingGloas>(), Arg.Any<bool>())).Do(call =>
                Apply(call.Arg<AttesterSlashingGloas>().Attestation1!.AttestingIndices!, call.Arg<AttesterSlashingGloas>().Attestation2!.AttestingIndices!, gloas: true));
            _ = new AttesterSlashings(Router, orchestrator, pubkeys, LimboLogs.Instance);
        }

        public GossipRouter Router { get; }
        public bool QueueFull { get; set; }
        public bool Applies { get; init; } = true;

        /// <summary>The slashed index and container of each slashing fork choice was given.</summary>
        public List<(ulong Index, bool Gloas)> Received { get; } = [];

        public List<MessageValidity> Deliver(ulong[] indices1, ulong[] indices2, ulong secondSource)
        {
            List<MessageValidity> given = [];
            GossipVerdict verdict = new(validity => { given.Add(validity); return true; }, null);
            MessageValidity immediate = Router.Handle(GossipTopics.AttesterSlashing, _gloas, _gloas
                ? GossipMessageValidatorTests.Encode(GossipMessageValidatorTests.GloasSlashing(indices1, indices2, secondSource, secondTarget: 4))
                : GossipMessageValidatorTests.Encode(GossipMessageValidatorTests.FuluSlashing(indices1, indices2, secondSource, secondTarget: 4)), verdict);
            if (!verdict.IsHandedOff) verdict.Complete(immediate);
            return given;
        }

        public void RunQueued()
        {
            while (_queued.TryDequeue(out Action<IForkChoiceState>? work)) work(_forkChoice);
        }

        private void Apply(ulong[] indices1, ulong[] indices2, bool gloas)
        {
            Received.Add((indices1.Intersect(indices2).Single(), gloas));
            if (!Applies) throw new ForkChoiceException("scripted refusal");
        }
    }

    private sealed class AcceptingSignatureVerifier : ISignatureVerifier
    {
        public bool Verify(G1Affine publicKey, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> message) => true;
        public bool VerifyBatch(IReadOnlyList<BlsSignatureSet> sets) => true;
        public int FindInvalid(IReadOnlyList<BlsSignatureSet> sets) => -1;
    }
}
