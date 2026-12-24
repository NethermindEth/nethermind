// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Abi;
using Nethermind.Blockchain.Data;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.AuRa.Contracts.DataStore;
using Nethermind.Core;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.State;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.AuRa.Test.Contract;

public class TxPriorityContractTests
{
    private static readonly byte[] FnSignature = { 0, 1, 2, 3 };
    private static readonly byte[] FnSignature2 = TxPriorityContract.Destination.FnSignatureEmpty;

    [Test]
    public async Task whitelist_empty_after_init()
    {
        using TxPermissionContractBlockchain chain = await TestContractBlockchain.ForTest<TxPermissionContractBlockchain, TxPriorityContractTests>();
        IEnumerable<Address> whiteList = chain.TxPriorityContract.SendersWhitelist.GetAllItemsFromBlock(chain.BlockTree.Head!.Header);
        Assert.That(whiteList, Is.Empty);
    }

    [Test]
    public async Task priorities_empty_after_init()
    {
        using TxPermissionContractBlockchain chain = await TestContractBlockchain.ForTest<TxPermissionContractBlockchain, TxPriorityContractTests>();
        IEnumerable<TxPriorityContract.Destination> priorities = chain.TxPriorityContract.Priorities.GetAllItemsFromBlock(chain.BlockTree.Head!.Header);
        Assert.That(priorities, Is.Empty);
    }

    [Test]
    public async Task mingas_empty_after_init()
    {
        using TxPermissionContractBlockchain chain = await TestContractBlockchain.ForTest<TxPermissionContractBlockchain, TxPriorityContractTests>();
        IEnumerable<TxPriorityContract.Destination> minGas = chain.TxPriorityContract.MinGasPrices.GetAllItemsFromBlock(chain.BlockTree.Head!.Header);
        Assert.That(minGas, Is.Empty);
    }

