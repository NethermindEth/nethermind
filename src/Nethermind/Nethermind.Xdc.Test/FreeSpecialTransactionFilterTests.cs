// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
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

    public enum Submission { SignFromCandidate, RandomizeFromCandidate, SignFromNonCandidate, TransferAtThePoolsLowestPrice }

    [TestCase(Submission.SignFromCandidate, TestName = "Full pool admits a remote sign transaction from a candidate")]
    [TestCase(Submission.RandomizeFromCandidate, TestName = "Full pool admits a remote randomize transaction from a candidate")]
    [TestCase(Submission.SignFromNonCandidate, TestName = "Full pool rejects a remote sign transaction from a non-candidate")]
    [TestCase(Submission.TransferAtThePoolsLowestPrice, TestName = "Full pool rejects a remote transfer at its lowest price")]
    public async Task SubmitTx_FullPool_AdmitsOnlyACandidatesSpecialTransactions(Submission submission)
    {
        using XdcTestBlockchain chain = await XdcTestBlockchain.Create(5, configurer: static builder =>
            builder.RegisterInstance<ITxPoolConfig>(new TxPoolConfig { Size = PoolSize }));

        for (int i = 0; i < PoolSize; i++)
            Assert.That(chain.TxPool.SubmitTx(SignedTx(chain, TestItem.PrivateKeyB, TestItem.AddressC, MinGasPrice), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted));

        (IXdcReleaseSpec spec, PrivateKey candidate) = GetSpecAndCandidate(chain);
        (Transaction tx, AcceptTxResult expected) = submission switch
        {
            Submission.SignFromCandidate => (SignTx(chain, spec, candidate), AcceptTxResult.Accepted),
            Submission.RandomizeFromCandidate => (SignedTx(chain, candidate, spec.RandomizeSMCBinary, 0), AcceptTxResult.Accepted),
            Submission.SignFromNonCandidate => (SignTx(chain, spec, TestItem.PrivateKeyD), AcceptTxResult.Invalid),
            _ => (SignedTx(chain, candidate, TestItem.AddressC, MinGasPrice), AcceptTxResult.FeeTooLow),
        };

        AcceptTxResult result = chain.TxPool.SubmitTx(tx, TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(expected), result.ToString());
            Assert.That(chain.TxPool.GetPendingTransactions().Any(t => t.Hash == tx.Hash), Is.EqualTo(expected == AcceptTxResult.Accepted));
        }
    }

    [TestCase(false, TestName = "Pool admits a candidate's zero-value sign transaction")]
    [TestCase(true, TestName = "Pool rejects a candidate's sign transaction whose value exceeds its balance")]
    public async Task SubmitTx_SpecialTransaction_RejectsAValueAboveTheBalance(bool valueAboveBalance)
    {
        using XdcTestBlockchain chain = await XdcTestBlockchain.Create(5);
        (IXdcReleaseSpec spec, PrivateKey candidate) = GetSpecAndCandidate(chain);
        UInt256 value = valueAboveBalance ? chain.ReadOnlyState.GetBalance(candidate.Address) + 1 : UInt256.Zero;

        AcceptTxResult result = chain.TxPool.SubmitTx(SignTx(chain, spec, candidate, value), TxHandlingOptions.None);

        Assert.That(result, Is.EqualTo(valueAboveBalance ? AcceptTxResult.InsufficientFunds : AcceptTxResult.Accepted), result.ToString());
    }

    private static (IXdcReleaseSpec Spec, PrivateKey Candidate) GetSpecAndCandidate(XdcTestBlockchain chain)
    {
        XdcBlockHeader head = (XdcBlockHeader)chain.BlockTree.Head!.Header;
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec(head.Number + 1);
        Snapshot snapshot = chain.Container.Resolve<ISnapshotManager>().GetSnapshotByBlockNumber(head.Number + 1, spec)!;
        return (spec, chain.MasterNodeCandidates.First(k => snapshot.NextEpochCandidates.Contains(k.Address)));
    }

    private static Transaction SignTx(XdcTestBlockchain chain, IXdcReleaseSpec spec, PrivateKey key, UInt256 value = default)
    {
        XdcBlockHeader head = (XdcBlockHeader)chain.BlockTree.Head!.Header;
        byte[] signData = SignTransactionManager.CreateTxSign(head.Number, head.Hash!, 0, spec.BlockSignerContract, key.Address).Data.ToArray();
        return SignedTx(chain, key, spec.BlockSignerContract, 0, signData, value);
    }

    private static Transaction SignedTx(XdcTestBlockchain chain, PrivateKey key, Address to, ulong gasPrice, byte[]? data = null, UInt256 value = default)
    {
        Transaction tx = Build.A.Transaction
            .WithTo(to)
            .WithValue(value)
            .WithData(data ?? [])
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
