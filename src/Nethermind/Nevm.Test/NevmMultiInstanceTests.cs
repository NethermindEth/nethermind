// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Threading;
using Nethermind.Core;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nevm.Test;

/// <summary>Engines over separate state sources do not affect each other, on one thread or on several.</summary>
[Parallelizable(ParallelScope.All)]
public class NevmMultiInstanceTests
{
    private const int Iterations = 200;

    private static readonly Address Sender = new("0x" + "a11ce".PadLeft(Address.Size * 2, '0'));
    private static readonly Address Counter = new("0x" + "c0de".PadLeft(Address.Size * 2, '0'));
    private static readonly Address ECRecover = new("0x" + "01".PadLeft(Address.Size * 2, '0'));

    // PUSH0; SLOAD; PUSH1 step; ADD; DUP1; PUSH0; SSTORE; PUSH0; MSTORE; PUSH1 32; PUSH0; RETURN
    private static byte[] CounterCode(byte step) => Convert.FromHexString($"5f5460{step:x2}01805f555f5260205ff3");

    // 21,000 intrinsic; PUSH0 2, cold SLOAD 2,100, PUSH1 3, ADD 3, DUP1 3, PUSH0 2, warm non-zero SSTORE reset 2,900,
    // PUSH0 2, MSTORE 3 plus one word of memory 3, PUSH1 3, PUSH0 2, RETURN 0.
    private const ulong CounterGas = 21_000 + 2 + 2_100 + 3 + 3 + 3 + 2 + 2_900 + 2 + 3 + 3 + 3 + 2;

    private static readonly byte[] ECRecoverInput = Convert.FromHexString(
        "38d18acb67d25c8bb9942764b62f18e17054f66a817bd4295423adf9ed98873e000000000000000000000000000000000000000000000000000000000000001b" +
        "38d18acb67d25c8bb9942764b62f18e17054f66a817bd4295423adf9ed98873e789d1dd423d25f0772d2748d60f7e4b81bb14d086eba8e8e8efb6dcff8a4ae02");

    private static readonly byte[] ECRecoverOutput = Convert.FromHexString("000000000000000000000000ceaccac640adf55b2028469bd36ba501f28b699d");

    /// <summary>A counter at the same address in two state sources, with a different step and start in each.</summary>
    private sealed class Instance
    {
        public Instance(byte step, ulong start)
        {
            Step = step;
            Start = start;
            Db = new InMemoryDb().WithAccount(Sender, 1_000_000_000_000_000_000).WithCode(Counter, CounterCode(step)).WithStorage(Counter, 0, start);
            Engine = NevmEngine.Create(new NevmOptions { Spec = Osaka.Instance }, Db);
        }

        public byte Step { get; }
        public ulong Start { get; }
        public InMemoryDb Db { get; }
        public NevmEngine Engine { get; }

        /// <summary>Runs increment <paramref name="i"/> (zero-based) and describes any deviation from the expected result.</summary>
        public string? Increment(int i)
        {
            ExecutionResult result = Engine.Transact(new TxBuilder().WithSender(Sender).WithTo(Counter).WithNonce((ulong)i).Build());
            UInt256 expected = Start + (ulong)Step * (ulong)(i + 1);
            byte[] expectedOutput = expected.ToBigEndian();
            if (result.Status != ExecutionStatus.Success) return $"step {Step}, increment {i}: {result.Status} {result.Error}";
            if (result.GasUsed != CounterGas) return $"step {Step}, increment {i}: gas {result.GasUsed}, expected {CounterGas}";
            if (!result.Output.AsSpan().SequenceEqual(expectedOutput)) return $"step {Step}, increment {i}: output {Convert.ToHexString(result.Output)}, expected {expected}";
            return null;
        }

        public void AssertFinalState()
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Db.GetStorage(Counter, 0), Is.EqualTo((UInt256)(Start + (ulong)Step * Iterations)), $"step {Step} storage");
                Assert.That(Db.GetAccount(Sender)?.Nonce, Is.EqualTo((ulong)Iterations), $"step {Step} nonce");
                Assert.That(Db.GetCode(Counter).ToArray(), Is.EqualTo(CounterCode(Step)), $"step {Step} code");
            }
        }
    }

    [Test]
    public void Interleaved_engines_on_one_thread_keep_their_own_state()
    {
        Instance a = new(step: 1, start: 100);
        Instance b = new(step: 3, start: 1_000);

        for (int i = 0; i < Iterations; i++)
        {
            string? failureA = a.Increment(i);
            string? failureB = b.Increment(i);
            Assert.That(failureA ?? failureB, Is.Null);
        }

        a.AssertFinalState();
        b.AssertFinalState();
    }

    [Test]
    public void Concurrent_engines_on_two_threads_keep_their_own_state()
    {
        Instance a = new(step: 1, start: 100);
        Instance b = new(step: 3, start: 1_000);
        using Barrier barrier = new(2);
        ConcurrentQueue<string> failures = new();

        Thread threadA = new(() => Run(a));
        Thread threadB = new(() => Run(b));
        threadA.Start();
        threadB.Start();
        threadA.Join();
        threadB.Join();

        Assert.That(failures, Is.Empty);
        a.AssertFinalState();
        b.AssertFinalState();

        void Run(Instance instance)
        {
            try
            {
                for (int i = 0; i < Iterations; i++)
                {
                    // Step in lockstep so the two engines execute at the same time.
                    barrier.SignalAndWait();
                    if (instance.Increment(i) is { } failure)
                        failures.Enqueue(failure);
                }
            }
            catch (Exception e)
            {
                failures.Enqueue(e.ToString());
                barrier.RemoveParticipant();
            }
        }
    }

    [Test]
    public void Mutating_a_precompile_result_does_not_change_another_engines_result()
    {
        // STATICCALL ecrecover with the input at memory 0, then return its 32-byte output from memory 128.
        byte[] caller = Prepare.EvmCode.StoreDataInMemory(0, ECRecoverInput)
            .PushData(32).PushData(128).PushData(ECRecoverInput.Length).PushData(0).PushData(ECRecover).PushData(100_000).Op(Instruction.STATICCALL)
            .Op(Instruction.POP).Return(32, 128).Done;
        NevmEngine a = NevmEngine.Create(new NevmOptions { Spec = Osaka.Instance }, new InMemoryDb());
        NevmEngine b = NevmEngine.Create(new NevmOptions { Spec = Osaka.Instance }, new InMemoryDb().WithCode(Counter, caller));

        ExecutionResult first = a.Call(new TxBuilder().WithSender(Sender).WithTo(ECRecover).WithData(ECRecoverInput).Build());
        byte[] firstOutput = (byte[])first.Output.Clone();
        Array.Fill(first.Output, (byte)0xff);
        ExecutionResult direct = b.Call(new TxBuilder().WithSender(Sender).WithTo(ECRecover).WithData(ECRecoverInput).Build());
        ExecutionResult nested = b.Call(new TxBuilder().WithSender(Sender).WithTo(Counter).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstOutput, Is.EqualTo(ECRecoverOutput));
            Assert.That(direct.Output, Is.EqualTo(ECRecoverOutput), "top-level call");
            Assert.That(nested.Output, Is.EqualTo(ECRecoverOutput), "STATICCALL");
        }
    }
}
