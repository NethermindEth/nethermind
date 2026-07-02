// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Enr;

/// <summary>
/// An entry signalling support for topic discovery.
/// </summary>
public class TopicDiscoveryEntry(int version) : EnrContentEntry<int>(version)
{
    public const int SupportedVersion = 1;

    public static TopicDiscoveryEntry Current { get; } = new(SupportedVersion);

    public override string Key => EnrContentKey.TopicDiscovery;

    protected override int GetRlpLengthOfValue() => Rlp.LengthOf(Value);

    protected override void EncodeValue<TWriter>(ref TWriter writer) => writer.Encode(Value);
}
