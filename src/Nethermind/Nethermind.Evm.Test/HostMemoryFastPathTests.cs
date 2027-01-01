// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;
using DispatchState = Nethermind.Evm.VirtualMachine<Nethermind.Evm.GasPolicy.EthereumGasPolicy>.DispatchState;

namespace Nethermind.Evm.Test;

/// <summary>Runs bytecode through the host's untraced dispatch tables with and without fast paths.</summary>
/// <remarks>
/// Each run is compared with a plain untraced table built without fast paths and with the traced table: the fault, gas
/// left, program counter, stack, memory, its size and the opcode count must agree. The cases sit where a fast path
/// chooses - the active size, the initialized size, the end of the inline memory and of a pooled array - over memory
/// that is fresh or holds stale bytes, and each case that succeeds also runs with every smaller amount of gas. The chain
/// is entered the way the dispatch loop enters it.
/// </remarks>
[Parallelizable(ParallelScope.All)]
public class HostMemoryFastPathTests
{
    private const byte STOP = (byte)Instruction.STOP;
    private const byte ADD = (byte)Instruction.ADD;
    private const byte MUL = (byte)Instruction.MUL;
    private const byte SUB = (byte)Instruction.SUB;
    private const byte DIV = (byte)Instruction.DIV;
    private const byte MOD = (byte)Instruction.MOD;
    private const byte KECCAK256 = (byte)Instruction.KECCAK256;
    private const byte CALLDATALOAD = (byte)Instruction.CALLDATALOAD;
    private const byte CALLDATACOPY = (byte)Instruction.CALLDATACOPY;
    private const byte CODECOPY = (byte)Instruction.CODECOPY;
    private const byte RETURNDATACOPY = (byte)Instruction.RETURNDATACOPY;
    private const byte POP = (byte)Instruction.POP;
    private const byte MLOAD = (byte)Instruction.MLOAD;
    private const byte MSTORE = (byte)Instruction.MSTORE;
    private const byte MSTORE8 = (byte)Instruction.MSTORE8;
    private const byte JUMP = (byte)Instruction.JUMP;
    private const byte JUMPI = (byte)Instruction.JUMPI;
    private const byte MSIZE = (byte)Instruction.MSIZE;
    private const byte GAS = (byte)Instruction.GAS;
    private const byte JUMPDEST = (byte)Instruction.JUMPDEST;
    private const byte MCOPY = (byte)Instruction.MCOPY;
    private const byte PUSH0 = (byte)Instruction.PUSH0;
    private const byte PUSH1 = (byte)Instruction.PUSH1;
    private const byte PUSH2 = (byte)Instruction.PUSH2;
    private const byte PUSH4 = (byte)Instruction.PUSH4;
    private const byte PUSH5 = (byte)Instruction.PUSH5;
    private const byte PUSH8 = (byte)Instruction.PUSH8;
    private const byte PUSH32 = (byte)Instruction.PUSH32;
    private const byte DUP1 = (byte)Instruction.DUP1;
    private const byte DUP2 = (byte)Instruction.DUP2;
    private const byte SWAP1 = (byte)Instruction.SWAP1;
    private const byte SSTORE = (byte)Instruction.SSTORE;
    private const byte RETURN = (byte)Instruction.RETURN;
    private const byte REVERT = (byte)Instruction.REVERT;

    private const ulong AmpleGas = 1_000_000;
    /// <summary>The most gas a random program gets: enough to grow memory far, little enough to bound its loops.</summary>
    private const ulong ProgramGas = 200_000;
    private const int ProgramsPerFork = 4000;
    private const long InitialStateReservoir = GasCostOf.SSetState + 17;
    private const ulong BoundaryGasCost = 2 * GasCostOf.Base + 2 * GasCostOf.VeryLow;
    private const ulong StatePoolOogGas = GasCostOf.Base + GasCostOf.VeryLow
        + Eip8038Constants.ColdStorageAccess + Eip8038Constants.StorageWrite + 1;

    private static readonly IReleaseSpec ReleaseSpec = Osaka.Instance;
    private static readonly IReleaseSpec StateGasSpec = Amsterdam.Instance;
    private static readonly BlockHeader Header = new(Hash256.Zero, Hash256.Zero, Address.Zero, UInt256.Zero, 1, 30_000_000, 1, []);
    private static readonly FieldInfo ThreadCacheField = typeof(EvmPooledMemory).GetField("_threadCache", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("EvmPooledMemory's thread cache was renamed or removed.");

    private static readonly byte[] WordA = Enumerable.Range(1, 32).Select(static b => (byte)b).ToArray();
    private static readonly byte[] WordB = Enumerable.Range(0xe0, 32).Select(static b => (byte)b).ToArray();

    [ThreadStatic] private static int _fallbacks;
    [ThreadStatic] private static bool _captured;
    [ThreadStatic] private static ulong _capturedGas;
    [ThreadStatic] private static nint _capturedPc;
    [ThreadStatic] private static nint _capturedOpCodeCount;

    private static readonly unsafe delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] CaptureTable = CreateCaptureTable();

    /// <summary>The dispatch tables a run can enter.</summary>
    public enum Table
    {
        /// <summary>The untraced table, with its fast paths.</summary>
        NoTrace,
        /// <summary>The untraced cancelable table, with its fast paths.</summary>
        NoTraceCancelable,
        /// <summary>An untraced table built without fast paths: every handler plain.</summary>
        PlainNoTrace,
        /// <summary>An untraced cancelable table built without fast paths.</summary>
        PlainNoTraceCancelable,
        /// <summary>The traced table, which has no fast paths.</summary>
        Traced,
    }

    /// <summary>The frame memory a run starts on.</summary>
    public enum Setup
    {
        /// <summary>A new frame's: zeroed inline memory, all of it initialized.</summary>
        Fresh,
        /// <summary>As <see cref="Fresh"/>, with its first word already active.</summary>
        ActiveWord,
        /// <summary>A reused frame's: inline memory full of stale bytes, none of it initialized.</summary>
        DirtyInline,
        /// <summary>As <see cref="DirtyInline"/>, and the pooled array memory spills into holds stale bytes too.</summary>
        DirtyArray,
        /// <summary>As <see cref="DirtyArray"/>, with 4096 bytes already active and none of them initialized.</summary>
        GrownDirtyArray,
    }

    private static readonly Table[] Tables = Enum.GetValues<Table>();

    private readonly record struct Outcome(
        EvmExceptionType Exception, ulong GasLeft, nint Pc, nint Head, string Stack, string Memory, ulong MemorySize, nint OpCodeCount,
        EthereumGasPolicy Policy);

