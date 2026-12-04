// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Db;
using Nethermind.Crypto;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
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
/// must see only its own code, storage, transient storage, warm accounts, refunds, results and gas: the process-wide
/// pools and caches the machine uses must not carry one stack's state into the other.
/// </summary>
[Parallelizable(ParallelScope.All)]
public class MultiInstanceIsolationTests
{
    private const int InterleavedTransactions = 50;
    private const int ConcurrentTransactions = 300;

    private static readonly Address Sender = new("0x00000000000000000000000000000000000a11ce");
    private static readonly Address Contract = new("0x000000000000000000000000000000000000c0de");
    private static readonly Address Probe = new("0x000000000000000000000000000000000000beef");
    private static readonly Address Beneficiary = new("0x000000000000000000000000000000000000dead");

    /// <param name="sharedCodeCache">
    /// Whether both stacks resolve code through one code cache, as every stack in a node shares the process-wide one,
    /// rather than each through its own. The cache is keyed by code hash, so sharing it must not leak code either.
    /// </param>
    [Test]
    public void Stacks_see_only_their_own_code_storage_and_results([Values] bool sharedCodeCache) =>
        RunInterleavedThenConcurrently(sharedCodeCache, static (codeCache, tag) => new CreateAndCallScenario(codeCache, tag));

    /// <param name="sharedCodeCache">Whether both stacks resolve code through one code cache.</param>
    [Test]
    public void Stacks_keep_their_own_transient_storage_refunds_warm_accounts_and_self_destructs([Values] bool sharedCodeCache) =>
        RunInterleavedThenConcurrently(sharedCodeCache, static (codeCache, tag) => new TransientAccessScenario(codeCache, tag));

