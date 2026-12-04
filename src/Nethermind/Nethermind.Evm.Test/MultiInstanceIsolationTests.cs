// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Threading;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Db;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// Two EVM stacks in one process, each with its own world state, code cache, machine and transaction processor, hold
/// different code and storage at the same addresses. Run interleaved on one thread and then concurrently on two, each
/// must see only its own code, storage and results: the process-wide pools and caches the machine uses must not carry
/// one stack's state into the other.
/// </summary>
[Parallelizable(ParallelScope.All)]
public class MultiInstanceIsolationTests
{
    private const int InterleavedTransactions = 50;
    private const int ConcurrentTransactions = 300;

    private static readonly Address Sender = new("0x00000000000000000000000000000000000a11ce");
    private static readonly Address Contract = new("0x000000000000000000000000000000000000c0de");

    /// <param name="sharedCodeCache">
    /// Whether both stacks resolve code through one code cache, as every stack in a node shares the process-wide one,
    /// rather than each through its own. The cache is keyed by code hash, so sharing it must not leak code either.
    /// </param>
    [Test]
    public void Stacks_see_only_their_own_code_storage_and_results([Values] bool sharedCodeCache)
    {
        ICodeCache? shared = sharedCodeCache ? new StaticCodeCache(1024) : null;
        using Stack a = new(initialSlot: 100, increment: 1, tagByte: 0xaa, shared ?? new StaticCodeCache(1024));
        using Stack b = new(initialSlot: 5_000, increment: 7, tagByte: 0xbb, shared ?? new StaticCodeCache(1024));

        for (int i = 0; i < InterleavedTransactions; i++)
        {
            a.RunAndVerify();
            b.RunAndVerify();
        }

        ConcurrentQueue<Exception> failures = new();
        using Barrier start = new(2);
        Thread[] threads = [Worker(a), Worker(b)];
        foreach (Thread thread in threads) thread.Start();
        foreach (Thread thread in threads) thread.Join();

        Assert.That(failures, Is.Empty);

        Thread Worker(Stack stack) => new(() =>
        {
            try
            {
                start.SignalAndWait();
                for (int i = 0; i < ConcurrentTransactions; i++) stack.RunAndVerify();
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        });
    }

    /// <summary>
    /// One EVM stack. Its contract at <see cref="Contract"/> adds its increment to slot 0, deploys a child with CREATE
    /// whose runtime code returns the stack's tag, calls it, and returns the new slot value followed by the tag. Both
    /// stacks deploy their children at the same addresses, since the contract's nonce advances alike in each.
    /// </summary>
    private sealed class Stack : IDisposable
    {
        private readonly IReleaseSpec _spec = Osaka.Instance;
        private readonly IWorldState _state;
        private readonly IDisposable _scope;
        private readonly EthereumVirtualMachine _machine;
        private readonly EthereumTransactionProcessor _processor;
        private readonly BlockExecutionContext _context;
        private readonly byte[] _contractCode;
        private readonly byte[] _childCode;
        private readonly byte[] _tag;
        private readonly UInt256 _increment;
        private UInt256 _slot;

        public Stack(UInt256 initialSlot, UInt256 increment, byte tagByte, ICodeCache codeCache)
        {
            _increment = increment;
            _slot = initialSlot;
            _tag = new byte[32];
            _tag.AsSpan().Fill(tagByte);
            _childCode = Prepare.EvmCode.MSTORE(0, _tag).RETURN(0, 32).Done;
            byte[] init = StoreInMemory(Prepare.EvmCode, 0, _childCode).RETURN(0, (UInt256)_childCode.Length).Done;
            _contractCode = StoreInMemory(Prepare.EvmCode
                    .SLOAD(0).ADD(increment)
                    .DUPx(1).SSTORE(0)
                    .MSTORE(0), 64, init)
                .CREATEx(1, 0, 64, (UInt256)init.Length)
                .PushData(32).PushData(32).PushData(0).PushData(0).PushData(0) // ret size, ret offset, args size, args offset, value
                .DUPx(6).GAS().Op(Instruction.CALL)
                .POP().POP()
                .RETURN(0, 64)
                .Done;

            ISpecProvider specProvider = new SingleReleaseSpecProvider(_spec, networkId: 1, chainId: 1);
            _state = TestWorldStateFactory.CreateForTest(TestMemDbProvider.Init(), LimboLogs.Instance);
            _scope = _state.BeginScope(IWorldState.PreGenesis);
            _state.CreateAccount(Sender, 1.Ether);
            _state.CreateAccount(Contract, 0);
            _state.InsertCode(Contract, _contractCode, _spec);
            _state.Set(new StorageCell(Contract, 0), initialSlot);
            _state.Commit(_spec);
            _state.CommitTree(0);

            BlockHeader header = new(Keccak.Zero, Keccak.OfAnEmptySequenceRlp, Address.Zero, UInt256.Zero, 1, 30_000_000, 12, [],
                blobGasUsed: 0, excessBlobGas: 0, parentBeaconBlockRoot: Keccak.Zero)
            {
                BaseFeePerGas = 0,
            };
            _context = new BlockExecutionContext(header, _spec);

            CacheCodeInfoRepository codeInfoRepository = new(_state, new EthereumPrecompileProvider(), codeCache);
            _machine = new EthereumVirtualMachine(new TestBlockhashProvider(specProvider), specProvider, LimboLogs.Instance);
            _processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, specProvider, _state, _machine, codeInfoRepository, LimboLogs.Instance);
        }

        public int Transactions { get; private set; }

        public void RunAndVerify()
        {
            Address child = ContractAddress.From(Contract, _state.GetNonce(Contract));
            Transaction tx = new()
            {
                Type = TxType.EIP1559,
                SenderAddress = Sender,
                To = Contract,
                Nonce = (ulong)Transactions,
                GasLimit = 1_000_000,
                ChainId = 1,
            };

            CallOutputTracer tracer = new();
            TransactionResult result = _processor.Execute(tx, in _context, tracer);
            Transactions++;
            _slot += _increment;

            byte[] expected = Bytes.Concat(_slot.ToBigEndian(), _tag);
            Check(result.TransactionExecuted && tracer.StatusCode == StatusCode.Success, $"failed: {result.ErrorDescription} {tracer.Error}");
            Check(expected.AsSpan().SequenceEqual(tracer.ReturnValue), $"returned {tracer.ReturnValue?.ToHexString()}, expected {expected.ToHexString()}");
            _state.Get(new StorageCell(Contract, 0), out UInt256 slot);
            Check(slot == _slot, "slot 0 holds another stack's value");
            Check(_state.GetCode(Contract).Span.SequenceEqual(_contractCode), "the contract holds another stack's code");
            Check(_state.GetCode(child).Span.SequenceEqual(_childCode), "the child holds another stack's code");
        }

        private void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException($"Stack {_tag[0]:x2}, transaction {Transactions}: {message}");
        }

        private static Prepare StoreInMemory(Prepare code, int position, byte[] data)
        {
            for (int i = 0; i < data.Length; i += 32)
            {
                code.MSTORE((UInt256)(position + i), data.AsSpan(i, Math.Min(32, data.Length - i)).ToArray().PadRight(32));
            }

            return code;
        }

        public void Dispose()
        {
            _machine.Dispose();
            _scope.Dispose();
        }
    }
}
