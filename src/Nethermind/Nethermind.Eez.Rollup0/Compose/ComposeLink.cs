// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Nethermind.Api.Steps;
using Nethermind.Config;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ServiceStopper;
using Nethermind.Eez.Network;
using Nethermind.Init.Steps;
using Nethermind.Logging;

namespace Nethermind.Eez.Compose;

/// <summary>
/// A composer's link to its sequencer: subscribes with the composer's config, takes the signed heads it streams into the
/// <see cref="SequencerHeadTracker"/> the unsafe-head follower reads, keeps the newest ticket, and reads the blocks under a head
/// with <c>Blocks</c>.
/// </summary>
/// <remarks>
/// A lost subscription is retried from 250 ms, doubling to 5 s. The link stops for good, and stops the node, only when the
/// sequencer refuses the composer's config (<c>FAILED_PRECONDITION</c>) or welcomes it with another version, rollup or signer.
/// </remarks>
internal sealed class ComposeLink : ISequencerHeadFeed, ISequencerAncestry, IStoppableService, IAsyncDisposable
{
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BlocksTimeout = TimeSpan.FromSeconds(5);

    private readonly GrpcChannel _channel;
    private readonly Compose.ComposeClient _client;
    private readonly SubscribeRequest _request;
    private readonly ComposeConfig _config;
    private readonly Address _sequencer;
    private readonly SequencerHeadCodec _codec;
    private readonly SequencerHeadTracker _tracker;
    private readonly IBlockValidator _validator;
    private readonly ITimestamper _clock;
    private readonly IProcessExitSource _exit;
    private readonly ComposeTls? _tls;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Lock _lock = new();
    private readonly Lock _recoveryLock = new();
    private readonly Dictionary<Hash256AsKey, Block> _recovery = [with((int)ComposeService.MaxBlocksPerReply)];
    private (ComposeTicket Ticket, long DeadlineMs)? _newest;
    private Task? _running;
    private TimeSpan _backoff = FirstBackoff;
    private int _disposed;

