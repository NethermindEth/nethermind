// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.Evm;

/// <summary>Runs hot, fixed-cost regions of untraced read-only calls using the host's shared opcode handlers.</summary>
[Experimental("NMEVM0001")]
public sealed class BasicBlockRunner : FrameCodeRunner<EthereumGasPolicy>
{
    private sealed class Heat
    {
        public int Count;
    }

    private static readonly object _building = new();
    private readonly int _threshold;

    public BasicBlockRunner() : this(2048) { }

    internal BasicBlockRunner(int threshold) => _threshold = threshold;

    protected internal override EvmExceptionType Run(
        VirtualMachine<EthereumGasPolicy> vm, CodeInfo codeInfo, OpcodeBodySet bodies,
        scoped ref EvmStack stack, scoped ref EthereumGasPolicy gas,
        ref nint programCounter, ref int opCodesSincePoll, FrameRunFlags flags)
    {
        if (!vm.CanRunBasicBlocks || bodies.UsesCallDestinations || codeInfo.CodeLength is < 3 or > BasicBlockProgram.MaxCodeLength)
            return Declined;

        object? cached = Volatile.Read(ref CodeState(codeInfo));
        if (cached is BasicBlockProgram program)
        {
            if (program.BodySetId == bodies.Id)
                return program.Handlers.Length == 0 ? Declined : vm.RunBasicBlocks(program, ref stack, ref gas, ref programCounter, flags);
        }
        else
        {
            // Leave other runners' state alone. Concurrent calls keep interpreting during a build.
            int count = 0;
            if (cached is Heat heat) count = Volatile.Read(ref heat.Count);
            else if (cached is not null) return Declined;
            if (count < _threshold) return DeclinedReportingOpcodes;
        }

        return BuildAndRun(vm, codeInfo, bodies, ref stack, ref gas, ref programCounter, cached, flags);
    }

    private static EvmExceptionType BuildAndRun(
        VirtualMachine<EthereumGasPolicy> vm, CodeInfo codeInfo, OpcodeBodySet bodies,
        scoped ref EvmStack stack, scoped ref EthereumGasPolicy gas,
        ref nint programCounter, object? cached, FrameRunFlags flags)
    {
        ref object? slot = ref CodeState(codeInfo);
        if (Interlocked.CompareExchange(ref slot, _building, cached) != cached) return Declined;
        BasicBlockProgram program;
        try
        {
            program = BasicBlockProgram.Build(codeInfo, bodies, (int)programCounter);
            cached = program;
        }
        finally
        {
            Interlocked.CompareExchange(ref slot, cached, _building);
        }

        return program.Handlers.Length == 0 ? Declined : vm.RunBasicBlocks(program, ref stack, ref gas, ref programCounter, flags);
    }

    protected internal override void OnInterpreted(CodeInfo codeInfo, int opCodes)
    {
        ref object? slot = ref CodeState(codeInfo);
        object? cached = Volatile.Read(ref slot);
        if (cached is null)
        {
            Heat initial = new() { Count = opCodes };
            cached = Interlocked.CompareExchange(ref slot, initial, null);
        }

        if (cached is Heat heat)
            Interlocked.Add(ref heat.Count, opCodes);
    }
}
