// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;

namespace Nethermind.Evm;

public abstract partial class FrameCodeRunner<TGasPolicy>
{
    // The built-in prewarmer needs the active fork's handlers. Keep the plugin callback independent of them.
    internal virtual void ReportInterpreted(CodeInfo codeInfo, int opCodes, OpcodeBodySet bodies) => OnInterpreted(codeInfo, opCodes);

    /// <summary>Stores runner state shared by all machines and threads executing this code.</summary>
    /// <remarks>
    /// The VM recognizes a warm map when the built-in runner is active. Other runners own their state.
    /// Use <see cref="System.Threading.Interlocked.CompareExchange{T}(ref T, T, T)"/> to publish it without replacing another runner's state.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static ref object? CodeState(CodeInfo codeInfo) => ref codeInfo.FrameCodeRunnerState;

    /// <summary>What each entry of <paramref name="spec"/>'s untraced dispatch table runs.</summary>
    /// <remarks>The first call for a spec instance builds a table, which takes tens of microseconds.</remarks>
    protected static OpcodeBodySet GetOpcodeBodySet(IReleaseSpec spec) => VirtualMachine<TGasPolicy>.GetOpcodeBodySet(spec);

    /// <summary>Polls cancellation as the dispatch loop does, throwing the loop's own exception.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static void PollCancellation(VirtualMachine<TGasPolicy> vm)
    {
        if (vm.TxTracer.IsCancelled)
            VirtualMachineStatics.ThrowOperationCanceledException();
    }

    /// <summary>The opcodes after which the dispatch loop polls at its next taken jump.</summary>
    protected static int CancellationPollInterval => VirtualMachine<TGasPolicy>.CancellationPollInterval;

    /// <summary>The external request the offered frame runs for, or <see cref="ExternalRequest.None"/> when its thread runs none.</summary>
    /// <remarks>Read on the thread of the offer. Every frame of one request reads the same id (<see cref="ExternalRequest"/>).</remarks>
    protected static long RequestId => ExternalRequest.Current;
}
