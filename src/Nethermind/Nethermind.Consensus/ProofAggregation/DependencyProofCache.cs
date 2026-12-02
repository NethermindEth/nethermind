// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Metrics = Nethermind.Blockchain.Metrics;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>Serializes EIP-8288 proving, remembers verified aggregates and the statements a builder has proven, and proves
/// production statements off the payload deadline.</summary>
public sealed class DependencyProofCache(ILeanProofVerifier verifier, ILogManager logManager) : ILeanProofVerifier
{
    private const int MaxVerified = 256;
    private const int MaxStatements = 16;
    private const long MaxStatementBytes = 32 * 1024 * 1024;

    private readonly ILogger _logger = logManager.GetClassLogger<DependencyProofCache>();
    private readonly Lock _cacheLock = new();
    private readonly Lock _provingLock = new();
    private readonly Dictionary<ValueHash256, LinkedListNode<ValueHash256>> _verified = [];
    private readonly LinkedList<ValueHash256> _verifiedOrder = [];
    private readonly LinkedList<Statement> _statements = [];
    private long _statementBytes;
    private bool _running;
    private PendingStatement? _pending;

    /// <summary>A proven statement: the dependencies a proof covers.</summary>
    public sealed record Statement(IReadOnlyList<AggregatedDependency> Deps, ValueHash256 DepsHash, byte[] Proof);

    private sealed record PendingStatement(IReadOnlyList<AggregatedDependency> Deps, ValueHash256 DepsHash, AggregationInput Input);

    /// <inheritdoc/>
    public void EnsureAvailable() => verifier.EnsureAvailable();

    /// <inheritdoc/>
    /// <remarks>A proof that verified once for the same claims is accepted again without the native call: a produced block
    /// is verified when proven and again on import.</remarks>
    public bool VerifyAggregate(ReadOnlySpan<byte> proof, IReadOnlyList<AggregatedDependency> claims)
    {
        ValueHash256 key = VerifiedKey(proof, claims);
        lock (_cacheLock)
        {
            if (_verified.TryGetValue(key, out LinkedListNode<ValueHash256>? node))
            {
                _verifiedOrder.Remove(node);
                _verifiedOrder.AddLast(node);
                Interlocked.Increment(ref Metrics.LeanVerificationCacheHits);
                return true;
            }
        }

        if (!verifier.VerifyAggregate(proof, claims)) return false;
        RememberVerified(key);
        return true;
    }

    /// <inheritdoc/>
    /// <remarks>Runs one proving step at a time: leanVM proves under a process-wide lock, so a second caller would only
    /// queue inside it.</remarks>
    public byte[] ProveAggregate(AggregationInput input)
    {
        lock (_provingLock)
        {
            long started = Stopwatch.GetTimestamp();
            byte[] proof = verifier.ProveAggregate(input);
            long elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Interlocked.Increment(ref Metrics.LeanNativeProofs);
            Interlocked.Add(ref Metrics.LeanNativeProveMilliseconds, elapsed);
            Metrics.LeanNativeProveLastMilliseconds = elapsed;
            if (proof.Length is 0 or > Eip8288Constants.MaxDependencyProofBytes)
                throw new InvalidOperationException($"Produced EIP-8288 aggregate is {proof.Length} bytes.");

            // leanVM proves only what its inputs establish, so the aggregate it returns is of exactly the listed claims.
            RememberVerified(VerifiedKey(proof, input.Claims));
            if (_logger.IsDebug)
                _logger.Debug($"EIP-8288 proof in {elapsed} ms, {proof.Length} bytes: {input.Claims.Count} claims from {input.Deps.Count} signatures and {input.RecursiveProofs.Count} aggregates");
            return proof;
        }
    }

    /// <summary>The proof of exactly <paramref name="depsHash"/>, if proven.</summary>
    public bool TryGetProof(in ValueHash256 depsHash, out byte[] proof)
    {
        lock (_cacheLock)
        {
            for (LinkedListNode<Statement>? node = _statements.Last; node is not null; node = node.Previous)
            {
                if (node.Value.DepsHash != depsHash) continue;
                proof = node.Value.Proof;
                return true;
            }
        }

        proof = [];
        return false;
    }

    /// <summary>The proven statement sharing the most dependencies with <paramref name="needed"/>.</summary>
    public Statement? BestOverlap(IReadOnlySet<AggregatedDependency> needed)
    {
        Statement? best = null;
        int bestShared = 0;
        lock (_cacheLock)
        {
            foreach (Statement statement in _statements)
            {
                int shared = 0;
                foreach (AggregatedDependency dependency in statement.Deps)
                {
                    if (needed.Contains(dependency)) shared++;
                }

                if (shared > bestShared) (best, bestShared) = (statement, shared);
            }
        }

        return best;
    }

