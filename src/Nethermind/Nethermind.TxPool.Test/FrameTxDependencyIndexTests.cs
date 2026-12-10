// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

public class FrameTxDependencyIndexTests
{
    [TestCase(false, ExpectedResult = new string[0])]
    [TestCase(true, ExpectedResult = new[] { "signer" })]
    public string[] Signer_dependency_is_affected_only_when_its_code_class_changes(bool classChanged)
    {
        FrameTxDependencyIndex index = new();
        index.Set(TestItem.KeccakA.ValueHash256, [TestItem.AddressA], [TestItem.AddressE]);
        HashSet<ValueHash256> into = [];

        index.CollectAffected([TestItem.AddressE], into, _ => classChanged);

        return into.Contains(TestItem.KeccakA.ValueHash256) ? ["signer"] : [];
    }

    [Test]
    public void Code_hash_dependency_on_a_signer_account_is_affected_by_any_change()
    {
        FrameTxDependencyIndex index = new();
        index.Set(TestItem.KeccakA.ValueHash256, [TestItem.AddressA, TestItem.AddressE], [TestItem.AddressE]);
        index.Set(TestItem.KeccakB.ValueHash256, [TestItem.AddressB], [TestItem.AddressE]);
        HashSet<ValueHash256> into = [];

        index.CollectAffected([TestItem.AddressE], into, _ => false);

        Assert.That(into, Is.EquivalentTo(new[] { TestItem.KeccakA.ValueHash256 }));
    }

    [Test]
    public void Removal_drops_signer_entries()
    {
        FrameTxDependencyIndex index = new();
        index.Set(TestItem.KeccakA.ValueHash256, [TestItem.AddressA], [TestItem.AddressE]);
        index.Remove(TestItem.KeccakA.ValueHash256);
        HashSet<ValueHash256> into = [];

        index.CollectAffected([TestItem.AddressE], into, _ => true);
        index.CollectAll(into);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(into, Is.Empty);
            Assert.That(index.Count, Is.Zero);
        }
    }

    [Test]
    public void Update_of_an_untracked_transaction_indexes_no_signer()
    {
        FrameTxDependencyIndex index = new();
        index.Update(TestItem.KeccakA.ValueHash256, [TestItem.AddressA], [TestItem.AddressE]);
        HashSet<ValueHash256> into = [];

        index.CollectAffected([TestItem.AddressE], into, _ => true);

        Assert.That(into, Is.Empty);
    }
}
