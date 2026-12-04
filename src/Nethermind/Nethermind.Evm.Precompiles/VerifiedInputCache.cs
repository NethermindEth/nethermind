// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;

namespace Nethermind.Evm.Precompiles;

/// <summary>A bounded set of the inputs a verifier precompile accepted, keyed by their keccak.</summary>
/// <remarks>A verifier precompile is a pure function of its input, so a claim verified on pool admission settles on block
/// import without verifying again. Rejections are not kept: an invalid input costs its sender nothing to vary.</remarks>
internal sealed class VerifiedInputCache(int capacity)
{
    private readonly AssociativeKeyCache<ValueHash256> _inputs = new(capacity);

    /// <summary>Whether <paramref name="input"/> was accepted before.</summary>
    /// <param name="key">The key <see cref="Add"/> records <paramref name="input"/> under.</param>
    public bool Contains(ReadOnlySpan<byte> input, out ValueHash256 key)
    {
        key = ValueKeccak.Compute(input);
        return _inputs.Get(in key);
    }

    public void Add(in ValueHash256 key) => _inputs.Set(in key);
}
