// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

[TestFixture(true)]
[TestFixture(false)]
public class ProducedPayloadImportBenchmarks(bool flat) : BaseEngineModuleTests
{
    private const int TransactionCount = 128;
    private static readonly Address Contract = Address.FromNumber(0xc0de);

    protected override MergeTestBlockchain CreateBaseBlockchain(IMergeConfig? mergeConfig = null) =>
        new(mergeConfig) { UseFlatDb = flat };

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [NonParallelizable, Explicit("Measures serving and importing a locally built payload with a remote import of the same wire bytes")]
    public async Task Measure_produced_payload_import(bool logs, bool readBalances)
    {
        const int warmups = 30, samples = 40;
        byte[] code = Bytes.FromHexString(logs ? "5f35805460010190555f5fa000" : "5f358054600101905500");
        if (readBalances)
        {
            // Cycle through a fixed set of accounts before the storage update so each transaction mixes cold and warm reads.
            Random random = new(420);
            Prepare round = Prepare.EvmCode;
            byte[] address = new byte[Address.Size];
            for (int i = 0; i < 16; i++)
            {
                random.NextBytes(address);
                round.PushData(address).Op(Instruction.BALANCE).Op(Instruction.POP);
            }
            code = [.. Enumerable.Repeat(round.Done, 32).SelectMany(bytes => bytes), .. code];
        }
        using MergeTestBlockchain first = await CreateNode(code);
        using MergeTestBlockchain second = await CreateNode(code);
        Withdrawal[] withdrawals = [.. Enumerable.Range(0, 16).Select(i => new Withdrawal
        {
            Index = (ulong)i, ValidatorIndex = (ulong)i, Address = Address.FromNumber((ulong)(1000 + i)), AmountInGwei = 1
        })];

        double[] prepare = new double[samples], serve = new double[samples];
        double[] local = new double[samples], peer = new double[samples], localCommit = new double[samples], peerCommit = new double[samples];
        double[] serveAndImport = new double[samples];
        double[] state = new double[samples], receipts = new double[samples], buildAndImport = new double[samples];
        for (int trial = -warmups; trial < samples; trial++)
        {
            if (trial == 0) await Task.Delay(TimeSpan.FromSeconds(1));
            MergeTestBlockchain producer = (trial & 1) == 0 ? first : second;
            MergeTestBlockchain other = ReferenceEquals(first, producer) ? second : first;
            BlockHeader head = producer.BlockTree.Head!.Header;
            Assert.That(other.BlockTree.Head!.Hash, Is.EqualTo(head.Hash));
            for (int i = 0; i < TransactionCount; i++)
            {
                ulong nonce = (ulong)((trial + warmups) * TransactionCount + i);
                Submit(first, nonce, i);
                Submit(second, nonce, i);
            }

            PayloadAttributes attributes = new()
            {
                Timestamp = head.Timestamp + 12,
                PrevRandao = TestItem.KeccakH,
                SuggestedFeeRecipient = TestItem.AddressE,
                Withdrawals = withdrawals,
                ParentBeaconBlockRoot = TestItem.KeccakE,
                SlotNumber = head.SlotNumber + 1,
                TargetGasLimit = head.GasLimit
            };
            ForkchoiceStateV1 parent = new(head.Hash!, head.Hash!, head.Hash!);
            Task improved = producer.WaitForImprovedBlock(head.Hash!, TransactionCount);
            long start = Stopwatch.GetTimestamp();
            ResultWrapper<ForkchoiceUpdatedV1Result> fcu = await producer.EngineRpcModule.engine_forkchoiceUpdatedV4(parent, attributes);
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            await improved;
            long ready = Stopwatch.GetTimestamp();
            GetPayloadV6Result result = (await producer.EngineRpcModule.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!))).Data!;
            long served = Stopwatch.GetTimestamp();
            ExecutionPayloadV4 payload = result.ExecutionPayload;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(payload.Transactions, Has.Length.EqualTo(TransactionCount));
                Assert.That(((PayloadPreparationService)producer.PayloadPreparationService).GetCommittedTransactions(payload.BlockHash), Is.Not.Null);
                Assert.That(((PayloadPreparationService)other.PayloadPreparationService).GetCommittedTransactions(payload.BlockHash), Is.Null);
            }

            // Separate deserializations prevent either importer from inheriting the producer's object references.
            byte[] wire = JsonSerializer.SerializeToUtf8Bytes(payload, EthereumJsonSerializer.JsonOptions);
            ExecutionPayloadV4 localPayload = JsonSerializer.Deserialize<ExecutionPayloadV4>(wire, EthereumJsonSerializer.JsonOptions)!;
            ExecutionPayloadV4 peerPayload = JsonSerializer.Deserialize<ExecutionPayloadV4>(wire, EthereumJsonSerializer.JsonOptions)!;
            ImportTimes hit, miss;
            if ((trial & 3) is 0 or 3)
            {
                hit = await Import(producer, localPayload, result.ExecutionRequests);
                miss = await Import(other, peerPayload, result.ExecutionRequests);
            }
            else
            {
                miss = await Import(other, peerPayload, result.ExecutionRequests);
                hit = await Import(producer, localPayload, result.ExecutionRequests);
            }
            await SetHead(producer, payload.BlockHash);
            await SetHead(other, payload.BlockHash);
            CheckCommitted(producer);
            CheckCommitted(other);
            void CheckCommitted(MergeTestBlockchain chain)
            {
                Block block = chain.BlockTree.Head!;
                TxReceipt[] stored = chain.ReceiptStorage.Get(block);
                chain.WorldStateManager.GlobalStateReader.GetStorage(block.Header, Contract, UInt256.Zero, out UInt256 value);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(block.Hash, Is.EqualTo(payload.BlockHash));
                    Assert.That(stored, Has.Length.EqualTo(TransactionCount));
                    Assert.That(stored[0].StatusCode, Is.EqualTo(1), $"gas used {stored[0].GasUsed}");
                    Assert.That(stored[0].Logs, Has.Length.EqualTo(logs ? 1 : 0));
                    Assert.That(value, Is.EqualTo((UInt256)(block.Number + 1)));
                    Assert.That(chain.WorldStateManager.GlobalStateReader.GetCode(Keccak.Compute(code)), Is.EqualTo(code));
                }
            }
            if (trial < 0) continue;
            prepare[trial] = Stopwatch.GetElapsedTime(start, ready).TotalMilliseconds;
            serve[trial] = Stopwatch.GetElapsedTime(ready, served).TotalMilliseconds;
            local[trial] = hit.Valid;
            peer[trial] = miss.Valid;
            localCommit[trial] = hit.Commit;
            peerCommit[trial] = miss.Commit;
            serveAndImport[trial] = serve[trial] + hit.Valid;
            buildAndImport[trial] = prepare[trial] + serveAndImport[trial];
            state[trial] = hit.State;
            receipts[trial] = hit.Receipts;
        }

        Write("Prepare", prepare);
        Write("GetPayload", serve);
        Write("Local VALID", local);
        Write("Peer VALID", peer);
        Write("Local committed", localCommit);
        Write("Peer committed", peerCommit);
        Write("GetPayload plus local VALID", serveAndImport);
        Write("Prepare plus getPayload plus local VALID", buildAndImport);
        Write("Local state finalization", state);
        Write("Local receipts root", receipts);
        Write("Local minus peer VALID", BalancedGaps(local, peer));
        Write("Local minus peer committed", BalancedGaps(localCommit, peerCommit));

        void Write(string phase, double[] values)
        {
            double[] sorted = [.. values.Order()];
            TestContext.Out.WriteLine($"{(flat ? "FlatDB" : "Patricia")}, {(readBalances ? "balances" : logs ? "logs" : "log-free")}, {phase} median {(sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2:F4} ms");
        }

        static double[] BalancedGaps(double[] hits, double[] misses)
        {
            double[] gaps = new double[hits.Length / 4];
            for (int trial = 0; trial < hits.Length; trial++)
                gaps[trial / 4] += (hits[trial] - misses[trial]) / 4;
            return gaps;
        }
    }

    private Task<MergeTestBlockchain> CreateNode(byte[] code) =>
        CreateBlockchain(Amsterdam.Instance, configurer: builder =>
        {
            builder.AddSingleton<ISpecProvider>(new TestSpecProvider(Amsterdam.Instance) { AllowTestChainOverride = false });
            builder.AddSingleton<ILogManager>(LimboLogs.Instance);
            builder.Intercept<IReceiptConfig>(config => config.StoreReceipts = true);
            builder.WithGenesisPostProcessor((genesis, state, specProvider) =>
            {
                genesis.Header.GasLimit = 60_000_000;
                state.CreateAccount(Contract, 0);
                state.InsertCode(Contract, code, specProvider.GenesisSpec);
                for (uint slot = 0; slot < TransactionCount; slot++)
                    state.Set(new StorageCell(Contract, slot), UInt256.One);
            });
        });

    private static void Submit(MergeTestBlockchain chain, ulong nonce, int slot)
    {
        byte[] data = new byte[32];
        data[^1] = (byte)slot;
        Transaction tx = Build.A.Transaction.WithType(TxType.EIP1559).WithNonce(nonce).WithTo(Contract).WithValue(0).WithData(data)
            .WithMaxFeePerGas(9.GWei).WithMaxPriorityFeePerGas(30).WithGasLimit(300_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Assert.That(chain.TxPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
    }

    private readonly record struct ImportTimes(double Valid, double Commit, double State, double Receipts);

    private static async Task<ImportTimes> Import(MergeTestBlockchain chain, ExecutionPayloadV4 payload, byte[][]? requests)
    {
        Assert.That(chain.BlockTree.IsKnownBlock(payload.BlockNumber, payload.BlockHash), Is.False);
        long state = Evm.Metrics.StateHashTime, receipts = Evm.Metrics.ReceiptsRootTime;
        long start = Stopwatch.GetTimestamp();
        ResultWrapper<PayloadStatusV1> result = await chain.EngineRpcModule.engine_newPayloadV5(payload, [], TestItem.KeccakE, requests);
        long valid = Stopwatch.GetTimestamp();
        await chain.WaitForCommitted(payload.BlockHash);
        long committed = Stopwatch.GetTimestamp();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid), result.Data.ValidationError);
            Assert.That(result.Data.LatestValidHash, Is.EqualTo(payload.BlockHash));
            Assert.That(chain.BlockTree.WasProcessed(payload.BlockNumber, payload.BlockHash), Is.True);
        }
        return new(Stopwatch.GetElapsedTime(start, valid).TotalMilliseconds, Stopwatch.GetElapsedTime(start, committed).TotalMilliseconds,
            TimeSpan.FromTicks(Evm.Metrics.StateHashTime - state).TotalMilliseconds, TimeSpan.FromTicks(Evm.Metrics.ReceiptsRootTime - receipts).TotalMilliseconds);
    }

    private static async Task SetHead(MergeTestBlockchain chain, Hash256 hash)
    {
        Task updated = chain.WaitForTxPoolHead(hash);
        ResultWrapper<ForkchoiceUpdatedV1Result> fcu = await chain.EngineRpcModule.engine_forkchoiceUpdatedV4(new(hash, hash, hash), null);
        Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        await updated;
    }
}
