// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using DotNetty.Buffers;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Network.P2P.Subprotocols;
using Nethermind.Network.P2P.Subprotocols.Eth.V63;
using Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V70.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using NUnit.Framework;
using ReceiptsMessage66 = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.ReceiptsMessage;
using ReceiptsMessageSerializer66 = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.ReceiptsMessageSerializer;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V63;

[Parallelizable(ParallelScope.All)]
public class ReceiptsResponseBudgetTests
{
    private const long RequestId = 1111;

    [Test]
    public void Sparse_legacy_receipts_keep_later_positions_within_the_request([Values] bool fits)
    {
        using ReceiptsMessage message = new(BuildBlocks(fits ? [1, 2] : [2, 2]));
        using DisposableByteBuffer content = Unpooled.WrappedBuffer(
            new ReceiptsMessageSerializer(MainnetSpecProvider.Instance).SerializeToArray(message)).AsDisposable();

        Assert.That(() => ReceiptsResponseBudget.ThrowIfExceeded(content.AsSpan(), null, 3, [1, 1, 2], allowOmissions: true),
            fits ? Throws.Nothing : Throws.TypeOf<SubprotocolException>());
    }

    [TestCase(new[] { 2 }, new[] { 1, 3 }, false)]
    [TestCase(new[] { 3 }, new[] { 1, 3 }, true)]
    [TestCase(new[] { 1 }, new[] { 1, 3 }, true)]
    [TestCase(new[] { 2 }, new[] { -1, 3 }, true)]
    public void Sparse_legacy_receipts_match_known_counts_exactly(int[] receiptsPerList, int[] expectedCounts, bool matches)
    {
        using ReceiptsMessage message = new(BuildBlocks(receiptsPerList));
        using DisposableByteBuffer content = Unpooled.WrappedBuffer(
            new ReceiptsMessageSerializer(MainnetSpecProvider.Instance).SerializeToArray(message)).AsDisposable();

        Assert.That(() => ReceiptsResponseBudget.ThrowIfExceeded(content.AsSpan(), null, expectedCounts.Length, expectedCounts, allowOmissions: true),
            matches ? Throws.Nothing : Throws.TypeOf<SubprotocolException>());
    }

    [Test]
    public void Response_is_checked_against_the_request(
        [ValueSource(nameof(Envelopes))] Envelope envelope,
        [ValueSource(nameof(Scenarios))] Scenario scenario)
    {
        using DisposableByteBuffer content = envelope.Encode(BuildBlocks(scenario.ReceiptsPerBlock)).AsDisposable();

        Action check = () => ReceiptsResponseBudget.ThrowIfExceeded(content.AsSpan(), envelope.FieldsBeforeReceipts, scenario.RequestedBlocks, scenario.MaxReceiptsPerBlock);

        Assert.That(check, scenario.Rejected
            ? Throws.TypeOf<SubprotocolException>().With.Message.Contains("exceeds the request")
            : Throws.Nothing);
    }

