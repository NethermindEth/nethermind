// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Specs;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// Seeded differential check of EVM memory semantics: random MSTORE/MSTORE8/MLOAD/MCOPY/CALLDATACOPY/KECCAK256/
/// RETURNDATACOPY/RETURN/REVERT sequences across nested frames and successive transactions, with frame memory from
/// a few bytes up past the largest pooled buffer. Every frame ends by hashing its whole memory, so any byte that is
/// not zero where it should be, or any gas difference, changes the result.
/// </summary>
/// <remarks>
/// The corpus runs twice on fresh threads: in order, then shuffled after transactions that leave large buffers full of
/// 0xFF in the pools. Per-transaction status, gas and output must match. The digest of the in-order run is written to
/// <c>NETH_EVM_MEMORY_DIFF_OUT</c> when set, to compare builds (the same seed must give the same digest).
/// </remarks>
[Explicit("Long-running differential check; run when changing EVM memory or its pooling")]
public class EvmMemoryDifferentialTests : VirtualMachineTestsBase
{
    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.CancunBlockTimestamp;

    private const ulong TxGasLimit = 1_500_000_000;
    private const ulong BlockGasLimit = 2_000_000_000;
    private const int MiB = 1024 * 1024;

    private static readonly Address[] Children = [TestItem.AddressC, TestItem.AddressD, TestItem.AddressE];

    private sealed record TxCase(byte[] Top, byte[][] Children);

    private readonly record struct TxResult(byte Status, ulong Gas, byte[] Output);

    [TestCase(1, 240)]
    [TestCase(2, 240)]
    [TestCase(3, 240)]
    public void Memory_results_do_not_depend_on_pooled_buffer_history(int seed, int txCount)
    {
        Random random = new(seed);
        List<TxCase> corpus = [];
        for (int i = 0; i < txCount; i++) corpus.Add(GenerateTx(random));

        TxResult[] inOrder = RunOnFreshThread(() =>
        {
            TxResult[] results = new TxResult[corpus.Count];
            for (int i = 0; i < corpus.Count; i++) results[i] = Run(corpus[i]);
            return results;
        });

        int[] order = new int[corpus.Count];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        new Random(seed + 1000).Shuffle(order);

        TxResult[] shuffled = RunOnFreshThread(() =>
        {
            Random dirtRandom = new(seed + 2000);
            TxResult[] results = new TxResult[corpus.Count];
            Run(DirtyTx(17 * MiB));
            foreach (int i in order)
            {
                if (dirtRandom.Next(8) == 0) Run(DirtyTx(dirtRandom.Next(256 * 1024, 17 * MiB)));
                results[i] = Run(corpus[i]);
            }

            return results;
        });

        KeccakHash digest = KeccakHash.Create();
        Span<byte> header = stackalloc byte[9];
        for (int i = 0; i < corpus.Count; i++)
        {
            TxResult a = inOrder[i];
            TxResult b = shuffled[i];
            using (Assert.EnterMultipleScope())
            {
                Assert.That((b.Status, b.Gas), Is.EqualTo((a.Status, a.Gas)), $"tx {i} status/gas");
                Assert.That(b.Output, Is.EqualTo(a.Output), $"tx {i} output");
            }

            header[0] = a.Status;
            BitConverter.TryWriteBytes(header[1..], a.Gas);
            digest.Update(header);
            digest.Update(a.Output);
        }

        string line = $"seed={seed} txs={txCount} digest={digest.Hash.ToHexString()}";
        TestContext.Out.WriteLine(line);
        if (Environment.GetEnvironmentVariable("NETH_EVM_MEMORY_DIFF_OUT") is { Length: > 0 } path)
            File.AppendAllText(path, line + Environment.NewLine);
    }

    private static T RunOnFreshThread<T>(Func<T> func)
    {
        T result = default!;
        Exception? error = null;
        Thread thread = new(() =>
        {
            try { result = func(); }
            catch (Exception e) { error = e; }
        }, 16 * MiB);
        thread.Start();
        thread.Join();
        if (error is not null) throw new AggregateException(error);
        return result;
    }

