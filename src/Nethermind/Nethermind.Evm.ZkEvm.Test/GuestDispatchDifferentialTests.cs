// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.ZkEvm.Test;

/// <summary>Runs programs through the guest's untraced table, and through its cancelable and traced ones for reference.</summary>
/// <remarks>
/// Untraced dispatch carries the remaining gas and the stack head in registers, pays checked bodies' charges and tests
/// their stack bounds itself, skips POP's body, and runs the guest handlers, which fuse common opcode sequences. The
/// cancelable table dispatches the same way through the shared handlers only, and the traced one hands the unchecked
/// bodies the frame's stack and gas policy, so they do their own charges and tests. All must reach the same outcome -
/// fault, gas, program counter, stack and memory - on every input, so the programs lean on the shapes the guest handlers
/// fuse and on the limits dispatch tests: gas that runs out inside a fused step, stacks at the limit, destinations the
/// bitmap does or does not hold yet, and immediates cut short by the end of the code. Opcodes that need a world state,
/// and KECCAK256, which a ZK_EVM test process cannot hash, run as INVALID in every table.
/// </remarks>
public partial class GuestDispatchDifferentialTests
{
    private const int ProgramsPerSeed = 1500;

    private static readonly ConcurrentDictionary<(Table, IReleaseSpec), nint[]> SharedTables = new();

    private static readonly ConcurrentDictionary<(Table, IReleaseSpec, bool, bool, bool, bool, bool, bool), nint[]> PairedTables = new();

    private static readonly IReleaseSpec ReleaseSpec = Osaka.Instance;

    /// <summary>Forks either side of the gates on the opcodes the guest handlers cover, and the next one.</summary>
    /// <remarks>The guest installs its handlers on every spec, so a fork that gates or reprices one of them has to be here.</remarks>
    private static readonly IReleaseSpec[] Forks = [Byzantium.Instance, Constantinople.Instance, Shanghai.Instance, ReleaseSpec, Amsterdam.Instance];
    private static readonly IReleaseSpec[] StorageLoadForks = [ReleaseSpec, Amsterdam.Instance];
    // Both sides of EIP-3529, which changed the refunds the guest SSTORE handler grants, and EIP-8038, which changed its charges.
    private static readonly IReleaseSpec[] StorageWriteForks = [Berlin.Instance, ReleaseSpec, Amsterdam.Instance];
    private static readonly IReleaseSpec[] BlobHashForks = [Shanghai.Instance, ReleaseSpec];
    private static readonly BlockHeader Header = new(Hash256.Zero, Hash256.Zero, Address.Zero, UInt256.Zero, 1, 30_000_000, 1, []);
    // Differs from the caller and the beneficiary, so a read of the wrong account fails.
    private static readonly Address BalanceOwner = new("0x00000000000000000000000000000000000000aa");
    // Dead in a world state that holds a balance, so a call that moves value to it charges a new account (EIP-8037).
    private static readonly Address DeadAccount = new("0x00000000000000000000000000000000000000dd");

    public enum Table { Untraced, Cancelable, Traced }

    [TestCase("5b", "600101615b01505b61000056", 70, 1, false)]
    [TestCase("5b", "600101615b01505b61000056", 0, 1, false)]
    [TestCase("5b", "600101615b01505b61000056", 70, 0, false)]
    [TestCase("5b", "600101615b01505b61000056", 70, 1022, false)]
    [TestCase("5b", "600101615b01505b61000056", 70, 1023, false)]
    [TestCase("5b", "600101615b01505b61000056", 70, 1, true)]
    [TestCase("5b", "7fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff0161010001600056", 70, 1, false)]
    [TestCase("5b", "600101600056", 0x0100, 1, false, 1000UL)] // A bound with a non-zero high byte.
    [TestCase("6003565b", "600101600356", 70, 1, false)] // The loop head is analyzed before the guard first runs.
    [TestCase("6003565b", "605b50600d56", 70, 1, false)] // Back-edge into a PUSH immediate.
    [TestCase("6003565b", "6001015b600f56", 70, 1, false)] // Back-edge to a different JUMPDEST.
    [TestCase("605b", "600101600156", 70, 1, false)] // The byte just before the guard is PUSH data.
    [TestCase("5b", "600102600056", 70, 1, false)] // A non-additive update.
    [TestCase("5b", "8050600056", 70, 1, false)] // A body that opens with neither a PUSH nor a JUMPDEST.
    [TestCase("6003565b", "7f", 70, 1, false)] // A truncated PUSH.
    public void Additive_gas_loops_match_the_shared_handlers(string prefixHex, string bodyHex, int bound, int head, bool badExit, ulong maxGas = 256)
    {
        byte[] prefix = Convert.FromHexString(prefixHex);
        byte[] body = Convert.FromHexString(bodyHex);
        byte exit = badExit ? byte.MaxValue : (byte)(prefix.Length + 8 + body.Length);
        byte[] code = [.. prefix, (byte)Instruction.PUSH2, (byte)(bound >> 8), (byte)bound, (byte)Instruction.GAS, (byte)Instruction.LT,
            (byte)Instruction.PUSH1, exit, (byte)Instruction.JUMPI, .. body, (byte)Instruction.JUMPDEST, (byte)Instruction.STOP];
        for (ulong gas = 0; gas <= maxGas; gas++)
        {
            Outcome actual = Run(gas, [], head, new CodeInfo(code), Table.Untraced);
            Outcome reference = Run(gas, [], head, new CodeInfo(code), Table.Traced);
            Assert.That(Matches(actual, reference), Is.True, $"gas {gas}\n{actual}\n{reference}");
        }
    }

