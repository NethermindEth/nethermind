// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Int256;
using NUnit.Framework;
using Org.BouncyCastle.Crypto.Digests;

namespace Nethermind.State.ZkEvm.Test;

/// <remarks>
/// <see cref="StorageTree.TryGetCachedKey"/> also returns <see langword="true"/> on a guest Keccak memo hit,
/// so these checks assume a cold memo: no test in this assembly seeds a slot preimage.
/// </remarks>
public class GuestStorageKeyTests
{
    [Test]
    public void Low_slot_key_matches_keccak([Range(0, 15)] int slot)
    {
        UInt256 index = (UInt256)(uint)slot;
        byte[] preimage = new byte[Keccak.Size];
        index.ToBigEndian(preimage);
        KeccakDigest digest = new(256);
        digest.BlockUpdate(preimage);
        byte[] expected = new byte[Keccak.Size];
        digest.DoFinal(expected);

        bool embedded = StorageTree.TryGetCachedKey(index, out ValueHash256 actual, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(embedded, Is.True);
            Assert.That(actual, Is.EqualTo(new ValueHash256(expected)));
        }
    }

    [Test]
    public void First_slot_past_the_table_is_not_embedded() =>
        Assert.That(StorageTree.TryGetCachedKey(16, out _, out _), Is.False);
}
