// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Ethereum.PostQuantum;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using NUnit.Framework;

namespace Nethermind.Core.Test.Crypto;

/// <summary>EIP-8288 aggregates through leanVM's <c>Ethereum.LeanPq</c>: exact claim sets only, and bare proofs.</summary>
public class NativeLeanProofVerifierTests
{
    [Test]
    public void Aggregate_VerifiesOnlyAgainstItsExactClaims()
    {
        (AggregatedDependency first, byte[] firstSignature) = Signed(1);
        (AggregatedDependency second, byte[] secondSignature) = Signed(2);
        NativeLeanProofVerifier verifier = NativeLeanProofVerifier.Instance;
        verifier.EnsureAvailable();

        byte[] both = verifier.ProveAggregate(new AggregationInput
        {
            Deps = [first, second],
            Witnesses = [firstSignature, secondSignature],
            Claims = [first, second]
        });
        // A step listing fewer claims than its inputs cover discards the rest.
        byte[] narrowed = verifier.ProveAggregate(new AggregationInput { RecursiveProofs = [new RecursiveProofInput([first, second], both)], Claims = [first] });
        byte[] versioned = [0x01, .. both];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.VerifyAggregate(both, [second, first]), Is.True, "claims in any order");
            Assert.That(verifier.VerifyAggregate(both, [first]), Is.False, "a subset");
            Assert.That(verifier.VerifyAggregate(narrowed, [first]), Is.True);
            Assert.That(verifier.VerifyAggregate(narrowed, [first, second]), Is.False, "a superset");
            Assert.That(verifier.VerifyAggregate(versioned, [first, second]), Is.False, "a version byte");
        }
    }

    private static (AggregatedDependency, byte[]) Signed(byte seed)
    {
        byte[] seedBytes = new byte[LeanPq.SeedLength];
        seedBytes[0] = seed;
        using SphincsSecretKey key = SphincsSecretKey.FromSeed(seedBytes);
        ValueHash256 message = ValueKeccak.Compute([seed]);
        return (Eip8288Dependencies.Map(new ValueHash256(key.GetPublicKey()), message), key.Sign(message.Bytes));
    }
}
