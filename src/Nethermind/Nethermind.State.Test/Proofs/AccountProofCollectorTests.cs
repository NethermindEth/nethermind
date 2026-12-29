// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.State.Proofs;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.Store.Test.Proofs
{
    [TestFixture, Parallelizable(ParallelScope.All)]
    public class AccountProofCollectorTests
    {
        private static AccountProof CollectProof(StateTree tree, Address address, UInt256[]? storageKeys = null)
        {
            AccountProofCollector collector = storageKeys is not null
                ? new(address, storageKeys)
                : new(address);
            tree.Accept(collector, tree.RootHash);
            return collector.BuildResult();
        }

        private static AccountProof CollectProof(StateTree tree, Address address, byte[][] storageKeys)
        {
            AccountProofCollector collector = new(address, storageKeys);
            tree.Accept(collector, tree.RootHash);
            return collector.BuildResult();
        }

        private static AccountProof CollectProof(StateTree tree, byte[] addressBytes, ValueHash256[] storageKeys)
        {
            AccountProofCollector collector = new(addressBytes, storageKeys);
            tree.Accept(collector, tree.RootHash);
            return collector.BuildResult();
        }

        [Test]
        public void Storage_keys_match_individual_hashes(
            [Values(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 31, 32, 33, 1023, 1024)] int count,
            [Values(0, 1, 2)] int collectionKind)
        {
            UInt256[] keys = new UInt256[count];
            ValueHash256[] expectedHashes = new ValueHash256[count];
            byte[][] expectedKeys = new byte[count][];
            Random random = new(42);
            byte[] bytes = new byte[32];
            for (int i = 0; i < count; i++)
            {
                random.NextBytes(bytes);
                if (i % 3 == 0) Array.Fill(bytes, (byte)(i % 2 == 0 ? 0 : 255));
                keys[i] = new UInt256(bytes, isBigEndian: true);
                expectedHashes[i] = ValueKeccak.Compute(bytes);
                expectedKeys[i] = bytes.ToArray();
            }

            IReadOnlyCollection<UInt256> storageKeys = collectionKind switch
            {
                1 => new List<UInt256>(keys),
                2 => new LinkedList<UInt256>(keys),
                _ => keys
            };
            AccountProofCollector collector = new(TestItem.AddressA, storageKeys);
            AccountProof proof = collector.BuildResult();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(collector.GetHashedStorageKeys().ToArray(), Is.EqualTo(expectedHashes));
                Assert.That(collector.HashedAddress, Is.EqualTo(ValueKeccak.Compute(TestItem.AddressA.Bytes)));
                Assert.That(proof.StorageProofs.Select(static item => item.Key), Is.EqualTo(expectedKeys));
            }
        }

        [Test]
        public void HashedAddress_WhenLengthIsInvalid_Throws([Values(0, 20, 31, 33)] int length)
        {
            byte[] address = new byte[length];
            ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(
                () => new AccountProofCollector(address, Array.Empty<byte[]>()))!;
            Assert.That(exception.ParamName, Is.EqualTo("hashedAddress"));
        }

        [Test]
        public void Packed_keys_do_not_alias_the_caller_array()
        {
            ValueHash256[] keys = [TestItem.KeccakA.ValueHash256, TestItem.KeccakB.ValueHash256, TestItem.KeccakA.ValueHash256];
            ValueHash256[] expected = [.. keys];
            byte[] address = TestItem.KeccakC.Bytes.ToArray();
            AccountProofCollector collector = new(address, keys);
            keys[0] = default;
            Array.Clear(address);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(collector.GetHashedStorageKeys().ToArray(), Is.EqualTo(expected));
                Assert.That(collector.HashedAddress, Is.EqualTo(TestItem.KeccakC.ValueHash256));
            }
        }

        [Test]
        public void Packed_inputs_preserve_duplicate_slot_proofs_after_a_trie_visit()
        {
            (StateTree tree, _) = CreateTreeWithUInt256Storage();
            UInt256[] keys = [UInt256.One, UInt256.Zero, UInt256.One];
            AccountProof expected = CollectProof(tree, TestItem.AddressA, StorageKeyZeroAndOne);
            AccountProofCollector collector = new(TestItem.AddressA, keys);
            ValueHash256[] hashes = collector.GetHashedStorageKeys().ToArray();

            tree.Accept(collector, tree.RootHash);
            AccountProof actual = collector.BuildResult();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(collector.GetHashedStorageKeys().ToArray(), Is.EqualTo(hashes));
                Assert.That(actual.StorageProofs.Select(static item => item.Key), Is.EqualTo(keys.Select(static key => key.ToBigEndian())));
                Assert.That(actual.StorageProofs[0].Proof, Is.EqualTo(expected.StorageProofs[1].Proof));
                Assert.That(actual.StorageProofs[1].Proof, Is.EqualTo(expected.StorageProofs[0].Proof));
                Assert.That(actual.StorageProofs[2].Proof, Is.EqualTo(expected.StorageProofs[1].Proof));
                Assert.That(actual.StorageProofs[0].Value!.Value.ToArray(), Is.EqualTo(expected.StorageProofs[1].Value!.Value.ToArray()));
                Assert.That(actual.StorageProofs[1].Value!.Value.ToArray(), Is.EqualTo(expected.StorageProofs[0].Value!.Value.ToArray()));
                Assert.That(actual.StorageProofs[2].Value!.Value.ToArray(), Is.EqualTo(expected.StorageProofs[1].Value!.Value.ToArray()));
            }
        }

        [Test]
        public void Batch_storage_proofs_match_single_slot_proofs([Values(2, 3, 4, 5, 64, 300)] int count)
        {
            const ulong slots = 4096;
            IDb memDb = new MemDb();
            StorageTree storageTree = new(new RawScopedTrieStore(new TestNodeStorage(memDb), TestItem.AddressA.ToAccountPath.ToCommitment()), Keccak.EmptyTreeHash, LimboLogs.Instance);
            byte[] value = new byte[8];
            for (ulong i = 0; i < slots; i++)
            {
                BinaryPrimitives.WriteUInt64BigEndian(value, i + 1);
                storageTree.Set(new UInt256(i), value);
            }
            storageTree.Commit();
            StateTree tree = new(new RawScopedTrieStore(new TestNodeStorage(memDb)), LimboLogs.Instance);
            tree.Set(TestItem.AddressA, Build.An.Account.WithBalance(1).WithStorageRoot(storageTree.RootHash).TestObject);
            tree.Set(TestItem.AddressB, Build.An.Account.WithBalance(2).TestObject);
            tree.Commit();

            // Every even request is a slot in the trie, an odd one may be absent, and the last repeats the first.
            Random random = new(count);
            byte[] sample = new byte[sizeof(ulong)];
            UInt256[] keys = new UInt256[count];
            for (int i = 0; i < count - 1; i++)
            {
                random.NextBytes(sample);
                keys[i] = new UInt256(BinaryPrimitives.ReadUInt64LittleEndian(sample) % (i % 2 == 0 ? slots : slots * 2));
            }
            keys[^1] = keys[0];

            AccountProof batch = CollectProof(tree, TestItem.AddressA, keys);

            using (Assert.EnterMultipleScope())
            {
                for (int i = 0; i < count; i++)
                {
                    AccountProof single = CollectProof(tree, TestItem.AddressA, [keys[i]]);
                    Assert.That(batch.Proof, Is.EqualTo(single.Proof));
                    Assert.That(batch.StorageProofs[i].Key, Is.EqualTo(single.StorageProofs[0].Key));
                    Assert.That(batch.StorageProofs[i].Proof, Is.EqualTo(single.StorageProofs[0].Proof), $"slot {keys[i]}");
                    Assert.That(batch.StorageProofs[i].Value!.Value.ToArray(), Is.EqualTo(single.StorageProofs[0].Value!.Value.ToArray()), $"slot {keys[i]}");
                }
            }
        }

        [Test]
        public void ShouldVisit_compares_only_the_used_path_nibbles(
            [Values(0, 1, 2, 3, 5, 31, 63, 64)] int length,
            [Values] bool storage,
            [Values] bool sorted)
        {
            ValueHash256 target = TestItem.KeccakA.ValueHash256;

            // Four more keys take the request to the sorted lookup. Their first nibble differs from every path below.
            ValueHash256[] keys = sorted
                ? [target, WithFirstByteFlipped(0x80), WithFirstByteFlipped(0x40), WithFirstByteFlipped(0x20), WithFirstByteFlipped(0xC0)]
                : [target];
            AccountProofCollector collector = new(target.Bytes, keys);
            TreePathContextWithStorage context = new()
            {
                Path = new TreePath(target, length),
                Storage = storage ? Hash256.Zero : null
            };

            Assert.That(collector.ShouldVisit(context, default), Is.True);

            if (length > 0)
            {
                ValueHash256 other = target;
                other.BytesAsSpan[0] ^= 0x10;
                context = new TreePathContextWithStorage
                {
                    Path = new TreePath(other, length),
                    Storage = context.Storage
                };

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(collector.ShouldVisit(context, default), Is.False);

                    // The last nibble inside the path counts, and the first nibble after it does not.
                    Assert.That(collector.ShouldVisit(WithNibbleFlipped(length - 1), default), Is.False);
                    if (length < 64)
                        Assert.That(collector.ShouldVisit(WithNibbleFlipped(length), default), Is.True);
                }
            }

            ValueHash256 WithFirstByteFlipped(byte mask)
            {
                ValueHash256 flipped = target;
                flipped.BytesAsSpan[0] ^= mask;
                return flipped;
            }

            TreePathContextWithStorage WithNibbleFlipped(int nibble)
            {
                ReadOnlySpan<byte> masks = [0x10, 0x01];
                ValueHash256 flipped = target;
                flipped.BytesAsSpan[nibble / 2] ^= masks[nibble % 2];
                return new TreePathContextWithStorage { Path = new TreePath(flipped, length), Storage = context.Storage };
            }
        }

        [Test]
        public void ShouldVisit_throws_when_cancellation_requested()
        {
            using CancellationTokenSource cts = new();
            cts.Cancel();
            AccountProofCollector collector = new(TestItem.AddressA, Array.Empty<UInt256>(), cts.Token);

            Assert.That(() => collector.ShouldVisit(default, default), Throws.InstanceOf<OperationCanceledException>());
        }

        private static StateTree CreateTwoAccountTree(Account account1, Account account2)
        {
            StateTree tree = new();
            tree.Set(TestItem.AddressA, account1);
            tree.Set(TestItem.AddressB, account2);
            tree.Commit();
            return tree;
        }

        private static readonly string[] StorageValueHexes =
        [
            "0xab12000000000000000000000000000000000000000000000000000000000000000000000000000000",
            "0xab34000000000000000000000000000000000000000000000000000000000000000000000000000000",
            "0xab56000000000000000000000000000000000000000000000000000000000000000000000000000000",
            "0xab78000000000000000000000000000000000000000000000000000000000000000000000000000000",
            "0xab9a000000000000000000000000000000000000000000000000000000000000000000000000000000",
        ];

        /// <summary>
        /// Creates a state tree with a storage tree containing hashed key-value pairs for AddressA.
        /// </summary>
        private static (StateTree tree, IDb memDb) CreateTreeWithHashedStorage(byte[][] keys, int valueCount)
        {
            IDb memDb = new MemDb();
            IScopedTrieStore scopedTrieStore = new RawScopedTrieStore(new TestNodeStorage(memDb));
            StateTree tree = new(scopedTrieStore, LimboLogs.Instance);
            StorageTree storageTree = new(new RawScopedTrieStore(new TestNodeStorage(memDb), TestItem.AddressA.ToAccountPath.ToCommitment()), Keccak.EmptyTreeHash, LimboLogs.Instance);
            for (int i = 0; i < valueCount; i++)
            {
                storageTree.Set(Keccak.Compute(keys[i]).Bytes, Rlp.Encode(Bytes.FromHexString(StorageValueHexes[i])));
            }
            storageTree.Commit();
            Account account1 = Build.An.Account.WithBalance(1).WithStorageRoot(storageTree.RootHash).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            tree.Set(TestItem.AddressA, account1);
            tree.Set(TestItem.AddressB, account2);
            tree.Commit();
            return (tree, memDb);
        }

        private static void AssertNonExistingAccountProof(AccountProof proof, Address expectedAddress, int? expectedProofLength = null)
        {
            using (Assert.EnterMultipleScope())
            {
                if (expectedProofLength is { } len)
                {
                    Assert.That(proof.Proof, Has.Length.EqualTo(len));
                }
                Assert.That(proof.Address, Is.EqualTo(expectedAddress));
                Assert.That(proof.CodeHash, Is.EqualTo(Hash256.Zero));
                Assert.That(proof.StorageRoot, Is.EqualTo(Hash256.Zero));
                Assert.That(proof.Balance, Is.EqualTo(UInt256.Zero));
                Assert.That(proof.StorageProofs[0].Value, Is.SequenceEqualTo(new byte[] { 0 }));
                Assert.That(proof.StorageProofs[1].Value, Is.SequenceEqualTo(new byte[] { 0 }));
                Assert.That(proof.StorageProofs[2].Value, Is.SequenceEqualTo(new byte[] { 0 }));
            }
        }

        [Test]
        public void Non_existing_account_is_valid()
        {
            StateTree tree = new();
            AccountProofCollector accountProofCollector = new(TestItem.AddressA, new UInt256[] { 1, 2, 3 });
            tree.Accept(accountProofCollector, tree.RootHash);
            AccountProof proof = accountProofCollector.BuildResult();
            AssertNonExistingAccountProof(proof, TestItem.AddressA);
        }

        [Test]
        public void Non_existing_account_is_valid_on_non_empty_tree_with_branch_without_matching_child()
        {
            StateTree tree = new();

            Account account1 = Build.An.Account.WithBalance(1).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            tree.Set(TestItem.AddressA, account1);
            tree.Set(TestItem.AddressB, account2);
            tree.Commit();

            AccountProofCollector accountProofCollector = new(TestItem.AddressC, new UInt256[] { 1, 2, 3 });
            tree.Accept(accountProofCollector, tree.RootHash);
            AccountProof proof = accountProofCollector.BuildResult();
            AssertNonExistingAccountProof(proof, TestItem.AddressC, expectedProofLength: 1);
        }

        [Test]
        public void Non_existing_account_is_valid_even_when_leaf_is_the_last_part_of_the_proof()
        {
            StateTree tree = new();

            Account account1 = Build.An.Account.WithBalance(1).TestObject;
            tree.Set(TestItem.AddressA, account1);
            tree.Commit();

            AccountProofCollector accountProofCollector = new(TestItem.AddressC, new UInt256[] { 1, 2, 3 });
            tree.Accept(accountProofCollector, tree.RootHash);
            AccountProof proof = accountProofCollector.BuildResult();
            AssertNonExistingAccountProof(proof, TestItem.AddressC, expectedProofLength: 1);
        }

        [Test]
        public void Non_existing_account_is_valid_even_when_extension_on_the_way_is_not_fully_matched()
        {
            // extension for a & b of the same length as for the c & d
            byte[] a = Bytes.FromHexString("0xeeeeeeeeeeeeeeeeeeeeeeee0eeeeeeeeeeeeeeeee1111111111111111111111");
            _ = Bytes.FromHexString("0xeeeeeeeeeeeeeeeeeeeeeeee0eeeeeeeeeeeeeeeee2222222222222222222222");
            // but the extensions themselves have a difference in the middle (0 instead of e)
            byte[] c = Bytes.FromHexString("0xeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee3333333333333333333333");
            byte[] d = Bytes.FromHexString("0xeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee4444444444444444444444");

            StateTree tree = new();

            // we ensure that accounts a and b do not exist in the trie
            Account account = Build.An.Account.WithBalance(1).TestObject;
            tree.Set(c.AsSpan(), Rlp.Encode(account.WithChangedBalance(3)));
            tree.Set(d.AsSpan(), Rlp.Encode(account.WithChangedBalance(4)));
            tree.Commit();

            // now wer are looking for a trying to trick the code to think that the extension of c and d is a good match
            // if everything is ok the proof length of 1 is enough since the extension from the root is not matched
            AccountProofCollector accountProofCollector = new(a);
            tree.Accept(accountProofCollector, tree.RootHash);
            AccountProof proof = accountProofCollector.BuildResult();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(proof.Proof, Has.Length.EqualTo(1));

                // and because the account does not exist, the balance should be 0
                Assert.That(proof.Balance, Is.EqualTo(UInt256.Zero));
            }
        }

        [Test]
        public void Addresses_are_correct()
        {
            Account account1 = Build.An.Account.WithBalance(1).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            StateTree tree = CreateTwoAccountTree(account1, account2);

            AccountProof proof = CollectProof(tree, TestItem.AddressA);
            Assert.That(proof.Address, Is.EqualTo(TestItem.AddressA));

            AccountProof proof2 = CollectProof(tree, TestItem.AddressB);
            Assert.That(proof2.Address, Is.EqualTo(TestItem.AddressB));
        }

        [Test]
        public void Balance_is_correct()
        {
            Account account1 = Build.An.Account.WithBalance(1).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            StateTree tree = CreateTwoAccountTree(account1, account2);

            AccountProof proof = CollectProof(tree, TestItem.AddressA);
            Assert.That(proof.Balance, Is.EqualTo(UInt256.One));

            AccountProof proof2 = CollectProof(tree, TestItem.AddressB);
            Assert.That(proof2.Balance, Is.EqualTo(UInt256.One + 1));
        }

        [Test]
        public void Code_hash_is_correct()
        {
            byte[] code = new byte[] { 1, 2, 3 };
            Account account1 = Build.An.Account.WithBalance(1).WithCode(code).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            StateTree tree = CreateTwoAccountTree(account1, account2);

            AccountProof proof = CollectProof(tree, TestItem.AddressA);
            Assert.That(proof.CodeHash, Is.EqualTo(account1.CodeHash));

            AccountProof proof2 = CollectProof(tree, TestItem.AddressB);
            Assert.That(proof2.CodeHash, Is.EqualTo(Keccak.OfAnEmptyString));
        }

        [Test]
        public void Nonce_is_correct()
        {
            Account account1 = Build.An.Account.WithBalance(1).WithNonce(1UL).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            StateTree tree = CreateTwoAccountTree(account1, account2);

            AccountProof proof = CollectProof(tree, TestItem.AddressA);
            Assert.That(proof.Nonce, Is.EqualTo(account1.Nonce));

            AccountProof proof2 = CollectProof(tree, TestItem.AddressB);
            Assert.That(proof2.Nonce, Is.EqualTo(0UL));
        }

        [Test]
        public void Storage_root_is_correct()
        {
            Account account1 = Build.An.Account.WithBalance(1).WithStorageRoot(TestItem.KeccakA).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            StateTree tree = CreateTwoAccountTree(account1, account2);

            AccountProof proof = CollectProof(tree, TestItem.AddressA);
            Assert.That(proof.StorageRoot, Is.EqualTo(TestItem.KeccakA));

            AccountProof proof2 = CollectProof(tree, TestItem.AddressB);
            Assert.That(proof2.StorageRoot, Is.EqualTo(Keccak.EmptyTreeHash));
        }

        [Test]
        public void Proof_path_is_filled()
        {
            Account account1 = Build.An.Account.WithBalance(1).WithStorageRoot(TestItem.KeccakA).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            StateTree tree = CreateTwoAccountTree(account1, account2);

            AccountProof proof = CollectProof(tree, TestItem.AddressA);
            Assert.That(proof.Proof.Length, Is.EqualTo(3));
        }

        [Test]
        public void Storage_proofs_length_is_as_expected()
        {
            (StateTree tree, _) = CreateTreeWithUInt256Storage();

            AccountProof proof = CollectProof(tree, TestItem.AddressA,
                new[] { Bytes.FromHexString("0x0000000000000000000000000000000000000000000000000000000000000000"), Bytes.FromHexString("0x0000000000000000000000000000000000000000000000000000000000000001") });
            Assert.That(proof.StorageProofs.Length, Is.EqualTo(2));
        }

        [Test]
        public void Missing_state_root_fails_the_proof()
        {
            MissingTrieNodeException exception = Assert.Throws<MissingTrieNodeException>(() => new StateTree().Accept(new AccountProofCollector(TestItem.AddressA), TestItem.KeccakA))!;

            Assert.That(exception.Hash, Is.EqualTo(TestItem.KeccakA));
        }

        [Test]
        public void Missing_storage_root_fails_the_proof_of_a_slot()
        {
            Account account1 = Build.An.Account.WithBalance(1).WithStorageRoot(TestItem.KeccakA).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            StateTree tree = CreateTwoAccountTree(account1, account2);

            MissingTrieNodeException exception = Assert.Throws<MissingTrieNodeException>(() => CollectProof(tree, TestItem.AddressA, StorageKeyZeroAndOne))!;

            Assert.That(exception.Hash, Is.EqualTo(TestItem.KeccakA));
        }

        private static (StateTree tree, IDb memDb) CreateTreeWithUInt256Storage()
        {
            IDb memDb = new MemDb();
            IScopedTrieStore scopedTrieStore = new RawScopedTrieStore(new TestNodeStorage(memDb));
            StateTree tree = new(scopedTrieStore, LimboLogs.Instance);
            StorageTree storageTree = new(new RawScopedTrieStore(new TestNodeStorage(memDb), TestItem.AddressA.ToAccountPath.ToCommitment()), Keccak.EmptyTreeHash, LimboLogs.Instance);
            storageTree.Set(UInt256.Zero, Bytes.FromHexString(StorageValueHexes[0]));
            storageTree.Set(UInt256.One, Bytes.FromHexString(StorageValueHexes[1]));
            storageTree.Commit();
            Account account1 = Build.An.Account.WithBalance(1).WithStorageRoot(storageTree.RootHash).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            tree.Set(TestItem.AddressA, account1);
            tree.Set(TestItem.AddressB, account2);
            tree.Commit();
            return (tree, memDb);
        }

        private static readonly byte[][] StorageKeyZeroAndOne =
        [
            Bytes.FromHexString("0x0000000000000000000000000000000000000000000000000000000000000000"),
            Bytes.FromHexString("0x0000000000000000000000000000000000000000000000000000000000000001")
        ];

        [Test]
        public void Storage_proofs_have_values_set()
        {
            (StateTree tree, _) = CreateTreeWithUInt256Storage();
            AccountProof proof = CollectProof(tree, TestItem.AddressA, StorageKeyZeroAndOne);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(proof.StorageProofs[0].Value?.Span.ToHexString(true), Is.EqualTo(StorageValueHexes[0]));
                Assert.That(proof.StorageProofs[1].Value?.Span.ToHexString(true), Is.EqualTo(StorageValueHexes[1]));
            }
        }

        [Test]
        public void Storage_proofs_have_keys_set()
        {
            (StateTree tree, _) = CreateTreeWithUInt256Storage();
            AccountProof proof = CollectProof(tree, TestItem.AddressA, StorageKeyZeroAndOne);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(proof.StorageProofs[0].Key!, Is.EqualTo(new byte[] { 0 }));
                Assert.That(proof.StorageProofs[1].Key!, Is.EqualTo(new byte[] { 1 }));
            }
        }

        private static readonly byte[] StorageKeyA = Bytes.FromHexString("0x000000000000000000000000000000000000000000aaaaaaaaaaaaaaaaaaaaaa");
        private static readonly byte[] StorageKeyB = Bytes.FromHexString("0x0000000000000000000000000bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");

        [Test]
        public void Storage_proofs_have_values_set_complex_setup()
        {
            byte[] c = Bytes.FromHexString("0x0000000000cccccccccccccccccccccccccccccccccccccccccccccccccccccc");
            byte[][] keys = [StorageKeyA, StorageKeyB, c];
            (StateTree tree, _) = CreateTreeWithHashedStorage(keys, 3);

            AccountProof proof = CollectProof(tree, TestItem.AddressA, keys);
            for (int i = 0; i < 3; i++)
                Assert.That(proof.StorageProofs[i].Value?.Span.ToHexString(true), Is.EqualTo(StorageValueHexes[i]));
        }

        private void Storage_proofs_have_values_set_complex_5_keys(byte[] c, byte[] d, byte[] e)
        {
            byte[][] keys = [StorageKeyA, StorageKeyB, c, d, e];
            (StateTree tree, _) = CreateTreeWithHashedStorage(keys, 5);

            AccountProof proof = CollectProof(tree, TestItem.AddressA, keys);
            for (int i = 0; i < 5; i++)
                Assert.That(proof.StorageProofs[i].Value?.Span.ToHexString(true), Is.EqualTo(StorageValueHexes[i]));
        }

        [Test]
        public void Storage_proofs_have_values_set_complex_2_setup() => Storage_proofs_have_values_set_complex_5_keys(
                Bytes.FromHexString("0x0000000000cccccccccccccccccccccccccccccccccccccccccccccccccccccc"),
                Bytes.FromHexString("0x0000000000dddddddddddddddddddddddddddddddddddddddddddddddddddddd"),
                Bytes.FromHexString("0x0000000000eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee"));

        [Test]
        public void Storage_proofs_have_values_set_complex_3_setup() => Storage_proofs_have_values_set_complex_5_keys(
                Bytes.FromHexString("0x00000000001ccccccccccccccccccccccccccccccccccccccccccccccccccccc"),
                Bytes.FromHexString("0x00000000001ddddddddddddddddddddddddddddddddddddddddddddddddddddd"),
                Bytes.FromHexString("0x00000000001eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee"));

        [Test]
        public void Storage_proofs_when_values_are_missing_setup()
        {
            byte[] c = Bytes.FromHexString("0x00000000001ccccccccccccccccccccccccccccccccccccccccccccccccccccc");
            byte[] d = Bytes.FromHexString("0x00000000001ddddddddddddddddddddddddddddddddddddddddddddddddddddd");
            byte[] e = Bytes.FromHexString("0x00000000001eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee");

            // Only set values for keys a, c, e (indices 0, 2, 4) -- b and d are missing
            byte[][] storedKeys = [StorageKeyA, c, e];
            int[] storedValueIndices = [0, 2, 4];

            IDb memDb = new MemDb();
            IScopedTrieStore scopedTrieStore = new RawScopedTrieStore(new TestNodeStorage(memDb));
            StateTree tree = new(scopedTrieStore, LimboLogs.Instance);
            StorageTree storageTree = new(new RawScopedTrieStore(new TestNodeStorage(memDb), TestItem.AddressA.ToAccountPath.ToCommitment()), Keccak.EmptyTreeHash, LimboLogs.Instance);
            for (int i = 0; i < storedKeys.Length; i++)
                storageTree.Set(Keccak.Compute(storedKeys[i]).Bytes, Rlp.Encode(Bytes.FromHexString(StorageValueHexes[storedValueIndices[i]])));
            storageTree.Commit();
            Account account1 = Build.An.Account.WithBalance(1).WithStorageRoot(storageTree.RootHash).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            tree.Set(TestItem.AddressA, account1);
            tree.Set(TestItem.AddressB, account2);
            tree.Commit();

            byte[][] queryKeys = [StorageKeyA, StorageKeyB, c, d, e];
            AccountProof proof = CollectProof(tree, TestItem.AddressA, queryKeys);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(proof.StorageProofs[0].Value?.Span.ToHexString(true) ?? "0x", Is.EqualTo(StorageValueHexes[0]));
                Assert.That(proof.StorageProofs[1].Value?.Span.ToHexString(true) ?? "0x", Is.EqualTo("0x00"));
                Assert.That(proof.StorageProofs[2].Value?.Span.ToHexString(true) ?? "0x", Is.EqualTo(StorageValueHexes[2]));
                Assert.That(proof.StorageProofs[3].Value?.Span.ToHexString(true) ?? "0x", Is.EqualTo("0x00"));
                Assert.That(proof.StorageProofs[4].Value?.Span.ToHexString(true) ?? "0x", Is.EqualTo(StorageValueHexes[4]));

                Assert.That(proof.StorageProofs[1].Proof, Has.Length.EqualTo(2));
                Assert.That(proof.StorageProofs[3].Proof, Has.Length.EqualTo(1));
            }
        }

        [Test]
        public void Shows_empty_values_when_account_is_missing()
        {
            IDb memDb = new MemDb();
            StateTree tree = new(new RawScopedTrieStore(new TestNodeStorage(memDb)), LimboLogs.Instance);
            _ = new byte[] { 1, 2, 3 };
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            tree.Set(TestItem.AddressB, account2);
            tree.Commit();

            TreeDumper dumper = new();
            tree.Accept(new NodeRecordVisitorAdapter<OldStyleTrieVisitContext>(dumper), tree.RootHash);
            Console.WriteLine(dumper.ToString());

            AccountProofCollector accountProofCollector = new(TestItem.AddressA);
            tree.Accept(accountProofCollector, tree.RootHash);
            AccountProof proof = accountProofCollector.BuildResult();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(proof.Balance, Is.EqualTo((UInt256)0));
                Assert.That(proof.Nonce, Is.EqualTo(0UL));
                Assert.That(proof.CodeHash, Is.EqualTo(Hash256.Zero));
                Assert.That(proof.StorageRoot, Is.EqualTo(Hash256.Zero));
            }
        }

        [Test]
        public void Existing_empty_account_keeps_canonical_empty_hashes()
        {
            StateTree tree = new();
            tree.Set(TestItem.AddressA, Account.TotallyEmpty);
            tree.Commit();

            AccountProofCollector accountProofCollector = new(TestItem.AddressA);
            tree.Accept(accountProofCollector, tree.RootHash);
            AccountProof proof = accountProofCollector.BuildResult();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(proof.Balance, Is.EqualTo(UInt256.Zero));
                Assert.That(proof.Nonce, Is.EqualTo(0UL));
                Assert.That(proof.CodeHash, Is.EqualTo(Keccak.OfAnEmptyString));
                Assert.That(proof.StorageRoot, Is.EqualTo(Keccak.EmptyTreeHash));
            }
        }

        [Test]
        public void Storage_proofs_have_values_set_selective_setup()
        {
            byte[] c = Bytes.FromHexString("0x00000000001ccccccccccccccccccccccccccccccccccccccccccccccccccccc");
            byte[] d = Bytes.FromHexString("0x00000000001ddddddddddddddddddddddddddddddddddddddddddddddddddddd");
            byte[] e = Bytes.FromHexString("0x00000000001eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee");

            // Store all 5 keys but only query a, c, e
            byte[][] allKeys = [StorageKeyA, StorageKeyB, c, d, e];
            (StateTree tree, _) = CreateTreeWithHashedStorage(allKeys, 5);

            byte[][] queryKeys = [StorageKeyA, c, e];
            AccountProof proof = CollectProof(tree, TestItem.AddressA, queryKeys);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(proof.StorageProofs[0].Value?.Span.ToHexString(true), Is.EqualTo(StorageValueHexes[0]));
                Assert.That(proof.StorageProofs[1].Value?.Span.ToHexString(true), Is.EqualTo(StorageValueHexes[2]));
                Assert.That(proof.StorageProofs[2].Value?.Span.ToHexString(true), Is.EqualTo(StorageValueHexes[4]));
            }
        }


        [Test]
        public void Storage_proofs_have_values_set_complex_with_inline_nodes()
        {
            IDb memDb = new MemDb();
            IScopedTrieStore scopedTrieStore = new RawScopedTrieStore(new TestNodeStorage(memDb));
            StateTree tree = new(scopedTrieStore, LimboLogs.Instance);
            StorageTree storageTree = new(new RawScopedTrieStore(new TestNodeStorage(memDb), TestItem.AddressA.ToAccountPath.ToCommitment()), Keccak.EmptyTreeHash, LimboLogs.Instance);
            // Wrap values in Rlp.Encode so the trie matches production usage (StorageTree.Set RLP-encodes by default);
            // this lets the values stay small enough to inline while keeping the leaf payload valid RLP.
            storageTree.Set(Bytes.FromHexString("1000000000000000000000000000000000000000000000000000000000000000"), Rlp.Encode(Bytes.FromHexString("aa")));
            storageTree.Set(Bytes.FromHexString("3000000000000000000000000000000000000000000000000000000000000000"), Rlp.Encode(Bytes.FromHexString("ab")));
            storageTree.Set(Bytes.FromHexString("3000000000000000000000000000000000000000000000000000000000000010"), Rlp.Encode(Bytes.FromHexString("1111111111111111111111111111111111111111111111111111111111111111")));
            storageTree.Commit();
            storageTree = new(new RawScopedTrieStore(new TestNodeStorage(memDb), TestItem.AddressA.ToAccountPath.ToCommitment()), storageTree.RootHash, LimboLogs.Instance);
            Account account1 = Build.An.Account.WithBalance(1).WithStorageRoot(storageTree.RootHash).TestObject;
            Account account2 = Build.An.Account.WithBalance(2).TestObject;
            tree.Set(TestItem.AddressA, account1);
            tree.Set(TestItem.AddressB, account2);
            tree.Commit();

            TreeDumper dumper = new();
            tree.Accept(new NodeRecordVisitorAdapter<OldStyleTrieVisitContext>(dumper), tree.RootHash);
            Console.WriteLine(dumper.ToString());

            AccountProofCollector accountProofCollector = new(
                TestItem.AddressA.ToAccountPath.ToCommitment().Bytes,
                new ValueHash256[] { new(Bytes.FromHexString("3000000000000000000000000000000000000000000000000000000000000000")) }
            );
            tree.Accept(accountProofCollector, tree.RootHash);
            AccountProof proof = accountProofCollector.BuildResult();
            Assert.That(proof.StorageProofs[0].Value?.ToHexString(), Is.EqualTo("ab"));
        }

        private class AddressWithStorage
        {
            public Address Address { get; set; } = null!;
            public StorageCell[] StorageCells { get; set; } = null!;
        }

        public static IEnumerable<string> HistoricallyFailing()
        {
            yield return @"0xe0f5c856d19fcddb0cfa2c4064ec919adafb6d80
10
storage: 90190839119413396184166530989136716919557171021730141079211746929376167847506
storage: 60280810468973099635748215219305738970151609591133611700378163748162582217500
storage: 56784196270920297582192371114849834395585818651844848895453647126336316403277
storage: 11386053319507299849984854470075872439051848133270174841462911687671544071707
storage: 16949050371107301881612419259959869481202105495086891031877022063005810823309
storage: 105439431600450810563412045613438563546051217119557933010987835252030481233747
storage: 37040886443204616993637977132610307172275531978457164685255960146037055017197
storage: 104735236760362913007298474508387658822479012968314539318185042389577739100246
storage: 108669636295405922971679648935718736204860814839538212270739579563052669465591
storage: 108107370366072374244910370819581019716912846239498832858157557821586637571375";

            yield return @"0xca1ba09d7cb9b1721ccac53fa4249bb02a42e73b
8
storage: 26591015056255940773561727274931264728284725603300833689614243940390408939488
storage: 59636747350720526261506159639489373892458167273661909165130528130031474052838
storage: 106999041675628775514034988140391089841832256464325898872971433020677893718690
storage: 26866574295138333182318663188565922833787941567587071137020724631879121967788
storage: 28092881877241495226485124166299198735773611223808245687554119868296805169797
storage: 84933130979025498209423318463450575026490316299746625277292006181668780209478
storage: 26715270868346283377335335026251601733397604213965076966634040326119506469337
storage: 51382510465573486824919678063890693013564109356622678137814928589010190821165";

            yield return @"0xd642bbcf4b1551c49c731f67f3213aa3efc87c66
10
storage: 113228680663035796763681024334681345559304969542058231169384226258298958122364
storage: 35860861552134812047842996036279056736220017564947241929791917707054732093120
storage: 52820586150044207685821363947948392442954759797151605299107327382863648053676
storage: 57769764136880055766842070521928791956350359633169796902606177082538406303438
storage: 53694035777852814230393852245000427518891756588469681045801661758298647004960
storage: 3798594443022351724432742855735217711917573391371340766076978680019981191414
storage: 45914278961934660192043383587566930347966728874794866557797715560323628836825
storage: 86468423934361980950853246580470861336081992405846211806025626285841069896350
storage: 112436656173778403373985610282509959985335412200705167310797609894568146434849
storage: 92162443411492722621002940415637079289372194606037573399727937793691328356713";

            yield return @"0xb7c8764b01b9bdb562eb94b9c770a8142fce39fb
6
storage: 73717329750280397719442433697402854575658880881377731886260787604497413625654
storage: 50195900406201868652709285130858962234301383997276891792317317427378623465986
storage: 106520478213404907526508520015705073661086771623270596068772806520925153167051
storage: 70113663947881986261655331660189759575019977222439240381827660617673604039899
storage: 56367319856030301693302216007185758915298146888787088587870229767075273274000
storage: 100752081440875945650171672492180468922677364319148698288550774159260310722987";
        }

        [TestCaseSource(nameof(HistoricallyFailing))]
        public void _Test_storage_failed_case(string historicallyFailingCase)
        {
            string splitter = historicallyFailingCase.Contains("\r\n") ? "\r\n" : "\n"; //Running Windows 11 "Environment.NewLine" was returning \r\n when in string \n was used - this may be more stable.
            string[] lines = historicallyFailingCase.Split(splitter);
            int storageCount = lines.Length - 2;

            IDb memDb = new MemDb();
            IScopedTrieStore scopedTrieStore = new RawScopedTrieStore(new TestNodeStorage(memDb));
            StateTree tree = new(scopedTrieStore, LimboLogs.Instance);

            Address address = new(Bytes.FromHexString(lines[0]));
            int accountIndex = int.Parse(lines[1]);
            UInt256[] indexes = new UInt256[storageCount];
            for (int j = 0; j < storageCount; j++)
            {
                indexes[j] = UInt256.Parse(lines[j + 2].Replace("storage: ", string.Empty));
            }

            AddressWithStorage addressWithStorage = new();
            addressWithStorage.StorageCells = new StorageCell[storageCount];
            addressWithStorage.Address = address;

            StorageTree storageTree = new(new RawScopedTrieStore(new TestNodeStorage(memDb), address.ToAccountPath.ToCommitment()), Keccak.EmptyTreeHash, LimboLogs.Instance);
            for (int j = 0; j < storageCount; j++)
            {
                UInt256 index = UInt256.Parse(lines[j + 2].Replace("storage: ", string.Empty));
                StorageCell storageCell = new(address, index);
                addressWithStorage.StorageCells[j] = storageCell;
                byte[] rawKey = new byte[32];
                addressWithStorage.StorageCells[j].Index.ToBigEndian(rawKey);
                TestContext.Out.WriteLine($"Set {Keccak.Compute(rawKey).Bytes.ToHexString()}");
                storageTree.Set(addressWithStorage.StorageCells[j].Index, new byte[] { 1 });
                storageTree.UpdateRootHash();
                storageTree.Commit();
            }

            Account account = Build.An.Account.WithBalance((UInt256)accountIndex).WithStorageRoot(storageTree.RootHash).TestObject;
            tree.Set(addressWithStorage.Address, account);

            tree.UpdateRootHash();
            tree.Commit();

            TreeDumper treeDumper = new();
            tree.Accept(new NodeRecordVisitorAdapter<OldStyleTrieVisitContext>(treeDumper), tree.RootHash);
            TestContext.Out.WriteLine(treeDumper.ToString());

            AccountProofCollector collector = new(address, indexes);
            tree.Accept(collector, tree.RootHash);

            AccountProof accountProof = collector.BuildResult();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(accountProof.Address, Is.EqualTo(address));
                Assert.That(accountProof.Balance, Is.EqualTo((UInt256)accountIndex));
                Assert.That(accountProof.Nonce, Is.EqualTo(0UL));
                Assert.That(accountProof.CodeHash, Is.EqualTo(Keccak.OfAnEmptyString));
            }
            if (accountIndex != 0) Assert.That(accountProof.StorageRoot, Is.Not.EqualTo(Keccak.EmptyTreeHash));
            Assert.That(accountProof.StorageProofs.Length, Is.EqualTo(accountIndex));

            for (int j = 0; j < accountProof.StorageProofs.Length; j++)
            {
                TrieNode node = new(NodeType.Unknown, accountProof.StorageProofs[j].Proof.Last());
                node.ResolveNode(new RawScopedTrieStore(new TestNodeStorage(memDb)), TreePath.Empty);
                if (node.Value.Length != 1)
                {
                    TestContext.Out.WriteLine($"{j}");
                    // throw new InvalidDataException($"{j}");
                }
            }
        }

        [Test]
        public void Storage_proof_ends_in_the_branch_that_embeds_a_short_leaf()
        {
            // The hashed slots share their first 8 nibbles (0x21036f8c), so both leaves sit at depth 9 where their RLP is
            // under 32 bytes and each is embedded in the branch instead of being referenced by hash.
            Address address = TestItem.AddressA;
            UInt256[] keys =
            [
                UInt256.Parse("48523752242879508828440976935553665377449459776893266580303076491490339549259"),
                UInt256.Parse("111441116583694579330994579543328952341102629710800874549520941775158004606487")
            ];
            IDb memDb = new MemDb();
            StateTree tree = new(new RawScopedTrieStore(new TestNodeStorage(memDb)), LimboLogs.Instance);
            StorageTree storageTree = new(new RawScopedTrieStore(new TestNodeStorage(memDb), address.ToAccountPath.ToCommitment()), Keccak.EmptyTreeHash, LimboLogs.Instance);
            foreach (UInt256 key in keys) storageTree.Set(key, [1]);
            storageTree.UpdateRootHash();
            storageTree.Commit();
            tree.Set(address, Build.An.Account.TestObject.WithChangedStorageRoot(storageTree.RootHash));
            tree.UpdateRootHash();
            tree.Commit();

            AccountProof accountProof = CollectProof(tree, address, keys);

            for (int j = 0; j < keys.Length; j++)
            {
                byte[] indexBytes = new byte[32];
                keys[j].ToBigEndian(indexBytes);
                TrieNode node = new(NodeType.Unknown, accountProof.StorageProofs[j].Proof.Last());
                node.ResolveNode(null!, TreePath.Empty);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(node.IsBranch, Is.True);
                    Assert.That(FindEmbeddedLeaf(node, Keccak.Compute(indexBytes).Bytes).Value, Is.SequenceEqualTo(new byte[] { 1 }));
                }
            }
        }

        /// <summary>
        /// Finds the leaf for <paramref name="hashedKey"/> embedded in <paramref name="branch"/>, or returns the branch when there is none.
        /// </summary>
        private static TrieNode FindEmbeddedLeaf(TrieNode branch, ReadOnlySpan<byte> hashedKey)
        {
            byte[] keyNibbles = Nibbles.BytesToNibbleBytes(hashedKey);
            for (int i = 0; i < 16; i++)
            {
                if (branch.IsChildNull(i) || branch.GetChildHashAsValueKeccak(i, out _)) continue;
                TreePath path = TreePath.Empty;
                TrieNode child = branch.GetChild(NullTrieNodeResolver.Instance, ref path, i)!;
                child.ResolveNode(NullTrieNodeResolver.Instance, path);
                if (child.IsLeaf && keyNibbles.AsSpan().EndsWith(child.Key) && keyNibbles[^(child.Key!.Length + 1)] == i) return child;
            }

            return branch;
        }

        [Test]
        public void Chaotic_test()
        {
            const int accountsCount = 100;

            CryptoRandom random = new();
            List<AddressWithStorage> addressesWithStorage = [];

            for (int i = 0; i < accountsCount; i++)
            {
                AddressWithStorage addressWithStorage = new();
                addressWithStorage.StorageCells = new StorageCell[i];
                byte[] addressBytes = random.GenerateRandomBytes(20);
                addressWithStorage.Address = new Address(addressBytes);

                for (int j = 0; j < i; j++)
                {
                    byte[] storageIndex = random.GenerateRandomBytes(32);
                    UInt256 index = new(storageIndex);
                    StorageCell storageCell = new(addressWithStorage.Address, index);
                    addressWithStorage.StorageCells[j] = storageCell;
                }

                addressesWithStorage.Add(addressWithStorage);
            }

            IDb memDb = new MemDb();
            IScopedTrieStore scopedTrieStore = new RawScopedTrieStore(new TestNodeStorage(memDb));
            StateTree tree = new(scopedTrieStore, LimboLogs.Instance);

            for (int i = 0; i < accountsCount; i++)
            {
                Account account = Build.An.Account.WithBalance((UInt256)i).TestObject;
                StorageTree storageTree = new(new RawScopedTrieStore(new TestNodeStorage(memDb), addressesWithStorage[i].Address.ToAccountPath.ToCommitment()), Keccak.EmptyTreeHash, LimboLogs.Instance);
                for (int j = 0; j < i; j++)
                {
                    storageTree.Set(addressesWithStorage[i].StorageCells[j].Index, new byte[1] { 1 });
                }

                storageTree.UpdateRootHash();
                storageTree.Commit();

                account = account.WithChangedStorageRoot(storageTree.RootHash);
                tree.Set(addressesWithStorage[i].Address, account);
            }

            tree.UpdateRootHash();
            tree.Commit();

            for (int i = 0; i < accountsCount; i++)
            {
                AccountProofCollector collector = new(addressesWithStorage[i].Address, addressesWithStorage[i].StorageCells.Select(static sc => sc.Index).ToArray());
                tree.Accept(collector, tree.RootHash);

                AccountProof accountProof = collector.BuildResult();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(accountProof.Address, Is.EqualTo(addressesWithStorage[i].Address));
                    Assert.That(accountProof.Balance, Is.EqualTo((UInt256)i));
                    Assert.That(accountProof.Nonce, Is.EqualTo(0UL));
                    Assert.That(accountProof.CodeHash, Is.EqualTo(Keccak.OfAnEmptyString));
                }
                if (i != 0) Assert.That(accountProof.StorageRoot, Is.Not.EqualTo(Keccak.EmptyTreeHash));
                Assert.That(accountProof.StorageProofs.Length, Is.EqualTo(i));

                for (int j = 0; j < i; j++)
                {
                    byte[] indexBytes = new byte[32];
                    addressesWithStorage[i].StorageCells[j].Index.ToBigEndian(indexBytes.AsSpan());
                    Assert.That(accountProof.StorageProofs[j].Key!, Is.EqualTo(indexBytes), $"{i} {j}");

                    TrieNode node = new(NodeType.Unknown, accountProof.StorageProofs[j].Proof.Last());
                    node.ResolveNode(null!, TreePath.Empty);
                    if (node.IsBranch) node = FindEmbeddedLeaf(node, Keccak.Compute(indexBytes).Bytes);
                    // TestContext.Write($"|[{i},{j}]");
                    if (node.Value.Length != 1)
                    {
                        TestContext.Out.WriteLine();
                        TestContext.Out.WriteLine(addressesWithStorage[i].Address);
                        TestContext.Out.WriteLine(i);
                        foreach (StorageCell storageCell in addressesWithStorage[i].StorageCells)
                        {
                            TestContext.Out.WriteLine("storage: " + storageCell.Index);
                        }
                    }

                    Assert.That(node.Value, Is.SequenceEqualTo(new byte[] { 1 }));
                }
            }
        }
    }
}