    [TestCase(new byte[] { }, null, TestName = "Empty response")]
    [TestCase(new byte[] { 0xc1 }, 1, TestName = "Envelope shorter than its header")]
    [TestCase(new byte[] { 0xc3, 0x01, 0xc5, 0xc0 }, 1, TestName = "Block list shorter than its header")]
    [TestCase(new byte[] { 0xc4, 0x01, 0xc2, 0xc3, 0x01 }, 1, TestName = "Block shorter than its header")]
    [TestCase(new byte[] { 0xf9 }, null, TestName = "Block list missing its length bytes")]
    [TestCase(new byte[] { 0xf9, 0x05 }, null, TestName = "Block list missing one of its length bytes")]
    [TestCase(new byte[] { 0xfa }, null, TestName = "Block list missing its three length bytes")]
    [TestCase(new byte[] { 0xf9 }, 1, TestName = "Envelope missing its length bytes")]
    [TestCase(new byte[] { 0xc2, 0x01, 0xf9 }, 1, TestName = "Block list in an envelope missing its length bytes")]
    [TestCase(new byte[] { 0xca, 0x88, 0x1d, 0xda, 0xe5, 0x99, 0xb2, 0x69, 0x3d, 0xec, 0xfb }, 1, TestName = "Block list after a request id missing its length bytes")]
    [TestCase(new byte[] { 0xc3, 0x01, 0x80, 0xf9 }, 2, TestName = "Block list in an eth70 envelope missing its length bytes")]
    [TestCase(new byte[] { 0xc2, 0xf9, 0x01 }, null, TestName = "Block missing one of its length bytes")]
    [TestCase(new byte[] { 0xf8 }, null, TestName = "Block list missing its only length byte")]
    [TestCase(new byte[] { 0xc2, 0x01, 0xfb, 0x7f, 0xff, 0xff, 0xff }, 1, TestName = "Block list length bytes past the envelope end")]
    [TestCase(new byte[] { 0xfb, 0x7f, 0xff, 0xff, 0xff }, null, TestName = "Block list declaring the largest length")]
    [TestCase(new byte[] { 0xc6, 0x01, 0xfb, 0x7f, 0xff, 0xff, 0xff }, 1, TestName = "Block list in an envelope declaring the largest length")]
    [TestCase(new byte[] { 0xc7, 0x01, 0x80, 0xfb, 0x7f, 0xff, 0xff, 0xff }, 2, TestName = "Block list in an eth70 envelope declaring the largest length")]
    [TestCase(new byte[] { 0xfb, 0x80, 0x00, 0x00, 0x00 }, null, TestName = "Block list declaring a length too large for an int")]
    public void Truncated_response_is_rejected_as_malformed(byte[] payload, int? fieldsBeforeReceipts)
    {
        using DisposableByteBuffer content = Unpooled.WrappedBuffer(payload).AsDisposable();

        Assert.That(() => ReceiptsResponseBudget.ThrowIfExceeded(content.AsSpan(), fieldsBeforeReceipts, 1, [5]), Throws.TypeOf<RlpReaderException>());
    }

    private static ArrayPoolList<TxReceipt[]?> BuildBlocks(int[] receiptsPerBlock) =>
        receiptsPerBlock.Select(static count => Enumerable.Repeat(Build.A.Receipt.WithAllFieldsFilled.TestObject, count).ToArray()).ToPooledList<TxReceipt[]?>(receiptsPerBlock.Length);

    private static IEnumerable<Envelope> Envelopes()
    {
        yield return new Envelope("eth/63", null, static blocks =>
        {
            using ReceiptsMessage message = new(blocks);
            return Unpooled.WrappedBuffer(new ReceiptsMessageSerializer(MainnetSpecProvider.Instance).SerializeToArray(message));
        });
        yield return new Envelope("eth/66", 1, static blocks =>
        {
            using ReceiptsMessage66 message = new(RequestId, new ReceiptsMessage(blocks));
            return Unpooled.WrappedBuffer(new ReceiptsMessageSerializer66(new ReceiptsMessageSerializer(MainnetSpecProvider.Instance)).SerializeToArray(message));
        });
        yield return new Envelope("eth/70", 2, static blocks =>
        {
            using ReceiptsMessage70 message = new(RequestId, blocks, true);
            return Unpooled.WrappedBuffer(new ReceiptsMessageSerializer70(MainnetSpecProvider.Instance).SerializeToArray(message));
        });
    }

    private static IEnumerable<Scenario> Scenarios()
    {
        yield return new Scenario("receipts match the counts", [2, 1], 2, [2, 1], false);
        yield return new Scenario("fewer receipts and blocks than allowed", [1], 2, [2, 1], false);
        yield return new Scenario("one receipt too many in the first block", [3, 1], 2, [2, 1], true);
        yield return new Scenario("one receipt too many in the last block", [2, 2], 2, [2, 1], true);
        yield return new Scenario("more blocks than requested", [1, 1, 1], 2, null, true);
        yield return new Scenario("more blocks than requested with counts", [1, 1, 1], 2, [1, 1], true);
        yield return new Scenario("counts unknown per block", [5, 5], 2, [-1, -1], false);
        yield return new Scenario("no counts", [5, 5], 2, null, false);
        yield return new Scenario("empty block over a zero count", [0], 1, [0], false);
        yield return new Scenario("receipts over a zero count", [1], 1, [0], true);
    }

    public sealed record Envelope(string Name, int? FieldsBeforeReceipts, Func<ArrayPoolList<TxReceipt[]?>, IByteBuffer> Encode)
    {
        public override string ToString() => Name;
    }

    public sealed record Scenario(string Name, int[] ReceiptsPerBlock, int RequestedBlocks, int[]? MaxReceiptsPerBlock, bool Rejected)
    {
        public override string ToString() => Name;
    }
}
