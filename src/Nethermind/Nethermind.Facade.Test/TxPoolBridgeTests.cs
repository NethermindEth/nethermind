// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.State;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Facade.Test
{
    public class TxPoolBridgeTests
    {
        private ITxSender _txSender = null!;
        private ITxPool _txPool = null!;
        private ITxSigner _txSigner = null!;
        private INonceManager _nonceManager = null!;
        private IEthereumEcdsa _ecdsa = null!;

        [SetUp]
        public void SetUp()
        {
            _txPool = Substitute.For<ITxPool>();
            _txSigner = Substitute.For<ITxSigner>();
            _nonceManager = new NonceManager(Substitute.For<IChainHeadInfoProvider>(), Substitute.For<IStateHeaderProvider>(), Substitute.For<IStateReader>());
            // The sender checks a signature it keeps against the transaction's sender.
            _ecdsa = new EthereumEcdsa(TestBlockchainIds.ChainId);
            _txSender = new TxPoolSender(_txPool, new TxSealer(_txSigner), _nonceManager, _ecdsa, Substitute.For<IChainHeadSpecProvider>(), Timestamper.Default);
        }

        [Test]
        public void Timestamp_is_set_on_transactions()
        {
            Transaction tx = Build.A.Transaction.WithSenderAddress(TestItem.AddressA).Signed(new EthereumEcdsa(TestBlockchainIds.ChainId), TestItem.PrivateKeyA).TestObject;
            _txSender.SendTransaction(tx, TxHandlingOptions.PersistentBroadcast);
            _txPool.Received().SubmitTx(Arg.Is<MempoolTransaction>(static tx => tx.Timestamp != UInt256.Zero), TxHandlingOptions.PersistentBroadcast);
        }

        [Test]
        public void get_transaction_returns_null_when_transaction_not_found()
        {
            _txPool.TryGetPendingTransaction(TestItem.KeccakA, out MempoolTransaction? tx);
            Assert.That(tx, Is.Null);
        }
    }
}
