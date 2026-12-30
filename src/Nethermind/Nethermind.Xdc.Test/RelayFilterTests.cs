// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Test.Builders;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

[Parallelizable(ParallelScope.All)]
public class RelayFilterTests
{
    private const ulong CurrentRound = 100;

    [Test]
    public void TryAdmit_AdmitsOneMessagePerSignerRoundAndScope()
    {
        RelayFilter filter = new();
        bool first = filter.TryAdmit(CurrentRound, CurrentRound, TestItem.AddressA, 0, TestItem.KeccakA.ValueHash256);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.True);
            Assert.That(filter.TryAdmit(CurrentRound, CurrentRound, TestItem.AddressA, 0, TestItem.KeccakB.ValueHash256), Is.False, "another message in the same slot");
            Assert.That(filter.TryAdmit(CurrentRound, CurrentRound, TestItem.AddressA, 0, TestItem.KeccakA.ValueHash256), Is.True, "the same message again");
            Assert.That(filter.TryAdmit(CurrentRound, CurrentRound, TestItem.AddressB, 0, TestItem.KeccakB.ValueHash256), Is.True, "another signer");
            Assert.That(filter.TryAdmit(CurrentRound, CurrentRound + 1, TestItem.AddressA, 0, TestItem.KeccakB.ValueHash256), Is.True, "another round");
            Assert.That(filter.TryAdmit(CurrentRound, CurrentRound, TestItem.AddressA, 450, TestItem.KeccakB.ValueHash256), Is.True, "another scope");
        }
    }

    [TestCase(CurrentRound - RelayFilter.MaxRoundDistance - 1, ExpectedResult = false)]
    [TestCase(CurrentRound - RelayFilter.MaxRoundDistance, ExpectedResult = true)]
    [TestCase(CurrentRound + RelayFilter.MaxRoundDistance, ExpectedResult = true)]
    [TestCase(CurrentRound + RelayFilter.MaxRoundDistance + 1, ExpectedResult = false)]
    [TestCase(ulong.MaxValue, ExpectedResult = false)]
    public bool TryAdmit_AdmitsOnlyRoundsNearTheCurrentOne(ulong round) =>
        new RelayFilter().TryAdmit(CurrentRound, round, TestItem.AddressA, 0, TestItem.KeccakA.ValueHash256);

    [Test]
    public void TryAdmit_RoundLeftBehind_IsNotAdmittedAgain()
    {
        RelayFilter filter = new();
        bool first = filter.TryAdmit(CurrentRound, CurrentRound, TestItem.AddressA, 0, TestItem.KeccakA.ValueHash256);
        ulong laterRound = CurrentRound + RelayFilter.MaxRoundDistance + 1;
        filter.TryAdmit(laterRound, laterRound, TestItem.AddressA, 0, TestItem.KeccakA.ValueHash256);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.True);
            Assert.That(filter.TryAdmit(CurrentRound, CurrentRound, TestItem.AddressA, 0, TestItem.KeccakB.ValueHash256), Is.False);
        }
    }
}