    public ComposeLink(GrpcChannel channel, ComposeConfig config, string name, Address sequencer, SequencerHeadCodec codec, SequencerHeadTracker tracker,
        IBlockValidator validator, ITimestamper clock, IProcessExitSource exit, ILogManager logManager, ComposeTls? tls = null)
    {
        _channel = channel;
        _client = new Compose.ComposeClient(channel);
        Secret = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(Hash256.Size));
        Instance = Wire.ComposerInstance(Secret);
        _request = config.ToRequest(Secret.ToByteArray(), name);
        _config = config;
        _sequencer = sequencer;
        _codec = codec;
        _tracker = tracker;
        _validator = validator;
        _clock = clock;
        _exit = exit;
        _tls = tls;
        _logger = logManager.GetClassLogger<ComposeLink>();
    }

    /// <summary>32 random bytes this process proves its session with; never logged.</summary>
    public ByteString Secret { get; }

    /// <summary>This composer process, as the sequencer knows it.</summary>
    public UInt128 Instance { get; }

    /// <summary>The sequencer process of the current subscription, as its welcome names it.</summary>
    public ByteString? SequencerInstance { get; private set; }

    public string Description => "EEZ compose.v1 link";

    /// <summary>A channel to <paramref name="url"/>, with mutual TLS when <paramref name="tls"/> is set.</summary>
    public static GrpcChannel Open(Uri url, ComposeTls? tls)
    {
        SocketsHttpHandler handler = new()
        {
            KeepAlivePingDelay = TimeSpan.FromSeconds(1),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(2),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        if (tls is not null)
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificateContext = tls.Context(),
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                    (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0
                    && tls.Trusts(certificate as X509Certificate2, chain, ComposeTls.ServerAuthentication),
            };
        }

        return GrpcChannel.ForAddress(url, new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true,
            MaxReceiveMessageSize = Wire.MaxMessageBytes,
            MaxSendMessageSize = Wire.MaxMessageBytes,
        });
    }

    public void Start() => _running ??= Run(_cancellation.Token);

    /// <summary>Takes the newest ticket, with its deadline on <see cref="Environment.TickCount64"/>, if one waits.</summary>
    public (ComposeTicket Ticket, long DeadlineMs)? TakeTicket()
    {
        lock (_lock)
        {
            (ComposeTicket, long)? newest = _newest;
            _newest = null;
            return newest;
        }
    }

    public async Task WaitForHead(TimeSpan delay, CancellationToken token)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(delay);
        try
        {
            await _wake.Reader.ReadAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
        }
    }

    public async Task<SubmitReply> Submit(Answer answer, long deadlineMs, CancellationToken token)
    {
        answer.Secret = Secret;
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(0, deadlineMs - Environment.TickCount64));
        try
        {
            return await _client.SubmitAsync(answer, deadline: deadline, cancellationToken: token);
        }
        catch (RpcException exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(exception.Message, exception, token);
        }
    }

    public async Task<BlockHeader?> Header(Hash256 hash, CancellationToken token)
    {
        lock (_recoveryLock)
            if (_recovery.TryGetValue(hash, out Block? cached)) return cached.Header;

        return (await ReadBlock(hash, ComposeService.MaxBlocksPerReply, token))?.Header;
    }

    public async Task<Block?> Block(BlockHeader header, CancellationToken token)
    {
        Block? block;
        lock (_recoveryLock) _recovery.Remove(header.Hash!, out block);
        block ??= await ReadBlock(header.Hash!, 1, token);
        return block is not null && _validator.ValidateBodyAgainstHeader(header, block.Body, out _) ? block : null;
    }

    private async Task<Block?> ReadBlock(Hash256 hash, ulong count, CancellationToken token)
    {
        try
        {
            BlocksReply reply = await _client.BlocksAsync(new BlocksRequest { FromHash = ByteString.CopyFrom(hash.Bytes), Count = count },
                deadline: DateTime.UtcNow + BlocksTimeout, cancellationToken: token);
            if (reply.Blocks.Count == 0 || (ulong)reply.Blocks.Count > count
                || _codec.TryDecodeBlock(reply.Blocks[0].Memory) is not { } first || first.Hash != hash) return null;
            if (count > 1)
            {
                List<Block> verified = [with(reply.Blocks.Count), first];
                Block previous = first;
                for (int i = 1; i < reply.Blocks.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (previous.Number == 0 || _codec.TryDecodeBlock(reply.Blocks[i].Memory) is not { } parent
                        || parent.Hash != previous.ParentHash || parent.Number != previous.Number - 1) break;
                    verified.Add(parent);
                    previous = parent;
                }

                lock (_recoveryLock)
                {
                    _recovery.Clear();
                    foreach (Block block in verified) _recovery.Add(block.Hash!, block);
                }
            }

            return first;
        }
        catch (RpcException e)
        {
            token.ThrowIfCancellationRequested();
            if (_logger.IsDebug) _logger.Debug($"The sequencer did not serve block {hash}: {e.Status}");
            return null;
        }
    }

    private async Task Run(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Follow(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.FailedPrecondition)
            {
                Stop($"The sequencer refused this composer's config: {e.Status.Detail}");
                return;
            }
            catch (FatalLinkException e)
            {
                Stop(e.Message);
                return;
            }
            catch (Exception e)
            {
                if (_logger.IsWarn) _logger.Warn($"The compose.v1 link to the sequencer was lost; retrying in {_backoff.TotalMilliseconds} ms: {Describe(e)}");
            }

            lock (_lock) _newest = null;
            await Task.Delay(_backoff, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    /// <summary>Follows one subscription until it ends.</summary>
    private async Task Follow(CancellationToken token)
    {
        using AsyncServerStreamingCall<Frame> call = _client.Subscribe(_request, cancellationToken: token);
        IAsyncStreamReader<Frame> frames = call.ResponseStream;
        if (!await frames.MoveNext(token)) return;
        Welcome(frames.Current);
        _backoff = FirstBackoff;

        while (await frames.MoveNext(token))
        {
            Frame frame = frames.Current;
            if (frame.HasRollupId && frame.RollupId != _config.RollupId) throw Wire.Malformed($"a frame of rollup {frame.RollupId}");
            switch (frame.KindCase)
            {
                case Frame.KindOneofCase.Head:
                    OnHead(frame.Head);
                    break;
                case Frame.KindOneofCase.Ticket:
                    (ComposeTicket ticket, ulong timeLeft) = ComposeTicket.FromWire(SequencerInstance!, frame.Ticket);
                    lock (_lock) _newest = (ticket, Environment.TickCount64 + (long)Math.Min(timeLeft, int.MaxValue));
                    _wake.Writer.TryWrite(0);
                    break;
            }
        }

    }

    private void Welcome(Frame frame)
    {
        if (frame.KindCase != Frame.KindOneofCase.Welcome) throw Wire.Malformed("the subscription did not start with a welcome");
        Welcome welcome = frame.Welcome;
        if (!welcome.HasVersion || welcome.Version != ComposeConfig.Version)
            throw new FatalLinkException($"The sequencer speaks compose.v1 version {welcome.Version}, not {ComposeConfig.Version}.");
        if (frame.HasRollupId && frame.RollupId != _config.RollupId)
            throw new FatalLinkException($"The sequencer serves rollup {frame.RollupId}, not {_config.RollupId}.");
        Address signer = Wire.Address(welcome.Sequencer, "sequencer");
        if (signer != _sequencer) throw new FatalLinkException($"The sequencer signs its heads as {signer}, not {_sequencer}.");
        if (welcome.Instance.Length != Wire.InstanceSize) throw Wire.Malformed($"instance has {welcome.Instance.Length} bytes, not {Wire.InstanceSize}");

        SequencerInstance = welcome.Instance;
        if (_logger.IsInfo) _logger.Info($"Subscribed to the sequencer's signed heads as composer process {Wire.Describe(Instance)}.");
    }

    private void OnHead(ByteString message)
    {
        if (!_codec.TryDecode(message.Span, out VerifiedSequencerHead? head))
        {
            if (_logger.IsWarn) _logger.Warn("The sequencer sent a head that is not one it signed; ignored it.");
            return;
        }

        if (_tracker.Observe(head, (ulong)_clock.UtcNowOffset.ToUnixTimeMilliseconds()) == SequencerHeadVerdict.Accept) _wake.Writer.TryWrite(0);
    }

    private void Stop(string reason)
    {
        if (_logger.IsError) _logger.Error($"{reason} The composer stops.");
        _exit.Exit(ExitCodes.ConflictingConfigurations);
    }

    private static string Describe(Exception e) => e is RpcException rpc ? $"{rpc.StatusCode}: {rpc.Status.Detail}" : e.Message;

    public async Task StopAsync()
    {
        await _cancellation.CancelAsync();
        if (_running is not null) await _running;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync();
        _channel.Dispose();
        _cancellation.Dispose();
        _tls?.Dispose();
    }

    private sealed class FatalLinkException(string message) : Exception(message);
}

/// <summary>Opens the composer's link once the node has loaded its genesis, which its config names.</summary>
[RunnerStepDependencies(typeof(InitializeBlockchain), typeof(ReviewBlockTree))]
internal sealed class StartComposeLink(ComposeLink link) : IStep
{
    public Task Execute(CancellationToken cancellationToken)
    {
        link.Start();
        return Task.CompletedTask;
    }
}
