// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Compose;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Network;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

[Parallelizable(ParallelScope.All)]
public class ComposeLinkTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly ComposeConfig Config = new(1, 1337, Keccak.Zero, TestItem.AddressB, TestItem.AddressC, 12_000, 2_000, Keccak.OfAnEmptyString,
        ComposeConfig.BlockRules, null);

    [Test]
    public async Task A_composer_follows_heads_reads_blocks_and_answers_tickets_over_the_link([Values] bool tls)
    {
        using TestTls certificates = new();
        await using Sequencer sequencer = await Sequencer.Start(Config, tls ? certificates : null);
        await using Link link = Link.Open(sequencer, Config, tls ? certificates : null, certificates.ClientA);
        await Until(() => sequencer.Fixture.Hub.ComposerHasJoined);

        Block child = sequencer.Fixture.Child(1);
        sequencer.Fixture.Tree.FindBlock(child.Hash!, BlockTreeLookupOptions.RequireCanonical).Returns(child);
        sequencer.Fixture.Hub.Publish(sequencer.Fixture.Codec.Encode(
            new SequencerHeadClaim(1, child.Number, child.Hash!, child.ParentHash!, (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 1),
            TestItem.PrivateKeyA, child)!);
        await Until(() => link.Tracker.Candidates().Length == 1);
        BlockHeader? served = await link.Composer.Header(child.Hash!, CancellationToken.None);
        Block? servedBody = await link.Composer.Block(served!, CancellationToken.None);

        Task<(Block? Block, string Reason)> build = sequencer.Fixture.Build();
        (ComposeTicket ticket, long deadlineMs) = await link.NextTicket();
        SubmitReply reply = await link.Composer.Submit(new Answer
        {
            TicketId = ticket.Id,
            SequencerInstance = link.Composer.SequencerInstance!,
            Block = ByteString.CopyFrom(Rlp.Encode(child)),
        }, deadlineMs, CancellationToken.None);
        (Block? taken, _) = await build.WaitAsync(Patience);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(served?.Hash, Is.EqualTo(child.Hash), "the sequencer serves its canonical blocks");
        Assert.That(servedBody?.Hash, Is.EqualTo(child.Hash));
        sequencer.Fixture.Tree.Received(1).FindBlock(child.Hash!, BlockTreeLookupOptions.RequireCanonical);
        Assert.That(ticket.ParentHash, Is.EqualTo(sequencer.Fixture.Parent.Hash));
        Assert.That(reply.OutcomeCase, Is.EqualTo(SubmitReply.OutcomeOneofCase.Accepted));
        Assert.That(taken?.Hash, Is.EqualTo(child.Hash));
        link.Exit.DidNotReceiveWithAnyArgs().Exit(default);
    }

    [Test]
    public async Task Header_WhenCancelledDuringTheRpc_ReportsCallerCancellation()
    {
        await using Sequencer sequencer = await Sequencer.Start(Config, null);
        await using Link link = Link.Open(sequencer, Config, null, null);
        using CancellationTokenSource cancellation = new(Patience);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Block child = sequencer.Fixture.Child(1);
        sequencer.Fixture.Tree.FindBlock(child.Hash!, BlockTreeLookupOptions.RequireCanonical).Returns(_ =>
        {
            entered.TrySetResult();
            release.Task.Wait(Patience);
            return child;
        });

        Task<BlockHeader?> pending = link.Composer.Header(child.Hash!, cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(Patience);
            await cancellation.CancelAsync();
            OperationCanceledException? cancelled = await Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(Patience));
            Assert.That(cancelled?.CancellationToken, Is.EqualTo(cancellation.Token), "the driver handles cancellation of its own budget");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestCase(-1L, 0L)]
    [TestCase(40L, 20L)]
    [TestCase(100L, 50L)]
    [TestCase(500L, 450L)]
    public void Build_budget_leaves_time_to_submit(long remainingMs, long expectedBuildMs) =>
        Assert.That(ComposeTicketAnswerer.BuildBudget(remainingMs).TotalMilliseconds, Is.EqualTo(expectedBuildMs));

    [Test]
    public async Task A_block_finished_after_build_cancellation_is_encoded_for_submit()
    {
        await using Sequencer sequencer = await Sequencer.Start(Config, null);
        await using Link link = Link.Open(sequencer, Config, null, null);
        BlockHeader parent = sequencer.Fixture.Parent;
        IBlockTree tree = sequencer.Fixture.Tree;
        tree.WasProcessed(parent.Number, parent.Hash!).Returns(true);
        Block child = sequencer.Fixture.Child(1);
        ILiveBlockSource blocks = Substitute.For<ILiveBlockSource>();
        blocks.Produce(parent, BlockAsk.Live, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            CancellationToken build = call.Arg<CancellationToken>();
            TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = build.Register(() => cancelled.TrySetResult());
            await cancelled.Task.WaitAsync(Patience);
            return (Block?)child;
        });
        ComposeTicketAnswerer answerer = new(link.Composer, blocks, tree, Timestamper.Default, LimboLogs.Instance,
            new ComposeRefusedTransactions(tree), Substitute.For<ITxPool>());
        ComposeTicket ticket = new(sequencer.Fixture.Hub.Instance, 1, ComposeTicketKind.Live, parent.Number, parent.Hash!, child.Timestamp);

        (Answer? answer, Block? block) = await answerer.Build(ticket, Environment.TickCount64 + 200, CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(answer?.KindCase, Is.EqualTo(Answer.KindOneofCase.Block));
        Assert.That(answer?.Block, Is.EqualTo(ByteString.CopyFrom(Rlp.Encode(child))));
        Assert.That(block, Is.SameAs(child));
    }

    [Test]
    public void RefusedTransactions_WhenTheReplyNamesTransactions_OnlyRefusesCarriedHashesUntilExpiry()
    {
        IBlockTree tree = Substitute.For<IBlockTree>();
        tree.Head.Returns(Build.A.Block.WithNumber(10).TestObject);
        ITxPool pool = Substitute.For<ITxPool>();
        Transaction carried = Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction foreign = Build.A.Transaction.WithNonce(1).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        MempoolTransaction pending = new(carried, null);
        pool.TryGetPendingTransaction(carried.Hash!.ValueHash256, out Arg.Any<MempoolTransaction?>()).Returns(call =>
        {
            call[1] = pending;
            return true;
        });
        Block block = Build.A.Block.WithTransactions(carried).TestObject;
        ComposeRefusedTransactions refusals = new(tree);
        SubmitReply reply = new() { Refused = SubmitRefusal.RefusedTxs };
        reply.RefusedTxs.Add(ByteString.CopyFrom(foreign.Hash!.Bytes));
        reply.RefusedTxs.Add(ByteString.CopyFrom(new byte[31]));
        reply.RefusedTxs.Add(ByteString.CopyFrom(carried.Hash.Bytes));

        refusals.Apply(reply, block, pool);
        bool carriedDuringRefusal = refusals.CanInclude(pending);
        bool foreignDuringRefusal = refusals.CanInclude(new MempoolTransaction(foreign, null));
        tree.Head.Returns(Build.A.Block.WithNumber(10 + ComposeRefusedTransactions.RefusedBlocks).TestObject);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(carriedDuringRefusal, Is.False, "a refused transaction cannot build another block during the window");
        Assert.That(foreignDuringRefusal, Is.True, "a reply cannot refuse a transaction the block does not carry");
        Assert.That(refusals.CanInclude(pending), Is.True, "the same transaction is eligible again when the refusal expires");
        pool.Received(1).EvictTransaction(pending);
    }

    [Test]
    public void Relaying_a_temporarily_refused_transaction_leaves_the_peer_connected()
    {
        IBlockTree tree = Substitute.For<IBlockTree>();
        ITxPool pool = Substitute.For<ITxPool>();
        Transaction transaction = Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        MempoolTransaction relayed = new(transaction, null);
        ComposeRefusedTransactions refusals = new(tree);
        SubmitReply reply = new() { Refused = SubmitRefusal.RefusedTxs };
        reply.RefusedTxs.Add(ByteString.CopyFrom(transaction.Hash!.Bytes));
        refusals.Apply(reply, Build.A.Block.WithTransactions(transaction).TestObject, pool);

        AcceptTxResult result = AcceptTxResult.Accepted;
        pool.SubmitTx(relayed, TxHandlingOptions.None).Returns(_ =>
        {
            TxFilteringState state = default;
            result = refusals.Accept(relayed, ref state, TxHandlingOptions.None);
            return result;
        });
        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Loopback, 30303)));
        using TransactionRelay relay = new(session, pool);

        relay.Receive(relayed);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((bool)result, Is.False, "the composer still rejects the transaction from its pool");
        session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    public async Task A_composer_on_another_config_stops_the_process()
    {
        await using Sequencer sequencer = await Sequencer.Start(Config, null);
        await using Link link = Link.Open(sequencer, Config with { L2BlockTimeMs = 1_000 }, null, null);
        await Until(() => link.Exit.ReceivedCalls().GetEnumerator().MoveNext());
        link.Exit.Received(1).Exit(ExitCodes.ConflictingConfigurations);
        Assert.That(sequencer.Fixture.Hub.ComposerHasJoined, Is.False);
    }

    [Test]
    public async Task Sequencer_shutdown_completes_with_an_open_subscription()
    {
        await using Sequencer sequencer = await Sequencer.Start(Config, null);
        await using Link link = Link.Open(sequencer, Config, null, null);
        await Until(() => sequencer.Fixture.Hub.ComposerHasJoined);
        await sequencer.Stop().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestCase(true, TestName = "An_untrusted_client_certificate_cannot_subscribe")]
    [TestCase(false, TestName = "A_server_certificate_for_another_address_cannot_subscribe")]
    public async Task An_invalid_mutual_tls_peer_cannot_subscribe(bool rogueClient)
    {
        using TestTls certificates = new(rogueClient ? null : IPAddress.IPv6Loopback);
        using X509Certificate2 rogue = TestTls.Create("rogue", null);
        await using Sequencer sequencer = await Sequencer.Start(Config, certificates);
        using ComposeTls tls = Link.ClientTls(certificates, rogueClient ? rogue : certificates.ClientA);
        using GrpcChannel channel = ComposeLink.Open(sequencer.Address, tls);
        using AsyncServerStreamingCall<Frame> call = new Nethermind.Eez.Compose.Compose.ComposeClient(channel).Subscribe(
            Config.ToRequest(RandomNumberGenerator.GetBytes(32), "test"), deadline: DateTime.UtcNow + Patience);
        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseStream.MoveNext(CancellationToken.None));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(error?.StatusCode, Is.AnyOf(StatusCode.Unavailable, StatusCode.Internal));
        Assert.That(sequencer.Fixture.Hub.ComposerHasJoined, Is.False);
    }

    private static async Task Until(Func<bool> condition)
    {
        using CancellationTokenSource timeout = new(Patience);
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    private sealed class TransactionRelay(ISession session, ITxPool pool) : Eth62ProtocolHandler(session,
        new MessageSerializationService(), Substitute.For<INodeStatsManager>(), Substitute.For<ISyncServer>(),
        RunImmediatelyScheduler.Instance, pool, ShouldNotGossip.Instance, LimboLogs.Instance)
    {
        public void Receive(MempoolTransaction transaction) => PrepareAndSubmitTransaction(transaction, isTrace: false);
    }

    private sealed class Sequencer(ComposeHubTests.Fixture fixture, IContainer container, ComposeServer server) : IAsyncDisposable
    {
        public ComposeHubTests.Fixture Fixture { get; } = fixture;
        public Uri Address => server.Address!;
        public Task Stop() => server.StopAsync();

        public static async Task<Sequencer> Start(ComposeConfig config, TestTls? certificates)
        {
            ComposeHubTests.Fixture fixture = new(timeout: Patience);
            EezConfig settings = new()
            {
                FollowerEnabled = true,
                SequencerEnabled = true,
                RollupId = config.RollupId,
                SequencerAddress = TestItem.AddressA.ToString(),
                ComposeListen = new IPEndPoint(IPAddress.Loopback, 0).ToString(),
            };
            if (certificates is not null)
            {
                settings.ComposeTlsClientCaFile = Path.Combine(certificates.DirectoryPath, "ca.pem");
                settings.ComposeTlsCertFile = Path.Combine(certificates.DirectoryPath, "cert.pem");
                settings.ComposeTlsKeyFile = Path.Combine(certificates.DirectoryPath, "key.pem");
            }

            ContainerBuilder builder = new();
            builder.RegisterModule(new Rollup0Module(settings, EezChainRules.Rollup0));
            builder.RegisterInstance(fixture.Hub);
            builder.RegisterInstance(fixture.Tree);
            builder.RegisterInstance(config);
            builder.RegisterInstance<ILogManager>(LimboLogs.Instance);
            IContainer container = builder.Build();
            try
            {
                ComposeServer server = container.Resolve<ComposeServer>();
                await server.Start(CancellationToken.None);
                return new Sequencer(fixture, container, server);
            }
            catch
            {
                await container.DisposeAsync();
                fixture.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await container.DisposeAsync();
            Fixture.Dispose();
        }
    }

    private sealed class Link(ComposeLink composer, SequencerHeadTracker tracker, IProcessExitSource exit) : IAsyncDisposable
    {
        public ComposeLink Composer { get; } = composer;
        public SequencerHeadTracker Tracker { get; } = tracker;
        public IProcessExitSource Exit { get; } = exit;

        /// <summary>A composer of <paramref name="sequencer"/>, over mutual TLS with <paramref name="client"/> when <paramref name="certificates"/> are set.</summary>
        public static Link Open(Sequencer sequencer, ComposeConfig config, TestTls? certificates, X509Certificate2? client)
        {
            ComposeTls? tls = certificates is null ? null : ClientTls(certificates, client!);
            IBlockValidator validator = Substitute.For<IBlockValidator>();
            validator.ValidateBodyAgainstHeader(Arg.Any<BlockHeader>(), Arg.Any<BlockBody>(), out _).Returns(true);
            SequencerHeadTracker tracker = new();
            IProcessExitSource exit = Substitute.For<IProcessExitSource>();
            ComposeLink composer = new(ComposeLink.Open(sequencer.Address, tls), config, "test", TestItem.AddressA, sequencer.Fixture.Codec, tracker, validator,
                Timestamper.Default, exit, LimboLogs.Instance, tls);
            composer.Start();
            return new Link(composer, tracker, exit);
        }

        public async Task<(ComposeTicket Ticket, long DeadlineMs)> NextTicket()
        {
            using CancellationTokenSource timeout = new(Patience);
            (ComposeTicket, long)? ticket;
            while ((ticket = Composer.TakeTicket()) is null) await Composer.WaitForHead(TimeSpan.FromMilliseconds(50), timeout.Token);
            return ticket.Value;
        }

        /// <summary>Trusts the sequencer's self-signed certificate and presents <paramref name="client"/>.</summary>
        public static ComposeTls ClientTls(TestTls certificates, X509Certificate2 client)
        {
            string directory = Path.Combine(certificates.DirectoryPath, Convert.ToHexString(RandomNumberGenerator.GetBytes(4)));
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "ca.pem"), certificates.Server.ExportCertificatePem());
            File.WriteAllText(Path.Combine(directory, "cert.pem"), client.ExportCertificatePem());
            using ECDsa key = client.GetECDsaPrivateKey()!;
            File.WriteAllText(Path.Combine(directory, "key.pem"), key.ExportPkcs8PrivateKeyPem());
            return ComposeTls.Load(Path.Combine(directory, "ca.pem"), Path.Combine(directory, "cert.pem"), Path.Combine(directory, "key.pem"))!;
        }

        public async ValueTask DisposeAsync() => await Composer.DisposeAsync();
    }
}
