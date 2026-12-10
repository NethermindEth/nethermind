// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using Nethermind.Core.Extensions;
using Nethermind.PQ.Ethereum.LeanSphincs;

namespace Nethermind.Core.Test.Crypto;

/// <summary>leanSPHINCS keys and signatures for tests, from the vendored nethermind-pq signer (standard profile).</summary>
public static class LeanSphincsTestSigner
{
    // Key generation takes about half a million permutations, so each seed's key is made once.
    private static readonly ConcurrentDictionary<string, Lazy<LeanSphincsN18PrivateKey>> _keys = new();

    /// <summary>The public key and the signature of a 36-byte message under the key of a 32-byte seed.</summary>
    public static (byte[] PublicKey, byte[] Signature) Sign(byte[] seed, ReadOnlySpan<byte> message)
    {
        LeanSphincsN18PrivateKey key = _keys.GetOrAdd(seed.ToHexString(), _ => new(() => LeanSphincsN18PrivateKey.FromSeed(seed))).Value;
        byte[] signature = new byte[LeanSphincsN18.SignatureSize];
        key.Sign(message, signature);
        return (key.PublicKey.ToArray(), signature);
    }
}
