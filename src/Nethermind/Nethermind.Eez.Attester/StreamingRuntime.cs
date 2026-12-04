// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Prove.V2;
using Nethermind.Logging;

namespace Nethermind.Eez.Attester;

internal sealed class StreamingRuntime : IDisposable
{
    private readonly StreamingBlockExecutor _executor;
    private readonly Func<SessionOperation, CancellationToken, Task<Proof>> _finalize;
    private readonly ulong _rollupId;
    private readonly AttesterOptions _options;
    internal StreamingTransportLimits TransportLimits { get; }
    internal StreamingIdentity Identity { get; }
    internal StreamingSessionRegistry Registry { get; }
    internal StreamingCapabilities Capabilities { get; }

    private StreamingRuntime(AttesterOptions options, StreamingIdentity identity, StreamingSessionRegistry registry,
        StreamingProfile.Binding binding, StreamingTransportLimits transportLimits, ulong rollupId)
    {
        _options = options;
        Identity = identity;
        Registry = registry;
        _executor = binding.Executor;
        _finalize = binding.Finalize;
        Capabilities = binding.Capabilities;
        TransportLimits = transportLimits;
        _rollupId = rollupId;
    }

    internal static StreamingRuntime Load(AttesterOptions options, ISpecProvider specs, AttestationPipeline pipeline,
        EezAttestationSigner signer, ILogManager logs, EezChainRules rules, NativeGenesisSnapshot? genesis = null)
    {
        StreamingProfile profile = StreamingProfile.Select(rules);
        StreamingProfile.Binding binding = profile.Bind(new StreamingProfile.Inputs(options, specs, pipeline, signer, logs, rules, genesis));
        StreamingIdentity identity = StreamingIdentity.Load(options.TlsDirectory, options.ListenAddress, profile.RequiresTlsOffLoopback,
            logs.GetClassLogger<StreamingRuntime>());
        StreamingSessionRegistry registry = new(profile.MaxSessions, options.Limits, profile.Protocol, binding.Native);
        StreamingTransportLimits transport = new(profile.MaxStreams, options.Limits.MaxMessageBytes, options.StreamIdleTimeout,
            TimeSpan.FromSeconds(30), options.RequestTimeout);
        return new StreamingRuntime(options, identity, registry, binding, transport, pipeline.Context.RollupId);
    }

    internal StreamingTransport CreateTransport(BackendAdmission admission, ILogger<StreamingTransport> logger) =>
        new(Registry, admission, _executor, TransportLimits, _rollupId, logger, finalize: _finalize);

    internal void ConfigureListener(IWebHostBuilder host) => host.ConfigureKestrel(kestrel =>
    {
        kestrel.Limits.Http2.MaxStreamsPerConnection = 32;
        kestrel.Listen(_options.ListenAddress, listen =>
        {
            listen.Protocols = HttpProtocols.Http2;
            if (Identity.Certificate is not { } certificate) return;
            listen.UseHttps(tls =>
            {
                tls.ServerCertificate = certificate;
                tls.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                tls.ClientCertificateValidation = (client, chain, _) => Identity.IsChainTrusted(client, chain, DateTimeOffset.UtcNow);
                tls.HandshakeTimeout = TimeSpan.FromSeconds(10);
            });
        });
    });

    public void Dispose()
    {
        Registry.Dispose();
        Identity.Dispose();
    }
}
