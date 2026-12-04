// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Address = Nethermind.Core.Address;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Prove.V2;
using Nethermind.Logging;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;
using ValueHash256 = Nethermind.Core.Crypto.ValueHash256;

namespace Nethermind.Eez.Proving;

/// <summary>A range to prove over <c>prove.v2</c>: the anchor, each block with its evidence, and the settlement.</summary>
internal sealed record StreamingProveRequest(Begin Begin, IReadOnlyList<BlockWitness> Blocks, Finalize Finalize);

/// <summary>A <c>prove.v2</c> client running the baseline flow: one stream per range, Begin, every Block, Finalize.</summary>
internal sealed class StreamingProver(Prover.ProverClient client)
{
    internal const string ValidationIdentityHeader = "eez-validation-identity-bin";

    /// <summary>The most frames written ahead of their answers.</summary>
    internal const int MaxInFlight = 32;

    public async Task<CapabilitiesResponse> Capabilities(CancellationToken token) =>
        await client.CapabilitiesAsync(new CapabilitiesRequest(), cancellationToken: token);

    /// <exception cref="ProveException">The prover rejected a frame or closed the stream without a proof.</exception>
    /// <remarks>
    /// After Begin, the blocks and Finalize are written up to <see cref="MaxInFlight"/> ahead of their answers, so a window
    /// costs about one round trip rather than one per block. The answers come in request order, each checked against its frame.
    /// </remarks>
    public async Task<Proof> Prove(StreamingProveRequest request, ByteString validationIdentity, CancellationToken token)
    {
        Metadata headers = new() { { ValidationIdentityHeader, validationIdentity.ToByteArray() } };
        using CancellationTokenSource abort = CancellationTokenSource.CreateLinkedTokenSource(token);
        using AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call = client.ProveStream(headers, cancellationToken: abort.Token);
        using SemaphoreSlim window = new(MaxInFlight);
        Session session = new(call);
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

    internal static Exception Failure(RpcException e, string call, CancellationToken token) =>
        e.StatusCode == StatusCode.Cancelled && token.IsCancellationRequested
            ? new OperationCanceledException($"{call} was cancelled.", e, token)
            : new ProveException(Kind(e.StatusCode), $"{call}: {e.StatusCode} {e.Status.Detail}");

    private static ProveFailureKind Kind(StatusCode code) =>
        code is StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.Aborted or StatusCode.ResourceExhausted
            ? ProveFailureKind.Retryable
            : ProveFailureKind.Backend;

    private sealed class Session(AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call)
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
                { KindCase: ServerFrame.KindOneofCase.Rejected } =>
                    throw new ProveException(Kind((StatusCode)response.Rejected.Code), $"The prover rejected request {request}: {(StatusCode)response.Rejected.Code} {response.Rejected.Message}"),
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

/// <summary>An attester behind <c>prove.v2</c>, signing RollupX windows.</summary>
/// <remarks>The capabilities are the ones the attester advertises, read once.</remarks>
internal sealed class StreamingAttester(GrpcChannel channel, Address proofSystem, Address signer) : IAttester, IDisposable
{
    /// <summary>The client's ceiling on a frame; the attester may advertise a lower one.</summary>
    private const int MaxRequestBytes = 1 << 30;
    /// <summary>The largest stream reply: a block's acknowledgement, the proof or a rejection.</summary>
    private const int MaxResponseBytes = 64 * 1024;

    private readonly StreamingProver _prover = new(new Prover.ProverClient(channel));
    private CapabilitiesResponse? _capabilities;

    public StreamingAttester(Uri endpoint, Address proofSystem, Address signer)
        : this(GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { MaxSendMessageSize = MaxRequestBytes, MaxReceiveMessageSize = MaxResponseBytes }),
            proofSystem, signer)
    {
    }

    public Address ProofSystem => proofSystem;

    public Address Signer => signer;

    public async Task<byte[]> Prove(ProveRequest request, CancellationToken token)
    {
        RollupXEvidence evidence = request.RollupX ?? throw new ProveException(ProveFailureKind.Backend, "A prove.v2 attester needs RollupX evidence.");
        ByteString identity = (_capabilities ?? await Capabilities(token)).ValidationIdentity;
        Finalize finalize = new()
        {
            FromBlock = request.FromBlock,
            ToBlock = request.ToBlock,
            TerminalHash = evidence.Blocks[^1].Hash,
            Settlement = new SettlementInput { AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(request.Batch)), PostingContext = evidence.Posting },
        };
        foreach (byte[] blob in evidence.Sidecar.Blobs)
        {
            finalize.Settlement.Blobs.Add(UnsafeByteOperations.UnsafeWrap(blob));
        }

        Proof proof = await _prover.Prove(new StreamingProveRequest(evidence.Begin, evidence.Blocks, finalize), identity, token);
        return proof.Proof_.ToByteArray();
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
            throw StreamingProver.Failure(e, "Capabilities", token);
        }
    }

    public void Dispose() => channel.Dispose();
}