    private TxResult Run(TxCase tx)
    {
        for (int i = 0; i < Children.Length; i++)
        {
            if (!TestState.AccountExists(Children[i])) TestState.CreateAccount(Children[i], UInt256.Zero);
            TestState.InsertCode(Children[i], tx.Children[i], SpecProvider.GenesisSpec);
        }

        (Block block, Transaction transaction) = PrepareTx(Activation, TxGasLimit, tx.Top, value: 0, blockGasLimit: BlockGasLimit);
        TestAllTracerWithOutput tracer = CreateTracer();
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(Activation)), tracer);
        return new TxResult(tracer.StatusCode, tracer.GasSpent, tracer.ReturnValue ?? []);
    }

    /// <summary>A transaction whose top frame and child fill large memory with 0xFF, so the pools hold dirty buffers.</summary>
    private static TxCase DirtyTx(int size)
    {
        Code child = new();
        child.Fill(Math.Max(64, size / 3));
        child.Return(0, 32);
        Code top = new();
        top.Call(Children[0], 0, 0, 0, 0);
        top.Fill(size);
        top.Return(0, 32);
        return new TxCase(top.ToArray(), [child.ToArray(), [], []]);
    }

    private static TxCase GenerateTx(Random random)
    {
        byte[][] children = new byte[Children.Length][];
        for (int depth = Children.Length - 1; depth >= 0; depth--)
            children[depth] = GenerateFrame(random, depth + 1, isTop: false);
        return new TxCase(GenerateFrame(random, 0, isTop: true), children);
    }

    private static int PickCap(Random random, bool isTop) => random.Next(100) switch
    {
        < 55 => random.Next(32, 4096),
        < 75 => random.Next(4096, 300 * 1024),
        < 88 => random.Next(300 * 1024, 3 * MiB),
        < 97 => random.Next(3 * MiB, 9 * MiB),
        _ => isTop ? random.Next(15 * MiB, 17 * MiB + 4096) : random.Next(9 * MiB, 12 * MiB),
    };

    private static int PickOffset(Random random, int cap, int length)
    {
        int limit = Math.Max(1, cap - length);
        switch (random.Next(4))
        {
            case 0:
                return Math.Max(0, limit - random.Next(0, 512));
            case 1:
                int bit = random.Next(5, 25);
                int boundary = 1 << bit;
                return boundary >= limit ? random.Next(limit) : Math.Clamp(boundary - 64 + random.Next(128), 0, limit - 1);
            default:
                return random.Next(limit);
        }
    }

    private static int PickLength(Random random, int cap) => random.Next(10) switch
    {
        < 6 => random.Next(0, 97),
        < 9 => random.Next(0, Math.Min(cap, 8192) + 1),
        _ => random.Next(0, cap / 2 + 1),
    };

    private static byte[] GenerateFrame(Random random, int depth, bool isTop)
    {
        int cap = PickCap(random, isTop);
        Code code = new();
        if (random.Next(5) == 0) code.Fill(random.Next(32, cap + 1));

        int ops = random.Next(4, 40);
        for (int i = 0; i < ops; i++)
        {
            switch (random.Next(10))
            {
                case 0:
                case 1:
                    {
                        byte[] value = new byte[32];
                        random.NextBytes(value);
                        code.MStore(PickOffset(random, cap, 32), value);
                        break;
                    }
                case 2:
                    code.MStore8(PickOffset(random, cap, 1), (byte)random.Next(1, 256));
                    break;
                case 3:
                    code.MLoadCopy(PickOffset(random, cap, 32), PickOffset(random, cap, 32));
                    break;
                case 4:
                    {
                        int length = PickLength(random, cap);
                        code.MCopy(PickOffset(random, cap, length), PickOffset(random, cap, length), length);
                        break;
                    }
                case 5:
                    {
                        int length = PickLength(random, cap);
                        code.CallDataCopy(PickOffset(random, cap, length), random.Next(0, 4096), length);
                        break;
                    }
                case 6:
                    {
                        int length = PickLength(random, cap);
                        code.KeccakTo(PickOffset(random, cap, length), length, PickOffset(random, cap, 32));
                        break;
                    }
                case 7:
                case 8:
                    if (depth < Children.Length)
                    {
                        int argsLength = PickLength(random, cap);
                        int retLength = PickLength(random, cap);
                        code.Call(Children[depth], PickOffset(random, cap, argsLength), argsLength, PickOffset(random, cap, retLength), retLength);
                        if (random.Next(2) == 0) code.ReturnDataCopy(PickOffset(random, cap, 4096));
                    }

                    break;
                default:
                    code.MSizeTo(PickOffset(random, cap, 32));
                    break;
            }
        }

        // Hash the whole memory, then return a slice holding the hash.
        int returnLength = PickLength(random, cap);
        int returnOffset = PickOffset(random, cap, Math.Max(32, returnLength));
        code.HashAllMemoryTo(returnOffset);
        if (random.Next(6) == 0) code.Revert(returnOffset, Math.Max(32, returnLength));
        else code.Return(returnOffset, Math.Max(32, returnLength));
        return code.ToArray();
    }

    private sealed class Code
    {
        private readonly List<byte> _bytes = [];

        public byte[] ToArray() => [.. _bytes];

        private void Op(Instruction instruction) => _bytes.Add((byte)instruction);

        private void Push(int value)
        {
            Op(Instruction.PUSH4);
            _bytes.Add((byte)(value >> 24));
            _bytes.Add((byte)(value >> 16));
            _bytes.Add((byte)(value >> 8));
            _bytes.Add((byte)value);
        }

        public void MStore(int offset, byte[] value)
        {
            Op(Instruction.PUSH32);
            _bytes.AddRange(value);
            Push(offset);
            Op(Instruction.MSTORE);
        }

        public void MStore8(int offset, byte value)
        {
            Push(value);
            Push(offset);
            Op(Instruction.MSTORE8);
        }

        public void MLoadCopy(int source, int destination)
        {
            Push(source);
            Op(Instruction.MLOAD);
            Push(destination);
            Op(Instruction.MSTORE);
        }

        public void MCopy(int destination, int source, int length)
        {
            Push(length);
            Push(source);
            Push(destination);
            Op(Instruction.MCOPY);
        }

        public void CallDataCopy(int destination, int source, int length)
        {
            Push(length);
            Push(source);
            Push(destination);
            Op(Instruction.CALLDATACOPY);
        }

        public void KeccakTo(int offset, int length, int destination)
        {
            Push(length);
            Push(offset);
            Op(Instruction.KECCAK256);
            Push(destination);
            Op(Instruction.MSTORE);
        }

        public void MSizeTo(int destination)
        {
            Op(Instruction.MSIZE);
            Push(destination);
            Op(Instruction.MSTORE);
        }

        public void HashAllMemoryTo(int destination)
        {
            Op(Instruction.MSIZE);
            Push(0);
            Op(Instruction.KECCAK256);
            Push(destination);
            Op(Instruction.MSTORE);
        }

        /// <summary>CALLs <paramref name="target"/> with all gas, then stores the success flag and RETURNDATASIZE at 0 and 32.</summary>
        public void Call(Address target, int argsOffset, int argsLength, int retOffset, int retLength)
        {
            Push(retLength);
            Push(retOffset);
            Push(argsLength);
            Push(argsOffset);
            Push(0);
            Op(Instruction.PUSH20);
            _bytes.AddRange(target.Bytes);
            Op(Instruction.GAS);
            Op(Instruction.CALL);
            Push(0);
            Op(Instruction.MSTORE);
            Op(Instruction.RETURNDATASIZE);
            Push(32);
            Op(Instruction.MSTORE);
        }

        public void ReturnDataCopy(int destination)
        {
            Op(Instruction.RETURNDATASIZE);
            Push(0);
            Push(destination);
            Op(Instruction.RETURNDATACOPY);
        }

        /// <summary>Fills [0, size) with 0xFF by doubling MCOPYs.</summary>
        public void Fill(int size)
        {
            byte[] ones = new byte[32];
            ones.AsSpan().Fill(0xff);
            MStore(0, ones);
            for (int filled = 32; filled < size; filled *= 2)
                MCopy(filled, 0, Math.Min(filled, size - filled));
        }

        public void Return(int offset, int length)
        {
            Push(length);
            Push(offset);
            Op(Instruction.RETURN);
        }

        public void Revert(int offset, int length)
        {
            Push(length);
            Push(offset);
            Op(Instruction.REVERT);
        }
    }
}
