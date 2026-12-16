// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Identifies a gossip message by its topic name, without the fork digest, and its content.</summary>
/// <param name="Hash">The SHA-256 of the topic name and the decompressed payload.</param>
public readonly record struct GossipMessageKey(string TopicName, ValueHash256 Hash)
{
    public static GossipMessageKey Compute(string topicName, byte[] payload)
    {
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes(topicName));
        sha.AppendData(payload);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        sha.GetHashAndReset(hash);
        return new GossipMessageKey(topicName, new ValueHash256(hash));
    }
}
