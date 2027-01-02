// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.Logging;

namespace Nethermind.JsonRpc.Modules.DebugModule;

internal sealed class TraceChainSubscription : Subscription, IPostAcknowledgementActivation
{
    // Bound detached block results as well as replay work without holding a module during socket writes.
    private static readonly ConditionalWeakTable<IJsonRpcDuplexClient, SemaphoreSlim> InFlightBlocks = [];
    private readonly SemaphoreSlim _inFlightBlock;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly ISubscriptionRegistration _manager;
    private Func<TraceChainSubscription, CancellationToken, Task>? _produce;
    private IRpcModule? _lease;
    private IExclusiveRpcModulePool? _rentalPool;
    private Action<IRpcModule>? _returnRental;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Completion => _completion.Task;
    private bool _activated;
    private bool _producerFinished;
    private bool _cancellationFinished = true;
    private bool _finished;
    private bool _disposed;

    internal TraceChainSubscription(IJsonRpcDuplexClient client, ISubscriptionRegistration manager, ILogger logger,
        Func<TraceChainSubscription, CancellationToken, Task> produce) : base(client, 1)
    {
        _manager = manager;
        _inFlightBlock = InFlightBlocks.GetValue(client, static _ => new SemaphoreSlim(1, 1));
        _logger = logger;
        _produce = produce;
        client.Closed += OnClosed;
    }

    public override string Type => "traceChain";

    internal bool IsDisposed { get { lock (_gate) return _disposed; } }

    internal void ConfigureRental(IExclusiveRpcModulePool pool, Action<IRpcModule> returnRental)
    {
        lock (_gate)
        {
            if (_finished) return;
            _rentalPool = pool;
            _returnRental = returnRental;
        }
    }

    internal bool OwnLease(IRpcModule rented)
    {
        lock (_gate)
        {
            if (_finished) return false;
            _lease = rented;
            return true;
        }
    }

    void IPostAcknowledgementActivation.Activate() => Activate();
    void IPostAcknowledgementActivation.Abort() => Abort();

    internal void Activate()
    {
        lock (_gate)
        {
            if (_finished || _disposed || _activated) return;
            _activated = true;
            // A replay lease stays owned until execution and cancellation callbacks have exited.
            _ = Task.Run(RunAsync);
        }
    }

    internal async Task SendAsync(TraceChainBlock result, CancellationToken token)
    {
        using JsonRpcResult message = JsonRpcResult.Single(new TraceChainNotification(Id, result), default);
        try
        {
            await JsonRpcDuplexClient.SendJsonRpcResult(message, token);
        }
        catch (ObjectDisposedException exception) when (JsonRpcDuplexClient.IsClosed)
        {
            throw new OperationCanceledException("The subscription connection is closed.", exception, token);
        }
    }

    internal async Task<bool> ReplayBlockAsync(Func<Block> findBlock, bool sendEmpty, TraceChainOptions options, GethTraceOptions effective, CancellationToken token)
    {
        await _inFlightBlock.WaitAsync(token);
        TraceChainBlock? result = null;
        try
        {
            token.ThrowIfCancellationRequested();
            Block block = findBlock();
            if (block.Transactions.Length == 0)
            {
                if (sendEmpty) await SendAsync(new TraceChainBlock(block.Number, block.Hash!, []), token);
                return !IsDisposed;
            }

            Action<IRpcModule> returnRental = _returnRental!;
            IRpcModule rented = await _rentalPool!.RentExclusive(token);
            bool transferred = false;
            try
            {
                transferred = OwnLease(rented);
                if (!transferred) return false;
                token.ThrowIfCancellationRequested();
                DebugRpcModule module = rented as DebugRpcModule
                    ?? throw new InvalidOperationException("The rented module does not support chain replay.");
                // Unlink the completed block and join any active parent callback before returning its module.
                using CancellationTokenSource blockCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                result = module.TraceChainBlock(block, options, effective, blockCancellation.Token);
            }
            finally
            {
                if (!transferred) returnRental(rented);
                else ReturnBlockLease();
            }
            // Disposal may retain the rental until cancellation callbacks finish; don't wait on the socket in that case.
            if (IsDisposed) return false;
            // A batch can hold the socket lock while renting a module for its next item.
            await SendAsync(result, token);
        }
        finally
        {
            try
            {
                if (result is not null)
                    foreach (TraceChainTransaction? trace in result.Traces) trace?.Result?.Dispose();
            }
            finally
            {
                _inFlightBlock.Release();
            }
        }
        return !IsDisposed;
    }

