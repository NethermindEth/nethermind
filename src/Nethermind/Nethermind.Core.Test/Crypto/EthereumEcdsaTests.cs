// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Serialization.Rlp;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Core.Test.Crypto
{
    [TestFixture]
    public class EthereumEcdsaTests
    {
        [Test]
        public void Verified_recovery_lookup_checks_every_input([Values(1, 64, 65, 100)] int count)
        {
            byte[] messages = new byte[count * 32];
            byte[] signatures = new byte[count * 64];
            byte[] ids = new byte[count];
            byte[] keys = new byte[count * 64];
            Random random = new(42);
            random.NextBytes(messages);
            random.NextBytes(signatures);
            random.NextBytes(keys);
            VerifiedRecoveries recoveries = new(messages, signatures, ids, keys);
            Span<byte> actual = stackalloc byte[64];
            for (int i = 0; i < count; i++)
            {
                byte[] signature = signatures.AsSpan(i * 64, 64).ToArray();
                signature[63] ^= 1;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(recoveries.TryGetKey(signature, ids[i], messages.AsSpan(i * 32, 32), actual), Is.False);
                    Assert.That(recoveries.TryGetKey(signatures.AsSpan(i * 64, 64), (byte)(ids[i] ^ 1), messages.AsSpan(i * 32, 32), actual), Is.False);
                    Assert.That(recoveries.TryGetKey(signatures.AsSpan(i * 64, 64), ids[i], messages.AsSpan(i * 32, 32), actual), Is.True);
                    Assert.That(actual.ToArray(), Is.EqualTo(keys.AsSpan(i * 64, 64).ToArray()));
                }
            }

            for (int i = count - 1; i >= 0; i--)
            {
                byte[] message = messages.AsSpan(i * 32, 32).ToArray();
                byte[] signature = signatures.AsSpan(i * 64, 64).ToArray();
                bool found = recoveries.TryGetKey(signature, 0, message, actual);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(found, Is.True);
                    Assert.That(actual.ToArray(), Is.EqualTo(keys.AsSpan(i * 64, 64).ToArray()));
                    Assert.That(recoveries.TryGetKey(signature, 1, message, actual), Is.False);
                }
                message[0] ^= 1;
                Assert.That(recoveries.TryGetKey(signature, 0, message, actual), Is.False);
                message[0] ^= 1;
                signature[0] ^= 1;
                Assert.That(recoveries.TryGetKey(signature, 0, message, actual), Is.False);
                signature[0] ^= 1;
                signature[63] ^= 1;
                Assert.That(recoveries.TryGetKey(signature, 0, message, actual), Is.False);
            }
        }

        public static IEnumerable<(string, Transaction)> TestCaseSources()
        {
            yield return ("legacy", Build.A.Transaction.SignedAndResolved().TestObject);
            yield return ("access list", Build.A.Transaction.WithChainId(TestBlockchainIds.ChainId).WithType(TxType.AccessList).SignedAndResolved().TestObject);
        }

        /// <summary>On these chains 2 * chainId + 35 or + 36 wraps around a ulong onto 27 or 28.</summary>
        [TestCase((1ul << 63) - 4)]
        [TestCase(ulong.MaxValue - 3)]
        public void Pre_eip155_legacy_signature_recovers_without_chain_id_on_large_chain_ids(ulong chainId)
        {
            PrivateKey key = Build.A.PrivateKey.TestObject;
            Transaction tx = Build.A.Transaction.WithType(TxType.Legacy).WithChainId(null).TestObject;
            EthereumEcdsa ecdsa = new(chainId);
            ecdsa.Sign(key, tx, isEip155Enabled: false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tx.Signature!.V, Is.EqualTo(27).Or.EqualTo(28));
                Assert.That(ecdsa.RecoverAddress(tx), Is.EqualTo(key.Address));
            }
        }

        [TestCase(EthereumEcdsaExtensions.MaxEip155ChainId, true)]
        [TestCase(EthereumEcdsaExtensions.MaxEip155ChainId + 2, false)]
        [TestCase(1ul << 63, false)]
        public void Eip155_legacy_signature_round_trips_or_fails_on_large_chain_ids(ulong chainId, bool representable)
        {
            PrivateKey key = Build.A.PrivateKey.TestObject;
            Transaction tx = Build.A.Transaction.WithType(TxType.Legacy).WithChainId(null).TestObject;
            EthereumEcdsa ecdsa = new(chainId);

            if (!representable)
            {
                Assert.That(() => ecdsa.Sign(key, tx), Throws.TypeOf<OverflowException>());
                return;
            }

            ecdsa.Sign(key, tx);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tx.Signature!.ChainId, Is.EqualTo(chainId));
                Assert.That(ecdsa.RecoverAddress(tx), Is.EqualTo(key.Address));
            }
        }

        [TestCase(EthereumEcdsaExtensions.MaxEip155ChainId, true, ulong.MaxValue - 1)]
        [TestCase(EthereumEcdsaExtensions.MaxEip155ChainId, false, ulong.MaxValue - 2)]
        [TestCase((ulong.MaxValue - 35) / 2, false, ulong.MaxValue)]
        public void CalculateV_at_the_largest_chain_ids(ulong chainId, bool addParity, ulong expected)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(EthereumEcdsaExtensions.CalculateV(chainId, addParity), Is.EqualTo(expected));
                Assert.That(EthereumEcdsaExtensions.TryCalculateV(chainId, addParity, out ulong v), Is.True);
                Assert.That(v, Is.EqualTo(expected));
            }
        }

        [TestCase((ulong.MaxValue - 35) / 2, true)]
        [TestCase((ulong.MaxValue - 35) / 2 + 1, false)]
        [TestCase(ulong.MaxValue, false)]
        public void CalculateV_throws_where_no_v_fits(ulong chainId, bool addParity)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => EthereumEcdsaExtensions.CalculateV(chainId, addParity), Throws.TypeOf<OverflowException>());
                Assert.That(EthereumEcdsaExtensions.TryCalculateV(chainId, addParity, out _), Is.False);
            }
        }

        [TestCaseSource(nameof(TestCaseSources))]
        public void Signature_verify_test((string Name, Transaction Tx) testCase)
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            ecdsa.Verify(testCase.Tx.SenderAddress!, testCase.Tx);
        }

        /// <summary>
        /// The wire-bytes recovery must agree with the re-encoding one on every transaction shape, including the
        /// legacy EIP-155 chain id triplet and a pre-155 signature that carries none.
        /// </summary>
        /// <remarks>
        /// With <paramref name="useSignatureChainId"/> the recovering instance runs on another chain, as a stateless
        /// guest does when the spec skips chain id validation, so only the signature's own chain id recovers the key.
        /// </remarks>
        [TestCase(TxType.Legacy, true)]
        [TestCase(TxType.Legacy, false)]
        [TestCase(TxType.Legacy, true, true)]
        [TestCase(TxType.AccessList, true)]
        [TestCase(TxType.EIP1559, true)]
        [TestCase(TxType.EIP1559, true, true)]
        [TestCase(TxType.Blob, true)]
        [TestCase(TxType.SetCode, true)]
        [TestCase(TxType.Legacy, true, false, 2048)]
        [TestCase(TxType.EIP1559, true, false, 2048)]
        public void TryRecoverPublicKey_from_the_encoding_matches_recovery_from_the_transaction(
            TxType txType, bool eip155, bool useSignatureChainId = false, int dataLength = 0)
        {
            PrivateKey key = Build.A.PrivateKey.TestObject;
            Transaction tx = BuildSigned(txType, key, eip155, dataLength);
            EthereumEcdsa ecdsa = new(useSignatureChainId ? BlockchainIds.Sepolia : TestBlockchainIds.ChainId);

            byte[] encoded = TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping);
            Span<byte> recovered = stackalloc byte[PublicKey.PrefixedLengthInBytes];

            bool result = ecdsa.TryRecoverPublicKey(tx, encoded, recovered, useSignatureChainId);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.True);
                Assert.That(recovered, Is.SequenceEqualTo(ecdsa.RecoverPublicKey(tx, useSignatureChainId)!.PrefixedBytes));
                Assert.That(PublicKey.ComputeAddress(recovered[1..]), Is.EqualTo(key.Address));
                Assert.That(ecdsa.RecoverAddress(tx, encoded, useSignatureChainId), Is.EqualTo(key.Address));
            }
        }

        public enum Malformation { WrongTypeByte, Empty, ByteString }

        /// <summary>Bytes the signed payload cannot be located in fall back to encoding the transaction.</summary>
        [TestCase(TxType.EIP1559, Malformation.WrongTypeByte)]
        [TestCase(TxType.EIP1559, Malformation.Empty)]
        [TestCase(TxType.EIP1559, Malformation.ByteString)]
        [TestCase(TxType.Legacy, Malformation.Empty)]
        [TestCase(TxType.Legacy, Malformation.ByteString)]
        public void TryRecoverPublicKey_falls_back_to_encoding_when_the_payload_cannot_be_located(TxType txType, Malformation malformation)
        {
            EthereumEcdsa ecdsa = new(TestBlockchainIds.ChainId);
            PrivateKey key = Build.A.PrivateKey.TestObject;
            Transaction tx = BuildSigned(txType, key, eip155: true);
            byte[] typePrefix = txType == TxType.Legacy ? [] : [(byte)txType];

            byte[] encoded = malformation switch
            {
                Malformation.WrongTypeByte => [(byte)TxType.AccessList, .. TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping)[1..]],
                Malformation.Empty => [],
                _ => [.. typePrefix, Rlp.EmptyByteArrayByte],
            };
            Span<byte> recovered = stackalloc byte[PublicKey.PrefixedLengthInBytes];

            using (Assert.EnterMultipleScope())
            {
                Assert.That(TxDecoder.TryGetSignedPayload(encoded, txType, out _), Is.False);
                Assert.That(ecdsa.TryRecoverPublicKey(tx, encoded, recovered), Is.True);
                Assert.That(PublicKey.ComputeAddress(recovered[1..]), Is.EqualTo(key.Address));
            }
        }

        [Test]
        public void TryRecoverPublicKey_over_another_transactions_encoding_recovers_a_different_sender()
        {
            EthereumEcdsa ecdsa = new(TestBlockchainIds.ChainId);
            Transaction tx = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
            Transaction other = Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject;
            Span<byte> recovered = stackalloc byte[PublicKey.PrefixedLengthInBytes];

            byte[] otherEncoded = TxDecoder.Instance.Encode(other, RlpBehaviors.SkipTypedWrapping);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ecdsa.TryRecoverPublicKey(tx, otherEncoded, recovered), Is.True);
                Assert.That(PublicKey.ComputeAddress(recovered[1..]), Is.Not.EqualTo(tx.SenderAddress));
            }
        }

        private static Transaction BuildSigned(TxType txType, PrivateKey key, bool eip155, int dataLength = 0)
        {
            TransactionBuilder<Transaction> builder = Build.A.Transaction.WithType(txType).WithChainId(TestBlockchainIds.ChainId);

            if (dataLength > 0) builder = builder.WithData(new byte[dataLength]);

            if (txType == TxType.Blob) builder = builder.WithBlobVersionedHashes(1).WithMaxFeePerBlobGas(1);
            if (txType == TxType.SetCode) builder = builder.WithAuthorizationCodeIfAuthorizationListTx();

            Transaction tx = builder.TestObject;
            new EthereumEcdsa(TestBlockchainIds.ChainId).Sign(key, tx, isEip155Enabled: eip155);
            return tx;
        }

        [Test]
        public void EnsureSenderCacheCapacity_only_grows_and_the_grown_cache_serves_ingress_recoveries()
        {
            int before = EthereumEcdsaExtensions.SenderCacheCapacity;
            EthereumEcdsaExtensions.EnsureSenderCacheCapacity(before / 2);
            int afterShrinkRequest = EthereumEcdsaExtensions.SenderCacheCapacity;
            EthereumEcdsaExtensions.EnsureSenderCacheCapacity(before * 2);

            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            Transaction tx = Build.A.Transaction.WithNonce(0xCAC4E00UL).TestObject;
            ecdsa.Sign(TestItem.PrivateKeyA, tx, true);
            Address? recovered = ecdsa.RecoverAddress(tx);
            // Recovers nothing itself: only a hit in the grown cache returns the sender.
            Address? cached = NonRecoveringEcdsa(ecdsa.ChainId).RecoverAddress(tx);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(afterShrinkRequest, Is.EqualTo(before));
                Assert.That(EthereumEcdsaExtensions.SenderCacheCapacity, Is.EqualTo(before * 2));
                Assert.That(recovered, Is.EqualTo(TestItem.PrivateKeyA.Address));
                Assert.That(cached, Is.EqualTo(TestItem.PrivateKeyA.Address));
            }
        }

        [Test]
        public void Verify_returns_false_for_unsigned_transaction()
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            Transaction tx = Build.A.Transaction.TestObject;

            Assert.That(ecdsa.Verify(TestItem.AddressA, tx), Is.False);
        }

        [Test]
        public void Signature_test_sepolia([Values] bool eip155)
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            PrivateKey key = Build.A.PrivateKey.TestObject;
            Transaction tx = Build.A.Transaction.TestObject;
            ecdsa.Sign(key, tx, eip155);
            Address? address = ecdsa.RecoverAddress(tx);
            Assert.That(address, Is.EqualTo(key.Address));
        }

        [Test]
        public void TryRecoverAddress_recovers_sender_for_signed_transaction()
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            PrivateKey key = Build.A.PrivateKey.TestObject;
            Transaction tx = Build.A.Transaction.TestObject;
            ecdsa.Sign(key, tx);

            bool result = ecdsa.TryRecoverAddress(tx, out Address? address);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.True);
                Assert.That(address, Is.EqualTo(key.Address));
            }
        }

        [Test]
        public void TryRecoverAddress_returns_false_for_unsigned_transaction()
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            Transaction tx = Build.A.Transaction.TestObject;

            bool result = ecdsa.TryRecoverAddress(tx, out Address? address);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.False);
                Assert.That(address, Is.Null);
            }
        }

        [Test]
        public void Signature_test_sepolia_1559([Values] bool eip155)
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            PrivateKey key = Build.A.PrivateKey.TestObject;
            Transaction tx = Build.A.Transaction.WithType(TxType.EIP1559).TestObject;
            ecdsa.Sign(key, tx, eip155);
            Address? address = ecdsa.RecoverAddress(tx);
            Assert.That(address, Is.EqualTo(key.Address));
        }

        [Test]
        public void Signature_test_olympic([Values] bool isEip155Enabled)
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Mainnet);
            PrivateKey key = Build.A.PrivateKey.TestObject;
            Transaction tx = Build.A.Transaction.TestObject;
            ecdsa.Sign(key, tx, isEip155Enabled);
            Address? address = ecdsa.RecoverAddress(tx);
            Assert.That(address, Is.EqualTo(key.Address));
        }

        [TestCase(TxType.Legacy, true)]
        [TestCase(TxType.Legacy, false)]
        [TestCase(TxType.AccessList, true)]
        [TestCase(TxType.EIP1559, true)]
        public void RecoverPublicKey_transaction_recovers_signer_public_key(TxType txType, bool isEip155Enabled)
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            PrivateKey key = Build.A.PrivateKey.TestObject;
            Transaction tx = Build.A.Transaction.WithType(txType).TestObject;

            ecdsa.Sign(key, tx, isEip155Enabled);

            PublicKey? publicKey = ecdsa.RecoverPublicKey(tx);

            Assert.That(publicKey, Is.EqualTo(key.PublicKey));
        }

        [Test]
        public void Sign_generic_network()
        {
            // maybe make random id so it captures the idea that signature should work irrespective of chain
            EthereumEcdsa ecdsa = new(BlockchainIds.GenericNonRealNetwork);
            PrivateKey key = Build.A.PrivateKey.TestObject;
            Transaction tx = Build.A.Transaction.TestObject;
            ecdsa.Sign(key, tx, true);
            Address? address = ecdsa.RecoverAddress(tx);
            Assert.That(address, Is.EqualTo(key.Address));
        }

        [TestCase(TxType.EIP1559, true)]
        [TestCase(TxType.Legacy, true)]
        [TestCase(TxType.Legacy, false)]
        public void RecoverAddress_repeat_recovery_uses_sender_cache(TxType txType, bool isEip155Enabled)
        {
            // The sender cache is a process-wide static; reset it so the miss/hit sequence
            // asserted below cannot depend on what other tests recovered earlier.
            EthereumEcdsaExtensions.ClearSenderCache();

            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            PrivateKey keyA = TestItem.PrivateKeyA;
            // Unique content per case so the process-wide cache cannot collide across tests
            Transaction txA = Build.A.Transaction
                .WithType(txType)
                .WithNonce(0xBEEF00UL + (ulong)txType * 2 + (isEip155Enabled ? 1UL : 0UL))
                .TestObject;
            ecdsa.Sign(keyA, txA, isEip155Enabled);
            Address? recovered = ecdsa.RecoverAddress(txA);
            // An ecdsa that recovers nothing: only a cache hit returns the previously recovered sender
            Address? cached = NonRecoveringEcdsa(ecdsa.ChainId).RecoverAddress(txA);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(recovered, Is.EqualTo(keyA.Address));
                Assert.That(cached, Is.EqualTo(keyA.Address));
            }
        }

        /// <summary>
        /// A legacy sender recovered on pool ingress, from the transaction alone, is served from the cache when the block
        /// recovers it from its encoding.
        /// </summary>
        [Test]
        public void Legacy_sender_recovered_in_the_pool_is_served_from_the_cache_for_the_block([Values] bool isEip155Enabled)
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            Transaction tx = Build.A.Transaction
                .WithType(TxType.Legacy)
                .WithNonce(isEip155Enabled ? 0x7001UL : 0x7000UL)
                .TestObject;
            ecdsa.Sign(TestItem.PrivateKeyA, tx, isEip155Enabled);

            bool recovered = ecdsa.TryRecoverAddress(tx, out Address? poolSender);
            Address? blockSender = NonRecoveringEcdsa(ecdsa.ChainId).RecoverAddress(tx, Encode(tx));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(recovered, Is.True);
                Assert.That(poolSender, Is.EqualTo(TestItem.PrivateKeyA.Address));
                Assert.That(blockSender, Is.EqualTo(TestItem.PrivateKeyA.Address));
            }
        }

        /// <summary>
        /// The signing hash of an EIP-155 legacy transaction depends on the chain id it is checked against, so a sender
        /// cached on one chain must not be served on another; a pre-EIP-155 signature carries no chain id and is valid on
        /// every chain.
        /// </summary>
        [Test]
        public void Legacy_sender_cache_respects_the_chain_id([Values] bool fromEncoding)
        {
            EthereumEcdsaExtensions.ClearSenderCache();
            const ulong otherChainId = BlockchainIds.Holesky;
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            EthereumEcdsa otherEcdsa = new(otherChainId);
            IEthereumEcdsa nonRecoveringOther = NonRecoveringEcdsa(otherChainId);
            ulong nonce = fromEncoding ? 0x7102UL : 0x7100UL;

            Transaction eip155 = Build.A.Transaction.WithType(TxType.Legacy).WithNonce(nonce).TestObject;
            ecdsa.Sign(TestItem.PrivateKeyA, eip155, isEip155Enabled: true);
            Transaction preEip155 = Build.A.Transaction.WithType(TxType.Legacy).WithNonce(nonce + 1).TestObject;
            ecdsa.Sign(TestItem.PrivateKeyA, preEip155, isEip155Enabled: false);

            Address? eip155Sender = Recover(ecdsa, eip155, useSignatureChainId: false);
            Address? preEip155Sender = Recover(ecdsa, preEip155, useSignatureChainId: false);

            // On another chain the EIP-155 signature is hashed without the triplet, so it recovers some other key.
            ValueHash256 otherChainHash = TxDecoder.Instance.ComputeValueHash(eip155, RlpBehaviors.SkipTypedWrapping, forSigning: true, isEip155Enabled: false, otherChainId);
            Address? otherChainExpected = otherEcdsa.RecoverAddress(eip155.Signature!, in otherChainHash);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(eip155Sender, Is.EqualTo(TestItem.PrivateKeyA.Address), "EIP-155 sender on its chain");
                Assert.That(preEip155Sender, Is.EqualTo(TestItem.PrivateKeyA.Address), "pre-EIP-155 sender");
                Assert.That(Recover(nonRecoveringOther, eip155, useSignatureChainId: false), Is.Null, "no cache hit on another chain");
                Assert.That(Recover(otherEcdsa, eip155, useSignatureChainId: false), Is.EqualTo(otherChainExpected).And.Not.EqualTo(TestItem.PrivateKeyA.Address), "recovery on another chain");
                Assert.That(Recover(nonRecoveringOther, eip155, useSignatureChainId: true), Is.EqualTo(TestItem.PrivateKeyA.Address), "the signature's own chain id");
                Assert.That(Recover(nonRecoveringOther, preEip155, useSignatureChainId: false), Is.EqualTo(TestItem.PrivateKeyA.Address), "pre-EIP-155 replay");
            }

            Address? Recover(IEthereumEcdsa recoverer, Transaction tx, bool useSignatureChainId) => fromEncoding
                ? recoverer.RecoverAddress(tx, Encode(tx), useSignatureChainId)
                : recoverer.RecoverAddress(tx, useSignatureChainId);
        }

        [Test]
        public void RecoverAddress_from_the_transaction_and_from_its_encoding_share_the_sender_cache([Values] bool encodingFirst)
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            Transaction tx = UniqueTypedTx(ecdsa, encodingFirst ? 0xA110C4UL : 0xA110C5UL);
            byte[] encoded = Encode(tx);
            IEthereumEcdsa nonRecovering = NonRecoveringEcdsa(ecdsa.ChainId);

            Address? recovered = encodingFirst ? ecdsa.RecoverAddress(tx, encoded) : ecdsa.RecoverAddress(tx);
            Address? cached = encodingFirst ? nonRecovering.RecoverAddress(tx) : nonRecovering.RecoverAddress(tx, encoded);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(recovered, Is.EqualTo(TestItem.PrivateKeyA.Address));
                Assert.That(cached, Is.EqualTo(TestItem.PrivateKeyA.Address));
            }
        }

        /// <summary>
        /// Every recovery of a typed transaction computes its signing hash, so a sender-cache hit must allocate nothing
        /// and a miss no more than the ECDSA recovery of the address itself.
        /// </summary>
        /// <remarks>
        /// The cache is process-wide, so other tests can evict the entry during the hit loop. The loop allows one ECDSA
        /// recovery for each miss it counts. The hits are measured in several identical windows and all but the most
        /// expensive must be clean: a one-off chunk the runtime charges to this thread lands in one window, while a
        /// hit-path allocation, even an occasional one, shows in more than one.
        /// </remarks>
        [Test]
        public void RecoverAddress_allocates_no_more_than_the_ecdsa_recovery([Values] bool fromEncoding)
        {
            CountingEcdsa ecdsa = new(new EthereumEcdsa(BlockchainIds.Sepolia));
            Transaction warmUp = UniqueTypedTx(ecdsa, fromEncoding ? 0xA110C6UL : 0xA110C0UL);
            byte[] warmUpEncoded = Encode(warmUp);
            Recover(warmUp, warmUpEncoded);
            Recover(warmUp, warmUpEncoded);

            // On .NET 11 a background GC can count the unused part of this thread's allocation context as allocated
            // (dotnet/runtime#134724), so each short measurement runs again until it is clean. The short windows run on a
            // new transaction each time, so that every attempt has its own miss and first hit of an entry.
            Transaction tx = null!;
            byte[] encoded = null!;
            Address? recoveredDirectly = null;
            Address? missed = null;
            long ecdsaRecovery = 0, miss = 0, firstHit = 0, firstHitRecoveries = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                tx = UniqueTypedTx(ecdsa, (fromEncoding ? 0xA110C7UL : 0xA110C1UL) + ((ulong)attempt << 32));
                encoded = Encode(tx);
                ValueHash256 signingHash = TxDecoder.Instance.ComputeValueHash(tx, RlpBehaviors.SkipTypedWrapping, forSigning: true, isEip155Enabled: true, BlockchainIds.Sepolia);
                ecdsa.RecoverAddress(warmUp.Signature!, in signingHash);

                long windowStart = GC.GetAllocatedBytesForCurrentThread();
                recoveredDirectly = ecdsa.RecoverAddress(tx.Signature!, in signingHash);
                ecdsaRecovery = GC.GetAllocatedBytesForCurrentThread() - windowStart;

                windowStart = GC.GetAllocatedBytesForCurrentThread();
                missed = Recover(tx, encoded);
                miss = GC.GetAllocatedBytesForCurrentThread() - windowStart;

                ecdsa.Recoveries = 0;
                windowStart = GC.GetAllocatedBytesForCurrentThread();
                Recover(tx, encoded);
                firstHit = GC.GetAllocatedBytesForCurrentThread() - windowStart;
                firstHitRecoveries = ecdsa.Recoveries;
                if (miss == ecdsaRecovery && firstHit == firstHitRecoveries * ecdsaRecovery) break;
            }

            const int lookups = 1000;
            const int windows = 5;
            ecdsa.Recoveries = 0;
            Span<long> hits = stackalloc long[windows];
            for (int window = 0; window < windows; window++)
            {
                int recoveries = ecdsa.Recoveries;
                long start = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < lookups; i++)
                {
                    Recover(tx, encoded);
                }
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                hits[window] = allocated - (ecdsa.Recoveries - recoveries) * ecdsaRecovery;
            }
            hits.Sort();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(recoveredDirectly, Is.EqualTo(TestItem.PrivateKeyA.Address), "the signing hash under test");
                Assert.That(missed, Is.EqualTo(TestItem.PrivateKeyA.Address));
                Assert.That(miss, Is.EqualTo(ecdsaRecovery), "a miss");
                Assert.That(firstHit, Is.EqualTo(firstHitRecoveries * ecdsaRecovery), "the first hit of an entry");
                Assert.That(ecdsa.Recoveries, Is.LessThan(windows * lookups / 2), "lookups served from the cache");
                Assert.That(hits[^2], Is.Zero, "cache hits beyond the ECDSA recovery of each miss");
            }

            Address? Recover(Transaction transaction, byte[] transactionEncoding) =>
                fromEncoding ? ecdsa.RecoverAddress(transaction, transactionEncoding) : ecdsa.RecoverAddress(transaction);
        }

        // Unique content, which nothing else recovers, so the first recovery of each is a miss.
        private static Transaction UniqueTypedTx(IEthereumEcdsa ecdsa, ulong nonce) => Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithChainId(BlockchainIds.Sepolia)
            .WithNonce(nonce)
            .SignedAndResolved(ecdsa, TestItem.PrivateKeyA)
            .TestObject;

        private static byte[] Encode(Transaction tx) => TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping);

        [Test]
        public void Concurrent_recoveries_with_the_same_signature_check_the_entire_message()
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            Transaction original = UniqueTypedTx(ecdsa, 0x7AC001);
            byte[] encoded = Encode(original);
            Parallel.For(0, 64, i =>
            {
                Transaction tx = Rlp.Decode<Transaction>(encoded, RlpBehaviors.SkipTypedWrapping)!;
                tx.Nonce += (ulong)i;
                Address? expected = ecdsa.RecoverAddress(tx);
                byte[] wire = Encode(tx);
                for (int j = 0; j < 8; j++)
                {
                    using IDisposable assertions = Assert.EnterMultipleScope();
                    Assert.That(ecdsa.TryRecoverAddress(tx, out Address? sender), Is.True);
                    Assert.That(sender, Is.EqualTo(expected));
                    Assert.That(ecdsa.RecoverAddress(tx, wire), Is.EqualTo(expected));
                }
            });
        }

        [Test]
        public void Cached_sender_requires_matching_wire_signature([Values(0, 256)] int dataLength, [Values] bool changeR)
        {
            EthereumEcdsa ecdsa = new(TestBlockchainIds.ChainId);
            Transaction tx = BuildSigned(TxType.EIP1559, TestItem.PrivateKeyA, true, dataLength);
            byte[] encoded = Encode(tx);
            Assert.That(ecdsa.TryRecoverAddress(tx, out Address? cached), Is.True);

            // The wire message still matches the cached entry, but its signature no longer belongs to tx.
            encoded[changeR ? ^34 : ^1] ^= 1;
            tx.Nonce++;
            Address? expected = ecdsa.RecoverAddress(tx);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(expected, Is.Not.Null.And.Not.EqualTo(cached));
                Assert.That(ecdsa.RecoverAddress(tx, encoded), Is.EqualTo(expected));
            }
        }

        public enum SignedField { Nonce, Signature, RecoveryId, SignatureTail }

        /// <summary>Transactions that differ only in the nonce, the signature or the recovery id each recover their own signer.</summary>
        /// <remarks>With <paramref name="fromEncoding"/>, each transaction is recovered from its own encoding.</remarks>
        [Test]
        public void RecoverAddress_recovers_the_signer_of_each_signed_variant([Values] SignedField field, [Values] bool fromEncoding)
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            // Unique content per case, which nothing else recovers, so the process-wide cache holds no entry for it.
            Transaction signed = Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithChainId(BlockchainIds.Sepolia)
                .WithNonce(0xFACADEUL + 4 * (ulong)field + (fromEncoding ? 2UL : 0UL))
                .SignedAndResolved(ecdsa, TestItem.PrivateKeyA)
                .TestObject;
            byte[] encoded = Encode(signed);
            Transaction original = Rlp.Decode<Transaction>(encoded, RlpBehaviors.SkipTypedWrapping)!;

            Assert.That(ecdsa.TryRecoverAddress(original, out _), Is.True);

            // The cache key does not include Hash.
            Transaction variant = Rlp.Decode<Transaction>(encoded, RlpBehaviors.SkipTypedWrapping)!;
            switch (field)
            {
                case SignedField.Nonce:
                    variant.Nonce++;
                    break;
                case SignedField.Signature:
                    ecdsa.Sign(TestItem.PrivateKeyB, variant);
                    break;
                case SignedField.SignatureTail:
                    // Keep the entire slot selector and signing message, changing only s.
                    variant.Signature!.Bytes[63] ^= 1;
                    break;
                case SignedField.RecoveryId:
                    // Same signing hash, r and s: the other parity recovers another valid key.
                    Signature signature = variant.Signature!;
                    variant.Signature = new Signature(signature.RAsSpan, signature.SAsSpan, (ulong)(Signature.VOffset + 1 - signature.RecoveryId));
                    break;
            }

            Address? variantSender = Recover(variant);
            bool admitted = ecdsa.TryRecoverAddress(variant, out Address? second);
            Address? originalSender = Recover(original);
            Address? variantSenderAgain = Recover(variant);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(admitted, Is.True);
                Assert.That(second, Is.EqualTo(variantSender));
                Assert.That(variant.Hash, Is.EqualTo(original.Hash), "precondition: equal Hash");
                Assert.That(variantSender, Is.Not.Null.And.Not.EqualTo(TestItem.PrivateKeyA.Address), "the variant recovers another signer");
                Assert.That(originalSender, Is.EqualTo(TestItem.PrivateKeyA.Address), "the original recovers its signer");
                Assert.That(variantSenderAgain, Is.EqualTo(variantSender), "the variant recovers the same signer again");
            }

            Address? Recover(Transaction tx) => fromEncoding ? ecdsa.RecoverAddress(tx, Encode(tx)) : ecdsa.RecoverAddress(tx);
        }

        [Test]
        public void Legacy_sender_cache_separates_the_two_parities_of_v([Values] bool fromEncoding)
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            Transaction signed = Build.A.Transaction.WithType(TxType.Legacy).WithNonce(fromEncoding ? 0x7202UL : 0x7200UL).TestObject;
            ecdsa.Sign(TestItem.PrivateKeyA, signed, isEip155Enabled: true);
            byte[] encoded = Encode(signed);
            Transaction original = Rlp.Decode<Transaction>(encoded, RlpBehaviors.SkipTypedWrapping)!;
            Transaction variant = Rlp.Decode<Transaction>(encoded, RlpBehaviors.SkipTypedWrapping)!;
            Signature signature = variant.Signature!;
            variant.Signature = new Signature(signature.RAsSpan, signature.SAsSpan, signature.V % 2 == 1 ? signature.V + 1 : signature.V - 1);

            Address? variantSender = Recover(variant);
            Address? originalSender = Recover(original);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(variantSender, Is.Not.Null.And.Not.EqualTo(TestItem.PrivateKeyA.Address), "the other parity recovers another signer");
                Assert.That(originalSender, Is.EqualTo(TestItem.PrivateKeyA.Address), "the original recovers its signer");
            }

            Address? Recover(Transaction tx) => fromEncoding ? ecdsa.RecoverAddress(tx, Encode(tx)) : ecdsa.RecoverAddress(tx);
        }

        private static IEthereumEcdsa NonRecoveringEcdsa(ulong chainId)
        {
            IEthereumEcdsa ecdsa = Substitute.For<IEthereumEcdsa>();
            ecdsa.ChainId.Returns(chainId);
            return ecdsa;
        }

        /// <summary>Counts the address recoveries that reach the ECDSA, without allocating.</summary>
        private sealed class CountingEcdsa(IEthereumEcdsa ecdsa) : IEthereumEcdsa
        {
            public int Recoveries;

            public ulong ChainId => ecdsa.ChainId;

            public Address? RecoverAddress(Signature signature, in ValueHash256 message)
            {
                Recoveries++;
                return ecdsa.RecoverAddress(signature, in message);
            }

            public Signature Sign(PrivateKey privateKey, in ValueHash256 message) => ecdsa.Sign(privateKey, in message);

            public PublicKey? RecoverPublicKey(Signature signature, in ValueHash256 message) => ecdsa.RecoverPublicKey(signature, in message);

            public CompressedPublicKey? RecoverCompressedPublicKey(Signature signature, in ValueHash256 message) =>
                ecdsa.RecoverCompressedPublicKey(signature, in message);
        }

        [Test]
        [Repeat(3)]
        public void RecoverAddress_AuthorizationTupleOfDifferentSize_RecoversAddressCorrectly()
        {
            PrivateKey signer = Build.A.PrivateKey.TestObject;
            AuthorizationTuple authorizationTuple = new EthereumEcdsa(BlockchainIds.GenericNonRealNetwork)
                .Sign(signer,
                TestContext.CurrentContext.Random.NextULong(),
                Build.A.Address.TestObjectInternal,
                TestContext.CurrentContext.Random.NextULong());

            EthereumEcdsa ecdsa = new(BlockchainIds.GenericNonRealNetwork);

            Address? authority = ecdsa.RecoverAddress(authorizationTuple);

            Assert.That(authority, Is.EqualTo(signer.Address));
        }

        [Test]
        public void RecoverAddress_AuthorizationTuple_uses_sender_cache_and_separates_fields()
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            PrivateKey signer = Build.A.PrivateKey.TestObject;
            ulong nonce = TestContext.CurrentContext.Random.NextULong(ulong.MaxValue / 2);
            AuthorizationTuple tuple = ecdsa.Sign(signer, BlockchainIds.Sepolia, TestItem.AddressB, nonce);
            AuthorizationTuple differentNonce = new(tuple.ChainId, tuple.CodeAddress, nonce + 1, tuple.AuthoritySignature);

            Address? recovered = ecdsa.RecoverAddress(tuple);
            Address? cached = NonRecoveringEcdsa(ecdsa.ChainId).RecoverAddress(tuple);
            Address? differentCached = NonRecoveringEcdsa(ecdsa.ChainId).RecoverAddress(differentNonce);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(recovered, Is.EqualTo(signer.Address));
                Assert.That(cached, Is.EqualTo(signer.Address));
                Assert.That(differentCached, Is.Null);
            }
        }

        [Test]
        public void RecoverAddressCached_compact_signature_uses_sender_cache()
        {
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia);
            PrivateKey signer = Build.A.PrivateKey.TestObject;
            ValueHash256 message = ValueKeccak.Compute(signer.PublicKey.Bytes);
            Signature signature = ecdsa.Sign(signer, in message);

            Address? recovered = ecdsa.RecoverAddressCached(signature.Bytes, signature.RecoveryId, in message);
            Address? cached = NonRecoveringEcdsa(ecdsa.ChainId).RecoverAddressCached(signature.Bytes, signature.RecoveryId, in message);
            Address? otherParity = NonRecoveringEcdsa(ecdsa.ChainId).RecoverAddressCached(signature.Bytes, (byte)(signature.RecoveryId ^ 1), in message);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(recovered, Is.EqualTo(signer.Address));
                Assert.That(cached, Is.EqualTo(signer.Address));
                Assert.That(otherParity, Is.Null);
            }
        }
    }
}
