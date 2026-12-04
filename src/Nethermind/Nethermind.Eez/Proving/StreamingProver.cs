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
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    public static SessionLimits None => new(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);

    /// <summary>
    /// The limits a quorum of the registered attesters takes, see <see cref="Tightest"/>, and the registration narrowed to
    /// the attesters asked for a batch within them, see <see cref="Asked"/>.
    /// </summary>
    /// <remarks>
    /// An attester that does not answer within the timeout, or takes fewer blocks than one Sync interval, could not attest
    /// any batch, so its limits are left out, as the reference composer leaves it out of the quorum.
    /// </remarks>
    /// <param name="registration">Which of <paramref name="attesters"/> are asked, and how many proofs a batch takes.</param>
    public static async Task<(SessionLimits Limits, QuorumRegistration Asked)> Of(IReadOnlyList<IAttester> attesters, QuorumRegistration registration,
        ulong syncInterval, ILogger logger, CancellationToken token)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ReadTimeout);
        Task<CapabilitiesResponse?>[] reads = new Task<CapabilitiesResponse?>[attesters.Count];
        for (int i = 0; i < reads.Length; i++)
        {
            reads[i] = attesters[i] is StreamingAttester attester && registration.VerificationKeys[i] != default
                ? Read(attester, logger, timeout.Token, token)
                : Task.FromResult<CapabilitiesResponse?>(null);
        }

        CapabilitiesResponse?[] read = await Task.WhenAll(reads);
        (Address, CapabilitiesResponse?)[] answers = new (Address, CapabilitiesResponse?)[read.Length];
        for (int i = 0; i < answers.Length; i++) answers[i] = (attesters[i].ProofSystem, read[i]);
        SessionLimits limits = Tightest(answers, registration.Threshold, syncInterval, logger);
        return (limits, Asked(registration, answers, limits, logger));
    }

    /// <summary>
    /// <paramref name="registration"/> without the attesters that advertise less than <paramref name="limits"/>, which would
    /// refuse a batch sized to them; one that did not answer is still asked.
    /// </summary>
    /// <param name="answers">By attester, in the order of <paramref name="registration"/>'s keys.</param>
    internal static QuorumRegistration Asked(QuorumRegistration registration, IReadOnlyList<(Address ProofSystem, CapabilitiesResponse? Capabilities)> answers,
        SessionLimits limits, ILogger logger)
    {
        ValueHash256[] keys = [.. registration.VerificationKeys];
        for (int i = 0; i < keys.Length; i++)
        {
            if (keys[i] == default || answers[i].Capabilities is not { } c || (c.MaxWindowBlocks >= limits.Blocks && c.MaxRequestBytes >= limits.RequestBytes
                && c.MaxRequestWitnessItems >= limits.WitnessItems && c.MaxMessageBytes >= limits.MessageBytes)) continue;
            keys[i] = default;
            if (logger.IsDebug) logger.Debug($"Attester {answers[i].ProofSystem} takes less than the batch's limits; it is not asked.");
        }

        return registration with { VerificationKeys = keys };
    }

    /// <summary>
    /// The tightest limits of the <paramref name="threshold"/> attesters in <paramref name="answers"/> taking the most bytes,
    /// of those that take at least a Sync interval, or of all of them when there are no more.
    /// </summary>
    /// <remarks>A batch needs only a quorum, so an attester beyond it that takes less does not shrink the batch for the others.</remarks>
    internal static SessionLimits Tightest(IEnumerable<(Address ProofSystem, CapabilitiesResponse? Capabilities)> answers, int threshold, ulong syncInterval,
        ILogger logger)
    {
        List<CapabilitiesResponse> usable = [];
        foreach ((Address proofSystem, CapabilitiesResponse? c) in answers)
        {
            if (c is null) continue;
            if (c.MaxWindowBlocks < syncInterval)
            {
                if (logger.IsWarn) logger.Warn($"Attester {proofSystem} takes {c.MaxWindowBlocks} blocks, fewer than a Sync interval; its limits are left out.");
                continue;
            }

            usable.Add(c);
        }

        usable.Sort(static (a, b) => (b.MaxRequestBytes, b.MaxMessageBytes, b.MaxRequestWitnessItems, b.MaxWindowBlocks)
            .CompareTo((a.MaxRequestBytes, a.MaxMessageBytes, a.MaxRequestWitnessItems, a.MaxWindowBlocks)));
        SessionLimits limits = None;
        for (int i = 0; i < Math.Min(usable.Count, Math.Max(threshold, 1)); i++)
        {
            CapabilitiesResponse c = usable[i];
            limits = new(Math.Min(limits.Blocks, c.MaxWindowBlocks), Math.Min(limits.RequestBytes, c.MaxRequestBytes),
                Math.Min(limits.WitnessItems, c.MaxRequestWitnessItems), Math.Min(limits.MessageBytes, c.MaxMessageBytes));
        }

        return limits;
    }

    private static async Task<CapabilitiesResponse?> Read(StreamingAttester attester, ILogger logger, CancellationToken timeout, CancellationToken token)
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
