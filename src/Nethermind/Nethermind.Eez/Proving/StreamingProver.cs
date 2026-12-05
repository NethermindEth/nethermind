// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Address = Nethermind.Core.Address;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Prove;
using Nethermind.Eez.Prove.V2;
using Nethermind.Logging;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;
using ValueHash256 = Nethermind.Core.Crypto.ValueHash256;

namespace Nethermind.Eez.Proving;

/// <summary>A range to prove over <c>ProveStream</c>: the anchor, each block with its evidence, and the settlement.</summary>
internal sealed record StreamingProveRequest(Begin Begin, IReadOnlyList<BlockWitness> Blocks, Finalize Finalize);

/// <summary>The gRPC service an attester serves <c>ProveStream</c> on; the frames are the same in both.</summary>
/// <param name="Capabilities">Whether the service advertises its limits and binds sessions to its validation identity.</param>
/// <param name="RetriesExhausted">Whether a prover out of resources may take the same request later.</param>
internal readonly record struct ProveService(string Name, bool Capabilities, bool RetriesExhausted)
{
    public static ProveService V1 => new("prove.v1.Prover", false, false);

    public static ProveService V2 => new("prove.v2.Prover", true, true);
}

/// <summary>A <c>ProveStream</c> client running the baseline flow: one stream per range, Begin, every Block, Finalize.</summary>
internal sealed class StreamingProver(CallInvoker invoker, ProveService service)
{
    internal const string ValidationIdentityHeader = "eez-validation-identity-bin";
    internal const string StatusDetailsTrailer = "grpc-status-details-bin";

    /// <summary>The most characters of a prover's message that reach the log.</summary>
    internal const int MaxMessageLength = 256;

    /// <summary>The most frames written ahead of their answers.</summary>
    internal const int MaxInFlight = 32;

    private static readonly Marshaller<ClientFrame> ClientFrames = Marshallers.Create(static (ClientFrame frame) => frame.ToByteArray(), ClientFrame.Parser.ParseFrom);
    private static readonly Marshaller<ServerFrame> ServerFrames = Marshallers.Create(static (ServerFrame frame) => frame.ToByteArray(), ServerFrame.Parser.ParseFrom);

    private readonly Method<ClientFrame, ServerFrame> _proveStream = new(MethodType.DuplexStreaming, service.Name, "ProveStream", ClientFrames, ServerFrames);

    public async Task<CapabilitiesResponse> Capabilities(CancellationToken token) =>
        await new Prover.ProverClient(invoker).CapabilitiesAsync(new CapabilitiesRequest(), cancellationToken: token);

