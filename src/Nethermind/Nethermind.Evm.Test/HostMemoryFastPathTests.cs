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

/// <summary>Runs bytecode through the host's untraced tables, whose MLOAD, MSTORE, MSTORE8 and MCOPY try a fast path first.</summary>
/// <remarks>
/// Each run is compared with a plain untraced table built without fast paths and with the traced table: the fault, gas
/// left, program counter, stack, memory, its size and the opcode count must agree. The cases sit where a fast path
/// chooses - the active size, the initialized size, the end of the inline memory and of a pooled array - over memory
/// that is fresh or holds stale bytes, and each case that succeeds also runs with every smaller amount of gas. The chain
/// is entered the way the dispatch loop enters it.
/// <para>
/// The stock machine's untraced tables defer the gas check of fixed-cost opcodes, so a run that halts out of gas may
/// stop a few side-effect-free opcodes later than one that checks every charge, and leaves
/// <see cref="EthereumGasPolicy.UnspentGasBeforeHalt"/> at zero. Those tables are compared with each other in full, and
/// with the tables of a machine that observes halt gas - which check every charge, as the traced table does - on what
/// Ethereum can observe: the fault, the gas left and the memory, and everything on a run that does not fault.
/// </para>
/// </remarks>
[Parallelizable(ParallelScope.All)]
public class HostMemoryFastPathTests
{
    private const byte STOP = (byte)Instruction.STOP;
    private const byte ADD = (byte)Instruction.ADD;
    private const byte SUB = (byte)Instruction.SUB;
    private const byte KECCAK256 = (byte)Instruction.KECCAK256;
    private const byte CALLDATALOAD = (byte)Instruction.CALLDATALOAD;
    private const byte POP = (byte)Instruction.POP;
    private const byte CALL = (byte)Instruction.CALL;
    private const byte UNDEFINED = 0x0c;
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
    [ThreadStatic] private static nint _fastLoad;
    [ThreadStatic] private static nint _fastStore;
    [ThreadStatic] private static nint _fastStoreByte;
    [ThreadStatic] private static nint _fastCopy;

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
        /// <summary>As <see cref="NoTrace"/>, for a machine that observes halt gas, so its fixed-cost opcodes check each charge.</summary>
        ChargeCheckedNoTrace,
        /// <summary>As <see cref="NoTraceCancelable"/>, checking each charge.</summary>
        ChargeCheckedNoTraceCancelable,
        /// <summary>As <see cref="PlainNoTrace"/>, checking each charge.</summary>
        ChargeCheckedPlainNoTrace,
        /// <summary>As <see cref="PlainNoTraceCancelable"/>, checking each charge.</summary>
        ChargeCheckedPlainNoTraceCancelable,
    }

    /// <summary>Whether <paramref name="table"/> checks every charge as it is made, as the halted frames show.</summary>
    private static bool ChecksEveryCharge(Table table) =>
        table is Table.Traced or Table.ChargeCheckedNoTrace or Table.ChargeCheckedNoTraceCancelable
            or Table.ChargeCheckedPlainNoTrace or Table.ChargeCheckedPlainNoTraceCancelable;

    /// <summary>
    /// What a run on a table that defers fixed-gas checks must share with one that checks every charge: on a fault, the
    /// fault, the gas left and the memory, which is all an exceptional halt shows Ethereum; otherwise everything.
    /// </summary>
    /// <remarks>
    /// A deferring table notices that a fixed-cost opcode ran out of gas at the next opcode that charges another way, so
    /// the halted frame may have run a few more fixed-cost opcodes, which move only its own stack, and its policy keeps no
    /// record of the gas left at the failed charge.
    /// </remarks>
    private static Outcome AsObservedByEthereum(Outcome deferred, Outcome checkedEveryCharge) =>
        IsFault(checkedEveryCharge.Exception) && deferred.Exception == EvmExceptionType.OutOfGas
            ? deferred with
            {
                Pc = checkedEveryCharge.Pc,
                Head = checkedEveryCharge.Head,
                Stack = checkedEveryCharge.Stack,
                OpCodeCount = checkedEveryCharge.OpCodeCount,
                Policy = deferred.Policy with { UnspentGasBeforeHalt = checkedEveryCharge.Policy.UnspentGasBeforeHalt },
            }
            : deferred;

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

    private static IEnumerable<TestCaseData> FallbackCases()
    {
        byte[] twoWords = [PUSH32, .. WordA, PUSH1, 0, MSTORE, PUSH32, .. WordB, PUSH1, 32, MSTORE];
        // The two stores grow fresh memory within its initialized inline tier.
        yield return Fallbacks("Stores growing fresh memory", Setup.Fresh, twoWords, 0);
        // A reused frame initializes nothing, so the first store at 0 extends the initialized prefix without a gap.
        yield return Fallbacks("Stores growing reused memory", Setup.DirtyInline, twoWords, 0);
        yield return Fallbacks("MLOAD of the last active word", Setup.DirtyInline, [.. twoWords, PUSH1, 32, MLOAD], 0);
        yield return Fallbacks("MLOAD reaching past the active size", Setup.Fresh, [.. twoWords, PUSH1, 33, MLOAD], 1);
        yield return Fallbacks("MLOAD reaching past the initialized size", Setup.GrownDirtyArray, [.. twoWords, PUSH1, 33, MLOAD], 1);
        yield return Fallbacks("MLOAD inside the chunk the slow path zeroed", Setup.GrownDirtyArray, [.. twoWords, PUSH1, 33, MLOAD, PUSH1, 224, MLOAD], 1);
        yield return Fallbacks("MLOAD at 2^32", Setup.Fresh, [.. twoWords, PUSH5, 1, 0, 0, 0, 0, MLOAD], 1);
        yield return Fallbacks("MLOAD short of gas", Setup.Fresh, [PUSH1, 0, MLOAD], 1, gas: 5);
        yield return Fallbacks("MSTORE leaving a gap in reused memory", Setup.DirtyInline, [PUSH1, 1, PUSH1, 0x80, MSTORE], 1);
        yield return Fallbacks("MSTORE leaving a gap in fresh memory", Setup.Fresh, [PUSH1, 1, PUSH1, 0x80, MSTORE], 0);
        yield return Fallbacks("MSTORE of the last inline word", Setup.Fresh, [PUSH1, 1, PUSH2, 0x03, 0xe0, MSTORE], 0);
        yield return Fallbacks("MSTORE past the inline memory", Setup.Fresh, [PUSH1, 1, PUSH2, 0x03, 0xe1, MSTORE], 1);
        yield return Fallbacks("MSTORE growing memory a word at a time", Setup.DirtyInline, Repeated(40, MSIZE, MSIZE, MSTORE), 1);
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
        yield return Fallbacks("MCOPY of nothing", Setup.Fresh, [.. twoWords, PUSH1, 0, PUSH1, 0, PUSH1, 0, MCOPY], 1);
        yield return Fallbacks("MCOPY reading past the active size", Setup.Fresh, [.. twoWords, PUSH1, 32, PUSH1, 48, PUSH1, 0, MCOPY], 1);
        yield return Fallbacks("MCOPY writing past the active size", Setup.Fresh, [.. twoWords, PUSH1, 32, PUSH1, 0, PUSH1, 48, MCOPY], 1);
        yield return Fallbacks("MCOPY past the initialized size", Setup.GrownDirtyArray, [.. twoWords, PUSH1, 32, PUSH1, 0, PUSH1, 64, MCOPY], 1);
        yield return Fallbacks("MCOPY short of gas", Setup.ActiveWord, [PUSH1, 32, PUSH1, 0, PUSH1, 0, MCOPY], 1, gas: 3 + 3 + 3 + 5);
        yield return Fallbacks("MCOPY with two operands", Setup.Fresh, [PUSH1, 0, PUSH1, 0, MCOPY], 1);
    }

    /// <summary>Pins which cases the production fast paths finish themselves, by observing entries into the plain handlers.</summary>
    [TestCaseSource(nameof(FallbackCases))]
    public void Fast_paths_fall_back_only_outside_their_common_case(byte[] code, Setup setup, int fallbacks, ulong gas)
    {
        using Harness harness = new();
        Outcome plain = harness.Run(code, gas, Table.PlainNoTrace, setup);
        Outcome fast = harness.Run(code, gas, Table.NoTrace, setup);
        Outcome counted = harness.Run(code, gas, Table.NoTrace, setup, countFallbacks: true);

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

            foreach (byte opcode in (byte[])[MLOAD, MSTORE, MSTORE8, MCOPY, CALLDATALOAD])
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
    public void Fast_slow_fast_chain_preserves_state_policy([Values] bool checksEveryCharge)
    {
        // MLOAD is a host fast path on either side of SSTORE's state-charging slow body.
        byte[] code = [PUSH0, MLOAD, PUSH1, 1, PUSH0, SSTORE, PUSH0, MLOAD, STOP];
        EthereumGasPolicy initial = SentinelPolicy(ulong.MaxValue, outOfGas: false);

        (Outcome fast, Outcome plain) = RunFastAndPlain(code, initial, withWorldState: true, checksEveryCharge);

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

    /// <remarks>
    /// The PUSH0 that cannot be paid for is noticed by the MLOAD after it on a table that defers fixed-gas checks, so the
    /// halted frame's policy records the gas left at the failed charge only on a table that checks every charge.
    /// </remarks>
    [Test]
    public void Fast_dispatch_preserves_full_policy_at_execution_gas_boundaries(
        [Values(0UL, 1UL, ulong.MaxValue)] ulong value, [Values] bool checksEveryCharge)
    {
        byte[] code = [PUSH0, MLOAD, PUSH0, MLOAD, STOP];
        EthereumGasPolicy initial = SentinelPolicy(value, outOfGas: true);

        (Outcome fast, Outcome plain) = RunFastAndPlain(code, initial, withWorldState: false, checksEveryCharge);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fast, Is.EqualTo(plain));
            Assert.That(fast.Exception, Is.EqualTo(value <= 1 ? EvmExceptionType.OutOfGas : EvmExceptionType.Stop));
            Assert.That(fast.Policy, Is.EqualTo(initial with
            {
                Value = value <= 1 ? 0UL : value - BoundaryGasCost,
                UnspentGasBeforeHalt = checksEveryCharge && value <= 1 ? value : 0UL,
            }));
        }
    }

    [Test]
    public void Fixed_dispatch_stops_at_the_first_unaffordable_opcode()
    {
        using Harness harness = new();
        byte[] code = [PUSH1, 1, PUSH1, 2, ADD, PUSH1, 3, STOP];
        // A machine that observes halt gas checks each fixed-gas charge as it is made.
        Outcome outcome = harness.Run(code, 10, Table.ChargeCheckedNoTrace, Setup.Fresh);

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

    /// <summary>
    /// A run of fixed-cost opcodes on a table that defers their gas checks: the ADD after two pushes cannot be paid for
    /// with the 7 gas given, and the overdraw is noticed by whatever ends the run, before it does anything.
    /// </summary>
    /// <param name="pc">Where the deferring table halts: at the opcode that ends the run, or past it for a fixed-cost one.</param>
    /// <param name="opCodeCount">The opcodes the deferring table counts, the run's included.</param>
    /// <param name="head">The stack height the deferring table leaves: the run's opcodes all ran.</param>
    /// <remarks>
    /// The table that checks every charge stops at the ADD itself, with the gas it had left recorded. Either way the frame
    /// halts out of gas with none left, which is all Ethereum sees, and never with the fault of the opcode that noticed.
    /// </remarks>
    [TestCase(new byte[] { PUSH1, 1, PUSH1, 2, ADD, DUP1, MLOAD, STOP }, 6, 4, 2, TestName = "Overdraw noticed at an opcode that charges another way")]
    [TestCase(new byte[] { PUSH1, 1, PUSH1, 2, ADD, DUP1, PUSH1, 10, JUMPI, STOP, JUMPDEST, STOP }, 8, 5, 3, TestName = "Overdraw noticed at JUMPI")]
    [TestCase(new byte[] { PUSH1, 1, PUSH1, 2, ADD, DUP1, STOP }, 6, 4, 2, TestName = "Overdraw noticed at STOP, as the chain leaves")]
    [TestCase(new byte[] { PUSH1, 1, PUSH1, 2, ADD, DUP1 }, 6, 4, 2, TestName = "Overdraw noticed running off the end of the code")]
    [TestCase(new byte[] { PUSH1, 1, PUSH1, 2, ADD, DUP1, CALL }, 6, 4, 2, TestName = "Overdraw noticed at CALL, before it stages a frame")]
    [TestCase(new byte[] { PUSH1, 1, PUSH1, 2, ADD, POP, POP }, 7, 5, 0, TestName = "Overdraw noticed by a fixed-cost opcode failing its stack check")]
    [TestCase(new byte[] { PUSH1, 1, PUSH1, 2, ADD, DUP1, UNDEFINED }, 6, 4, 2, TestName = "Overdraw noticed at an undefined opcode")]
    public void Deferring_dispatch_notices_an_overdraw_where_the_run_ends(byte[] code, int pc, int opCodeCount, int head)
    {
        const ulong Gas = 2 * GasCostOf.VeryLow + 1;
        using Harness harness = new();

        foreach (Table table in Tables)
        {
            if (table == Table.Traced) continue;
            Outcome outcome = harness.Run(code, Gas, table, Setup.Fresh);
            bool checksEveryCharge = ChecksEveryCharge(table);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.OutOfGas), $"{table} exception");
                Assert.That(outcome.GasLeft, Is.Zero, $"{table} gas left");
                Assert.That(outcome.Pc, Is.EqualTo(checksEveryCharge ? (nint)5 : pc), $"{table} program counter");
                Assert.That(outcome.OpCodeCount, Is.EqualTo(checksEveryCharge ? (nint)3 : opCodeCount), $"{table} opcode count");
                Assert.That(outcome.Head, Is.EqualTo(checksEveryCharge ? (nint)2 : head), $"{table} stack height");
                Assert.That(outcome.Policy.UnspentGasBeforeHalt, Is.EqualTo(checksEveryCharge ? 1UL : 0UL), $"{table} gas left at the failed charge");
            }
        }
    }

    /// <summary>
    /// A frame may hold more than <see cref="long.MaxValue"/> gas (an uncapped call does), which a deferring table must
    /// not take for an overdraw, including when a run of fixed-cost opcodes takes it back below that.
    /// </summary>
    [Test]
    public void Deferring_dispatch_tells_gas_above_long_max_from_an_overdraw(
        [Values((ulong)long.MaxValue + 1, (ulong)long.MaxValue + 7, ulong.MaxValue)] ulong gas)
    {
        byte[] code = [PUSH1, 1, PUSH1, 2, ADD, DUP1, MLOAD, PUSH1, 1, PUSH1, 13, JUMPI, STOP, JUMPDEST, POP, STOP];
        using Harness harness = new();
        ulong used = AmpleGas - harness.Run(code, AmpleGas, Table.PlainNoTrace, Setup.Fresh).GasLeft;

        foreach (Table table in Tables)
        {
            Outcome outcome = harness.Run(code, gas, table, Setup.Fresh);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.Stop), $"{table} exception");
                Assert.That(outcome.GasLeft, Is.EqualTo(gas - used), $"{table} gas left");
            }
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
        Outcome chargeChecked = harness.Run(code, gas, Table.ChargeCheckedNoTrace, Setup.Fresh, stack: stack);
        Outcome traced = harness.Run(code, gas, Table.Traced, Setup.Fresh, stack: stack);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fast, Is.EqualTo(plain));
            Assert.That(chargeChecked, Is.EqualTo(plain));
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
    public void State_charge_out_of_gas_preserves_policy_on_terminal_fault([Values] bool checksEveryCharge)
    {
        // The execution component is affordable, while the independent state pool is not.
        byte[] code = [PUSH1, 1, PUSH0, SSTORE, STOP];
        EthereumGasPolicy initial = SentinelPolicy(StatePoolOogGas, outOfGas: false) with { StateReservoir = 1 };

        (Outcome fast, Outcome plain) = RunFastAndPlain(code, initial, withWorldState: true, checksEveryCharge);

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
    /// <param name="checksEveryCharge">Whether both are the tables of a machine that observes halt gas.</param>
    private static (Outcome Fast, Outcome Plain) RunFastAndPlain(byte[] code, EthereumGasPolicy initial, bool withWorldState, bool checksEveryCharge)
    {
        Assert.That(StateGasSpec.IsEip8037Enabled, Is.True);
        using Harness harness = new(StateGasSpec);
        return checksEveryCharge
            ? (Run(Table.ChargeCheckedNoTrace), Run(Table.ChargeCheckedPlainNoTrace))
            : (Run(Table.NoTrace), Run(Table.PlainNoTrace));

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

    private static TestCaseData Fallbacks(string name, Setup setup, byte[] code, int fallbacks, ulong gas = AmpleGas) =>
        new TestCaseData(code, setup, fallbacks, gas).SetName($"{{m}}({name})");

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
    /// Invokes <paramref name="fastHandler"/> against a sentinel <see cref="DispatchState.Gas"/> and a capture
    /// continuation table. Fast paths keep gas local and never touch <see cref="DispatchState.Gas"/>, whereas all four
    /// plain memory handlers synchronize scalar gas into <see cref="DispatchState.Gas"/> before executing (or via
    /// <c>ExitOpcode</c> on fault), so an overwritten sentinel or direct return observes a real production fallback.
    /// </remarks>
    private static unsafe EvmExceptionType ObserveProductionFallback(
        nint fastHandler, ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount)
    {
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

    private static unsafe EvmExceptionType ObserveLoadHandler(
        ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount) =>
        ObserveProductionFallback(_fastLoad, ref stack, gas, ref state, pc, opCodeCount);

    private static unsafe EvmExceptionType ObserveStoreHandler(
        ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount) =>
        ObserveProductionFallback(_fastStore, ref stack, gas, ref state, pc, opCodeCount);

    private static unsafe EvmExceptionType ObserveStoreByteHandler(
        ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount) =>
        ObserveProductionFallback(_fastStoreByte, ref stack, gas, ref state, pc, opCodeCount);

    private static unsafe EvmExceptionType ObserveCopyHandler(
        ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount) =>
        ObserveProductionFallback(_fastCopy, ref stack, gas, ref state, pc, opCodeCount);

    /// <summary>Runs code through the dispatch tables of one virtual machine and one aligned stack.</summary>
    private sealed unsafe class Harness : IDisposable
    {
        public const int DirtyArrayLength = 8192;
        public const byte StaleByte = 0xa5;
        private const int CancellationPollInterval = 1024;

        /// <summary>A stock machine, whose untraced tables defer fixed-gas checks.</summary>
        private readonly DispatchingVirtualMachine _vm;
        private readonly delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] _plainNoTrace;
        private readonly delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] _plainNoTraceCancelable;
        private readonly delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] _chargeCheckedNoTrace;
        private readonly delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] _chargeCheckedNoTraceCancelable;
        private readonly delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] _chargeCheckedPlainNoTrace;
        private readonly delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] _chargeCheckedPlainNoTraceCancelable;
        private readonly byte[] _stackBytes = GC.AllocateArray<byte>((EvmStack.MaxStackSize + 1) * EvmStack.WordSize, pinned: true);
        private readonly int _stackStart;

        public Harness(IReleaseSpec? spec = null)
        {
            IReleaseSpec resolvedSpec = spec ?? ReleaseSpec;
            _vm = new DispatchingVirtualMachine(resolvedSpec);
            _plainNoTrace = VirtualMachine<EthereumGasPolicy>.GeneratePlainOpcodeHandlers<OffFlag>(resolvedSpec);
            _plainNoTraceCancelable = VirtualMachine<EthereumGasPolicy>.GeneratePlainOpcodeHandlers<OnFlag>(resolvedSpec);
            _chargeCheckedNoTrace = VirtualMachine<EthereumGasPolicy>.GenerateOpcodeHandlers<OffFlag, OffFlag>(resolvedSpec, checksEveryCharge: true);
            _chargeCheckedNoTraceCancelable = VirtualMachine<EthereumGasPolicy>.GenerateOpcodeHandlers<OffFlag, OnFlag>(resolvedSpec, checksEveryCharge: true);
            _chargeCheckedPlainNoTrace = VirtualMachine<EthereumGasPolicy>.GeneratePlainOpcodeHandlers<OffFlag>(resolvedSpec, checksEveryCharge: true);
            _chargeCheckedPlainNoTraceCancelable = VirtualMachine<EthereumGasPolicy>.GeneratePlainOpcodeHandlers<OnFlag>(resolvedSpec, checksEveryCharge: true);
            int alignment = (int)((nuint)Unsafe.AsPointer(ref _stackBytes[0]) & (EvmStack.WordSize - 1));
            _stackStart = alignment == 0 ? 0 : EvmStack.WordSize - alignment;
        }

        public void Dispose() => _vm.Dispose();

        /// <summary>Runs <paramref name="code"/> through every table and records how each differs from the plain untraced one.</summary>
        public void Compare(byte[] code, ulong gas, Setup setup, byte[] input, List<string> mismatches, byte[]? stack = null)
        {
            Outcome deferringPlain = Run(code, gas, Table.PlainNoTrace, setup, input, stack);
            Outcome checkingPlain = Run(code, gas, Table.ChargeCheckedPlainNoTrace, setup, input, stack);
            if (AsObservedByEthereum(deferringPlain, checkingPlain) != checkingPlain)
                mismatches.Add($"deferring gas {gas} {setup} code {Convert.ToHexString(code)} input {Convert.ToHexString(input)} stack {Convert.ToHexString(stack ?? [])}\n {"deferring plain",-22} {deferringPlain}\n {"checking plain",-22} {checkingPlain}");

            foreach (Table table in Tables)
            {
                if (table is Table.PlainNoTrace or Table.ChargeCheckedPlainNoTrace) continue;
                // Each table is held to the plain table that checks gas as it does.
                Outcome plain = ChecksEveryCharge(table) ? checkingPlain : deferringPlain;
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
                Table.ChargeCheckedNoTrace => _chargeCheckedNoTrace,
                Table.ChargeCheckedNoTraceCancelable => _chargeCheckedNoTraceCancelable,
                Table.ChargeCheckedPlainNoTrace => _chargeCheckedPlainNoTrace,
                Table.ChargeCheckedPlainNoTraceCancelable => _chargeCheckedPlainNoTraceCancelable,
                _ => _vm.GetOpcodeHandlers<OnFlag, OffFlag>(),
            };
            if (countFallbacks)
            {
                handlers = (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[])handlers.Clone();
                _fastLoad = (nint)handlers[MLOAD];
                _fastStore = (nint)handlers[MSTORE];
                _fastStoreByte = (nint)handlers[MSTORE8];
                handlers[MLOAD] =
                    (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>)(
                        delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&ObserveLoadHandler;
                handlers[MSTORE] =
                    (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>)(
                        delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&ObserveStoreHandler;
                handlers[MSTORE8] =
                    (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>)(
                        delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&ObserveStoreByteHandler;
                if (_vm.Spec.MCopyIncluded)
                {
                    _fastCopy = (nint)handlers[MCOPY];
                    handlers[MCOPY] =
                        (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>)(
                            delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&ObserveCopyHandler;
                }
                _fallbacks = 0;
            }

            bool cancelable = table is Table.NoTraceCancelable or Table.PlainNoTraceCancelable
                or Table.ChargeCheckedNoTraceCancelable or Table.ChargeCheckedPlainNoTraceCancelable;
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
