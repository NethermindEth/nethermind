// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nethermind.Evm.Tracing;

public static class TracerExtensions
{
    public static CancellationTxTracer WithCancellation(this ITxTracer txTracer, CancellationToken cancellationToken) => new(txTracer, cancellationToken);

    public static CancellationBlockTracer WithCancellation(this IBlockTracer blockTracer, CancellationToken cancellationToken) =>
        new(blockTracer, cancellationToken);

    public static T? GetTracer<T>(this ITxTracer? txTracer)
        where T : class, ITxTracer
    {
        if (txTracer is null)
            return null;
        if (txTracer is T foundTracer)
        {
            return foundTracer;
        }
        if (txTracer is ITxTracerWrapper txTracerWrapper)
        {
            return GetTracer<T>(txTracerWrapper.InnerTracer);
        }
        if (txTracer is CompositeTxTracer compositeTxTracer)
        {
            foreach (ITxTracer tracer in compositeTxTracer._txTracers)
            {
                if (GetTracer<T>(tracer) is T foundTracer2)
                {
                    return foundTracer2;
                }
            }
        }
        return null;
    }

    internal static bool Any<T>(this ITxTracer txTracer, Func<T, bool> predicate)
        where T : class, ITxTracer
    {
        if (txTracer is T foundTracer && predicate(foundTracer))
            return true;

        if (txTracer is ITxTracerWrapper txTracerWrapper && Any(txTracerWrapper.InnerTracer, predicate))
            return true;

        if (txTracer is CompositeTxTracer compositeTxTracer)
        {
            foreach (ITxTracer tracer in compositeTxTracer._txTracers)
            {
                if (Any(tracer, predicate))
                    return true;
            }
        }

        return false;
    }

    internal static void ForEach<T, TState>(this ITxTracer txTracer, Func<T, bool> predicate, TState state, Action<T, TState> action)
        where T : class, ITxTracer
    {
        if (txTracer is T foundTracer && predicate(foundTracer))
        {
            action(foundTracer, state);
            return;
        }

        if (txTracer is ITxTracerWrapper txTracerWrapper)
        {
            ForEach(txTracerWrapper.InnerTracer, predicate, state, action);
        }
        else if (txTracer is CompositeTxTracer compositeTxTracer)
        {
            foreach (ITxTracer tracer in compositeTxTracer._txTracers)
            {
                ForEach(tracer, predicate, state, action);
            }
        }
    }

    /// <summary>Reports the EIP-8037 state-gas reservoir that the action reported next is entered with.</summary>
    internal static void ReportActionStateGasReservoir(this ITxTracer txTracer, long reservoir) =>
        txTracer.ForEach<ITraceActionStateGas, ulong>(
            static tracer => tracer.IsTracingActions, (ulong)Math.Max(0, reservoir),
            static (tracer, value) => tracer.ReportActionStateGasReservoir(value));

    /// <summary>Reports the EIP-8037 execution gas and state-gas reservoir of a transaction's creation that collides with an existing account.</summary>
    internal static void ReportCollidedCreation(this ITxTracer txTracer, ulong gas, long reservoir)
    {
        txTracer.ReportActionStateGasReservoir(reservoir);
        txTracer.ForEach<ITraceActionStateGas, ulong>(
            static tracer => tracer.IsTracingActions, gas,
            static (tracer, value) => tracer.ReportCollidedCreationGas(value));
    }

    /// <summary>Reports the EIP-8037 state gas of the action that returns or reverts next.</summary>
    internal static void ReportActionStateGasUsed(this ITxTracer txTracer, long stateGasUsed, long reservoir) =>
        txTracer.ForEach<ITraceActionStateGas, (long Used, ulong Reservoir)>(
            static tracer => tracer.IsTracingActions, (stateGasUsed, (ulong)Math.Max(0, reservoir)),
            static (tracer, state) => tracer.ReportActionStateGasUsed(state.Used, state.Reservoir));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void TraceBytes(this ITxTracer tracer, in byte value, int length) => tracer.ReportStackPush(MemoryMarshal.CreateReadOnlySpan(in value, length));
}
