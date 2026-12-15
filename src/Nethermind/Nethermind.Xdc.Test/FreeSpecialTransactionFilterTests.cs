// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.TxPool;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Test.Helpers;
using Nethermind.Xdc.Types;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

internal class FreeSpecialTransactionFilterTests
{
    private const int PoolSize = 3;
    private const ulong MinGasPrice = XdcConstants.DefaultMinGasPrice * XdcConstants.Gas50xMultiplier;

    [TestCase(true, TestName = "Full pool admits a remote sign transaction from a candidate")]
    [TestCase(false, TestName = "Full pool rejects a remote free transaction to a regular address")]
    public async Task SubmitTx_FullPool_AdmitsSpecialTransactions(bool toBlockSigner)
    {
        using XdcTestBlockchain chain = await XdcTestBlockchain.Create(5, configurer: static builder =>
            builder.RegisterInstance<ITxPoolConfig>(new TxPoolConfig { Size = PoolSize }));

        for (int i = 0; i < PoolSize; i++)
            Assert.That(chain.TxPool.SubmitTx(SignedTx(chain, TestItem.PrivateKeyB, TestItem.AddressC, MinGasPrice, []), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted));

        XdcBlockHeader head = (XdcBlockHeader)chain.BlockTree.Head!.Header;
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec(head.Number + 1);
        Snapshot snapshot = chain.Container.Resolve<ISnapshotManager>().GetSnapshotByBlockNumber(head.Number + 1, spec)!;
        PrivateKey candidate = chain.MasterNodeCandidates.First(k => snapshot.NextEpochCandidates.Contains(k.Address));
        byte[] signData = SignTransactionManager.CreateTxSign(head.Number, head.Hash!, 0, spec.BlockSignerContract, candidate.Address).Data.ToArray();
        Transaction tx = SignedTx(chain, candidate, toBlockSigner ? spec.BlockSignerContract : TestItem.AddressC, 0, signData);

        AcceptTxResult result = chain.TxPool.SubmitTx(tx, TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(toBlockSigner ? AcceptTxResult.Accepted : AcceptTxResult.FeeTooLow), result.ToString());
            Assert.That(chain.TxPool.GetPendingTransactions().Any(t => t.Hash == tx.Hash), Is.EqualTo(toBlockSigner));
        }
    }

    private static Transaction SignedTx(XdcTestBlockchain chain, PrivateKey key, Address to, ulong gasPrice, byte[] data)
    {
        Transaction tx = Build.A.Transaction
            .WithTo(to)
            .WithData(data)
            .WithGasLimit(200_000)
            .WithGasPrice(gasPrice)
            .WithType(TxType.Legacy)
            .WithNonce(chain.TxPool.GetLatestPendingNonce(key.Address))
            .TestObject;
        new Signer(chain.SpecProvider.ChainId, key, NullLogManager.Instance).TrySign(tx);
        tx.Hash = tx.CalculateHash();
        return tx;
    }
}
