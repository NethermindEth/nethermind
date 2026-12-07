// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Int256;
using NUnit.Framework;
using Org.BouncyCastle.Crypto.Digests;

namespace Nethermind.State.ZkEvm.Test;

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

        ValueHash256 actual = default;
        StorageTree.ComputeKeyWithLookup(index, ref actual);

        Assert.That(actual, Is.EqualTo(new ValueHash256(expected)));
    }
}
