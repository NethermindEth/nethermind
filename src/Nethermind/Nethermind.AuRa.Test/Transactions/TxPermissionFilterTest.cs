// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Autofac;
using Nethermind.AuRa.Test.Contract;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.AuRa;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.AuRa.InitializationSteps;
using Nethermind.Consensus.AuRa.Transactions;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.AuRa.Test.Transactions;

public class TxPermissionFilterTest
{
    private const string ContractAddress = "0xAB5b100cf7C8deFB3c8f3C48474223997A50fB13";
    private static readonly Address _contractAddress = new(ContractAddress);

    private static readonly ITransactionPermissionContract.TxPermissions[] TxPermissionsTypes = new[]
    {
        ITransactionPermissionContract.TxPermissions.Basic,
        ITransactionPermissionContract.TxPermissions.Call,
        ITransactionPermissionContract.TxPermissions.Create,
    };

    public static IEnumerable<TestCaseData> V1Tests()
    {
        IList<Test> tests =
        [
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.All},
            new() {SenderKey = GetPrivateKey(2), ContractPermissions = ITransactionPermissionContract.TxPermissions.Basic | ITransactionPermissionContract.TxPermissions.Call},
            new() {SenderKey = GetPrivateKey(3), ContractPermissions = ITransactionPermissionContract.TxPermissions.Basic, To = _contractAddress},
            new() {SenderKey = GetPrivateKey(4), ContractPermissions = ITransactionPermissionContract.TxPermissions.None},
        ];

