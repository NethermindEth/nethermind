// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.Evm.State;
using Nethermind.TxPool.Collections;
using Nethermind.TxPool.Filters;
using NSubstitute;
using NUnit.Framework;
using System.Collections.Generic;
using Nethermind.Core.Test;
using Nethermind.Int256;

namespace Nethermind.TxPool.Test;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
internal class DelegatedAccountFilterTest
{
    private static readonly EthereumEcdsa Ecdsa = new(0);

    private static (TxDistinctSortedPool standardPool, TxDistinctSortedPool blobPool) CreatePools()
    {
        TxDistinctSortedPool standardPool = new(new TxPoolConfig().Size, Substitute.For<IComparer<MempoolTransaction>>(), NullLogManager.Instance);
        TxDistinctSortedPool blobPool = new BlobTxDistinctSortedPool(10, Substitute.For<IComparer<MempoolTransaction>>(), NullLogManager.Instance);
        return (standardPool, blobPool);
    }

    private static DelegatedAccountFilter CreateFilter(
        TxDistinctSortedPool standardPool,
        TxDistinctSortedPool blobPool,
        IReadOnlyStateProvider? stateProvider = null,
        DelegationCache? delegationCache = null)
        => new(
            standardPool,
            blobPool,
            stateProvider ?? Substitute.For<IReadOnlyStateProvider>(),
            delegationCache ?? new DelegationCache(TestBlockchainIds.ChainId));

    private static TestReadOnlyStateProvider CreateDelegatedStateProvider(ulong accountNonce = 0)
    {
        TestReadOnlyStateProvider stateProvider = new();
        stateProvider.CreateAccount(TestItem.AddressA, 0, accountNonce);
        byte[] code = [.. Eip7702Constants.DelegationHeader, .. TestItem.PrivateKeyA.Address.Bytes];
        stateProvider.InsertCode(code, TestItem.AddressA);
        return stateProvider;
    }

    [Test]
    public void Accept_SenderIsNotDelegated_ReturnsAccepted()
    {
        (TxDistinctSortedPool standardPool, TxDistinctSortedPool blobPool) = CreatePools();
        DelegatedAccountFilter filter = CreateFilter(standardPool, blobPool);
        Transaction transaction = Build.A.Transaction.SignedAndResolved(Ecdsa, TestItem.PrivateKeyA).TestObject;
        TxFilteringState state = new(transaction, Substitute.For<IAccountStateProvider>(), Prague.Instance);

        AcceptTxResult result = filter.Accept(transaction, ref state, TxHandlingOptions.None);

        Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
    }

    [Test]
    public void Accept_SenderIsDelegatedWithNoTransactionsInPool_ReturnsAccepted()
    {
        TestReadOnlyStateProvider stateProvider = CreateDelegatedStateProvider();
        (TxDistinctSortedPool standardPool, TxDistinctSortedPool blobPool) = CreatePools();
        DelegatedAccountFilter filter = CreateFilter(standardPool, blobPool, stateProvider);
        Transaction transaction = Build.A.Transaction.SignedAndResolved(Ecdsa, TestItem.PrivateKeyA).TestObject;
        TxFilteringState state = new(transaction, stateProvider, Prague.Instance);

        AcceptTxResult result = filter.Accept(transaction, ref state, TxHandlingOptions.None);

        Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
    }

    private static readonly object[] DelegatedWithTxInPoolCases =
    {
        new object[] { 0UL, AcceptTxResult.Accepted },
        new object[] { 1UL, AcceptTxResult.NotCurrentNonceForDelegation },
    };

