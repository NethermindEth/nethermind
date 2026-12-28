// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Core;

/// <summary>
/// Handles one message.
/// </summary>
public interface IMessageHandler<TMessage>
{
    void HandleMessage(TMessage message);
}

/// <summary>
/// Handles multiple resources that can be represented as individual messages.
/// </summary>
/// <remarks>
/// The caller has already admitted the resources for dispatch. Implementations should send
/// them directly instead of submitting them back through the same admission path.
/// </remarks>
public interface IBatchMessageHandler<TMessage, TResourceId> : IMessageHandler<TMessage>
{
    /// <summary>
    /// Handles a synchronous batch of resource identifiers that can each be represented as a single message.
    /// </summary>
    /// <param name="resourceIds">Resource identifiers valid only for the duration of this call; copy them before deferring work.</param>
    void HandleMessages(ReadOnlySpan<TResourceId> resourceIds);
}

/// <summary>Handles a batch of resources together with the request-generation token for each resource.</summary>
/// <remarks>
/// Retry-aware handlers use the tokens to preserve the identity of the request attempt that admitted each resource.
/// Implementations that do not need that identity can continue implementing <see cref="IBatchMessageHandler{TMessage, TResourceId}"/> only.
/// </remarks>
public interface IGenerationAwareBatchMessageHandler<TMessage, TResourceId> : IBatchMessageHandler<TMessage, TResourceId>
{
    /// <summary>Handles resources with the generation under which each request was admitted.</summary>
    /// <param name="resourceIds">Resource identifiers valid for the duration of this call.</param>
    /// <param name="requestGenerations">The matching request-generation token for each resource.</param>
    void HandleMessages(ReadOnlySpan<TResourceId> resourceIds, ReadOnlySpan<long> requestGenerations);
}
