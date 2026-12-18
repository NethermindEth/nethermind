// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Sequencer;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXSequencingDaTests
{
    [TestCase(0u, 1)]
    [TestCase(127u, 1)]
    [TestCase(128u, 2)]
    [TestCase(16_383u, 2)]
    [TestCase(16_384u, 3)]
    [TestCase(uint.MaxValue, 5)]
    public void VarintLength_MatchesTheV0Codec(uint value, int length) =>
        Assert.That(RollupXSequencingDa.VarintLength(value), Is.EqualTo(length), "rX:crates/eez-payload-codec/src/v0.rs:528");

    [Test]
    public void Bounds_MatchTheUpstreamFormulas()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RollupXSequencingDa.Item(100), Is.EqualTo(101), "a length varint precedes each transaction (block_size.rs:16)");
            Assert.That(RollupXSequencingDa.Item(200), Is.EqualTo(202));
            Assert.That(RollupXSequencingDa.IntervalPayloadBound(6, 1_000), Is.EqualTo(1_002UL), "v0.rs:562");
            Assert.That(RollupXSequencingDa.StreamLength(1_000), Is.EqualTo(1_013UL), "version, type, chain id, two length bytes, close marker (eez-blob-codec lib.rs:373)");
            Assert.That(RollupXSequencingDa.HistoryReserveBytes,
                Is.GreaterThan(NativeHistoryCall.MaxHashes * 32), "the largest import of 64 hashes is reserved (sequencing.rs:73)");
        }
    }

    [Test]
    public void ItemLimit_IsTheLargestItemThatKeepsTheIntervalInTheBlobs()
    {
        const ulong capacity = BlobStream.DataBytesPerBlob;
        int limit = RollupXSequencingDa.ItemLimit(capacity, 500, 6);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RollupXSequencingDa.StreamLength(RollupXSequencingDa.IntervalPayloadBound(6, 500 + (ulong)limit)), Is.LessThanOrEqualTo(capacity));
            Assert.That(RollupXSequencingDa.StreamLength(RollupXSequencingDa.IntervalPayloadBound(6, 501 + (ulong)limit)), Is.GreaterThan(capacity));
            Assert.That(RollupXSequencingDa.ItemLimit(capacity, 600, 6), Is.EqualTo(limit - 100), "every byte earlier blocks take is a byte this one cannot");
            Assert.That(() => RollupXSequencingDa.ItemLimit(capacity, capacity, 6), Throws.TypeOf<EezSequencerException>(),
                "an interval already past the blobs blocks production (sequencing.rs:56)");
        }
    }
}
