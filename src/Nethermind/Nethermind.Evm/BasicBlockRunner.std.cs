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

        ref object? slot = ref CodeState(codeInfo);
        object? cached = Volatile.Read(ref slot);
        if (cached is not BasicBlockProgram program || program.BodySetId != bodies.Id)
        {
            // Leave other runners' state alone. Only one caller builds, while concurrent calls keep interpreting.
            if (cached is not (null or Heat or BasicBlockProgram)) return Declined;
            if (cached is not BasicBlockProgram && (cached is Heat heat ? Volatile.Read(ref heat.Count) : 0) < _threshold)
                return DeclinedReportingOpcodes;
            if (Interlocked.CompareExchange(ref slot, _building, cached) != cached) return Declined;
            try
            {
                program = BasicBlockProgram.Build(codeInfo, bodies, (int)programCounter,
                    VirtualMachine<EthereumGasPolicy>.FinishRunHandler, VirtualMachine<EthereumGasPolicy>.FinishPlainHandler);
                cached = program;
            }
            finally
            {
                Interlocked.CompareExchange(ref slot, cached, _building);
            }
        }

        if (program.Handlers.Length == 0) return Declined;
        return vm.RunBasicBlocks(program, ref stack, ref gas, ref programCounter, flags);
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
