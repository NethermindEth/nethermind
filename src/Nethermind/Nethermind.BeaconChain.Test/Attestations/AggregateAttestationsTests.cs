// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.P2P.Gossip;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using NSubstitute;
using Snappier;

namespace Nethermind.BeaconChain.Test.Attestations;

public class AggregateAttestationsTests
{
    private const ulong Slot = 100;

    [Test]
    public void Aggregate_is_verified_in_its_topics_container_and_a_full_queue_throttles_it([Values] bool gloas, [Values] bool early)
    {
        BeaconChainSpec spec = BeaconTestServices.FuluSpec;
        ManualTimestamper timestamper = new(SlotStart(early ? Slot - 1 : Slot).AddSeconds(1));
        SlotClock clock = new(spec, timestamper);
        BeaconChainStore store = BeaconTestServices.CreateStoreHolding(spec, Hash256.Zero, Slot - 1);
        GossipRouter router = BeaconTestServices.CreateGossipRouter(spec, clock, store);
        IForkChoiceState forkChoice = Substitute.For<IForkChoiceState>();
        Queue<Action<IForkChoiceState>> queued = [];
        bool queueFull = true;
        List<byte[]> verified = [];
        BeaconTestServices.AddAggregateAttestations(router,
            BeaconTestServices.CreateWorker(work =>
            {
                if (!queueFull) queued.Enqueue(work);
                return !queueFull;
            }),
            new RecordingAggregateVerifier(signed => verified.Add(signed is SignedAggregateAndProofGloas g ? SignedAggregateAndProofGloas.Encode(g) : SignedAggregateAndProof.Encode((SignedAggregateAndProof)signed))),
            spec, clock, store);
        byte[] ssz = gloas ? SignedAggregateAndProofGloas.Encode(GossipMessageValidatorTests.GloasAggregate(Slot)) : SignedAggregateAndProof.Encode(GossipRouterTests.CreateAggregate(Slot));

        List<MessageValidity> refused = Deliver();
        int queuedBeforeItsSlot = queued.Count;
        timestamper.Set(SlotStart(Slot));
        router.ReleaseDueMessages();
        queueFull = false;
        List<MessageValidity> checkedAgain = Deliver();
        while (queued.TryDequeue(out Action<IForkChoiceState>? work)) work(forkChoice);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(refused, Is.EqualTo(new[] { early ? MessageValidity.Ignored : MessageValidity.Throttled }), "an early aggregate is ignored at once and held for its slot");
        Assert.That(queuedBeforeItsSlot, Is.Zero);
        Assert.That(checkedAgain, Is.EqualTo(new[] { MessageValidity.Accepted }), "a refusal for load marks nothing seen");
        Assert.That(verified, Is.EqualTo(new[] { ssz }));

        List<MessageValidity> Deliver()
        {
            List<MessageValidity> given = [];
            GossipVerdict verdict = new(validity => { given.Add(validity); return true; }, null);
            MessageValidity immediate = router.Handle(GossipTopics.BeaconAggregateAndProof, gloas, Snappy.CompressToArray(ssz), verdict);
            if (!verdict.IsHandedOff) verdict.Complete(immediate);
            return given;
        }

        DateTime SlotStart(ulong slot) => DateTime.UnixEpoch.AddSeconds(spec.GenesisTime + slot * spec.SecondsPerSlot);
    }
}