    /// <summary>The proven statement with the most dependencies, all of them in <paramref name="available"/>.</summary>
    public Statement? LargestWithin(IReadOnlySet<AggregatedDependency> available)
    {
        Statement? best = null;
        lock (_cacheLock)
        {
            foreach (Statement statement in _statements)
            {
                if (statement.Deps.Count <= (best?.Deps.Count ?? 0)) continue;

                bool within = true;
                foreach (AggregatedDependency dependency in statement.Deps)
                {
                    if (available.Contains(dependency)) continue;
                    within = false;
                    break;
                }

                if (within) best = statement;
            }
        }

        return best;
    }

    /// <summary>Records a proven statement for reuse.</summary>
    public void Remember(IReadOnlyList<AggregatedDependency> deps, in ValueHash256 depsHash, byte[] proof)
    {
        Statement statement = new(deps, depsHash, proof);
        lock (_cacheLock)
        {
            while (_statements.Count > 0 && (_statements.Count >= MaxStatements || _statementBytes + proof.Length > MaxStatementBytes))
            {
                _statementBytes -= _statements.First!.Value.Proof.Length;
                _statements.RemoveFirst();
            }

            _statements.AddLast(statement);
            _statementBytes += proof.Length;
        }
    }

    /// <summary>Raised with a scheduled statement's dependency hash once it has been proven and remembered.</summary>
    public event Action<ValueHash256>? ScheduledProofCompleted;

    /// <summary>Whether a scheduled statement is still being proven.</summary>
    public bool IsScheduled
    {
        get
        {
            lock (_cacheLock) return _running;
        }
    }

    /// <summary>Proves a production statement in the background and remembers it for the next build of the same block.</summary>
    /// <remarks>At most one statement runs at a time. A running statement is never cancelled: one that takes longer than a
    /// slot would otherwise never finish while the pending set keeps changing. A statement requested meanwhile waits as the
    /// single pending one, replacing any older pending request.</remarks>
    public void Schedule(IReadOnlyList<AggregatedDependency> deps, in ValueHash256 depsHash, AggregationInput input)
    {
        PendingStatement statement = new(deps, depsHash, input);
        lock (_cacheLock)
        {
            // Tracked under the lock rather than by task completion, which lags the end of Run and would strand the statement.
            if (_running) _pending = statement;
            else Start(statement);
        }
    }

    private void Start(PendingStatement statement)
    {
        _running = true;
        using (ExecutionContext.SuppressFlow())
            _ = Task.Factory.StartNew(() => Run(statement), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Run(PendingStatement statement)
    {
        try
        {
            if (!TryGetProof(statement.DepsHash, out _))
            {
                byte[] proof = DependencyProofAggregator.Prove(statement.Input, this);
                Remember(statement.Deps, statement.DepsHash, proof);
                ScheduledProofCompleted?.Invoke(statement.DepsHash);
            }
        }
        catch (LeanProverBusyException)
        {
            Interlocked.Increment(ref Metrics.LeanBackgroundProofsSkipped);
            if (_logger.IsDebug) _logger.Debug("Scheduled EIP-8288 production proof skipped: the prover is busy");
        }
        catch (Exception exception)
        {
            if (_logger.IsWarn) _logger.Warn($"Scheduled EIP-8288 production proof failed: {exception.Message}");
        }
        finally
        {
            lock (_cacheLock)
            {
                if (_pending is { } next)
                {
                    _pending = null;
                    Start(next);
                }
                else
                {
                    _running = false;
                }
            }
        }
    }

    private void RememberVerified(in ValueHash256 key)
    {
        lock (_cacheLock)
        {
            if (_verified.ContainsKey(key)) return;
            if (_verified.Count >= MaxVerified)
            {
                _verified.Remove(_verifiedOrder.First!.Value);
                _verifiedOrder.RemoveFirst();
            }

            _verified.Add(key, _verifiedOrder.AddLast(key));
        }
    }

    /// <remarks>Claims are hashed in canonical order, as leanVM accepts them in any.</remarks>
    private static ValueHash256 VerifiedKey(ReadOnlySpan<byte> proof, IReadOnlyList<AggregatedDependency> claims)
    {
        KeccakHash hash = KeccakHash.Create();
        hash.Update(Eip8288Dependencies.ComputeDepsHash(claims).Bytes);
        hash.Update(proof);
        return hash.GenerateValueHash();
    }
}
