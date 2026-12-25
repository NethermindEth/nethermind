// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Contracts;
using Nethermind.AuRa.Test.Contract;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.AuRa.Transactions;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.TxPool;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;

namespace Nethermind.AuRa.Test.Transactions;

public class TxCertifierFilterTests
{
    private ICertifierContract _certifierContract = null!;
    private ITxFilter _notCertifiedFilter = null!;
    private TxCertifierFilter _filter = null!;
    private ISpecProvider _specProvider = null!;

    [SetUp]
    public void SetUp()
    {
        _certifierContract = Substitute.For<ICertifierContract>();
        _notCertifiedFilter = Substitute.For<ITxFilter>();
        _specProvider = Substitute.For<ISpecProvider>();

        _notCertifiedFilter.IsAllowed(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>())
            .Returns(AcceptTxResult.Invalid);

        _certifierContract.Certified(Arg.Any<BlockHeader>(),
            Arg.Is<Address>(static a => TestItem.Addresses.Take(3).Contains(a)))
            .Returns(true);

        _filter = new TxCertifierFilter(_certifierContract, _notCertifiedFilter, LimboLogs.Instance);
    }

    [Test]
    public void should_allow_addresses_from_contract()
    {
        ShouldAllowAddress(TestItem.Addresses.First());
        ShouldAllowAddress(TestItem.Addresses.First());
        ShouldAllowAddress(TestItem.Addresses.Skip(1).First());
        ShouldAllowAddress(TestItem.Addresses.Skip(2).First());
    }

    [Test]
    public void should_not_allow_addresses_from_outside_contract() =>
        ShouldAllowAddress(TestItem.AddressA, expected: false);

    [Test]
    public void should_not_allow_null_sender() =>
        ShouldAllowAddress(null, expected: false);

    [Test]
    public void should_not_allow_addresses_on_contract_error()
    {
        Address address = TestItem.Addresses.First();
        _certifierContract.Certified(Arg.Any<BlockHeader>(), address).Throws(new ContractException(string.Empty));
        ShouldAllowAddress(address, expected: false);
    }

    [Test]
    public void should_default_to_inner_contract_on_non_zero_transactions([Values] bool expected)
    {
        _notCertifiedFilter.IsAllowed(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>())
            .Returns(expected ? AcceptTxResult.Accepted : AcceptTxResult.Invalid);

        ShouldAllowAddress(TestItem.Addresses.First(), 1ul, expected);
    }