    [Test]
    public async Task getters_return_empty_when_contract_does_not_exist()
    {
        using TxPermissionContractBlockchain chain = await TestContractBlockchain.ForTest<TxPermissionContractBlockchain, TxPriorityContractTests>();
        TxPriorityContract contract = new(Address.FromNumber(1000), chain.ReadOnlyTxProcessingEnvFactory.Create());
        BlockHeader head = chain.BlockTree.Head!.Header;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(contract.GetSendersWhitelist(head), Is.Empty);
            Assert.That(contract.GetMinGasPrices(head), Is.Empty);
            Assert.That(contract.GetPriorities(head), Is.Empty);
        }
    }

    [Test]
    public async Task whitelist_should_return_correctly()
    {
        using TxPermissionContractBlockchainWithBlocks chain = await TestContractBlockchain.ForTest<TxPermissionContractBlockchainWithBlocks, TxPriorityContractTests>();
        IEnumerable<Address> whiteList = chain.TxPriorityContract.SendersWhitelist.GetAllItemsFromBlock(chain.BlockTree.Head!.Header);
        IEnumerable<Address> whiteListInContract = chain.SendersWhitelist.GetItemsFromContractAtBlock(chain.BlockTree.Head.Header);
        object[] expected = { TestItem.AddressA, TestItem.AddressC };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(whiteList, Is.EquivalentTo(expected));
            Assert.That(whiteListInContract, Is.EquivalentTo(expected));
        }
    }

    [Test]
    public async Task priority_should_return_correctly()
    {
        using TxPermissionContractBlockchainWithBlocks chain = await TestContractBlockchain.ForTest<TxPermissionContractBlockchainWithBlocks, TxPriorityContractTests>();
        IEnumerable<TxPriorityContract.Destination> priorities = chain.TxPriorityContract.Priorities.GetAllItemsFromBlock(chain.BlockTree.Head!.Header);
        IEnumerable<TxPriorityContract.Destination> prioritiesInContract = chain.Priorities.GetItemsFromContractAtBlock(chain.BlockTree.Head.Header);
        TxPriorityContract.Destination[] expected =
        {
            new(TestItem.AddressB, FnSignature, 3, TxPriorityContract.DestinationSource.Contract, 2),
            new(TestItem.AddressA, FnSignature2, 1, TxPriorityContract.DestinationSource.Contract, 1),
            new(TestItem.AddressB, FnSignature2, 4, TxPriorityContract.DestinationSource.Contract, 1),
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(priorities, Is.EquivalentTo(expected)
                .UsingPropertiesComparer<TxPriorityContract.Destination>(
                    static options => options.Excluding(static destination => destination.BlockNumber)));
            Assert.That(prioritiesInContract, Is.EquivalentTo(expected).UsingPropertiesComparer());
        }
    }

    [Test]
    public async Task mingas_should_return_correctly()
    {
        using TxPermissionContractBlockchainWithBlocks chain = await TestContractBlockchain.ForTest<TxPermissionContractBlockchainWithBlocks, TxPriorityContractTests>();
        IEnumerable<TxPriorityContract.Destination> minGasPrices = chain.TxPriorityContract.MinGasPrices.GetAllItemsFromBlock(chain.BlockTree.Head!.Header);
        IEnumerable<TxPriorityContract.Destination> minGasPricesInContract = chain.MinGasPrices.GetItemsFromContractAtBlock(chain.BlockTree.Head.Header);
        TxPriorityContract.Destination[] expected =
        {
            new(TestItem.AddressB, FnSignature2, 4, TxPriorityContract.DestinationSource.Contract, 1),
            new(TestItem.AddressB, FnSignature, 2, TxPriorityContract.DestinationSource.Contract, 2),
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(minGasPrices, Is.EquivalentTo(expected)
                .UsingPropertiesComparer<TxPriorityContract.Destination>(
                    static options => options.Excluding(static destination => destination.BlockNumber)));

            Assert.That(minGasPricesInContract, Is.EquivalentTo(expected).UsingPropertiesComparer());
        }
    }

    [Test]
    public async Task whitelist_should_return_correctly_with_local_storage([Values(true, false)] bool fileFirst)
    {
        using TxPermissionContractBlockchainWithBlocksAndLocalData chain = fileFirst
            ? await TestContractBlockchain.ForTest<TxPermissionContractBlockchainWithBlocksAndLocalDataBeforeStart, TxPriorityContractTests>()
            : await TestContractBlockchain.ForTest<TxPermissionContractBlockchainWithBlocksAndLocalData, TxPriorityContractTests>();

        if (!await chain.FileSemaphore.WaitAsync(100))
        {
            Assert.Fail("File not written");
        }

        // Poll on the test thread until the file watcher loads the data. A timeout with
        // stale or empty data fails here instead of skipping the assert.
        Assert.That(() => chain.LocalDataSource.Data?.Whitelist,
            Is.Not.Null.And.EquivalentTo(new object[] { TestItem.AddressD, TestItem.AddressB }).After(5000, 50));

        object[] expected = { TestItem.AddressD, TestItem.AddressB, TestItem.AddressA, TestItem.AddressC };

        // The stores consume the data inside the Changed event, after Data is already visible;
        // poll so this assert does not race that handoff.
        Assert.That(() => chain.SendersWhitelist.GetItemsFromContractAtBlock(chain.BlockTree.Head!.Header),
            Is.EquivalentTo(expected).After(5000, 50));
    }

    [Test]
    public async Task priority_should_return_correctly_with_local_storage([Values(true, false)] bool fileFirst)
    {
        using TxPermissionContractBlockchainWithBlocksAndLocalData chain = fileFirst
            ? await TestContractBlockchain.ForTest<TxPermissionContractBlockchainWithBlocksAndLocalDataBeforeStart, TxPriorityContractTests>()
            : await TestContractBlockchain.ForTest<TxPermissionContractBlockchainWithBlocksAndLocalData, TxPriorityContractTests>();

        TxPriorityContract.Destination[] expected =
        {
            new(TestItem.AddressB, FnSignature, 5, TxPriorityContract.DestinationSource.Local),
            new(TestItem.AddressC, FnSignature, 1, TxPriorityContract.DestinationSource.Local),
            new(TestItem.AddressB, FnSignature2, 1, TxPriorityContract.DestinationSource.Local),
            new(TestItem.AddressA, TxPriorityContract.Destination.FnSignatureEmpty, UInt256.One, TxPriorityContract.DestinationSource.Contract, 1),
        };

        if (!await chain.FileSemaphore.WaitAsync(100))
        {
            Assert.Fail("File not written");
        }

        Assert.That(() => chain.LocalDataSource.Data?.Priorities,
            Is.Not.Null.And.EquivalentTo(expected.Where(e => e.Source == TxPriorityContract.DestinationSource.Local))
                .UsingPropertiesComparer().After(5000, 50));

        Assert.That(() => chain.Priorities.GetItemsFromContractAtBlock(chain.BlockTree.Head!.Header),
            Is.EquivalentTo(expected).UsingPropertiesComparer().After(5000, 50));
    }

    [Test]
    public async Task mingas_should_return_correctly_with_local_storage([Values(true, false)] bool fileFirst)
    {
        using TxPermissionContractBlockchainWithBlocksAndLocalData chain = fileFirst
            ? await TestContractBlockchain.ForTest<TxPermissionContractBlockchainWithBlocksAndLocalDataBeforeStart, TxPriorityContractTests>()
            : await TestContractBlockchain.ForTest<TxPermissionContractBlockchainWithBlocksAndLocalData, TxPriorityContractTests>();

        TxPriorityContract.Destination[] expected =
        {
            new(TestItem.AddressB, FnSignature, 5, TxPriorityContract.DestinationSource.Local),
            new(TestItem.AddressB, FnSignature2, 1, TxPriorityContract.DestinationSource.Local),
            new(TestItem.AddressC, FnSignature, 1, TxPriorityContract.DestinationSource.Local),
        };

        if (!await chain.FileSemaphore.WaitAsync(100))
        {
            Assert.Fail("File not written");
        }

        Assert.That(() => chain.LocalDataSource.Data?.MinGasPrices,
            Is.Not.Null.And.EquivalentTo(expected.Where(e => e.Source == TxPriorityContract.DestinationSource.Local))
                .UsingPropertiesComparer().After(5000, 50));

        Assert.That(() => chain.MinGasPrices.GetItemsFromContractAtBlock(chain.BlockTree.Head!.Header),
            Is.EquivalentTo(expected).UsingPropertiesComparer().After(5000, 50));
    }

    public class TxPermissionContractBlockchain : TestContractBlockchain
    {
        public TxPriorityContract TxPriorityContract { get; private set; } = null!;
        public DictionaryContractDataStore<TxPriorityContract.Destination> Priorities { get; private set; } = null!;

        public DictionaryContractDataStore<TxPriorityContract.Destination> MinGasPrices { get; private set; } = null!;

        public ContractDataStoreWithLocalData<Address> SendersWhitelist { get; private set; } = null!;

        protected virtual ILocalDataSource<IEnumerable<Address>> GetWhitelistLocalDataStore() => new EmptyLocalDataSource<IEnumerable<Address>>();

        protected virtual ILocalDataSource<IEnumerable<TxPriorityContract.Destination>>? GetMinGasPricesLocalDataStore() => null;

        protected virtual ILocalDataSource<IEnumerable<TxPriorityContract.Destination>>? GetPrioritiesLocalDataStore() => null;

        protected override Task AddBlocksOnStart()
        {

            TxPriorityContract = new TxPriorityContract(TestItem.AddressA,
                ReadOnlyTxProcessingEnvFactory.Create());

            Priorities = new DictionaryContractDataStore<TxPriorityContract.Destination>(
                new TxPriorityContract.DestinationSortedListContractDataStoreCollection(),
                TxPriorityContract.Priorities,
                BlockTree,
                ReceiptStorage,
                LimboLogs.Instance,
                GetPrioritiesLocalDataStore());

            MinGasPrices = new DictionaryContractDataStore<TxPriorityContract.Destination>(
                new TxPriorityContract.DestinationSortedListContractDataStoreCollection(),
                TxPriorityContract.MinGasPrices,
                BlockTree,
                ReceiptStorage,
                LimboLogs.Instance,
                GetMinGasPricesLocalDataStore());

            SendersWhitelist = new ContractDataStoreWithLocalData<Address>(new HashSetContractDataStoreCollection<Address>(),
                TxPriorityContract.SendersWhitelist,
                BlockTree,
                ReceiptStorage,
                LimboLogs.Instance,
                GetWhitelistLocalDataStore());
            return Task.CompletedTask;
        }
    }

    public class TxPermissionContractBlockchainWithBlocks : TxPermissionContractBlockchain
    {
        private static readonly AbiSignature<(Address, byte[], UInt256)> SetPrioritySignature =
            new AbiSignature("setPriority").With(AbiType.Address, AbiType.BytesM(4), AbiType.UInt256);

        private static readonly AbiSignature<Address[]> SetSendersWhitelistSignature =
            new AbiSignature("setSendersWhitelist").With(AbiType.Array(AbiType.Address));

        private static readonly AbiSignature<(Address, byte[], UInt256)> SetMinGasPriceSignature =
            new AbiSignature("setMinGasPrice").With(AbiType.Address, AbiType.BytesM(4), AbiType.UInt256);

        protected override async Task AddBlocksOnStart()
        {
            await base.AddBlocksOnStart();

            EthereumEcdsa ecdsa = new(ChainSpec.ChainId);

            await AddBlock(
                SignTransactions(ecdsa, TestItem.PrivateKeyA, 1,
                    SetPriority(TestItem.AddressA, FnSignature2, UInt256.One),
                    SetPriority(TestItem.AddressB, FnSignature, 10),
                    SetPriority(TestItem.AddressB, FnSignature2, 4),

                    SetMinGasPrice(TestItem.AddressB, FnSignature, 10),
                    SetMinGasPrice(TestItem.AddressB, FnSignature2, 4),
                    SetSendersWhitelist(TestItem.AddressA, TestItem.AddressB))
            );

            await AddBlock(
                SignTransactions(ecdsa, TestItem.PrivateKeyA, StateReader.GetNonce(BlockTree.Head!.Header, TestItem.PrivateKeyA.Address),
                    // overrides for some of previous block values:
                    SetPriority(TestItem.AddressB, FnSignature, 3),

                    SetMinGasPrice(TestItem.AddressB, FnSignature, 2),

                    SetSendersWhitelist(TestItem.AddressA, TestItem.AddressC))
            );
        }

        private Transaction SetPriority(Address target, byte[] fnSignature, UInt256 weight) =>
            GenerateTransaction(AbiCodec.Encode(SetPrioritySignature, (target, fnSignature, weight)));

        private Transaction SetSendersWhitelist(params Address[] addresses) =>
            GenerateTransaction(AbiCodec.Encode(SetSendersWhitelistSignature, addresses));

        private Transaction SetMinGasPrice(Address target, byte[] fnSignature, UInt256 weight) =>
            GenerateTransaction(AbiCodec.Encode(SetMinGasPriceSignature, (target, fnSignature, weight)));

        private Transaction GenerateTransaction(byte[] data)
        {
            GeneratedTransaction transaction = new()
            {
                Data = data,
                To = TxPriorityContract.ContractAddress,
                SenderAddress = TxPriorityContract.ContractAddress,
                GasLimit = Blockchain.Contracts.Contract.DefaultContractGasLimit,
            };

            transaction.Hash = transaction.CalculateHash();
            return transaction;
        }

        public override async Task<Block> AddBlock(params Transaction[] transactions)
        {
            Block b = await base.AddBlock(transactions);

            // ContractDataStore tracks items from blocks asynchronously off the NewHeadBlock event.
            // Awaiting the latest refresh for each store eliminates the time-based race.
            await Task.WhenAll(
                Priorities.ContractDataStore.LatestRefreshTask,
                MinGasPrices.ContractDataStore.LatestRefreshTask,
                SendersWhitelist.LatestRefreshTask);
            return b;
        }

        private Transaction[] SignTransactions(IEthereumEcdsa ecdsa, PrivateKey key, ulong baseNonce, params Transaction[] transactions)
        {
            for (uint index = 0; index < transactions.Length; index++)
            {
                Transaction transaction = transactions[index];
                transaction.Nonce = index + baseNonce;
                ecdsa.Sign(key, transaction, true);
                transaction.SenderAddress = key.Address;
                transaction.Hash = transaction.CalculateHash();
            }

            return transactions;
        }
    }

    public class TxPermissionContractBlockchainWithBlocksAndLocalData : TxPermissionContractBlockchainWithBlocks
    {
        public TxPriorityContract.LocalDataSource LocalDataSource { get; private set; } = null!;

        public TempPath TempFile { get; set; } = null!;

        private SemaphoreSlim Semaphore { get; set; } = null!;
        public SemaphoreSlim FileSemaphore { get; set; } = null!;

        public int Interval => 10;

        protected override ILocalDataSource<IEnumerable<TxPriorityContract.Destination>> GetPrioritiesLocalDataStore() =>
            LocalDataSource.GetPrioritiesLocalDataSource();

        protected override ILocalDataSource<IEnumerable<Address>> GetWhitelistLocalDataStore() =>
            LocalDataSource.GetWhitelistLocalDataSource();

        protected override ILocalDataSource<IEnumerable<TxPriorityContract.Destination>> GetMinGasPricesLocalDataStore() =>
            LocalDataSource.GetMinGasPricesLocalDataSource();

        protected override Task<TestBlockchain> Build(Action<ContainerBuilder>? configurer = null)
        {
            TempFile = TempPath.GetTempFile();
            LocalDataSource = new TxPriorityContract.LocalDataSource(TempFile.Path, new EthereumJsonSerializer(), new RealFileSystem(), LimboLogs.Instance, Interval);

            FileSemaphore = new SemaphoreSlim(0);
            Semaphore = new SemaphoreSlim(0);
            LocalDataSource.Changed += OnLocalDataChanged;

            LocalData = new TxPriorityContract.LocalData()
            {
                Priorities = new[]
                {
                    new TxPriorityContract.Destination(TestItem.AddressB, FnSignature, 5),
                    new TxPriorityContract.Destination(TestItem.AddressC, FnSignature, 1),
                    new TxPriorityContract.Destination(TestItem.AddressB, FnSignature2, 1),
                },
                MinGasPrices = new[]
                {
                    new TxPriorityContract.Destination(TestItem.AddressB, FnSignature, 5),
                    new TxPriorityContract.Destination(TestItem.AddressC, FnSignature, 1),
                    new TxPriorityContract.Destination(TestItem.AddressB, FnSignature2, 1),
                },
                Whitelist = new[] { TestItem.AddressD, TestItem.AddressB }
            };

            return base.Build(configurer: configurer);
        }

        public override void Dispose()
        {
            LocalDataSource.Changed -= OnLocalDataChanged;
            LocalDataSource.Dispose();
            base.Dispose();
            TempFile?.Dispose();
            Semaphore.Dispose();
            FileSemaphore?.Dispose();
        }

        private void OnLocalDataChanged(object? sender, EventArgs args) => Semaphore.Release();

        protected virtual bool FileFirst => false;

        private TxPriorityContract.LocalData LocalData { get; set; } = null!;

        protected override async Task AddBlocksOnStart()
        {
            if (FileFirst)
            {
                // The data stores do not exist yet, so only write the file here. The stores
                // load it when they start. Subscribing to their Loaded events at this point
                // dereferences null.
                WriteFile(LocalData);
                FileSemaphore.Release();
            }

            await base.AddBlocksOnStart();

            if (!FileFirst)
            {
                await AddFile();
            }

            await Semaphore.WaitAsync(100);
        }

        private async Task AddFile()
        {
            SemaphoreSlim fileSemaphore = new(0);
            void releaseHandler(object? sender, EventArgs args) => fileSemaphore.Release();
            SendersWhitelist.Loaded += releaseHandler;
            ((ContractDataStoreWithLocalData<TxPriorityContract.Destination>)MinGasPrices.ContractDataStore).Loaded += releaseHandler;
            ((ContractDataStoreWithLocalData<TxPriorityContract.Destination>)Priorities.ContractDataStore).Loaded += releaseHandler;

            WriteFile(LocalData);
            FileSemaphore.Release();
            await fileSemaphore.WaitAsync(100);
            await fileSemaphore.WaitAsync(100);
            await fileSemaphore.WaitAsync(100);
        }

        private void WriteFile(TxPriorityContract.LocalData localData) =>
            File.WriteAllText(TempFile.Path, new EthereumJsonSerializer().Serialize(localData));
    }

    private class TxPermissionContractBlockchainWithBlocksAndLocalDataBeforeStart : TxPermissionContractBlockchainWithBlocksAndLocalData
    {
        protected override bool FileFirst => true;
    }
}