        return GetTestCases(tests, nameof(V1), CreateV1Transaction);
    }

    private static TransactionBuilder<Transaction> CreateV1Transaction(Test test, ITransactionPermissionContract.TxPermissions txType)
    {
        TransactionBuilder<Transaction> transactionBuilder = Build.A.Transaction.WithData(null).WithSenderAddress(test.Sender);

        switch (txType)
        {
            case ITransactionPermissionContract.TxPermissions.Call:
                transactionBuilder.WithData(Bytes.Zero32);
                transactionBuilder.To(test.To);
                break;
            case ITransactionPermissionContract.TxPermissions.Create:
                transactionBuilder.WithCode(Bytes.Zero32);
                break;
        }

        return transactionBuilder;
    }

    // Contract code: https://gist.github.com/arkpar/38a87cb50165b7e683585eec71acb05a
    [TestCaseSource(nameof(V1Tests))]
    public async Task<(bool IsAllowed, bool Cache)> V1(Func<Task<TestTxPermissionsBlockchain>> chainFactory, Transaction tx) => await ChainTest(chainFactory, tx, 1);

    // A signature that recovers to no key leaves the sender null, which the contract call cannot encode.
    [Test]
    public async Task Denies_transaction_without_sender()
    {
        using TestTxPermissionsBlockchain chain = await TestContractBlockchain.ForTest<TestTxPermissionsBlockchain, TxPermissionFilterTest>(nameof(V1));
        Block head = chain.BlockTree.Head!;
        Transaction tx = Build.A.Transaction.WithSenderAddress(null).TestObject;

        AcceptTxResult isAllowed = chain.PermissionBasedTxFilter.IsAllowed(tx, new TxFilterContext(head.Header, chain.SpecProvider.GetSpec(head.Header)));

        Assert.That((bool)isAllowed, Is.False);
    }

    [Test]
    public async Task Cached_permissions_distinguish_recipients([Values] bool contractFirst)
    {
        using TestTxPermissionsBlockchain chain = await TestContractBlockchain.ForTest<TestTxPermissionsBlockchain, TxPermissionFilterTest>(nameof(V1));
        chain.TxPermissionFilterCache.Permissions.Clear();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        TxFilterContext context = new(parent, chain.SpecProvider.GetSpec(parent));
        Test sender = new() { SenderKey = GetPrivateKey(3), To = _contractAddress, ContractPermissions = ITransactionPermissionContract.TxPermissions.Basic };
        Transaction transfer = CreateV1Transaction(sender, ITransactionPermissionContract.TxPermissions.Basic).TestObject;
        Transaction call = CreateV1Transaction(sender, ITransactionPermissionContract.TxPermissions.Call).TestObject;

        bool first = chain.PermissionBasedTxFilter.IsAllowed(contractFirst ? call : transfer, context);
        bool second = chain.PermissionBasedTxFilter.IsAllowed(contractFirst ? transfer : call, context);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(!contractFirst));
            Assert.That(second, Is.EqualTo(contractFirst));
        }
    }

    [Test]
    public async Task V2_cached_denial_does_not_apply_to_a_different_recipient()
    {
        using TestTxPermissionsBlockchain chain = await TestContractBlockchain.ForTest<TestTxPermissionsBlockchain, TxPermissionFilterTest>(nameof(V2));
        chain.TxPermissionFilterCache.Permissions.Clear();
        chain.TransactionPermissionContractVersions.Clear();
        BlockHeader parent = chain.BlockTree.Head?.Header ?? throw new AssertionException("Expected a parent block.");
        TxFilterContext context = new(parent, chain.SpecProvider.GetSpec(parent));
        PrivateKey sender = GetPrivateKey(6);
        Transaction denied = CreateV2Transaction(new Test { SenderKey = sender, To = Address.Zero }, ITransactionPermissionContract.TxPermissions.Basic).TestObject;
        Transaction allowed = CreateV2Transaction(new Test { SenderKey = sender, ToKey = GetPrivateKey(7) }, ITransactionPermissionContract.TxPermissions.Basic).TestObject;

        bool first = chain.PermissionBasedTxFilter.IsAllowed(denied, context);
        bool cached = chain.TxPermissionFilterCache.Permissions.Contains((parent.Hash!, denied.SenderAddress!, denied.To));
        bool second = chain.PermissionBasedTxFilter.IsAllowed(allowed, context);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.False);
            Assert.That(cached, Is.True);
            Assert.That(second, Is.True);
        }
    }

    public static IEnumerable<TestCaseData> V2Tests()
    {
        IList<Test> tests =
        [
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.All, Cache = true},
            new() {SenderKey = GetPrivateKey(2), ContractPermissions = ITransactionPermissionContract.TxPermissions.Basic | ITransactionPermissionContract.TxPermissions.Call, Cache = true},
            new() {SenderKey = GetPrivateKey(3), ContractPermissions = ITransactionPermissionContract.TxPermissions.Basic, Cache = true, To = _contractAddress},
            new() {SenderKey = GetPrivateKey(4), ContractPermissions = ITransactionPermissionContract.TxPermissions.None, Cache = true},

            new() {SenderKey = GetPrivateKey(5), ContractPermissions = ITransactionPermissionContract.TxPermissions.None, Cache = true},
            new() {SenderKey = GetPrivateKey(5), ContractPermissions = ITransactionPermissionContract.TxPermissions.All, Cache = false, Value = 0},

            new() {SenderKey = GetPrivateKey(6), ContractPermissions = ITransactionPermissionContract.TxPermissions.None, Cache = true},
            new() {SenderKey = GetPrivateKey(6), ContractPermissions = ITransactionPermissionContract.TxPermissions.Basic, Cache = false, ToKey = GetPrivateKey(7)},

            new() {SenderKey = GetPrivateKey(7), ContractPermissions = ITransactionPermissionContract.TxPermissions.None, Cache = true},
            new() {SenderKey = GetPrivateKey(7), ContractPermissions = ITransactionPermissionContract.TxPermissions.None, Cache = true, Value = 0},
            new() {SenderKey = GetPrivateKey(7), ContractPermissions = ITransactionPermissionContract.TxPermissions.None, Cache = true, ToKey = GetPrivateKey(6)},
            new() {SenderKey = GetPrivateKey(7), ContractPermissions = ITransactionPermissionContract.TxPermissions.Basic | ITransactionPermissionContract.TxPermissions.Call, Cache = false, ToKey = GetPrivateKey(6), Value = 0},
        ];

        return GetTestCases(tests, nameof(V2), CreateV2Transaction);
    }

    private static TransactionBuilder<Transaction> CreateV2Transaction(Test test, ITransactionPermissionContract.TxPermissions txPermissions)
    {
        TransactionBuilder<Transaction> transactionBuilder = CreateV1Transaction(test, txPermissions);
        transactionBuilder.To(test.To);

        switch (txPermissions)
        {
            case ITransactionPermissionContract.TxPermissions.Basic:
                {
                    if (test.To == _contractAddress)
                    {
                        transactionBuilder.To(Address.Zero);
                    }

                    break;
                }
            case ITransactionPermissionContract.TxPermissions.Call:
                if (test.Number == 6)
                {
                    transactionBuilder.To(_contractAddress);
                    test.Cache = true;
                }

                break;
            case ITransactionPermissionContract.TxPermissions.Create:
                if (test.Number == 6 || test.Number == 7)
                {
                    test.Cache = true;
                }

                transactionBuilder.To(null);
                break;
        }

        transactionBuilder.WithValue(test.Value);
        return transactionBuilder;
    }

    // Contract code: https://gist.github.com/VladLupashevskyi/84f18eabb1e4afadf572cf92af3e7e7f
    [TestCaseSource(nameof(V2Tests))]
    public async Task<(bool IsAllowed, bool Cache)> V2(Func<Task<TestTxPermissionsBlockchain>> chainFactory, Transaction tx) => await ChainTest(chainFactory, tx, 2);

    public static IEnumerable<TestCaseData> V3Tests()
    {
        IList<Test> tests =
        [
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.None, Cache = false},
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.All, Cache = false, GasPrice = 1},
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.All, Cache = false, Data = new byte[]{0, 1}},
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.All, Cache = false, GasPrice = 5, Data = new byte[]{0, 2, 3}},
        ];

        return GetTestCases(tests, nameof(V3), CreateV3Transaction);
    }

    private static TransactionBuilder<Transaction> CreateV3Transaction(Test test, ITransactionPermissionContract.TxPermissions txPermissions)
    {
        TransactionBuilder<Transaction> transactionBuilder = CreateV2Transaction(test, txPermissions);
        transactionBuilder.WithData(test.Data);
        transactionBuilder.WithGasPrice(test.GasPrice);
        return transactionBuilder;
    }

    [TestCaseSource(nameof(V3Tests))]
    public async Task<(bool IsAllowed, bool Cache)> V3(Func<Task<TestTxPermissionsBlockchain>> chainFactory, Transaction tx) => await ChainTest(chainFactory, tx, 3);

    private static TransactionBuilder<Transaction> CreateV4Transaction(Test test, ITransactionPermissionContract.TxPermissions txPermissions)
    {
        TransactionBuilder<Transaction> transactionBuilder = CreateV3Transaction(test, txPermissions);
        if (test.TxType == TxType.EIP1559)
        {
            transactionBuilder.WithMaxPriorityFeePerGas(test.GasPremium);
            transactionBuilder.WithMaxFeePerGas(test.FeeCap);
        }

        transactionBuilder.WithType(test.TxType);
        return transactionBuilder;
    }
    public static IEnumerable<TestCaseData> V4Tests()
    {
        IList<Test> tests =
        [
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.None, Cache = false},
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.All, Cache = false, FeeCap = 1, TxType = TxType.EIP1559},
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.All, Cache = false, GasPrice = 1, TxType = TxType.Legacy},
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.All, Cache = false, Data = new byte[]{0, 1}},
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.All, Cache = false, FeeCap = 5, TxType = TxType.EIP1559, Data = new byte[]{0, 2, 3}},
            new() {SenderKey = GetPrivateKey(1), ContractPermissions = ITransactionPermissionContract.TxPermissions.All, Cache = false, GasPrice = 5, TxType = TxType.Legacy, Data = new byte[]{0, 2, 3}},
        ];

        return GetTestCases(tests, nameof(V4), CreateV4Transaction);
    }
    [TestCaseSource(nameof(V4Tests))]
    public async Task<(bool IsAllowed, bool Cache)> V4(Func<Task<TestTxPermissionsBlockchain>> chainFactory, Transaction tx) => await ChainTest(chainFactory, tx, 4);
    private static async Task<(bool IsAllowed, bool Cache)> ChainTest(Func<Task<TestTxPermissionsBlockchain>> chainFactory, Transaction tx, UInt256 version)
    {
        using TestTxPermissionsBlockchain chain = await chainFactory();
        Block? head = chain.BlockTree.Head;
        AcceptTxResult isAllowed = chain.PermissionBasedTxFilter.IsAllowed(tx, new TxFilterContext(head!.Header, chain.SpecProvider.GetSpec(head.Header)));
        Assert.That(chain.TransactionPermissionContractVersions.Get(head.Header.Hash), Is.EqualTo(version));
        return (isAllowed, chain.TxPermissionFilterCache.Permissions.Contains((head.Hash!, tx.SenderAddress!, tx.To)));
    }

    private static IEnumerable<TestCaseData> GetTestCases(IEnumerable<Test> tests, string testsName, Func<Test, ITransactionPermissionContract.TxPermissions, TransactionBuilder<Transaction>> transactionBuilder)
    {
        TestCaseData GetTestCase(
            Func<Task<TestTxPermissionsBlockchain>> chainFactory,
            Test test,
            ITransactionPermissionContract.TxPermissions txType)
        {
            bool result = (test.ContractPermissions & txType) != ITransactionPermissionContract.TxPermissions.None;
            return new TestCaseData(chainFactory, transactionBuilder(test, txType).TestObject)
                .SetName($"{testsName} - {test.Number}: Expected {test.ContractPermissions}, check {txType} is {result}")
                .SetCategory(testsName + "Tests")
                .Returns((result, test.Cache ?? true));
        }

        foreach (Test test in tests)
        {
            foreach (ITransactionPermissionContract.TxPermissions txType in TxPermissionsTypes)
            {
                async Task<TestTxPermissionsBlockchain> testFactory()
                {
                    Task<TestTxPermissionsBlockchain> chainTask = TestContractBlockchain.ForTest<TestTxPermissionsBlockchain, TxPermissionFilterTest>(testsName);
                    TestTxPermissionsBlockchain chain = await chainTask;
                    chain.TxPermissionFilterCache.Permissions.Clear();
                    chain.TransactionPermissionContractVersions.Clear();
                    return chain;
                }

                yield return GetTestCase(testFactory, test, txType);
            }
        }
    }

    private static PrivateKey GetPrivateKey(int key) => new(key.ToString("X64"));

    [TestCase(1UL, ExpectedResult = true)]
    [TestCase(3UL, ExpectedResult = true)]
    public bool allows_transactions_before_transitions(ulong blockNumber)
    {
        VersionedTransactionPermissionContract transactionPermissionContract = new(
            TestItem.AddressA,
            5,
            Substitute.For<IReadOnlyTxProcessorSource>(), new LruCache<ValueHash256, UInt256>(100, "TestCache"),
            LimboLogs.Instance,
            Substitute.For<ISpecProvider>());

        PermissionBasedTxFilter filter = new(transactionPermissionContract, new PermissionBasedTxFilter.Cache(), LimboLogs.Instance);
        return filter.IsAllowed(Build.A.Transaction.WithSenderAddress(TestItem.AddressB).TestObject, new TxFilterContext(Build.A.BlockHeader.WithNumber(blockNumber).TestObject, ReleaseSpecSubstitute.Create()));
    }

    public class TestTxPermissionsBlockchain : TestContractBlockchain
    {
        public PermissionBasedTxFilter PermissionBasedTxFilter => Container.Resolve<PermissionBasedTxFilter>();
        public PermissionBasedTxFilter.Cache TxPermissionFilterCache => Container.Resolve<PermissionBasedTxFilter.Cache>();
        public LruCache<ValueHash256, UInt256> TransactionPermissionContractVersions => Container.Resolve<AuraStatefulComponents>().TransactionPermissionContractVersions;

        protected override ContainerBuilder ConfigureContainer(ContainerBuilder builder, IConfigProvider configProvider) =>
            base.ConfigureContainer(builder, configProvider)
                .AddModule(new AuRaModule(CreateChainSpec()))
                .AddSingleton<ISealer>(NullSealEngine.Instance) // Sealer not configured in test
                .AddSingleton<PermissionBasedTxFilter, IReadOnlyTxProcessingEnvFactory, ISpecProvider, AuraStatefulComponents, PermissionBasedTxFilter.Cache>((envFactory, specProvider, auraStatefulComponents, txFilterCache) =>
                {
                    VersionedTransactionPermissionContract transactionPermissionContract = new(_contractAddress, 1,
                        envFactory.Create(), auraStatefulComponents.TransactionPermissionContractVersions, LimboLogs.Instance, specProvider);

                    return new PermissionBasedTxFilter(transactionPermissionContract, txFilterCache, LimboLogs.Instance);
                })
                .AddSingleton<IBlockValidationModule, TestValidationModule>()
                .AddScoped<IBlockProcessor, BlockProcessor>()
            ;

        private class TestValidationModule(PermissionBasedTxFilter permissionBasedFilter) : Module, IBlockValidationModule
        {
            // Override default tx filter
            protected override void Load(ContainerBuilder builder) =>
                builder.AddSingleton<ITxFilter>(permissionBasedFilter);
        }

        protected override async Task AddBlocksOnStart()
        {
            await AddBlock();
            GeneratedTransaction tx = Nethermind.Core.Test.Builders.Build.A.GeneratedTransaction.WithData(new byte[] { 0, 1 })
                .SignedAndResolved(GetPrivateKey(1)).WithChainId(105).WithGasPrice(0).WithValue(0).TestObject;
            await AddBlock(tx);
            await AddBlock(BuildSimpleTransaction.WithNonce(1).SignedAndResolved(TestItem.PrivateKeyA).TestObject, BuildSimpleTransaction.WithNonce(2).SignedAndResolved(TestItem.PrivateKeyA).TestObject);
        }
    }

    public class Test
    {
        private Address _to = null!;
        public PrivateKey SenderKey { get; set; } = null!;
        public PrivateKey? ToKey { get; set; }
        public UInt256 Value { get; set; } = 1;
        public byte[] Data { get; set; } = Bytes.Zero32;
        public UInt256 GasPrice { get; set; } = 0;

        public UInt256 GasPremium { get; set; } = 0;
        public UInt256 FeeCap { get; set; } = 0;
        public TxType TxType { get; set; } = TxType.Legacy;
        public Address Sender => SenderKey.Address;
        public Address To
        {
            get => _to ?? ToKey?.Address ?? Address.Zero;
            set => _to = value;
        }

        public ITransactionPermissionContract.TxPermissions ContractPermissions { get; set; }
        public bool? Cache { get; set; }
        public int Number => int.Parse(SenderKey.KeyBytes.ToHexString(), NumberStyles.HexNumber);
    }
}
