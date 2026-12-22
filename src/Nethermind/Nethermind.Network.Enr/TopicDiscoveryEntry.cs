// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Enr;

/// <summary>
/// An entry signalling support for topic discovery.
/// </summary>
public sealed class TopicDiscoveryEntry(ReadOnlyMemory<byte> version) : EnrContentEntry<ReadOnlyMemory<byte>>(version)
{
    public static TopicDiscoveryEntry Current { get; } = new(new byte[] { 1 });

    /// <summary>Whether the ENR advertises this implementation's TopDisc version.</summary>
    public static bool IsSupported(NodeRecord record) => record.GetValue<ReadOnlyMemory<byte>>(EnrContentKey.TopicDiscovery) is { } version && version.Span is [1];

    public override string Key => EnrContentKey.TopicDiscovery;

    protected override int GetRlpLengthOfValue() => Rlp.LengthOf(Value.Span);

    protected override void EncodeValue(ref RlpWriter writer) => writer.Encode(Value.Span);
}
