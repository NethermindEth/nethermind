// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Logging;

namespace Nethermind.JsonRpc.TraceStore.Ots;

/// <summary>Owns validated memberships independently of chain selection and the publication worker.</summary>
/// <remarks>The state barrier depends on this owner, so checkpoint storage survives state disposal.</remarks>
internal sealed class PackedHistoryRecovery(IDbFactory factory, ILogManager logs, bool coordinated,
    long? finalizedBufferBytes = null, long maxTailBytes = 1024L * 1024 * 1024, int maxTailBlocks = PackedHistoryPendingBlocks.MaxBlocks) : IDisposable
{
    internal Lock Gate { get; } = new();
    internal bool Coordinated => coordinated;
    internal long FinalizedBufferBytes { get; } = finalizedBufferBytes is > 0 ? finalizedBufferBytes.Value
        : ReadPositive("NETHERMIND_PK64_FINALIZED_BUFFER_MIB", 250, 500) * 1024 * 1024;
    internal long ReusedStateCheckpoints { get; private set; }
    internal long BoundaryCheckpoints { get; private set; }
    private readonly ILogger _logger = logs.GetClassLogger<PackedHistoryRecovery>();
    private PackedHistoryPendingBlocks? _pending;
    private TraceAddressIndex.Checkpoint? _anchor;
    private bool _disposed;
    private long _lastLoggedCheckpoint;

    internal PackedHistoryPendingBlocks Open(TraceAddressIndex.Checkpoint anchor)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pending is not null)
            {
                if (_anchor != anchor) throw new InvalidDataException("Packed recovery anchor changed");
                return _pending;
            }
            _pending = new(factory.CreateDb(new(PackedHistoryPendingBlocks.DbName, "otsPackedHistoryTail")
                { PersistRepairMarkerUntilAcknowledged = true }), anchor, coordinated, maxTailBytes, maxTailBlocks);
            _anchor = anchor;
            LogRuntimeIdentity(anchor);
            return _pending;
        }
    }

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Optional loaded-file diagnostic: single-file or unreadable assemblies explicitly report identity unavailable, never a substitute DLL hash.")]
    private void LogRuntimeIdentity(TraceAddressIndex.Checkpoint anchor)
    {
        if (!_logger.IsInfo) return;
        Assembly assembly = typeof(PackedHistoryRecovery).Assembly;
        string path = string.Empty;
        string digest;
        try
        {
            path = assembly.Location;
            if (path.Length == 0) digest = "unavailable(single-file)";
            else
            {
                using FileStream stream = File.OpenRead(path);
                digest = Convert.ToHexString(SHA256.HashData(stream));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            digest = $"unavailable({error.GetType().Name})";
        }
        string revision = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "unavailable(no-informational-version)";
        if (path.Length == 0) path = "unavailable(single-file)";
        _logger.Info($"PK64 recovery: assemblyPath={path}, assemblySha256={digest}, informationalVersion={revision}, mode={(coordinated ? "flat-state-coordinated-ram" : "per-block-durable-fallback")}, start={anchor.To + 1}, parent={anchor.Hash}, finalizedBufferEncodedBytes={FinalizedBufferBytes}, retainedRecords={_pending?.Count ?? 0}, retainedEncodedBytes={_pending?.Bytes ?? 0}.");
    }

    internal void CheckpointReusableState()
    {
        lock (Gate) { ReusedStateCheckpoints++; CheckpointCore(); }
    }

    internal void Checkpoint()
    {
        lock (Gate) { BoundaryCheckpoints++; CheckpointCore(); }
    }

    private void CheckpointCore()
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _pending?.Checkpoint(CancellationToken.None);
            if (_pending is { Checkpoints: > 0 } pending && pending.Checkpoints != _lastLoggedCheckpoint
                && (pending.Checkpoints & (pending.Checkpoints - 1)) == 0 && _logger.IsDebug)
            {
                _lastLoggedCheckpoint = pending.Checkpoints;
                _logger.Debug($"PK64 checkpoints={pending.Checkpoints}, records={pending.Count}, bytes={pending.Bytes}.");
            }
        }
    }

    internal static bool Enabled
    {
        get
        {
            string? value = Environment.GetEnvironmentVariable("NETHERMIND_PK64_STATE_COORDINATED");
            return value switch
            {
                null or "false" => false,
                "true" => true,
                _ => throw new ArgumentException("NETHERMIND_PK64_STATE_COORDINATED must be true or false.")
            };
        }
    }

    private static long ReadPositive(string name, long fallback, long maximum)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (value is null) return fallback;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) || parsed <= 0 || parsed > maximum)
            throw new ArgumentException($"{name} must be an integer between 1 and {maximum} MiB.");
        return parsed;
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed) return;
            try
            {
                Checkpoint();
                if (_logger.IsInfo) _logger.Info($"PK64 recovery stopped: checkpoints={_pending?.Checkpoints ?? 0}, boundaryCalls={BoundaryCheckpoints}, reusedStateCalls={ReusedStateCheckpoints}, records={_pending?.Count ?? 0}, bytes={_pending?.Bytes ?? 0}.");
            }
            finally { _disposed = true; _pending?.Dispose(); }
        }
    }
}

/// <summary>Keeps checkpoint storage alive until every state barrier consumer has been disposed.</summary>
internal sealed class PackedHistoryRecoveryBarrier : IStatePersistenceBarrier
{
    private readonly IStatePersistenceBarrier _inner;
    private readonly PackedHistoryRecovery _recovery;

    public PackedHistoryRecoveryBarrier(IStatePersistenceBarrier inner, PackedHistoryRecovery recovery)
    {
        if (!inner.IsEnabled) throw new InvalidOperationException("PK64 requires an enabled state persistence barrier.");
        _inner = inner;
        _recovery = recovery;
        // Drain callbacks propagate all errors, including disposal; a failed checkpoint must stop state writes.
        inner.RegisterDrain(recovery.Checkpoint);
    }

    public bool IsEnabled => _inner.IsEnabled;
    public void RegisterDrain(Action drain) => _inner.RegisterDrain(drain);
    public void RegisterFlush(Action flush) => _inner.RegisterFlush(flush);
    public void FlushDeferred()
    {
        _inner.FlushDeferred();
        GC.KeepAlive(_recovery);
    }
}
