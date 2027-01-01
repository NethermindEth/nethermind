// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.Evm;

/// <summary>Executes frequently used instruction sequences in untraced frames with a single stack and gas check.</summary>
[Experimental("NMEVM0001")]
public sealed class BasicBlockRunner : FrameCodeRunner<EthereumGasPolicy>
{
    private sealed class Heat
    {
        public int Count;
    }

    // RPC calls on another fork can retain up to 16 pairs of maps (1 MiB plus padding).
    // A collision discards only historical work. The block worker keeps its decoded map.
    private sealed class HistoricalMap(BasicBlockProgram head, int bodySetId)
    {
        private static readonly HistoricalMap?[] _entries = new HistoricalMap[16];
        private readonly BasicBlockProgram _head = head;
        private readonly int _bodySetId = bodySetId;
        public int Count;
        public volatile BasicBlockProgram? Program;

        public static HistoricalMap Get(BasicBlockProgram head, int bodySetId)
        {
            uint index = (uint)(RuntimeHelpers.GetHashCode(head) ^ bodySetId) % (uint)_entries.Length;
            ref HistoricalMap? slot = ref _entries[index];
            HistoricalMap? entry = Volatile.Read(ref slot);
            if (entry is null || entry._head != head || entry._bodySetId != bodySetId)
            {
                entry = new(head, bodySetId);
                Volatile.Write(ref slot, entry);
            }
            return entry;
        }
    }

    // A worker marks the map before publication. Only RPC-built maps count towards replacement.
    private const int BlockProcessingMap = -1;
    private static readonly object _building = new();
    private static readonly BasicBlockRunner _processing = new() { IsBlockWorker = true };
    private static readonly BasicBlockRunner _prewarming = new() { IsBlockWorker = true, IsPrewarmer = true };
    private readonly int _threshold;

    private bool IsBlockWorker { get; init; }
    private bool IsPrewarmer { get; init; }

    public BasicBlockRunner() : this(2048) { }

    /// <summary>Shares a runner across block workers. Prewarmers also prepare code as soon as it becomes hot.</summary>
    public static BasicBlockRunner ForBlockProcessing(bool prewarming) => prewarming ? _prewarming : _processing;

    internal BasicBlockRunner(int threshold) => _threshold = threshold;

    internal static bool CanMapLength(int codeLength) => codeLength is >= 3 and <= BasicBlockProgram.MaxCodeLength;

    // Seeding the dispatch map costs one lookup per code byte. A zero threshold forces immediate execution.
    private int Threshold(CodeInfo codeInfo) => _threshold == 0 ? 0 : Math.Max(_threshold, codeInfo.CodeLength);

    protected internal override EvmExceptionType Run(
        VirtualMachine<EthereumGasPolicy> vm, CodeInfo codeInfo, OpcodeBodySet bodies,
        scoped ref EvmStack stack, scoped ref EthereumGasPolicy gas,
        ref nint programCounter, ref int opCodesSincePoll, FrameRunFlags flags)
    {
        if (!vm.CanRunBasicBlocks || bodies.UsesCallDestinations || !CanMapLength(codeInfo.CodeLength))
            return Declined;

        object? cached = Volatile.Read(ref CodeState(codeInfo));
        if (cached is BasicBlockProgram program)
        {
            if (program.BodySetId == bodies.Id)
                return program.Dispatch.Length == 0 ? Declined : vm.RunBasicBlocks(program, ref stack, ref gas, ref programCounter, flags);

            // Block workers switch at activation. Historical calls leave their decoded map in place.
            if (!IsBlockWorker)
            {
                int count = Volatile.Read(ref program.OtherForkOpCodes);
                if (count == BlockProcessingMap)
                {
                    HistoricalMap entry = HistoricalMap.Get(program, bodies.Id);
                    if (entry.Program is not { } historical)
                    {
                        if (_threshold != 0) return DeclinedReportingOpcodes;
                        entry.Program = historical = BasicBlockProgram.Build(codeInfo, bodies, (int)programCounter);
                    }
                    return historical.Dispatch.Length == 0 ? Declined : vm.RunBasicBlocks(historical, ref stack, ref gas, ref programCounter, flags);
                }
                if (count < Threshold(codeInfo)) return DeclinedReportingOpcodes;
            }
        }
        else
        {
            // Leave other runners' state alone. Concurrent calls keep interpreting during a build.
            int count = 0;
            if (cached is Heat heat) count = Volatile.Read(ref heat.Count);
            else if (cached is not null) return Declined;
            if (count < Threshold(codeInfo)) return DeclinedReportingOpcodes;
        }

        return BuildAndRun(vm, codeInfo, bodies, ref stack, ref gas, ref programCounter, cached, flags);
    }