    private static IEnumerable<TestCaseData> Cases()
    {
        byte[] twoWords = [PUSH32, .. WordA, PUSH1, 0, MSTORE, PUSH32, .. WordB, PUSH1, 32, MSTORE];
        yield return Case("MSTORE at maximum offset with an active word", Setup.ActiveWord,
            [PUSH1, 1, PUSH8, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, MSTORE, STOP]);

        foreach (Setup setup in Enum.GetValues<Setup>())
        {
            // Two words active: loads at the active size less 32, less 31 and at it, and at the initialized size less 1 and plus 1.
            foreach (byte offset in (byte[])[31, 32, 33, 64])
                yield return Case($"MLOAD at {offset} of 64 active bytes", setup, [.. twoWords, PUSH1, offset, MLOAD, PUSH1, 0, MSTORE, STOP]);

            // Past the initialized prefix the chunked zeroing of the slow path leaves: 256 bytes of inline memory.
            foreach (ushort offset in (ushort[])[1, 224, 225, 992])
                yield return Case($"MLOAD at {offset} after a store at 0", setup, [PUSH32, .. WordA, PUSH1, 0, MSTORE, .. Push2(offset), MLOAD, PUSH1, 0, MSTORE, MSIZE, STOP]);

            yield return Case("MLOAD of a gap and a store boundary after expansion", setup,
                [PUSH1, 96, MLOAD, PUSH32, .. WordA, PUSH1, 64, MSTORE, PUSH0, MLOAD, PUSH1, 95, MLOAD, STOP]);

            // The end of the inline memory and the spill into a pooled array.
            foreach (ushort offset in (ushort[])[960, 992, 993, 1000, 1024, 1056])
            {
                yield return Case($"MSTORE and MLOAD at {offset}", setup,
                    [PUSH32, .. WordA, .. Push2(offset), MSTORE, .. Push2(offset), MLOAD, PUSH1, 0, MSTORE, .. Push2((ushort)(offset - 1)), MLOAD, MSIZE, STOP]);
                yield return Case($"MLOAD at {offset} of grown memory", setup, [.. Push2(offset), MLOAD, .. Push2(offset), MLOAD, MSIZE, STOP]);
            }

            // Memory growing a word at a time, through the inline memory, past it and past the first array.
            yield return Case("MSTORE growing memory a word at a time", setup, [.. Repeated(70, MSIZE, MSIZE, MSTORE), MSIZE, STOP]);
            yield return Case("MSTORE growing memory a word at a time then loading it", setup,
                [.. Repeated(40, MSIZE, MSIZE, MSTORE), .. Enumerable.Range(0, 40).SelectMany(static k => (byte[])[.. Push2((ushort)(k * 32 + 1)), MLOAD, POP]), STOP]);

            // A store that starts inside the initialized memory extends it; one that starts past it leaves a gap to clear.
            yield return Case("MSTORE overlapping the end of the initialized memory", setup,
                [PUSH32, .. WordA, PUSH1, 0, MSTORE, PUSH32, .. WordB, PUSH1, 16, MSTORE, PUSH1, 16, MLOAD, MSIZE, STOP]);
            yield return Case("MSTORE overwriting an unaligned active word", setup,
                [.. twoWords, PUSH32, .. WordA, PUSH1, 1, MSTORE, PUSH1, 0, MLOAD, PUSH1, 32, MLOAD, STOP]);
            yield return Case("MSTORE leaving a gap", setup, [PUSH32, .. WordA, PUSH1, 0x80, MSTORE, PUSH1, 0x40, MLOAD, PUSH1, 0x60, MLOAD, MSIZE, STOP]);
            yield return Case("MSTORE8 then MLOAD across it", setup, [PUSH1, 0xa5, PUSH1, 40, MSTORE8, PUSH1, 9, MLOAD, PUSH1, 40, MLOAD, MSIZE, STOP]);
            yield return Case("MSTORE8 inside active memory", setup, [.. twoWords, PUSH1, 0xab, PUSH1, 0, MSTORE8, PUSH1, 0xcd, PUSH1, 31, MSTORE8, PUSH1, 0xef, PUSH1, 63, MSTORE8, PUSH1, 0, MLOAD, PUSH1, 32, MLOAD, STOP]);

            yield return Case("KECCAK256 of unaligned and repeated words", setup,
                [.. twoWords, PUSH1, 32, PUSH1, 1, KECCAK256, .. Repeated(2, PUSH1, 64, PUSH1, 0, KECCAK256), STOP]);
            yield return Case("KECCAK256 across the end of active memory", setup,
                [.. twoWords, PUSH1, 64, PUSH1, 1, KECCAK256, MSIZE, STOP]);

            // MCOPY inside active memory, overlapping either way, up to and past its end, and longer than the fast path takes.
            yield return Case("MCOPY of 2 KiB", setup, [.. Push2(4096), MLOAD, .. Push2(2048), PUSH1, 0, .. Push2(2048), MCOPY, PUSH1, 0, MLOAD, MSIZE, STOP]);
            yield return Case("MCOPY of 1 KiB", setup, [PUSH32, .. WordA, .. Push2(1000), MSTORE, .. Push2(4096), MLOAD, .. Push2(1024), PUSH1, 0, .. Push2(1024), MCOPY, .. Push2(2024), MLOAD, MSIZE, STOP]);
            yield return Case("MCOPY overlapping forward", setup, [.. twoWords, PUSH1, 32, PUSH1, 0, PUSH1, 7, MCOPY, PUSH1, 0, MLOAD, PUSH1, 32, MLOAD, MSIZE, STOP]);
            yield return Case("MCOPY overlapping backward", setup, [.. twoWords, PUSH1, 20, PUSH1, 9, PUSH1, 0, MCOPY, PUSH1, 0, MLOAD, PUSH1, 32, MLOAD, MSIZE, STOP]);
            yield return Case("MCOPY ending at the end of active memory", setup, [.. twoWords, PUSH1, 32, PUSH1, 32, PUSH1, 0, MCOPY, PUSH1, 0, MLOAD, MSIZE, STOP]);
            yield return Case("MCOPY writing past active memory", setup, [.. twoWords, PUSH1, 32, PUSH1, 0, PUSH1, 48, MCOPY, PUSH1, 32, MLOAD, PUSH1, 64, MLOAD, MSIZE, STOP]);
            yield return Case("MCOPY reaching past active memory", setup, [.. twoWords, PUSH1, 32, PUSH1, 48, PUSH1, 0, MCOPY, PUSH1, 0, MLOAD, MSIZE, STOP]);
            yield return Case("MCOPY of nothing and of two words", setup, [.. twoWords, PUSH1, 0, PUSH1, 1, PUSH1, 2, MCOPY, PUSH1, 64, PUSH1, 0, PUSH1, 0, MCOPY, MSIZE, STOP]);

            // Offsets that only run out of gas: the largest addressable word, 2^32 and past it, and high limbs.
            yield return Case("MLOAD at 2^31 - 32", setup, [PUSH4, 0x7f, 0xff, 0xff, 0xe0, MLOAD, STOP]);
            yield return Case("MSTORE at 2^31 - 32", setup, [PUSH1, 1, PUSH4, 0x7f, 0xff, 0xff, 0xe0, MSTORE, STOP]);
            yield return Case("MLOAD at 2^32 - 32", setup, [PUSH4, 0xff, 0xff, 0xff, 0xe0, MLOAD, STOP]);
            yield return Case("MLOAD at 2^32", setup, [PUSH5, 1, 0, 0, 0, 0, MLOAD, STOP]);
            yield return Case("MSTORE at 2^32", setup, [PUSH1, 1, PUSH5, 1, 0, 0, 0, 0, MSTORE, STOP]);
            yield return Case("MSTORE8 at 2^32", setup, [PUSH1, 1, PUSH5, 1, 0, 0, 0, 0, MSTORE8, STOP]);
            yield return Case("MLOAD with a high limb", setup, [PUSH32, 1, .. new byte[31], MLOAD, STOP]);
            yield return Case("MSTORE with a high limb", setup, [PUSH1, 1, PUSH32, 0, 0, 0, 0, 0, 0, 0, 1, .. new byte[24], MSTORE, STOP]);
            yield return Case("MSTORE8 with a high limb", setup, [PUSH1, 1, PUSH32, 0, 0, 0, 0, 0, 0, 0, 1, .. new byte[24], MSTORE8, STOP]);
            yield return Case("MLOAD of active memory with a high limb", setup, [.. twoWords, PUSH32, 0, 0, 0, 0, 0, 0, 1, .. new byte[25], MLOAD, STOP]);

            // Stack depths short of an operand.
            yield return Case("MLOAD on an empty stack", setup, [MLOAD]);
            yield return Case("MSTORE on an empty stack", setup, [MSTORE]);
            yield return Case("MSTORE with one operand", setup, [.. twoWords, PUSH1, 0, MSTORE]);
            yield return Case("MSTORE8 on an empty stack", setup, [MSTORE8]);
            yield return Case("MSTORE8 with one operand", setup, [.. twoWords, PUSH1, 0, MSTORE8]);
            yield return Case("MLOAD at the end of the code", setup, [.. twoWords, PUSH1, 0, MLOAD]);
        }

        yield return Case("CALLDATACOPY from empty input", Setup.ActiveWord, [PUSH1, 32, PUSH0, PUSH0, CALLDATACOPY, STOP]);
        yield return Case("CALLDATACOPY with two operands", Setup.ActiveWord, [PUSH0, PUSH0, CALLDATACOPY]);
        yield return Case("CODECOPY unaligned word", Setup.Fresh, [.. twoWords, PUSH1, 32, PUSH1, 1, PUSH1, 1, CODECOPY, STOP]);
        foreach (byte source in (byte[])[7, 8, 38, 39, 255])
            yield return Case($"CODECOPY source {source} of 39 bytes", Setup.ActiveWord, [PUSH1, 32, PUSH1, source, PUSH0, CODECOPY, STOP, .. WordA]);
        yield return Case("CODECOPY high source limb", Setup.ActiveWord, [PUSH1, 32, PUSH32, 1, .. new byte[31], PUSH0, CODECOPY, STOP]);
        yield return Case("CODECOPY high destination bits", Setup.ActiveWord, [PUSH1, 32, PUSH0, PUSH5, 1, 0, 0, 0, 0, CODECOPY, STOP, .. WordA]);
        yield return Case("CODECOPY high length limb", Setup.ActiveWord, [PUSH32, 1, .. new byte[30], 32, PUSH0, PUSH0, CODECOPY, STOP]);
        yield return Case("CODECOPY with two operands", Setup.ActiveWord, [PUSH0, PUSH0, CODECOPY]);
        yield return Case("RETURNDATACOPY from empty output", Setup.ActiveWord, [PUSH1, 32, PUSH0, PUSH0, RETURNDATACOPY, STOP]);

        yield return Case("MSTORE clearing the initial two words", Setup.DirtyInline,
            [PUSH1, 0x80, PUSH1, 0x40, MSTORE, PUSH0, MLOAD, PUSH1, 32, MLOAD, MSIZE, STOP]);
        yield return Case("MSTORE preserving the first word before a gap", Setup.DirtyInline,
            [PUSH32, .. WordA, PUSH0, MSTORE, PUSH1, 0x80, PUSH1, 0x40, MSTORE, STOP]);
        foreach (byte offset in (byte[])[2, 33, 34, 65, 66, 255])
            yield return Case($"MSTORE at {offset} after a one-byte prefix", Setup.DirtyInline,
                [PUSH1, 0x42, PUSH0, MSTORE8, PUSH32, .. WordA, PUSH1, offset, MSTORE, MSIZE, STOP]);
        yield return Case("MSTORE clearing an unaligned gap in already active memory", Setup.GrownDirtyArray,
            [PUSH1, 0x42, PUSH0, MSTORE8, PUSH32, .. WordA, PUSH1, 34, MSTORE, MSIZE, STOP]);

        byte[] highCondition = [PUSH32, 0x80, .. new byte[31]];
        yield return Case("JUMP to bit 63", Setup.Fresh, [PUSH1, 63, JUMP, .. new byte[60], JUMPDEST, STOP]);
        // Narrowing the destination or its bitmap word index to uint can alias the marker at byte 34.
        foreach (int bit in (int[])[32, 38, 63])
        {
            UInt256 destination = (1UL << bit) | 34UL;
            yield return Case($"JUMP rejects a {bit + 1}-bit destination", Setup.Fresh, [PUSH32, .. destination.ToBigEndian(), JUMP, JUMPDEST]);
        }
        yield return Case("JUMPI with only bit 255 set", Setup.Fresh, [.. highCondition, PUSH1, 37, JUMPI, STOP, JUMPDEST]);
        yield return Case("Taken JUMPI rejects a destination at 2^32 + 9", Setup.Fresh, [PUSH1, 1, PUSH5, 1, 0, 0, 0, 9, JUMPI, JUMPDEST]);
        yield return Case("JUMPI ignores a wide destination", Setup.Fresh, [PUSH0, PUSH32, .. WordA, JUMPI, STOP]);
        yield return Case("PUSH2 JUMP to bit 64", Setup.Fresh, [PUSH2, 0, 64, JUMP, .. new byte[60], JUMPDEST, STOP]);
        yield return Case("PUSH2 JUMPI with only bit 255 set", Setup.Fresh, [.. highCondition, PUSH2, 0, 38, JUMPI, STOP, JUMPDEST]);
        yield return Case("PUSH2 JUMPI ignores an invalid target", Setup.Fresh, [PUSH1, 42, PUSH0, PUSH2, 0xff, 0xff, JUMPI, STOP]);
        yield return Case("PUSH2 JUMPI without a condition", Setup.Fresh, [PUSH2, 0, 4, JUMPI, JUMPDEST]);

        byte[] miss = [DUP1, PUSH4, 0, 0, 0, 1, (byte)Instruction.EQ, PUSH2, 0xff, 0xff, JUMPI];
        yield return Case("Four untaken selector arms", Setup.Fresh, [PUSH0, .. Repeated(4, miss), STOP]);
        yield return Case("Selector chain interrupted by STOP", Setup.Fresh, [PUSH0, .. miss, .. miss, STOP, .. miss[1..], .. miss, STOP]);
        yield return Case("Selector match at the end of a three-arm batch", Setup.Fresh,
            [PUSH0, .. miss, .. miss, .. miss, DUP1, PUSH4, 0, 0, 0, 0, (byte)Instruction.EQ, PUSH2, 0, 46, JUMPI, STOP, JUMPDEST, GAS, STOP]);
        foreach (ushort target in (ushort[])[1, 64, ushort.MaxValue])
            yield return Case($"Selector after a missed batch rejects target {target}", Setup.Fresh,
                [PUSH1, JUMPDEST, .. Repeated(4, miss), DUP1, PUSH4, 0, 0, 0, JUMPDEST, (byte)Instruction.EQ, .. Push2(target), JUMPI, STOP]);

        foreach (byte op in (byte[])[MUL, DIV, MOD])
        {
            yield return Case($"Narrow {(Instruction)op}", Setup.Fresh, [PUSH1, 7, PUSH1, 23, op, GAS]);
            yield return Case($"Wide {(Instruction)op}", Setup.Fresh, [PUSH1, 7, .. highCondition, op, GAS]);
            yield return Case($"{(Instruction)op} with one operand", Setup.Fresh, [PUSH0, op]);
        }
        yield return Case("Narrow MUL followed by ADD", Setup.Fresh, [PUSH1, 7, PUSH1, 8, PUSH1, 9, MUL, ADD, GAS]);

        const int full = EvmStack.MaxStackSize - 1;
        foreach (byte jump in (byte[])[JUMP, JUMPI])
            yield return Case($"PUSH2 {(Instruction)jump} on a full stack", Setup.Fresh, [.. Repeated(full, PUSH0), .. Push2(full + 4), jump, JUMPDEST]);
    }