    /// <summary>
    /// A precompile may answer from an array it shares beyond the call: ecrecover's per-thread result cache, or a
    /// static success or zero word. The output one stack's caller receives, and changes, must not become the output
    /// another stack's transaction or contract then gets for the same input on the same thread.
    /// </summary>
    [TestCaseSource(nameof(SharedPrecompileOutputCases))]
    public void Precompile_output_changed_by_one_caller_does_not_reach_another_stack(
        Address precompile, byte[] input, byte[] expected, long topLevelGas, long throughContractGas)
    {
        byte[] callPrecompile = StaticCallContract(precompile, input);
        using Stack a = new(0xaa, new StaticCodeCache(1024), callPrecompile);
        using Stack b = new(0xbb, new StaticCodeCache(1024), callPrecompile);

        CallOutputTracer first = a.Execute(precompile, input);
        byte[] returned = first.ReturnValue!;
        Assert.That(returned, Is.EqualTo(expected));

        returned[^1] ^= 0xff;
        try
        {
            CallOutputTracer topLevel = b.Execute(precompile, input);
            CallOutputTracer throughContract = b.Execute(Contract);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(topLevel.ReturnValue, Is.EqualTo(expected), "top-level call");
                Assert.That(throughContract.ReturnValue, Is.EqualTo(expected), "STATICCALL from a contract");
                Assert.That((long)first.GasSpent, Is.EqualTo(topLevelGas), "first stack's top-level gas");
                Assert.That((long)topLevel.GasSpent, Is.EqualTo(topLevelGas), "top-level gas");
                Assert.That((long)throughContract.GasSpent, Is.EqualTo(throughContractGas), "STATICCALL gas");
            }
        }
        finally
        {
            // Restore the bytes so a shared array this test changed cannot fail other tests in the process.
            returned[^1] ^= 0xff;
        }
    }

    /// <summary>
    /// An action tracer gets the output of each nested precompile call; changing what one stack's tracer kept must not
    /// change what another stack's ecrecover then returns for the same input on the same thread. The call carries
    /// value, since a Parity-style trace leaves out precompile calls that carry none.
    /// </summary>
    [Test]
    public void Traced_precompile_output_changed_by_one_tracer_does_not_reach_another_stack()
    {
        (byte[] input, byte[] recovered) = EcRecoverVector(TestItem.PrivateKeyC, "traced precompile output");
        byte[] callPrecompile = StoreInMemory(Prepare.EvmCode, 0, input)
            .CALL(100_000, PrecompiledAddresses.ECRecover, 1, 0, (UInt256)input.Length, 0, 32)
            .POP()
            .RETURN(0, 32)
            .Done;
        using Stack a = new(0xaa, new StaticCodeCache(1024), callPrecompile, static state => state.AddToBalance(Contract, 1, Osaka.Instance));
        using Stack b = new(0xbb, new StaticCodeCache(1024), callPrecompile);

        ParityLikeTxTracer tracer = new(Build.A.Block.TestObject, null, ParityTraceTypes.Trace);
        a.Execute(Contract, null, tracer);
        ParityTraceAction call = tracer.BuildResult().Action!;
        Assert.That(call.Subtraces, Has.Count.EqualTo(1), "the traced ecrecover call");
        byte[] traced = call.Subtraces[0].Result!.Output!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Result!.Output, Is.EqualTo(recovered), "the contract's output");
            Assert.That(traced, Is.EqualTo(recovered), "the traced ecrecover output");
            Assert.That(call.Result!.GasUsed, Is.EqualTo(34_877), "the contract's traced gas");
        }

        traced[^1] ^= 0xff;
        try
        {
            CallOutputTracer topLevel = b.Execute(PrecompiledAddresses.ECRecover, input);
            Assert.That(topLevel.ReturnValue, Is.EqualTo(recovered));
        }
        finally
        {
            traced[^1] ^= 0xff;
        }
    }

    private static IEnumerable<TestCaseData> SharedPrecompileOutputCases()
    {
        // ecrecover answers a repeated input from its per-thread result cache, the pairing check an empty input with
        // its static success word.
        (byte[] input, byte[] recovered) = EcRecoverVector(TestItem.PrivateKeyA, "shared precompile output");
        yield return new TestCaseData(PrecompiledAddresses.ECRecover, input, recovered, 25_676L, 24_174L)
            .SetArgDisplayNames("ecrecover");
        yield return new TestCaseData(PrecompiledAddresses.BN254PairingCheck, Array.Empty<byte>(), ((UInt256)1).ToBigEndian(), 66_000L, 66_129L)
            .SetArgDisplayNames("BN254 pairing check");
    }

    /// <summary>A contract that STATICCALLs <paramref name="precompile"/> with <paramref name="input"/> and returns its first word.</summary>
    private static byte[] StaticCallContract(Address precompile, byte[] input) =>
        StoreInMemory(Prepare.EvmCode, 0, input)
            .STATICCALL(100_000, precompile, 0, (UInt256)input.Length, 0, 32)
            .POP()
            .RETURN(0, 32)
            .Done;

    private static void RunInterleavedThenConcurrently(bool sharedCodeCache, Func<ICodeCache, byte, IScenario> create)
    {
        ICodeCache? shared = sharedCodeCache ? new StaticCodeCache(1024) : null;
        using IScenario a = create(shared ?? new StaticCodeCache(1024), 0xaa);
        using IScenario b = create(shared ?? new StaticCodeCache(1024), 0xbb);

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

        Thread Worker(IScenario scenario) => new(() =>
        {
            try
            {
                start.SignalAndWait();
                for (int i = 0; i < ConcurrentTransactions; i++) scenario.RunAndVerify();
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        });
    }

    /// <summary>The 128-byte ecrecover input for a signature of <paramref name="message"/>, and the word it recovers.</summary>
    private static (byte[] Input, byte[] Recovered) EcRecoverVector(PrivateKey key, string message)
    {
        ValueHash256 hash = ValueKeccak.Compute(message);
        Signature signature = new Ecdsa().Sign(key, in hash);
        byte[] input = Bytes.Concat(hash.Bytes, ((UInt256)signature.V).ToBigEndian(), signature.Bytes);
        return (input, key.Address.Bytes.PadLeft(32));
    }

    private static byte[] Word(byte fill)
    {
        byte[] word = new byte[32];
        word.AsSpan().Fill(fill);
        return word;
    }

    /// <remarks>Stores <paramref name="data"/> of any length, padded to whole words, from <paramref name="position"/>.</remarks>
    private static Prepare StoreInMemory(Prepare code, int position, byte[] data)
    {
        for (int i = 0; i < data.Length; i += 32)
        {
            code.MSTORE((UInt256)(position + i), data.AsSpan(i, Math.Min(32, data.Length - i)).ToArray().PadRight(32));
        }

        return code;
    }

    private interface IScenario : IDisposable
    {
        /// <summary>Runs one transaction on the scenario's stack and checks its output, gas and resulting state.</summary>
        void RunAndVerify();
    }

    /// <summary>
    /// The contract at <see cref="Contract"/> adds the stack's increment to slot 0, deploys a child with CREATE whose
    /// runtime code returns the stack's tag, calls it, and returns the new slot value followed by the tag. Both stacks
    /// deploy their children at the same addresses, since the contract's nonce advances alike in each.
    /// </summary>
    private sealed class CreateAndCallScenario : IScenario
    {
        private const ulong Gas = 66_456;

        private readonly Stack _stack;
        private readonly byte[] _contractCode;
        private readonly byte[] _childCode;
        private readonly byte[] _tag;
        private readonly UInt256 _increment;
        private UInt256 _slot;

        public CreateAndCallScenario(ICodeCache codeCache, byte tag)
        {
            _increment = (UInt256)(tag & 0x0f);
            _slot = (UInt256)tag * 1000;
            _tag = Word(tag);
            _childCode = Prepare.EvmCode.MSTORE(0, _tag).RETURN(0, 32).Done;
            byte[] init = StoreInMemory(Prepare.EvmCode, 0, _childCode).RETURN(0, (UInt256)_childCode.Length).Done;
            _contractCode = StoreInMemory(Prepare.EvmCode
                    .SLOAD(0).ADD(_increment)
                    .DUPx(1).SSTORE(0)
                    .MSTORE(0), 64, init)
                .CREATEx(1, 0, 64, (UInt256)init.Length)
                .PushData(32).PushData(32).PushData(0).PushData(0).PushData(0) // ret size, ret offset, args size, args offset, value
                .DUPx(6).GAS().Op(Instruction.CALL)
                .POP().POP()
                .RETURN(0, 64)
                .Done;

            UInt256 initialSlot = _slot;
            _stack = new Stack(tag, codeCache, _contractCode, state => state.Set(new StorageCell(Contract, 0), initialSlot));
        }

        public void RunAndVerify()
        {
            Address child = ContractAddress.From(Contract, _stack.State.GetNonce(Contract));
            CallOutputTracer tracer = _stack.Execute(Contract);
            _slot += _increment;

            byte[] expected = Bytes.Concat(_slot.ToBigEndian(), _tag);
            _stack.Check(expected.AsSpan().SequenceEqual(tracer.ReturnValue), $"returned {tracer.ReturnValue?.ToHexString()}, expected {expected.ToHexString()}");
            _stack.Check(tracer.GasSpent == Gas, $"spent {tracer.GasSpent} gas, expected {Gas}");
            _stack.State.Get(new StorageCell(Contract, 0), out UInt256 slot);
            _stack.Check(slot == _slot, "slot 0 holds another stack's value");
            _stack.Check(_stack.State.GetCode(Contract).Span.SequenceEqual(_contractCode), "the contract holds another stack's code");
            _stack.Check(_stack.State.GetCode(child).Span.SequenceEqual(_childCode), "the child holds another stack's code");
        }

        public void Dispose() => _stack.Dispose();
    }

    /// <summary>
    /// Each transaction reads transient slot 0, which must start empty, writes the stack's tag to it and reads it back;
    /// changes storage slot 1 and restores it, for a refund; reads <see cref="Probe"/>'s balance and slot 2 cold;
    /// STATICCALLs ecrecover; and deploys a child whose init code self-destructs, so the child is gone after the
    /// transaction. It returns those six words, and every transaction of either stack spends the same exact gas.
    /// </summary>
    private sealed class TransientAccessScenario : IScenario
    {
        private const ulong Gas = 71_184;

        private readonly Stack _stack;
        private readonly byte[] _expected;

        public TransientAccessScenario(ICodeCache codeCache, byte tag)
        {
            byte[] tagWord = Word(tag);
            byte[] slot1 = Word((byte)(tag - 0x80));
            byte[] dirty = Word((byte)(tag - 0x70));
            byte[] slot2 = Word((byte)(tag - 0x60));
            UInt256 probeBalance = tag;
            (byte[] recoverInput, byte[] recovered) = EcRecoverVector(TestItem.PrivateKeyB, "multi-instance isolation");
            byte[] init = Prepare.EvmCode.SELFDESTRUCT(Beneficiary).Done;

            byte[] code = StoreInMemory(StoreInMemory(Prepare.EvmCode
                    .TLOAD(0).MSTORE(0)
                    .TSTORE(0, tagWord)
                    .TLOAD(0).MSTORE(32)
                    .SSTORE(1, dirty)
                    .SSTORE(1, slot1)
                    .BALANCE(Probe).MSTORE(64)
                    .SLOAD(2).MSTORE(96), 256, recoverInput)
                    .STATICCALL(100_000, PrecompiledAddresses.ECRecover, 256, 128, 128, 32)
                    .POP(), 384, init)
                .CREATEx(1, 0, 384, (UInt256)init.Length)
                .MSTORE(160)
                .RETURN(0, 192)
                .Done;

            _stack = new Stack(tag, codeCache, code, state =>
            {
                state.Set(new StorageCell(Contract, 1), new UInt256(slot1, isBigEndian: true));
                state.Set(new StorageCell(Contract, 2), new UInt256(slot2, isBigEndian: true));
                state.CreateAccount(Probe, probeBalance);
            });
            _expected = Bytes.Concat(new byte[32], tagWord, probeBalance.ToBigEndian(), slot2, recovered);
        }

        public void RunAndVerify()
        {
            Address child = ContractAddress.From(Contract, _stack.State.GetNonce(Contract));
            CallOutputTracer tracer = _stack.Execute(Contract);

            byte[] expected = Bytes.Concat(_expected, child.Bytes.PadLeft(32));
            _stack.Check(expected.AsSpan().SequenceEqual(tracer.ReturnValue), $"returned {tracer.ReturnValue?.ToHexString()}, expected {expected.ToHexString()}");
            _stack.Check(tracer.GasSpent == Gas, $"spent {tracer.GasSpent} gas, expected {Gas}");
            _stack.Check(!_stack.State.AccountExists(child), "the self-destructed child survived");
        }

        public void Dispose() => _stack.Dispose();
    }

    /// <summary>
    /// One EVM stack: its own world state, holding <paramref name="contractCode"/> at <see cref="Contract"/>, with its
    /// own code info repository over <paramref name="codeCache"/>, machine and transaction processor.
    /// </summary>
    private sealed class Stack : IDisposable
    {
        private readonly IReleaseSpec _spec = Osaka.Instance;
        private readonly IDisposable _scope;
        private readonly EthereumVirtualMachine _machine;
        private readonly EthereumTransactionProcessor _processor;
        private readonly BlockExecutionContext _context;
        private readonly byte _tag;
        private ulong _transactions;

        public Stack(byte tag, ICodeCache codeCache, byte[] contractCode, Action<IWorldState>? genesis = null)
        {
            _tag = tag;
            ISpecProvider specProvider = new SingleReleaseSpecProvider(_spec, networkId: 1, chainId: 1);
            State = TestWorldStateFactory.CreateForTest(TestMemDbProvider.Init(), LimboLogs.Instance);
            _scope = State.BeginScope(IWorldState.PreGenesis);
            State.CreateAccount(Sender, 1.Ether);
            State.CreateAccount(Contract, 0);
            State.InsertCode(Contract, contractCode, _spec);
            genesis?.Invoke(State);
            State.Commit(_spec);
            State.CommitTree(0);

            BlockHeader header = new(Keccak.Zero, Keccak.OfAnEmptySequenceRlp, Address.Zero, UInt256.Zero, 1, 30_000_000, 12, [],
                blobGasUsed: 0, excessBlobGas: 0, parentBeaconBlockRoot: Keccak.Zero)
            {
                BaseFeePerGas = 0,
            };
            _context = new BlockExecutionContext(header, _spec);

            CacheCodeInfoRepository codeInfoRepository = new(State, new EthereumPrecompileProvider(), codeCache);
            _machine = new EthereumVirtualMachine(new TestBlockhashProvider(specProvider), specProvider, LimboLogs.Instance);
            _processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, specProvider, State, _machine, codeInfoRepository, LimboLogs.Instance);
        }

        public IWorldState State { get; }

        /// <summary>Executes a successful transaction from <see cref="Sender"/> to <paramref name="to"/>.</summary>
        public CallOutputTracer Execute(Address to, byte[]? data = null)
        {
            CallOutputTracer tracer = new();
            Execute(to, data, tracer);
            Check(tracer.StatusCode == StatusCode.Success, $"failed: {tracer.Error}");
            return tracer;
        }

        /// <summary>Executes a transaction from <see cref="Sender"/> to <paramref name="to"/>, traced by <paramref name="tracer"/>.</summary>
        public void Execute(Address to, byte[]? data, ITxTracer tracer)
        {
            Transaction tx = new()
            {
                Type = TxType.EIP1559,
                SenderAddress = Sender,
                To = to,
                Data = data ?? [],
                Nonce = _transactions,
                GasLimit = 1_000_000,
                ChainId = 1,
            };

            TransactionResult result = _processor.Execute(tx, in _context, tracer);
            _transactions++;
            Check(result.TransactionExecuted, $"not executed: {result.ErrorDescription}");
        }

        public void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException($"Stack {_tag:x2}, transaction {_transactions}: {message}");
        }

        public void Dispose()
        {
            _machine.Dispose();
            _scope.Dispose();
        }
    }
}
