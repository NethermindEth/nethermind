// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.Api.Endpoints;

/// <summary>
/// <c>/eth/v1/events</c>: server-sent events for <c>head</c> and <c>finalized_checkpoint</c>.
/// </summary>
internal sealed class EventsEndpoint(BeaconChainSpec spec, BeaconChainStore store, SlotClock slotClock, Func<BeaconApiHead> captureHead, IHostApplicationLifetime lifetime)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly string[] SupportedTopics = ["head", "finalized_checkpoint"];

    private readonly EventCache _events = new();
    private int _activeStreams;

    [HttpGet("/eth/v1/events")]
    public async Task Stream(HttpContext c)
    {
        CancellationToken stopping = lifetime.ApplicationStopping;
        if (Interlocked.Increment(ref _activeStreams) > 32)
        {
            Interlocked.Decrement(ref _activeStreams);
            await ApiErrors.Write(c, StatusCodes.Status503ServiceUnavailable, "Too many event streams.", c.RequestAborted);
            return;
        }
        try
        {
            using CancellationTokenSource streamLifetime = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, stopping);
            c.RequestAborted = streamLifetime.Token;
            await StreamCore(c);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested || c.RequestAborted.IsCancellationRequested) { }
        finally { Interlocked.Decrement(ref _activeStreams); }
    }

    private async Task StreamCore(HttpContext c)
    {
        if (!TryParseTopics(c.Request.Query["topics"], out bool wantsHead, out bool wantsFinalized, out string? error))
        {
            await ApiErrors.Write(c, StatusCodes.Status400BadRequest, error!, c.RequestAborted);
            return;
        }

        c.Response.ContentType = "text/event-stream";
        c.Response.Headers.CacheControl = "no-cache";
        await c.Response.Body.FlushAsync(c.RequestAborted);

        Hash256? lastHead = Hash256.Zero;
        ulong? lastHeadSlot = null;
        ulong lastFinalizedEpoch = ulong.MaxValue;
        try
        {
            while (!c.RequestAborted.IsCancellationRequested)
            {
                BeaconApiHead poll = captureHead();
                StatusMessageV2 status = poll.StatusSource.CurrentStatus;
                if (wantsHead && status.HeadRoot != Hash256.Zero && status.HeadRoot != lastHead
                    && _events.Head(spec, store, poll, slotClock, status.HeadRoot!, lastHeadSlot) is { } headEvent)
                {
                    lastHead = status.HeadRoot;
                    lastHeadSlot = status.HeadSlot;
                    await WriteEventAsync(c, "head", headEvent);
                }

                if (wantsFinalized && status.FinalizedRoot != Hash256.Zero && status.FinalizedEpoch != lastFinalizedEpoch
                    && BlockIdResolver.TryResolve(store, poll, status.FinalizedRoot!.ToString(), out ResolvedBlock finalized, out _, out _))
                {
                    lastFinalizedEpoch = status.FinalizedEpoch;
                    await WriteEventAsync(c, "finalized_checkpoint",
                        CreateFinalizedEvent(spec, store, poll, status.FinalizedEpoch, finalized));
                }

                await Task.Delay(PollInterval, c.RequestAborted);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected or the process is shutting down; nothing left to write.
        }
    }

    private static bool TryParseTopics(StringValues rawTopics, out bool wantsHead, out bool wantsFinalized, out string? error)
    {
        wantsHead = false;
        wantsFinalized = false;
        error = null;

        bool hasTopic = false;
        foreach (string? raw in rawTopics)
        {
            ReadOnlySpan<char> span = raw.AsSpan();
            foreach (Range range in span.Split(','))
            {
                ReadOnlySpan<char> topic = span[range].Trim();
                if (topic.IsEmpty)
                {
                    continue;
                }

                hasTopic = true;
                if (topic.Equals("head", StringComparison.Ordinal))
                {
                    wantsHead = true;
                }
                else if (topic.Equals("finalized_checkpoint", StringComparison.Ordinal))
                {
                    wantsFinalized = true;
                }
                else
                {
                    error = $"Unsupported topic '{topic}'; this node only supports: {string.Join(", ", SupportedTopics)} (it is non-attesting, so validator-duty topics are not produced).";
                    return false;
                }
            }
        }

        if (!hasTopic)
        {
            error = "The 'topics' query parameter is required.";
            return false;
        }

        return true;
    }

    internal static HeadEventDto? CreateHeadEvent(BeaconChainSpec spec, BeaconChainStore store, BeaconApiHead view, Hash256 root, ulong? previousSlot)
    {
        if (!BlockIdResolver.TryResolve(store, view, root.ToString(), out ResolvedBlock head, out _, out _)) return null;
        ulong epoch = spec.GetEpoch(head.Slot);
        if (!TryDependentRoot(spec, store, view, head, epoch, out Hash256? currentRoot)
            || !TryDependentRoot(spec, store, view, head, epoch == 0 ? 0 : epoch - 1, out Hash256? previousRoot)) return null;
        bool epochTransition = previousSlot is { } slot
            ? epoch != spec.GetEpoch(slot) : head.Slot % spec.SlotsPerEpoch == 0;
        return new HeadEventDto(head.Slot.ToString(), root.ToString(), head.StateRoot.ToString(), epochTransition,
            previousRoot!.ToString(), currentRoot!.ToString(), ResponseEnvelope.ExecutionOptimistic(spec, store, view, root));
    }

    internal static FinalizedEventDto CreateFinalizedEvent(BeaconChainSpec spec, BeaconChainStore store, BeaconApiHead view, ulong epoch, ResolvedBlock block) =>
        new(epoch.ToString(), block.Root.ToString(), block.StateRoot.ToString(), ResponseEnvelope.ExecutionOptimistic(spec, store, view, block.Root));

    private static bool TryDependentRoot(BeaconChainSpec spec, BeaconChainStore store, BeaconApiHead view, ResolvedBlock head, ulong epoch, out Hash256? root)
    {
        if (view.ForkChoiceSnapshot is { } snapshot)
        {
            root = ProposerLookaheadSnapshot.FindDependentRoot(snapshot.Nodes, head.Root, epoch * spec.SlotsPerEpoch);
            foreach (ForkChoiceSnapshotNode node in snapshot.Nodes)
                if (node.Root == root && node.Slot < epoch * spec.SlotsPerEpoch) return true;
        }
        // The dependent root can predate the retained fork-choice tree.
        if (epoch == 0) return store.TryGetCanonicalRoot(0, out root);
        ulong targetSlot = epoch * spec.SlotsPerEpoch - 1;
        ResolvedBlock ancestor = head;
        while (ancestor.Slot > targetSlot)
        {
            if (!BlockIdResolver.TryResolve(store, view, ancestor.ParentRoot.ToString(), out ResolvedBlock parent, out _, out _)
                || parent.Slot >= ancestor.Slot)
            {
                root = null;
                return false;
            }
            ancestor = parent;
        }
        root = ancestor.Root;
        return true;
    }

    private static async Task WriteEventAsync<T>(HttpContext c, string eventName, T data)
    {
        string json = JsonSerializer.Serialize(data, BeaconApiJson.Options);
        await c.Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", c.RequestAborted);
        await c.Response.Body.FlushAsync(c.RequestAborted);
    }

    internal sealed class EventCache
    {
        private readonly Lock _lock = new();
        private Hash256? _root;
        private HeadEventDto? _head;
        private ulong _attemptSlot;

        public HeadEventDto? Head(BeaconChainSpec spec, BeaconChainStore store, BeaconApiHead view, SlotClock slotClock, Hash256 root, ulong? previousSlot)
        {
            lock (_lock)
            {
                ulong currentSlot = slotClock.CurrentSlot;
                if (_root != root || (_head is null && _attemptSlot != currentSlot))
                {
                    _head = CreateHeadEvent(spec, store, view, root, null);
                    _root = root;
                    _attemptSlot = currentSlot;
                }
                if (_head is not { } head) return null;
                return head with
                {
                    EpochTransition = previousSlot is { } previous
                        ? spec.GetEpoch(view.StatusSource.CurrentStatus.HeadSlot) != spec.GetEpoch(previous) : head.EpochTransition,
                    ExecutionOptimistic = ResponseEnvelope.ExecutionOptimistic(spec, store, view, root),
                };
            }
        }
    }

    internal sealed record HeadEventDto(
        [property: JsonPropertyName("slot")] string Slot,
        [property: JsonPropertyName("block")] string Block,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("epoch_transition")] bool EpochTransition,
        [property: JsonPropertyName("previous_duty_dependent_root")] string PreviousDutyDependentRoot,
        [property: JsonPropertyName("current_duty_dependent_root")] string CurrentDutyDependentRoot,
        [property: JsonPropertyName("execution_optimistic")] bool ExecutionOptimistic);

    internal sealed record FinalizedEventDto(
        [property: JsonPropertyName("epoch")] string Epoch,
        [property: JsonPropertyName("block")] string Block,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("execution_optimistic")] bool ExecutionOptimistic);
}
