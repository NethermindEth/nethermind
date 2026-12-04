// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Network;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NSubstitute;
using NUnit.Framework;
using Snappier;

namespace Nethermind.Eez.Test;

public class SequencerHeadPublisherTests
{
    private const ulong StartMs = 1_700_000_000_000;
    private static readonly EezChainRules Rules = EezChainRules.Rollup0.WithRollup0NativeTransactions();

    private IBlockTree _chain = null!;
    private FollowerHeads _heads = null!;
    private ManualTimestamper _clock = null!;
    private List<byte[]> _published = null!;
    private SequencerHeadPublisher _publisher = null!;

    [SetUp]
    public void SetUp()
    {
        _chain = Build.A.BlockTree().OfChainLength(6).TestObject;
        _heads = new FollowerHeads(Substitute.For<IEezL2Engine>(), _chain, _chain.Genesis!);
        _clock = new ManualTimestamper(DateTimeOffset.FromUnixTimeMilliseconds((long)StartMs).UtcDateTime);
        _published = [];
        _publisher = new SequencerHeadPublisher(Codec(), _published.Add, _chain, new PrivateKey(TestItem.PrivateKeyB.KeyBytes), 1, _clock, LimboLogs.Instance);
    }

    [TearDown]
    public void TearDown() => _publisher.Dispose();

    [Test]
    public async Task Publishes_nothing_before_it_is_enabled()
    {
        await _heads.SetHead(Block(3));

        Assert.That(_published, Is.Empty, "a syncing sequencer must not sign stale heads");
    }

    [Test]
    public async Task Signs_the_current_head_on_enable_and_each_new_head_with_the_next_counter()
    {
        await _heads.SetHead(Block(2));
        _publisher.Enable(_heads);
        _clock.Add(TimeSpan.FromSeconds(5));
        await _heads.SetHead(Block(3));
        await _heads.SetHead(Block(4));
        _publisher.Enable(_heads);

        Assert.That(Claims(), Is.EqualTo(new[] { (2UL, StartMs, 1UL), (3UL, StartMs, 2UL), (4UL, StartMs, 3UL) }),
            "the run's version is fixed when signing starts and the counter rises by one per head");
    }

