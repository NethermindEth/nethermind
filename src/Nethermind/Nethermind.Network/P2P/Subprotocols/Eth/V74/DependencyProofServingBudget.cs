// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V74;

/// <summary>The dependency proof bytes this node serves per second across all <c>eth/74</c> connections, split equally
/// between those requesting proofs.</summary>
/// <remarks>Each connection draws from an allowance refilled at its equal split, up to one second's worth, so more peers do
/// not multiply the disk reads and upload, and none can spend another's share. Connections that requested nothing in the
/// last second leave their share to the rest. A response may overdraw the allowance by its last proof, which later responses
/// repay, so a proof larger than the share is still served.</remarks>
public sealed class DependencyProofServingBudget
{
    /// <summary>Four peers' worth of the per-peer rate, <see cref="Eth74Protocol.MaxServedUnitsPerSecond"/> units of
    /// <see cref="Eth74Protocol.ServeBudgetUnit"/> (16 MiB/s): a lone peer still gets two maximal proofs a second.</summary>
    internal const long MaxServedBytesPerSecond = 4L * Eth74Protocol.MaxServedUnitsPerSecond * Eth74Protocol.ServeBudgetUnit;

    private readonly Lock _lock = new();
    private readonly HashSet<Allowance> _allowances = [];

    /// <summary>Adds a connection to the split, until its allowance is disposed.</summary>
    internal Allowance Join()
    {
        Allowance allowance = new(this);
        lock (_lock) _allowances.Add(allowance);
        return allowance;
    }

    /// <summary>The connections that requested proofs within the last second.</summary>
    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    private int Requesting(long now)
    {
        int requesting = 0;
        foreach (Allowance allowance in _allowances)
        {
            if (allowance.RequestedAt != 0 && now - allowance.RequestedAt < Stopwatch.Frequency) requesting++;
        }

        return requesting;
    }

    /// <summary>One connection's part of the budget.</summary>
    internal sealed class Allowance(DependencyProofServingBudget budget) : IDisposable
    {
        private double _bytes;
        private bool _left;

        /// <summary>When the connection last requested proofs, in timestamp ticks; guarded by the budget's lock.</summary>
        internal long RequestedAt;

        /// <summary>Takes the bytes one response may serve.</summary>
        /// <returns>The response's byte limit, at most <see cref="Eth74Protocol.SoftResponseLimit"/>; zero once it is spent.</returns>
        public long Reserve()
        {
            long now = Stopwatch.GetTimestamp();
            lock (budget._lock)
            {
                if (_left) return 0;
                long elapsed = RequestedAt == 0 ? Stopwatch.Frequency : now - RequestedAt;
                RequestedAt = now;
                double share = (double)MaxServedBytesPerSecond / budget.Requesting(now);
                _bytes = Math.Min(share, _bytes + elapsed * share / Stopwatch.Frequency);
                long reserved = (long)Math.Clamp(_bytes, 0, Eth74Protocol.SoftResponseLimit);
                _bytes -= reserved;
                return reserved;
            }
        }

        /// <summary>Returns the unserved part of a reservation, negative when the response overdrew it.</summary>
        public void Return(long unserved)
        {
            lock (budget._lock) _bytes += unserved;
        }

        public void Dispose()
        {
            lock (budget._lock)
            {
                if (_left) return;
                _left = true;
                budget._allowances.Remove(this);
            }
        }
    }
}
