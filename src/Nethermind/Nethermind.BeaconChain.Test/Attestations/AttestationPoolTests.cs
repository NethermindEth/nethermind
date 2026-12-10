// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.Test.Attestations;

public class AttestationPoolTests
{
    private static readonly AttestationData Data = new() { Slot = 0, BeaconBlockRoot = Keccak.Compute("head"), Source = new Checkpoint { Root = Keccak.Zero }, Target = new Checkpoint { Root = Keccak.Zero } };
    private static readonly Hash256 DataRoot = Keccak.Compute("data root");
    private static readonly Hash256 SigningRoot = Keccak.Compute("signing root");

    [Test]
    public void A_read_after_another_attestation_is_added_aggregates_it_into_the_aggregate_built_before_and_no_reader_can_change_it()
    {
        AttestationPool readBetween = NewPool(), readAfter = NewPool();
        Add(readBetween, 0);
        Attestation first = readBetween.GetAggregate(0, DataRoot, 0)!;
        first.AggregationBits![0] = false;
        Add(readBetween, 2);
        Add(readAfter, 0);
        Add(readAfter, 2);

        Attestation second = readBetween.GetAggregate(0, DataRoot, 0)!;
        Attestation repeated = readBetween.GetAggregate(0, DataRoot, 0)!;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(first.Signature, Is.EqualTo(Signature(0)));
        Assert.That(second.Signature, Is.EqualTo(readAfter.GetAggregate(0, DataRoot, 0)!.Signature));
        Assert.That((second.AggregationBits, repeated.AggregationBits), Is.EqualTo((new BitArray(3) { [0] = true, [2] = true }, new BitArray(3) { [0] = true, [2] = true })));
        Assert.That(repeated.Signature, Is.EqualTo(second.Signature));
    }

    private static AttestationPool NewPool() =>
        new(new SlotClock(BeaconChainSpec.Mainnet, new ManualTimestamper(DateTimeOffset.FromUnixTimeSeconds((long)BeaconChainSpec.Mainnet.GenesisTime).UtcDateTime)));

    private static void Add(AttestationPool pool, int position) => pool.Add(Data, DataRoot, 0, 3, position, Signature(position));

    private static BlsSignature Signature(int validatorIndex) => GloasTestFixtures.Sign(GloasTestFixtures.ValidatorKey(validatorIndex), SigningRoot);
}