    [TestCaseSource(nameof(DelegatedWithTxInPoolCases))]
    public void Accept_SenderIsDelegatedWithOneTransactionInPool(ulong txNonce, AcceptTxResult expected)
    {
        (TxDistinctSortedPool standardPool, TxDistinctSortedPool blobPool) = CreatePools();
        Transaction inPool = Build.A.Transaction.SignedAndResolved(Ecdsa, TestItem.PrivateKeyA).TestObject;
        standardPool.TryInsert(inPool.Hash, inPool);
        TestReadOnlyStateProvider stateProvider = CreateDelegatedStateProvider();
        DelegatedAccountFilter filter = CreateFilter(standardPool, blobPool, stateProvider);
        Transaction transaction = Build.A.Transaction.WithNonce(txNonce).SignedAndResolved(Ecdsa, TestItem.PrivateKeyA).TestObject;
        TxFilteringState state = new(transaction, stateProvider, Prague.Instance);

        AcceptTxResult result = filter.Accept(transaction, ref state, TxHandlingOptions.None);

        Assert.That(result, Is.EqualTo(expected));
    }

    private static IEnumerable<TestCaseData> KeyedNonceDelegationCases()
    {
        yield return new TestCaseData((UInt256[]?)null, AcceptTxResult.NotCurrentNonceForDelegation).SetName("the account nonce domain");
        yield return new TestCaseData(System.Array.Empty<UInt256>(), AcceptTxResult.NotCurrentNonceForDelegation).SetName("the empty set, which selects the account nonce");
        yield return new TestCaseData(new UInt256[] { 0xbeef }, AcceptTxResult.Accepted).SetName("a fresh keyed domain");
    }

    /// <remarks>An EIP-8250 keyed transaction carries its domain's sequence, not an account nonce, so gating it on
    /// the account nonce rejects a sender's every fresh key as a delegation nonce gap.</remarks>
    [TestCaseSource(nameof(KeyedNonceDelegationCases))]
    public void Accept_SenderIsDelegated_AppliesTheAccountNonceGateToTheAccountDomainOnly(UInt256[] nonceKeys, AcceptTxResult expected)
    {
        const ulong accountNonce = 7;
        (TxDistinctSortedPool standardPool, TxDistinctSortedPool blobPool) = CreatePools();
        TestReadOnlyStateProvider stateProvider = CreateDelegatedStateProvider(accountNonce);
        DelegatedAccountFilter filter = CreateFilter(standardPool, blobPool, stateProvider);
        // Sequence 0 against account nonce 7: only in a keyed domain is that the next one to execute.
        Transaction transaction = Build.A.Transaction
            .WithType(TxType.FrameTx)
            .WithNonce(0)
            .WithNonceKeys(nonceKeys)
            .WithSenderAddress(TestItem.AddressA)
            .TestObject;
        TxFilteringState state = new(transaction, stateProvider, Prague.Instance);

        AcceptTxResult result = filter.Accept(transaction, ref state, TxHandlingOptions.None);

        Assert.That(result, Is.EqualTo(expected));
    }

    private static IEnumerable<TestCaseData> KeyedNonceDelegationBoundCases()
    {
        yield return new TestCaseData(new UInt256[] { 0xbeef }, AcceptTxResult.Accepted).SetName("a replacement of the pending entry");
        yield return new TestCaseData(new UInt256[] { 0xf00d }, AcceptTxResult.NotCurrentNonceForDelegation).SetName("a second domain alongside it");
    }

    /// <remarks>Every fresh key is current at sequence 0, so nothing in the keyed path holds a delegated sender
    /// to the one pending transaction the account-nonce gate allowed, and one authorization would invalidate a
    /// bucketful at once.</remarks>
    [TestCaseSource(nameof(KeyedNonceDelegationBoundCases))]
    public void Accept_SenderIsDelegated_BoundsKeyedDomainsToOnePendingTransaction(UInt256[] nonceKeys, AcceptTxResult expected)
    {
        (TxDistinctSortedPool standardPool, TxDistinctSortedPool blobPool) = CreatePools();
        Transaction pending = KeyedFrameTx([0xbeef], TestItem.KeccakA);
        standardPool.TryInsert(pending.Hash, pending);
        TestReadOnlyStateProvider stateProvider = CreateDelegatedStateProvider();
        DelegatedAccountFilter filter = CreateFilter(standardPool, blobPool, stateProvider);
        Transaction transaction = KeyedFrameTx(nonceKeys, TestItem.KeccakB);
        TxFilteringState state = new(transaction, stateProvider, Prague.Instance);

        AcceptTxResult result = filter.Accept(transaction, ref state, TxHandlingOptions.None);

        Assert.That(result, Is.EqualTo(expected));
    }