    /// <exception cref="ProveException">The prover rejected a frame or closed the stream without a proof.</exception>
    /// <remarks>
    /// After Begin, the blocks and Finalize are written up to <see cref="MaxInFlight"/> ahead of their answers, so a window
    /// costs about one round trip rather than one per block. The answers come in request order, each checked against its frame.
    /// </remarks>
    /// <param name="validationIdentity">The identity a <c>prove.v2</c> session is bound to; <see langword="null"/> on <c>prove.v1</c>.</param>
    public async Task<Proof> Prove(StreamingProveRequest request, ByteString? validationIdentity, CancellationToken token)
    {
        Metadata? headers = validationIdentity is null ? null : new() { { ValidationIdentityHeader, validationIdentity.ToByteArray() } };
        using CancellationTokenSource abort = CancellationTokenSource.CreateLinkedTokenSource(token);
        using AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call = invoker.AsyncDuplexStreamingCall(_proveStream, null, new CallOptions(headers, cancellationToken: abort.Token));
        using SemaphoreSlim window = new(MaxInFlight);
        Session session = new(call, this);
        Task sending = Task.CompletedTask;
        try
        {
            await session.Write(new ClientFrame { Begin = request.Begin }, token);
            session.Bind(await session.Read(ServerFrame.KindOneofCase.Ready, token));
            sending = Send(session, request, window, abort);
            foreach (BlockWitness block in request.Blocks)
            {
                Validated validated = (await session.Read(ServerFrame.KindOneofCase.Validated, token)).Validated;
                if (validated.Number != block.Number || validated.Hash != block.Hash)
                {
                    throw new ProveException(ProveFailureKind.Backend, $"The prover validated {validated.Number} instead of block {block.Number}.");
                }

                window.Release();
            }

            ServerFrame proof = await session.Read(ServerFrame.KindOneofCase.Proof, token);
            await sending;
            await call.RequestStream.CompleteAsync();
            return proof.Proof;
        }
        catch (RpcException e)
        {
            // A failed write cancels the call, so the read can fail first; the write's own failure is the one to report.
            await abort.CancelAsync();
            await sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw Failure(sending.Exception?.InnerException as RpcException ?? e, $"Prove {request.Finalize.FromBlock}-{request.Finalize.ToBlock}", token);
        }
        finally
        {
            if (!sending.IsCompleted)
            {
                await abort.CancelAsync();
                await sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private static async Task Send(Session session, StreamingProveRequest request, SemaphoreSlim window, CancellationTokenSource abort)
    {
        try
        {
            foreach (BlockWitness block in request.Blocks)
            {
                await window.WaitAsync(abort.Token);
                await session.Write(new ClientFrame { Block = new Block { Data = block } }, abort.Token);
            }

            await window.WaitAsync(abort.Token);
            await session.Write(new ClientFrame { Finalize = request.Finalize }, abort.Token);
        }
        catch
        {
            await abort.CancelAsync();
            throw;
        }
    }

    /// <summary>A refusal naming one effect, in the status details, lets the composer drop it; any other failure is classified by its status.</summary>
    internal Exception Failure(RpcException e, string call, CancellationToken token)
    {
        if (e.StatusCode == StatusCode.Cancelled && token.IsCancellationRequested)
        {
            return new OperationCanceledException($"{call} was cancelled.", e, token);
        }

        byte[]? details = e.Trailers.GetValueBytes(StatusDetailsTrailer);
        return Classify(e.StatusCode, details is null ? ByteString.Empty : ByteString.CopyFrom(details), $"{call}: {e.StatusCode} {Printable(e.Status.Detail)}");
    }

    private ProveFailureKind Kind(StatusCode code) =>
        code is StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.Aborted
            || code == StatusCode.ResourceExhausted && service.RetriesExhausted
            ? ProveFailureKind.Retryable
            : ProveFailureKind.Backend;

    private ProveException Classify(StatusCode code, ByteString details, string message) =>
        code == StatusCode.FailedPrecondition && Refused(details) is { } refused
            ? new ProveException(ProveFailureKind.Actionable, message, refused)
            : new ProveException(Kind(code), message);

    /// <summary>A rejected frame, classified as a failed call is; on <c>prove.v1</c> a session the prover no longer holds is retried.</summary>
    private ProveException Rejection(ulong request, Rejected rejected)
    {
        StatusCode code = (StatusCode)rejected.Code;
        string message = $"The prover rejected request {request}: {code} {Printable(rejected.Message)}";
        return code == StatusCode.NotFound && !service.Capabilities
            ? new ProveException(ProveFailureKind.Retryable, message)
            : Classify(code, rejected.Details, message);
    }

    /// <summary>The prover's text, cut short and with control characters escaped, so it cannot forge or flood log lines.</summary>
    internal static string Printable(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        bool cut = text.Length > MaxMessageLength;
        StringBuilder printable = new(Math.Min(text.Length, MaxMessageLength) + 8);
        foreach (char c in cut ? text.AsSpan(0, MaxMessageLength) : text.AsSpan())
        {
            if (char.IsControl(c)) printable.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            else printable.Append(c);
        }

        if (cut) printable.Append("...");
        return printable.ToString();
    }

    private static RefusedEffect? Refused(ByteString details)
    {
        if (details.IsEmpty) return null;
        ProveFailure failure;
        try
        {
            failure = ProveFailure.Parser.ParseFrom(details);
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }

        return failure.ActionableFailureCase switch
        {
            ProveFailure.ActionableFailureOneofCase.Outbound when failure.Outbound.TransactionHash.Length == 32 =>
                new RefusedEffect(true, failure.Outbound.TransactionIndex, new(failure.Outbound.TransactionHash.Span)),
            ProveFailure.ActionableFailureOneofCase.Inbound when failure.Inbound.EntryHash.Length == 32 =>
                new RefusedEffect(false, failure.Inbound.EntryIndex, new(failure.Inbound.EntryHash.Span)),
            _ => null,
        };
    }

    private sealed class Session(AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call, StreamingProver prover)
    {
        private ByteString _id = ByteString.Empty;
        private ulong _epoch;
        private ulong _written;
        private ulong _read;

        public void Bind(ServerFrame ready) => (_id, _epoch) = (ready.SessionId, ready.Epoch);

        public Task Write(ClientFrame frame, CancellationToken token)
        {
            frame.SessionId = _id;
            frame.Epoch = _epoch;
            frame.RequestId = ++_written;
            return call.RequestStream.WriteAsync(frame, token);
        }

        /// <summary>The answer to the oldest frame not answered yet.</summary>
        public async Task<ServerFrame> Read(ServerFrame.KindOneofCase expected, CancellationToken token)
        {
            ulong request = ++_read;
            if (!await call.ResponseStream.MoveNext(token))
            {
                throw new ProveException(ProveFailureKind.Retryable, $"The prover closed the stream awaiting {expected}.");
            }

            ServerFrame response = call.ResponseStream.Current;
            return response switch
            {
                { RequestId: var id } when id != request =>
                    throw new ProveException(ProveFailureKind.Backend, $"The prover answered request {id} instead of {request}."),
                { KindCase: ServerFrame.KindOneofCase.Rejected } => throw prover.Rejection(request, response.Rejected),
                _ when response.KindCase != expected =>
                    throw new ProveException(ProveFailureKind.Backend, $"The prover answered request {request} with {response.KindCase} instead of {expected}."),
                _ => response,
            };
        }
    }
}

/// <summary>What one <c>prove.v2</c> session may carry, as its attester advertises.</summary>
/// <param name="Blocks">The most blocks a window holds.</param>
/// <param name="RequestBytes">The most bytes the frames of a session hold together.</param>
/// <param name="WitnessItems">The most witness items the blocks of a session hold together.</param>
/// <param name="MessageBytes">The most bytes one frame holds.</param>
internal readonly record struct SessionLimits(ulong Blocks, ulong RequestBytes, ulong WitnessItems, ulong MessageBytes)
{
    public static SessionLimits None => new(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);

    public bool Includes(SessionLimits required) => Blocks >= required.Blocks && RequestBytes >= required.RequestBytes
        && WitnessItems >= required.WitnessItems && MessageBytes >= required.MessageBytes;
}

/// <summary>Registered streaming provers and the independent limits they accept for a candidate batch.</summary>
internal sealed class SessionQuorum
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    private readonly QuorumRegistration _registration;
    private readonly SessionLimits?[] _limits;

    internal SessionQuorum(QuorumRegistration registration, SessionLimits?[] limits)
    {
        _registration = registration;
        _limits = limits;
        Span<SessionLimits> capacities = stackalloc SessionLimits[AttestationQuorum.MaxAttesters];
        int registered = 0;
        int available = 0;
        for (int i = 0; i < limits.Length; i++)
        {
            if (registration.VerificationKeys[i] == default) continue;
            capacities[registered++] = limits[i] ?? SessionLimits.None;
            if (limits[i] is { Blocks: > 0 }) available++;
        }

        UpperBound = registered < registration.Threshold ? default : Bound(capacities[..registered], registration.Threshold - 1);
        HasKnownQuorum = available >= registration.Threshold;
    }

    public SessionLimits UpperBound { get; }

    public bool HasKnownQuorum { get; }

    private static SessionLimits Bound(Span<SessionLimits> limits, int index)
    {
        // Every viable quorum must satisfy each of these bounds, even if a different set of provers sets each one.
        limits.Sort(static (a, b) => b.Blocks.CompareTo(a.Blocks));
        ulong blocks = limits[index].Blocks;
        limits.Sort(static (a, b) => b.RequestBytes.CompareTo(a.RequestBytes));
        ulong bytes = limits[index].RequestBytes;
        limits.Sort(static (a, b) => b.WitnessItems.CompareTo(a.WitnessItems));
        ulong items = limits[index].WitnessItems;
        limits.Sort(static (a, b) => b.MessageBytes.CompareTo(a.MessageBytes));
        return new(blocks, bytes, items, limits[index].MessageBytes);
    }

    public static async Task<SessionQuorum> Read(IReadOnlyList<IAttester> attesters, QuorumRegistration registration,
        ulong syncInterval, ILogger logger, CancellationToken token)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ReadTimeout);
        Task<CapabilitiesResponse?>[] reads = new Task<CapabilitiesResponse?>[attesters.Count];
        for (int i = 0; i < reads.Length; i++)
        {
            reads[i] = attesters[i] is StreamingAttester attester && registration.VerificationKeys[i] != default
                ? ReadCapabilities(attester, logger, timeout.Token, token)
                : Task.FromResult<CapabilitiesResponse?>(null);
        }

        CapabilitiesResponse?[] answers = await Task.WhenAll(reads);
        SessionLimits?[] limits = new SessionLimits?[answers.Length];
        for (int i = 0; i < answers.Length; i++)
        {
            if (answers[i] is not { } c) continue;
            if (c.MaxWindowBlocks < syncInterval)
            {
                if (logger.IsDebug) logger.Debug($"Attester {attesters[i].ProofSystem} takes {c.MaxWindowBlocks} blocks, fewer than a Sync interval.");
                limits[i] = new SessionLimits();
                continue;
            }
            limits[i] = new(c.MaxWindowBlocks, c.MaxRequestBytes, c.MaxRequestWitnessItems, c.MaxMessageBytes);
        }

        return new SessionQuorum(registration, limits);
    }