    // Keep construction out of the warm frame's register allocation.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private EvmExceptionType BuildAndRun(
        VirtualMachine<EthereumGasPolicy> vm, CodeInfo codeInfo, OpcodeBodySet bodies,
        scoped ref EvmStack stack, scoped ref EthereumGasPolicy gas,
        ref nint programCounter, object? cached, FrameRunFlags flags)
    {
        BasicBlockProgram? program = TryBuild(codeInfo, bodies, (int)programCounter, cached);
        return program is { Dispatch.Length: > 0 } ? vm.RunBasicBlocks(program, ref stack, ref gas, ref programCounter, flags) : Declined;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private BasicBlockProgram? TryBuild(CodeInfo codeInfo, OpcodeBodySet bodies, int start, object? cached)
    {
        ref object? slot = ref CodeState(codeInfo);
        if (Interlocked.CompareExchange(ref slot, _building, cached) != cached) return null;
        try
        {
            BasicBlockProgram program = BasicBlockProgram.Build(codeInfo, bodies, start);
            if (IsBlockWorker) program.OtherForkOpCodes = BlockProcessingMap;
            cached = program;
            return program;
        }
        finally
        {
            Interlocked.CompareExchange(ref slot, cached, _building);
        }
    }

    internal override void ReportInterpreted(CodeInfo codeInfo, int opCodes, OpcodeBodySet bodies)
    {
        ref object? slot = ref CodeState(codeInfo);
        object? cached = Volatile.Read(ref slot);
        if (cached is null)
        {
            // Init code and witness capture's NoopCodeCache leave no reusable code to prepare.
            if (IsBlockWorker && codeInfo.CodeHash == default) return;
            if (IsPrewarmer && opCodes >= Threshold(codeInfo))
            {
                // Build directly on a hot first call. A racing worker may have installed a counter.
                if (TryBuild(codeInfo, bodies, 0, null) is not null) return;
                cached = Volatile.Read(ref slot);
            }
            else
            {
                Heat initial = new() { Count = opCodes };
                cached = Interlocked.CompareExchange(ref slot, initial, null);
            }
        }

        if (cached is Heat heat)
        {
            Interlocked.Add(ref heat.Count, opCodes);
            // The next transaction starts at zero, even if this frame yielded to a child.
            if (IsPrewarmer && Volatile.Read(ref heat.Count) >= Threshold(codeInfo))
                TryBuild(codeInfo, bodies, 0, heat);
        }
        else if (!IsBlockWorker && cached is BasicBlockProgram program && program.BodySetId != bodies.Id)
        {
            if (Volatile.Read(ref program.OtherForkOpCodes) == BlockProcessingMap)
                ReportHistorical(codeInfo, program, bodies, opCodes);
            else
                Interlocked.Add(ref program.OtherForkOpCodes, opCodes);
        }
    }

    private void ReportHistorical(CodeInfo codeInfo, BasicBlockProgram head, OpcodeBodySet bodies, int opCodes)
    {
        HistoricalMap entry = HistoricalMap.Get(head, bodies.Id);
        // Only the call crossing the threshold prepares the map. A racing eviction just loses heat.
        int threshold = Threshold(codeInfo);
        int count = Interlocked.Add(ref entry.Count, opCodes);
        if (count >= threshold && count - opCodes < threshold)
            entry.Program = BasicBlockProgram.Build(codeInfo, bodies, 0);
    }
}
