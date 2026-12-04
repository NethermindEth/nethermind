// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json;
using Autofac;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public partial class EezL2SystemCallsTests
{
    private static readonly NativeHistorySchedule HistorySchedule = new(120, 2, 6, 2);

    [Test]
    public void Process_ProxyHistory_EmptyStoreOrRecordedImportUsesExactOrigin([Values("omitted", "bootstrap", "advanced", "sparse")] string selection) =>
        WithProxyHistory((scope, state, header, chain, rules) =>
        {
            NativeHistoryBlock[]? records = selection switch
            {
                "bootstrap" => [new(99, chain.At(99).Hash)],
                "advanced" => [new(100, chain.At(100).Hash)],
                "sparse" => [new(99, chain.At(99).Hash), new(101, chain.At(101).Hash)],
                _ => null
            };
            ulong origin = records is null ? 99 : records[^1].Number;
            Block block = ProxyHistoryBlock(header, chain, records);
            TxReceipt[] receipts = ExecuteHistory(ProxyHistoryExecutor(scope, state, chain, rules), block);
            state.Get(new StorageCell(EezConstants.L1HistoryAddress, (UInt256)1), out UInt256 storedNumber);
            state.Get(new StorageCell(EezConstants.L1HistoryAddress, NativeHistoryBlockExecutor.HashSlot(origin)), out UInt256 storedHash);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(storedNumber, Is.EqualTo(records is null ? UInt256.Zero : (UInt256)origin));
                Assert.That(storedHash, Is.EqualTo(records is null ? UInt256.Zero : chain.At(origin).Hash.ToUInt256()));
                Assert.That(ReadStorage(state, TestItem.AddressB), Is.EqualTo(chain.At(origin).PrevRandao.ToUInt256()));
                Assert.That(receipts.Length, Is.EqualTo(records is null ? 1 : 2));
                Assert.That(receipts[^1].StatusCode, Is.EqualTo(StatusCode.Success));
                Assert.That(state.GetNonce(Address.SystemUser), Is.Zero);
                if (selection == "sparse")
                {
                    state.Get(new StorageCell(EezConstants.L1HistoryAddress, NativeHistoryBlockExecutor.HashSlot(100)), out UInt256 omittedHash);
                    Assert.That(omittedHash, Is.EqualTo(UInt256.Zero), "the ancestry bridge is authenticated but is not automatically published");
                }
            }
        });

    [Test]
    public void Process_ProxyHistory_SetsApplicationRandomnessAndAccountsReceipts([Values] bool import) =>
        WithProxyHistory((scope, state, header, chain, rules) =>
        {
            ulong origin = import ? 100UL : 99UL;
            Block block = ProxyHistoryBlock(header, chain, import ? [new(origin, chain.At(origin).Hash)] : null);
            NativeHistoryBlockExecutor executor = ProxyHistoryExecutor(scope, state, chain, rules);
            header.IsPostMerge = false;
            header.Difficulty = 7;
            header.MixHash = TestItem.KeccakC;
            executor.SetBlockExecutionContext(new BlockExecutionContext(header, Osaka.Instance));
            header.MixHash = new Hash256(chain.At(origin).PrevRandao);
            TxReceipt[] receipts = ExecuteHistory(executor, block);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ReadStorage(state, TestItem.AddressB).ToValueHash(), Is.EqualTo(chain.At(origin).PrevRandao),
                    "the application must execute PREVRANDAO with the selected L1 mixHash");
                Assert.That(receipts.Length, Is.EqualTo(import ? 2 : 1));
                Assert.That(receipts[^1].StatusCode, Is.EqualTo(StatusCode.Success));
                Assert.That(state.GetNonce(Address.SystemUser), Is.Zero);
                Assert.That(state.GetBalance(TestItem.PrivateKeyA.Address), Is.EqualTo(1.Ether - receipts[^1].GasUsed * 2.GWei));
                Assert.That(header.GasUsed, Is.EqualTo(receipts[^1].GasUsedTotal));
                Assert.That(header.MixHash!.ValueHash256, Is.EqualTo(chain.At(origin).PrevRandao));
                if (import)
                {
                    Assert.That(receipts[0].TxType, Is.EqualTo((TxType)NativeHistoryEnvelope.Type));
                    Assert.That(receipts[0].StatusCode, Is.EqualTo(StatusCode.Success));
                    Assert.That(receipts[0].Logs, Is.Empty);
                    Assert.That(receipts[0].GasUsed, Is.GreaterThan(21_000UL).And.LessThan(EezConstants.L1HistoryTxGasCap));
                    Assert.That(receipts[^1].GasUsedTotal, Is.EqualTo(receipts[0].GasUsed + receipts[1].GasUsed));
                }
            }
        });

    [Test]
    public void Process_ProxyHistoryGroups_RejectsIncompleteOrInterruptedLoadBeforeExecution([Values("unfinished", "native")] string interruption) =>
        WithProxyHistory((scope, state, header, chain, rules) =>
        {
            header.Timestamp = 126;
            header.ParentHash = TestItem.KeccakD;
            header.MixHash = new Hash256(chain.At(99).PrevRandao);
            Transaction load = GroupTransaction(EezCalldata.LoadExecutionTableSelector, 0);
            Transaction[] transactions = interruption == "native"
                ? [load, GroupTransaction(EezCalldata.ExecuteIncomingCrossChainCallSelector, 0)]
                : [load];
            AssertHistoryRejected(ProxyHistoryExecutor(scope, state, chain, rules), new Block(header, transactions, []), state);
        });

    [Test]
    public void Process_ProxyHistory_IncreasedProxyNonceAndChangedImplementation_AreResolvedFromState([Values(2UL, 3UL)] ulong nonce) =>
        WithProxyHistory((scope, state, header, chain, rules) =>
        {
            Address replacement = TestItem.AddressC;
            JsonElement alloc = StatelessFixtures.ReadJson("rollupx/native-profile-v7", "genesis.json").GetProperty("alloc");
            byte[] runtime = Bytes.FromHexString(alloc.GetProperty(NativeProxyHistory.ImplementationAddress.ToString()).GetProperty("code").GetString()!);
            state.CreateAccount(replacement, 0, 1);
            state.InsertCode(replacement, runtime, Osaka.Instance);
            state.Set(new StorageCell(EezConstants.L1HistoryAddress, NativeProxyHistory.ImplementationSlot), new UInt256(replacement.Bytes, isBigEndian: true));
            state.SetNonce(EezConstants.L1HistoryAddress, nonce);
            state.Commit(Osaka.Instance);
            TxReceipt[] receipts = ExecuteHistory(ProxyHistoryExecutor(scope, state, chain, rules),
                ProxyHistoryBlock(header, chain, [new(100, chain.At(100).Hash)]));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(receipts[0].StatusCode, Is.EqualTo(StatusCode.Success));
                Assert.That(ReadStorage(state, TestItem.AddressB), Is.EqualTo(chain.At(100).PrevRandao.ToUInt256()));
                Assert.That(state.GetNonce(EezConstants.L1HistoryAddress), Is.EqualTo(nonce));
            }
        });

    [Test]
    public void Process_ProxyHistory_BadImplementationResult_InvalidatesBlock([Values("output", "logs", "revert")] string result) =>
        WithProxyHistory((scope, state, header, chain, rules) =>
        {
            byte[] runtime = result switch
            {
                "output" => [0x60, 1, 0x5f, 0x53, 0x60, 1, 0x5f, 0xf3],
                "logs" => [0x5f, 0x5f, 0xa0, 0x00],
                _ => [0x5f, 0x5f, 0xfd]
            };
            state.InsertCode(NativeProxyHistory.ImplementationAddress, runtime, Osaka.Instance);
            state.Commit(Osaka.Instance);
            Assert.That(() => ExecuteHistory(ProxyHistoryExecutor(scope, state, chain, rules),
                ProxyHistoryBlock(header, chain, [new(100, chain.At(100).Hash)])), Throws.TypeOf<InvalidBlockException>());
            Assert.That(state.GetNonce(TestItem.PrivateKeyA.Address), Is.Zero, "the application must not run after a bad history result");
        });

    [Test]
    public void Process_ProxyHistory_WrongRandomness_OnlyExplicitDerivationCanReplaceIt([Values] bool derived, [Values] bool producing) =>
        WithProxyHistory((scope, state, header, chain, rules) =>
        {
            Block block = ProxyHistoryBlock(header, chain, [new(100, chain.At(100).Hash)]);
            header.MixHash = TestItem.KeccakD;
            NativeHistoryBlockExecutor executor = new(scope.Resolve<IBlockProcessor.IBlockTransactionsExecutor>(), state,
                scope.Resolve<ISpecProvider>(), rules, HistorySchedule, chain)
            { DeriveOrigin = derived };
            using BlockReceiptsTracer tracer = new();
            tracer.StartNewBlockTrace(block);
            if (derived && producing)
            {
                executor.ProcessTransactions(block, ProcessingOptions.ProducingBlock, tracer);
                Assert.That(header.MixHash, Is.EqualTo(new Hash256(chain.At(100).PrevRandao)));
            }
            else
                Assert.That(() => executor.ProcessTransactions(block, producing ? ProcessingOptions.ProducingBlock : ProcessingOptions.None, tracer),
                    Throws.TypeOf<InvalidBlockException>());
        });

    [Test]
    public void Process_ProxyHistory_InvalidParent_RejectsBeforeApplication([Values("code", "nonce", "wide", "zero-hash", "block-zero")] string field) =>
        WithProxyHistory((scope, state, header, chain, rules) =>
        {
            switch (field)
            {
                case "code": state.InsertCode(EezConstants.L1HistoryAddress, StopCode, Osaka.Instance); break;
                case "nonce": state.SetNonce(EezConstants.L1HistoryAddress, 1); break;
                case "wide": state.Set(new StorageCell(EezConstants.L1HistoryAddress, (UInt256)1), UInt256.MaxValue); break;
                case "zero-hash": state.Set(new StorageCell(EezConstants.L1HistoryAddress, (UInt256)1), 99); break;
                case "block-zero": state.Set(new StorageCell(EezConstants.L1HistoryAddress, NativeHistoryBlockExecutor.HashSlot(0)), 1); break;
            }
            state.Commit(Osaka.Instance);
            AssertHistoryRejected(ProxyHistoryExecutor(scope, state, chain, rules), ProxyHistoryBlock(header, chain, null), state);
        });

    [Test]
    public void Process_ProxyHistoryInvalidEnvelope_RejectsBeforeApplication(
        [Values("chain", "gas", "sender", "hash", "later", "duplicate", "randao", "off-schedule")] string field) =>
        WithProxyHistory((scope, state, header, chain, rules) =>
        {
            NativeHistoryBlock[] records = field switch
            {
                "hash" => [new(100, TestItem.KeccakD.ValueHash256)],
                _ => [new(100, chain.At(100).Hash)]
            };
            Block block = ProxyHistoryBlock(header, chain, records);
            Transaction import = block.Transactions[0];
            switch (field)
            {
                case "chain": import.ChainId = 2; break;
                case "gas": import.GasLimit--; break;
                case "sender": import.SenderAddress = TestItem.AddressC; break;
                case "later": block = new Block(header, [block.Transactions[1], import], []); break;
                case "duplicate": block = new Block(header, [import, import, block.Transactions[1]], []); break;
                case "randao": header.MixHash = TestItem.KeccakC; break;
                case "off-schedule": header.Timestamp = 128; break;
            }
            AssertHistoryRejected(ProxyHistoryExecutor(scope, state, chain, rules), block, state);
        });

    [Test]
    public void Process_ProxyHistoryWrongEntryContext_RejectsBeforeApplication([Values("legacy", "genesis", "used-gas")] string field) =>
        WithProxyHistory((scope, state, header, chain, rules) =>
        {
            Block block = ProxyHistoryBlock(header, chain, null);
            if (field == "genesis") header.Number = 0;
            if (field == "used-gas") header.GasUsed = 1;
            NativeHistoryBlockExecutor executor = new(scope.Resolve<IBlockProcessor.IBlockTransactionsExecutor>(), state,
                scope.Resolve<ISpecProvider>(), field == "legacy" ? EezChainRules.Rollup0 : rules, HistorySchedule, chain);
            Assert.That(() => ExecuteHistory(executor, block), Throws.TypeOf<InvalidBlockException>()
                .With.Message.EqualTo("Native history requires a fresh native-profile block."));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ReadStorage(state, TestItem.AddressB), Is.EqualTo(UInt256.Zero));
                Assert.That(state.GetNonce(TestItem.PrivateKeyA.Address), Is.Zero);
                Assert.That(header.GasUsed, Is.EqualTo(field == "used-gas" ? 1UL : 0UL));
            }
        });

    private static void AssertHistoryRejected(NativeHistoryBlockExecutor executor, Block block, IWorldState state)
    {
        Exception? error = Assert.Catch(() => ExecuteHistory(executor, block));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error, Is.TypeOf<InvalidBlockException>().Or.TypeOf<EezSettlementException>());
            Assert.That(ReadStorage(state, TestItem.AddressB), Is.EqualTo(UInt256.Zero));
            Assert.That(state.GetNonce(TestItem.PrivateKeyA.Address), Is.Zero);
            Assert.That(block.GasUsed, Is.Zero);
        }
    }

    private static TxReceipt[] ExecuteHistory(NativeHistoryBlockExecutor executor, Block block)
    {
        using BlockReceiptsTracer tracer = new();
        tracer.StartNewBlockTrace(block);
        return executor.ProcessTransactions(block, ProcessingOptions.None, tracer);
    }

    private static EezChainRules HistoryRules(NativeL1HeaderChain chain) => EezChainRules.NativeRollupX(
        new RollupXSchedule(2, 6, new RollupXL1Reference(1, 99, new Hash256(chain.At(99).Hash), 108, new Hash256(chain.At(99).PrevRandao)), 120),
        TestItem.AddressD, 2);

    private static NativeL1HeaderChain ApplicationHistoryChain()
    {
        NativeL1HeaderChain chain = new();
        Hash256 parent = TestItem.KeccakC;
        for (int index = 0; index < 3; index++)
        {
            Hash256 randao = index switch { 0 => TestItem.KeccakA, 1 => TestItem.KeccakB, _ => TestItem.KeccakC };
            BlockHeader l1 = Build.A.BlockHeader.WithNumber(99 + index).WithTimestamp(108UL + (ulong)index * 6)
                .WithParentHash(parent).WithMixHash(randao).TestObject;
            byte[] raw = Rlp.Encode(l1);
            chain.Append([raw], new NativeL1HeaderRules(null, null, null, null, null));
            parent = new Hash256(chain.Endpoint.Hash);
        }
        return chain;
    }

    private static NativeHistoryBlockExecutor ProxyHistoryExecutor(ILifetimeScope scope, IWorldState state, NativeL1HeaderChain chain, EezChainRules rules) =>
        new(scope.Resolve<IBlockProcessor.IBlockTransactionsExecutor>(), state, scope.Resolve<ISpecProvider>(), rules,
            HistorySchedule, chain);

    private static Block ProxyHistoryBlock(BlockHeader header, NativeL1HeaderChain chain, NativeHistoryBlock[]? records)
    {
        header.Timestamp = 126;
        header.ParentHash = TestItem.KeccakD;
        header.MixHash = new Hash256(chain.At(records is null ? 99 : records[^1].Number).PrevRandao);
        Transaction app = Build.A.Transaction.WithChainId(1).WithTo(TestItem.AddressB).WithValue(0).WithGasLimit(100_000)
            .WithGasPrice(2.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        return new Block(header, records is null ? [app] : [new NativeHistoryTransaction(NativeHistoryEnvelope.CreateBlocks(1, records)), app], []);
    }

    private static void WithProxyHistory(Action<ILifetimeScope, IWorldState, BlockHeader, NativeL1HeaderChain, EezChainRules> action)
    {
        NativeL1HeaderChain chain = ApplicationHistoryChain();
        EezChainRules rules = HistoryRules(chain);
        WithProcessor(rules, (scope, state, _, header) =>
        {
            NativeHistoryFixtures.InstallProxy(state);
            state.CreateAccount(TestItem.PrivateKeyA.Address, 1.Ether);
            state.CreateAccount(TestItem.AddressB, 0, 1);
            state.InsertCode(TestItem.AddressB, new byte[] { 0x44, 0x5f, 0x55, 0x00 }, Osaka.Instance);
            state.Commit(Osaka.Instance);
            action(scope, state, header, chain, rules);
        });
    }
}
