// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Numerics;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal static class TopicMessageSerializer
{
    public static T DecodeSaturating<T>(ref RlpReader reader) where T : struct, IBinaryInteger<T>, IMinMaxValue<T>
        => T.TryReadBigEndian(reader.ReadIntegerBytes(), isUnsigned: true, out T value) ? value : T.MaxValue;
}
