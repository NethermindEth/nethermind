// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.CrossChain;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.JsonRpc.Client;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX.CrossChain;

public class L1SimulationTests
{
    private static readonly Address Counter = Address.FromNumber(0xc0);
    private static readonly Address Recorder = Address.FromNumber(0xd0);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly ISpecProvider Specs = new TestSpecProvider(Prague.Instance);
    private static readonly IReleaseSpec Spec = Prague.Instance;

    private static readonly byte[] RecorderCode = Bytes.FromHexString("33600155" + "00");

    private static readonly byte[] CounterCode = Bytes.FromHexString(
        "600054" + "600101" + "600055" +
        "6000600060006000600073" + Convert.ToHexString(Recorder.Bytes) + "5af150" +
        "600054600052" + "60206000f3");

    [Test]
    public void Execute_OverRpcState_MatchesDirectExecution()
    {
        (IWorldState remote, IStateReader reader) = TestWorldStateFactory.CreateForTestWithStateReader();
        using IDisposable remoteScope = remote.BeginScope(IWorldState.PreGenesis);
        BlockHeader parent = Parent(Seed(remote));
        BlockHeader target = Target(parent);
        StateRpc rpc = new(reader, parent);

        IWorldState direct = TestWorldStateFactory.CreateForTest();
        using IDisposable directScope = direct.BeginScope(IWorldState.PreGenesis);
        Seed(direct);
        EthereumTransactionProcessor processor = new(BlobBaseFeeCalculator.Instance, Specs, direct,
            new EthereumVirtualMachine(new TestBlockhashProvider(Specs), Specs, LimboLogs.Instance), new EthereumCodeInfoRepository(direct), LimboLogs.Instance);
        processor.SetBlockExecutionContext(new BlockExecutionContext(target, Spec));

        RpcL1StateReader state = new(rpc, parent.Hash!, parent.StateRoot!, 1_000, int.MaxValue, ReadTimeout, CancellationToken.None);
        using L1Simulation simulation = new(new L1SimulationState(state), parent, target, Specs, new TestBlockhashProvider(Specs), LimboLogs.Instance);

        (CallOutputTracer simulated, TransactionResult simulatedResult) = Run(tracer => simulation.Execute(Call(0), tracer));
        (CallOutputTracer expected, TransactionResult expectedResult) = Run(tracer => processor.Execute(Call(0), tracer));
        (CallOutputTracer second, _) = Run(tracer => simulation.Execute(Call(1), tracer));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((simulatedResult.TransactionExecuted, expectedResult.TransactionExecuted), Is.EqualTo((true, true)));
            Assert.That(simulated.ReturnValue, Is.EqualTo(expected.ReturnValue));
            Assert.That(new UInt256(simulated.ReturnValue, isBigEndian: true), Is.EqualTo((UInt256)42));
            Assert.That(simulated.GasSpent, Is.EqualTo(expected.GasSpent), "same warm and cold access charges as direct execution");
            Assert.That(new UInt256(second.ReturnValue, isBigEndian: true), Is.EqualTo((UInt256)43), "the second transaction sees the first one's writes");
            Assert.That(rpc.Calls["eth_getProof"], Is.LessThanOrEqualTo(4), "each account is read once");
            Assert.That(rpc.Calls["eth_getStorageAt"], Is.EqualTo(1), "only the counter's stored slot is read; empty storage needs no read");
        }