    private void ReturnBlockLease()
    {
        IRpcModule? lease;
        Action<IRpcModule>? returnRental;
        lock (_gate)
        {
            // Cancellation callbacks may still touch the module; TryFinish returns it after they exit.
            if (_disposed) return;
            lease = _lease;
            _lease = null;
            returnRental = _returnRental;
        }
        if (lease is not null)
        {
            ArgumentNullException.ThrowIfNull(returnRental);
            returnRental(lease);
        }
    }

    private async Task RunAsync()
    {
        try
        {
            CancellationToken token = _cancellation.Token;
            token.ThrowIfCancellationRequested();
            await _produce!(this, token);
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested || JsonRpcDuplexClient.IsClosed)
        {
            if (_logger.IsDebug) _logger.Debug($"{Type} subscription {Id} cancelled.");
        }
        catch (Exception exception)
        {
            if (_logger.IsWarn) _logger.Warn($"{GetErrorMsg()} {exception.Message}");
        }
        finally
        {
            lock (_gate) _producerFinished = true;
            TryFinish();
        }
    }

    private void OnClosed(object? sender, EventArgs args) => Abort();

    internal void Abort()
    {
        Dispose();
        _manager.RemoveSubscription(JsonRpcDuplexClient, Id);
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            if (_disposed || _finished) return;
            _disposed = true;
            _producerFinished |= !_activated;
            // Reserve CTS ownership before leaving the lock: replay can finish before CancelAsync starts.
            _cancellationFinished = false;
        }
        _ = CancelAsync();
    }

    private async Task CancelAsync()
    {
        try
        {
            await _cancellation.CancelAsync();
        }
        catch (Exception exception)
        {
            if (_logger.IsWarn) _logger.Warn($"{GetErrorMsg()} Cancellation callback failed: {exception.Message}");
        }
        finally
        {
            lock (_gate) _cancellationFinished = true;
            TryFinish();
        }
    }

    private void TryFinish()
    {
        IRpcModule? lease;
        Action<IRpcModule>? returnRental;
        lock (_gate)
        {
            if (_finished || !_producerFinished || !_cancellationFinished) return;
            _finished = true;
            _produce = null;
            _rentalPool = null;
            returnRental = _returnRental;
            _returnRental = null;
            lease = _lease;
            _lease = null;
        }
        _cancellation.Dispose();
        JsonRpcDuplexClient.Closed -= OnClosed;
        base.Dispose();
        try
        {
            if (lease is not null)
            {
                ArgumentNullException.ThrowIfNull(returnRental);
                returnRental(lease);
            }
        }
        finally
        {
            _completion.TrySetResult();
        }
    }
}

internal sealed class PendingTraceChainResponse(TraceChainSubscription subscription) : ResultWrapper<string>, IPostAcknowledgementResponse
{
    private bool _handedToSink;
    internal TraceChainSubscription Subscription { get; } = subscription;

    void IPostAcknowledgementResponse.ConfigureRental(IExclusiveRpcModulePool pool, Action<IRpcModule> returnRental) =>
        Subscription.ConfigureRental(pool, returnRental);

    IPostAcknowledgementActivation IPostAcknowledgementResponse.TakeActivation() => TakeActivation();

    internal TraceChainSubscription TakeActivation()
    {
        _handedToSink = true;
        return Subscription;
    }

    internal override JsonRpcResponse WithResponseContext(in JsonRpcId id, Action? disposableAction)
    {
        _id = id;
        if (disposableAction is not null) AddDisposable(disposableAction);
        return this;
    }

    public override void Dispose()
    {
        if (!_handedToSink) Subscription.Abort();
        base.Dispose();
    }
}
