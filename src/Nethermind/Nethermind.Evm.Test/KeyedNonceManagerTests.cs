// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public class KeyedNonceManagerTests
{
    private static readonly IReleaseSpec Spec = Prague.Instance;
    private IWorldState _state = null!;
    private IDisposable _scope = null!;

    [SetUp]
    public void Setup()
    {
        _state = TestWorldStateFactory.CreateForTest();
        _scope = _state.BeginScope(IWorldState.PreGenesis);
        _state.CreateAccount(TestItem.AddressA, 1.Ether);
        _state.CreateAccount(Eip8250Constants.NonceManagerAddress, UInt256.Zero, 1);
        _state.InsertCode(Eip8250Constants.NonceManagerAddress, Eip8250Constants.NonceManagerCode, Spec);
        _state.Commit(Spec);
        _state.CommitTree(0);
    }

    [TearDown]
    public void TearDown() => _scope.Dispose();

    [Test]
    public void StorageSlot_is_deterministic_and_distinct_per_sender_and_key()
    {
        StorageCell slotA1 = KeyedNonceManager.StorageSlot(TestItem.AddressA, (UInt256)1);
        StorageCell slotA1Again = KeyedNonceManager.StorageSlot(TestItem.AddressA, (UInt256)1);
        StorageCell slotA2 = KeyedNonceManager.StorageSlot(TestItem.AddressA, (UInt256)2);
        StorageCell slotB1 = KeyedNonceManager.StorageSlot(TestItem.AddressB, (UInt256)1);

        Assert.That(slotA1.Address, Is.EqualTo(Eip8250Constants.NonceManagerAddress));
        Assert.That(slotA1Again.Index, Is.EqualTo(slotA1.Index), "same inputs must yield the same slot");
        Assert.That(slotA2.Index, Is.Not.EqualTo(slotA1.Index), "distinct keys must yield distinct slots");
        Assert.That(slotB1.Index, Is.Not.EqualTo(slotA1.Index), "distinct senders must yield distinct slots");
    }

    // Pins the slot preimage (12 zero bytes || sender || big-endian key) byte for byte. The second case
    // carries a key of 1: its 31 high-order zero bytes are written by ToBigEndian rather than left over
    // from a cleared buffer, which is the assumption the preimage rests on once it is not zero-initialised.
    [TestCase("0x0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20",
        "0xf1c0fc4a1f82063830799cc3a618c97eddb89121fa2c5f0d8cc821a2ff34f8be")]
    [TestCase("0x01", "0xfb963365229fce11eaaa8a1ed86facacae3c16c64c5266e477c93281818df6a4")]
    public void StorageSlot_matches_the_known_preimage_hash(string nonceKeyHex, string expectedHex)
    {
        Address sender = new("0x0f1e2d3c4b5a69788796a5b4c3d2e1f001122334");
        UInt256 nonceKey = new(Bytes.FromHexString(nonceKeyHex), isBigEndian: true);

        StorageCell slot = KeyedNonceManager.StorageSlot(sender, nonceKey);

        UInt256 expected = new(Bytes.FromHexString(expectedHex), isBigEndian: true);
        Assert.That(slot.Index, Is.EqualTo(expected));
    }

    [Test]
    public void Batched_storage_indices_match_individual_slots(
        [Range(0, Eip8250Constants.MaxNonceKeys)] int count, [Values] bool wide)
    {
        UInt256[] keys = StrictlyIncreasing(count, wide);
        UInt256[] indices = new UInt256[count];

        KeyedNonceManager.StorageIndices(TestItem.AddressA, keys, indices);

        byte[] preimage = new byte[64];
        TestItem.AddressA.Bytes.CopyTo(preimage.AsSpan(12, Address.Size));
        for (int i = 0; i < count; i++)
        {
            keys[i].ToBigEndian(preimage.AsSpan(32));
            UInt256 expected = new(ValueKeccak.Compute(preimage).Bytes, isBigEndian: true);
            Assert.That(indices[i], Is.EqualTo(expected));
        }
    }

    // Gas estimation reaches payment approval with nonce validation skipped, so a set part fresh and part
    // used is observable and the count is not just "all or nothing" on the shared sequence.
    [Test]
    public void FirstUseCount_counts_only_the_unused_keys([Range(2, Eip8250Constants.MaxNonceKeys)] int count)
    {
        UInt256[] keys = StrictlyIncreasing(count);
        int used = count / 2;
        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, keys.AsSpan(0, used), nonceSeq: 0);

        Assert.That(KeyedNonceManager.FirstUseCount(_state, TestItem.AddressA, keys), Is.EqualTo(count - used));
    }

    [Test]
    public void FirstUseCount_for_the_empty_key_set_is_zero() =>
        Assert.That(KeyedNonceManager.FirstUseCount(_state, TestItem.AddressA, []), Is.Zero);

    [Test]
    public void FirstUseCount_counts_an_unused_key_zero() =>
        Assert.That(KeyedNonceManager.FirstUseCount(_state, TestItem.AddressA, [UInt256.Zero, (UInt256)5]), Is.EqualTo(2));

    [Test]
    public void Batched_nonce_set_is_consumed_and_validated([Range(2, Eip8250Constants.MaxNonceKeys)] int count)
    {
        UInt256[] keys = StrictlyIncreasing(count);

        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, keys, nonceSeq: 41);

        foreach (UInt256 key in keys)
        {
            Assert.That(KeyedNonceManager.CurrentNonceSeq(_state, TestItem.AddressA, key), Is.EqualTo(42UL));
        }
        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, keys, nonceSeq: 42), Is.True);
    }

    [Test]
    public void CurrentNonceSeq_for_key_zero_reads_its_slot_not_the_account_nonce()
    {
        _state.SetNonce(TestItem.AddressA, 7);

        Assert.That(KeyedNonceManager.CurrentNonceSeq(_state, TestItem.AddressA, UInt256.Zero), Is.EqualTo(0UL));
    }

    [Test]
    public void CurrentNonceSeq_for_absent_keyed_slot_is_zero() =>
        Assert.That(KeyedNonceManager.CurrentNonceSeq(_state, TestItem.AddressA, (UInt256)5), Is.EqualTo(0UL));

    [TestCaseSource(nameof(AboveUlongMaxValues))]
    public void CurrentNonceSeq_clamps_slot_value_above_ulong_max(UInt256 storedValue)
    {
        StorageCell slot = KeyedNonceManager.StorageSlot(TestItem.AddressA, (UInt256)5);
        _state.Set(slot, storedValue);

        Assert.That(KeyedNonceManager.CurrentNonceSeq(_state, TestItem.AddressA, (UInt256)5), Is.EqualTo(ulong.MaxValue));
    }

    private static UInt256[] AboveUlongMaxValues() =>
    [
        (UInt256)ulong.MaxValue + UInt256.One,
        UInt256.MaxValue
    ];

    [Test]
    public void ConsumeNonceSet_with_empty_set_increments_account_nonce()
    {
        _state.SetNonce(TestItem.AddressA, 3);

        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, [], nonceSeq: 99);

        Assert.That(_state.GetNonce(TestItem.AddressA), Is.EqualTo(4UL), "the account nonce must be incremented, not set to nonceSeq + 1");
    }

    [Test]
    public void ConsumeNonceSet_with_key_zero_writes_its_slot()
    {
        _state.SetNonce(TestItem.AddressA, 3);

        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, [UInt256.Zero], nonceSeq: 0);

        Assert.That(KeyedNonceManager.CurrentNonceSeq(_state, TestItem.AddressA, UInt256.Zero), Is.EqualTo(1UL));
        Assert.That(_state.GetNonce(TestItem.AddressA), Is.EqualTo(3UL));
    }

    [Test]
    public void ConsumeNonceSet_at_max_nonce_seq_exhausts_every_key()
    {
        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, [(UInt256)5, (UInt256)9], nonceSeq: ulong.MaxValue);

        Assert.That(KeyedNonceManager.CurrentNonceSeq(_state, TestItem.AddressA, (UInt256)5), Is.EqualTo(ulong.MaxValue));
        Assert.That(KeyedNonceManager.CurrentNonceSeq(_state, TestItem.AddressA, (UInt256)9), Is.EqualTo(ulong.MaxValue));
        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [(UInt256)5], nonceSeq: ulong.MaxValue), Is.False);
        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [(UInt256)9], nonceSeq: ulong.MaxValue - 1), Is.False);
    }

    [Test]
    public void ConsumeNonceSet_with_keyed_values_writes_next_seq()
    {
        _state.SetNonce(TestItem.AddressA, 3);

        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, [(UInt256)5, (UInt256)9], nonceSeq: 42);

        Assert.That(KeyedNonceManager.CurrentNonceSeq(_state, TestItem.AddressA, (UInt256)5), Is.EqualTo(43UL));
        Assert.That(KeyedNonceManager.CurrentNonceSeq(_state, TestItem.AddressA, (UInt256)9), Is.EqualTo(43UL));
        Assert.That(_state.GetNonce(TestItem.AddressA), Is.EqualTo(3UL), "keyed consumption must not touch the account nonce");
    }

    [Test]
    public void IsFirstUse_transitions_true_to_false_after_consume()
    {
        Assert.That(KeyedNonceManager.IsFirstUse(_state, TestItem.AddressA, (UInt256)7), Is.True);

        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, [(UInt256)7], nonceSeq: 0);

        Assert.That(KeyedNonceManager.IsFirstUse(_state, TestItem.AddressA, (UInt256)7), Is.False);
        Assert.That(KeyedNonceManager.CurrentNonceSeq(_state, TestItem.AddressA, (UInt256)7), Is.EqualTo(1UL));
    }

    [Test]
    public void IsFirstUse_for_unused_key_zero_is_true() =>
        Assert.That(KeyedNonceManager.IsFirstUse(_state, TestItem.AddressA, UInt256.Zero), Is.True);

    [TestCaseSource(nameof(WellFormedKeySets))]
    public void AreNonceKeysWellFormed_accepts_valid_sets(UInt256[] nonceKeys) =>
        Assert.That(KeyedNonceManager.AreNonceKeysWellFormed(nonceKeys), Is.True);

    private static UInt256[][] WellFormedKeySets() =>
    [
        [],
        [UInt256.Zero],
        [UInt256.Zero, (UInt256)5],
        [(UInt256)5],
        [(UInt256)5, (UInt256)9],
        [(UInt256)1, (UInt256)2, (UInt256)3]
    ];

    [TestCaseSource(nameof(MalformedKeySets))]
    public void AreNonceKeysWellFormed_rejects_invalid_sets(UInt256[] nonceKeys) =>
        Assert.That(KeyedNonceManager.AreNonceKeysWellFormed(nonceKeys), Is.False);

    private static UInt256[][] MalformedKeySets() =>
    [
        [(UInt256)5, (UInt256)5],
        [(UInt256)9, (UInt256)5],
        [(UInt256)5, UInt256.Zero]
    ];

    [Test]
    public void IsNonceSetValid_true_when_every_key_matches_seq()
    {
        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, [(UInt256)5, (UInt256)9], nonceSeq: 41);

        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [(UInt256)5, (UInt256)9], nonceSeq: 42), Is.True);
    }

    [Test]
    public void IsNonceSetValid_false_when_a_key_mismatches()
    {
        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, [(UInt256)5], nonceSeq: 41);

        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [(UInt256)5, (UInt256)9], nonceSeq: 42), Is.False);
    }

    [TestCaseSource(nameof(MalformedKeySets))]
    public void IsNonceSetValid_false_for_malformed_sets(UInt256[] nonceKeys) =>
        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, nonceKeys, nonceSeq: 0), Is.False);

    [Test]
    public void IsNonceSetValid_at_max_nonce_seq_requires_every_key_unused()
    {
        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, [(UInt256)5], nonceSeq: 0);

        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [(UInt256)7, (UInt256)9], nonceSeq: ulong.MaxValue), Is.True);
        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [(UInt256)5, (UInt256)9], nonceSeq: ulong.MaxValue), Is.False);
    }

    [Test]
    public void IsNonceSetValid_rejects_a_key_at_max_from_a_sequential_use()
    {
        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, [(UInt256)5], nonceSeq: ulong.MaxValue - 1);

        Assert.That(KeyedNonceManager.CurrentNonceSeq(_state, TestItem.AddressA, (UInt256)5), Is.EqualTo(ulong.MaxValue));
        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [(UInt256)5], nonceSeq: ulong.MaxValue), Is.False);
    }

    [Test]
    public void IsNonceSetValid_requires_the_nonce_manager_code_only_for_keyed_sets([Values] bool managerAbsent)
    {
        _state.DeleteAccount(Eip8250Constants.NonceManagerAddress);
        if (!managerAbsent)
        {
            _state.CreateAccount(Eip8250Constants.NonceManagerAddress, UInt256.Zero, 1);
            _state.InsertCode(Eip8250Constants.NonceManagerAddress, Prepare.EvmCode.Op(Instruction.STOP).Done, Spec);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [(UInt256)5], nonceSeq: 0), Is.False);
            Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [], nonceSeq: 0), Is.True);
        }
    }

    [Test]
    public void IsNonceSetValid_for_empty_set_matches_the_account_nonce()
    {
        _state.SetNonce(TestItem.AddressA, 4);

        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [], nonceSeq: 4), Is.True);
        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [], nonceSeq: 5), Is.False);
        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [UInt256.Zero], nonceSeq: 4), Is.False);
    }

    [Test]
    public void IsNonceSetValid_for_empty_set_rejects_max_nonce_seq()
    {
        _state.SetNonce(TestItem.AddressA, ulong.MaxValue);

        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [], nonceSeq: ulong.MaxValue), Is.False);
    }

    [TestCase(Eip8250Constants.MaxNonceKeys, true)]
    [TestCase(Eip8250Constants.MaxNonceKeys + 1, false)]
    public void AreNonceKeysWellFormed_enforces_the_length_upper_bound(int count, bool expected) =>
        Assert.That(KeyedNonceManager.AreNonceKeysWellFormed(StrictlyIncreasing(count)), Is.EqualTo(expected));

    [Test]
    public void IsNonceSetValid_true_at_max_nonce_seq_minus_one()
    {
        KeyedNonceManager.ConsumeNonceSet(_state, TestItem.AddressA, [(UInt256)5], nonceSeq: ulong.MaxValue - 2);

        Assert.That(KeyedNonceManager.IsNonceSetValid(_state, TestItem.AddressA, [(UInt256)5], nonceSeq: ulong.MaxValue - 1), Is.True);
    }

    /// <param name="wide">Fills the upper words too, so a batch lane carries a full 32-byte key rather than
    /// one whose high bytes a cleared buffer would supply anyway.</param>
    private static UInt256[] StrictlyIncreasing(int count, bool wide = false)
    {
        UInt256[] keys = new UInt256[count];
        for (int i = 0; i < count; i++)
        {
            keys[i] = wide
                ? new UInt256((ulong)(i + 1), 0x0f1e2d3c4b5a6978UL, 0x8796a5b4c3d2e1f0UL, 0x0102030405060708UL)
                : (UInt256)(i + 1);
        }
        return keys;
    }
}
