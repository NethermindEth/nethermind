// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nevm;

// Traces a call with a custom tracer: the call tree and an opcode count. A tracer implements ITxTracer, usually by
// deriving from TxTracer, and turns on only the callbacks it needs.

Address alice = new("0x00000000000000000000000000000000000a11ce");
Address caller = new("0x0000000000000000000000000000000000ca11e7");
Address callee = new("0x0000000000000000000000000000000000ca11ee");

// callee: stores 42 in slot 0 and returns it.
//    PUSH1 42 PUSH1 0 SSTORE PUSH1 42 PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN
byte[] calleeCode = Convert.FromHexString("602a600055602a60005260206000f3");
// caller: CALLs the callee with no data and returns the callee's 32-byte output.
//    PUSH1 32 PUSH1 0 PUSH1 0 PUSH1 0 PUSH1 0 PUSH20 callee GAS CALL POP PUSH1 32 PUSH1 0 RETURN
byte[] callerCode = Convert.FromHexString("60206000600060006000" + "73" + Convert.ToHexString(callee.Bytes) + "5af15060206000f3");

InMemoryDb db = new InMemoryDb()
    .WithAccount(alice, 1 * Unit.Ether)
    .WithCode(caller, callerCode)
    .WithCode(callee, calleeCode);
NevmEngine engine = NevmEngine.Create(new NevmOptions { Spec = Osaka.Instance }, db);

CallTreeTracer tracer = new();
ExecutionResult result = engine.Call(new TxBuilder().WithSender(alice).WithTo(caller).WithGasLimit(100_000).Build(), tracer);

Console.WriteLine($"{result.Status}, gas {result.GasUsed}, output {new UInt256(result.Output, isBigEndian: true)}");
Console.WriteLine("calls:");
foreach (string line in tracer.Calls)
    Console.WriteLine($"  {line}");
Console.WriteLine($"opcodes ({tracer.Opcodes.Values.Sum()} executed):");
foreach ((Instruction opcode, int count) in tracer.Opcodes.OrderByDescending(static e => e.Value).ThenBy(static e => e.Key))
    Console.WriteLine($"  {opcode,-8} {count}");

return result.IsSuccess ? 0 : 1;

/// <summary>Records each call frame, indented by depth, and counts the opcodes executed.</summary>
sealed class CallTreeTracer : TxTracer
{
    private int _depth;

    public CallTreeTracer()
    {
        IsTracingActions = true;
        IsTracingInstructions = true;
    }

    public List<string> Calls { get; } = [];
    public Dictionary<Instruction, int> Opcodes { get; } = [];

    public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false) =>
        Calls.Add($"{new string(' ', 2 * _depth++)}{callType} {from} -> {to}, gas {gas}, {input.Length} byte(s) of input");

    public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output) =>
        Calls.Add($"{new string(' ', 2 * --_depth)}returned {output.Length} byte(s), {gas} gas left");

    public override void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output) =>
        Calls.Add($"{new string(' ', 2 * --_depth)}reverted, {gas} gas left");

    public override void ReportActionError(EvmExceptionType error) =>
        Calls.Add($"{new string(' ', 2 * --_depth)}failed: {error}");

    public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env) =>
        Opcodes[opcode] = Opcodes.GetValueOrDefault(opcode) + 1;
}
