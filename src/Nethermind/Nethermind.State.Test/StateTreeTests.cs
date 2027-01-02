// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.Store.Test;

public class StateTreeTests
{
    [Test]
    public void Key_hash_batch_flush_supports_all_pending_counts(
        [Range(1, 8)] int count, [Values(20, 32)] int length)
    {
        KeyHashBatch batch = new();
        batch.Initialize(length);
        PatriciaTree.BulkSetEntry[] entries = new PatriciaTree.BulkSetEntry[count];
        ValueHash256[] expected = new ValueHash256[count];
        Random random = new(7152);
        for (int i = 0; i < count; i++)
        {
            byte[] input = new byte[length];
            random.NextBytes(input);
            expected[i] = ValueKeccak.Compute(input);
            entries[i] = new(default, [(byte)i]);
            batch.AddMissing(input, i);
        }
        batch.Flush(entries);
        for (int i = 0; i < count; i++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(entries[i].Path, Is.EqualTo(expected[i]));
                Assert.That(entries[i].Value, Is.EqualTo(new byte[] { (byte)i }));
            }
        }
    }

    [Test]
    public void Batched_account_updates_match_individual_updates(
        [Values(0, 1, 3, 4, 5, 7, 8, 9, 16, 33, 128)] int count, [Values] bool warm)
    {
        Dictionary<AddressAsKey, Account?> accounts = [];
        StateTree actual = new();
        StateTree expected = new();
        Random random = new(7321 + count + (warm ? 100 : 0));
        for (int i = 0; i < count; i++)
        {
            byte[] bytes = new byte[Address.Size];
            random.NextBytes(bytes);
            Address address = new(bytes);
            Account? account = i % 3 == 0 ? null : i % 3 == 1 ? Account.TotallyEmpty : _account1;
            accounts.Add(address, account);
            if (warm) KeccakCache.ComputeTo(bytes, out _);
        }
        actual.SetAccounts(accounts);
        foreach (KeyValuePair<AddressAsKey, Account?> entry in accounts) expected.Set(ValueKeccak.Compute(entry.Key.Value.Bytes), entry.Value);
        actual.UpdateRootHash();
        expected.UpdateRootHash();
        Assert.That(actual.RootHash, Is.EqualTo(expected.RootHash));

        foreach (AddressAsKey address in new List<AddressAsKey>(accounts.Keys)) accounts[address] = _account2;
        actual.SetAccounts(accounts);
        foreach (KeyValuePair<AddressAsKey, Account?> entry in accounts) expected.Set(ValueKeccak.Compute(entry.Key.Value.Bytes), entry.Value);
        actual.UpdateRootHash();
        expected.UpdateRootHash();
        Assert.That(actual.RootHash, Is.EqualTo(expected.RootHash));
    }

    private readonly Account _account0 = Build.An.Account.WithBalance(0).TestObject;
    private readonly Account _account1 = Build.An.Account.WithBalance(1).TestObject;
    private readonly Account _account2 = Build.An.Account.WithBalance(2).TestObject;
    private readonly Account _account3 = Build.An.Account.WithBalance(3).TestObject;

    private long _hashesBaseline;
    private long _decodingsBaseline;
    private long _encodingsBaseline;

    [SetUp]
    public void Setup()
    {
        _hashesBaseline = Trie.Metrics.TreeNodeHashCalculations;
        _decodingsBaseline = Trie.Metrics.TreeNodeRlpDecodings;
        _encodingsBaseline = Trie.Metrics.TreeNodeRlpEncodings;
    }

    private static (MemDb db, StateTree tree) CreateTree()
    {
        MemDb db = new();
        StateTree tree = new(new RawScopedTrieStore(new TestNodeStorage(db)), LimboLogs.Instance);
        return (db, tree);
    }

    private void SetThreeAddressesAndCommit(StateTree tree)
    {
        tree.Set(TestItem.AddressA, _account0);
        tree.Set(TestItem.AddressB, _account0);
        tree.Set(TestItem.AddressC, _account0);
        tree.Commit();
    }

    [Test]
    public void No_reads_when_setting_on_empty()
    {
        (MemDb db, StateTree tree) = CreateTree();
        SetThreeAddressesAndCommit(tree);
        Assert.That(db.ReadsCount, Is.EqualTo(0), "reads");
    }

    [Test]
    public void Minimal_writes_when_setting_on_empty()
    {
        (MemDb db, StateTree tree) = CreateTree();
        SetThreeAddressesAndCommit(tree);
        Assert.That(db.WritesCount, Is.EqualTo(5), "writes"); // branch, branch, two leaves (one is stored as RLP)
    }

    [TestCase("hashes", 5)]
    [TestCase("encodings", 5)]
    [TestCase("decodings", 0)]
    public void Metrics_when_setting_on_empty(string metric, int expected)
    {
        (MemDb _, StateTree tree) = CreateTree();
        SetThreeAddressesAndCommit(tree);

        long actual = metric switch
        {
            "hashes" => Trie.Metrics.TreeNodeHashCalculations - _hashesBaseline,
            "encodings" => Trie.Metrics.TreeNodeRlpEncodings - _encodingsBaseline,
            "decodings" => Trie.Metrics.TreeNodeRlpDecodings - _decodingsBaseline,
            _ => throw new System.ArgumentOutOfRangeException(nameof(metric))
        };

        Assert.That(actual, Is.EqualTo(expected), metric);
    }

    [TestCase(7, 7, 7, Description = "scenario_2: 3 accounts set")]
    [TestCase(4, 4, 4, Description = "scenario_3: 3 accounts set, 1 deleted")]
    [TestCase(1, 1, 1, Description = "scenario_4: 3 accounts set, 2 deleted")]
    [TestCase(0, 0, 0, Description = "scenario_5: 3 accounts set, all deleted")]
    public void Minimal_writes_when_setting_on_empty_scenarios(int expectedWrites, int expectedHashes, int expectedEncodings)
    {
        (MemDb db, StateTree tree) = CreateTree();
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000000"), _account0);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb1eeeeeb0"), _account0);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb1eeeeeb1"), _account0);

        if (expectedWrites <= 4) // scenario_3+: delete b1
            tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb1eeeeeb1"), null);
        if (expectedWrites <= 1) // scenario_4+: delete b0
            tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb1eeeeeb0"), null);
        if (expectedWrites == 0) // scenario_5: delete last
            tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000000"), null);

        tree.Commit();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.WritesCount, Is.EqualTo(expectedWrites), "writes");
            Assert.That(Trie.Metrics.TreeNodeHashCalculations - _hashesBaseline, Is.EqualTo(expectedHashes), "hashes");
            Assert.That(Trie.Metrics.TreeNodeRlpEncodings - _encodingsBaseline, Is.EqualTo(expectedEncodings), "encodings");
        }
    }

    private void AssertRootHashAfterUpdateAndCommit(StateTree tree, string expectedRootHash)
    {
        tree.UpdateRootHash();
        Hash256 rootHash = tree.RootHash;
        Assert.That(rootHash.ToString(true), Is.EqualTo(expectedRootHash));
        tree.Commit();
        Assert.That(rootHash.ToString(true), Is.EqualTo(expectedRootHash));
    }

    [Test]
    public void Scenario_traverse_extension_read_full_match()
    {
        (MemDb db, StateTree tree) = CreateTree();
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000000"), _account0);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb11111111"), _account1);
        Account account = tree.Get(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb11111111"))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.ReadsCount, Is.EqualTo(0));
            Assert.That(account.Balance, Is.EqualTo(_account1.Balance));
        }
        AssertRootHashAfterUpdateAndCommit(tree, "0xf99f1d3234bad8d63d818db36ff63eefc8916263e654db8b800d3bd03f6339a5");
    }

    [Test]
    public void Scenario_traverse_extension_read_missing()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000000"), _account0);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb11111111"), _account1);
        Account? account = tree.Get(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeedddddddddddddddddddddddd"));
        Assert.That(account, Is.Null);
        AssertRootHashAfterUpdateAndCommit(tree, "0xf99f1d3234bad8d63d818db36ff63eefc8916263e654db8b800d3bd03f6339a5");
    }

    [Test]
    public void Scenario_traverse_extension_new_branching()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000000"), _account0);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb11111111"), _account1);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeedddddddddddddddddddddddd"), _account2);
        AssertRootHashAfterUpdateAndCommit(tree, "0x543c960143a2a06b685d6b92f0c37000273e616bc23888521e7edf15ad06da46");
    }

    [Test]
    public void Scenario_traverse_extension_delete_missing()
    {
        (MemDb db, StateTree tree) = CreateTree();
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000000"), _account0);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb11111111"), _account1);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeddddddddddddddddddddddddd"), null);
        Assert.That(db.ReadsCount, Is.EqualTo(0));
        AssertRootHashAfterUpdateAndCommit(tree, "0xf99f1d3234bad8d63d818db36ff63eefc8916263e654db8b800d3bd03f6339a5");
    }

    [Test]
    public void Scenario_traverse_extension_create_new_extension()
    {
        (MemDb db, StateTree tree) = CreateTree();
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000000"), _account0);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb11111111"), _account1);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeaaaaaaaaaaaaaaaab00000000"), _account2);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeaaaaaaaaaaaaaaaab11111111"), _account3);
        Assert.That(db.ReadsCount, Is.EqualTo(0));
        AssertRootHashAfterUpdateAndCommit(tree, "0x0918112fc898173562441709a2c1cbedb80d1aaecaeadf2f3e9492eeaa568c67");
    }

    [Test]
    public void Scenario_traverse_leaf_update_new_value()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("1111111111111111111111111111111111111111111111111111111111111111"), _account0);
        tree.Set(new Hash256("1111111111111111111111111111111111111111111111111111111111111111"), _account1);
        AssertRootHashAfterUpdateAndCommit(tree, "0xaa5c248d4b4b8c27a654296a8e0cc51131eb9011d9166fa0fca56a966489e169");
    }

    [Test]
    public void Scenario_traverse_leaf_update_no_change()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("1111111111111111111111111111111111111111111111111111111111111111"), _account0);
        tree.Set(new Hash256("1111111111111111111111111111111111111111111111111111111111111111"), _account0);
        AssertRootHashAfterUpdateAndCommit(tree, "0x491fbb33aaff22c0a7ff68d5c81ec114dddf89d022ccdee838a0e9d6cd45cab4");
    }

    [Test]
    public void Scenario_traverse_leaf_read_matching_leaf()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("1111111111111111111111111111111111111111111111111111111111111111"), _account0);
        tree.Set(new Hash256("1111111111111111111111111111111111111111111111111111111111111111"), null);
        AssertRootHashAfterUpdateAndCommit(tree, "0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421");
    }

    [Test]
    public void Scenario_traverse_leaf_delete_missing()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("1111111111111111111111111111111111111111111111111111111111111111"), _account0);
        tree.Set(new Hash256("1111111111111111111111111111111ddddddddddddddddddddddddddddddddd"), null);
        AssertRootHashAfterUpdateAndCommit(tree, "0x491fbb33aaff22c0a7ff68d5c81ec114dddf89d022ccdee838a0e9d6cd45cab4");
    }

    [Test]
    public void Scenario_traverse_leaf_update_with_extension()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb11111111111111111111111111111111"), _account0);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000000000000000000000000000000"), _account1);
        AssertRootHashAfterUpdateAndCommit(tree, "0x215a4bab4cf2d5ebbaa59c82ae94c9707fcf4cc0ca1fe7e18f918e46db428ef9");
    }

    [Test]
    public void Scenario_traverse_leaf_delete_matching_leaf()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("1111111111111111111111111111111111111111111111111111111111111111"), _account0);
        Account? account = tree.Get(new Hash256("1111111111111111111111111111111111111111111111111111111111111111"));
        Assert.That(account, Is.Not.Null);
        AssertRootHashAfterUpdateAndCommit(tree, "0x491fbb33aaff22c0a7ff68d5c81ec114dddf89d022ccdee838a0e9d6cd45cab4");
    }

    [Test]
    public void Scenario_traverse_leaf_read_missing()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("1111111111111111111111111111111111111111111111111111111111111111"), _account0);
        Account? account = tree.Get(new Hash256("111111111111111111111111111111111111111111111111111111111ddddddd"));
        Assert.That(account, Is.Null);
        AssertRootHashAfterUpdateAndCommit(tree, "0x491fbb33aaff22c0a7ff68d5c81ec114dddf89d022ccdee838a0e9d6cd45cab4");
    }

    [Test]
    public void Scenario_traverse_branch_update_missing()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000"), _account0);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb11111"), _account1);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb22222"), _account2);
        AssertRootHashAfterUpdateAndCommit(tree, "0xc063af0bd3dd88320bc852ff8452049c42fbc06d1a69661567bd427572824cbf");
    }

    [Test]
    public void Scenario_traverse_branch_read_missing()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000"), _account0);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb11111"), _account1);
        Account? account = tree.Get(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb22222"));
        Assert.That(account, Is.Null);
        AssertRootHashAfterUpdateAndCommit(tree, "0x94a193704e99c219d9a21428eb37d6d2d71b3d2cea80c77ff0e201c0df70a283");
    }

    [Test]
    public void Scenario_traverse_branch_delete_missing()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000"), _account0);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb11111"), _account1);
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb22222"), null);
        AssertRootHashAfterUpdateAndCommit(tree, "0x94a193704e99c219d9a21428eb37d6d2d71b3d2cea80c77ff0e201c0df70a283");
    }

    [Test]
    public void No_writes_on_continues_update()
    {
        (MemDb db, StateTree tree) = CreateTree();
        tree.Set(TestItem.AddressA, _account0);
        tree.Set(TestItem.AddressA, _account1);
        tree.Set(TestItem.AddressA, _account2);
        tree.Set(TestItem.AddressA, _account3);
        tree.Commit();
        Assert.That(db.WritesCount, Is.EqualTo(1), "writes"); // extension, branch, two leaves
    }

    [Ignore("This is not critical")]
    [Test]
    public void No_writes_on_reverted_update()
    {
        (MemDb db, StateTree tree) = CreateTree();
        tree.Set(TestItem.AddressA, _account0);
        tree.Commit();
        Assert.That(db.WritesCount, Is.EqualTo(1), "writes before"); // extension, branch, two leaves
        tree.Set(TestItem.AddressA, _account1);
        tree.Set(TestItem.AddressA, _account0);
        tree.Commit();
        Assert.That(db.WritesCount, Is.EqualTo(1), "writes after"); // extension, branch, two leaves
    }

    [Test]
    public void No_writes_without_commit()
    {
        (MemDb db, StateTree tree) = CreateTree();
        tree.Set(TestItem.AddressA, _account0);
        Assert.That(db.WritesCount, Is.EqualTo(0), "writes");
    }

    [Test]
    public void Can_ask_about_root_hash_without_committing()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(TestItem.AddressA, _account0);
        tree.UpdateRootHash();
        Assert.That(tree.RootHash.ToString(true), Is.EqualTo("0x545a417202afcb10925b2afddb70a698710bb1cf4ab32942c42e9f019d564fdc"));
    }

    [Test]
    public void Can_ask_about_root_hash_without_when_emptied()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000000"), _account0);
        tree.UpdateRootHash();
        Assert.That(tree.RootHash, Is.Not.EqualTo(PatriciaTree.EmptyTreeHash));
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb1eeeeeb0"), _account0);
        tree.UpdateRootHash();
        Assert.That(tree.RootHash, Is.Not.EqualTo(PatriciaTree.EmptyTreeHash));
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb1eeeeeb1"), _account0);
        tree.UpdateRootHash();
        Assert.That(tree.RootHash, Is.Not.EqualTo(PatriciaTree.EmptyTreeHash));
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb1eeeeeb0"), null);
        tree.UpdateRootHash();
        Assert.That(tree.RootHash, Is.Not.EqualTo(PatriciaTree.EmptyTreeHash));
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb1eeeeeb1"), null);
        tree.UpdateRootHash();
        Assert.That(tree.RootHash, Is.Not.EqualTo(PatriciaTree.EmptyTreeHash));
        tree.Set(new Hash256("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb00000000"), null);
        tree.UpdateRootHash();
        Assert.That(tree.RootHash, Is.EqualTo(PatriciaTree.EmptyTreeHash));
        tree.Commit();
        Assert.That(tree.RootHash, Is.EqualTo(PatriciaTree.EmptyTreeHash));
    }

    [Test]
    public void hash_empty_tree_root_hash_initially()
    {
        (MemDb _, StateTree tree) = CreateTree();
        Assert.That(tree.RootHash, Is.EqualTo(PatriciaTree.EmptyTreeHash));
    }

    [Test]
    public void Can_save_null()
    {
        (MemDb _, StateTree tree) = CreateTree();
        tree.Set(TestItem.AddressA, null);
    }
}