    [Test]
    public void Additive_gas_loop_carries_across_limbs_and_wraps_the_counter()
    {
        UInt256 increment = new(ulong.MaxValue, ulong.MaxValue, 0, ulong.MaxValue);
        byte[] code = [(byte)Instruction.PUSH32, .. UInt256.MaxValue.ToBigEndian(), (byte)Instruction.JUMPDEST,
            (byte)Instruction.PUSH2, 0, 100, (byte)Instruction.GAS, (byte)Instruction.LT, (byte)Instruction.PUSH1, 0, (byte)Instruction.JUMPI,
            (byte)Instruction.PUSH32, .. increment.ToBigEndian(), (byte)Instruction.ADD, (byte)Instruction.PUSH1, 2, (byte)Instruction.ADD,
            (byte)Instruction.PUSH1, 33, (byte)Instruction.JUMP, (byte)Instruction.JUMPDEST, (byte)Instruction.PUSH1, 0,
            (byte)Instruction.MSTORE, (byte)Instruction.STOP];
        code[40] = (byte)(code.Length - 5);
        const ulong gas = 10_000;
        // The first guard starts at 9996. Each iteration costs 45 and the guard reads gas after spending 5.
        // Iteration 220 starts at 141 and passes. The next starts at 96 and exits.
        const int iterations = 220;
        UInt256 expected = UInt256.MaxValue + (increment + 2) * iterations;
        Outcome untraced = Run(gas, [], 0, new CodeInfo(code), Table.Untraced);
        Outcome traced = Run(gas, [], 0, new CodeInfo(code), Table.Traced);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(untraced, Is.EqualTo(traced));
            Assert.That(untraced.Exception, Is.EqualTo(EvmExceptionType.Stop));
            Assert.That(untraced.Memory, Is.EqualTo(Convert.ToHexString(expected.ToBigEndian())));
            Assert.That(untraced.GasLeft, Is.EqualTo(65));
        }
    }

    [Test]
    public void Self_balance_matches_the_shared_handlers([ValueSource(nameof(Forks))] IReleaseSpec spec,
        [Values(0, 1022, 1023, 1024)] int head)
    {
        UInt256 balance = new(0x0102030405060708, 0x1112131415161718, 0x2122232425262728, 0x3132333435363738);
        byte[][] programs =
        [
            [(byte)Instruction.SELFBALANCE, (byte)Instruction.STOP],
            [(byte)Instruction.SELFBALANCE, (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE, (byte)Instruction.STOP]
        ];
        foreach (byte[] code in programs)
            for (ulong gas = 0; gas <= 14; gas++)
            {
                Outcome actual = Run(gas, [], head, new CodeInfo(code), Table.Untraced, spec, balance: balance);
                Outcome expected = Run(gas, [], head, new CodeInfo(code), Table.Traced, spec, balance: balance);
                Assert.That(Matches(actual, expected), Is.True, $"head {head} gas {gas}\n{actual}\n{expected}");
            }

        // The fallback runs the shared body too, so only the table shows that the guest handler is installed.
        Assert.That(VirtualMachine<EthereumGasPolicy>.ReadsSelfBalanceThroughGuestHandlerForTests(spec), Is.EqualTo(spec.SelfBalanceOpcodeEnabled));

        if (head == 0 && spec.SelfBalanceOpcodeEnabled)
        {
            Outcome complete = Run(14, [], head, new CodeInfo(programs[1]), Table.Untraced, spec, balance: balance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(complete.Exception, Is.EqualTo(EvmExceptionType.Stop));
                Assert.That(complete.Memory, Is.EqualTo(Convert.ToHexString(balance.ToBigEndian())));
            }
        }
    }

    private static readonly Instruction[] ContextOpcodes =
    [
        Instruction.COINBASE, Instruction.TIMESTAMP, Instruction.NUMBER, Instruction.PREVRANDAO,
        Instruction.GASLIMIT, Instruction.CHAINID, Instruction.BASEFEE, Instruction.BLOBBASEFEE, Instruction.SLOTNUM,
        Instruction.ADDRESS, Instruction.ORIGIN, Instruction.CALLER, Instruction.CALLVALUE, Instruction.GASPRICE
    ];

    [Test]
    public void Context_words_match_the_shared_handlers(
        [ValueSource(nameof(ContextOpcodes))] Instruction opcode,
        [ValueSource(nameof(Forks))] IReleaseSpec spec,
        [Values] bool optionalFields)
    {
        UInt256 word = new(0x0102030405060708, 0x1112131415161718, 0x2122232425262728, 0x3132333435363738);
        Address coinbase = new("0x0102030405060708090a0b0c0d0e0f1011121314");
        BlockHeader header = new(Hash256.Zero, Hash256.Zero, coinbase, word, 0x123456789, 0x23456789a, 0x3456789ab, [])
        {
            IsPostMerge = optionalFields,
            MixHash = new Hash256((word + 1).ToBigEndian()),
            BaseFeePerGas = word + 2,
            ExcessBlobGas = optionalFields ? 0UL : null,
            SlotNumber = optionalFields ? 0x456789abcUL : null
        };
        BlockExecutionContext context = new(header, spec, word + 3);
        byte[] code = [(byte)opcode, (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE, (byte)Instruction.STOP];
        foreach (byte[] program in (byte[][])[[(byte)opcode, (byte)Instruction.STOP], code])
            foreach (int head in (int[])[0, 1022, 1023, 1024])
                for (ulong gas = 0; gas <= 11; gas++)
                {
                    Outcome actual = Run(gas, [], head, new CodeInfo(program), Table.Untraced, spec, context: context);
                    Outcome expected = Run(gas, [], head, new CodeInfo(program), Table.Traced, spec, context: context);
                    Assert.That(Matches(actual, expected), Is.True, $"{opcode} head {head} gas {gas}\n{actual}\n{expected}");
                }

        Outcome complete = Run(11, [], 0, new CodeInfo(code), Table.Untraced, spec, context: context);
        bool installed = opcode switch
        {
            Instruction.CHAINID => spec.ChainIdOpcodeEnabled,
            Instruction.BASEFEE => spec.BaseFeeEnabled,
            Instruction.BLOBBASEFEE => spec.BlobBaseFeeEnabled,
            Instruction.SLOTNUM => spec.IsEip7843Enabled,
            _ => true
        };
        bool enabled = installed && (opcode is not Instruction.BLOBBASEFEE || optionalFields);
        UInt256 value = opcode switch
        {
            Instruction.COINBASE => new UInt256(coinbase.Bytes, isBigEndian: true),
            Instruction.TIMESTAMP => header.Timestamp,
            Instruction.NUMBER => header.Number,
            Instruction.PREVRANDAO => optionalFields ? word + 1 : word,
            Instruction.GASLIMIT => header.GasLimit,
            Instruction.CHAINID => BlockchainIds.Mainnet,
            Instruction.BASEFEE => word + 2,
            Instruction.BLOBBASEFEE => word + 3,
            Instruction.SLOTNUM => header.SlotNumber.GetValueOrDefault(),
            Instruction.ADDRESS => new UInt256(ContextAccount.Bytes, isBigEndian: true),
            Instruction.ORIGIN => new UInt256(ContextOrigin.Bytes, isBigEndian: true),
            Instruction.CALLER => new UInt256(ContextCaller.Bytes, isBigEndian: true),
            Instruction.CALLVALUE => ContextCallValue,
            _ => ContextGasPrice
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(complete.Exception, Is.EqualTo(enabled ? EvmExceptionType.Stop : EvmExceptionType.BadInstruction));
            if (enabled) Assert.That(complete.Memory, Is.EqualTo(Convert.ToHexString(value.ToBigEndian())));
            Assert.That(VirtualMachine<EthereumGasPolicy>.PushesContextWordThroughGuestHandlerForTests(spec, opcode), Is.EqualTo(installed));
        }
    }

    /// <remarks>
    /// Every word the fork has of those the block, the transaction and the frame hold, each with distinct bytes in every limb
    /// it fills, pushed in one program at stack heads that leave room for all, some, one or none of them, at every gas up to the program's need.
    /// </remarks>
    [Test]
    public void Context_word_sequences_match_the_shared_handlers([ValueSource(nameof(Forks))] IReleaseSpec spec, [Values(0, 1018, 1023, 1024)] int head)
    {
        UInt256 word = new(0x0102030405060708, 0x1112131415161718, 0x2122232425262728, 0x3132333435363738);
        BlockHeader header = new(Hash256.Zero, Hash256.Zero, new Address("0x0102030405060708090a0b0c0d0e0f1011121314"), word,
            0x123456789, 0x23456789a, 0x3456789ab, [])
        {
            IsPostMerge = true,
            MixHash = new Hash256((word + 1).ToBigEndian()),
            BaseFeePerGas = word + 2,
            ExcessBlobGas = 0,
            SlotNumber = 0x456789abc
        };
        BlockExecutionContext context = new(header, spec, word + 3);
        Instruction[] words =
        [
            Instruction.ADDRESS, Instruction.ORIGIN, Instruction.CALLER, Instruction.CALLVALUE, Instruction.GASPRICE,
            Instruction.COINBASE, Instruction.TIMESTAMP, Instruction.NUMBER, Instruction.PREVRANDAO, Instruction.GASLIMIT,
            .. spec.ChainIdOpcodeEnabled ? [Instruction.CHAINID] : (Instruction[])[],
            .. spec.BaseFeeEnabled ? [Instruction.BASEFEE] : (Instruction[])[],
            .. spec.BlobBaseFeeEnabled ? [Instruction.BLOBBASEFEE] : (Instruction[])[],
            .. spec.IsEip7843Enabled ? [Instruction.SLOTNUM] : (Instruction[])[],
        ];
        byte[] code = [.. words.Select(static opcode => (byte)opcode), (byte)Instruction.STOP];
        const ulong ample = 1_000;
        ulong needed = ample - Run(ample, [], head, new CodeInfo(code), Table.Traced, spec, context: context).GasLeft;

        List<string> mismatches = [];
        for (ulong gas = 0; gas <= needed; gas++)
        {
            Outcome untraced = Run(gas, [], head, new CodeInfo(code), Table.Untraced, spec, context: context);
            Outcome traced = Run(gas, [], head, new CodeInfo(code), Table.Traced, spec, context: context);
            if (!Matches(untraced, traced) && mismatches.Count < 5)
                mismatches.Add($"gas {gas}\n untraced {untraced}\n traced   {traced}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    /// <remarks>
    /// A frame with its own address, caller and value reads its ADDRESS and CALLER, calls a child that returns its ADDRESS,
    /// CALLER, CALLVALUE, ORIGIN and GASPRICE, then stores its own ADDRESS, CALLER and CALLVALUE. The child runs nested in the
    /// caller's dispatch chain, so a word read from the wrong frame, or kept from the other frame's read, shows in the child's
    /// words, or in the caller's words after the child returns.
    /// </remarks>
    [Test]
    public void Frame_words_follow_nested_frames([Values(Instruction.CALL, Instruction.DELEGATECALL, Instruction.STATICCALL)] Instruction call)
    {
        Address child = ContextAddress(0xb0);
        const byte childOutputSize = 5 * EvmStack.WordSize;
        byte[] childCode =
        [
            .. StoreWords([Instruction.ADDRESS, Instruction.CALLER, Instruction.CALLVALUE, Instruction.ORIGIN, Instruction.GASPRICE], 0),
            (byte)Instruction.PUSH1, childOutputSize, (byte)Instruction.PUSH0, (byte)Instruction.RETURN
        ];
        byte[] parentCode =
        [
            (byte)Instruction.ADDRESS, (byte)Instruction.CALLER, (byte)Instruction.POP, (byte)Instruction.POP,
            (byte)Instruction.PUSH1, childOutputSize, (byte)Instruction.PUSH0, (byte)Instruction.PUSH0, (byte)Instruction.PUSH0,
            .. call is Instruction.CALL ? [(byte)Instruction.PUSH0] : (byte[])[],
            (byte)Instruction.PUSH20, .. child.Bytes, (byte)Instruction.GAS, (byte)call, (byte)Instruction.POP,
            .. StoreWords([Instruction.ADDRESS, Instruction.CALLER, Instruction.CALLVALUE], childOutputSize),
            (byte)Instruction.PUSH2, 1, 0, (byte)Instruction.PUSH0, (byte)Instruction.RETURN
        ];

        GuestTransactionVirtualMachine vm = new(childCode, ContextOrigin, ContextGasPrice);
        byte[] output = vm.Call(parentCode, 1_000_000, ContextAccount, ContextCaller, ContextCallValue);

        (Address account, Address caller, UInt256 value) = call is Instruction.DELEGATECALL
            ? (ContextAccount, ContextCaller, ContextCallValue)
            : (child, ContextAccount, UInt256.Zero);
        UInt256[] expected =
        [
            AddressWord(account), AddressWord(caller), value, AddressWord(ContextOrigin), ContextGasPrice,
            AddressWord(ContextAccount), AddressWord(ContextCaller), ContextCallValue
        ];
        Assert.That(Convert.ToHexString(output), Is.EqualTo(string.Concat(expected.Select(static word => Convert.ToHexString(word.ToBigEndian())))));
    }

    /// <remarks>
    /// A frame calls a child that returns its ADDRESS and CALLER, then delegates to it, so the second child frame runs in
    /// the environment the VM keeps at that call depth, whose limbs the first one kept for another account and caller.
    /// </remarks>
    [Test]
    public void Frame_words_follow_reused_environments()
    {
        Address child = ContextAddress(0xb0);
        const byte childOutputSize = 2 * EvmStack.WordSize;
        byte[] childCode =
        [
            .. StoreWords([Instruction.ADDRESS, Instruction.CALLER], 0),
            (byte)Instruction.PUSH1, childOutputSize, (byte)Instruction.PUSH0, (byte)Instruction.RETURN
        ];
        byte[] parentCode =
        [
            .. CallChild(Instruction.CALL, 0),
            .. CallChild(Instruction.DELEGATECALL, childOutputSize),
            (byte)Instruction.PUSH1, 2 * childOutputSize, (byte)Instruction.PUSH0, (byte)Instruction.RETURN
        ];

        GuestTransactionVirtualMachine vm = new(childCode, ContextOrigin, ContextGasPrice);
        byte[] output = vm.Call(parentCode, 1_000_000, ContextAccount, ContextCaller, ContextCallValue);

        UInt256[] expected = [AddressWord(child), AddressWord(ContextAccount), AddressWord(ContextAccount), AddressWord(ContextCaller)];
        Assert.That(Convert.ToHexString(output), Is.EqualTo(string.Concat(expected.Select(static word => Convert.ToHexString(word.ToBigEndian())))));

        byte[] CallChild(Instruction call, byte outputOffset) =>
        [
            (byte)Instruction.PUSH1, childOutputSize, (byte)Instruction.PUSH1, outputOffset, (byte)Instruction.PUSH0, (byte)Instruction.PUSH0,
            .. call is Instruction.CALL ? [(byte)Instruction.PUSH0] : (byte[])[],
            (byte)Instruction.PUSH20, .. child.Bytes, (byte)Instruction.GAS, (byte)call, (byte)Instruction.POP
        ];
    }

    /// <remarks>
    /// COINBASE runs twice on one VM, the second time from the limbs the first one kept. A block of the same fork with
    /// another beneficiary, which differs in every limb, follows, so limbs kept for the first beneficiary show.
    /// </remarks>
    [Test]
    public void Coinbase_follows_the_block_context()
    {
        Address[] beneficiaries = [ContextAddress(0xc0), ContextAddress(0xe0)];
        byte[] code =
        [
            .. StoreWords([Instruction.COINBASE, Instruction.COINBASE], 0),
            (byte)Instruction.PUSH1, 2 * EvmStack.WordSize, (byte)Instruction.PUSH0, (byte)Instruction.RETURN
        ];
        GuestTransactionVirtualMachine vm = new(code, ContextOrigin, ContextGasPrice);

        foreach (Address beneficiary in beneficiaries)
        {
            vm.SetBlockExecutionContext(new BlockExecutionContext(
                new BlockHeader(Hash256.Zero, Hash256.Zero, beneficiary, UInt256.Zero, 1, 60_000_000, 1, []), Osaka.Instance));
            byte[] output = vm.Call(code, 1_000_000, ContextAccount, ContextCaller, ContextCallValue);

            string word = Convert.ToHexString(AddressWord(beneficiary).ToBigEndian());
            Assert.That(Convert.ToHexString(output), Is.EqualTo(word + word), beneficiary.ToString());
        }
    }

    private static UInt256 AddressWord(Address address) => new(address.Bytes, isBigEndian: true);

    /// <summary>Code that stores <paramref name="words"/> in consecutive memory words from <paramref name="offset"/>.</summary>
    private static IEnumerable<byte> StoreWords(Instruction[] words, byte offset) =>
        words.SelectMany((opcode, i) => (byte[])[(byte)opcode, (byte)Instruction.PUSH1, (byte)(offset + i * EvmStack.WordSize), (byte)Instruction.MSTORE]);

    /// <param name="WorldStateCalls">The world-state calls the run made, in order, with their arguments.</param>
    /// <param name="Logs">The logs the frame holds at the end, in order.</param>
    private readonly record struct Outcome(
        EvmExceptionType Exception, ulong GasLeft, nint Pc, nint Head, string Stack, string Memory, ulong MemorySize, EthereumGasPolicy Policy, long Refund,
        string WorldStateCalls, string Logs);

    private static string LogText(LogEntry log) =>
        $"{log.Address} [{string.Join(", ", log.Topics.Select(static topic => topic.ToString()))}] {Convert.ToHexString(log.Data)}";

    [Test]
    public void Random_programs_match_the_shared_handlers([ValueSource(nameof(Forks))] IReleaseSpec spec, [Range(0, 7)] int seed)
    {
        List<string> mismatches = [];
        for (int i = 0; i < ProgramsPerSeed && mismatches.Count < 5; i++)
        {
            Random random = new(seed * 1_000_003 + i);
            byte[] code = Generate(random);
            byte[] input = new byte[random.Next(0, 90)];
            random.NextBytes(input);
            ulong gas = (ulong)(random.Next(4) switch { 0 => random.Next(0, 60), 1 => random.Next(0, 400), 2 => random.Next(0, 3000), _ => random.Next(0, 40000) });
            int head = random.Next(10) switch { 0 => 1024, 1 => 1023, 2 => 1022, 3 => 1021, 4 => random.Next(0, 3), _ => random.Next(6, 24) };

            // One code info per table across the passes, so later passes see the bitmap the earlier ones left.
            CodeInfo untracedInfo = new(code);
            CodeInfo cancelableInfo = new(code);
            CodeInfo tracedInfo = new(code);
            for (int pass = 0; pass < 4; pass++)
            {
                if (pass >= 2)
                {
                    // Gas boundaries: exactly what a fresh run uses, then one short of it.
                    Outcome fresh = Run(gas, input, head, new CodeInfo(code), Table.Traced, spec);
                    if (IsFault(fresh.Exception)) break;
                    ulong used = gas - fresh.GasLeft;
                    gas = used - Math.Min(used, (ulong)(pass - 2));
                }

                Outcome untraced = Run(gas, input, head, untracedInfo, Table.Untraced, spec);
                Outcome cancelable = Run(gas, input, head, cancelableInfo, Table.Cancelable, spec);
                Outcome traced = Run(gas, input, head, tracedInfo, Table.Traced, spec);
                if (!Matches(untraced, cancelable) || !Matches(untraced, traced))
                    mismatches.Add($"program {i} pass {pass} gas {gas} head {head} code {Convert.ToHexString(code)} input {Convert.ToHexString(input)}\n untraced   {untraced}\n cancelable {cancelable}\n traced     {traced}");
            }
        }

        Assert.That(mismatches, Is.Empty);
    }

    [Test]
    public void Gas_observes_the_charges_of_preceding_opcodes([Values] Table table)
    {
        // Checked, fixed-cost and full-policy (MSTORE) bodies charge gas that dispatch carries by value between handlers,
        // and the execution gas is all they may change in the frame's policy.
        byte[] code =
        [
            (byte)Instruction.PUSH1, 1, (byte)Instruction.PUSH1, 2, (byte)Instruction.ADD,
            (byte)Instruction.PUSH1, 11, (byte)Instruction.JUMPI, (byte)Instruction.INVALID, (byte)Instruction.INVALID, (byte)Instruction.INVALID,
            (byte)Instruction.JUMPDEST, (byte)Instruction.PUSH2, 0, 16, (byte)Instruction.JUMP,
            (byte)Instruction.JUMPDEST, (byte)Instruction.PUSH0, (byte)Instruction.PUSH0, (byte)Instruction.MSTORE, (byte)Instruction.GAS
        ];
        const ulong gas = 100_000;
        const ulong charged = 6 * GasCostOf.VeryLow + GasCostOf.High + GasCostOf.Mid + 2 * GasCostOf.JumpDest + 3 * GasCostOf.Base + GasCostOf.Memory;
        EthereumGasPolicy initial = EthereumGasPolicy.FromULong(gas) with
        {
            StateReservoir = 13,
            StateGasUsed = 23,
            StateGasSpill = 31,
            StateGasSpillRefunded = 7,
            IndependentStatePool = true,
        };

        Outcome outcome = Run(gas, [], 0, new CodeInfo(code), table, initial: initial);
        byte[] pushLeft = [(byte)Instruction.PUSH8, .. ((UInt256)(gas - charged)).ToBigEndian()[^8..]];
        Outcome pushed = Run(gas, [], 0, new CodeInfo(pushLeft), table);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.Stop));
            Assert.That(outcome.Policy, Is.EqualTo(initial with { Value = gas - charged }));
            Assert.That(outcome.Head, Is.EqualTo((nint)1));
            Assert.That(outcome.Stack, Is.EqualTo(pushed.Stack));
        }
    }

    /// <remarks>
    /// The guest's handlers charge these opcodes untested, so with too little gas they would run on to the end of the
    /// code. A frame with less gas than its code has bytes must stop where the shared handlers stop; with at least that
    /// much it may run on, and pays for every opcode it runs past the shortfall.
    /// </remarks>
    [Test]
    public void Frame_with_less_gas_than_code_stops_where_the_shared_handlers_stop(
        [Values(0UL, 1UL, 100UL, UntestedRunLength - 1UL, (ulong)UntestedRunLength)] ulong gas)
    {
        byte[] code = UntestedTail();
        (EvmExceptionType exception, nint pc, _) = RunFrame(code, gas);
        Outcome shared = Run(gas, [], 0, new CodeInfo(code), Table.Cancelable);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception, Is.EqualTo(EvmExceptionType.OutOfGas));
            Assert.That(pc, gas < UntestedRunLength ? Is.EqualTo(shared.Pc) : Is.EqualTo((nint)UntestedRunLength));
        }
    }

    /// <remarks>
    /// The caller's chain chose its handlers before the call. Under EIP-150 the caller keeps only a 64th of its gas,
    /// so after a nested call it must continue on the handlers that gas allows, as the frame loop would choose them.
    /// </remarks>
    [Test]
    public void Caller_continues_a_nested_call_on_the_handlers_its_gas_allows(
        [Values(Instruction.CALL, Instruction.CALLCODE, Instruction.STATICCALL, Instruction.DELEGATECALL)] Instruction op,
        [Values(0, 7, 15, 16)] int callDepth,
        [Values] bool retainsGas)
    {
        byte[] call = NestedCall(op);
        byte[] code = [.. call, .. UntestedTail()];
        ulong retainedGas = (ulong)code.Length - (retainsGas ? 0UL : 1UL);
        // EIP-150 retains floor(available / 64): test exactly the code length and one gas below it.
        ulong gas = retainedGas * 64 + CallCost(call, callDepth);
        bool nests = callDepth < 16;

        (EvmExceptionType exception, nint pc, ulong remainingGas) = RunFrame(code, gas, callDepth, InvalidCallee());

        if (nests)
        {
            Outcome shared = Run(retainedGas, [], 0, new CodeInfo(UntestedTail()), Table.Cancelable);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exception, Is.EqualTo(EvmExceptionType.OutOfGas));
                Assert.That(pc, Is.EqualTo(retainsGas ? code.Length : call.Length + shared.Pc));
                Assert.That(remainingGas, Is.Zero);
            }
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exception, Is.EqualTo(EvmExceptionType.Suspend));
                Assert.That(pc, Is.EqualTo((nint)call.Length));
                Assert.That(remainingGas, Is.EqualTo(retainedGas));
            }
        }
    }

    /// <remarks>
    /// A frame with less gas than its code has bytes runs on the shared handlers, and a nested call leaves it no more gas
    /// than it had, so it continues on them.
    /// </remarks>
    [Test]
    public void Caller_on_the_shared_handlers_continues_a_nested_call_on_them(
        [Values(Instruction.CALL, Instruction.CALLCODE, Instruction.STATICCALL, Instruction.DELEGATECALL)] Instruction op)
    {
        const ulong retainedGas = 10;
        byte[] call = NestedCall(op);
        ulong gas = retainedGas * 64 + CallCost(call, 0);
        byte[] tail = UntestedTail((int)(gas + 1) & ~1);

        (EvmExceptionType exception, nint pc, ulong remainingGas) = RunFrame([.. call, .. tail], gas, 0, InvalidCallee());

        Outcome shared = Run(retainedGas, [], 0, new CodeInfo(tail), Table.Cancelable);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception, Is.EqualTo(EvmExceptionType.OutOfGas));
            Assert.That(pc, Is.EqualTo(call.Length + shared.Pc));
            Assert.That(remainingGas, Is.Zero);
        }
    }

    /// <remarks>
    /// The caller stays on the guest's handlers through a first call whose callee runs on the shared handlers. After a
    /// second call it has less gas than its code has bytes, so it must leave them, which it decides only if the first
    /// call restored that its chain does not run on the shared handlers.
    /// </remarks>
    [Test]
    public void Caller_tests_its_gas_after_a_callee_on_the_shared_handlers(
        [Values(Instruction.CALL, Instruction.CALLCODE, Instruction.STATICCALL, Instruction.DELEGATECALL)] Instruction op)
    {
        const ushort forwardedGas = 10;
        byte[] call = NestedCall(op, forwardedGas);
        byte[] tail = UntestedTail();
        byte[] code = [.. call, .. call, .. tail];
        ulong firstCallCost = CallCost(call, 0);
        ulong secondCallCost = CallCost([.. call, .. call], 0) - firstCallCost;
        // The callee runs out of the gas it gets, so the caller keeps exactly its code length after the first call.
        ulong gas = firstCallCost + forwardedGas + (ulong)code.Length;
        ulong retainedGas = (ulong)code.Length - secondCallCost - forwardedGas;

        (EvmExceptionType exception, nint pc, ulong remainingGas) = RunFrame(code, gas, 0, Repository(new CodeInfo(UntestedTail())));

        Outcome shared = Run(retainedGas, [], 0, new CodeInfo(tail), Table.Cancelable);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception, Is.EqualTo(EvmExceptionType.OutOfGas));
            Assert.That(pc, Is.EqualTo(2 * call.Length + shared.Pc));
            Assert.That(remainingGas, Is.Zero);
        }
    }

    private static byte[] NestedCall(Instruction op, ushort gas = ushort.MaxValue) =>
    [
        (byte)Instruction.PUSH0, (byte)Instruction.PUSH0,
        (byte)Instruction.PUSH0, (byte)Instruction.PUSH0,
        .. op is Instruction.CALL or Instruction.CALLCODE ? new byte[] { (byte)Instruction.PUSH0 } : [],
        (byte)Instruction.PUSH20, .. new Address("0x00000000000000000000000000000000000000bb").Bytes,
        (byte)Instruction.PUSH2, (byte)(gas >> 8), (byte)gas, (byte)op
    ];

    /// <summary>What <paramref name="call"/> charges, as a call to empty code forwards no gas that is not returned.</summary>
    private static ulong CallCost(byte[] call, int callDepth)
    {
        const ulong ample = 100_000;
        return ample - RunFrame(call, ample, callDepth, Repository(CodeInfo.Empty)).Gas;
    }

    /// <summary>A callee that consumes all the gas it is given.</summary>
    private static ICodeInfoRepository InvalidCallee() => Repository(new CodeInfo(new byte[] { (byte)Instruction.INVALID }));

    private static ICodeInfoRepository Repository(CodeInfo code)
    {
        ICodeInfoRepository repository = Substitute.For<ICodeInfoRepository>();
        repository.GetCachedCodeInfo(Arg.Any<Address>(), Arg.Any<bool>(), Arg.Any<IReleaseSpec>(), out Arg.Any<Address?>())
            .Returns(code);
        return repository;
    }

    private static byte[] UntestedTail(int length = UntestedRunLength)
    {
        byte[] code = new byte[length];
        code[0] = (byte)Instruction.PUSH1;
        code[1] = 1;
        for (int i = 2; i < code.Length; i += 2)
        {
            code[i] = (byte)Instruction.DUP1;
            code[i + 1] = (byte)Instruction.POP;
        }
        return code;
    }

    private static unsafe (EvmExceptionType Exception, nint Pc, ulong Gas) RunFrame(
        byte[] code, ulong gas, int callDepth = 0, ICodeInfoRepository? repository = null)
    {
        DispatchingVirtualMachine vm = new(ReleaseSpec);
        if (repository is not null)
        {
            vm.UseCodeInfoRepository(repository);
        }
        vm.PrepareFrameHandlersForTests();
        Type type = typeof(VirtualMachine<EthereumGasPolicy>);
        RunFrameCode run = type.GetMethod("RunFrameCode", BindingFlags.NonPublic | BindingFlags.Instance)!
            .MakeGenericMethod(typeof(OffFlag), typeof(OffFlag)).CreateDelegate<RunFrameCode>(vm);

        CodeInfo codeInfo = new(code);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, Address.Zero, Address.Zero, null, callDepth, UInt256.Zero, Array.Empty<byte>());
        using VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(gas), ExecutionType.TRANSACTION, env, new StackAccessTracker(), default, false);
        vm.Enter(frame);
        // Pin the buffer before deriving its aligned stack base; the extra words cover alignment and the top slot.
        byte[] stackBytes = GC.AllocateArray<byte>((EvmStack.MaxStackSize + 2) * EvmStack.WordSize, pinned: true);
        int alignment = (int)((nuint)Unsafe.AsPointer(ref stackBytes[0]) & (EvmStack.WordSize - 1));
        EvmStack stack = new(0, vm.Tracer, ref stackBytes[alignment == 0 ? 0 : EvmStack.WordSize - alignment], codeInfo.ExecutionCodeSpan, codeInfo);
        nint pc = 0;
        EvmExceptionType exception = run(ref stack, ref frame.Gas, ref pc);

        if (vm.ReturnData is VmState<EthereumGasPolicy> child) child.Dispose();
        return (exception, pc, EthereumGasPolicy.GetRemainingGas(in frame.Gas));
    }

    private const int UntestedRunLength = 400;

    private delegate EvmExceptionType RunFrameCode(ref EvmStack stack, ref EthereumGasPolicy gas, ref nint programCounter);

    /// <remarks>Without the fused entry, the pair tests below would only compare the shared handlers with themselves.</remarks>
    [Test]
    public void Pairing_installs_fused_handlers_only_for_guest_handlers([Values] Table table)
    {
        nint[] handlers = SharedHandlers(table, ReleaseSpec);
        nint[] paired = VirtualMachine<EthereumGasPolicy>.PairHandlers(handlers);
        const int swap1Pop = VirtualMachine<EthereumGasPolicy>.FollowerHandlersLength + ((int)Instruction.SWAP1 | (int)Instruction.POP << 8);
        const int push1Add = (int)Instruction.ADD;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(paired[swap1Pop] != handlers[(int)Instruction.SWAP1], Is.EqualTo(table == Table.Untraced));
            Assert.That(paired[push1Add] != handlers[(int)Instruction.PUSH1], Is.EqualTo(table == Table.Untraced));
        }
    }

    /// <remarks>
    /// Handlers that have read the next opcode alone, and dispatch on a jump's taken or fall-through byte, index the
    /// paired table by that byte, so an opcode followed by STOP must hold the opcode's own handler; a PUSH1 re-reads
    /// the code to find its follower.
    /// </remarks>
    [Test]
    public void Opcodes_followed_by_STOP_keep_their_own_handlers([Values] Table table)
    {
        nint[] handlers = SharedHandlers(table, ReleaseSpec);
        nint[] paired = VirtualMachine<EthereumGasPolicy>.PairHandlers(handlers);
        List<Instruction> fused = [];
        for (int opcode = 0; opcode < handlers.Length; opcode++)
        {
            if (opcode != (int)Instruction.PUSH1 && paired[VirtualMachine<EthereumGasPolicy>.FollowerHandlersLength + opcode] != handlers[opcode])
                fused.Add((Instruction)opcode);
        }

        Assert.That(fused, Is.Empty);
    }

    /// <remarks>A filtering tracer's table is refilled in place when its mask changes, so the paired table has to follow.</remarks>
    [Test]
    public unsafe void Paired_table_follows_the_instruction_filter_of_each_transaction()
    {
        DispatchingVirtualMachine vm = new(ReleaseSpec);
        FilteringTracer tracer = new();
        vm.Trace(tracer);
        Type type = typeof(VirtualMachine<EthereumGasPolicy>);
        MethodInfo prepare = type.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(static method => method.Name == "PrepareOpcodes" && method.GetGenericArguments().Length == 1)
            .MakeGenericMethod(typeof(OnFlag));
        MethodInfo pair = type.GetMethod("GetPairedHandlers", BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(typeof(OnFlag));
        FieldInfo prepared = type.GetField("_opcodeHandlers", BindingFlags.NonPublic | BindingFlags.Instance)!;
        nint tracedAdd = (nint)vm.GetOpcodeHandlers<OnFlag, OffFlag>()[(int)Instruction.ADD];
        const int addStop = VirtualMachine<EthereumGasPolicy>.FollowerHandlersLength + (int)Instruction.ADD;

        tracer.InstructionMask = UInt256.One << (int)Instruction.ADD;
        prepare.Invoke(vm, null);
        nint addTraced = ((nint[])pair.Invoke(null, [prepared.GetValue(vm)])!)[addStop];

        tracer.InstructionMask = UInt256.One << (int)Instruction.SUB;
        prepare.Invoke(vm, null);
        nint addSilent = ((nint[])pair.Invoke(null, [prepared.GetValue(vm)])!)[addStop];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(addTraced, Is.EqualTo(tracedAdd));
            Assert.That(addSilent, Is.Not.EqualTo(tracedAdd));
        }
    }

    /// <remarks>
    /// Each pair runs from stacks too short for either opcode, and full enough that a DUP overflows, with every amount
    /// of gas around the two charges, and then a third opcode, so a fused step that resumes in the wrong place shows.
    /// </remarks>
    [Test]
    public void Fused_pairs_match_the_shared_handlers_at_every_gas([ValueSource(nameof(FusedPairs))] Instruction[] pair)
    {
        List<string> mismatches = [];
        foreach (byte[] code in Programs(pair))
            foreach (int head in (int[])[0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 1022, 1023, 1024])
                for (ulong gas = 0; gas <= 12 && mismatches.Count < 5; gas++)
                {
                    Outcome untraced = Run(gas, [], head, new CodeInfo(code), Table.Untraced);
                    Outcome traced = Run(gas, [], head, new CodeInfo(code), Table.Traced);
                    if (!Matches(untraced, traced))
                        mismatches.Add($"code {Convert.ToHexString(code)} head {head} gas {gas}\n untraced {untraced}\n traced   {traced}");
                }

        Assert.That(mismatches, Is.Empty);

        // A PUSH1 takes its immediate from the byte after it, at either end of its range and in between.
        static IEnumerable<byte[]> Programs(Instruction[] pair) => pair[0] == Instruction.PUSH1
            ? [Program(pair, 0x00), Program(pair, 0x07), Program(pair, 0xff)]
            : [[(byte)pair[0], (byte)pair[1], (byte)Instruction.NOT, (byte)Instruction.STOP]];

        static byte[] Program(Instruction[] pair, byte immediate) => pair[1] == Instruction.PUSH1
            ? [(byte)Instruction.PUSH1, immediate, (byte)Instruction.PUSH1, (byte)~immediate, (byte)Instruction.NOT, (byte)Instruction.STOP]
            : [(byte)Instruction.PUSH1, immediate, (byte)pair[1], (byte)Instruction.NOT, (byte)Instruction.STOP];
    }

    /// <remarks>
    /// The masks run as one step only with the gas and stack for all of their opcodes, so each runs at every gas around
    /// the sequence's charge and at both ends of the stack, as do near misses that share only the step's leading bytes.
    /// Each also masks a word of all ones pushed before it, which the words the stack starts with never are.
    /// </remarks>
    [Test]
    public void Mask_sequences_match_the_shared_handlers([Values] bool afterAllOnes,
        [Values(
            "6001600160A01B0316",
            "6001600160001B0316",
            "6001600160FF1B0316",
            "6001600160A01B03",
            "6001600160401B03",
            "6001600160A01B0216",
            "6001600260A01B0316",
            "600160016001",
            "73FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF16",
            "73FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFE16",
            "73FFFFFFFFFEFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF16",
            "73FFFFFFFFFFFFFFFFFEFFFFFFFFFFFFFFFFFFFFFF16",
            "73FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF17",
            "63FFFFFFFF16",
            "63FFFFFFFE16",
            "63FFFFFFFF17")] string sequence)
    {
        byte[] allOnes = afterAllOnes ? [(byte)Instruction.PUSH32, .. UInt256.MaxValue.ToBigEndian()] : [];
        byte[] code = [.. allOnes, .. Convert.FromHexString(sequence), (byte)Instruction.NOT, (byte)Instruction.STOP];
        List<string> mismatches = [];
        foreach (int head in (int[])[0, 1, 2, 3, 1020, 1021, 1022, 1023, 1024])
            for (ulong gas = 0; gas <= 25 && mismatches.Count < 5; gas++)
            {
                Outcome untraced = Run(gas, [], head, new CodeInfo(code), Table.Untraced);
                Outcome traced = Run(gas, [], head, new CodeInfo(code), Table.Traced);
                if (!Matches(untraced, traced))
                    mismatches.Add($"code {Convert.ToHexString(code)} head {head} gas {gas}\n untraced {untraced}\n traced   {traced}");
            }

        Assert.That(mismatches, Is.Empty);
    }

    /// <remarks>
    /// A fused branch or memory step charges all of its opcodes in one test, so each runs at every gas around that charge
    /// and at both ends of the stack, onto a destination the bitmap does not hold yet and onto one it does.
    /// </remarks>
    [Test]
    public void Fused_steps_charged_at_once_match_the_shared_handlers([Values(
            "600160021061000A57005B1900",
            "60016002101561000B57005B1900",
            "600260011061000A57005B1900",
            "60026001101561000B57005B1900",
            "6001600210600957005B1900",
            "6002600110600957005B1900",
            "6002600110600357005B1900",
            "600456005B1900",
            "600356005B1900",
            "6000600657005B1900",
            "6001600657005B1900",
            "6001600457005B1900",
            "61000556005B1900",
            "611234501900",
            "6100145A10600957005B1900",
            "6100145A10600857005B1900",
            "6100005A10600957005B1900",
            "61FFFF5A10600957005B1900",
            "600061000757005B1900",
            "600161000757005B1900",
            "63123456788063123456781461001157005B1900",
            "63123456788063123456791461001157005B1900",
            "60005B801561000A57005B1900",
            "60015B801561000A57005B1900",
            "60005B801561000957005B1900",
            "60005B80156100FF57005B1900",
            "600060075B811561000C57005B1900",
            "600160075B811561000C57005B1900",
            "6000600760085B821561000E57005B1900",
            "6001600760085B821561000E57005B1900",
            "7f0100000000000000000000000000000000000000000000000000000000000000801561002857005B1900",
            "602A604081521900",
            "6020602001511900",
            "808000",
            "808200",
            "809100",
            "6001600210151900",
            "6001600114151900",
            "600015151900",
            "6000151515151900",
            "60011515",
            "600160021015600a57005b00",
            "600160011415600a57005b00",
            "7f0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f2060011015",
            "7f0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f2060011115")] string sequence)
    {
        byte[] code = Convert.FromHexString(sequence);
        List<string> mismatches = [];
        foreach (int head in (int[])[0, 1, 2, 3, 1020, 1021, 1022, 1023, 1024])
        {
            CodeInfo untracedInfo = new(code);
            CodeInfo tracedInfo = new(code);
            for (ulong gas = 0; gas <= 40 && mismatches.Count < 5; gas++)
            {
                Outcome untraced = Run(gas, [], head, new CodeInfo(code), Table.Untraced);
                Outcome traced = Run(gas, [], head, new CodeInfo(code), Table.Traced);
                // The codes reused across the gas amounts hold the destination once a run has reached it.
                Outcome untracedAnalyzed = Run(gas, [], head, untracedInfo, Table.Untraced);
                Outcome tracedAnalyzed = Run(gas, [], head, tracedInfo, Table.Traced);
                if (!Matches(untraced, traced) || !Matches(untracedAnalyzed, tracedAnalyzed))
                    mismatches.Add($"code {sequence} head {head} gas {gas}\n untraced {untraced}\n traced   {traced}\n untraced analyzed {untracedAnalyzed}\n traced analyzed   {tracedAnalyzed}");
            }
        }

        Assert.That(mismatches, Is.Empty);
    }

    /// <remarks>
    /// POP, CALLDATALOAD and CLZ run checked in the traced and cancelable tables; this pins the head they carry in every table.
    /// </remarks>
    [Test]
    public void Always_checked_bodies_keep_the_carried_head([Values] Table table)
    {
        byte[] input = [0x00, 0x0f, .. new byte[30]];
        byte[] code = [(byte)Instruction.PUSH1, 0, (byte)Instruction.CALLDATALOAD, (byte)Instruction.CLZ, (byte)Instruction.PUSH0, (byte)Instruction.POP];
        const ulong gas = 100;
        const ulong charged = 2 * GasCostOf.VeryLow + GasCostOf.Low + 2 * GasCostOf.Base;

        byte[] pushLeadingZeros = [(byte)Instruction.PUSH1, 12];

        Outcome outcome = Run(gas, input, 0, new CodeInfo(code), table);
        Outcome pushed = Run(gas, [], 0, new CodeInfo(pushLeadingZeros), table);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.Stop));
            Assert.That(outcome.GasLeft, Is.EqualTo(gas - charged));
            Assert.That(outcome.Head, Is.EqualTo((nint)1));
            Assert.That(outcome.Stack, Is.EqualTo(pushed.Stack));
        }
    }

    /// <remarks>
    /// Only the untraced table fuses the landed-on <c>CALLDEST</c> into <c>CALLSUB</c>, so every table must still agree,
    /// including when the gas runs out on the fused charge.
    /// </remarks>
    [TestCase("6004BA00BB", EvmExceptionType.Stop, TestName = "EIP-7979 CALLSUB charges the landed-on CALLDEST")]
    [TestCase("6004BA00BBBC", EvmExceptionType.Stop, TestName = "EIP-7979 simple routine")]
    [TestCase("6004BA00BB6009BABCBBBC", EvmExceptionType.Stop, TestName = "EIP-7979 two levels of subroutines")]
    [TestCase("600556BBBC5B6003BA", EvmExceptionType.Stop, TestName = "EIP-7979 subroutine at end of code")]
    [TestCase("6004BA00BB600856BBBC", EvmExceptionType.Stop, TestName = "EIP-7979 tail call by JUMP")]
    [TestCase("6003BA5B00", EvmExceptionType.InvalidJumpDestination, TestName = "EIP-7979 CALLSUB to JUMPDEST")]
    [TestCase("6004BA60BB00", EvmExceptionType.InvalidJumpDestination, TestName = "EIP-7979 CALLSUB to CALLDEST in PUSH data")]
    [TestCase("6004BAE6BB00", EvmExceptionType.InvalidJumpDestination, TestName = "EIP-7979 CALLSUB to CALLDEST in an EIP-8024 immediate")]
    [TestCase("BC", EvmExceptionType.ReturnStackUnderflow, TestName = "EIP-7979 RETURNSUB with an empty return stack")]
    [TestCase("BB6000BA", EvmExceptionType.ReturnStackOverflow, TestName = "EIP-7979 return stack overflow")]
    public void Eip7979_subroutines_match_across_tables(string hex, EvmExceptionType expected)
    {
        IReleaseSpec spec = new Bogota { IsEip7979Enabled = true };
        // A guest whose fork range lacks EIP-7979 compiles no subroutine handlers, so every table must reject them alike.
        if (!SpecFlags.ConstEip7979) expected = EvmExceptionType.BadInstruction;
        byte[] code = Convert.FromHexString(hex);
        const ulong gas = 100_000;
        Outcome reference = Run(gas, [], 0, new CodeInfo(code), Table.Traced, spec);
        Assert.That(reference.Exception, Is.EqualTo(expected));

        ulong used = gas - reference.GasLeft;
        foreach (ulong available in IsFault(expected) ? [gas] : new[] { gas, used, used - 1 })
        {
            Outcome traced = Run(available, [], 0, new CodeInfo(code), Table.Traced, spec);
            Outcome untraced = Run(available, [], 0, new CodeInfo(code), Table.Untraced, spec);
            Outcome cancelable = Run(available, [], 0, new CodeInfo(code), Table.Cancelable, spec);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Matches(untraced, traced), Is.True, $"gas {available}\n untraced {untraced}\n traced   {traced}");
                Assert.That(Matches(cancelable, traced), Is.True, $"gas {available}\n cancelable {cancelable}\n traced     {traced}");
            }
        }
    }

    /// <remarks>
    /// Each destination has the bits of a JUMPDEST below 2^32 and a set bit above, which a 32-bit guest must not drop.
    /// </remarks>
    [TestCase("640100000007565B00", TestName = "JUMP")]
    [TestCase("6001640100000009575B00", TestName = "JUMPI")]
    [TestCase("64010000000A600090565B00", TestName = "SWAP1 JUMP")]
    [TestCase("64010000000A600050565B00", TestName = "POP JUMP")]
    public void Jumps_to_a_destination_above_32_bits_fault_in_every_table(string hex)
    {
        CodeInfo codeInfo = new(Convert.FromHexString(hex));
        Outcome traced = Run(100_000, [], 0, codeInfo, Table.Traced, ReleaseSpec);
        Outcome untraced = Run(100_000, [], 0, codeInfo, Table.Untraced, ReleaseSpec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(traced.Exception, Is.EqualTo(EvmExceptionType.InvalidJumpDestination));
            Assert.That(Matches(untraced, traced), Is.True, $"untraced {untraced}\n traced   {traced}");
        }
    }

    /// <remarks>
    /// The guest charges the fixed cost of a plain stack opcode without testing it, and the next test of the gas halts
    /// the frame. Every amount of gas up to the program's need ends the gas on each opcode before that test, which each
    /// case makes a different one.
    /// </remarks>
    [TestCase("60016002016003025000", TestName = "STOP")]
    [TestCase("60016002016008565B00", TestName = "JUMP")]
    [TestCase("6001600201600957005B00", TestName = "JUMPI")]
    [TestCase("600160020160005200", TestName = "MSTORE")]
    [TestCase("60016002015A00", TestName = "GAS")]
    [TestCase("600160020160006000F3", TestName = "RETURN")]
    [TestCase("60018090505000", TestName = "DUP1 SWAP1 POP POP")]
    [TestCase("60011E60005200", TestName = "CLZ")]
    [TestCase("1E00", TestName = "CLZ on an empty stack")]
    public void Gas_shortfalls_of_untested_charges_halt_at_the_next_test(string hex)
    {
        byte[] code = Convert.FromHexString(hex);
        const ulong ample = 100_000;
        ulong needed = ample - Run(ample, [], 0, new CodeInfo(code), Table.Traced, ReleaseSpec).GasLeft;

        List<string> mismatches = [];
        for (ulong gas = 0; gas <= needed; gas++)
        {
            Outcome untraced = Run(gas, [], 0, new CodeInfo(code), Table.Untraced, ReleaseSpec);
            Outcome traced = Run(gas, [], 0, new CodeInfo(code), Table.Traced, ReleaseSpec);
            if (!Matches(untraced, traced))
                mismatches.Add($"gas {gas}\n untraced {untraced}\n traced   {traced}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    /// <remarks>
    /// The operands lean on the limb and sign boundaries the guest's arithmetic splits its cases on; each result is
    /// stored to memory, and the gas each program leaves tells a charge that differs.
    /// </remarks>
    [Test]
    public void Arithmetic_matches_the_shared_handlers(
        [Values(Instruction.MUL, Instruction.DIV, Instruction.SDIV, Instruction.MOD, Instruction.SMOD, Instruction.ADDMOD, Instruction.MULMOD,
            Instruction.SIGNEXTEND, Instruction.NOT, Instruction.CLZ, Instruction.BYTE, Instruction.SHL, Instruction.SHR, Instruction.SAR)] Instruction op,
        [Range(0, 3)] int seed)
    {
        List<string> mismatches = [];
        Random random = new(seed * 7919 + (int)op);
        for (int i = 0; i < 400 && mismatches.Count < 5; i++)
        {
            List<byte> code = [];
            for (int operand = 0; operand < 3; operand++)
                code.AddRange([(byte)Instruction.PUSH32, .. EdgeWord(random)]);
            code.AddRange([(byte)op, (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE, (byte)Instruction.STOP]);
            byte[] program = [.. code];

            Outcome untraced = Run(100_000, [], 0, new CodeInfo(program), Table.Untraced);
            Outcome traced = Run(100_000, [], 0, new CodeInfo(program), Table.Traced);
            if (!Matches(untraced, traced))
                mismatches.Add($"code {Convert.ToHexString(program)}\n untraced {untraced}\n traced   {traced}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    [Test]
    public void Addmod_with_small_modulus_continues_at_the_following_opcode()
    {
        byte[] program =
        [
            (byte)Instruction.PUSH1, 7, (byte)Instruction.PUSH1, 3, (byte)Instruction.PUSH1, 2,
            (byte)Instruction.ADDMOD, (byte)Instruction.PUSH1, 1, (byte)Instruction.ADD,
            (byte)Instruction.PUSH0, (byte)Instruction.MSTORE, (byte)Instruction.STOP
        ];
        Outcome untraced = Run(100, [], 0, new CodeInfo(program), Table.Untraced);
        Outcome traced = Run(100, [], 0, new CodeInfo(program), Table.Traced);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(untraced, Is.EqualTo(traced));
            Assert.That(untraced.Memory, Is.EqualTo(Convert.ToHexString(new UInt256(6).ToBigEndian())));
        }
    }

    /// <remarks>
    /// Addends below the modulus take the guest's ADDMOD: the inline one when both top limbs are below the modulus's,
    /// and the full compare otherwise, as for the largest addend or any modulus below 2^192. Their sums fall on both
    /// sides of the modulus, and above 2^256 for a modulus above 2^255; the largest addend and one sum to the modulus
    /// exactly. An addend at or above the modulus takes the shared handler.
    /// </remarks>
    [Test]
    public void Addition_below_the_modulus_matches_the_shared_handlers([Range(0, 3)] int seed)
    {
        UInt256 bn254 = UInt256.Parse("21888242871839275222246405745257275088696311169201772083599007584476017209221");
        UInt256 goldilocks = ulong.MaxValue - uint.MaxValue + 1;
        List<string> mismatches = [];
        Random random = new(seed * 7883);
        for (int i = 0; i < 400 && mismatches.Count < 5; i++)
        {
            UInt256 modulus = random.Next(6) switch
            {
                0 => bn254,
                1 => UInt256.MaxValue - (ulong)random.Next(0, 300),
                2 => (UInt256.One << 255) + (ulong)random.Next(1, 300),
                3 => UInt256.Zero,
                4 => goldilocks,
                _ => RandomWord(random) | UInt256.One,
            };

            UInt256 largest = modulus.IsZero ? UInt256.MaxValue : modulus - 1;
            List<byte> code = [(byte)Instruction.PUSH32, .. modulus.ToBigEndian()];
            for (int operand = 0; operand < 2; operand++)
            {
                UInt256 addend = random.Next(8) switch
                {
                    0 => largest,
                    1 => UInt256.Zero,
                    2 => UInt256.One,
                    3 => modulus,
                    4 => modulus > UInt256.MaxValue - 300 ? UInt256.MaxValue : modulus + (ulong)random.Next(1, 300),
                    _ => modulus.IsZero ? RandomWord(random) : RandomWord(random) % modulus,
                };
                code.AddRange([(byte)Instruction.PUSH32, .. addend.ToBigEndian()]);
            }

            code.AddRange([(byte)Instruction.ADDMOD, (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE, (byte)Instruction.STOP]);
            byte[] program = [.. code];
            Outcome untraced = Run(100_000, [], 0, new CodeInfo(program), Table.Untraced);
            Outcome traced = Run(100_000, [], 0, new CodeInfo(program), Table.Traced);
            if (!Matches(untraced, traced))
                mismatches.Add($"code {Convert.ToHexString(program)}\n untraced {untraced}\n traced   {traced}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    /// <remarks>
    /// A PUSH1 or DUP fused with the opcode after it never writes the pushed or copied word, so the operands lean on the
    /// carries, borrows and signs that word meets in the one below it; both words left on the stack are stored to memory.
    /// </remarks>
    [Test]
    public void Fused_operands_match_the_shared_handlers(
        [Values(Instruction.PUSH0, Instruction.PUSH1, Instruction.DUP1, Instruction.DUP2, Instruction.DUP3, Instruction.DUP5)] Instruction first,
        [Values(Instruction.ADD, Instruction.SUB, Instruction.AND, Instruction.OR, Instruction.XOR, Instruction.SAR, Instruction.SHL,
            Instruction.SHR, Instruction.NOT, Instruction.SIGNEXTEND, Instruction.BYTE, Instruction.SWAP1, Instruction.SWAP2, Instruction.DUP1, Instruction.DUP3)] Instruction op,
        [Range(0, 3)] int seed)
    {
        List<string> mismatches = [];
        Random random = new(seed * 7907 + (int)op * 31 + (int)first);
        for (int i = 0; i < 200 && mismatches.Count < 5; i++)
        {
            List<byte> code = [];
            for (int word = 0; word < 5; word++)
                code.AddRange([(byte)Instruction.PUSH32, .. EdgeWord(random)]);
            code.Add((byte)first);
            if (first == Instruction.PUSH1) code.Add(SmallImmediate(random));
            code.AddRange([(byte)op,
                (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE, (byte)Instruction.PUSH1, 0x20, (byte)Instruction.MSTORE, (byte)Instruction.STOP]);
            byte[] program = [.. code];
            Outcome untraced = Run(100_000, [], 0, new CodeInfo(program), Table.Untraced);
            Outcome traced = Run(100_000, [], 0, new CodeInfo(program), Table.Traced);
            if (!Matches(untraced, traced))
                mismatches.Add($"code {Convert.ToHexString(program)}\n untraced {untraced}\n traced   {traced}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    /// <remarks>
    /// Memory of four words is written first, then copied forward and backward over itself, by whole words and by odd
    /// lengths at odd offsets, empty, and past the memory's end, which expands it; every amount of gas up to the program's
    /// need puts the end of the gas inside each charge. The memory is compared after the copy.
    /// An MLOAD at <paramref name="loaded"/> first grows the memory through the shared handler, which initializes past
    /// its new size, so a source that ends past the size but inside the initialized prefix must still pay for its expansion.
    /// </remarks>
    [Test]
    public void Memory_copies_match_the_shared_handlers(
        [Values(0, 1, 5, 31, 32, 33, 64, 96)] int destination, [Values(0, 3, 32, 64, 0x110, 0x1e0, 0x480)] int source, [Values(0, 1, 17, 32, 63, 100)] int length,
        [Values(0, 0x100, 0x400)] int loaded)
    {
        List<byte> program = [];
        for (int word = 0; word < 4; word++)
            program.AddRange([(byte)Instruction.PUSH32, .. Enumerable.Range(word * 32 + 1, 32).Select(static b => (byte)b), (byte)Instruction.PUSH1, (byte)(word * 32), (byte)Instruction.MSTORE]);
        if (loaded != 0)
            program.AddRange([(byte)Instruction.PUSH2, (byte)(loaded >> 8), (byte)loaded, (byte)Instruction.MLOAD, (byte)Instruction.POP]);
        program.AddRange([(byte)Instruction.PUSH1, (byte)length, (byte)Instruction.PUSH2, (byte)(source >> 8), (byte)source, (byte)Instruction.PUSH1, (byte)destination, (byte)Instruction.MCOPY, (byte)Instruction.STOP]);
        byte[] code = [.. program];
        const ulong ample = 100_000;
        ulong needed = ample - Run(ample, [], 0, new CodeInfo(code), Table.Traced).GasLeft;

        List<string> mismatches = [];
        for (ulong gas = needed > 40 ? needed - 40 : 0; gas <= needed && mismatches.Count < 5; gas++)
        {
            Outcome untraced = Run(gas, [], 0, new CodeInfo(code), Table.Untraced);
            Outcome traced = Run(gas, [], 0, new CodeInfo(code), Table.Traced);
            if (!Matches(untraced, traced))
                mismatches.Add($"gas {gas}\n untraced {untraced}\n traced   {traced}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    /// <remarks>
    /// Every immediate, valid or not, at stack heights on both sides of the depths they decode to and at the limit, with
    /// too little gas and enough, on both sides of EIP-8024. The opcode alone, as the whole program, reads its immediate
    /// from the code's padding. The outcome holds the stack's words but not the stack pointer the handler hands on, so a
    /// second program pushes through it and stores the word on top of the stack to memory.
    /// </remarks>
    [Test]
    public void Eip8024_stack_ops_match_the_shared_handlers(
        [ValueSource(nameof(StorageLoadForks))] IReleaseSpec spec,
        [Values(Instruction.DUPN, Instruction.SWAPN, Instruction.EXCHANGE)] Instruction op, [Values(2ul, 3ul, 100ul)] ulong gas)
    {
        int[] heads = [0, 1, 2, 15, 16, 17, 18, 29, 30, 31, 100, 234, 235, 236, 1023, 1024];
        List<string> mismatches = [];
        for (int immediate = -1; immediate < 256 && mismatches.Count < 5; immediate++)
        {
            byte[][] programs = immediate < 0
                ? [[(byte)op]]
                : [[(byte)op, (byte)immediate, (byte)Instruction.STOP],
                    [(byte)op, (byte)immediate, (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE, (byte)Instruction.STOP]];
            foreach (byte[] code in programs)
                foreach (int head in heads)
                {
                    Outcome untraced = Run(gas, [], head, new CodeInfo(code), Table.Untraced, spec);
                    Outcome traced = Run(gas, [], head, new CodeInfo(code), Table.Traced, spec);
                    if (!Matches(untraced, traced))
                        mismatches.Add($"code {Convert.ToHexString(code)} head {head}\n untraced {untraced}\n traced   {traced}");
                }
        }

        Assert.That(mismatches, Is.Empty);
    }

    /// <remarks>
    /// Memory holds words up to 0x80. Operands of 2^32 or more, a destination past the initialized memory and the gap it
    /// clears, and a stack of two words make the guest handler run the shared one. Each copy also runs one and three gas
    /// short of its need.
    /// </remarks>
    [Test]
    public void Memory_copy_fallbacks_match_the_shared_handlers()
    {
        byte[] prefix = [(byte)Instruction.PUSH1, 0xaa, (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE, (byte)Instruction.PUSH1, 0xbb, (byte)Instruction.PUSH1, 0x60, (byte)Instruction.MSTORE];
        UInt256[] destinations = [0, 0xa0, 0xc1, 0x400, 0x441, 0x800, UInt256.One << 32, UInt256.One << 64];
        UInt256[] sources = [0, 0x10, 0x800, UInt256.One << 32, UInt256.One << 64];
        UInt256[] lengths = [0, 1, 32, 0x100, UInt256.One << 32, UInt256.One << 64];
        List<byte[]> programs = [[.. prefix, (byte)Instruction.PUSH1, 0x20, (byte)Instruction.PUSH1, 0, (byte)Instruction.MCOPY, (byte)Instruction.MSIZE, (byte)Instruction.STOP]];
        foreach (UInt256 destination in destinations)
            foreach (UInt256 source in sources)
                foreach (UInt256 length in lengths)
                    programs.Add(
                    [
                        .. prefix, (byte)Instruction.PUSH32, .. length.ToBigEndian(), (byte)Instruction.PUSH32, .. source.ToBigEndian(),
                        (byte)Instruction.PUSH32, .. destination.ToBigEndian(), (byte)Instruction.MCOPY, (byte)Instruction.MSIZE, (byte)Instruction.STOP
                    ]);

        List<string> mismatches = [];
        foreach (byte[] code in programs)
        {
            ulong needed = 100_000 - Run(100_000, [], 0, new CodeInfo(code), Table.Traced).GasLeft;
            foreach (ulong gas in (ulong[])[100_000, needed, needed - 1, needed - 3])
            {
                Outcome untraced = Run(gas, [], 0, new CodeInfo(code), Table.Untraced);
                Outcome traced = Run(gas, [], 0, new CodeInfo(code), Table.Traced);
                if (!Matches(untraced, traced) && mismatches.Count < 5)
                    mismatches.Add($"gas {gas} code {Convert.ToHexString(code)}\n untraced {untraced}\n traced   {traced}");
            }
        }

        Assert.That(mismatches, Is.Empty);
    }

    /// <remarks>MCOPY falls back to the shared handler, so only the table shows that the guest handler is installed.</remarks>
    [Test]
    public void Guest_memory_copy_handler_is_installed_from_eip5656([ValueSource(nameof(Forks))] IReleaseSpec spec) =>
        Assert.That(VirtualMachine<EthereumGasPolicy>.CopiesMemoryThroughGuestHandlerForTests(spec), Is.EqualTo(spec.MCopyIncluded));

    /// <remarks>
    /// Indices inside the list, at its end, past it and past a native word, with no list, an empty one, several hashes
    /// and a hash shorter than a word, and every amount of gas up to the program's need, against the shared handler;
    /// the hash is stored to memory. On an empty stack BLOBHASH underflows.
    /// </remarks>
    [Test]
    public void Blob_hashes_match_the_shared_handlers([ValueSource(nameof(BlobHashLists))] byte[]?[]? hashes, [Values(0ul, 1ul, 2ul, 3ul, 1ul << 40)] ulong index, [Values] bool wide)
    {
        TxExecutionContext txContext = new(Address.Zero, Substitute.For<ICodeInfoRepository>(), hashes, UInt256.Zero);
        UInt256 word = wide ? new UInt256(index, 0, 1, 0) : (UInt256)index;
        byte[] reads = [(byte)Instruction.PUSH32, .. word.ToBigEndian(), (byte)Instruction.BLOBHASH, (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE, (byte)Instruction.STOP];
        byte[] fromEmptyStack = [(byte)Instruction.BLOBHASH, (byte)Instruction.STOP];
        const ulong ample = 100_000;
        ulong needed = ample - Run(ample, [], 0, new CodeInfo(reads), Table.Traced, txContext: txContext).GasLeft;

        List<string> mismatches = [];
        foreach (byte[] code in (byte[][])[reads, fromEmptyStack])
        {
            for (ulong gas = 0; gas <= needed && mismatches.Count < 5; gas++)
            {
                Outcome untraced = Run(gas, [], 0, new CodeInfo(code), Table.Untraced, txContext: txContext);
                Outcome traced = Run(gas, [], 0, new CodeInfo(code), Table.Traced, txContext: txContext);
                if (!Matches(untraced, traced))
                    mismatches.Add($"{code.Length}-byte code, gas {gas}\n untraced {untraced}\n traced   {traced}");
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mismatches, Is.Empty);
            Assert.That(Run(ample, [], 0, new CodeInfo(fromEmptyStack), Table.Untraced, txContext: txContext).Exception, Is.EqualTo(EvmExceptionType.StackUnderflow));
        }
    }

    private static IEnumerable<byte[]?[]?> BlobHashLists()
    {
        yield return null;
        yield return [];
        yield return [BlobHash(1)];
        yield return [BlobHash(1), BlobHash(2), BlobHash(3)];
        // Not a versioned hash; the shared handler left-pads it to a word.
        yield return [BlobHash(1, Address.Size), BlobHash(2)];
    }

    private static byte[] BlobHash(byte tag, int length = EvmStack.WordSize)
    {
        byte[] hash = new byte[length];
        hash[0] = 0x01;
        hash[^1] = tag;
        return hash;
    }

    /// <remarks>The guest handler falls back to the shared one, so only the table shows that it is installed.</remarks>
    [Test]
    public void Guest_blob_hash_handler_is_installed_from_eip4844([ValueSource(nameof(BlobHashForks))] IReleaseSpec spec) =>
        Assert.That(VirtualMachine<EthereumGasPolicy>.ReadsBlobHashesThroughGuestHandlerForTests(spec), Is.EqualTo(spec.IsEip4844Enabled));

    /// <remarks>
    /// The second load of a key finds it warm, and every amount of gas up to the program's need puts the end of the
    /// gas inside each cold and warm charge, up to what the traced table charges for the loads on each fork. The guest
    /// builds one table for the first fork it prepares, so on EIP-8038 this checks that whichever SLOAD handler the
    /// table holds charges that fork's costs, not that the guest one stays out.
    /// </remarks>
    [Test]
    public void Storage_loads_match_the_shared_handlers([ValueSource(nameof(StorageLoadForks))] IReleaseSpec spec, [Values] bool fromEmptyStack)
    {
        byte[] loads =
        [
            (byte)Instruction.PUSH1, 5, (byte)Instruction.SLOAD, (byte)Instruction.PUSH1, 6, (byte)Instruction.SLOAD,
            (byte)Instruction.PUSH1, 5, (byte)Instruction.SLOAD, (byte)Instruction.ADD, (byte)Instruction.ADD,
            (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE, (byte)Instruction.STOP
        ];
        byte[] code = fromEmptyStack ? [(byte)Instruction.SLOAD] : loads;
        const ulong ample = 100_000;
        ulong needed = ample - Run(ample, [], 0, new CodeInfo(loads), Table.Traced, spec, loadsStorage: true).GasLeft;
        UInt256 expected = StorageValueAt(5) * 2 + StorageValueAt(6);

        List<string> mismatches = [];
        for (ulong gas = 0; gas <= needed && mismatches.Count < 5; gas++)
        {
            Outcome untraced = Run(gas, [], 0, new CodeInfo(code), Table.Untraced, spec, loadsStorage: true);
            Outcome traced = Run(gas, [], 0, new CodeInfo(code), Table.Traced, spec, loadsStorage: true);
            if (!Matches(untraced, traced))
                mismatches.Add($"gas {gas}\n untraced {untraced}\n traced   {traced}");
        }

        Outcome complete = Run(needed, [], 0, new CodeInfo(code), Table.Untraced, spec, loadsStorage: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mismatches, Is.Empty);
            if (fromEmptyStack)
            {
                Assert.That(complete.Exception, Is.EqualTo(EvmExceptionType.StackUnderflow));
            }
            else
            {
                Assert.That(complete.Exception, Is.EqualTo(EvmExceptionType.Stop));
                Assert.That(complete.GasLeft, Is.Zero);
                Assert.That(complete.Memory, Is.EqualTo(Convert.ToHexString(expected.ToBigEndian())));
            }
        }
    }

    /// <remarks>
    /// The writes leave a slot as it was, reset one to zero and back, create one and clear it again, and reset and then
    /// clear a third, each slot first cold and then warm, so every charge and refund of EIP-2200 and EIP-3529 is taken.
    /// Every amount of gas up to the program's need puts the end of the gas inside each charge and at the stipend sentry.
    /// In a static frame the first write faults instead. Under EIP-8037 the state reservoir holds the slot's creation,
    /// is one short of it or is empty, so the creation also spills into the execution gas and runs short of state gas there.
    /// </remarks>
    [TestCaseSource(nameof(StorageWriteCases))]
    public void Storage_writes_match_the_shared_handlers(IReleaseSpec spec, bool isStatic, long stateReservoir)
    {
        (int Key, UInt256 Value)[] writes =
        [
            (5, StorageValueAt(5)), (6, 0), (6, StorageValueAt(6)), (FirstEmptyKey, 1), (FirstEmptyKey, 0), (7, 9), (7, 0),
        ];
        List<byte> program = [];
        foreach ((int key, UInt256 value) in writes)
        {
            program.AddRange([(byte)Instruction.PUSH2, .. value.ToBigEndian()[^2..], (byte)Instruction.PUSH1, (byte)key, (byte)Instruction.SSTORE]);
        }

        program.AddRange([(byte)Instruction.PUSH1, 6, (byte)Instruction.SLOAD, (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE, (byte)Instruction.STOP]);
        byte[] code = [.. program];
        const ulong ample = 200_000;
        // EIP-8037 charges the slot's creation as state gas, which the default policy does not hold.
        EthereumGasPolicy? Funded(ulong gas) => spec.IsEip8037Enabled ? EthereumGasPolicy.FromULong(gas) with { StateReservoir = stateReservoir } : null;
        ulong needed = ample - Run(ample, [], 0, new CodeInfo(code), Table.Traced, spec, loadsStorage: true, initial: Funded(ample)).GasLeft;

        List<string> mismatches = [];
        for (ulong gas = 0; gas <= needed && mismatches.Count < 5; gas++)
        {
            Outcome untraced = Run(gas, [], 0, new CodeInfo(code), Table.Untraced, spec, loadsStorage: true, isStatic: isStatic, initial: Funded(gas));
            Outcome traced = Run(gas, [], 0, new CodeInfo(code), Table.Traced, spec, loadsStorage: true, isStatic: isStatic, initial: Funded(gas));
            if (!Matches(untraced, traced) || untraced.Refund != traced.Refund)
                mismatches.Add($"gas {gas}\n untraced {untraced}\n traced   {traced}");
        }

        // The stipend sentry needs more gas at each write than the writes go on to use.
        Outcome complete = Run(ample, [], 0, new CodeInfo(code), Table.Untraced, spec, loadsStorage: true, isStatic: isStatic, initial: Funded(ample));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mismatches, Is.Empty);
            Assert.That(Matches(complete, Run(ample, [], 0, new CodeInfo(code), Table.Traced, spec, loadsStorage: true, isStatic: isStatic, initial: Funded(ample))), Is.True);
            if (isStatic)
            {
                Assert.That(complete.Exception, Is.EqualTo(EvmExceptionType.StaticCallViolation));
            }
            else
            {
                Assert.That(complete.Exception, Is.EqualTo(EvmExceptionType.Stop));
                Assert.That(complete.GasLeft, Is.EqualTo(ample - needed));
                Assert.That(complete.Refund, Is.Not.Zero);
                Assert.That(complete.Memory, Is.EqualTo(Convert.ToHexString(StorageValueAt(6).ToBigEndian())));
            }
        }
    }

    private static IEnumerable<TestCaseData> StorageWriteCases() =>
        from spec in StorageWriteForks
        from isStatic in new[] { false, true }
        from stateReservoir in spec.IsEip8037Enabled ? [GasCostOf.SSetState, GasCostOf.SSetState - 1, 0] : new long[] { 0 }
        select new TestCaseData(spec, isStatic, stateReservoir);

    public enum FrameStorageOperation { Create, RestoreInSameFrame, RestoreInLaterFrame }

    [Test]
    public void Frame_storage_charge_ownership_matches_the_shared_handlers([Values] FrameStorageOperation operation,
        [Values(0UL, 5UL, 6UL, 2306UL, 12205UL, 12206UL, 14512UL, 14513UL, 100000UL)] ulong gas)
    {
        // Seed the empty nonce-key hash so constructing the context needs no native guest precompile.
        KeccakCache.WriteMemo(new byte[32], new ValueHash256("0x290decd9548b62a8d60345a988386fc84ba6bc95484008f6362f93160ef3e563"));
        byte[] create = [(byte)Instruction.PUSH1, 1, (byte)Instruction.PUSH1, FirstEmptyKey, (byte)Instruction.SSTORE];
        byte[] restore = [(byte)Instruction.PUSH1, 0, (byte)Instruction.PUSH1, FirstEmptyKey, (byte)Instruction.SSTORE];
        byte[] code = [.. create, .. operation == FrameStorageOperation.Create ? [] : restore, (byte)Instruction.STOP];
        FrameTxContext actualContext = Context();
        FrameTxContext expectedContext = Context();
        EthereumGasPolicy initial = EthereumGasPolicy.FromULong(gas) with { StateReservoir = 100_000 };
        Outcome actual = Run(gas, [], 0, new CodeInfo(code), Table.Untraced, Amsterdam.Instance,
            loadsStorage: true, initial: initial, frameTxContext: actualContext, advanceFrameAfterWrite: operation == FrameStorageOperation.RestoreInLaterFrame);
        Outcome expected = Run(gas, [], 0, new CodeInfo(code), Table.Traced, Amsterdam.Instance,
            loadsStorage: true, initial: initial, frameTxContext: expectedContext, advanceFrameAfterWrite: operation == FrameStorageOperation.RestoreInLaterFrame);
        StorageCell slot = new(Address.Zero, FirstEmptyKey);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Matches(actual, expected), Is.True, $"{actual}\n{expected}");
            // Guest handlers may defer a fixed-cost shortfall until the next checked opcode. Ethereum consumes
            // the whole failed frame's gas and never reads the halt-only metadata; state accounting must still agree.
            EthereumGasPolicy actualPolicy = actual.Policy;
            EthereumGasPolicy expectedPolicy = expected.Policy;
            if (IsFault(actual.Exception))
            {
                actualPolicy.UnspentGasBeforeHalt = 0;
                expectedPolicy.UnspentGasBeforeHalt = 0;
            }
            Assert.That(actualPolicy, Is.EqualTo(expectedPolicy));
            Assert.That(actual.Refund, Is.EqualTo(expected.Refund));
            Assert.That(actualContext.FrameJournalCheckpoint, Is.EqualTo(expectedContext.FrameJournalCheckpoint));
            Assert.That(actualContext.StateGasUsedFor(0), Is.EqualTo(expectedContext.StateGasUsedFor(0)));
            bool owned = actualContext.TryResolveStateChargeOwner(slot, out int owner);
            Assert.That(owned, Is.EqualTo(expectedContext.TryResolveStateChargeOwner(slot, out int expectedOwner)));
            Assert.That(owner, Is.EqualTo(expectedOwner));
            if (gas == 100000)
            {
                Assert.That(actual.Exception, Is.EqualTo(EvmExceptionType.Stop));
                Assert.That(owned, Is.EqualTo(operation == FrameStorageOperation.Create));
                Assert.That(actualContext.StateGasUsedFor(0), Is.EqualTo(operation == FrameStorageOperation.RestoreInLaterFrame ? 0UL : (ulong)GasCostOf.SSetState));
                Assert.That(actual.Policy.StateGasUsed, Is.EqualTo(operation == FrameStorageOperation.RestoreInSameFrame ? 0UL : (ulong)GasCostOf.SSetState));
            }
        }

        static FrameTxContext Context()
        {
            TxFrame frame = new(FrameMode.Default, FrameFlags.None, null, 0, UInt256.Zero, default);
            FrameTxContext context = new(Address.Zero, 0, [frame, frame], new Transaction(), null, UInt256.Zero, UInt256.Zero, UInt256.Zero);
            context.RecordFrameReceipt(0, 0, GasCostOf.SSetState);
            return context;
        }
    }

    /// <remarks>EIP-8038 SLOAD gas equals EIP-2929's, so only the table itself shows which handler runs.</remarks>
    [Test]
    public void Guest_storage_load_handler_is_installed([ValueSource(nameof(StorageLoadForks))] IReleaseSpec spec) =>
        Assert.That(VirtualMachine<EthereumGasPolicy>.LoadsStorageThroughGuestHandlerForTests(spec), Is.True);

    [Test]
    public void Guest_storage_store_handler_is_installed([ValueSource(nameof(StorageWriteForks))] IReleaseSpec spec) =>
        Assert.That(VirtualMachine<EthereumGasPolicy>.StoresStorageThroughGuestHandlerForTests(spec), Is.True);

    /// <remarks>The guest call handler falls back to the shared one, so only the table shows that it is installed.</remarks>
    [Test]
    public void Guest_call_handlers_are_installed([ValueSource(nameof(StorageLoadForks))] IReleaseSpec spec) =>
        Assert.That(VirtualMachine<EthereumGasPolicy>.CallsThroughGuestHandlerForTests(spec), Is.True);

    /// <remarks>The guest handlers fall back to the shared ones, so only the table shows that they are installed.</remarks>
    [Test]
    public void Guest_eip8024_stack_handlers_are_installed_from_eip8024([ValueSource(nameof(StorageLoadForks))] IReleaseSpec spec) =>
        Assert.That(VirtualMachine<EthereumGasPolicy>.RunsEip8024StackOpsThroughGuestHandlersForTests(spec), Is.EqualTo(spec.IsEip8024Enabled));

    /// <remarks>
    /// Every amount of gas up to the program's need puts the end of the gas inside each charge. In a static frame the
    /// TSTORE faults instead.
    /// </remarks>
    [Test]
    public void Transient_storage_matches_the_shared_handlers([Values] bool isStatic, [Values] bool slotStore)
    {
        byte[] code =
        [
            (byte)Instruction.PUSH1, 9, (byte)Instruction.PUSH1, 4, (byte)Instruction.TSTORE,
            (byte)Instruction.PUSH1, 4, (byte)Instruction.TLOAD, (byte)Instruction.PUSH1, 5, (byte)Instruction.TLOAD, (byte)Instruction.ADD,
            (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE, (byte)Instruction.STOP
        ];
        const ulong needed = 3 + 3 + 100 + 3 + 100 + 3 + 100 + 3 + 3 + 3 + 3;

        List<string> mismatches = [];
        for (ulong gas = 0; gas <= needed && mismatches.Count < 5; gas++)
        {
            Outcome untraced = Run(gas, [], 0, new CodeInfo(code), Table.Untraced, loadsStorage: true, isStatic: isStatic, slotStore: slotStore);
            Outcome traced = Run(gas, [], 0, new CodeInfo(code), Table.Traced, loadsStorage: true, isStatic: isStatic, slotStore: slotStore);
            if (!Matches(untraced, traced))
                mismatches.Add($"gas {gas}\n untraced {untraced}\n traced   {traced}");
        }

        Outcome complete = Run(needed, [], 0, new CodeInfo(code), Table.Untraced, loadsStorage: true, isStatic: isStatic, slotStore: slotStore);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mismatches, Is.Empty);
            if (isStatic)
            {
                Assert.That(complete.Exception, Is.EqualTo(EvmExceptionType.StaticCallViolation));
            }
            else
            {
                Assert.That(complete.Exception, Is.EqualTo(EvmExceptionType.Stop));
                Assert.That(complete.GasLeft, Is.Zero);
                Assert.That(complete.Memory, Is.EqualTo(Convert.ToHexString(((UInt256)9).ToBigEndian())));
            }
        }
    }

    /// <remarks>
    /// Memory starts empty, holds one word at 0, or holds words up to 0x120, so a copy lands inside the initialized
    /// memory, past it with a gap, or at the end of the inline backing. Each copy also runs one and three gas short of
    /// its need, which puts the end of the gas inside its word and expansion charges. An MLOAD at 0x100 or 0x400 grows
    /// the memory and initializes it past its new size, so a destination there still owes its expansion. Memory written
    /// with 0xff up to 0x120 shows the zeros a copy past its source must leave. A source 13 bytes below the end of the
    /// code sends a CODECOPY of a word or more, with at most a word of zeros, past its source.
    /// </remarks>
    [Test]
    public void Data_copies_match_the_shared_handlers([Values(Instruction.CALLDATACOPY, Instruction.CODECOPY, Instruction.RETURNDATACOPY)] Instruction op, [Values(0, 1, 2, 3, 4, 5)] int memory)
    {
        byte[] data = new byte[40];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i + 1);
        byte[] prefix = memory switch
        {
            0 => [],
            1 => [(byte)Instruction.PUSH1, 0xaa, (byte)Instruction.PUSH1, 0, (byte)Instruction.MSTORE],
            2 => [(byte)Instruction.PUSH1, 0xbb, (byte)Instruction.PUSH2, 0x01, 0x00, (byte)Instruction.MSTORE],
            3 => [(byte)Instruction.PUSH2, 0x01, 0x00, (byte)Instruction.MLOAD, (byte)Instruction.POP],
            4 => [(byte)Instruction.PUSH2, 0x04, 0x00, (byte)Instruction.MLOAD, (byte)Instruction.POP],
            _ => [.. Enumerable.Range(0, 9).SelectMany(static word => (byte[])[(byte)Instruction.PUSH0, (byte)Instruction.NOT, (byte)Instruction.PUSH2, (byte)(word * 0x20 >> 8), (byte)(word * 0x20), (byte)Instruction.MSTORE])],
        };
        UInt256[] destinations = [0, 7, 0x20, 0x40, 0x61, 0x120, 0x3f0, 0x400, UInt256.One << 32, UInt256.One << 64];
        UInt256[] sources = [0, 5, 39, 40, 41, (ulong)prefix.Length + 90, 0x100, UInt256.One << 32, UInt256.One << 64];
        UInt256[] sizes = [0, 1, 31, 32, 33, 64, 200, UInt256.One << 32];

        List<string> mismatches = [];
        foreach (UInt256 destination in destinations)
            foreach (UInt256 source in sources)
                foreach (UInt256 size in sizes)
                {
                    byte[] code =
                    [
                        .. prefix, (byte)Instruction.PUSH32, .. size.ToBigEndian(), (byte)Instruction.PUSH32, .. source.ToBigEndian(),
                        (byte)Instruction.PUSH32, .. destination.ToBigEndian(), (byte)op, (byte)Instruction.MSIZE, (byte)Instruction.STOP, (byte)Instruction.INVALID
                    ];
                    Outcome fresh = Run(100_000, data, 0, new CodeInfo(code), Table.Traced, returnData: data);
                    ulong needed = 100_000 - fresh.GasLeft;
                    foreach (ulong gas in (ulong[])[100_000, needed, needed - 1, needed - 3])
                    {
                        Outcome untraced = Run(gas, data, 0, new CodeInfo(code), Table.Untraced, returnData: data);
                        Outcome traced = Run(gas, data, 0, new CodeInfo(code), Table.Traced, returnData: data);
                        if (!Matches(untraced, traced) && mismatches.Count < 5)
                            mismatches.Add($"gas {gas} code {Convert.ToHexString(code)}\n untraced {untraced}\n traced   {traced}");
                    }
                }

        Assert.That(mismatches, Is.Empty);
    }

    /// <remarks>
    /// Block numbers of no hash below, at and above the last 256, the current block, later blocks and numbers past
    /// 64 bits, at every gas up to the program's need. Only forks before EIP-7709, which serves the hashes from state,
    /// install the guest handler.
    /// BLOCKHASH with no pushed number reads the word below, or underflows on an empty stack.
    /// </remarks>
    [Test]
    public void Block_hashes_match_the_shared_handlers([ValueSource(nameof(BlockHashForks))] IReleaseSpec spec, [Values(0, 1, 2)] int below)
    {
        UInt256[] numbers = [0, BlockHashHeader.Number - 257, BlockHashHeader.Number - 256, BlockHashHeader.Number - 1, BlockHashHeader.Number,
            BlockHashHeader.Number + 1, (UInt256.One << 64) + BlockHashHeader.Number - 1, ulong.MaxValue, UInt256.MaxValue,
            (UInt256.One << 128) + BlockHashHeader.Number - 1, (UInt256.One << 192) + BlockHashHeader.Number - 1];
        byte[] fromEmptyStack = [(byte)Instruction.BLOCKHASH, (byte)Instruction.STOP];
        BlockExecutionContext context = new(BlockHashHeader, spec);
        const ulong ample = 1_000;
        List<string> mismatches = [];
        foreach (byte[] code in numbers.Select(static number => (byte[])[(byte)Instruction.PUSH32, .. number.ToBigEndian(), (byte)Instruction.BLOCKHASH, (byte)Instruction.STOP]).Append(fromEmptyStack))
        {
            ulong needed = ample - Run(ample, [], below, new CodeInfo(code), Table.Traced, spec, context: context).GasLeft;
            for (ulong gas = 0; gas <= needed; gas++)
            {
                Outcome untraced = Run(gas, [], below, new CodeInfo(code), Table.Untraced, spec, context: context);
                Outcome traced = Run(gas, [], below, new CodeInfo(code), Table.Traced, spec, context: context);
                if (!Matches(untraced, traced) && mismatches.Count < 5)
                    mismatches.Add($"code {Convert.ToHexString(code)} gas {gas}\n untraced {untraced}\n traced   {traced}");
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mismatches, Is.Empty);
            Assert.That(Run(ample, [], 0, new CodeInfo(fromEmptyStack), Table.Untraced, spec, context: context).Exception, Is.EqualTo(EvmExceptionType.StackUnderflow));
            Assert.That(VirtualMachine<EthereumGasPolicy>.HashesBlockThroughGuestHandlerForTests(spec), Is.EqualTo(!spec.IsEip7709Enabled));
        }
    }

    public enum CallTarget { NoCode, Code, Delegation, Precompile, FailingPrecompile, ExpensivePrecompile, Ripemd, EmptyRipemd }

    /// <summary>The call opcodes, each in a frame that is static or not, with no caller balance (-1), and the CALL and
    /// CALLCODE outside a static frame with a caller balance of zero or one wei, and a CALLCODE in a static frame that moves one wei.</summary>
    private static readonly (Instruction Op, bool IsStatic, int Balance)[] CallKinds =
    [
        .. new[] { Instruction.CALL, Instruction.CALLCODE, Instruction.STATICCALL, Instruction.DELEGATECALL }
            .SelectMany(static op => new[] { (op, false, -1), (op, true, -1) }),
        (Instruction.CALL, false, 0), (Instruction.CALL, false, 1), (Instruction.CALLCODE, false, 0), (Instruction.CALLCODE, false, 1),
        (Instruction.CALLCODE, true, 1)
    ];

    /// <remarks>
    /// Two calls reach an account with no code, first cold and then warm, and a third reaches the target: an account
    /// with no code, one with code, one that delegates to code under EIP-7702, the identity precompile, a precompile
    /// that fails once it runs, at a dead account that a value transfer charges as new, or a precompile that returns its
    /// input but charges more than the call's gas and stipend, or RIPEMD-160 with no account or an existing empty one,
    /// whose touch outlives a failed call (EIP-161). At code its frame runs nested in the chain; a precompile runs inline; the chain goes on either way. The calls expand memory over their input or output, or need no expansion. The third call copies a window of the output
    /// into fresh memory, or copies no output into memory that holds data. Every amount
    /// of gas up to the program's need puts the end of the gas inside each charge.
    /// The calls move no value, except in a static frame, where each CALL moves value and faults, and where the caller
    /// holds a balance: each CALL or CALLCODE then moves one wei, which a balance of zero cannot cover. Under EIP-7708
    /// only a CALL that moves value to a precompile that succeeds logs the transfer.
    /// The reference is the cancelable table: a traced call enters a frame even at no code, so that the tracer sees it.
    /// A call that moves value to a precompile is compared with the traced table instead, which keeps the frame, as the
    /// cancelable one runs it in the caller too.
    /// </remarks>
    [Test]
    public void Calls_match_the_shared_handlers(
        [ValueSource(nameof(CallKinds))] (Instruction Op, bool IsStatic, int Balance) kind,
        [Values] CallTarget target,
        [ValueSource(nameof(StorageLoadForks))] IReleaseSpec spec,
        [Values] bool copiesOutput)
    {
        (Instruction op, bool isStatic, int balance) = kind;
        UInt256? callerBalance = balance < 0 ? null : (UInt256)balance;
        byte value = (isStatic && op == Instruction.CALL) || callerBalance is not null ? (byte)1 : (byte)0;
        bool toPrecompile = target is CallTarget.Precompile or CallTarget.FailingPrecompile or CallTarget.ExpensivePrecompile or CallTarget.Ripemd or CallTarget.EmptyRipemd;
        bool movesValueToPrecompile = toPrecompile && callerBalance is not null;
        Address noCode = new("0x00000000000000000000000000000000000000ab");
        Address withCode = new("0x00000000000000000000000000000000000000bb");
        Address delegating = new("0x00000000000000000000000000000000000000cc");
        Address identity = new("0x0000000000000000000000000000000000000004");
        Address failing = DeadAccount;
        Address expensive = new("0x00000000000000000000000000000000000000ef");
        Address ripemd = new("0x0000000000000000000000000000000000000003");
        CodeInfo code = new(new[] { (byte)Instruction.STOP });
        ICodeInfoRepository repository = Substitute.For<ICodeInfoRepository>();
        repository.GetCachedCodeInfo(Arg.Any<Address>(), Arg.Any<bool>(), Arg.Any<IReleaseSpec>(), out Arg.Any<Address?>())
            .Returns(call =>
            {
                Address account = (Address)call[0];
                call[3] = account == delegating ? withCode : null;
                return account == withCode ? code
                    : account == identity ? new CodeInfo(IdentityPrecompile.Instance)
                    : account == failing ? new CodeInfo(FailingPrecompile.Instance)
                    : account == expensive ? new CodeInfo(ExpensivePrecompile.Instance)
                    : account == ripemd ? new CodeInfo(Ripemd160StandIn.Instance)
                    : CodeInfo.Empty;
            });
        repository.GetDelegatedCodeInfo(withCode, Arg.Any<IReleaseSpec>()).Returns(code);

        Address last = target switch
        {
            CallTarget.NoCode => noCode,
            CallTarget.Code => withCode,
            CallTarget.Precompile => identity,
            CallTarget.FailingPrecompile => failing,
            CallTarget.ExpensivePrecompile => expensive,
            CallTarget.Ripemd or CallTarget.EmptyRipemd => ripemd,
            _ => delegating
        };
        Address? emptyAccount = target == CallTarget.EmptyRipemd ? ripemd : null;
        byte[] program =
        [
            // A traced call enters a frame even at no code, which the traced reference of a value transfer to a precompile cannot run.
            .. movesValueToPrecompile ? [] : Call(op, noCode, 0, 0x40, 0x40, 0x20, value),
            .. movesValueToPrecompile ? [] : Call(op, noCode, 0x20, 0x20, 0, 0x20, value),
            // Non-zero input bytes show where the precompile reads and writes.
            (byte)Instruction.PUSH0, (byte)Instruction.NOT, (byte)Instruction.PUSH1, 0x10, (byte)Instruction.MSTORE,
            // A marker in the half of the input the output window keeps; the window cuts the precompile's output.
            (byte)Instruction.PUSH1, 0xee, (byte)Instruction.PUSH1, 0x10, (byte)Instruction.MSTORE8,
            .. copiesOutput ? Call(op, last, 0x10, 0x20, 0xe0, 0x10, value) : Call(op, last, 0x10, 0x20, 0x20, 0, value),
            (byte)Instruction.RETURNDATASIZE,
            (byte)Instruction.STOP
        ];
        const ulong ample = 100_000;
        bool onFrameGas = toPrecompile;
        // The cancelable table runs such a call in the caller too; the traced one keeps the frame.
        Table reference = movesValueToPrecompile ? Table.Traced : Table.Cancelable;
        // A state-gas reservoir shows that a failed precompile call gives it back to the caller, with the new-account
        // charge of a value call to a dead account.
        EthereumGasPolicy? Funded(ulong gas) => onFrameGas && spec.IsEip8037Enabled ? EthereumGasPolicy.FromULong(gas) with { StateReservoir = 1000 + GasCostOf.NewAccountState } : null;
        ulong needed = ample - Run(ample, [], 0, new CodeInfo(program), Table.Cancelable, spec, returnData: [], isStatic: isStatic, initial: Funded(ample), codeInfoRepository: repository, onFrameGas: onFrameGas, balance: callerBalance, emptyAccount: emptyAccount).GasLeft;

        List<string> mismatches = [];
        // Ample gas too: only above the need does a call leave its frame gas to refund.
        foreach (ulong gas in Enumerable.Range(0, (int)needed + 1).Select(static gas => (ulong)gas).Append(ample))
        {
            if (mismatches.Count >= 5) break;
            Outcome untraced = Run(gas, [], 0, new CodeInfo(program), Table.Untraced, spec, returnData: [], isStatic: isStatic, initial: Funded(gas), codeInfoRepository: repository, onFrameGas: onFrameGas, balance: callerBalance, emptyAccount: emptyAccount);
            Outcome shared = Run(gas, [], 0, new CodeInfo(program), reference, spec, returnData: [], isStatic: isStatic, initial: Funded(gas), codeInfoRepository: repository, onFrameGas: onFrameGas, balance: callerBalance, emptyAccount: emptyAccount);
            if (toPrecompile)
            {
                // The guest handler runs a value-less precompile call in the caller, with no frame snapshot; the shared
                // handler's snapshot frames no state change, so only the calls between them are compared. A DELEGATECALL
                // or CALLCODE runs as the executing account, which is never dead, so the guest does not read it to see
                // whether the call touches it.
                // A precompile call that moves value runs in the caller untraced and makes its transfer only once the
                // precompile succeeds; the traced frame makes it first and reverts it, so only the calls that stand compare.
                if (movesValueToPrecompile)
                    shared = shared with { WorldStateCalls = WithoutReverted(shared.WorldStateCalls) };
                bool runsAsCaller = op is Instruction.DELEGATECALL or Instruction.CALLCODE;
                untraced = untraced with { WorldStateCalls = WithoutSnapshots(untraced.WorldStateCalls, runsAsCaller) };
                shared = shared with { WorldStateCalls = WithoutSnapshots(shared.WorldStateCalls, runsAsCaller) };
                // The guest handler reads whether RIPEMD-160 touches an empty account before it leaves that call to the
                // frame path, which reads it again.
                string probe = $"AccountExists({ripemd}); IsDeadAccount({ripemd})";
                if (target == CallTarget.EmptyRipemd)
                    untraced = untraced with { WorldStateCalls = untraced.WorldStateCalls.Replace($"{probe}; {probe}", probe) };
            }

            // A frame entered is not a fault: the gas, stack and counter it leaves the caller at must match too.
            if (untraced.Exception == EvmExceptionType.Suspend ? untraced != shared : !Matches(untraced, shared))
                mismatches.Add($"gas {gas}\n untraced {untraced}\n shared   {shared}");
        }

        // A transfer's stipend comes back unspent, so a run that moves value needs more gas than it uses.
        ulong completing = callerBalance is null ? needed : ample;
        Outcome complete = Run(completing, [], 0, new CodeInfo(program), Table.Untraced, spec, returnData: [], isStatic: isStatic, initial: Funded(completing), codeInfoRepository: repository, onFrameGas: onFrameGas, balance: callerBalance, emptyAccount: emptyAccount);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mismatches, Is.Empty);
            Assert.That(complete.Exception, Is.EqualTo(
                isStatic && op == Instruction.CALL ? EvmExceptionType.StaticCallViolation
                : EvmExceptionType.Stop));
            if (movesValueToPrecompile)
            {
                Assert.That(complete.Logs, Is.EqualTo(
                    spec.IsEip7708Enabled && op == Instruction.CALL && balance > 0 && target is CallTarget.Precompile or CallTarget.Ripemd or CallTarget.EmptyRipemd
                        ? LogText(TransferLog.CreateTransfer(BalanceOwner, last, 1))
                        : ""));
            }
        }

        static string WithoutReverted(string calls)
        {
            List<string> standing = [];
            Stack<int> snapshots = new();
            foreach (string call in calls.Split("; "))
            {
                if (call.StartsWith("TakeSnapshot(")) snapshots.Push(standing.Count);
                else if (call.StartsWith("Restore(") && snapshots.Count > 0) standing.RemoveRange(snapshots.Peek(), standing.Count - snapshots.Pop());
                else standing.Add(call);
            }
            return string.Join("; ", standing);
        }

        static string WithoutSnapshots(string calls, bool runsAsCaller) =>
            string.Join("; ", calls.Split("; ").Where(call => !call.StartsWith("TakeSnapshot(") && !call.StartsWith("Restore(")
                && !(runsAsCaller && (call == $"AccountExists({Address.Zero})" || call == $"IsDeadAccount({Address.Zero})"))));
    }

    private static byte[] Call(Instruction op, Address to, byte inputOffset, byte inputLength, byte outputOffset, byte outputLength, byte value) =>
    [
        (byte)Instruction.PUSH1, outputLength, (byte)Instruction.PUSH1, outputOffset,
        (byte)Instruction.PUSH1, inputLength, (byte)Instruction.PUSH1, inputOffset,
        .. op is not (Instruction.CALL or Instruction.CALLCODE) ? [] : value == 0 ? (byte[])[(byte)Instruction.PUSH0] : [(byte)Instruction.PUSH1, value],
        (byte)Instruction.PUSH20, .. to.Bytes, (byte)Instruction.PUSH1, 0x40, (byte)op
    ];

    [Test]
    public void Calls_to_a_protocol_verifier_skip_code_resolution_only_after_activation(
        [Values(Instruction.CALL, Instruction.CALLCODE, Instruction.STATICCALL, Instruction.DELEGATECALL)] Instruction op)
    {
        IReleaseSpec spec = SpecFlags.Eip8141Compiled ? Eip8141Prototype.Instance : Amsterdam.Instance;
        Address verifier = Eip8141Constants.Secp256k1VerifierAddress;
        ICodeInfoRepository repository = Substitute.For<ICodeInfoRepository>();
        repository.GetCachedCodeInfo(verifier, Arg.Any<bool>(), spec, out Arg.Any<Address?>()).Returns(CodeInfo.Empty);
        byte[] program = [.. Call(op, verifier, 0, 0, 0, 0, 0), (byte)Instruction.STOP];
        Outcome untraced = Run(100_000, [], 0, new CodeInfo(program), Table.Untraced, spec, codeInfoRepository: repository);
        Outcome shared = Run(100_000, [], 0, new CodeInfo(program), Table.Cancelable, spec, codeInfoRepository: repository);

        Assert.That(untraced, Is.EqualTo(shared));
        repository.Received(spec.IsEip8141Enabled ? 0 : 2).GetCachedCodeInfo(verifier, Arg.Any<bool>(), spec, out Arg.Any<Address?>());
    }

    /// <remarks>
    /// RIPEMD-160 charges 600 + 120 gas for its 32-byte input: one gas short fails the call, and the exact amount or a
    /// surplus runs it to success in the caller. The stand-in at its address returns a fixed output, and the output
    /// window keeps only its first half.
    /// </remarks>
    [Test]
    public void Ripemd160_call_in_the_caller_matches_the_shared_handlers(
        [Values(719, 720, 1024)] int childGas,
        [ValueSource(nameof(StorageLoadForks))] IReleaseSpec spec)
    {
        const ulong ripemdCost = 720;
        // Pushes, the input stores, a warm CALL with its memory expansion to 0xf0, and RETURNDATASIZE.
        const ulong callerCost = 164;
        const int outputOffset = 0xe0;
        const int outputLength = 0x10;
        Address ripemd = new("0x0000000000000000000000000000000000000003");
        ICodeInfoRepository repository = Substitute.For<ICodeInfoRepository>();
        repository.GetCachedCodeInfo(ripemd, Arg.Any<bool>(), Arg.Any<IReleaseSpec>(), out Arg.Any<Address?>())
            .Returns(new CodeInfo(Ripemd160StandIn.Instance));
        byte[] program =
        [
            (byte)Instruction.PUSH1, 0xff, (byte)Instruction.PUSH1, 0x10, (byte)Instruction.MSTORE,
            (byte)Instruction.PUSH1, 0xee, (byte)Instruction.PUSH1, 0x10, (byte)Instruction.MSTORE8,
            (byte)Instruction.PUSH1, outputLength, (byte)Instruction.PUSH1, outputOffset,
            (byte)Instruction.PUSH1, 0x20, (byte)Instruction.PUSH1, 0x10, (byte)Instruction.PUSH0,
            (byte)Instruction.PUSH20, .. ripemd.Bytes, (byte)Instruction.PUSH2, (byte)(childGas >> 8), (byte)childGas, (byte)Instruction.CALL,
            (byte)Instruction.RETURNDATASIZE,
            (byte)Instruction.STOP
        ];
        const ulong gas = 100_000;

        Outcome untraced = Run(gas, [], 0, new CodeInfo(program), Table.Untraced, spec, returnData: [], codeInfoRepository: repository, onFrameGas: true);
        Outcome shared = Run(gas, [], 0, new CodeInfo(program), Table.Cancelable, spec, returnData: [], codeInfoRepository: repository, onFrameGas: true);

        bool succeeds = (ulong)childGas >= ripemdCost;
        byte[] window = succeeds ? Ripemd160StandIn.Output[..outputLength] : new byte[outputLength];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(untraced with { WorldStateCalls = WithoutSnapshots(untraced.WorldStateCalls) },
                Is.EqualTo(shared with { WorldStateCalls = WithoutSnapshots(shared.WorldStateCalls) }));
            Assert.That(untraced.Exception, Is.EqualTo(EvmExceptionType.Stop));
            Assert.That(untraced.Stack, Is.EqualTo(SmallWord(succeeds ? 1 : 0) + SmallWord(succeeds ? Ripemd160StandIn.Output.Length : 0)),
                "call status and return data size");
            Assert.That(untraced.Memory.Substring(outputOffset * 2, outputLength * 2), Is.EqualTo(Convert.ToHexString(window)), "output window");
            Assert.That(untraced.GasLeft, Is.EqualTo(gas - callerCost - (succeeds ? ripemdCost : (ulong)childGas)), "remaining gas");
        }

        // The guest stack holds a word least significant byte first.
        static string SmallWord(int value) => Convert.ToHexString([(byte)value, .. new byte[EvmStack.WordSize - 1]]);
    }

    private static string WithoutSnapshots(string calls) =>
        string.Join("; ", calls.Split("; ").Where(static call => !call.StartsWith("TakeSnapshot(") && !call.StartsWith("Restore(")));

    /// <summary>A big-endian word drawn mostly from the values arithmetic splits its cases on.</summary>
    private static byte[] EdgeWord(Random random)
    {
        UInt256 word = random.Next(12) switch
        {
            0 => UInt256.Zero,
            1 => UInt256.One,
            2 => UInt256.MaxValue,
            3 => UInt256.One << 255,
            4 => (UInt256.One << 255) - 1,
            5 => UInt256.One << random.Next(256),
            6 => (UInt256.One << random.Next(1, 256)) - 1,
            7 => UInt256.MaxValue - (ulong)random.Next(0, 300),
            8 => (ulong)random.Next(0, 300),
            _ => RandomWord(random) >> (64 * random.Next(4)),
        };
        return word.ToBigEndian();
    }

    private static UInt256 RandomWord(Random random)
    {
        Span<byte> bytes = stackalloc byte[32];
        random.NextBytes(bytes);
        return new UInt256(bytes, isBigEndian: true);
    }

    private static bool IsFault(EvmExceptionType exception) => exception is not (EvmExceptionType.None or EvmExceptionType.Stop);

    private static bool Matches(Outcome outcome, Outcome reference) =>
        outcome.Exception == reference.Exception && (IsFault(outcome.Exception) || outcome == reference);

    private static byte[] Generate(Random random)
    {
        List<byte> code = [];
        List<int> destinationImmediates = [];
        List<int> shortDestinationImmediates = [];
        if (random.Next(6) == 0)
        {
            // Pushes the destinations far enough out for a look-back to decide them.
            int filler = random.Next(30, 80);
            for (int f = 0; f < filler; f++) code.Add(random.Next(4) == 0 ? (byte)random.Next(0x60, 0x80) : (byte)random.Next(0x00, 0x20));
        }

        int snippets = random.Next(10, 90);
        for (int s = 0; s < snippets; s++)
        {
            int pick = random.Next(124);
            switch (pick)
            {
                case < 8: code.Add((byte)Instruction.JUMPDEST); break;
                case < 22: code.AddRange([(byte)Instruction.PUSH1, SmallImmediate(random)]); break;
                case < 26:
                    destinationImmediates.Add(code.Count + 1);
                    code.AddRange([(byte)Instruction.PUSH2, 0, 0]);
                    break;
                case < 28: code.Add((byte)Instruction.JUMP); break;
                case < 30: code.Add((byte)Instruction.JUMPI); break;
                case < 34: code.Add((byte)Instruction.DUP1); break;
                case < 37: code.Add((byte)Instruction.DUP2); break;
                case < 40: code.Add((byte)Instruction.SWAP1); break;
                case < 42: code.Add((byte)Instruction.POP); break;
                case < 45: code.Add((byte)Instruction.ISZERO); break;
                case < 48: code.Add((byte)Instruction.EQ); break;
                case < 50: code.Add((byte)Instruction.LT); break;
                case < 52: code.Add((byte)Instruction.GT); break;
                case < 55: code.Add((byte)Instruction.SHL); break;
                case < 58: code.Add((byte)Instruction.SHR); break;
                case < 61: code.Add((byte)Instruction.MSTORE); break;
                case < 64: code.Add((byte)Instruction.MLOAD); break;
                case < 66: code.Add((byte)Instruction.CALLDATALOAD); break;
                case < 67: code.AddRange([(byte)Instruction.PUSH4, (byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)]); break;
                case < 68:
                    code.Add((byte)Instruction.PUSH32);
                    for (int b = 0; b < 32; b++) code.Add(random.Next(3) == 0 ? (byte)random.Next(256) : (byte)0);
                    break;
                case < 70: code.Add((byte)Instruction.PUSH0); break;
                case < 71: code.Add((byte)Instruction.ADD); break;
                case < 72: code.Add((byte)Instruction.SUB); break;
                case < 73: code.Add((byte)Instruction.MSIZE); break;
                // A bare push, which swallows whatever follows it.
                case < 74: code.Add((byte)random.Next((int)Instruction.PUSH1, (int)Instruction.PUSH32 + 1)); break;
                case < 80:
                    {
                        // A selector dispatch, sometimes matching a selector pushed just before it.
                        // The top byte's sign bit is set at times, so a selector read that sign-extends fails to match.
                        byte top = (byte)(random.Next(2) << 7), high = (byte)random.Next(4), low = (byte)random.Next(256);
                        if (random.Next(2) == 0) code.AddRange([(byte)Instruction.PUSH4, top, 0, high, low]);
                        code.AddRange([(byte)Instruction.DUP1, (byte)Instruction.PUSH4, top, 0, high, low, (byte)Instruction.EQ]);
                        destinationImmediates.Add(code.Count + 1);
                        code.AddRange([(byte)Instruction.PUSH2, 0, 0, (byte)Instruction.JUMPI]);
                        break;
                    }
                case < 88:
                    {
                        // A comparison and the branch on it, sometimes inverted.
                        code.Add(random.Next(6) switch
                        {
                            0 => (byte)Instruction.LT,
                            1 => (byte)Instruction.GT,
                            2 => (byte)Instruction.SLT,
                            3 => (byte)Instruction.SGT,
                            4 => (byte)Instruction.EQ,
                            _ => (byte)Instruction.ISZERO
                        });
                        if (random.Next(2) == 0) code.Add((byte)Instruction.ISZERO);
                        AddDestinationPush(random, code, destinationImmediates, shortDestinationImmediates);
                        code.Add((byte)Instruction.JUMPI);
                        break;
                    }
                case < 92:
                    AddDestinationPush(random, code, destinationImmediates, shortDestinationImmediates);
                    code.Add(random.Next(2) == 0 ? (byte)Instruction.JUMP : (byte)Instruction.JUMPI);
                    break;
                case < 94: code.AddRange([(byte)Instruction.PUSH2, (byte)random.Next(0, 5), (byte)random.Next(256), (byte)Instruction.MSTORE]); break;
                case < 96: code.AddRange([(byte)Instruction.PUSH2, (byte)random.Next(0, 5), (byte)random.Next(256), (byte)Instruction.MLOAD]); break;
                case < 98: code.AddRange([(byte)Instruction.PUSH1, (byte)random.Next(0, 100), (byte)Instruction.CALLDATALOAD]); break;
                case < 99: code.Add((byte)Instruction.STOP); break;
                case < 100: code.Add((byte)Instruction.MUL); break;
                case < 101: code.Add((byte)Instruction.DIV); break;
                case < 102: code.Add((byte)Instruction.SLT); break;
                case < 103: code.Add((byte)Instruction.SGT); break;
                case < 104: code.Add((byte)Instruction.CALLDATASIZE); break;
                case < 109:
                    {
                        // An opcode pair the guest runs as one step, or that only shares an opcode with one.
                        Instruction[] pair = FusedPairs[random.Next(FusedPairs.Length)];
                        code.Add((byte)pair[0]);
                        if (pair[0] == Instruction.PUSH1) code.Add(SmallImmediate(random));
                        code.Add((byte)pair[random.Next(4) == 0 ? 0 : 1]);
                        break;
                    }
                case < 123: code.Add((byte)ContextOpcodes[pick - 109]); break;
                default: code.Add((byte)random.Next(256)); break;
            }
        }

        // Mostly JUMPDEST bytes, in PUSH data or not, and sometimes any position at all.
        List<int> jumpDestinations = [];
        for (int position = 0; position < code.Count; position++)
            if (code[position] == (byte)Instruction.JUMPDEST) jumpDestinations.Add(position);

        foreach (int immediate in destinationImmediates)
        {
            int destination = jumpDestinations.Count > 0 && random.Next(5) != 0
                ? jumpDestinations[random.Next(jumpDestinations.Count)]
                : random.Next(0, code.Count + 3);
            code[immediate] = (byte)(destination >> 8);
            code[immediate + 1] = (byte)destination;
        }

        List<int> shortJumpDestinations = jumpDestinations.FindAll(static destination => destination <= byte.MaxValue);
        foreach (int immediate in shortDestinationImmediates)
        {
            code[immediate] = (byte)(shortJumpDestinations.Count > 0 && random.Next(5) != 0
                ? shortJumpDestinations[random.Next(shortJumpDestinations.Count)]
                : random.Next(0, code.Count + 3));
        }

        // Sometimes cut the last opcode's immediates short.
        if (code.Count > 1 && random.Next(3) == 0) code.RemoveAt(code.Count - 1);
        return code.Count == 0 ? [(byte)Instruction.STOP] : code.ToArray();
    }

    /// <summary>A PUSH2 of a jump destination, or a PUSH1 of one as code shorter than 256 bytes has it, filled in once the code is complete.</summary>
    private static void AddDestinationPush(Random random, List<byte> code, List<int> destinationImmediates, List<int> shortDestinationImmediates)
    {
        if (random.Next(3) == 0)
        {
            shortDestinationImmediates.Add(code.Count + 1);
            code.AddRange([(byte)Instruction.PUSH1, 0]);
        }
        else
        {
            destinationImmediates.Add(code.Count + 1);
            code.AddRange([(byte)Instruction.PUSH2, 0, 0]);
        }
    }

    /// <summary>The opcode pairs the guest fuses, read off the paired untraced table.</summary>
    private static readonly Instruction[][] FusedPairs = FindFusedPairs();

    private static Instruction[][] FindFusedPairs()
    {
        List<Instruction[]> pairs = [];
        nint[] handlers = SharedHandlers(Table.Untraced, ReleaseSpec);
        nint[] paired = VirtualMachine<EthereumGasPolicy>.PairHandlers(handlers);
        for (int index = 0; index < VirtualMachine<EthereumGasPolicy>.PairedHandlersLength; index++)
        {
            if ((index & 0xff) != (int)Instruction.PUSH1 &&
                paired[VirtualMachine<EthereumGasPolicy>.FollowerHandlersLength + index] != handlers[index & 0xff])
                pairs.Add([(Instruction)(index & 0xff), (Instruction)(index >> 8)]);
        }

        for (int follower = 0; follower < VirtualMachine<EthereumGasPolicy>.FollowerHandlersLength; follower++)
        {
            if (paired[follower] != handlers[(int)Instruction.PUSH1])
                pairs.Add([Instruction.PUSH1, (Instruction)follower]);
        }

        return [.. pairs];
    }

    private static byte SmallImmediate(Random random) => random.Next(5) switch
    {
        0 => (byte)random.Next(0, 4),
        1 => (byte)(random.Next(0, 9) * 32),
        2 => (byte)random.Next(250, 256),
        _ => (byte)random.Next(256),
    };

    /// <summary>The 256 handlers of <paramref name="table"/> for <paramref name="spec"/>.</summary>
    /// <remarks>
    /// Built apart from the virtual machine's tables, which the guest builds once per process for the one fork it runs,
    /// so each fork's cases run their own fork in every table whichever case runs first.
    /// </remarks>
    private static nint[] SharedHandlers(Table table, IReleaseSpec spec) => SharedTables.GetOrAdd((table, spec), static key =>
    {
        MethodInfo generate = typeof(VirtualMachine<EthereumGasPolicy>)
            .GetMethod("GenerateOpcodeHandlers", BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(key.Item1 == Table.Traced ? typeof(OnFlag) : typeof(OffFlag), key.Item1 == Table.Cancelable ? typeof(OnFlag) : typeof(OffFlag));
        // The table's declared entry type is the host's signature; its entries take the guest's.
        return Unsafe.As<nint[]>(generate.Invoke(null, [key.Item2, false])!).AsSpan(0, 256).ToArray();
    });

    /// <param name="initial">The frame's full policy, whose execution gas must be <paramref name="gas"/>; by default one holding only it.</param>
    /// <param name="codeInfoRepository">The code the calls read; without it CALL, CALLCODE, STATICCALL and DELEGATECALL run as INVALID.</param>
    /// <param name="txContext">The transaction's context, which holds the versioned blob hashes; without it BLOBHASH runs as INVALID.</param>
    /// <param name="slotStore">Whether the world state is a <see cref="IGuestSlotStore"/> for transient storage, which TLOAD then reads through.</param>
    /// <param name="onFrameGas">Runs the chain on the frame's gas, which a precompile call run in a frame refunds, as the dispatch loop does; a nested code frame needs the frame loop instead.</param>
    /// <param name="emptyAccount">An account the world state holds empty, which EIP-161 removes once touched.</param>
    private static unsafe Outcome Run(ulong gas, byte[] inputData, int head, CodeInfo codeInfo, Table table, IReleaseSpec? spec = null,
        bool loadsStorage = false, byte[]? returnData = null, bool isStatic = false, EthereumGasPolicy? initial = null,
        ICodeInfoRepository? codeInfoRepository = null, BlockExecutionContext? context = null, TxExecutionContext? txContext = null,
        FrameTxContext? frameTxContext = null, bool advanceFrameAfterWrite = false, UInt256? balance = null, bool slotStore = false, bool onFrameGas = false,
        Address? emptyAccount = null, nint entry = 0)
    {
        DispatchingVirtualMachine vm = new(spec ?? ReleaseSpec);
        if (emptyAccount is not null)
        {
            vm.WorldState.AccountExists(emptyAccount).Returns(true);
            vm.WorldState.IsDeadAccount(emptyAccount).Returns(true);
        }
        if (context is { } blockContext)
        {
            vm.SetBlockExecutionContext(blockContext);
            vm.SetTxExecutionContext(new TxExecutionContext(ContextOrigin, Substitute.For<ICodeInfoRepository>(), null, ContextGasPrice));
        }
        if (frameTxContext is not null)
        {
            vm.SetTxExecutionContext(new TxExecutionContext(Address.Zero, null!, null, UInt256.Zero, frameTxContext));
            if (advanceFrameAfterWrite)
            {
                // Model the outer frame loop advancing after the first frame creates the slot.
                vm.WorldState.When(static state => state.Set(Arg.Any<StorageCell>(), Arg.Any<UInt256>()))
                    .Do(_ => frameTxContext.CurrentFrameIndex = 1);
                vm.WorldState.When(static state => state.Set(Arg.Any<StorageCell>(), Arg.Any<UInt256>(), Arg.Any<UInt256>()))
                    .Do(_ => frameTxContext.CurrentFrameIndex = 1);
            }
        }
        IWorldState stateSubstitute = vm.WorldState;
        if (slotStore) vm.UseTransientSlotStore();
        BalanceWorldState? balanceState = balance is { } value ? vm.UseBalance(value) : null;
        if (returnData is not null) vm.ReturnDataBuffer = returnData;
        if (txContext is not null) vm.SetTxExecutionContext(txContext.Value);
        if (codeInfoRepository is not null)
        {
            vm.UseCodeInfoRepository(codeInfoRepository);
            // A precompile the calls reach runs inline, through the frame handlers.
            vm.PrepareFrameHandlersForTests();
        }
        using ExecutionEnvironment env = context is not null
            ? ExecutionEnvironment.Rent(codeInfo, ContextAccount, ContextCaller, null, 0, ContextCallValue, inputData)
            : ExecutionEnvironment.Rent(codeInfo, balance is null ? Address.Zero : BalanceOwner, Address.Zero, null, 0, UInt256.Zero, inputData);
        using VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(gas), ExecutionType.TRANSACTION, env, new StackAccessTracker(), default, isStatic);
        vm.Enter(frame);

        // A 32-byte aligned stack, as the dispatch loop hands the chain, filled with words small and large.
        byte[] stackBytes = GC.AllocateArray<byte>((EvmStack.MaxStackSize + 1) * EvmStack.WordSize, pinned: true);
        int alignment = (int)((nuint)Unsafe.AsPointer(ref stackBytes[0]) & (EvmStack.WordSize - 1));
        int start = alignment == 0 ? 0 : EvmStack.WordSize - alignment;
        Random values = new(head * 31 + codeInfo.CodeSpan.Length);
        for (int word = 0; word < head; word++)
        {
            int at = start + word * EvmStack.WordSize;
            switch (values.Next(8))
            {
                case 0: stackBytes[at + 31] = 1; break;
                case 1: stackBytes[at + 8] = 1; break;
                case 2: break;
                default:
                    stackBytes[at] = stackBytes[at + 16] = (byte)values.Next(256);
                    stackBytes[at + 1] = (byte)(values.Next(3) == 0 ? values.Next(0, 5) : 0);
                    break;
            }
        }

        nint[] handlers = [.. SharedHandlers(table, spec ?? ReleaseSpec)];
        for (int opcode = 0; opcode < handlers.Length; opcode++)
        {
            if (NeedsWorldStateOrHash((Instruction)opcode) &&
                !(balance is not null && (Instruction)opcode == Instruction.SELFBALANCE) &&
                !(loadsStorage && (Instruction)opcode is Instruction.SLOAD or Instruction.SSTORE or Instruction.TLOAD or Instruction.TSTORE) &&
                !(returnData is not null && (Instruction)opcode is Instruction.RETURNDATASIZE or Instruction.RETURNDATACOPY) &&
                !(codeInfoRepository is not null && (Instruction)opcode is Instruction.CALL or Instruction.CALLCODE or Instruction.STATICCALL or Instruction.DELEGATECALL) &&
                !(context is not null && (Instruction)opcode is Instruction.BLOCKHASH) &&
                !(txContext is not null && (Instruction)opcode is Instruction.BLOBHASH))
                handlers[opcode] = handlers[(int)Instruction.INVALID];
        }

        // On the heap, so the state that refers to it can be handed to a function pointer, whose parameters cannot be scoped.
        EthereumGasPolicy[] gasPolicy = [initial ?? EthereumGasPolicy.FromULong(gas)];
        // The frame's own gas instead, as the dispatch loop runs a frame on, where a precompile call run in a frame refunds.
        if (onFrameGas) frame.Gas = gasPolicy[0];
        ref EthereumGasPolicy chainGas = ref onFrameGas ? ref frame.Gas : ref gasPolicy[0];
        EvmExceptionType exception;
        nint pc;
        nint finalHead;
        // Paired once per table, fork and replaced set, as the dispatch loop pairs each table once.
        nint[] paired = PairedTables.GetOrAdd((table, spec ?? ReleaseSpec, loadsStorage, returnData is not null, codeInfoRepository is not null, balance is not null, context is not null, txContext is not null), _ => VirtualMachine<EthereumGasPolicy>.PairHandlers(handlers));
        fixed (nint* pairedStart = paired)
        {
            nint* entries = pairedStart + VirtualMachine<EthereumGasPolicy>.FollowerHandlersLength;
            EvmStack stack = new(head, vm.Tracer, ref stackBytes[start], codeInfo.ExecutionCodeSpan, codeInfo);
            if ((spec ?? ReleaseSpec).IsEip7979Enabled) stack.UseCallDestinations();
            stack.HoistInputData(inputData);
            VirtualMachine<EthereumGasPolicy>.DispatchState state = new() { Gas = ref chainGas, OpcodeHandlers = entries, PairedHandlers = entries, Vm = vm, Memory = ref frame.Memory };
            exception = ((delegate*<ref EvmStack, ulong, ref VirtualMachine<EthereumGasPolicy>.DispatchState, ref byte, nint, nint*, ref byte, ref byte, EvmExceptionType>)
                (entry != 0 ? entry : entries[Unsafe.ReadUnaligned<ushort>(ref stack.Code)]))(ref stack, gas, ref state, ref stack.Code, stack.Head, entries, ref stack.Code, ref Unsafe.Add(ref stack.Bottom, stack.Head * EvmStack.WordSize));
            pc = state.FinalProgramCounter;
            finalHead = state.Head;
        }

        string stackHex = Convert.ToHexString(stackBytes, start, (int)Math.Clamp(finalHead, 0, EvmStack.MaxStackSize) * EvmStack.WordSize);
        ulong size = frame.Memory.Size;
        string memoryHex = "";
        if (!IsFault(exception))
        {
            Assert.That(frame.Memory.TryLoadSpan(UInt256.Zero, size, out Span<byte> memory), Is.True);
            memoryHex = Convert.ToHexString(memory);
        }

        // An out argument holds whatever the caller's stack held, so only the inputs are compared.
        string worldStateCalls = string.Join("; ", stateSubstitute.ReceivedCalls().Select(static call =>
            $"{call.GetMethodInfo().Name}({string.Join(", ", call.GetArguments().Where((_, i) => !call.GetParameterInfos()[i].IsOut))})"));
        if (balanceState is not null) worldStateCalls += $"; balance reads: {balanceState.Reads}";
        string logs = string.Join("; ", frame.AccessTracker.Logs.Select(LogText));
        return new Outcome(exception, EthereumGasPolicy.GetRemainingGas(in chainGas), pc, finalHead, stackHex, memoryHex, size, chainGas, frame.Refund, worldStateCalls, logs);
    }

    /// <summary>The value every test world state holds at <paramref name="key"/> when the transaction starts.</summary>
    /// <remarks>Zero from <see cref="FirstEmptyKey"/> on, so a write can create a slot.</remarks>
    private static UInt256 StorageValueAt(UInt256 key) => key >= FirstEmptyKey ? UInt256.Zero : key * 7 + 3;

    private const int FirstEmptyKey = 0x80;

    private static readonly IReleaseSpec[] BlockHashForks = [Byzantium.Instance, ReleaseSpec, Amsterdam.Instance, new Eip7709Spec(Amsterdam.Instance)];

    /// <summary>A fork that serves BLOCKHASH from the history contract's storage under EIP-7709.</summary>
    private sealed class Eip7709Spec(IReleaseSpec spec) : ReleaseSpecDecorator(spec)
    {
        public override bool IsEip7709Enabled => true;
    }

    /// <summary>A block far enough from genesis for every one of the last 256 blocks to have a hash.</summary>
    private static readonly BlockHeader BlockHashHeader = new(Hash256.Zero, Hash256.Zero, Address.Zero, UInt256.Zero, 1_000, 30_000_000, 1, []);

    /// <summary>A word with a distinct byte at each of its 32 positions, from <paramref name="first"/> up.</summary>
    private static UInt256 ContextWord(byte first)
    {
        byte[] bytes = new byte[32];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(first + i);
        return new UInt256(bytes, isBigEndian: true);
    }

    private static Address ContextAddress(byte first) => new(ContextWord(first).ToBigEndian()[12..]);

    private static readonly Address ContextAccount = ContextAddress(0x10);
    private static readonly Address ContextCaller = ContextAddress(0x30);
    private static readonly Address ContextOrigin = ContextAddress(0x90);
    private static readonly UInt256 ContextCallValue = ContextWord(0x50);
    private static readonly UInt256 ContextGasPrice = ContextWord(0x70);

    private static bool NeedsWorldStateOrHash(Instruction opcode) =>
        opcode is Instruction.KECCAK256 or Instruction.SLOAD or Instruction.SSTORE or Instruction.TLOAD or Instruction.TSTORE ||
        (opcode is >= Instruction.ADDRESS and <= (Instruction)0x4f &&
            opcode is not (Instruction.CALLDATALOAD or Instruction.CALLDATASIZE or Instruction.CALLDATACOPY or Instruction.CODESIZE or Instruction.CODECOPY) &&
            !ContextOpcodes.Contains(opcode)) ||
        opcode is >= Instruction.LOG0 and <= Instruction.LOG4 ||
        (opcode >= Instruction.CREATE && opcode != Instruction.INVALID);

    /// <summary>A virtual machine over a block of <paramref name="spec"/>, whose current frame a test can set.</summary>
    private sealed class DispatchingVirtualMachine : VirtualMachine<EthereumGasPolicy>
    {
        public DispatchingVirtualMachine(IReleaseSpec spec)
            : base(new RecentBlockhashProvider(), new SingleReleaseSpecProvider(spec, BlockchainIds.Mainnet, BlockchainIds.Mainnet), LimboLogs.Instance)
        {
            SetBlockExecutionContext(new BlockExecutionContext(Header, spec));
            _txTracer = new SilentTracer();
            _worldState = Substitute.For<IWorldState>();
            Dictionary<StorageCell, UInt256> storage = [];
            _worldState.When(static state => state.Get(Arg.Any<StorageCell>(), out Arg.Any<UInt256>()))
                .Do(call => call[1] = storage.TryGetValue((StorageCell)call[0], out UInt256 value) ? value : StorageValueAt(((StorageCell)call[0]).Index));
            _worldState.When(static state => state.GetOriginal(Arg.Any<StorageCell>(), out Arg.Any<UInt256>()))
                .Do(static call => call[1] = StorageValueAt(((StorageCell)call[0]).Index));
            _worldState.When(static state => state.Set(Arg.Any<StorageCell>(), Arg.Any<UInt256>()))
                .Do(call => storage[(StorageCell)call[0]] = (UInt256)call[1]);
            _worldState.When(static state => state.Set(Arg.Any<StorageCell>(), Arg.Any<UInt256>(), Arg.Any<UInt256>()))
                .Do(call => storage[(StorageCell)call[0]] = (UInt256)call[1]);
            Dictionary<StorageCell, UInt256> transient = [];
            _worldState.When(static state => state.SetTransientState(Arg.Any<StorageCell>(), Arg.Any<UInt256>()))
                .Do(call => transient[(StorageCell)call[0]] = (UInt256)call[1]);
            _worldState.When(static state => state.GetTransientState(Arg.Any<StorageCell>(), out Arg.Any<UInt256>()))
                .Do(call => call[1] = transient.GetValueOrDefault((StorageCell)call[0]));
        }

        /// <summary>The tracer the traced table reports to, which records nothing.</summary>
        public ITxTracer Tracer => _txTracer;

        public void Enter(VmState<EthereumGasPolicy> frame) => VmState = frame;

        public BalanceWorldState UseBalance(UInt256 balance)
        {
            BalanceWorldState state = new(_worldState, balance);
            _worldState = state;
            return state;
        }

        /// <summary>Sets the code repository that a transaction brings, which the calls read.</summary>
        public void UseCodeInfoRepository(ICodeInfoRepository repository) =>
            typeof(VirtualMachine<EthereumGasPolicy>).GetField("_codeInfoRepository", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(this, repository);

        public void Trace(ITxTracer tracer) => _txTracer = tracer;

        public void UseTransientSlotStore() => _worldState = new TransientSlotStoreWorldState(_worldState);
    }

    /// <summary>A world state that is a <see cref="IGuestSlotStore"/> for transient storage only, so TLOAD reads through <see cref="IGuestSlotStore.ReadTransient"/>.</summary>
    private sealed class TransientSlotStoreWorldState(IWorldState state) : WorldStateDecorator(state), IGuestSlotStore
    {
        public int ReadForStore(in StorageCell storageCell, out UInt256 current, out UInt256 original) => throw new NotSupportedException();

        public void WriteAt(int slot, in StorageCell storageCell, in UInt256 current, in UInt256 newValue) => throw new NotSupportedException();

        public void ReadTransient(Address address, in UInt256 index, out UInt256 value) => GetTransientState(new StorageCell(address, in index), out value);
    }

    private sealed class BalanceWorldState(IWorldState state, UInt256 balance) : WorldStateDecorator(state)
    {
        private readonly UInt256 _balance = balance;
        public int Reads { get; private set; }

        public override bool IsDeadAccount(Address address) => base.IsDeadAccount(address) || address == DeadAccount;

        public override ref readonly UInt256 GetBalance(Address address)
        {
            Assert.That(address, Is.EqualTo(BalanceOwner));
            Reads++;
            return ref _balance;
        }
    }

    private sealed class SilentTracer : TxTracer;

    /// <summary>A precompile whose charge a value-less call's gas covers, and that fails once it runs.</summary>
    private sealed class FailingPrecompile : IPrecompile<FailingPrecompile>
    {
        public static FailingPrecompile Instance { get; } = new();

        public ulong BaseGasCost(IReleaseSpec releaseSpec) => 10;

        public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0;

        public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => Result<byte[]>.Fail("fails");
    }

    /// <summary>Returns its input, at a charge above any call's stipend.</summary>
    private sealed class ExpensivePrecompile : IPrecompile<ExpensivePrecompile>
    {
        public static ExpensivePrecompile Instance { get; } = new();

        public ulong BaseGasCost(IReleaseSpec releaseSpec) => 3000;

        public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0;

        public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => inputData.ToArray();
    }

    private sealed class FilteringTracer : TxTracer, IInstructionTracingFilter
    {
        public FilteringTracer() => IsTracingInstructions = true;

        public UInt256 InstructionMask { get; set; }
    }

    /// <summary>Hashes the last 256 blocks, each with a distinct byte at each of its 32 positions.</summary>
    private sealed class RecentBlockhashProvider : IBlockhashProvider
    {
        public Hash256? GetBlockhash(BlockHeader currentBlock, ulong number, IReleaseSpec spec)
        {
            ulong depth = currentBlock.Number - number;
            if (number >= currentBlock.Number || depth > 256) return null;

            byte[] bytes = new byte[Hash256.Size];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(number + (ulong)i * 7);
            return new Hash256(bytes);
        }

        public System.Threading.Tasks.Task Prefetch(BlockHeader currentBlock, System.Threading.CancellationToken token) =>
            System.Threading.Tasks.Task.CompletedTask;
    }
}
