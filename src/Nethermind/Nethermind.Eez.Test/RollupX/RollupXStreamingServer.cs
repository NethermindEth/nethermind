// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Nethermind.Consensus.Stateless;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Nethermind.Core.Test.Encoding;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Crypto;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Eez.Prove.V2;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using Block = Nethermind.Core.Block;

namespace Nethermind.Eez.Test.RollupX;

internal sealed class RollupXStreamingServer : IAsyncDisposable
{
    private readonly PrivateKey _key = new("8b3a350cf5c34c9194ca85829a2df0ec3153be0318b5e2d3348e872092edffba");
    private readonly TempPath _directory = TempPath.GetTempDirectory();
    private readonly TestTls _tls = new();
    private StreamingRuntime? _runtime;
    private WebApplication? _app;
    private bool _nativeDecoder;
    internal ByteString ExpectedValidationIdentity { get; private set; } = ByteString.Empty;
    private Uri _address = null!;
    internal BackendAdmission Admission { get; private set; } = null!;

    internal static async Task<RollupXStreamingServer> Start(string directory, JsonElement scenario)
    {
        RollupXStreamingServer server = new();
        try { await server.StartCore(directory, scenario); return server; }
        catch { await server.DisposeAsync(); throw; }
    }

    private async Task StartCore(string directory, JsonElement scenario)
    {
        string fixture = scenario.GetProperty("fixture").GetString()!;
        using JsonDocument genesis = RollupXRecordedExecutionTests.ReadSelected(directory, fixture + ".genesis.json");
        using JsonDocument l1Genesis = RollupXRecordedExecutionTests.ReadSelected(directory, fixture + ".l1-genesis.json");
        using JsonDocument identity = RollupXRecordedExecutionTests.ReadSelected(directory, fixture + ".identity.json");
        PrivateKey key = _key;
        Assert.That(key.Address, Is.EqualTo(new Address(scenario.GetProperty("oracle").GetProperty("attester").GetString()!)),
            "precondition: the public fixture key matches the independently published signer");
        Directory.CreateDirectory(_directory.Path);
        string chainPath = Path.Combine(_directory.Path, "l2.json");
        string l1Path = Path.Combine(_directory.Path, "l1.json");
        File.WriteAllText(chainPath, genesis.RootElement.GetRawText());
        File.WriteAllText(l1Path, l1Genesis.RootElement.GetRawText());
        (ISpecProvider specs, EezChainRules rules) = ChainConfigLoader.LoadProfile(chainPath);
        EezSettlementContext context = new(identity.RootElement.GetProperty("rollup_id").GetUInt64(), specs.ChainId,
            new Address(identity.RootElement.GetProperty("proof_system").GetString()!),
            new ValueHash256(identity.RootElement.GetProperty("vkey").GetString()!), rules.Schedule!.BlockIntervalSeconds);
        _nativeDecoder = true;
        EezTxType.RegisterDecoders(rules, TxDecoder.Instance);
        await Program.InitializeExecution(rules);
        NativeGenesisSnapshot nativeGenesis = NativeGenesisSnapshot.Load(File.ReadAllBytes(chainPath), rules.NativeFormat);
        NativeL1Rules nativeL1 = NativeL1Rules.LoadEthereum(File.ReadAllBytes(l1Path));
        NativeOfflineProfile.Inputs network = nativeL1.Profile(nativeGenesis);
        Address registry = new(identity.RootElement.GetProperty("registry_address").GetString()!);
        Address manager = new(identity.RootElement.GetProperty("rollup_manager_address").GetString()!);
        byte[] preimage = RlpTestHelper.EncodeSequence(
            Rlp.Encode("eez.validation-identity"u8), Rlp.Encode(network.ValidationVersion == 7 ? 9UL : network.ValidationVersion), Rlp.Encode(context.RollupId), Rlp.Encode(specs.ChainId),
            Rlp.Encode(new Address(identity.RootElement.GetProperty("l2_system_address").GetString()!).Bytes),
            Rlp.Encode(EezConstants.RollupXEezl2Address.Bytes), Rlp.Encode(nativeGenesis.SourceDigest.Bytes),
            Rlp.Encode(NativeOfflineProfile.Compute(in network, nativeL1.RuleTimes).Bytes),
            Rlp.Encode(registry.Bytes), Rlp.Encode(manager.Bytes));
        ExpectedValidationIdentity = ByteString.CopyFrom(Keccak.Compute(preimage).Bytes);
        JsonElement profile = scenario.GetProperty("server_profile");
        WindowLimits limits = new(profile.GetProperty("max_window_blocks").GetInt32(), profile.GetProperty("max_window_bytes").GetInt64(),
            profile.GetProperty("max_window_witness_items").GetInt64());
        AttesterOptions options = new(new IPEndPoint(IPAddress.Loopback, 0), chainPath, context.RollupId, context.VerificationKey,
            key.Address, context.ProofSystem, "", "", rules.Schedule.BlockIntervalSeconds, context.GasLimit, limits,
            TimeSpan.FromSeconds(profile.GetProperty("stream_idle_timeout_secs").GetInt32()),
            TimeSpan.FromSeconds(profile.GetProperty("request_timeout_secs").GetInt32()), _tls.DirectoryPath)
        {
            L1ChainConfigPath = l1Path,
            Registry = registry,
            Manager = manager,
        };
        EezAttestationSigner signer = new(key);
        AttestationPipeline pipeline = new(specs, context, LimboLogs.Instance, rules);
        _runtime = StreamingRuntime.Load(options, specs, pipeline, signer, LimboLogs.Instance, rules);
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        _app = Program.Build(builder, options, _runtime);
        Admission = _app.Services.GetRequiredService<BackendAdmission>();
        await _app.StartAsync();
        _address = StreamingEndpointTests.EndpointServer.AddressOf(_app, "https");
    }

    internal GrpcChannel Channel()
    {
        HttpClientHandler handler = new();
        handler.ClientCertificates.Add(_tls.ClientA);
        string pin = TestTls.Fingerprint(_tls.Server);
        handler.ServerCertificateCustomValidationCallback = (_, peer, _, _) => peer is not null && TestTls.Fingerprint(peer) == pin;
        return GrpcChannel.ForAddress(_address, new GrpcChannelOptions { HttpClient = new HttpClient(handler), DisposeHttpClient = true });
    }

    public async ValueTask DisposeAsync()
    {
        try { if (_app is not null) await Program.StopAndDrain(_app, Admission); }
        finally
        {
            _runtime?.Dispose();
            if (_nativeDecoder)
            {
                TxDecoder.Instance.RegisterDecoder(new EezNativeSystemTxDecoder());
                TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
            }
            _tls.Dispose();
            _key.Dispose();
            _directory.Dispose();
        }
    }
}
