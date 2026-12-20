// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Nethermind.JsonRpc
{
    public static class JsonRpcConfigExtension
    {
        private static readonly ConcurrentQueue<DeadlineCancellationTokenSource> _ctsPool = new();
        private const int MaxPoolSize = 64;
        private static int _ctsPoolSize;
        private static readonly AsyncLocal<FlowTimeout?> _flowTimeout = new();

        /// <summary>
        /// Hands <paramref name="cts"/> to the next <see cref="BuildTimeoutCancellationToken"/> in the current async flow,
        /// and keeps it out of the shared pool when <see cref="ReturnTimeoutCancellationToken"/> gets it back.
        /// </summary>
        /// <remarks>
        /// Lets tests observe and cancel the source a request rents. Passing it through the shared pool instead would let
        /// a request of any concurrently running test take it.
        /// </remarks>
        internal static void UseForNextTimeoutInFlow(CancellationTokenSource cts) => _flowTimeout.Value = new FlowTimeout(cts);

        /// <summary>Ends the timeout override and reports whether the flow returned its source for reuse.</summary>
        internal static bool EndTimeoutInFlow(CancellationTokenSource cts)
        {
            bool returned = WasTimeoutReturnedInFlow(cts);
            _flowTimeout.Value = null;
            return returned;
        }

        internal static bool WasTimeoutReturnedInFlow(CancellationTokenSource cts)
        {
            FlowTimeout? flow = _flowTimeout.Value;
            return flow is not null && ReferenceEquals(flow.Source, cts) && Volatile.Read(ref flow.State) == FlowTimeout.Returned;
        }

        /// <summary>The size of the debug module pool: <see cref="IJsonRpcConfig.DebugModuleConcurrentInstances"/>, or the processor count up to 16.</summary>
        public static int GetDebugModuleConcurrentInstances(this IJsonRpcConfig config) =>
            config.DebugModuleConcurrentInstances ?? Math.Min(Environment.ProcessorCount, 16);

        /// <summary>The size of the trace module pool: <see cref="IJsonRpcConfig.TraceModuleConcurrentInstances"/>, or the processor count.</summary>
        public static int GetTraceModuleConcurrentInstances(this IJsonRpcConfig config) =>
            config.GetTraceModuleConcurrentInstances(Environment.ProcessorCount);

        internal static int GetTraceModuleConcurrentInstances(this IJsonRpcConfig config, int processorCount) =>
            config.TraceModuleConcurrentInstances ?? processorCount;

        public static void EnableModules(this IJsonRpcConfig config, params string[] modules)
        {
            HashSet<string> enabledModules = config.EnabledModules.ToHashSet();
            for (int i = 0; i < modules.Length; i++)
            {
                enabledModules.Add(modules[i]);
            }
            config.EnabledModules = enabledModules.ToArray();
        }

        /// <summary>
        /// Rents a <see cref="CancellationTokenSource"/> that timeouts after <see cref="IJsonRpcConfig.Timeout"/>.
        /// When debugger is attached, no timeout is applied.
        /// Call <see cref="ReturnTimeoutCancellationToken"/> to return to pool.
        /// </summary>
        public static CancellationTokenSource BuildTimeoutCancellationToken(this IJsonRpcConfig config)
        {
            // The flows forked after the plant share it, so the exchange hands the source out only once.
            if (_flowTimeout.Value is { } flow
                && Interlocked.CompareExchange(ref flow.State, FlowTimeout.Rented, FlowTimeout.Planted) == FlowTimeout.Planted)
            {
                flow.Source.CancelAfter(config.Timeout);
                return flow.Source;
            }

            if (Debugger.IsAttached)
            {
                return new CancellationTokenSource();
            }

            if (_ctsPool.TryDequeue(out DeadlineCancellationTokenSource? cts))
            {
                Interlocked.Decrement(ref _ctsPoolSize);
            }
            else
            {
                cts = new DeadlineCancellationTokenSource();
            }

            cts.Rent(config.Timeout);
            return cts;
        }

        /// <summary>
        /// Rents a timeout source like <see cref="BuildTimeoutCancellationToken"/> for a caller whose token does not outlive the lease.
        /// </summary>
        internal static RentedTimeout RentTimeout(this IJsonRpcConfig config) => new(config.BuildTimeoutCancellationToken());

        /// <summary>
        /// Returns a source from <see cref="BuildTimeoutCancellationToken"/> to the pool if it was not cancelled, otherwise disposes it.
        /// Any other source is disposed, except one planted by <see cref="UseForNextTimeoutInFlow"/> in this flow and not cancelled.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReturnTimeoutCancellationToken(CancellationTokenSource cts)
        {
            if (cts is DeadlineCancellationTokenSource pooled)
            {
                if (pooled.TryEndLease())
                {
                    if (Interlocked.Increment(ref _ctsPoolSize) <= MaxPoolSize)
                    {
                        _ctsPool.Enqueue(pooled);
                        return;
                    }

                    Interlocked.Decrement(ref _ctsPoolSize);
                }
            }
            else if (cts.TryReset() && _flowTimeout.Value is { } flow && ReferenceEquals(flow.Source, cts))
            {
                Volatile.Write(ref flow.State, FlowTimeout.Returned);
                return;
            }

            cts.Dispose();
        }

        /// <summary>A pooled timeout source whose rent and return do not touch the runtime timer queue in the common case.</summary>
        /// <remarks>
        /// <see cref="CancellationTokenSource.CancelAfter(int)"/> and <see cref="CancellationTokenSource.TryReset"/> each take
        /// the timer queue lock. A rent here only stores its deadline. The own timer is armed when it is idle or due after the
        /// new deadline; when it fires, it cancels the current lease if its deadline has passed, or re-arms for that deadline.
        /// <para>
        /// A lease ends through one compare-exchange of the odd <see cref="_lease"/> value, done either by the timer, which then
        /// cancels, or by the return, which then resets. So a cancel never reaches a later lease, and a source the timer ended is
        /// never pooled again.
        /// </para>
        /// <para>
        /// A rent publishes its lease and then reads <see cref="_armedDue"/>; a timer callback clears <see cref="_armedDue"/> and
        /// then reads the lease, both with a full fence between. So either the rent sees the timer idle and arms it, or the
        /// callback sees the lease, and no rented lease is left without a timer.
        /// </para>
        /// </remarks>
        private sealed class DeadlineCancellationTokenSource : CancellationTokenSource
        {
            private const long NotArmed = long.MaxValue;

            /// <summary>
            /// How early, in milliseconds of <see cref="Environment.TickCount64"/>, a firing timer may cancel. Absorbs the rounding
            /// difference between that clock and the timer queue clock, so a timer due at the deadline does not re-arm for 1 ms.
            /// </summary>
            private const long ClockSlack = 1;

            private readonly Lock _armLock = new();
            private readonly Timer _timer;
            private long _deadline;
            private long _armedDue = NotArmed;
            private long _lease;

            public DeadlineCancellationTokenSource()
            {
                // Like the timer of CancelAfter, this one must not keep the async locals of the first renter alive.
                if (ExecutionContext.IsFlowSuppressed())
                {
                    _timer = CreateTimer();
                }
                else
                {
                    using AsyncFlowControl flowControl = ExecutionContext.SuppressFlow();
                    _timer = CreateTimer();
                }
            }

            private Timer CreateTimer() =>
                new(static state => ((DeadlineCancellationTokenSource)state!).OnTimer(), this, Timeout.Infinite, Timeout.Infinite);

            /// <summary>Starts a lease that is cancelled <paramref name="timeout"/> milliseconds from now.</summary>
            /// <param name="timeout">The timeout in milliseconds; <see cref="Timeout.Infinite"/> for none, 0 to cancel at once.</param>
            public void Rent(int timeout)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(timeout, Timeout.Infinite);
                long deadline = timeout == Timeout.Infinite ? NotArmed : Environment.TickCount64 + timeout;
                Volatile.Write(ref _deadline, deadline);
                Interlocked.Increment(ref _lease);

                if (timeout == 0)
                {
                    Cancel();
                }
                else if (Volatile.Read(ref _armedDue) > deadline)
                {
                    Arm(deadline);
                }
            }

            /// <summary>Ends the lease and resets the source for the next one.</summary>
            /// <returns>Whether the source can be rented again; <see langword="false"/> when it was cancelled.</returns>
            public bool TryEndLease()
            {
                long lease = Volatile.Read(ref _lease);
                return (lease & 1) != 0
                    && Interlocked.CompareExchange(ref _lease, lease + 1, lease) == lease
                    && TryReset();
            }

            private void OnTimer()
            {
                Interlocked.Exchange(ref _armedDue, NotArmed);
                while (true)
                {
                    long lease = Volatile.Read(ref _lease);
                    if ((lease & 1) == 0) return;

                    long deadline = Volatile.Read(ref _deadline);
                    if (deadline - Environment.TickCount64 > ClockSlack)
                    {
                        Arm(deadline);
                        return;
                    }

                    if (Interlocked.CompareExchange(ref _lease, lease + 1, lease) == lease)
                    {
                        try
                        {
                            Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // A disposed source has no renter left to observe the token.
                        }

                        return;
                    }
                }
            }

            private void Arm(long deadline)
            {
                lock (_armLock)
                {
                    if (_armedDue <= deadline) return;

                    Volatile.Write(ref _armedDue, deadline);
                    try
                    {
                        _timer.Change(Math.Max(deadline - Environment.TickCount64, 0), Timeout.Infinite);
                    }
                    catch (ObjectDisposedException)
                    {
                        // The renter disposed the source instead of returning it, so it is never rented again.
                    }
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _timer.Dispose();
                }

                base.Dispose(disposing);
            }
        }

        private sealed class FlowTimeout(CancellationTokenSource source)
        {
            public const int Planted = 0;
            public const int Rented = 1;
            public const int Returned = 2;

            public readonly CancellationTokenSource Source = source;
            public int State = Planted;
        }
    }
}