    private static Transaction KeyedFrameTx(UInt256[] nonceKeys, Hash256 hash) =>
        Build.A.Transaction
            .WithType(TxType.FrameTx)
            .WithNonce(0)
            .WithNonceKeys(nonceKeys)
            .WithSenderAddress(TestItem.AddressA)
            .WithHash(hash)
            .TestObject;

    private static readonly object[] Eip7702ActivationCases =
    {
        new object[] { true, AcceptTxResult.NotCurrentNonceForDelegation },
        new object[] { false, AcceptTxResult.Accepted },
    };

    [TestCaseSource(nameof(Eip7702ActivationCases))]
    public void Accept_Eip7702IsNotActivated_ReturnsExpected(bool isActive, AcceptTxResult expected)
    {
        IReleaseSpec spec = isActive ? Prague.Instance : Cancun.Instance;
        (TxDistinctSortedPool standardPool, TxDistinctSortedPool blobPool) = CreatePools();
        Transaction inPool = Build.A.Transaction.WithNonce(0).SignedAndResolved(Ecdsa, TestItem.PrivateKeyA).TestObject;
        standardPool.TryInsert(inPool.Hash, inPool);
        TestReadOnlyStateProvider stateProvider = CreateDelegatedStateProvider();
        DelegatedAccountFilter filter = CreateFilter(standardPool, blobPool, stateProvider);
        Transaction transaction = Build.A.Transaction.WithNonce(1).SignedAndResolved(Ecdsa, TestItem.PrivateKeyA).TestObject;
        TxFilteringState state = new(transaction, stateProvider, spec);

        AcceptTxResult result = filter.Accept(transaction, ref state, TxHandlingOptions.None);

        Assert.That(result, Is.EqualTo(expected));
    }

    private static readonly object[] PendingDelegationNonceCases =
    {
        new object[] { 0UL, AcceptTxResult.NotCurrentNonceForDelegation },
        new object[] { 1UL, AcceptTxResult.Accepted },
        new object[] { 2UL, AcceptTxResult.NotCurrentNonceForDelegation },
    };

    [Test]
    public void Pending_inline_nonce_remains_after_removing_one_tuple()
    {
        DelegationCache pending = new(TestBlockchainIds.ChainId);
        Core.Crypto.Signature signature = new(new byte[64], 0);
        AuthorizationTuple tuple = new(0, TestItem.AddressC, 5, signature, TestItem.AddressA);
        pending.Add(tuple);
        pending.Add(tuple);

        pending.Remove(tuple);
        Assert.That(pending.HasPending(TestItem.AddressA, 5), Is.True);

        pending.Remove(tuple);
        Assert.That(pending.HasPending(TestItem.AddressA, 5), Is.False);
    }

