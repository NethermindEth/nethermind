// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.CommandLine;
using System.IO;
using System.Threading.Tasks;
using Grpc.AspNetCore.Server.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nethermind.Core;
using Nethermind.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Logging;

namespace Nethermind.Eez.Attester;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        RootCommand root = [with("EEZ attester: re-executes settlement windows streamed by a composer and signs their public inputs hash")];
        AttesterCommandLine.AddTo(root);
        root.SetAction(async (result, cancellation) =>
        {
            string chainConfig = AttesterCommandLine.Required(result, AttesterCommandLine.ChainConfig);
            (ISpecProvider specs, EezChainRules rules) = ChainConfigLoader.LoadProfile(chainConfig);
            if (AttesterCommandLine.Boolean(result, AttesterCommandLine.Rollup0NativeSystemTransactions))
                rules = rules.WithRollup0NativeTransactions();
            await Serve(AttesterCommandLine.Parse(result, rules), specs, rules);
        });

        Command import = new("keystore-import", "Encrypts a raw private key read from standard input into the keystore");
        import.Options.Add(AttesterCommandLine.KeyStoreDirectory);
        import.Options.Add(AttesterCommandLine.PasswordFile);
        import.SetAction(result =>
        {
            Address address = AttestationKeyStore.Import(AttesterCommandLine.Required(result, AttesterCommandLine.KeyStoreDirectory),
                AttesterCommandLine.Required(result, AttesterCommandLine.PasswordFile), Console.In.ReadToEnd(), SimpleConsoleLogManager.Instance);
            Console.WriteLine(address);
        });
        root.Subcommands.Add(import);

        try
        {
            return await root.Parse(args).InvokeAsync();
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or IOException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    internal static WebApplication Build(WebApplicationBuilder builder, AttesterOptions options, StreamingRuntime streaming)
    {
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = options.RequestTimeout + TimeSpan.FromMinutes(1));
        streaming.ConfigureListener(builder.WebHost);
        builder.Services.AddGrpc(grpc =>
        {
            grpc.MaxReceiveMessageSize = streaming.TransportLimits.MaxMessageBytes;
            grpc.MaxSendMessageSize = 1024;
        });
        builder.Services.AddSingleton<BackendAdmission>();
        builder.Services.AddSingleton(streaming.Identity);
        builder.Services.AddSingleton(streaming.Capabilities);
        builder.Services.AddSingleton(services => streaming.CreateTransport(services.GetRequiredService<BackendAdmission>(),
            services.GetRequiredService<ILogger<StreamingTransport>>()));
        builder.Services.AddSingleton<StreamingProverService>();
        builder.Services.AddSingleton<IServiceMethodProvider<StreamingProverService>, StreamingServiceMethods>();

        WebApplication app = builder.Build();
        app.MapGrpcService<StreamingProverService>();
        return app;
    }

    private static async Task Serve(AttesterOptions options, ISpecProvider specProvider, EezChainRules rules)
    {
        ILogManager logManager = SimpleConsoleLogManager.Instance;
        PrivateKey key = AttestationKeyStore.Unlock(options.KeyStoreDirectory, options.PasswordFile, options.AttesterAddress, logManager);
        if (options.SkipConsensusLayerCalls) rules = rules.WithoutConsensusLayerCalls();
        await InitializeExecution(rules);
        EezSettlementContext context = new(options.RollupId, specProvider.ChainId, options.ProofSystem, options.VerificationKey, options.BlockTimeSeconds, options.GasLimit);

        EezAttestationSigner signer = new(key);
        AttestationPipeline pipeline = new(specProvider, context, logManager, rules);
        using StreamingRuntime streaming = StreamingRuntime.Load(options, specProvider, pipeline, signer, logManager, rules);
        WebApplication app = Build(WebApplication.CreateSlimBuilder(), options, streaming);

        app.Services.GetRequiredService<ILogger<StreamingProverService>>().LogInformation(
            "serving ProveStream on {Address}: rollup {RollupId}, L2 chain {ChainId}, attester {Attester}",
            options.ListenAddress, options.RollupId, specProvider.ChainId, key.Address);
        BackendAdmission admission = app.Services.GetRequiredService<BackendAdmission>();
        try { await app.StartAsync(); await app.WaitForShutdownAsync(); }
        finally { await StopAndDrain(app, admission); }
    }

    internal static async Task InitializeExecution(EezChainRules rules)
    {
        if (rules.IsRollupX) await KzgPolynomialCommitments.InitializeAsync();
    }

    internal static async Task StopAndDrain(WebApplication app, BackendAdmission admission)
    {
        try
        {
            try { await app.StopAsync(); }
            finally { await app.DisposeAsync(); }
        }
        finally { await admission.WaitUntilIdle(); }
    }
}