        processor.Execute(Call(1), new CallOutputTracer());
        using (Assert.EnterMultipleScope())
        {
            foreach (Address address in new[] { TestItem.AddressA, Counter, Recorder, target.Beneficiary! })
            {
                Assert.That((simulation.State.GetNonce(address), simulation.State.GetBalance(address)), Is.EqualTo((direct.GetNonce(address), direct.GetBalance(address))),
                    $"account {address}");
            }
            Assert.That((Slot(simulation.State, Counter, 0), Slot(simulation.State, Recorder, 1)), Is.EqualTo((Slot(direct, Counter, 0), Slot(direct, Recorder, 1))));
            Assert.That(Slot(direct, Recorder, 1), Is.EqualTo(new UInt256(Counter.Bytes, isBigEndian: true)));
        }
    }

    private static UInt256 Slot(IWorldState state, Address address, ulong index)
    {
        state.Get(new StorageCell(address, index), out UInt256 value);
        return value;
    }

    [Test]
    public void Execute_ReadLimitReached_IsTransient()
    {
        (IWorldState remote, IStateReader reader) = TestWorldStateFactory.CreateForTestWithStateReader();
        using IDisposable remoteScope = remote.BeginScope(IWorldState.PreGenesis);
        BlockHeader parent = Parent(Seed(remote));
        RpcL1StateReader state = new(new StateRpc(reader, parent), parent.Hash!, parent.StateRoot!, 2, int.MaxValue, ReadTimeout, CancellationToken.None);
        using L1Simulation simulation = new(new L1SimulationState(state), parent, Target(parent), Specs, new TestBlockhashProvider(Specs), LimboLogs.Instance);

        Assert.That(() => simulation.Execute(Call(0), new CallOutputTracer()),
            Throws.TypeOf<L1SimulationException>().With.Message.EqualTo("The simulation reached its limit of 2 L1 state reads."));
    }

    [Test]
    public void Execute_BlockTheNodeDoesNotServe_IsTransient()
    {
        (IWorldState remote, IStateReader reader) = TestWorldStateFactory.CreateForTestWithStateReader();
        using IDisposable remoteScope = remote.BeginScope(IWorldState.PreGenesis);
        BlockHeader parent = Parent(Seed(remote));
        RpcL1StateReader state = new(new StateRpc(reader, parent), Keccak.Compute("other"), parent.StateRoot!, 100, int.MaxValue, ReadTimeout, CancellationToken.None);
        using L1Simulation simulation = new(new L1SimulationState(state), parent, Target(parent), Specs, new TestBlockhashProvider(Specs), LimboLogs.Instance);

        Assert.That(() => simulation.Execute(Call(0), new CallOutputTracer()),
            Throws.TypeOf<L1SimulationException>().With.Message.Contains("on L1 failed: unknown block"));
    }

    [Test]
    public void Blockhash_ReadsAncestorsWithinTheWindowOnly()
    {
        (IWorldState remote, IStateReader reader) = TestWorldStateFactory.CreateForTestWithStateReader();
        using IDisposable remoteScope = remote.BeginScope(IWorldState.PreGenesis);
        BlockHeader parent = Parent(Seed(remote));
        StateRpc rpc = new(reader, parent);
        RpcL1Blockhashes hashes = new(rpc, ReadTimeout);
        BlockHeader current = Build.A.BlockHeader.WithNumber(300).WithParentHash(Keccak.Compute("parent")).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hashes.GetBlockhash(current, 299, Spec), Is.EqualTo(Keccak.Compute("parent")));
            Assert.That(hashes.GetBlockhash(current, 100, Spec), Is.EqualTo(Keccak.Compute("block 100")));
            Assert.That(hashes.GetBlockhash(current, 100, Spec), Is.EqualTo(Keccak.Compute("block 100")));
            Assert.That(hashes.GetBlockhash(current, 43, Spec), Is.Null);
            Assert.That(hashes.GetBlockhash(current, 300, Spec), Is.Null);
            Assert.That(rpc.Calls["eth_getBlockByNumber"], Is.EqualTo(1));
        }
    }

    private static Hash256 Seed(IWorldState state)
    {
        state.CreateAccount(TestItem.AddressA, (UInt256)1_000_000_000_000_000_000UL);
        state.CreateAccount(Counter, 0);
        state.InsertCode(Counter, CounterCode, Spec);
        state.Set(new StorageCell(Counter, 0), 41);
        state.CreateAccount(Recorder, 0);
        state.InsertCode(Recorder, RecorderCode, Spec);
        state.Commit(Spec);
        state.CommitTree(0);
        return state.StateRoot;
    }

    private static BlockHeader Parent(Hash256 stateRoot) => Build.A.BlockHeader.WithNumber(1).WithStateRoot(stateRoot).TestObject;

    private static BlockHeader Target(BlockHeader parent) => Build.A.BlockHeader.WithNumber(2).WithParentHash(parent.Hash!).WithGasLimit(30_000_000)
        .WithBaseFee(1).WithTimestamp(parent.Timestamp + 12).WithBeneficiary(TestItem.AddressC).TestObject;

    private static Transaction Call(ulong nonce) => Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(Specs.ChainId).WithNonce(nonce).WithTo(Counter)
        .WithGasLimit(200_000).WithMaxFeePerGas(10).WithMaxPriorityFeePerGas(1).SignedAndResolved(new EthereumEcdsa(Specs.ChainId), TestItem.PrivateKeyA).TestObject;

    private static (CallOutputTracer, TransactionResult) Run(Func<CallOutputTracer, TransactionResult> run)
    {
        CallOutputTracer tracer = new();
        return (tracer, run(tracer));
    }

    /// <summary>A JSON-RPC L1 node that serves one block's state from a state reader, through the real JSON encoding.</summary>
    private sealed class StateRpc(IStateReader reader, BlockHeader block) : IJsonRpcClient
    {
        public Dictionary<string, int> Calls { get; } = [];

        public Task<string?> Post(string method, params object?[] parameters) => throw new NotSupportedException();

        public Task<T?> Post<T>(string method, params object?[] parameters)
        {
            Calls[method] = Calls.GetValueOrDefault(method) + 1;
            if (method != "eth_getBlockByNumber" && !JsonSerializer.Serialize(parameters[^1], EthereumJsonSerializer.JsonOptions).Contains(block.Hash!.ToString()))
                return Task.FromException<T?>(new InvalidOperationException("unknown block"));
            Address address = parameters[0] as Address ?? Address.Zero;
            object? answer = method switch
            {
                "eth_getProof" => Proof(address),
                "eth_getStorageAt" => Storage(address, (UInt256)parameters[1]!),
                "eth_getCode" => reader.GetCode(block, address),
                "eth_getBlockByNumber" => new { hash = Keccak.Compute($"block {Convert.ToUInt64((string)parameters[0]!, 16)}") },
                _ => throw new NotSupportedException(method),
            };
            string json = JsonSerializer.Serialize(answer, EthereumJsonSerializer.JsonOptions);
            return Task.FromResult(JsonSerializer.Deserialize<T>(json, EthereumJsonSerializer.JsonOptions));
        }

        private object Proof(Address address)
        {
            if (!reader.TryGetAccount(block, address, out AccountStruct account))
                return new { balance = UInt256.Zero, nonce = 0UL, codeHash = Keccak.OfAnEmptyString, storageHash = Keccak.EmptyTreeHash, accountProof = Array.Empty<string>() };
            return new
            {
                balance = account.Balance,
                nonce = account.Nonce,
                codeHash = new Hash256(account.CodeHash),
                storageHash = new Hash256(account.StorageRoot),
                accountProof = Array.Empty<string>(),
            };
        }

        private byte[] Storage(Address address, UInt256 index)
        {
            reader.GetStorage(block, address, in index, out UInt256 value);
            return value.ToBigEndian();
        }
    }
}