    [Test]
    public void Pending_nonce_remains_until_its_last_tuple_is_removed()
    {
        DelegationCache pending = new(TestBlockchainIds.ChainId);
        Core.Crypto.Signature signature = new(new byte[64], 0);
        AuthorizationTuple lower = new(0, TestItem.AddressC, 1, signature, TestItem.AddressA);
        AuthorizationTuple higher = new(0, TestItem.AddressC, 5, signature, TestItem.AddressA);
        pending.Add(higher);
        pending.Add(lower);
        pending.Add(higher);

        pending.Remove(higher);
        Assert.That(pending.HasPending(TestItem.AddressA, 5), Is.True);

        pending.Remove(higher);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending.HasPending(TestItem.AddressA, 5), Is.False);
            Assert.That(pending.HasPending(TestItem.AddressA, 1), Is.True);
        }

        pending.Remove(lower);
        Assert.That(pending.HasPending(TestItem.AddressA, 0), Is.False);
    }

    [TestCaseSource(nameof(PendingDelegationNonceCases))]
    public void Accept_SenderHasPendingDelegation_OnlyAcceptsIfNonceIsExactMatch(ulong nonce, AcceptTxResult expected)
    {
        (TxDistinctSortedPool standardPool, TxDistinctSortedPool blobPool) = CreatePools();
        DelegationCache pendingDelegations = new(TestBlockchainIds.ChainId);
        pendingDelegations.Add(new AuthorizationTuple(0, TestItem.AddressC, 1, new Core.Crypto.Signature(new byte[64], 0), TestItem.AddressA));
        DelegatedAccountFilter filter = CreateFilter(standardPool, blobPool, delegationCache: pendingDelegations);
        Transaction transaction = Build.A.Transaction.WithNonce(nonce).SignedAndResolved(Ecdsa, TestItem.PrivateKeyA).TestObject;
        TestReadOnlyStateProvider stateProvider = new();
        stateProvider.CreateAccount(TestItem.AddressA, 0, 1);
        TxFilteringState state = new(transaction, stateProvider, Prague.Instance);

        AcceptTxResult result = filter.Accept(transaction, ref state, TxHandlingOptions.None);

        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void Accept_AuthorityHasPendingTransaction_ReturnsDelegatorHasPendingTx([Values] bool useBlobPool)
    {
        (TxDistinctSortedPool standardPool, TxDistinctSortedPool blobPool) = CreatePools();
        DelegatedAccountFilter filter = CreateFilter(standardPool, blobPool);
        if (useBlobPool)
        {
            Transaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            blobPool.TryInsert(transaction.Hash, transaction, out _);
        }
        else
        {
            Transaction transaction = Build.A.Transaction
                .WithNonce(0)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            standardPool.TryInsert(transaction.Hash, transaction, out _);
        }
        AuthorizationTuple authTuple = new(0, TestItem.AddressB, 0, new Core.Crypto.Signature(0, 0, 27), TestItem.AddressA);
        Transaction setCodeTx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithAuthorizationCode(authTuple)
            .SignedAndResolved(TestItem.PrivateKeyB)
            .TestObject;
        TxFilteringState state = new(setCodeTx, Substitute.For<IAccountStateProvider>(), Prague.Instance);

        AcceptTxResult setCodeTxResult = filter.Accept(setCodeTx, ref state, TxHandlingOptions.None);

        Assert.That(setCodeTxResult, Is.EqualTo(AcceptTxResult.DelegatorHasPendingTx));
    }

    [Test]
    public void Accept_SetCodeTxHasAuthorityWithPendingTx_ReturnsDelegatorHasPendingTx()
    {
        (TxDistinctSortedPool standardPool, TxDistinctSortedPool blobPool) = CreatePools();
        DelegationCache pendingDelegations = new(TestBlockchainIds.ChainId);
        pendingDelegations.Add(new AuthorizationTuple(0, TestItem.AddressC, 0, new Core.Crypto.Signature(new byte[64], 0), TestItem.AddressA));
        DelegatedAccountFilter filter = CreateFilter(standardPool, blobPool, delegationCache: pendingDelegations);
        Transaction transaction = Build.A.Transaction
            .WithNonce(1)
            .SignedAndResolved(Ecdsa, TestItem.PrivateKeyA).TestObject;
        standardPool.TryInsert(transaction.Hash, transaction);
        Transaction setCodeTransaction = Build.A.Transaction
            .WithNonce(0)
            .WithType(TxType.SetCode)
            .WithMaxFeePerGas(9.GWei)
            .WithMaxPriorityFeePerGas(9.GWei)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(new AuthorizationTuple(0, TestItem.AddressC, 0, new Core.Crypto.Signature(new byte[64], 0), TestItem.AddressA))
            .WithTo(TestItem.AddressB)
            .SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        TxFilteringState state = new(setCodeTransaction, Substitute.For<IAccountStateProvider>(), Prague.Instance);

        AcceptTxResult result = filter.Accept(setCodeTransaction, ref state, TxHandlingOptions.None);

        Assert.That(result, Is.EqualTo(AcceptTxResult.DelegatorHasPendingTx));
    }
}