    [Test]
    public async Task Published_heads_decode_to_the_signed_claim_and_block()
    {
        await _heads.SetHead(Block(2));
        _publisher.Enable(_heads);
        await _heads.SetHead(Block(3));
        SequencerHeadCodec codec = Codec();

        VerifiedSequencerHead?[] decoded = [.. _published.Select(message => codec.TryDecode(message, out VerifiedSequencerHead? head) ? head : null)];

        BlockHeader[] expected = [Block(2), Block(3)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Select(static head => head?.Claim), Is.EqualTo(expected.Select(static (header, i) =>
                (SequencerHeadClaim?)new SequencerHeadClaim(1, header.Number, header.Hash!, header.ParentHash!, StartMs, (ulong)i + 1))),
                "each head is signed as followers check it");
            Assert.That(decoded.Select(static head => head?.Signer), Is.EqualTo(new[] { TestItem.PrivateKeyB.Address, TestItem.PrivateKeyB.Address }),
                "the signature recovers the head key's address");
            Assert.That(decoded.Select(static head => head?.Block.Hash), Is.EqualTo(expected.Select(static header => header.Hash)), "the block is the signed head");
        }
    }

    [Test]
    public async Task Skips_a_head_over_the_message_limit_with_a_warning_and_uses_its_counter()
    {
        Block oversized = Build.A.Block.WithNumber(1).WithParent(_chain.Genesis!).WithExtraData(new byte[SequencerHeadCodec.MaxMessageSize]).TestObject;
        Block next = Build.A.Block.WithNumber(2).WithParent(oversized).TestObject;
        IBlockTree tree = Substitute.For<IBlockTree>();
        tree.FindBlock(oversized.Hash!, BlockTreeLookupOptions.None).Returns(oversized);
        tree.FindBlock(next.Hash!, BlockTreeLookupOptions.None).Returns(next);
        TestLogger logger = new();
        FollowerHeads heads = new(Substitute.For<IEezL2Engine>(), tree, oversized.Header);
        using SequencerHeadPublisher publisher = new(Codec(), _published.Add, tree, new PrivateKey(TestItem.PrivateKeyB.KeyBytes), 1, _clock,
            new OneLoggerLogManager(new ILogger(logger)));

        publisher.Enable(heads);
        await heads.SetHead(next.Header);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Claims().Select(static claim => (claim.Number, claim.Counter)), Is.EqualTo(new[] { (2UL, 2UL) }), "no peer accepts the oversized head");
            Assert.That(logger.LogList, Has.One.Contains("exceeds"), "an unpublishable head is reported");
        }
    }

    [Test]
    public async Task Signs_a_rewind_but_not_a_move_that_keeps_the_head()
    {
        _publisher.Enable(_heads);
        await _heads.SetHead(Block(5));
        await _heads.AdvanceFinalized(_chain.Genesis!);
        await _heads.SetHead(Block(3));

        Assert.That(Claims().Select(static claim => (claim.Number, claim.Counter)), Is.EqualTo(new[] { (0UL, 1UL), (5UL, 2UL), (3UL, 3UL) }));
    }

    [Test]
    public async Task Skips_an_unreadable_head_without_using_a_counter()
    {
        _publisher.Enable(_heads);
        await _heads.SetHead(Build.A.BlockHeader.WithNumber(9).TestObject);
        await _heads.SetHead(Block(4));

        Assert.That(Claims().Select(static claim => (claim.Number, claim.Counter)), Is.EqualTo(new[] { (0UL, 1UL), (4UL, 2UL) }));
    }

    [Test]
    public async Task A_failed_publish_is_a_warning_and_does_not_reach_the_forkchoice()
    {
        TestLogger logger = new() { IsDebug = false };
        using SequencerHeadPublisher publisher = new(Codec(), static _ => throw new InvalidOperationException("router stopped"), _chain,
            new PrivateKey(TestItem.PrivateKeyB.KeyBytes), 1, _clock, new OneLoggerLogManager(new ILogger(logger)));
        publisher.Enable(_heads);

        await _heads.SetHead(Block(4));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_heads.Head.Number, Is.EqualTo(4));
            Assert.That(logger.LogList, Has.Exactly(2).Contains("was not published: router stopped"), "the operator sees each head that did not go out");
        }
    }

    [TestCase("signer", false, TestName = "ReadKey_KeyOfTheSigner_ReturnsIt")]
    [TestCase("other", true, TestName = "ReadKey_KeyOfAnotherAccount_Refuses")]
    [TestCase("garbage", true, TestName = "ReadKey_NotAKey_RefusesWithoutEchoingIt")]
    [TestCase("missing", true, TestName = "ReadKey_MissingFile_Refuses")]
    [TestCase("groupReadable", true, TestName = "ReadKey_GroupReadableFile_Refuses")]
    [TestCase("worldReadable", true, TestName = "ReadKey_WorldReadableFile_Refuses")]
    public void ReadKey_ChecksTheSignerAddress(string content, bool refused)
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            string text = content switch
            {
                "signer" or "groupReadable" or "worldReadable" => TestItem.PrivateKeyB.ToString() + "\n",
                "other" => TestItem.PrivateKeyC.ToString(),
                _ => "not-a-secret-key",
            };
            if (content != "missing")
            {
                File.WriteAllText(path, text);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | content switch
                    {
                        "groupReadable" => UnixFileMode.GroupRead,
                        "worldReadable" => UnixFileMode.OtherRead,
                        _ => UnixFileMode.None,
                    });
                }
            }
            if (refused)
            {
                Assert.That(() => SequencerHeadPublisher.ReadKey(path, TestItem.PrivateKeyB.Address),
                    Throws.TypeOf<InvalidConfigurationException>().With.Message.Not.Contains("not-a-secret-key"));
            }
            else
            {
                using PrivateKey key = SequencerHeadPublisher.ReadKey(path, TestItem.PrivateKeyB.Address);
                Assert.That(key.Address, Is.EqualTo(TestItem.PrivateKeyB.Address));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static SequencerHeadCodec Codec() =>
        new(1337, TestItem.AddressA, 1, TestItem.PrivateKeyB.Address, Rules.TransactionDecoder, Rules.SystemTransactionType);

    private BlockHeader Block(ulong number) => _chain.FindHeader(number, BlockTreeLookupOptions.None)!;

    private (ulong Number, ulong EpochMs, ulong Counter)[] Claims() => _published.Select(static message =>
    {
        byte[] envelope = Snappy.DecompressToArray(message);
        RlpReader outer = new(envelope);
        RlpReader reader = outer.EnterSequence(out _);
        RlpReader claim = reader.EnterSequence(out _);
        claim.DecodeULong();
        ulong number = claim.DecodeULong();
        claim.DecodeKeccak();
        claim.DecodeKeccak();
        return (number, claim.DecodeULong(), claim.DecodeULong());
    }).ToArray();
}
