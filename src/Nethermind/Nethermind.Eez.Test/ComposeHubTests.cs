// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Compose;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Network;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

[Parallelizable(ParallelScope.All)]
public class ComposeHubTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    [Test]
    public async Task Answer_validation_that_finishes_at_the_cutoff_is_late()
    {
        long now = 100;
        using Fixture fixture = new(() => Volatile.Read(ref now));
        fixture.Rules.Mismatch(Arg.Any<Block>(), Arg.Any<BlockHeader>()).Returns(_ =>
        {
            Interlocked.Add(ref now, (long)Timeout.TotalMilliseconds);
            return (string?)null;
        });
        Composer composer = fixture.Join("composer");
        Task<(Block? Block, string Reason)> build = fixture.Build();
        ComposeTicket ticket = await composer.NextTicket();
        SubmitRefusal refused = await Refusal(composer.Answer(ticket, fixture.Child(1)));
        (Block? block, _) = await build;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(refused, Is.EqualTo(SubmitRefusal.Late));
        Assert.That(block, Is.Null);
    }

    [Test]
    public void Certificates_own_their_sessions_and_share_the_listener_capacity()
    {
        using Fixture fixture = new();
        for (UInt128 instance = 1; instance <= (UInt128)ComposeSessions.MaxConnectionsPerCertificate; instance++)
            fixture.Hub.Subscribe(instance, "first", "certificate-a");

        RpcException limit = Assert.Throws<RpcException>(() =>
            fixture.Hub.Subscribe(100, "first", "certificate-a"))!;
        RpcException ownership = Assert.Throws<RpcException>(() =>
            fixture.Hub.Subscribe(1, "other", "certificate-b"))!;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(limit.StatusCode, Is.EqualTo(StatusCode.ResourceExhausted));
        Assert.That(ownership.StatusCode, Is.EqualTo(StatusCode.PermissionDenied));
        Assert.DoesNotThrow(() => fixture.Hub.Subscribe(101, "other", "certificate-b"));
        Assert.DoesNotThrow(() => fixture.Hub.Subscribe(1, "first reconnect", "certificate-a"));
    }

    [Test]
    public async Task Answer_must_be_submitted_by_the_certificate_that_owns_its_session()
    {
        using Fixture fixture = new();
        Composer composer = fixture.Join("composer", "certificate-a");
        Task<(Block? Block, string Reason)> build = fixture.Build();
        ComposeTicket ticket = await composer.NextTicket();
        SubmitReply denied = await composer.Send(new Answer { TicketId = ticket.Id, NotReady = "temporary" }, certificateOwner: "certificate-b");
        Assert.That(denied.Refused, Is.EqualTo(SubmitRefusal.UnknownSession));
        Block expected = fixture.Child(1);
        SubmitReply accepted = await composer.Answer(ticket, expected);
        (Block? block, _) = await build;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(accepted.OutcomeCase, Is.EqualTo(SubmitReply.OutcomeOneofCase.Accepted));
        Assert.That(block?.Hash, Is.EqualTo(expected.Hash));
    }

    [Test]
    public async Task Takes_the_block_with_the_most_gas_and_closes_once_every_composer_answered()
    {
        using Fixture fixture = new(static () => 0);
        Composer a = fixture.Join("a"), b = fixture.Join("b");
        using CancellationTokenSource failAfter = new(Patience);
        Task<(Block? Block, string Reason)> build = fixture.Build(failAfter.Token);
        ComposeTicket ticket = await a.NextTicket();
        Assert.That((await b.NextTicket()).Id, Is.EqualTo(ticket.Id));

        Block light = fixture.Child(100), heavy = fixture.Child(200);
        SubmitReply lightReply = await a.Answer(ticket, light), heavyReply = await b.Answer(ticket, heavy);

        (Block? taken, _) = await build;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(lightReply.OutcomeCase, Is.EqualTo(SubmitReply.OutcomeOneofCase.Accepted));
        Assert.That(heavyReply.OutcomeCase, Is.EqualTo(SubmitReply.OutcomeOneofCase.Accepted));
        Assert.That(taken?.Hash, Is.EqualTo(heavy.Hash), "the most gas ranks first");
    }

    [Test]
    public async Task A_refused_block_strikes_its_composer_and_its_next_block_ranks_last()
    {
        using Fixture fixture = new();
        Composer a = fixture.Join("a"), b = fixture.Join("b");
        Block bad = fixture.Child(500), good = fixture.Child(100);
        fixture.Engine.Insert(Arg.Is<Block>(block => block.Hash == bad.Hash)).ThrowsAsync(new EezFollowerException("invalid state root"));

        Task<(Block? Block, string Reason)> first = fixture.Build();
        ComposeTicket ticket = await a.NextTicket();
        await b.NextTicket();
        await a.Answer(ticket, good);
        await b.Answer(ticket, bad);
        Assert.That((await first).Block?.Hash, Is.EqualTo(good.Hash), "the next block is imported when the best is refused");

        Task<(Block? Block, string Reason)> second = fixture.Build();
        ticket = await a.NextTicket();
        await b.NextTicket();
        Block more = fixture.Child(900), less = fixture.Child(50);
        await b.Answer(ticket, more);
        await a.Answer(ticket, less);
        Assert.That((await second).Block?.Hash, Is.EqualTo(less.Hash), "a struck composer's block ranks last whatever its gas");
    }

    [Test]
    public async Task A_newly_joined_composer_ranks_behind_an_established_one()
    {
        using Fixture fixture = new();
        Composer a = fixture.Join("a");
        for (ulong i = 0; i < ComposeSessions.NewlyJoinedTickets; i++)
        {
            Task<(Block? Block, string Reason)> build = fixture.Build();
            await a.Answer(await a.NextTicket(), fixture.Child(1));
            await build;
        }

        Composer b = fixture.Join("b");
        Task<(Block? Block, string Reason)> ranked = fixture.Build();
        ComposeTicket ticket = await a.NextTicket();
        await b.NextTicket();
        Block newcomer = fixture.Child(900), established = fixture.Child(10);
        await b.Answer(ticket, newcomer);
        await a.Answer(ticket, established);
        Assert.That((await ranked).Block?.Hash, Is.EqualTo(established.Hash));
    }

    [Test]
    public async Task A_silent_composer_falls_behind_and_is_no_longer_waited_for_once_a_block_arrived()
    {
        long now = 0;
        using Fixture fixture = new(() => Volatile.Read(ref now));
        Composer silent = fixture.Join("silent"), b = fixture.Join("b");
        using CancellationTokenSource failAfter = new(Patience);
        Task<(Block? Block, string Reason)> first = fixture.Build(failAfter.Token);
        ComposeTicket ticket = await silent.NextTicket();
        await b.Answer(await b.NextTicket(), fixture.Child(1));
        bool waitedForSilent = fixture.Hub.IsOpen(ticket.Id);
        Interlocked.Add(ref now, (long)Timeout.TotalMilliseconds);
        (Block? before, _) = await first;

        Task<(Block? Block, string Reason)> second = fixture.Build(failAfter.Token);
        await silent.NextTicket();
        await b.Answer(await b.NextTicket(), fixture.Child(1));
        (Block? after, _) = await second;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(waitedForSilent, Is.True, "it waits for a composer that kept up");
        Assert.That(before, Is.Not.Null);
        Assert.That(after, Is.Not.Null, "a composer behind does not hold a ticket open once a block arrived");
    }

    [Test]
    public async Task Without_composers_or_answers_no_block_is_taken_and_the_reasons_say_why()
    {
        using Fixture fixture = new();
        Assert.That((await fixture.Build()).Reason, Is.EqualTo("no composer is connected"));

        Composer a = fixture.Join("a");
        Task<(Block? Block, string Reason)> build = fixture.Build();
        await a.Send(new Answer { TicketId = (await a.NextTicket()).Id, NotReady = "syncing" });
        (Block? block, string reason) = await build;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(block, Is.Null);
        Assert.That(reason, Is.EqualTo("the composer was not ready: syncing"));
    }

    [Test]
    public async Task Answers_that_cannot_be_taken_are_refused_with_their_reason()
    {
        using Fixture fixture = new();
        Composer a = fixture.Join("a");
        Task<(Block? Block, string Reason)> build = fixture.Build();
        ComposeTicket ticket = await a.NextTicket();
        Block block = fixture.Child(1);
        ByteString rlp = ByteString.CopyFrom(Rlp.Encode(block));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await Refusal(a.Send(new Answer { Block = rlp })), Is.EqualTo(SubmitRefusal.Malformed), "no ticket id");
            Assert.That(await Refusal(a.Send(new Answer { TicketId = ticket.Id, Block = rlp }, ByteString.CopyFrom(new byte[16]))),
                Is.EqualTo(SubmitRefusal.WrongSequencer));
            Assert.That(await Refusal(fixture.Hub.Submit(new Answer
            {
                TicketId = ticket.Id,
                Block = rlp,
                SequencerInstance = fixture.Hub.Instance,
                Secret = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32)),
            })), Is.EqualTo(SubmitRefusal.UnknownSession));
            Assert.That(await Refusal(a.Send(new Answer { TicketId = ticket.Id + 1, Block = rlp })), Is.EqualTo(SubmitRefusal.UnknownTicket));
            Assert.That(await Refusal(a.Send(new Answer { TicketId = ticket.Id, Block = ByteString.CopyFromUtf8("not a block") })), Is.EqualTo(SubmitRefusal.Malformed));
            Assert.That(await Refusal(a.Send(new Answer { TicketId = ticket.Id, Block = rlp })), Is.EqualTo(SubmitRefusal.Duplicate),
                "a refused answer is the composer's answer to the ticket");
        }

        await build;
        Task<(Block? Block, string Reason)> next = fixture.Build();
        ComposeTicket offGridTicket = await a.NextTicket();
        Block offGrid = Build.A.Block.WithParent(fixture.Parent).WithTimestamp(fixture.Parent.Timestamp + 5).TestObject;
        SubmitRefusal invalid = await Refusal(a.Send(new Answer { TicketId = offGridTicket.Id, Block = ByteString.CopyFrom(Rlp.Encode(offGrid)) }));
        await next;

        Task<(Block? Block, string Reason)> unanswered = fixture.Build();
        ComposeTicket late = await a.NextTicket();
        await unanswered;
        SubmitRefusal afterDeadline = await Refusal(a.Send(new Answer { TicketId = late.Id, Failed = "too slow" }));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(invalid, Is.EqualTo(SubmitRefusal.Invalid), "a block off the L2 time grid");
        Assert.That(afterDeadline, Is.EqualTo(SubmitRefusal.Late));
    }

    [Test]
    public async Task Sessions_keep_a_process_and_make_room_only_from_disconnected_ones()
    {
        using Fixture fixture = new();
        Composer[] composers = [.. Enumerable.Range(0, ComposeSessions.MaxComposers).Select(i => fixture.Join($"c{i}"))];
        RpcException full = Assert.Throws<RpcException>(() => fixture.Join("ninth"))!;
        Assert.That(full.StatusCode, Is.EqualTo(StatusCode.ResourceExhausted));

        ComposeSubscription older = composers[0].Subscription;
        ComposeSubscription again = fixture.Hub.Subscribe(composers[0].Instance, "c0");
        string ended = await older.Ended.WaitAsync(TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ended, Does.Contain("subscribed again"));
            Assert.That(fixture.Hub.IsCurrent(again), Is.True);
        }

        fixture.Hub.Unsubscribe(composers[1].Subscription);
        Assert.That(() => fixture.Join("ninth"), Throws.Nothing, "a new process takes the place of a disconnected one");
    }

    [Test]
    public async Task Composed_blocks_fall_back_to_the_pool_and_skip_tickets_with_too_little_time()
    {
        using Fixture fixture = new();
        ILiveBlockSource own = Substitute.For<ILiveBlockSource>();
        Block pool = fixture.Child(7);
        own.Produce(Arg.Any<BlockHeader>(), Arg.Any<BlockAsk>(), Arg.Any<CancellationToken>()).Returns(pool);
        ComposedLiveBlocks blocks = new(fixture.Hub, own, 6, LimboLogs.Instance);

        Assert.That(await blocks.Produce(fixture.Parent, BlockAsk.Live, CancellationToken.None), Is.SameAs(pool), "no composer is connected");

        Composer a = fixture.Join("a");
        Block? hurried = await blocks.Produce(fixture.Parent, new BlockAsk(true, TimeSpan.FromMilliseconds(99)), CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(hurried, Is.SameAs(pool));
        Assert.That(a.Subscription.TryTake(out _), Is.False, "a block given under 100 ms gets no ticket");
    }

    [TestCase(0, SubmitRefusal.Unspecified, TestName = "A_block_at_the_transaction_budget_passes")]
    [TestCase(1, SubmitRefusal.Invalid, TestName = "A_block_a_byte_over_the_transaction_budget_is_invalid")]
    public void Composed_blocks_take_the_transaction_budget_as_given(int over, SubmitRefusal expected)
    {
        using Fixture fixture = new();
        Transaction transaction = Build.A.Transaction.SignedAndResolved().TestObject;
        int da = TxDecoder.Instance.GetLength(transaction, RlpBehaviors.SkipTypedWrapping) + PostBatchGas.DaTransactionOverhead;
        Block block = Build.A.Block.WithParent(fixture.Parent).WithTimestamp(fixture.Parent.Timestamp + 2).WithTransactions(transaction).TestObject;
        ComposeTicket ticket = new(fixture.Hub.Instance, 1, ComposeTicketKind.Live, fixture.Parent.Number, fixture.Parent.Hash!, block.Timestamp);
        ComposedBlockCheck check = new(fixture.Codec, fixture.Rules, fixture.Tree, da - over);
        Assert.That(check.Check(ByteString.CopyFrom(Rlp.Encode(block)), ticket).Refusal, Is.EqualTo(expected));
    }

    private static async Task<SubmitRefusal> Refusal(Task<SubmitReply> reply)
    {
        SubmitReply answered = await reply;
        return answered.OutcomeCase == SubmitReply.OutcomeOneofCase.Refused ? answered.Refused : SubmitRefusal.Unspecified;
    }

    /// <summary>A sequencer's hub on a parent it holds, with a node that accepts every block unless told otherwise.</summary>
    internal sealed class Fixture : IDisposable
    {
        public Fixture(Func<long>? monotonicClock = null, TimeSpan? timeout = null)
        {
            Parent = Core.Test.Builders.Build.A.BlockHeader.WithNumber(10).WithTimestamp(1_700_000_000).TestObject;
            IBlockTree tree = Tree;
            tree.FindHeader(Parent.Hash!, BlockTreeLookupOptions.None).Returns(Parent);
            IDerivedHeaderRules rules = Rules;
            rules.Mismatch(Arg.Any<Block>(), Arg.Any<BlockHeader>()).Returns((string?)null);
            Engine.Insert(Arg.Any<Block>()).Returns(Task.CompletedTask);
            Codec = new SequencerHeadCodec(1337, TestItem.AddressB, 1, TestItem.AddressA);
            Hub = new ComposeHub(new ComposedBlockCheck(Codec, rules, tree, 1_000_000), Engine, tree, timeout ?? Timeout, 2, LimboLogs.Instance, monotonicClock);
        }

        public BlockHeader Parent { get; }
        public IBlockTree Tree { get; } = Substitute.For<IBlockTree>();
        public IDerivedHeaderRules Rules { get; } = Substitute.For<IDerivedHeaderRules>();
        public IEezL2Engine Engine { get; } = Substitute.For<IEezL2Engine>();
        public SequencerHeadCodec Codec { get; }
        public ComposeHub Hub { get; }

        public Composer Join(string name, string? certificateOwner = null) => new(Hub, name, certificateOwner);

        public Task<(Block? Block, string Reason)> Build(CancellationToken token = default) => Hub.Build(Parent, BlockAsk.Live, token);

        /// <summary>A child of the parent at the next L2 timestamp, told apart by the gas it claims.</summary>
        public Block Child(ulong gasUsed) =>
            Core.Test.Builders.Build.A.Block.WithParent(Parent).WithTimestamp(Parent.Timestamp + 2).WithGasUsed(gasUsed).WithGasLimit(1_000_000).TestObject;

        public void Dispose() { }
    }

    /// <summary>A composer process with its own secret and subscription.</summary>
    internal sealed class Composer
    {
        private readonly ComposeHub _hub;
        private readonly string? _certificateOwner;
        private readonly ByteString _secret = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32));

        public Composer(ComposeHub hub, string name, string? certificateOwner)
        {
            _hub = hub;
            _certificateOwner = certificateOwner;
            Instance = Wire.ComposerInstance(_secret);
            Subscription = hub.Subscribe(Instance, name, certificateOwner);
        }

        public UInt128 Instance { get; }
        public ComposeSubscription Subscription { get; }

        public async Task<ComposeTicket> NextTicket()
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            TicketOut? ticket;
            while (!Subscription.TryTake(out ticket)) await Subscription.Wake.Wait(TimeSpan.FromMilliseconds(50), timeout.Token);
            return ticket!.Ticket;
        }

        public Task<SubmitReply> Answer(ComposeTicket ticket, Block block) =>
            Send(new Answer { TicketId = ticket.Id, Block = ByteString.CopyFrom(Rlp.Encode(block)) });

        public Task<SubmitReply> Send(Answer answer, ByteString? sequencer = null, string? certificateOwner = null)
        {
            answer.SequencerInstance = sequencer ?? _hub.Instance;
            answer.Secret = _secret;
            return _hub.Submit(answer, certificateOwner ?? _certificateOwner);
        }
    }
}
