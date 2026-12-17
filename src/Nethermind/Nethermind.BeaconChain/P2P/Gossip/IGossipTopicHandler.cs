// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Decodes, checks and consumes the messages of a topic added by <see cref="IGossipRouter.AddTopic"/>.</summary>
public interface IGossipTopicHandler
{
    /// <summary>The most bytes a message of the topic decompresses to; a larger one is rejected before it reaches <see cref="Handle"/>.</summary>
    int MaxMessageSize { get; }

    /// <summary>Runs every gossip rule of the topic it can on a message.</summary>
    /// <remarks>Called concurrently. An exception is taken as a local fault, never the sender's, so a malformed message must be dropped as rejected.</remarks>
    /// <param name="payload">The decompressed message, not a copy of one that passed recently.</param>
    GossipTopicResult Handle(ReadOnlySpan<byte> payload);
}

/// <summary>What an <see cref="IGossipTopicHandler"/> decided on a message.</summary>
/// <param name="Reason">Why a dropped message was dropped.</param>
/// <param name="Consume">Takes over a message whose remaining checks run later, and its pending verdict; <c>null</c> when <paramref name="Validity"/> is final.</param>
/// <param name="HeldUntilSlot">The slot whose start <paramref name="Consume"/> waits for; <c>null</c> runs it now.</param>
public readonly record struct GossipTopicResult(MessageValidity Validity, GossipDropReason Reason, Action<GossipVerdict>? Consume, ulong? HeldUntilSlot)
{
    /// <summary>The message passed every rule and the handler has consumed it.</summary>
    public static GossipTopicResult Accept() => new(MessageValidity.Accepted, default, null, null);

    public static GossipTopicResult Drop(MessageValidity validity, GossipDropReason reason) => new(validity, reason, null, null);

    /// <summary>The message passed the rules that can run now; <paramref name="consume"/> runs once its id is marked seen, and gives the verdict then or later.</summary>
    /// <remarks>A <see cref="MessageValidity.Throttled"/> verdict unmarks the id, so a later copy is checked again.</remarks>
    public static GossipTopicResult Defer(Action<GossipVerdict> consume) => new(MessageValidity.Ignored, default, consume, null);

    /// <summary>The message passed the rules that can run now but is early; it is ignored, and <paramref name="consume"/> runs once <paramref name="slot"/> starts, with a verdict only the node itself sees.</summary>
    /// <remarks>The router holds few messages: it throttles one past its bounds.</remarks>
    public static GossipTopicResult HoldUntil(ulong slot, Action<GossipVerdict> consume) => new(MessageValidity.Ignored, default, consume, slot);
}