    [Test]
    public void Passes_the_context_to_the_filter_for_transactions_it_does_not_certify()
    {
        TxCertifierFilter filter = new(_certifierContract, new BaseFeeTxFilter(), LimboLogs.Instance);
        ReleaseSpec london = new() { IsEip1559Enabled = true };
        // The parent used its gas target at 1 gwei, so its next base fee is 1 gwei; the context carries 7 gwei.
        BlockHeader parent = Build.A.BlockHeader.WithNumber(10).WithBaseFee(1.GWei).WithGasLimit(30_000_000).WithGasUsed(15_000_000).TestObject;
        Transaction tx = Build.A.Transaction.WithType(TxType.EIP1559).WithMaxFeePerGas(5.GWei).WithMaxPriorityFeePerGas(1.GWei)
            .WithSenderAddress(TestItem.AddressA).TestObject;
        Transaction certified = Build.A.Transaction.WithType(TxType.EIP1559).WithMaxFeePerGas(0).WithMaxPriorityFeePerGas(0)
            .WithSenderAddress(TestItem.Addresses.First()).TestObject;
        TxFilterContext context = new(parent, london, 7.GWei);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)filter.IsAllowed(tx, new TxFilterContext(parent, london)), Is.True);
            Assert.That(filter.IsAllowed(tx, in context).ToString(), Is.EqualTo(
                $"{AcceptTxResult.FeeTooLow}, MaxFeePerGas too low. MaxFeePerGas: 5000000000, BaseFee: 7000000000, MaxPriorityFeePerGas:1000000000, Block number: 11"));
            Assert.That(filter.IsAllowed(certified, in context).ToString(), Is.EqualTo(nameof(AcceptTxResult.Accepted)));
            Assert.That(certified.IsServiceTransaction, Is.True);
        }
    }

    private void ShouldAllowAddress(Address? address, ulong gasPrice = 0ul, bool expected = true) =>
        Assert.That(_filter.IsAllowed(
            Build.A.Transaction.WithGasPrice(gasPrice).WithSenderAddress(address).TestObject,
            new TxFilterContext(Build.A.BlockHeader.TestObject, ReleaseSpecSubstitute.Create())).Equals(AcceptTxResult.Accepted), Is.EqualTo(expected));

    [Test]
    public async Task should_only_allow_addresses_from_contract_on_chain()
    {
        using TestTxPermissionsBlockchain chain = await TestContractBlockchain.ForTest<TestTxPermissionsBlockchain, TxCertifierFilterTests>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.CertifierContract.Certified(chain.BlockTree.Head!.Header, TestItem.AddressA), Is.False);
            Assert.That(chain.CertifierContract.Certified(chain.BlockTree.Head.Header, new Address("0xbbcaa8d48289bb1ffcf9808d9aa4b1d215054c78")), Is.True);
        }
    }

    [Test]
    public async Task should_not_certify_when_contract_does_not_exist()
    {
        using TestTxPermissionsBlockchain chain = await TestContractBlockchain.ForTest<TestTxPermissionsBlockchain, TxCertifierFilterTests>();
        RegisterContract registerContract = new(Address.FromNumber(1000), chain.ReadOnlyTxProcessingEnvFactory.Create());
        CertifierContract contract = new(registerContract, chain.ReadOnlyTxProcessingEnvFactory.Create());
        Assert.That(contract.Certified(chain.BlockTree.Head!.Header, new Address("0xbbcaa8d48289bb1ffcf9808d9aa4b1d215054c78")), Is.False);
    }

    [Test]
    public async Task should_not_certify_after_registry_stops_resolving_the_contract()
    {
        using TestTxPermissionsBlockchain chain = await TestContractBlockchain.ForTest<TestTxPermissionsBlockchain, TxCertifierFilterTests>();
        Address certified = new("0xbbcaa8d48289bb1ffcf9808d9aa4b1d215054c78");
        BlockHeader resolved = chain.BlockTree.Head!.Header;
        IRegisterContract registry = Substitute.For<IRegisterContract>();
        registry.TryGetAddress(resolved, CertifierContract.ServiceTransactionContractRegistryName, out Arg.Any<Address>())
            .Returns(call =>
            {
                call[2] = new Address("0x5000000000000000000000000000000000000001");
                return true;
            });
        CertifierContract contract = new(registry, chain.ReadOnlyTxProcessingEnvFactory.Create());
        Assert.That(contract.Certified(resolved, certified), Is.True);

        BlockHeader unresolved = (await chain.AddBlock()).Header;
        Assert.That(contract.Certified(unresolved, certified), Is.False);
    }

    [Test]
    public async Task registry_contract_returns_correct_address()
    {
        using TestTxPermissionsBlockchain chain = await TestContractBlockchain.ForTest<TestTxPermissionsBlockchain, TxCertifierFilterTests>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.RegisterContract.TryGetAddress(chain.BlockTree.Head!.Header, CertifierContract.ServiceTransactionContractRegistryName, out Address address), Is.True);
            Assert.That(address, Is.EqualTo(new Address("0x5000000000000000000000000000000000000001")));
        }
    }

    [Test]
    public async Task registry_contract_returns_not_found_when_key_does_not_exist()
    {
        using TestTxPermissionsBlockchain chain = await TestContractBlockchain.ForTest<TestTxPermissionsBlockchain, TxCertifierFilterTests>();
        Assert.That(chain.RegisterContract.TryGetAddress(chain.BlockTree.Head!.Header, "not existing key", out Address _), Is.False);
    }

    [Test]
    public async Task registry_contract_returns_not_found_when_contract_does_not_exist()
    {
        using TestTxPermissionsBlockchain chain = await TestContractBlockchain.ForTest<TestTxPermissionsBlockchain, TxCertifierFilterTests>();
        RegisterContract contract = new(Address.FromNumber(1000), chain.ReadOnlyTxProcessingEnvFactory.Create());
        Assert.That(contract.TryGetAddress(chain.BlockTree.Head!.Header, CertifierContract.ServiceTransactionContractRegistryName, out Address _), Is.False);
    }

    public class TestTxPermissionsBlockchain : TestContractBlockchain
    {
        public RegisterContract RegisterContract { get; private set; } = null!;
        public CertifierContract CertifierContract { get; private set; } = null!;

        protected override async Task<TestBlockchain> Build(Action<ContainerBuilder>? configurer = null)
        {
            TestBlockchain blockchain = await base.Build(configurer);
            RegisterContract = new RegisterContract(ChainSpec.Parameters.Registrar!, ReadOnlyTxProcessingEnvFactory.Create());
            CertifierContract = new CertifierContract(
                RegisterContract,
                ReadOnlyTxProcessingEnvFactory.Create());
            return blockchain;
        }

        protected override Task AddBlocksOnStart() => Task.CompletedTask;
    }
}
