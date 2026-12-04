// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Evm.Precompiles;
using Nethermind.Specs;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.Evm.State;
using Nethermind.State;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Store.Test
{
    [TestFixture(false)]
    [TestFixture(true)]
    [Parallelizable(ParallelScope.All)]
    public class StateReaderTests(bool useFlat)
    {
        private static readonly Hash256 Hash1 = Keccak.Compute("1");
        private readonly Address _address1 = new(Hash1);
        private static readonly ILogManager Logger = LimboLogs.Instance;

        private sealed class Context : IDisposable
        {
            public IWorldState WorldState { get; }
            public IStateReader Reader { get; }
            private readonly IContainer? _container;

            public Context(bool useFlat)
            {
                if (useFlat)
                {
                    (WorldState, Reader, _container) = TestWorldStateFactory.CreateFlatForTestWithStateReader();
                }
                else
                {
                    (WorldState, Reader) = TestWorldStateFactory.CreateForTestWithStateReader();
                }
            }

            public BlockHeader CommitAndCapture(Action<IWorldState> populate, ulong blockNumber = 0)
            {
                using IDisposable _ = WorldState.BeginScope(IWorldState.PreGenesis);
                populate(WorldState);
                WorldState.Commit(MuirGlacier.Instance);
                WorldState.CommitTree(blockNumber);
                return Build.A.BlockHeader.WithNumber(blockNumber).WithStateRoot(WorldState.StateRoot).TestObject;
            }

            public void Dispose() => _container?.Dispose();
        }

        [Test]
        public void Can_ask_about_balance_in_parallel()
        {
            IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec((ForkActivation)MainnetSpecProvider.ConstantinopleFixBlockNumber);
            using Context ctx = new(useFlat);
            IWorldState provider = ctx.WorldState;
            IStateReader reader = ctx.Reader;

            using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

            provider.CreateAccount(_address1, 0, nonce: 7);
            provider.AddToBalance(_address1, 1, spec);
            provider.Commit(spec);
            provider.CommitTree(0);
            BlockHeader baseBlock0 = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;

            provider.AddToBalance(_address1, 1, spec);
            provider.Commit(spec);
            provider.CommitTree(0);
            BlockHeader baseBlock1 = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;

            provider.AddToBalance(_address1, 1, spec);
            provider.Commit(spec);
            provider.CommitTree(0);
            BlockHeader baseBlock2 = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;

            provider.AddToBalance(_address1, 1, spec);
            provider.Commit(spec);
            provider.CommitTree(0);
            BlockHeader baseBlock3 = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;

            provider.CommitTree(0);

            Task a = StartTask(reader, baseBlock0, 1);
            Task b = StartTask(reader, baseBlock1, 2);
            Task c = StartTask(reader, baseBlock2, 3);
            Task d = StartTask(reader, baseBlock3, 4);

            Task.WhenAll(a, b, c, d).Wait();
        }

        [Test]
        public void Can_ask_about_storage_in_parallel()
        {
            StorageCell storageCell = new(_address1, UInt256.One);
            IReleaseSpec spec = MuirGlacier.Instance;
            using Context ctx = new(useFlat);
            IWorldState provider = ctx.WorldState;
            IStateReader reader = ctx.Reader;
            using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

            void UpdateStorageValue(byte[] newValue) => provider.Set(storageCell, new UInt256(newValue, isBigEndian: true));

            void AddOneToBalance() => provider.AddToBalance(_address1, 1, spec);

            void CommitEverything()
            {
                provider.Commit(spec);
                provider.CommitTree(0);
            }

            provider.CreateAccount(_address1, 1);
            CommitEverything();

            AddOneToBalance();
            UpdateStorageValue(new byte[] { 1 });
            CommitEverything();
            BlockHeader baseBlock0 = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;

            AddOneToBalance();
            UpdateStorageValue(new byte[] { 2 });
            CommitEverything();
            BlockHeader baseBlock1 = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;

            AddOneToBalance();
            UpdateStorageValue(new byte[] { 3 });
            CommitEverything();
            BlockHeader baseBlock2 = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;

            AddOneToBalance();
            UpdateStorageValue(new byte[] { 4 });
            CommitEverything();
            BlockHeader baseBlock3 = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;

            Task a = StartStorageTask(reader, baseBlock0, storageCell, new byte[] { 1 });
            Task b = StartStorageTask(reader, baseBlock1, storageCell, new byte[] { 2 });
            Task c = StartStorageTask(reader, baseBlock2, storageCell, new byte[] { 3 });
            Task d = StartStorageTask(reader, baseBlock3, storageCell, new byte[] { 4 });

            Task.WhenAll(a, b, c, d).Wait();
        }

        [Test]
        public void Non_existing()
        {
            StorageCell storageCell = new(_address1, UInt256.One);
            IReleaseSpec spec = MuirGlacier.Instance;

            using Context ctx = new(useFlat);
            IWorldState provider = ctx.WorldState;
            IStateReader reader = ctx.Reader;
            using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

            void CommitEverything()
            {
                provider.Commit(spec);
                provider.CommitTree(0);
            }

            provider.CreateAccount(_address1, 1);
            provider.Set(storageCell, new UInt256(new byte[] { 1 }, isBigEndian: true));
            CommitEverything();
            Hash256 stateRoot0 = provider.StateRoot;

            reader.GetStorage(Build.A.BlockHeader.WithStateRoot(stateRoot0).TestObject, _address1, storageCell.Index + 1, out UInt256 missing);
            Assert.That(missing, Is.EqualTo(UInt256.Zero));
        }

        private Task StartTask(IStateReader reader, BlockHeader baseBlock, UInt256 value) => Task.Run(
                () =>
                {
                    for (int i = 0; i < 10000; i++)
                    {
                        using (Assert.EnterMultipleScope())
                        {
                            Assert.That(reader.TryGetAccount(baseBlock, _address1, out AccountStruct account), Is.True);
                            Assert.That(account.Balance, Is.EqualTo(value));
                            Assert.That(account.Nonce, Is.EqualTo(7UL));
                        }
                    }
                });

        private Task StartStorageTask(IStateReader reader, BlockHeader baseBlock, StorageCell storageCell, byte[] value) => Task.Run(
                () =>
                {
                    for (int i = 0; i < 1000; i++)
                    {
                        reader.GetStorage(baseBlock, storageCell.Address, storageCell.Index, out UInt256 result);
                        Assert.That(result, Is.EqualTo(new UInt256(value, isBigEndian: true)));
                    }
                });

        public static readonly UInt256[] StorageValues =
            [UInt256.Zero, UInt256.One, new(0x010203), new(1_000_000_000_000_000_000UL), new(1, 2, 3, 4), UInt256.MaxValue];

        [Test]
        public void Get_storage([ValueSource(nameof(StorageValues))] UInt256 initialValue)
        {
            /* all testing will be touching just a single storage cell */
            StorageCell storageCell = new(_address1, UInt256.One);

            using Context ctx = new(useFlat);
            IWorldState state = ctx.WorldState;
            IStateReader reader = ctx.Reader;
            BlockHeader baseBlock;
            using (IDisposable _ = state.BeginScope(IWorldState.PreGenesis))
            {
                /* to start with we need to create an account that we will be setting storage at */
                state.CreateAccount(storageCell.Address, UInt256.One);
                state.Commit(MuirGlacier.Instance);
                state.CommitTree(1);

                /* at this stage we have an account with empty storage at the address that we want to test */

                state.Set(storageCell, in initialValue);
                state.Commit(MuirGlacier.Instance);
                state.CommitTree(2);
                baseBlock = Build.A.BlockHeader.WithNumber(2).WithStateRoot(state.StateRoot).TestObject;
            }

            reader.GetStorage(baseBlock, _address1, storageCell.Index, out UInt256 retrieved);
            Assert.That(retrieved, Is.EqualTo(initialValue));

            /* Now we are testing scenario where the storage is being changed by the block processor.
               To do that we create some different storage / state access stack that represents the processor.
               It is a different stack of objects than the one that is used by the blockchain bridge. */
            // Note: There is only one global IWorldState and IStateReader now. With pruning trie store, the data is
            // not written to db immediately.

            byte[] newValue = new byte[] { 1, 2, 3, 4, 5 };

            IWorldState processorStateProvider = state; // They are the same

            using (IDisposable _ = processorStateProvider.BeginScope(baseBlock))
            {
                processorStateProvider.Set(storageCell, new UInt256(newValue, isBigEndian: true));
                processorStateProvider.Commit(MuirGlacier.Instance);
                processorStateProvider.CommitTree(baseBlock.Number + 1);
                baseBlock = Build.A.BlockHeader.WithParent(baseBlock).WithStateRoot(state.StateRoot).TestObject;
            }

            reader.GetStorage(baseBlock, storageCell.Address, storageCell.Index, out retrieved);
            Assert.That(retrieved, Is.EqualTo(new UInt256(newValue, isBigEndian: true)));

            /* If it failed then it means that the blockchain bridge cached the previous call value */
        }


        [Test]
        public void Get_storage_returns_zero_when_missing([Values] bool accountExists)
        {
            using Context ctx = new(useFlat);
            BlockHeader header = ctx.CommitAndCapture(state =>
            {
                state.CreateAccount(TestItem.AddressB, 1);
                if (accountExists) state.CreateAccount(_address1, 1);
            });

            ctx.Reader.GetStorage(header, _address1, UInt256.One, out UInt256 value);

            Assert.That(value, Is.EqualTo(UInt256.Zero));
        }

        public static System.Collections.Generic.IEnumerable<TestCaseData> ReaderApiSmokeCases
        {
            get
            {
                yield return new TestCaseData((Action<IStateReader, BlockHeader>)((r, h) =>
                    Assert.That(r.CollectStats(h, new MemDb(), Logger).AccountCount, Is.EqualTo(1)))).SetName("CollectStats");
                yield return new TestCaseData((Action<IStateReader, BlockHeader>)((r, h) =>
                    r.RunTreeVisitor(new TrieStatsCollector(new MemDb(), LimboLogs.Instance), h, visitingOptions: null, diagnostics: null))).SetName("RunTreeVisitor");
                yield return new TestCaseData((Action<IStateReader, BlockHeader>)((r, h) =>
                    Assert.That(r.DumpState(h), Is.Not.Empty))).SetName("DumpState");
                yield return new TestCaseData((Action<IStateReader, BlockHeader>)((r, h) =>
                    Assert.That(r.HasStateForBlock(h), Is.True))).SetName("HasStateForBlock");
            }
        }

        [TestCaseSource(nameof(ReaderApiSmokeCases))]
        public void Reader_OnCommittedAccount(Action<IStateReader, BlockHeader> verify)
        {
            using Context ctx = new(useFlat);
            BlockHeader header = ctx.CommitAndCapture(state => state.CreateAccount(TestItem.AddressA, 1.Ether));

            verify(ctx.Reader, header);
        }

        private (Context ctx, IReleaseSpec releaseSpec, IDisposable scope) SetupContractSenderTest(
            bool eip3607Enabled, bool eip7702Enabled, byte[]? code = null)
        {
            IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
            releaseSpec.IsEip3607Enabled.Returns(eip3607Enabled);
            releaseSpec.IsEip7702Enabled.Returns(eip7702Enabled);
            Context ctx = new(useFlat);
            IWorldState sut = ctx.WorldState;
            IDisposable scope = sut.BeginScope(IWorldState.PreGenesis);
            sut.CreateAccount(TestItem.AddressA, 0);
            if (code is not null)
            {
                sut.InsertCode(TestItem.AddressA, ValueKeccak.Compute(code), code, releaseSpec, false);
            }
            sut.Commit(MuirGlacier.Instance);
            sut.CommitTree(0);
            return (ctx, releaseSpec, scope);
        }

        [TestCase(true, true, null, false, false, Description = "No code returns false")]
        [TestCase(true, true, new byte[] { 1 }, false, true, Description = "Has code returns true")]
        [TestCase(true, false, null, false, false, Description = "No code, 7702 disabled returns false")]
        [TestCase(true, true, null, true, false, Description = "Has delegated code returns false")]
        [TestCase(true, false, null, true, true, Description = "Has delegated code but 7702 disabled returns true")]
        [TestCase(false, true, null, true, false, Description = "Has delegated code but 3607 disabled returns false")]
        public void IsInvalidContractSender_BasicCases(bool eip3607, bool eip7702, byte[]? code, bool delegated, bool expected)
        {
            byte[]? effectiveCode = delegated ? [.. Eip7702Constants.DelegationHeader, .. new byte[20]] : code;
            (Context ctx, IReleaseSpec releaseSpec, IDisposable scope) = SetupContractSenderTest(eip3607, eip7702, effectiveCode);
            using (ctx)
            using (scope)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(ctx.WorldState.IsInvalidContractSender(releaseSpec, TestItem.AddressA), Is.EqualTo(expected));
                    Assert.That(ctx.WorldState.IsInvalidContractSender(releaseSpec, TestItem.AddressA, new EthereumCodeInfoRepository(ctx.WorldState)), Is.EqualTo(expected));
                }
            }
        }

        [Test]
        public void IsInvalidContractSender_AccountHasCodeButDelegateReturnsTrue_ReturnsFalse()
        {
            (Context ctx, IReleaseSpec releaseSpec, IDisposable scope) = SetupContractSenderTest(eip3607Enabled: true, eip7702Enabled: true, new byte[20]);
            using (ctx)
            using (scope)
            {
                Assert.That(ctx.WorldState.IsInvalidContractSender(releaseSpec, TestItem.AddressA, static _ => true), Is.False);
            }
        }

        [Test]
        public void TryGetAccount_NonExistentAccount_ReturnsFalse()
        {
            using Context ctx = new(useFlat);
            BlockHeader header = ctx.CommitAndCapture(state => state.CreateAccount(TestItem.AddressA, 1, 1));

            // The out parameter is intentionally not asserted: the IStateReader contract leaves it
            // undefined when result is false, and the two implementations diverge
            // (StateReader => AccountStruct.TotallyEmpty, FlatStateReader => default).
            bool result = ctx.Reader.TryGetAccount(header, TestItem.AddressB, out _);

            Assert.That(result, Is.False);
        }

        [Test]
        public void GetCode_EmptyHash_ReturnsEmpty()
        {
            using Context ctx = new(useFlat);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.Reader.GetCode(Keccak.OfAnEmptyString), Is.Empty);
                Assert.That(ctx.Reader.GetCode(Keccak.OfAnEmptyString.ValueHash256), Is.Empty);
            }
        }

        [Test]
        public void GetCode_KnownCode_ReturnsCode()
        {
            using Context ctx = new(useFlat);
            byte[] code = [0x60, 0x80];
            ValueHash256 codeHash = ValueKeccak.Compute(code);
            ctx.CommitAndCapture(state =>
            {
                state.CreateAccount(TestItem.AddressA, 1);
                state.InsertCode(TestItem.AddressA, codeHash, code, MuirGlacier.Instance);
            });

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.Reader.GetCode((Hash256)codeHash), Is.EqualTo(code));
                Assert.That(ctx.Reader.GetCode(codeHash), Is.EqualTo(code));
            }
        }
    }
}