    [TestCaseSource(nameof(Cases))]
    public void Fast_tables_match_the_plain_handlers_on_every_amount_of_gas(byte[] code, Setup setup)
    {
        using Harness harness = new();
        Outcome ample = harness.Run(code, AmpleGas, Table.PlainNoTrace, setup);
        ulong gasUsed = IsFault(ample.Exception) ? 0 : AmpleGas - ample.GasLeft;
        List<string> mismatches = [];
        harness.Compare(code, AmpleGas, setup, [], mismatches);
        for (ulong gas = 0; gas <= gasUsed && mismatches.Count < 5; gas++)
            harness.Compare(code, gas, setup, [], mismatches);

        Assert.That(mismatches, Is.Empty);
    }

    [Test]
    public void Retained_return_source_requires_the_same_backing_and_offset()
    {
        ReturnDataScratch scratch = new();
        byte[] output = scratch.Stage([.. WordA, .. WordB], allowReuse: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scratch.GetRetainedSource(output.AsMemory(0, 32)), Is.SameAs(output));
            Assert.That(scratch.GetRetainedSource(output.AsMemory(1, 32)), Is.Null);
            Assert.That(scratch.GetRetainedSource(output[..32]), Is.Null);
        }
    }

    [Test]
    public void Return_data_copy_respects_the_logical_output_slice(
        [Values(0, 1, 31, 32, 33, 129, EvmPooledMemory.InlineCapacity - 1, EvmPooledMemory.InlineCapacity)] int length,
        [Values] bool useMemoryManager)
    {
        byte[] data = Enumerable.Range(1, EvmPooledMemory.InlineCapacity + 1).Select(static i => (byte)i).ToArray();
        using Harness harness = new();
        harness.SetReturnDataSlice(data, useMemoryManager);
        int source = data.Length - 1 - length;
        byte[] code = Copy(source);
        Outcome plain = harness.Run(code, AmpleGas, Table.PlainNoTrace, Setup.ActiveWord);
        ulong gas = AmpleGas - plain.GasLeft;
        byte[] expected = new byte[(int)plain.MemorySize];
        data.AsSpan(data.Length - length).CopyTo(expected.AsSpan(1));

        Outcome actual = harness.Run(code, gas, Table.NoTrace, Setup.ActiveWord, countFallbacks: true);
        int fallbacks = _fallbacks;
        List<string> mismatches = [];
        harness.Compare(code, gas, Setup.ActiveWord, [], mismatches);
        harness.Compare(code, gas - 1, Setup.ActiveWord, [], mismatches);
        Outcome pastEnd = harness.Run(Copy(source + 1), gas, Table.NoTrace, Setup.ActiveWord);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fallbacks, Is.EqualTo(length + 1 > EvmPooledMemory.InlineCapacity ? 1 : 0));
            Assert.That(actual.Exception, Is.EqualTo(EvmExceptionType.Stop));
            Assert.That(actual.GasLeft, Is.Zero);
            Assert.That(actual.Memory, Is.EqualTo(Convert.ToHexString(expected)));
            Assert.That(pastEnd.Exception, Is.EqualTo(EvmExceptionType.AccessViolation));
            Assert.That(mismatches, Is.Empty);
        }

        byte[] Copy(int offset) => [.. Push2((ushort)length), .. Push2((ushort)offset), PUSH1, 1, RETURNDATACOPY, STOP];
    }

    private static IEnumerable<TestCaseData> FallbackCases()
    {
        byte[] twoWords = [PUSH32, .. WordA, PUSH1, 0, MSTORE, PUSH32, .. WordB, PUSH1, 32, MSTORE];
        byte[] input = [.. WordA, .. WordB, .. WordA, .. WordB, 1];
        byte[] callDataCopy = [PUSH1, 68, PUSH1, 61, PUSH0, CALLDATACOPY];
        yield return Fallbacks("CALLDATACOPY to the exact input boundary", Setup.DirtyInline, callDataCopy, 0, 3 + 3 + 2 + 12 + 9, input);
        yield return Fallbacks("CALLDATACOPY short of expansion gas", Setup.DirtyInline, callDataCopy, 1, 3 + 3 + 2 + 12 + 8, input);
        yield return Fallbacks("CALLDATACOPY reaches the first quadratic memory charge", Setup.Fresh,
            [PUSH1, 129, PUSH0, .. Push2(576), CALLDATACOPY], 0, 3 + 2 + 3 + 18 + 70, input);
        yield return Fallbacks("CALLDATACOPY requiring padding", Setup.DirtyInline, [PUSH1, 68, PUSH1, 62, PUSH0, CALLDATACOPY], 1, input: input);
        yield return Fallbacks("CALLDATACOPY leaving a gap", Setup.DirtyInline, [PUSH1, 68, PUSH0, PUSH1, 1, CALLDATACOPY], 1, input: input);
        yield return Fallbacks("CALLDATACOPY growing the backing", Setup.Fresh, [PUSH1, 129, PUSH0, .. Push2(896), CALLDATACOPY], 1, input: input);
        yield return Fallbacks("CALLDATACOPY after initial MSTORE", Setup.DirtyInline,
            [PUSH1, 0x80, PUSH1, 0x40, MSTORE, PUSH1, 129, PUSH0, PUSH1, 96, CALLDATACOPY], 0, input: input);
        yield return Fallbacks("CALLDATACOPY of zero bytes", Setup.ActiveWord, [PUSH0, PUSH0, PUSH0, CALLDATACOPY], 1, input: input);
        yield return Fallbacks("CALLDATACOPY at 2^32", Setup.ActiveWord, [PUSH1, 1, PUSH0, PUSH5, 1, 0, 0, 0, 0, CALLDATACOPY], 1, input: input);
        yield return Fallbacks("CALLDATACOPY with high source limb", Setup.ActiveWord, [PUSH1, 1, PUSH32, 1, .. new byte[31], PUSH0, CALLDATACOPY], 1, input: input);
        yield return Fallbacks("CALLDATACOPY with high length limb", Setup.ActiveWord, [PUSH32, 1, .. new byte[30], 1, PUSH0, PUSH0, CALLDATACOPY], 1, input: input);

        byte[] copy = [PUSH1, 32, PUSH1, 7, PUSH0, CODECOPY, STOP, .. WordA];
        yield return Fallbacks("CODECOPY to the exact code boundary", Setup.ActiveWord, copy, 0, gas: 3 + 3 + 2 + 6);
        yield return Fallbacks("CODECOPY short of gas", Setup.ActiveWord, copy, 1, gas: 3 + 3 + 2 + 5);
        yield return Fallbacks("CODECOPY into uninitialized memory", Setup.GrownDirtyArray, copy, 1);
        foreach (byte source in (byte[])[8, 38, 39, 255])
            yield return Fallbacks($"CODECOPY padding from offset {source}", Setup.ActiveWord,
                [PUSH1, 32, PUSH1, source, PUSH0, CODECOPY, STOP, .. WordA], 0);
        yield return Fallbacks("CODECOPY with a wide length ending in 32", Setup.ActiveWord, [PUSH32, 1, .. new byte[30], 32, PUSH0, PUSH0, CODECOPY], 1);
        yield return Fallbacks("RETURNDATACOPY past the current output", Setup.ActiveWord, [PUSH1, 32, PUSH0, PUSH0, RETURNDATACOPY], 1);
        byte[] wide = [PUSH32, 0x80, .. new byte[31]];
        yield return Fallbacks("Empty RETURNDATACOPY ignores a wide destination", Setup.Fresh, [PUSH0, PUSH0, .. wide, RETURNDATACOPY], 0, gas: 2 + 2 + 3 + 3);
        yield return Fallbacks("Empty RETURNDATACOPY checks a wide source", Setup.Fresh, [PUSH0, .. wide, PUSH0, RETURNDATACOPY], 1);
        yield return Fallbacks("RETURNDATACOPY length with only bit 255 set", Setup.Fresh, [.. wide, PUSH0, PUSH0, RETURNDATACOPY], 1);

        foreach (byte length in (byte[])[32, 64])
        {
            byte[] hash = [.. twoWords, PUSH1, length, PUSH1, 0, KECCAK256];
            ulong gas = 2 * 12 + 3 + 3 + (length == 32 ? 36UL : 42UL);
            yield return Fallbacks($"KECCAK256 of {length} bytes", Setup.Fresh, hash, 0, gas);
            yield return Fallbacks($"KECCAK256 of {length} bytes short of gas", Setup.Fresh, hash, 1, gas - 1);
        }
        yield return Fallbacks("KECCAK256 past initialized memory", Setup.GrownDirtyArray, [PUSH1, 32, PUSH0, KECCAK256], 1);
        yield return Fallbacks("KECCAK256 past active memory", Setup.ActiveWord, [PUSH1, 64, PUSH0, KECCAK256], 1);
        yield return Fallbacks("KECCAK256 of 0 bytes", Setup.Fresh, [.. twoWords, PUSH1, 0, PUSH0, KECCAK256], 0);
        foreach (byte length in (byte[])[31, 33, 63, 65, 96])
            yield return Fallbacks($"KECCAK256 of {length} bytes", Setup.Fresh, [.. twoWords, PUSH1, length, PUSH0, KECCAK256], 1);
        yield return Fallbacks("KECCAK256 of nothing at a wide offset", Setup.ActiveWord, [PUSH0, PUSH32, .. WordA, KECCAK256], 0);
        yield return Fallbacks("KECCAK256 of nothing short of gas", Setup.ActiveWord, [PUSH0, PUSH32, .. WordA, KECCAK256], 1, gas: 2 + 3 + 29);
        yield return Fallbacks("KECCAK256 at 2^32", Setup.ActiveWord, [PUSH1, 32, PUSH5, 1, 0, 0, 0, 0, KECCAK256], 1);
        yield return Fallbacks("KECCAK256 with a wide offset", Setup.ActiveWord, [PUSH1, 32, PUSH32, 1, .. new byte[31], KECCAK256], 1);
        yield return Fallbacks("KECCAK256 with a wide length", Setup.ActiveWord, [PUSH32, 1, .. new byte[30], 32, PUSH0, KECCAK256], 1);
        yield return Fallbacks("KECCAK256 with one operand", Setup.ActiveWord, [PUSH0, KECCAK256], 1);

        // The two stores grow fresh memory within its initialized inline tier.
        yield return Fallbacks("Stores growing fresh memory", Setup.Fresh, twoWords, 0);
        // A reused frame initializes nothing, so the first store at 0 extends the initialized prefix without a gap.
        yield return Fallbacks("Stores growing reused memory", Setup.DirtyInline, twoWords, 0);
        yield return Fallbacks("MLOAD of the last active word", Setup.DirtyInline, [.. twoWords, PUSH1, 32, MLOAD], 0);
        yield return Fallbacks("MLOAD reaching past the active size", Setup.Fresh, [.. twoWords, PUSH1, 33, MLOAD], 0);
        yield return Fallbacks("MLOAD crossing into dirty memory on expansion", Setup.DirtyInline, [.. twoWords, PUSH1, 63, MLOAD], 1);
        yield return Fallbacks("MLOAD reaching past the initialized size", Setup.GrownDirtyArray, [.. twoWords, PUSH1, 33, MLOAD], 1);
        yield return Fallbacks("MLOAD inside the chunk the slow path zeroed", Setup.GrownDirtyArray, [.. twoWords, PUSH1, 33, MLOAD, PUSH1, 224, MLOAD], 1);
        yield return Fallbacks("Repeated MLOAD of an untouched inline word", Setup.DirtyInline, Repeated(2, PUSH1, 64, MLOAD), 1);
        yield return Fallbacks("MLOAD spilling then reading an untouched pooled word twice", Setup.DirtyArray,
            [.. Push2(1024), MLOAD, .. Push2(2048), MLOAD, .. Push2(2048), MLOAD], 2);
        byte[] expandingLoad = [.. Push2(704), MLOAD];
        yield return Fallbacks("MLOAD at the first quadratic charge", Setup.DirtyInline, expandingLoad, 0, gas: 3 + 3 + 70);
        yield return Fallbacks("MLOAD short of expansion gas", Setup.DirtyInline, expandingLoad, 1, gas: 3 + 3 + 69);
        yield return Fallbacks("MLOAD at 2^32", Setup.Fresh, [.. twoWords, PUSH5, 1, 0, 0, 0, 0, MLOAD], 1);
        yield return Fallbacks("MLOAD short of gas", Setup.Fresh, [PUSH1, 0, MLOAD], 1, gas: 5);
        byte[] initialStore = [PUSH1, 0x80, PUSH1, 0x40, MSTORE];
        yield return Fallbacks("Initial MSTORE at 64 in reused memory", Setup.DirtyInline, initialStore, 0, gas: 3 + 3 + 3 + 9);
        yield return Fallbacks("Initial MSTORE at 64 short of gas", Setup.DirtyInline, initialStore, 1, gas: 3 + 3 + 3 + 8);
        yield return Fallbacks("MSTORE clearing an eight-word gap", Setup.DirtyInline, [PUSH1, 1, PUSH2, 1, 0, MSTORE], 0);
        yield return Fallbacks("MSTORE beyond an eight-word gap", Setup.DirtyInline, [PUSH1, 1, PUSH2, 1, 1, MSTORE], 1);
        yield return Fallbacks("MSTORE leaving a gap in fresh memory", Setup.Fresh, [PUSH1, 1, PUSH1, 0x80, MSTORE], 0);
        yield return Fallbacks("MSTORE of the last inline word", Setup.Fresh, [PUSH1, 1, PUSH2, 0x03, 0xe0, MSTORE], 0);
        yield return Fallbacks("MSTORE past the inline memory", Setup.Fresh, [PUSH1, 1, PUSH2, 0x03, 0xe1, MSTORE], 1);
        yield return Fallbacks("MSTORE growing memory a word at a time", Setup.DirtyInline, Repeated(40, MSIZE, MSIZE, MSTORE), 1);
        byte[] crossBoundary = [PUSH0, .. Push2(672), MSTORE, PUSH0, .. Push2(673), MSTORE];
        // Rounding each endpoint costs four gas for word 23. Rounding the difference would charge three.
        yield return Fallbacks("MSTORE crossing into word 23", Setup.Fresh, crossBoundary, 0, gas: 2 * (2 + 3 + 3) + 66 + 4);
        yield return Fallbacks("MSTORE short of the first quadratic charge", Setup.Fresh, crossBoundary, 1, gas: 2 * (2 + 3 + 3) + 66 + 3);
        yield return Fallbacks("MSTORE short of expansion gas", Setup.Fresh, [PUSH1, 1, PUSH1, 0, MSTORE], 1, gas: 3 + 3 + 3 + 2);
        yield return Fallbacks("MSTORE overwriting an unaligned active word", Setup.DirtyInline,
            [.. twoWords, PUSH32, .. WordA, PUSH1, 1, MSTORE], 0, gas: 33);
        yield return Fallbacks("MSTORE overwriting an unaligned active word short of base gas", Setup.DirtyInline,
            [.. twoWords, PUSH32, .. WordA, PUSH1, 1, MSTORE], 1, gas: 32);
        yield return Fallbacks("MSTORE with one operand", Setup.Fresh, [PUSH1, 0, MSTORE], 1);
        yield return Fallbacks("MSTORE8 inside active initialized memory", Setup.DirtyInline, [.. twoWords, PUSH1, 0xaa, PUSH1, 63, MSTORE8], 0);
        yield return Fallbacks("MSTORE8 past the active size", Setup.Fresh, [.. twoWords, PUSH1, 0xaa, PUSH1, 64, MSTORE8], 1);
        yield return Fallbacks("MSTORE8 past the initialized size", Setup.GrownDirtyArray, [.. twoWords, PUSH1, 0xaa, PUSH1, 64, MSTORE8], 1);
        yield return Fallbacks("MSTORE8 at 2^32", Setup.Fresh, [.. twoWords, PUSH1, 1, PUSH5, 1, 0, 0, 0, 0, MSTORE8], 1);
        yield return Fallbacks("MSTORE8 short of gas", Setup.ActiveWord, [PUSH1, 1, PUSH1, 0, MSTORE8], 1, gas: 3 + 3 + 2);
        yield return Fallbacks("MSTORE8 with one operand", Setup.Fresh, [PUSH1, 0, MSTORE8], 1);
        yield return Fallbacks("MCOPY inside active initialized memory", Setup.DirtyInline, [.. twoWords, PUSH1, 32, PUSH1, 0, PUSH1, 7, MCOPY], 0);
        // The MLOAD grows memory past its inline tier, so it falls back; the copies differ only in length.
        yield return Fallbacks("MCOPY of 1 KiB", Setup.Fresh, [.. Push2(2048), MLOAD, .. Push2(1024), PUSH1, 0, PUSH1, 0, MCOPY], 1);
        yield return Fallbacks("MCOPY of 1025 bytes", Setup.Fresh, [.. Push2(2048), MLOAD, .. Push2(1025), PUSH1, 0, PUSH1, 0, MCOPY], 2);
        yield return Fallbacks("MCOPY of nothing", Setup.Fresh, [.. twoWords, PUSH1, 0, PUSH1, 0, PUSH1, 0, MCOPY], 0);
        byte[] emptyCopy = [PUSH1, 0, PUSH32, .. WordA, PUSH32, .. WordB, MCOPY];
        yield return Fallbacks("Empty MCOPY ignores wide offsets", Setup.Fresh, emptyCopy, 0, gas: 3 + 3 + 3 + 3);
        yield return Fallbacks("Empty MCOPY short of gas", Setup.Fresh, emptyCopy, 1, gas: 3 + 3 + 3 + 2);
        yield return Fallbacks("MCOPY length with only bit 255 set", Setup.Fresh, [PUSH32, 0x80, .. new byte[31], PUSH0, PUSH0, MCOPY], 1);
        yield return Fallbacks("MCOPY reading past the active size", Setup.Fresh, [.. twoWords, PUSH1, 32, PUSH1, 48, PUSH1, 0, MCOPY], 1);
        yield return Fallbacks("MCOPY writing past the active size", Setup.Fresh, [.. twoWords, PUSH1, 32, PUSH1, 0, PUSH1, 48, MCOPY], 1);
        yield return Fallbacks("MCOPY past the initialized size", Setup.GrownDirtyArray, [.. twoWords, PUSH1, 32, PUSH1, 0, PUSH1, 64, MCOPY], 1);
        yield return Fallbacks("MCOPY short of gas", Setup.ActiveWord, [PUSH1, 32, PUSH1, 0, PUSH1, 0, MCOPY], 1, gas: 3 + 3 + 3 + 5);
        yield return Fallbacks("MCOPY with two operands", Setup.Fresh, [PUSH1, 0, PUSH1, 0, MCOPY], 1);
    }

    /// <summary>Pins which cases the production fast paths finish themselves, by observing entries into the plain handlers.</summary>
    [TestCaseSource(nameof(FallbackCases))]
    public void Fast_paths_fall_back_only_outside_their_common_case(byte[] code, Setup setup, int fallbacks, ulong gas, byte[]? input)
    {
        using Harness harness = new();
        Outcome plain = harness.Run(code, gas, Table.PlainNoTrace, setup, input);
        Outcome fast = harness.Run(code, gas, Table.NoTrace, setup, input);
        Outcome counted = harness.Run(code, gas, Table.NoTrace, setup, input, countFallbacks: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_fallbacks, Is.EqualTo(fallbacks));
            Assert.That(fast, Is.EqualTo(plain));
            Assert.That(counted, Is.EqualTo(plain));
        }
    }

    private delegate bool TryExecuteFastProbe(ref EvmStack stack, ref EthereumGasPolicy gas, ref DispatchState state);

    private static readonly TryExecuteFastProbe CallDataLoadFastProbe = CreateCallDataLoadFastProbe();

    private static TryExecuteFastProbe CreateCallDataLoadFastProbe()
    {
        Type opcodeType = typeof(VirtualMachine<EthereumGasPolicy>)
            .GetNestedType("CallDataLoadOpcode`2", BindingFlags.NonPublic)!
            .MakeGenericType(typeof(EthereumGasPolicy), typeof(OffFlag), typeof(OnFlag));
        MethodInfo method = opcodeType.GetMethod("TryExecuteFast", BindingFlags.Public | BindingFlags.Static)!;
        return method.CreateDelegate<TryExecuteFastProbe>();
    }

    private static IEnumerable<TestCaseData> CallDataLoadFallbackCases()
    {
        byte[] sixtyEight = Enumerable.Range(1, 68).Select(static b => (byte)b).ToArray();
        yield return new TestCaseData("Whole word at offset 0", WordA, (UInt256?)UInt256.Zero, AmpleGas, true).SetName("{m}(whole word at 0)");
        yield return new TestCaseData("Whole word at offset 4", sixtyEight, (UInt256?)new UInt256(4), AmpleGas, true).SetName("{m}(whole word at 4)");
        yield return new TestCaseData("Whole word at offset 36", sixtyEight, (UInt256?)new UInt256(36), AmpleGas, true).SetName("{m}(whole word at 36)");
        yield return new TestCaseData("Offset equal to length", WordA, (UInt256?)new UInt256(32), AmpleGas, true).SetName("{m}(offset equals length)");
        yield return new TestCaseData("Offset past end", new byte[] { 0xaa, 0xbb }, (UInt256?)new UInt256(5), AmpleGas, true).SetName("{m}(offset past end)");
        yield return new TestCaseData("Offset with high limb", WordA, (UInt256?)new UInt256(0UL, 1UL, 0UL, 0UL), AmpleGas, true).SetName("{m}(offset with high limb)");
        yield return new TestCaseData("Partial word 4-byte selector", new byte[] { 0xde, 0xad, 0xbe, 0xef }, (UInt256?)UInt256.Zero, AmpleGas, false).SetName("{m}(partial 4-byte selector)");
        yield return new TestCaseData("Partial word at tail", WordA, (UInt256?)new UInt256(1), AmpleGas, false).SetName("{m}(partial word at tail)");
        yield return new TestCaseData("Empty stack", WordA, (UInt256?)null, AmpleGas, false).SetName("{m}(empty stack)");
        yield return new TestCaseData("Short of gas", WordA, (UInt256?)UInt256.Zero, (ulong)(GasCostOf.VeryLow - 1), false).SetName("{m}(short of gas)");
    }

    /// <summary>Pins which CALLDATALOAD inputs finish inline in <c>TryExecuteFast</c> versus falling back to the plain handler.</summary>
    [TestCaseSource(nameof(CallDataLoadFallbackCases))]
    public unsafe void CallDataLoad_fast_path_falls_back_only_outside_its_common_case(
        string _, byte[] input, UInt256? offset, ulong gas, bool expectFastHit)
    {
        byte[] stackBytes = GC.AllocateArray<byte>(EvmStack.WordSize * 4, pinned: true);
        int alignment = (int)((nuint)Unsafe.AsPointer(ref stackBytes[0]) & (EvmStack.WordSize - 1));
        int stackStart = alignment == 0 ? 0 : EvmStack.WordSize - alignment;
        CodeInfo codeInfo = new(new byte[] { CALLDATALOAD });
        EvmStack stack = new(0, NullTxTracer.Instance, ref stackBytes[stackStart], codeInfo.ExecutionCodeSpan, codeInfo);
        stack.HoistInputData(input);
        if (offset.HasValue)
        {
            UInt256 value = offset.Value;
            stack.PushUInt256<OffFlag>(in value);
        }

        byte[] stackBefore = stackBytes.ToArray();
        nint headBefore = stack.Head;
        EthereumGasPolicy gasPolicy = EthereumGasPolicy.FromULong(gas);
        DispatchState state = default;

        bool fastHit = CallDataLoadFastProbe(ref stack, ref gasPolicy, ref state);

        byte[] code;
        ulong runGas;
        if (offset.HasValue)
        {
            byte[] offsetBytes = new byte[32];
            offset.Value.ToBigEndian(offsetBytes);
            code = [PUSH32, .. offsetBytes, CALLDATALOAD, STOP];
            runGas = gas + GasCostOf.VeryLow;
        }
        else
        {
            code = [CALLDATALOAD];
            runGas = gas;
        }

        using Harness harness = new();
        Outcome plain = harness.Run(code, runGas, Table.PlainNoTrace, Setup.Fresh, input);
        Outcome fast = harness.Run(code, runGas, Table.NoTrace, Setup.Fresh, input);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fastHit, Is.EqualTo(expectFastHit));
            if (!fastHit)
            {
                Assert.That(stack.Head, Is.EqualTo(headBefore));
                Assert.That(stackBytes, Is.EqualTo(stackBefore));
                Assert.That(gasPolicy.Value, Is.EqualTo(gas));
            }
            Assert.That(fast, Is.EqualTo(plain));
        }
    }

    [Test]
    public unsafe void Dispatch_tables_have_256_entries_and_install_fast_paths()
    {
        using DispatchingVirtualMachine vm = new(ReleaseSpec);
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] noTrace = vm.GetOpcodeHandlers<OffFlag, OffFlag>();
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] noTraceCancelable = vm.GetOpcodeHandlers<OffFlag, OnFlag>();
        // Compare raw generated tables on both sides so precode-stub resolution on cached tables cannot mask a missing fast path.
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] rawNoTrace = VirtualMachine<EthereumGasPolicy>.GenerateOpcodeHandlers<OffFlag, OffFlag>(ReleaseSpec);
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] rawNoTraceCancelable = VirtualMachine<EthereumGasPolicy>.GenerateOpcodeHandlers<OffFlag, OnFlag>(ReleaseSpec);
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] plainNoTrace = VirtualMachine<EthereumGasPolicy>.GeneratePlainOpcodeHandlers<OffFlag>(ReleaseSpec);
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] plainNoTraceCancelable = VirtualMachine<EthereumGasPolicy>.GeneratePlainOpcodeHandlers<OnFlag>(ReleaseSpec);
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] traced = vm.GetOpcodeHandlers<OnFlag, OffFlag>();

        const int expectedTableLength = byte.MaxValue + 1;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(noTrace.Length, Is.EqualTo(expectedTableLength));
            Assert.That(noTraceCancelable.Length, Is.EqualTo(expectedTableLength));
            Assert.That(plainNoTrace.Length, Is.EqualTo(expectedTableLength));
            Assert.That(plainNoTraceCancelable.Length, Is.EqualTo(expectedTableLength));
            Assert.That(traced.Length, Is.EqualTo(expectedTableLength));

            foreach (byte opcode in (byte[])[MLOAD, MSTORE, MSTORE8, MCOPY, CALLDATALOAD, CALLDATACOPY, CODECOPY, RETURNDATACOPY, KECCAK256, JUMP, JUMPI, PUSH2, PUSH4, MUL, DIV, MOD])
            {
                nint cachedNoTraceEntry = (nint)noTrace[opcode];
                nint rawNoTraceEntry = (nint)rawNoTrace[opcode];
                nint resolvedNoTraceEntry = PrecodeStubResolver.ResolveEntry(rawNoTraceEntry);
                nint cachedNoTraceCancelableEntry = (nint)noTraceCancelable[opcode];
                nint rawNoTraceCancelableEntry = (nint)rawNoTraceCancelable[opcode];
                nint resolvedNoTraceCancelableEntry = PrecodeStubResolver.ResolveEntry(rawNoTraceCancelableEntry);

                Assert.That(rawNoTraceEntry, Is.Not.EqualTo((nint)plainNoTrace[opcode]), $"NoTrace fast path for {(Instruction)opcode}");
                Assert.That(rawNoTraceCancelableEntry, Is.Not.EqualTo((nint)plainNoTraceCancelable[opcode]), $"NoTraceCancelable fast path for {(Instruction)opcode}");
                Assert.That(cachedNoTraceEntry, Is.EqualTo(rawNoTraceEntry).Or.EqualTo(resolvedNoTraceEntry), $"Cached NoTrace fast path for {(Instruction)opcode}");
                Assert.That(cachedNoTraceCancelableEntry, Is.EqualTo(rawNoTraceCancelableEntry).Or.EqualTo(resolvedNoTraceCancelableEntry), $"Cached NoTraceCancelable fast path for {(Instruction)opcode}");
            }
        }
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public unsafe void Jump_handlers_stay_plain_with_hooks_or_call_destinations(bool opcodeHooks, bool eip7979)
    {
        Osaka spec = new() { IsEip7979Enabled = eip7979 };
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] table =
            VirtualMachine<EthereumGasPolicy>.GenerateOpcodeHandlers<OffFlag, OffFlag>(spec, opcodeHooks);
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] plain =
            VirtualMachine<EthereumGasPolicy>.GeneratePlainOpcodeHandlers<OffFlag>(spec);

        using (Assert.EnterMultipleScope())
        {
            foreach (byte opcode in (byte[])[JUMP, JUMPI, PUSH2, PUSH4])
                Assert.That((nint)table[opcode], Is.EqualTo((nint)plain[opcode]), ((Instruction)opcode).ToString());
        }
    }

    /// <summary>A stale pooled array must reach memory only once it has been initialized.</summary>
    [Test]
    public void Grown_dirty_array_scenario_spills_into_the_stale_array()
    {
        using Harness harness = new();
        Outcome outcome = harness.Run([PUSH2, 0x04, 0x00, MLOAD, PUSH2, 0x04, 0x20, MLOAD, STOP], AmpleGas, Table.NoTrace, Setup.GrownDirtyArray,
            inspect: static (ref EvmPooledMemory memory) =>
            {
                byte[]? backing = memory.BackingArray;
                Assert.That(backing, Is.Not.Null);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(backing!.Length, Is.EqualTo(Harness.DirtyArrayLength));
                    Assert.That(backing[^1], Is.EqualTo(Harness.StaleByte), "the frame must spill into the stale array the setup pooled");
                }
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.Stop));
            Assert.That(outcome.Stack, Is.EqualTo(new string('0', 2 * 2 * EvmStack.WordSize)));
            Assert.That(outcome.MemorySize, Is.EqualTo(4096UL));
        }
    }

    [Test]
    public void Jump_counts_landed_destination_once_across_tables_and_runs()
    {
        using Harness harness = new();
        byte[] code = [PUSH1, 3, JUMP, JUMPDEST, STOP];

        foreach (Table table in Tables)
        {
            Outcome first = harness.Run(code, AmpleGas, table, Setup.Fresh);
            Outcome second = harness.Run(code, AmpleGas, table, Setup.DirtyInline);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.OpCodeCount, Is.EqualTo((nint)4), $"{table} first run");
                Assert.That(second.OpCodeCount, Is.EqualTo((nint)4), $"{table} second run");
            }
        }
    }

    /// <remarks>
    /// An unfused taken JUMPI charges and counts the landed JUMPDEST itself in the untraced tables, but dispatches it
    /// in the traced one. Two pushes and the JUMPI cost 16 gas, and the JUMPDEST 1 more.
    /// </remarks>
    [TestCase(AmpleGas, EvmExceptionType.Stop, 8, 5, TestName = "Unfused_taken_JumpI_lands_and_stops")]
    [TestCase(16UL, EvmExceptionType.OutOfGas, 7, 4, TestName = "Unfused_taken_JumpI_runs_out_of_gas_on_landed_JumpDest")]
    public void Unfused_taken_jumpi_counts_landed_destination_across_tables(ulong gas, EvmExceptionType exception, int pc, int opCodeCount)
    {
        using Harness harness = new();
        byte[] code = [PUSH1, 1, PUSH1, 6, JUMPI, STOP, JUMPDEST, STOP];

        foreach (Table table in Tables)
        {
            Outcome outcome = harness.Run(code, gas, table, Setup.Fresh);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(outcome.Exception, Is.EqualTo(exception), $"{table} exception");
                Assert.That(outcome.Pc, Is.EqualTo((nint)pc), $"{table} program counter");
                Assert.That(outcome.OpCodeCount, Is.EqualTo((nint)opCodeCount), $"{table} opcode count");
            }
        }
    }

    [Test]
    public void Fast_slow_fast_chain_preserves_state_policy()
    {
        // MLOAD is a host fast path on either side of SSTORE's state-charging slow body.
        byte[] code = [PUSH0, MLOAD, PUSH1, 1, PUSH0, SSTORE, PUSH0, MLOAD, STOP];
        EthereumGasPolicy initial = SentinelPolicy(ulong.MaxValue, outOfGas: false);

        (Outcome fast, Outcome plain) = RunFastAndPlain(code, initial, withWorldState: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fast, Is.EqualTo(plain));
            Assert.That(fast.Exception, Is.EqualTo(EvmExceptionType.Stop));
            Assert.That(fast.Policy.StateReservoir, Is.EqualTo(InitialStateReservoir - GasCostOf.SSetState));
            Assert.That(fast.Policy.StateGasUsed, Is.EqualTo(initial.StateGasUsed + (long)GasCostOf.SSetState));
            Assert.That(fast.Policy.StateGasSpill, Is.EqualTo(initial.StateGasSpill));
            Assert.That(fast.Policy.StateGasSpillRefunded, Is.EqualTo(initial.StateGasSpillRefunded));
            Assert.That(fast.Policy.IndependentStatePool, Is.True);
            Assert.That(fast.Policy.OutOfGas, Is.False);
        }
    }

    [Test]
    public void Fast_dispatch_preserves_full_policy_at_execution_gas_boundaries([Values(0UL, 1UL, ulong.MaxValue)] ulong value)
    {
        byte[] code = [PUSH0, MLOAD, PUSH0, MLOAD, STOP];
        EthereumGasPolicy initial = SentinelPolicy(value, outOfGas: true);

        (Outcome fast, Outcome plain) = RunFastAndPlain(code, initial, withWorldState: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fast, Is.EqualTo(plain));
            Assert.That(fast.Exception, Is.EqualTo(value <= 1 ? EvmExceptionType.OutOfGas : EvmExceptionType.Stop));
            Assert.That(fast.Policy, Is.EqualTo(initial with
            {
                Value = value <= 1 ? 0UL : value - BoundaryGasCost,
                UnspentGasBeforeHalt = value <= 1 ? value : 0UL,
            }));
        }
    }

    [Test]
    public void Push_discards_bytes_from_the_next_instruction([Range(3, 32)] int width)
    {
        byte[] code = [(byte)(PUSH0 + width), .. WordA[..width], PUSH32, .. WordB];
        byte[] expected = [.. WordA.Take(width).Reverse(), .. new byte[EvmStack.WordSize - width], .. WordB.AsEnumerable().Reverse()];

        using Harness harness = new();
        Outcome outcome = harness.Run(code, 2 * GasCostOf.VeryLow, Table.NoTrace, Setup.Fresh);

        Assert.That(outcome.Stack, Is.EqualTo(Convert.ToHexString(expected)));
    }

    [Test]
    public void Truncated_push_zero_pads_missing_immediate_bytes([Range(3, 32)] int width, [Values] bool hasData)
    {
        byte opcode = (byte)(PUSH0 + width);
        byte[] code = hasData ? [opcode, 0xab, 0xcd] : [opcode];
        byte[] expected = new byte[EvmStack.WordSize];
        if (hasData)
        {
            expected[width - 1] = 0xab;
            expected[width - 2] = 0xcd;
        }

        using Harness harness = new();
        Outcome outcome = harness.Run(code, GasCostOf.VeryLow, Table.NoTrace, Setup.Fresh);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(outcome.Stack, Is.EqualTo(Convert.ToHexString(expected)));
            Assert.That(outcome.GasLeft, Is.Zero);
            Assert.That(outcome.OpCodeCount, Is.EqualTo((nint)1));
        }
    }

    [Test]
    public void Fixed_dispatch_stops_at_the_first_unaffordable_opcode()
    {
        using Harness harness = new();
        byte[] code = [PUSH1, 1, PUSH1, 2, ADD, PUSH1, 3, STOP];
        Outcome outcome = harness.Run(code, 10, Table.NoTrace, Setup.Fresh);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.OutOfGas));
            Assert.That(outcome.GasLeft, Is.Zero);
            Assert.That(outcome.Pc, Is.EqualTo((nint)6));
            Assert.That(outcome.OpCodeCount, Is.EqualTo((nint)4));
            Assert.That(outcome.Head, Is.EqualTo((nint)1));
            Assert.That(outcome.Stack, Is.EqualTo("03" + new string('0', EvmStack.WordSize * 2 - 2)));
            Assert.That(outcome.Policy.UnspentGasBeforeHalt, Is.EqualTo(1UL));
        }
    }

    [Test]
    public void Fixed_dispatch_accepts_unsigned_gas_for_checked_body(
        [Values((ulong)long.MaxValue + GasCostOf.VeryLow + 1, ulong.MaxValue)] ulong gas)
    {
        byte[] stack = new byte[2 * EvmStack.WordSize];
        stack[0] = 1;
        stack[EvmStack.WordSize] = 2;
        byte[] code = [ADD, STOP];
        using Harness harness = new();

        Outcome plain = harness.Run(code, gas, Table.PlainNoTrace, Setup.Fresh, stack: stack);
        Outcome fast = harness.Run(code, gas, Table.NoTrace, Setup.Fresh, stack: stack);
        Outcome traced = harness.Run(code, gas, Table.Traced, Setup.Fresh, stack: stack);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fast, Is.EqualTo(plain));
            Assert.That(fast.Exception, Is.EqualTo(EvmExceptionType.Stop));
            Assert.That(fast.GasLeft, Is.EqualTo(gas - GasCostOf.VeryLow));
            Assert.That(fast.Head, Is.EqualTo((nint)1));
            Assert.That(fast.Stack, Is.EqualTo("03" + new string('0', EvmStack.WordSize * 2 - 2)));
            Assert.That(traced.Exception, Is.EqualTo(fast.Exception));
            Assert.That(traced.GasLeft, Is.EqualTo(fast.GasLeft));
            Assert.That(traced.Head, Is.EqualTo(fast.Head));
            Assert.That(traced.Stack, Is.EqualTo(fast.Stack));
        }
    }

    [Test]
    public void Gas_pushes_the_execution_balance_after_its_own_charge([Values(2UL, 3UL, ulong.MaxValue)] ulong gas)
    {
        EthereumGasPolicy initial = SentinelPolicy(gas, outOfGas: false);
        using Harness harness = new(StateGasSpec);
        Outcome outcome = harness.Run([GAS, STOP], initial, Table.NoTrace, Setup.Fresh);
        ulong remaining = gas - GasCostOf.Base;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.Stop));
            Assert.That(outcome.Policy, Is.EqualTo(initial with { Value = remaining }));
            Assert.That(outcome.Head, Is.EqualTo((nint)1));
            Assert.That(new UInt256(Convert.FromHexString(outcome.Stack), isBigEndian: false), Is.EqualTo((UInt256)remaining));
        }
    }

    [TestCase(EvmStack.MaxStackSize - 2, EvmExceptionType.Stop, EvmStack.MaxStackSize - 1, 2)]
    [TestCase(EvmStack.MaxStackSize - 1, EvmExceptionType.StackOverflow, EvmStack.MaxStackSize - 1, 1)]
    public void Fixed_stack_growth_checks_the_strict_upper_boundary(int depth, EvmExceptionType exception, int head, int opCodeCount)
    {
        byte[] stack = new byte[depth * EvmStack.WordSize];
        using Harness harness = new();
        Outcome outcome = harness.Run([PUSH0, STOP], AmpleGas, Table.NoTrace, Setup.Fresh, stack: stack);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Exception, Is.EqualTo(exception));
            Assert.That(outcome.GasLeft, Is.EqualTo(AmpleGas - GasCostOf.Base));
            Assert.That(outcome.Head, Is.EqualTo((nint)head));
            Assert.That(outcome.OpCodeCount, Is.EqualTo((nint)opCodeCount));
        }
    }

    [Test]
    public void State_charge_out_of_gas_preserves_policy_on_terminal_fault()
    {
        // The execution component is affordable, while the independent state pool is not.
        byte[] code = [PUSH1, 1, PUSH0, SSTORE, STOP];
        EthereumGasPolicy initial = SentinelPolicy(StatePoolOogGas, outOfGas: false) with { StateReservoir = 1 };

        (Outcome fast, Outcome plain) = RunFastAndPlain(code, initial, withWorldState: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fast, Is.EqualTo(plain));
            Assert.That(fast.Exception, Is.EqualTo(EvmExceptionType.OutOfGas));
            Assert.That(fast.Policy, Is.EqualTo(initial with { Value = 1, OutOfGas = true }));
        }
    }

    private static EthereumGasPolicy SentinelPolicy(ulong value, bool outOfGas) => new()
    {
        Value = value,
        StateReservoir = InitialStateReservoir,
        StateGasUsed = 23,
        StateGasSpill = 31,
        StateGasSpillRefunded = 7,
        IndependentStatePool = true,
        OutOfGas = outOfGas,
    };

    /// <summary>Runs <paramref name="code"/> on an EIP-8037 fork through the untraced table and through a plain table built without fast paths.</summary>
    private static (Outcome Fast, Outcome Plain) RunFastAndPlain(byte[] code, EthereumGasPolicy initial, bool withWorldState)
    {
        Assert.That(StateGasSpec.IsEip8037Enabled, Is.True);
        using Harness harness = new(StateGasSpec);
        return (Run(Table.NoTrace), Run(Table.PlainNoTrace));

        Outcome Run(Table table)
        {
            IWorldState worldState = TestWorldStateFactory.CreateForTest();
            using IDisposable worldScope = worldState.BeginScope(IWorldState.PreGenesis);
            if (withWorldState)
            {
                // A non-empty account with an untouched slot: SSTORE sees current = original = zero, the EIP-8037
                // fresh-slot state charge.
                worldState.CreateAccountIfNotExists(Address.Zero, 1);
                worldState.Commit(StateGasSpec);
            }

            // ActiveWord keeps every MLOAD of word 0 on the fast path.
            return harness.Run(code, initial, table, Setup.ActiveWord, worldState: worldState);
        }
    }

    /// <summary>Every mainnet fork, found by reflection so that a fork added later is swept too, with a seed of its own.</summary>
    private static IEnumerable<TestCaseData> Forks()
    {
        Type[] forks = typeof(Osaka).Assembly.GetTypes()
            .Where(static t => t.Namespace == typeof(Osaka).Namespace && !t.IsAbstract && t.IsSubclassOf(typeof(NamedReleaseSpec)))
            .OrderBy(static t => t.Name, StringComparer.Ordinal)
            .ToArray();
        if (forks.Length < 2)
            throw new InvalidOperationException("The forks are no longer found by their namespace, so the sweep would check almost nothing.");

        for (int seed = 0; seed < forks.Length; seed++)
        {
            IReleaseSpec fork = (IReleaseSpec)forks[seed].GetProperty(nameof(Osaka.Instance), BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)!.GetValue(null)!;
            yield return new TestCaseData(fork, seed).SetName($"{{m}}({forks[seed].Name})");
        }
    }

    /// <summary>
    /// Random programs on every fork: a fork that changes what the plain handlers charge must change the fast paths too,
    /// or fail here.
    /// </summary>
    [TestCaseSource(nameof(Forks))]
    public void Random_programs_match_the_plain_handlers(IReleaseSpec fork, int seed)
    {
        using Harness harness = new(fork);
        List<string> mismatches = [];
        for (int i = 0; i < ProgramsPerFork && mismatches.Count < 5; i++)
        {
            Random random = new(seed * 1_000_003 + i);
            byte[] code = Generate(random);
            byte[] input = new byte[random.Next(0, 90)];
            random.NextBytes(input);
            Setup setup = (Setup)random.Next(4);
            ulong gas = random.Next(5) switch
            {
                0 => (ulong)random.Next(0, 60),
                1 => (ulong)random.Next(0, 400),
                2 => (ulong)random.Next(0, 3000),
                3 => (ulong)random.Next(0, 40000),
                _ => ProgramGas,
            };
            byte[] stack = RandomStack(random);

            for (int pass = 0; pass < 4; pass++)
            {
                if (pass >= 2)
                {
                    // Gas boundaries: exactly what a plain run uses, then one short of it.
                    Outcome plain = harness.Run(code, ProgramGas, Table.PlainNoTrace, setup, input, stack);
                    if (IsFault(plain.Exception)) break;
                    ulong used = ProgramGas - plain.GasLeft;
                    gas = used - Math.Min(used, (ulong)(pass - 2));
                }
                else if (pass == 1)
                {
                    gas = gas * 2 + 21;
                }

                harness.Compare(code, gas, setup, input, mismatches, stack);
            }
        }

        Assert.That(mismatches, Is.Empty);
    }

    private static bool IsFault(EvmExceptionType exception) => exception is not (EvmExceptionType.None or EvmExceptionType.Stop or EvmExceptionType.Revert);

    private static byte[] Generate(Random random)
    {
        List<byte> code = [];
        int snippets = random.Next(4, 60);
        for (int s = 0; s < snippets; s++)
        {
            switch (random.Next(100))
            {
                case < 14: PushOffset(code, random); code.Add(MLOAD); break;
                case < 28: PushValue(code, random); PushOffset(code, random); code.Add(MSTORE); break;
                case < 33: PushValue(code, random); PushOffset(code, random); code.Add(MSTORE8); break;
                case < 39: code.AddRange([MSIZE, MSIZE, MSTORE]); break;
                case < 43: code.AddRange([MSIZE, PUSH1, (byte)random.Next(0, 70), SWAP1, SUB, MLOAD]); break;
                case < 46:
                    PushValue(code, random);
                    code.AddRange([MSIZE, PUSH1, (byte)random.Next(0, 70), SWAP1, SUB, MSTORE]);
                    break;
                case < 49: code.Add(MSIZE); break;
                case < 53: PushLength(code, random); PushOffset(code, random); PushOffset(code, random); code.Add(MCOPY); break;
                case < 56: PushLength(code, random); PushOffset(code, random); code.Add(KECCAK256); break;
                case < 58: PushLength(code, random); PushOffset(code, random); code.Add(RETURN); break;
                case < 59: PushLength(code, random); PushOffset(code, random); code.Add(REVERT); break;
                case < 63: code.AddRange([DUP1, MLOAD]); break;
                case < 67: code.Add(MSTORE); break;
                case < 70: code.Add(MLOAD); break;
                case < 72: code.Add(MSTORE8); break;
                case < 75: code.Add(POP); break;
                case < 78: code.Add(random.Next(2) == 0 ? DUP1 : DUP2); break;
                case < 81: code.Add(SWAP1); break;
                case < 83: code.Add(ADD); break;
                case < 86: code.Add(JUMPDEST); break;
                case < 89: code.AddRange([PUSH1, (byte)random.Next(0, Math.Max(1, code.Count + 4)), random.Next(2) == 0 ? JUMP : JUMPI]); break;
                case < 91: code.Add(GAS); break;
                case < 93: code.AddRange([PUSH1, (byte)random.Next(0, 100), CALLDATALOAD]); break;
                case < 94: PushLength(code, random); PushOffset(code, random); PushOffset(code, random); code.Add(CALLDATACOPY); break;
                case < 96: code.Add(PUSH0); break;
                case < 99: PushValue(code, random); break;
                default: code.Add(STOP); break;
            }
        }

        return code.Count == 0 ? [STOP] : code.ToArray();
    }

    /// <summary>Pushes a memory offset on a boundary a fast path tests, or one of the offsets that only run out of gas.</summary>
    private static void PushOffset(List<byte> code, Random random)
    {
        switch (random.Next(14))
        {
            case 0: code.AddRange([PUSH1, (byte)random.Next(0, 70)]); break;
            case 1: code.AddRange([PUSH1, (byte)(random.Next(0, 8) * 32)]); break;
            case 2: code.AddRange(Push2((ushort)random.Next(950, 1100))); break;
            case 3: code.AddRange(Push2((ushort)random.Next(2000, 2100))); break;
            case 4: code.AddRange(Push2((ushort)random.Next(4040, 4140))); break;
            case 5: code.AddRange(Push2((ushort)random.Next(0, 8192))); break;
            case 6: code.AddRange([PUSH4, 0x7f, 0xff, 0xff, (byte)random.Next(0xc0, 0x100)]); break;
            case 7: code.AddRange([PUSH4, 0xff, 0xff, 0xff, (byte)random.Next(0xc0, 0x100)]); break;
            case 8: code.AddRange([PUSH5, 1, 0, 0, 0, (byte)random.Next(0, 64)]); break;
            case 9:
                {
                    byte[] word = new byte[32];
                    word[random.Next(0, 24)] = (byte)random.Next(1, 256);
                    word[31] = (byte)random.Next(0, 64);
                    code.Add(PUSH32);
                    code.AddRange(word);
                    break;
                }
            case 10: code.Add(MSIZE); break;
            case 11: code.AddRange([MSIZE, PUSH1, 32, SWAP1, SUB]); break;
            default: code.AddRange([PUSH1, (byte)random.Next(0, 256)]); break;
        }
    }

    private static void PushValue(List<byte> code, Random random)
    {
        switch (random.Next(4))
        {
            case 0: code.AddRange([PUSH1, (byte)random.Next(0, 256)]); break;
            case 1: code.Add(PUSH0); break;
            default:
                code.Add(PUSH32);
                for (int b = 0; b < 32; b++) code.Add((byte)random.Next(256));
                break;
        }
    }

    private static void PushLength(List<byte> code, Random random)
    {
        switch (random.Next(4))
        {
            case 0: code.Add(PUSH0); break;
            case 1: code.AddRange(Push2((ushort)random.Next(0, 2100))); break;
            default: code.AddRange([PUSH1, (byte)random.Next(0, 100)]); break;
        }
    }

    /// <summary>A few words for the programs to start on: small offsets, zero, and words with high limbs.</summary>
    private static byte[] RandomStack(Random random)
    {
        byte[] stack = new byte[random.Next(0, 6) * EvmStack.WordSize];
        for (int at = 0; at < stack.Length; at += EvmStack.WordSize)
        {
            switch (random.Next(4))
            {
                case 0: break;
                case 1: stack[at + 24] = 1; break;
                default:
                    stack[at] = (byte)random.Next(256);
                    stack[at + 1] = (byte)random.Next(0, 9);
                    break;
            }
        }

        return stack;
    }

    private static TestCaseData Case(string name, Setup setup, byte[] code) =>
        new TestCaseData(code, setup).SetName($"{{m}}({name}, {setup})");

    private static TestCaseData Fallbacks(string name, Setup setup, byte[] code, int fallbacks, ulong gas = AmpleGas, byte[]? input = null) =>
        new TestCaseData(code, setup, fallbacks, gas, input).SetName($"{{m}}({name})");

    private static byte[] Push2(ushort value) => [PUSH2, (byte)(value >> 8), (byte)value];

    private static byte[] Repeated(int times, params byte[] ops) => Enumerable.Repeat(ops, times).SelectMany(static o => o).ToArray();

    private static unsafe delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] CreateCaptureTable()
    {
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] table =
            new delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[VirtualMachine<EthereumGasPolicy>.OpcodeTableSize];
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> capture =
            (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>)(
                delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&CaptureContinuation;
        for (int i = 0; i < table.Length; i++)
            table[i] = capture;
        return table;
    }

    private static EvmExceptionType CaptureContinuation(
        ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount)
    {
        _captured = true;
        _capturedGas = gas;
        _capturedPc = pc;
        _capturedOpCodeCount = opCodeCount;
        return EvmExceptionType.None;
    }

    /// <summary>Runs the production fast handler for one opcode and reports whether it fell back to the plain handler.</summary>
    /// <remarks>
    /// Invokes the original table entry against a sentinel <see cref="DispatchState.Gas"/> and a capture
    /// continuation table. Fast paths keep gas local and never touch <see cref="DispatchState.Gas"/>, whereas the
    /// plain memory handlers synchronize scalar gas into <see cref="DispatchState.Gas"/> before executing (or via
    /// <c>ExitOpcode</c> on fault), so an overwritten sentinel or direct return observes a real production fallback.
    /// </remarks>
    private static unsafe EvmExceptionType ObserveProductionFallback(
        ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount)
    {
        byte op = Unsafe.Add(ref stack.Code, pc);
        nint fastHandler = (nint)state.Vm.GetOpcodeHandlers<OffFlag, OffFlag>()[op];
        ulong sentinel = gas == ulong.MaxValue ? ulong.MaxValue - 1 : gas + 1;
        EthereumGasPolicy scratchGas = state.Gas;
        scratchGas.Value = sentinel;
        _captured = false;

        EvmExceptionType result;
        fixed (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* captureHandlers = CaptureTable)
        {
            DispatchState scratchState = new()
            {
                Gas = ref Unsafe.AsRef(in scratchGas),
                OpcodeHandlers = captureHandlers,
                Vm = state.Vm,
                Memory = ref state.Memory,
                CancellationPollAt = state.CancellationPollAt,
            };
            result = ((delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)fastHandler)(
                ref stack, gas, ref scratchState, pc, opCodeCount);

            bool fellBack = !_captured || scratchGas.Value != sentinel;
            if (fellBack)
            {
                _fallbacks++;
                state.Gas = scratchGas;
            }

            if (!_captured)
            {
                state.FinalProgramCounter = scratchState.FinalProgramCounter;
                state.OpCodeCount = scratchState.OpCodeCount;
                return result;
            }
        }

        return ((delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)(nint)state.OpcodeHandlers[Unsafe.Add(ref stack.Code, _capturedPc)])(
            ref stack, _capturedGas, ref state, _capturedPc, _capturedOpCodeCount);
    }

    /// <summary>Runs code through the dispatch tables of one virtual machine and one aligned stack.</summary>
    private sealed unsafe class Harness : IDisposable
    {
        public const int DirtyArrayLength = 8192;
        public const byte StaleByte = 0xa5;
        private const int CancellationPollInterval = 1024;

        private readonly DispatchingVirtualMachine _vm;
        private readonly delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] _plainNoTrace;
        private readonly delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] _plainNoTraceCancelable;
        private readonly byte[] _stackBytes = GC.AllocateArray<byte>((EvmStack.MaxStackSize + 1) * EvmStack.WordSize, pinned: true);
        private readonly int _stackStart;

        public Harness(IReleaseSpec? spec = null)
        {
            IReleaseSpec resolvedSpec = spec ?? ReleaseSpec;
            _vm = new DispatchingVirtualMachine(resolvedSpec);
            _plainNoTrace = VirtualMachine<EthereumGasPolicy>.GeneratePlainOpcodeHandlers<OffFlag>(resolvedSpec);
            _plainNoTraceCancelable = VirtualMachine<EthereumGasPolicy>.GeneratePlainOpcodeHandlers<OnFlag>(resolvedSpec);
            int alignment = (int)((nuint)Unsafe.AsPointer(ref _stackBytes[0]) & (EvmStack.WordSize - 1));
            _stackStart = alignment == 0 ? 0 : EvmStack.WordSize - alignment;
        }

        public void SetReturnDataSlice(ReadOnlySpan<byte> data, bool useMemoryManager) =>
            _vm.ReturnDataBuffer = useMemoryManager ? ExecutableCodeMemory.Copy(data)[1..] : _vm.CopyToPrecompileScratch(data)[1..];

        public void Dispose() => _vm.Dispose();

        /// <summary>Runs <paramref name="code"/> through every table and records how each differs from the plain untraced one.</summary>
        public void Compare(byte[] code, ulong gas, Setup setup, byte[] input, List<string> mismatches, byte[]? stack = null)
        {
            Outcome plain = Run(code, gas, Table.PlainNoTrace, setup, input, stack);
            foreach (Table table in Tables)
            {
                if (table == Table.PlainNoTrace) continue;
                Outcome outcome = Run(code, gas, table, setup, input, stack);
                // Untraced dispatch skips handler calls for markers after taken jumps, but the aggregate count still
                // includes those logical opcodes. It also leaves out a push that ends the code, and a checked body that
                // faults reports its program counter one short; nothing can read either.
                if (table == Table.Traced)
                {
                    outcome = outcome with { OpCodeCount = plain.OpCodeCount };
                    if (outcome.Pc >= code.Length || IsFault(outcome.Exception))
                        outcome = outcome with { Pc = IsFault(outcome.Exception) || plain.Pc >= code.Length ? plain.Pc : outcome.Pc, Head = plain.Head, Stack = plain.Stack };
                }

                if (outcome != plain)
                    mismatches.Add($"{table} gas {gas} {setup} code {Convert.ToHexString(code)} input {Convert.ToHexString(input)} stack {Convert.ToHexString(stack ?? [])}\n {table,-22} {outcome}\n {"plain",-22} {plain}");
            }
        }

        public Outcome Run(byte[] code, ulong gas, Table table, Setup setup, byte[]? input = null, byte[]? stack = null,
            bool countFallbacks = false, EvmPooledMemoryInspector? inspect = null)
            => Run(code, EthereumGasPolicy.FromULong(gas), table, setup, input, stack, countFallbacks, inspect);

        /// <summary>Runs <paramref name="code"/> from the full <paramref name="initial"/> policy, over <paramref name="worldState"/> if given.</summary>
        public Outcome Run(byte[] code, EthereumGasPolicy initial, Table table, Setup setup, byte[]? input = null, byte[]? stack = null,
            bool countFallbacks = false, EvmPooledMemoryInspector? inspect = null, IWorldState? worldState = null)
        {
            input ??= [];
            stack ??= [];
            CodeInfo codeInfo = new(code);
            using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, Address.Zero, Address.Zero, null, 0, UInt256.Zero, input);
            using StackAccessTracker accessTracker = new();
            using VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
                initial, ExecutionType.TRANSACTION, env, accessTracker, default);
            frame.Memory = CreateMemory(setup);
            _vm.Enter(frame, worldState);
            int vmOpCodeCountBefore = _vm.OpCodeCount;

            Array.Clear(_stackBytes);
            stack.CopyTo(_stackBytes, _stackStart);
            int head = stack.Length / EvmStack.WordSize;

            delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers = table switch
            {
                Table.NoTrace => _vm.GetOpcodeHandlers<OffFlag, OffFlag>(),
                Table.PlainNoTrace => _plainNoTrace,
                Table.NoTraceCancelable => _vm.GetOpcodeHandlers<OffFlag, OnFlag>(),
                Table.PlainNoTraceCancelable => _plainNoTraceCancelable,
                _ => _vm.GetOpcodeHandlers<OnFlag, OffFlag>(),
            };
            if (countFallbacks)
            {
                handlers = (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[])handlers.Clone();
                Assert.That(table, Is.EqualTo(Table.NoTrace));
                foreach (byte op in (byte[])[KECCAK256, CALLDATACOPY, CODECOPY, RETURNDATACOPY, MLOAD, MSTORE, MSTORE8, MCOPY])
                {
                    if (op == MCOPY && !_vm.Spec.MCopyIncluded) continue;
                    if (op == RETURNDATACOPY && !_vm.Spec.ReturnDataOpcodesEnabled) continue;
                    handlers[op] =
                        (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>)(
                            delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&ObserveProductionFallback;
                }
                _fallbacks = 0;
            }

            bool cancelable = table is Table.NoTraceCancelable or Table.PlainNoTraceCancelable;
            EthereumGasPolicy gasPolicy = initial;
            EvmExceptionType exception;
            nint pc;
            nint finalHead;
            nint opCodeCount;
            fixed (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* dispatch = handlers)
            {
                EvmStack evmStack = new(head, _vm.Tracer, ref _stackBytes[_stackStart], codeInfo.ExecutionCodeSpan, codeInfo);
                evmStack.HoistInputData(input);
                DispatchState state = new()
                {
                    Gas = ref Unsafe.AsRef(in gasPolicy),
                    OpcodeHandlers = dispatch,
                    Vm = _vm,
                    Memory = ref _vm.VmState.Memory,
                    CancellationPollAt = CancellationPollInterval,
                };
                pc = 0;
                opCodeCount = 0;
                while (true)
                {
                    exception = ((delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)(nint)dispatch[code[pc]])(
                        ref evmStack, table == Table.Traced ? 0 : gasPolicy.Value, ref state, pc, opCodeCount);
                    // The cancelable loop's re-entry after a poll, as RunDispatchLoop makes it.
                    if (!cancelable || exception != EvmExceptionType.None || state.OpCodeCount < state.CancellationPollAt ||
                        (nuint)state.FinalProgramCounter >= (nuint)code.Length)
                        break;
                    pc = state.FinalProgramCounter;
                    opCodeCount = state.OpCodeCount;
                    state.CancellationPollAt = opCodeCount + CancellationPollInterval;
                }

                pc = state.FinalProgramCounter;
                opCodeCount = state.OpCodeCount;
                finalHead = evmStack.Head;
            }

            // Untraced dispatch runs off the end into the code's STOP padding, which RunByteCode reads as the implicit
            // STOP at the end of the code.
            if (table != Table.Traced && exception == EvmExceptionType.Stop && pc > code.Length)
            {
                exception = EvmExceptionType.None;
                pc = code.Length;
                opCodeCount--;
            }

            // Match RunDispatchLoop's aggregate and keep successive Harness.Run calls independent.
            opCodeCount += _vm.OpCodeCount - vmOpCodeCountBefore;

            _vm.ReturnData = null;
            inspect?.Invoke(ref frame.Memory);
            string stackHex = Convert.ToHexString(_stackBytes, _stackStart, (int)Math.Clamp(finalHead, 0, EvmStack.MaxStackSize) * EvmStack.WordSize);
            ulong size = frame.Memory.Size;
            string memoryHex = "";
            if (!IsFault(exception))
            {
                Assert.That(frame.Memory.TryLoadSpan(UInt256.Zero, size, out Span<byte> memory), Is.True);
                memoryHex = Convert.ToHexString(memory);
            }

            return new Outcome(exception, gasPolicy.Value, pc, finalHead, stackHex, memoryHex, size, opCodeCount, gasPolicy);
        }

        private static EvmPooledMemory CreateMemory(Setup setup)
        {
            if (setup == Setup.Fresh)
                return new EvmPooledMemory(new EvmFrameMemory(), isFresh: true);

            if (setup == Setup.ActiveWord)
            {
                EvmPooledMemory active = new(new EvmFrameMemory(), isFresh: true);
                Assert.That(active.TrySave(UInt256.Zero, new byte[EvmStack.WordSize]), Is.True);
                return active;
            }

            EvmFrameMemory frameMemory = new();
            EvmPooledMemory stale = new(frameMemory, isFresh: true);
            Assert.That(stale.TrySave(UInt256.Zero, Filled(EvmPooledMemory.InlineCapacity, StaleByte)), Is.True);
            if (setup >= Setup.DirtyArray)
                PoolStaleArray();

            EvmPooledMemory memory = new(frameMemory);
            if (setup == Setup.GrownDirtyArray)
                _ = memory.CalculateMemoryCost(UInt256.Zero, 4096UL, out _);
            return memory;
        }

        /// <summary>Leaves the thread's memory cache holding one array, full of stale bytes, for the next spill to rent.</summary>
        private static void PoolStaleArray()
        {
            ThreadCacheField.SetValue(null, Activator.CreateInstance(ThreadCacheField.FieldType));
            EvmPooledMemory pooled = new(new EvmFrameMemory());
#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
            Assert.That(pooled.TrySave(UInt256.Zero, Filled(DirtyArrayLength, StaleByte)), Is.True);
#pragma warning restore NUnit2045
            Assert.That(pooled.BackingArray, Has.Length.EqualTo(DirtyArrayLength));
            pooled.Dispose();
        }

        private static byte[] Filled(int length, byte value) => Enumerable.Repeat(value, length).ToArray();
    }

    private delegate void EvmPooledMemoryInspector(ref EvmPooledMemory memory);

    /// <summary>A virtual machine over a block of one fork, whose current frame a test can set.</summary>
    private sealed class DispatchingVirtualMachine : VirtualMachine<EthereumGasPolicy>
    {
        public DispatchingVirtualMachine(IReleaseSpec spec)
            : base(new NoBlockhashProvider(), new SingleReleaseSpecProvider(spec, BlockchainIds.Mainnet, BlockchainIds.Mainnet), LimboLogs.Instance)
        {
            SetBlockExecutionContext(new BlockExecutionContext(Header, spec));
            _txTracer = new SilentTracer();
        }

        /// <summary>The tracer the traced table reports to, which records nothing.</summary>
        public ITxTracer Tracer => _txTracer;

        public void Enter(VmState<EthereumGasPolicy> frame, IWorldState? worldState)
        {
            VmState = frame;
            _worldState = worldState!;
        }
    }

    private sealed class SilentTracer : TxTracer;

    private sealed class NoBlockhashProvider : IBlockhashProvider
    {
        public Hash256? GetBlockhash(BlockHeader currentBlock, ulong number, IReleaseSpec spec) => null;

        public System.Threading.Tasks.Task Prefetch(BlockHeader currentBlock, System.Threading.CancellationToken token) =>
            System.Threading.Tasks.Task.CompletedTask;
    }
}