    public bool CanProve(SessionLimits required, bool includeUnknown = false)
    {
        int count = 0;
        for (int i = 0; i < _limits.Length; i++)
        {
            if (CanProve(i, required, includeUnknown) && ++count >= _registration.Threshold) return true;
        }

        return false;
    }

    public QuorumRegistration For(SessionLimits required)
    {
        ValueHash256[] keys = new ValueHash256[_limits.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            if (CanProve(i, required, includeUnknown: true)) keys[i] = _registration.VerificationKeys[i];
        }

        return _registration with { VerificationKeys = keys };
    }

    private bool CanProve(int index, SessionLimits required, bool includeUnknown) =>
        _registration.VerificationKeys[index] != default && (_limits[index]?.Includes(required) ?? includeUnknown);

    private static async Task<CapabilitiesResponse?> ReadCapabilities(StreamingAttester attester, ILogger logger, CancellationToken timeout, CancellationToken token)
    {
        try
        {
            return await attester.Capabilities(timeout);
        }
        catch (Exception e) when (e is ProveException || e is OperationCanceledException && !token.IsCancellationRequested)
        {
            if (logger.IsDebug) logger.Debug($"Attester {attester.ProofSystem} does not advertise its limits: {e.Message}");
            return null;
        }
    }
}

/// <summary>An attester behind <c>ProveStream</c>, sent each window as its spec built it.</summary>
/// <remarks>The capabilities are the ones the attester advertises, read once.</remarks>
internal sealed class StreamingAttester(GrpcChannel channel, ProveService service, Address proofSystem, Address signer) : IAttester, IDisposable
{
    /// <summary>The client's ceiling on a frame; the attester may advertise a lower one.</summary>
    private const int MaxRequestBytes = 1 << 30;
    /// <summary>The largest stream reply: a block's acknowledgement, the proof or a rejection.</summary>
    private const int MaxResponseBytes = 64 * 1024;

    private readonly StreamingProver _prover = new(channel.CreateCallInvoker(), service);
    private CapabilitiesResponse? _capabilities;

    public StreamingAttester(Uri endpoint, ProveService service, Address proofSystem, Address signer)
        : this(GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { MaxSendMessageSize = MaxRequestBytes, MaxReceiveMessageSize = MaxResponseBytes }),
            service, proofSystem, signer)
    {
    }

    public Address ProofSystem => proofSystem;

    public Address Signer => signer;

    internal ProveService Service => service;

    /// <summary>The attesters of the configured <c>url=attester=proofSystem</c> entries, all on <paramref name="service"/>.</summary>
    public static StreamingAttester[] For(string[] provers, ProveService service)
    {
        StreamingAttester[] attesters = new StreamingAttester[provers.Length];
        for (int i = 0; i < attesters.Length; i++)
        {
            ProverEndpoint endpoint = ProverEndpoint.Parse(provers[i])!;
            attesters[i] = new StreamingAttester(endpoint.Url, service, endpoint.ProofSystem, endpoint.Attester);
        }

        return attesters;
    }

    public async Task<byte[]> Prove(ProveRequest request, CancellationToken token)
    {
        ByteString? identity = service.Capabilities ? (_capabilities ?? await Capabilities(token)).ValidationIdentity : null;
        Proof proof = await _prover.Prove(new StreamingProveRequest(request.Anchor, request.Evidence, Finalize(request)), identity, token);
        return proof.Proof_.ToByteArray();
    }

    private static Finalize Finalize(ProveRequest request)
    {
        Finalize finalize = new()
        {
            FromBlock = request.FromBlock,
            ToBlock = request.ToBlock,
            TerminalHash = request.Evidence[^1].Hash,
            Settlement = new SettlementInput { AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(request.Batch)) },
        };
        if (request.Blobs is { } blobs)
        {
            finalize.Settlement.PostingContext = blobs.Posting;
            foreach (byte[] blob in blobs.Sidecar.Blobs)
            {
                finalize.Settlement.Blobs.Add(UnsafeByteOperations.UnsafeWrap(blob));
            }
        }

        return finalize;
    }

    /// <summary>Reads the attester's capabilities afresh, which later sessions then carry the validation identity of.</summary>
    /// <exception cref="ProveException">The attester does not answer.</exception>
    internal async Task<CapabilitiesResponse> Capabilities(CancellationToken token)
    {
        try
        {
            return _capabilities = await _prover.Capabilities(token);
        }
        catch (RpcException e)
        {
            throw _prover.Failure(e, "Capabilities", token);
        }
    }

    public void Dispose() => channel.Dispose();
}
