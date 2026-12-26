// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DotNetty.Buffers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.LightClient.Rpc;
using Nethermind.JsonRpc;
using NullLogManager = Nethermind.Logging.NullLogManager;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using NSubstitute;

namespace Nethermind.LightClient.Test;

public class HostTests
{
    private const string ChromeOrigin = "chrome-extension://nkbihfbeogaeaoehlefnkodbefgpgknn";
    private const string FirefoxOrigin = "moz-extension://12345678-1234-1234-1234-123456789abc";

    [Test]
    public void Data_directory_is_writable_without_changing_existing_files([Values] bool exists)
    {
        string root = Path.Combine(Path.GetTempPath(), $"light-client-directory-{Guid.NewGuid():N}");
        string directory = Path.Combine(root, "data");
        Directory.CreateDirectory(root);
        if (exists)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "existing"), "preserve");
        }
        try
        {
            bool prepared = LightClientHost.TryPrepareDataDirectory(directory, out string? error);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(prepared, Is.True, error);
                Assert.That(Directory.Exists(directory), Is.True);
                Assert.That(Directory.GetFiles(directory).Select(Path.GetFileName), Is.EquivalentTo(exists ? new[] { "existing" } : []));
                if (exists) Assert.That(File.ReadAllText(Path.Combine(directory, "existing")), Is.EqualTo("preserve"));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Test]
    public void Data_directory_reports_file_collision_with_permissions_guidance()
    {
        string file = Path.GetTempFileName();
        try
        {
            bool prepared = LightClientHost.TryPrepareDataDirectory(file, out string? error);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(prepared, Is.False);
                Assert.That(error, Does.Contain(file).And.Contain(Environment.UserName).And.Contain("permissions").And.Contain("1654"));
                Assert.That(File.Exists(file), Is.True);
            }
        }
        finally { File.Delete(file); }
    }

    [Test]
    public void Json_scratch_reservations_do_not_increase_the_committed_response_limit([Values(16, 256, 1024)] int limit)
    {
        using BoundedJsonBuffer buffer = new(limit, 6 * limit);
        buffer.GetSpan(6 * limit)[..limit].Fill(0x5a);
        buffer.Advance(limit);

        RpcException? exception = Assert.Throws<RpcException>(() => buffer.Advance(1));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.Code, Is.EqualTo(-32005));
            Assert.That(buffer.WrittenMemory.ToArray(), Has.Length.EqualTo(limit).And.All.EqualTo(0x5a));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Network_buffers_bound_idle_pools_without_limiting_message_size(CancellationToken token)
    {
        const string ChildProcess = "NETHERMIND_LIGHTCLIENT_BUFFER_TEST";
        if (Environment.GetEnvironmentVariable(ChildProcess) == "1")
        {
            LightClientHost.ConfigureNetworkBuffers();
            AssertNetworkBuffers();
            return;
        }

        ProcessStartInfo start = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(typeof(HostTests).Assembly.Location);
        start.ArgumentList.Add("--filter");
        start.ArgumentList.Add($"FullyQualifiedName~{nameof(Network_buffers_bound_idle_pools_without_limiting_message_size)}");
        start.Environment[ChildProcess] = "1";
        start.Environment["io.netty.allocator.maxOrder"] = "11";
        start.Environment["io.netty.allocator.numHeapArenas"] = "8";
        start.Environment["io.netty.allocator.numDirectArenas"] = "8";
        using Process child = Process.Start(start)!;
        Task<string> output = child.StandardOutput.ReadToEndAsync(token);
        Task<string> error = child.StandardError.ReadToEndAsync(token);
        try { await child.WaitForExitAsync(token); }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(CancellationToken.None);
        }
        Assert.That(child.ExitCode, Is.Zero, $"{await output}\n{await error}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertNetworkBuffers()
    {
        PooledByteBufferAllocator allocator = PooledByteBufferAllocator.Default;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(NethermindBuffers.Default, Is.SameAs(allocator));
            Assert.That(NethermindBuffers.RlpxAllocator, Is.SameAs(allocator));
            Assert.That(Environment.GetEnvironmentVariable("io.netty.allocator.pageSize"), Is.EqualTo("4096"));
            Assert.That(allocator.Metric.HeapArenas(), Has.Count.EqualTo(2));
            Assert.That(allocator.Metric.DirectArenas(), Has.Count.EqualTo(2));
            Assert.That(allocator.Metric.ChunkSize, Is.EqualTo(2 * 1024 * 1024));
        }

        long HugeAllocations() => allocator.Metric.HeapArenas().Sum(static arena => arena.NumActiveHugeAllocations)
            + allocator.Metric.DirectArenas().Sum(static arena => arena.NumActiveHugeAllocations);
        long hugeBefore = HugeAllocations();
        int[] lengths = [32, allocator.Metric.ChunkSize - 1, allocator.Metric.ChunkSize + 1, 16 * 1024 * 1024];
        IByteBuffer?[] buffers = new IByteBuffer[lengths.Length];
        try
        {
            for (int i = 0; i < lengths.Length; i++)
            {
                IByteBuffer buffer = allocator.Buffer(lengths[i], lengths[i]);
                buffers[i] = buffer;
                buffer.WriteZero(lengths[i]);
                buffer.SetInt(0, 0x534e4150 + i);
                buffer.SetByte(lengths[i] - 1, 0x80 + i);
            }
            using (Assert.EnterMultipleScope())
            {
                for (int i = 0; i < buffers.Length; i++)
                {
                    Assert.That(buffers[i]!.ReadableBytes, Is.EqualTo(lengths[i]));
                    Assert.That(buffers[i]!.GetInt(0), Is.EqualTo(0x534e4150 + i));
                    Assert.That(buffers[i]!.GetByte(lengths[i] - 1), Is.EqualTo(0x80 + i));
                }
                Assert.That(HugeAllocations(), Is.EqualTo(hugeBefore + 2));
            }
        }
        finally
        {
            foreach (IByteBuffer? buffer in buffers) buffer?.Release();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(buffers, Has.All.Property(nameof(IByteBuffer.ReferenceCount)).EqualTo(0));
            Assert.That(HugeAllocations(), Is.EqualTo(hugeBefore));
        }
    }

    [Test]
    public void P2p_ports_preserve_defaults()
    {
        IConfiguration configuration = new ConfigurationBuilder().Build();

        Assert.That(LightClientHost.ReadPorts(configuration), Is.EqualTo((9050, 9051, 30307)));
    }

    [Test]
    public void P2p_ports_accept_command_line_overrides([Values(0, 29051)] int quicPort)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddCommandLine([
            "--beacon-port", "29050", "--beacon-quic-port", quicPort.ToString(), "--execution-port", "30317",
        ]).Build();

        Assert.That(LightClientHost.ReadPorts(configuration), Is.EqualTo((29050, quicPort, 30317)));
    }

    [Test]
    public void P2p_ports_accept_valid_boundaries(
        [Values("beacon-port", "beacon-quic-port", "execution-port")] string option, [Values(1, 65535)] int port)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddCommandLine([$"--{option}", port.ToString()]).Build();

        (int beacon, int quic, int execution) = LightClientHost.ReadPorts(configuration);

        Assert.That(option switch { "beacon-port" => beacon, "beacon-quic-port" => quic, _ => execution }, Is.EqualTo(port));
    }

    [Test]
    public void P2p_ports_reject_out_of_range_values(
        [Values("beacon-port", "beacon-quic-port", "execution-port")] string option, [Values(-1, 65536)] int port)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddCommandLine([$"--{option}", port.ToString()]).Build();

        Assert.That(() => LightClientHost.ReadPorts(configuration), Throws.TypeOf<ArgumentOutOfRangeException>()
            .With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo(option));
    }

    [Test]
    public void P2p_ports_reject_zero_tcp_ports([Values("beacon-port", "execution-port")] string option)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddCommandLine([$"--{option}", "0"]).Build();

        Assert.That(() => LightClientHost.ReadPorts(configuration), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Checkpoint_client_uses_the_default_or_configured_timeout([Values(null, 1, 3600)] int? seconds)
    {
        IConfigurationBuilder builder = new ConfigurationBuilder();
        if (seconds is not null) builder.AddCommandLine(["--checkpoint-timeout", seconds.Value.ToString()]);

        using HttpClient client = LightClientHost.CreateCheckpointClient(LightClientHost.ReadCheckpointTimeout(builder.Build()));
        Assert.That(client.Timeout, Is.EqualTo(TimeSpan.FromSeconds(seconds ?? 10)));
    }

    [Test]
    public void Checkpoint_timeout_rejects_out_of_range_values([Values(0, 3601)] int seconds)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddCommandLine(["--checkpoint-timeout", seconds.ToString()]).Build();

        Assert.That(() => LightClientHost.ReadCheckpointTimeout(configuration), Throws.TypeOf<ArgumentOutOfRangeException>()
            .With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo("checkpoint-timeout"));
    }

    [TestCase("beacon-port", "30307")]
    [TestCase("beacon-quic-port", "9050")]
    [TestCase("beacon-quic-port", "30307")]
    public void P2p_ports_reject_overlapping_listeners(string option, string port)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddCommandLine([$"--{option}", port]).Build();

        Assert.That(() => LightClientHost.ReadPorts(configuration), Throws.TypeOf<ArgumentException>());
    }

    [Test]
    public void P2p_ports_reject_non_integer_values([Values("beacon-port", "beacon-quic-port", "execution-port")] string option)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddCommandLine([$"--{option}", "not-a-port"]).Build();

        Assert.That(() => LightClientHost.ReadPorts(configuration), Throws.TypeOf<InvalidOperationException>());
    }

    [Test]
    public void Gloas_checkpoint_does_not_initialize_rpc_before_the_execution_header_is_authenticated()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type program = typeof(LightClientHost).Assembly.EntryPoint!.DeclaringType!;
        (Type Type, MethodInfo Method) initializer = program.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .SelectMany(type => type.GetMethods(flags).Where(method => method.Name.Contains("g__InitializeRpc", StringComparison.Ordinal)),
                (type, method) => (type, method)).Single();
        object closure = Activator.CreateInstance(initializer.Type, nonPublic: true)!;
        Nethermind.BeaconChain.Types.LightClientHeader header = ConsensusTests.Bootstrap(32, 1).Header!;
        header.ExecutionBlockHash = header.Execution!.BlockHash;
        header.Execution = null;
        header.IsGloas = true;
        Consensus.ConsensusPublisher publisher = new(() => header, () => header,
            static (_, _) => throw new AssertionException("Execution resolution has not started."),
            static (_, _) => throw new AssertionException("No execution head has been authenticated."), TimeProvider.System);
        initializer.Type.GetFields(flags).Single(field => field.FieldType == typeof(Consensus.ConsensusPublisher)).SetValue(closure, publisher);

        Assert.That(() => initializer.Method.Invoke(closure, null), Throws.Nothing);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(publisher.Heads.Finalized, Is.Null);
            Assert.That(initializer.Type.GetField("rpcInitialized", flags)!.GetValue(closure), Is.False);
        }
    }

    [Test]
    public void Program_interrupt_callback_cancels_startup_and_tolerates_late_dispatch([Values] bool disposed)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type program = typeof(LightClientHost).Assembly.EntryPoint!.DeclaringType!;
        (Type Type, MethodInfo Method) handler = program.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .SelectMany(type => type.GetMethods(flags).Where(method => method.ReturnType == typeof(void)
                && method.GetParameters() is [{ ParameterType: var parameter }] && parameter == typeof(PosixSignalContext)
                && type.GetFields(flags).Any(field => field.FieldType == typeof(CancellationTokenSource))),
                (type, method) => (type, method)).Single();
        object closure = Activator.CreateInstance(handler.Type, nonPublic: true)!;
        using CancellationTokenSource shutdown = new();
        handler.Type.GetFields(flags).Single(field => field.FieldType == typeof(CancellationTokenSource)).SetValue(closure, shutdown);
        PosixSignalContext context = (PosixSignalContext)typeof(PosixSignalContext)
            .GetConstructor(flags, binder: null, [typeof(PosixSignal)], modifiers: null)!.Invoke([PosixSignal.SIGINT]);
        if (disposed) shutdown.Dispose();

        Assert.That(() => handler.Method.Invoke(closure, [context]), Throws.Nothing);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Cancel, Is.True);
            Assert.That(shutdown.IsCancellationRequested, Is.EqualTo(!disposed));
        }
    }

    [TestCase("Nethermind.Core.KeccakCache.Compact", JsonValueKind.True)]
    [TestCase("System.GC.Server", JsonValueKind.False)]
    public void Runtime_config_sets_light_client_defaults(string setting, JsonValueKind expected)
    {
        string application = Path.GetDirectoryName(typeof(LightClientHost).Assembly.Location)!;
        using FileStream file = File.OpenRead(Path.Combine(application, "Nethermind.LightClient.runtimeconfig.json"));
        using JsonDocument config = JsonDocument.Parse(file);
        JsonElement settings = config.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");

        settings.TryGetProperty(setting, out JsonElement value);
        Assert.That(value.ValueKind, Is.EqualTo(expected), setting);
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(45_000)]
    public async Task Wildcard_listener_checks_hosts_and_console_signal_cancels_checkpoint_fetch(CancellationToken token)
    {
        string directory = Path.Combine(TestContext.CurrentContext.WorkDirectory,
            "NethermindLightClientShutdownTests", Guid.NewGuid().ToString("N"));
        using TcpListener provider = new(IPAddress.Loopback, 0);
        provider.Start();
        int port = ((IPEndPoint)provider.LocalEndpoint).Port;
        string assembly = typeof(LightClientHost).Assembly.Location;
        string application = Path.GetDirectoryName(assembly)!;
        ProcessStartInfo start = new("dotnet") { RedirectStandardOutput = true };
        if (OperatingSystem.IsWindows()) start.CreateNewProcessGroup = true;
        foreach (string argument in new[]
        {
            "exec", "--runtimeconfig", Path.Combine(application, "Nethermind.LightClient.runtimeconfig.json"),
            "--depsfile", Path.Combine(application, "Nethermind.LightClient.deps.json"), assembly,
            "--checkpoint-url", $"https://127.0.0.1:{port}", "--checkpoint-timeout", "60",
            "--urls", "http://0.0.0.0:0", "--data-dir", directory,
        }) start.ArgumentList.Add(argument);
        using Process interrupter = await StartInterruptSenderAsync(token);
        using Process client = Process.Start(start)!;
        try
        {
            const string Listening = "Light-client RPC and status listening at ";
            Uri? address = null;
            while (await client.StandardOutput.ReadLineAsync(token) is { } line)
            {
                int prefix = line.IndexOf(Listening, StringComparison.Ordinal);
                if (prefix >= 0 && Uri.TryCreate(line[(prefix + Listening.Length)..].Trim(), UriKind.Absolute, out address)) break;
            }
            Assert.That(address, Is.Not.Null, "The child must report its actual bound address.");
            Uri rpcUrl = new UriBuilder(address!) { Host = IPAddress.Loopback.ToString() }.Uri;
            using TcpClient connection = await provider.AcceptTcpClientAsync(token);
            using HttpClient rpc = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = rpcUrl };
            using JsonDocument progress = JsonDocument.Parse(await rpc.GetStringAsync("status", token));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(progress.RootElement.GetProperty("startupStage").GetString(), Is.EqualTo("checkpoint"));
                Assert.That(progress.RootElement.GetProperty("rpcInitialized").GetBoolean(), Is.False);
                Assert.That(progress.RootElement.GetProperty("latest").ValueKind, Is.EqualTo(JsonValueKind.Null));
            }
            using HttpResponseMessage versionResponse = await rpc.PostAsync("", new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"web3_clientVersion"}""", Encoding.UTF8, "application/json"), token);
            using JsonDocument version = JsonDocument.Parse(await versionResponse.Content.ReadAsStringAsync(token));
            Assert.That(version.RootElement.GetProperty("result").GetString(), Does.StartWith("Nethermind-LC/v"),
                "The client id, which peers also receive, must not read as the full node's.");
            using HttpRequestMessage statusRequest = new(HttpMethod.Get, "status");
            statusRequest.Headers.Host = "unconfigured.example";
            using HttpResponseMessage statusResponse = await rpc.SendAsync(statusRequest, token);
            using HttpRequestMessage websocketRequest = new(HttpMethod.Get, "ws");
            websocketRequest.Headers.Host = statusRequest.Headers.Host;
            using HttpResponseMessage websocketResponse = await rpc.SendAsync(websocketRequest, token);
            using HttpRequestMessage rpcRequest = new(HttpMethod.Post, "")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"eth_chainId"}""", Encoding.UTF8, "application/json"),
            };
            rpcRequest.Headers.Host = statusRequest.Headers.Host;
            rpcRequest.Headers.Add("Origin", "http://unconfigured.example");
            using HttpResponseMessage rpcResponse = await rpc.SendAsync(rpcRequest, token);
            using CancellationTokenSource shutdownDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            shutdownDeadline.CancelAfter(TimeSpan.FromSeconds(15));
            await SendInterruptAsync(interrupter, client.Id, shutdownDeadline.Token);
            try { await client.WaitForExitAsync(shutdownDeadline.Token); }
            catch (OperationCanceledException) when (shutdownDeadline.IsCancellationRequested)
            {
                Assert.Fail($"Console shutdown did not complete for child {client.Id}; exited={client.HasExited}, RPC={rpcUrl}.");
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(client.ExitCode, Is.Zero, "The console signal during checkpoint selection must unwind normally.");
                Assert.That(statusResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "Status Host");
                Assert.That(websocketResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "WebSocket Host");
                Assert.That(rpcResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "JSON-RPC Host");
            }
        }
        finally
        {
            if (!client.HasExited) client.Kill(entireProcessTree: true);
            await client.WaitForExitAsync(CancellationToken.None);
            if (!interrupter.HasExited) interrupter.Kill(entireProcessTree: true);
            await interrupter.WaitForExitAsync(CancellationToken.None);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Malformed_envelope_strings_return_invalid_request_without_aborting_a_batch(
        [Values("jsonrpc", "method", "id")] string field, [Values] bool invalidUtf8, [Values] bool batch)
    {
        string request = field switch
        {
            "jsonrpc" => "{\"jsonrpc\":\"INVALID\",\"method\":\"eth_chainId\",\"id\":1}",
            "id" => "{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\",\"id\":\"INVALID\"}",
            _ => "{\"jsonrpc\":\"2.0\",\"method\":\"INVALID\",\"id\":1}",
        };
        string[] parts = request.Split("INVALID");
        byte[] invalid = invalidUtf8 ? [0xff] : Encoding.UTF8.GetBytes("\\ud800");
        byte[] payload = [.. Encoding.UTF8.GetBytes(parts[0]), .. invalid, .. Encoding.UTF8.GetBytes(parts[1])];
        if (batch)
            payload = [.. Encoding.UTF8.GetBytes("[{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"eth_chainId\"},"),
                .. payload, (byte)']'];
        int invoked = 0;

        (int status, JsonElement response) = await InvokeHttpAsync(payload, (_, _, _) =>
        {
            invoked++;
            return Task.FromResult<object>("0x1");
        });

        JsonElement error = batch ? response[1] : response;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(error.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32600));
            Assert.That(error.GetProperty("id").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(invoked, Is.EqualTo(batch ? 1 : 0));
            if (batch) Assert.That(response[0].GetProperty("result").GetString(), Is.EqualTo("0x1"));
        }
    }

    [Test]
    public async Task Malformed_large_method_strings_are_rejected_before_invocation([Values("\\ud800", "\\ud800A")] string method)
    {
        byte[] payload = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"eth_" + method
            + "\",\"params\":[\"" + new string('a', 65_536) + "\"]}");
        int calls = 0;

        (int status, _) = await InvokeHttpAsync(payload, (_, _, _) =>
        {
            calls++;
            return Task.FromResult<object>(true);
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status, Is.EqualTo(StatusCodes.Status413PayloadTooLarge));
            Assert.That(calls, Is.Zero);
        }
    }

    [Test]
    public async Task Malformed_parameter_strings_are_invalid_parameters_without_peer_warnings(
        [Values("eth_getBalance", "address", "topics")] string parameter, [Values] bool invalidUtf8)
    {
        string method = parameter == "eth_getBalance" ? parameter : "eth_getLogs";
        string parameters = parameter switch
        {
            "eth_getBalance" => "[\"INVALID\",\"latest\"]",
            "address" => "[{\"address\":\"INVALID\"}]",
            _ => "[{\"topics\":[\"INVALID\"]}]",
        };
        string[] parts = ("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"" + method + "\",\"params\":" + parameters + "}").Split("INVALID");
        byte[] invalid = invalidUtf8 ? [0xff] : Encoding.UTF8.GetBytes("\\ud800");
        byte[] payload = [.. Encoding.UTF8.GetBytes(parts[0]), .. invalid, .. Encoding.UTF8.GetBytes(parts[1])];
        using RpcBackend rpc = new(null!, () => throw new AssertionException("Parameters must be checked before fetching a head."), 1,
            specProvider: MainnetSpecProvider.Instance, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        ILogger logger = Substitute.For<ILogger>();

        (int status, JsonElement response) = await InvokeHttpAsync(payload, rpc.InvokeAsync, logger);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(response.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32602));
            Assert.That(logger.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(ILogger.Log)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning), Is.False);
        }
    }

    [Test]
    public async Task Authenticated_data_unavailability_is_a_quiet_retryable_rpc_error()
    {
        ILogger logger = Substitute.For<ILogger>();
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = 1, method = "eth_getBalance" });

        (int status, JsonElement response) = await InvokeHttpAsync(payload,
            static (_, _, _) => Task.FromException<object>(new ExecutionDataUnavailableException("The pinned root is not retained.")), logger);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(response.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32001));
            Assert.That(logger.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(ILogger.Log)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning), Is.False);
        }
    }

    [Test]
    public async Task A_large_successful_batch_keeps_a_bounded_error_tail()
    {
        object[] requests = [new { jsonrpc = "2.0", id = 1, method = "eth_chainId" },
            new { jsonrpc = "2.0", id = 2, method = "eth_chainId" }, .. Enumerable.Repeat<object>(0, 10_000)];
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(requests);
        JsonElement result = JsonSerializer.SerializeToElement(Enumerable.Repeat(new string('x', 4096), 1977).ToArray());
        int calls = 0;

        (int status, JsonElement response) = await InvokeHttpAsync(payload, (_, _, _) =>
        {
            calls++;
            return Task.FromResult<object>(result);
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(response[0].GetProperty("result").GetArrayLength(), Is.EqualTo(1977));
            Assert.That(response[1].GetProperty("result").GetArrayLength(), Is.EqualTo(1977));
            Assert.That(response.GetArrayLength(), Is.LessThan(requests.Length));
            Assert.That(response[response.GetArrayLength() - 1].GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32005));
            Assert.That(Encoding.UTF8.GetByteCount(response.GetRawText()), Is.LessThanOrEqualTo(RpcTestDriver.BatchResponseLimit));
        }
    }

    [Test]
    public async Task Large_single_call_and_submission_requests_reach_their_handler(
        [Values("eth_call", "eth_estimateGas", "eth_sendRawTransaction")] string method)
    {
        string data = "0x" + new string('0', 49_152 * 2);
        object[] parameters = method == "eth_sendRawTransaction" ? [data] : [new { data }];
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = 1, method, @params = parameters });
        int calls = 0;

        (int status, JsonElement response) = await InvokeHttpAsync(payload, (requested, _, _) =>
        {
            Assert.That(requested, Is.EqualTo(method));
            calls++;
            return Task.FromResult<object>("0x1");
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(response.GetProperty("result").GetString(), Is.EqualTo("0x1"));
            Assert.That(calls, Is.EqualTo(1));
        }
    }

    [TestCase("wallet", StatusCodes.Status200OK)]
    [TestCase("ordinary", StatusCodes.Status413PayloadTooLarge)]
    [TestCase("submission", StatusCodes.Status413PayloadTooLarge)]
    [TestCase("limit", StatusCodes.Status200OK)]
    [TestCase("boundary", StatusCodes.Status200OK)]
    [TestCase("oversized_tail", StatusCodes.Status413PayloadTooLarge)]
    public async Task Large_http_batches_admit_evm_calls_within_the_ordinary_body_budget(string batch, int expectedStatus)
    {
        string callData = "0x" + new string('0', 42_000);
        string oversizedData = "0x" + new string('0', RpcTestDriver.StandardRequestBodySize);
        object call = new { jsonrpc = "2.0", id = 1, method = "eth_call", @params = new[] { new { data = callData } } };
        object estimate = new { jsonrpc = "2.0", id = 2, method = "eth_estimateGas", @params = new[] { new { data = callData } } };
        object oversizedCall = new { jsonrpc = "2.0", id = 3, method = "eth_call", @params = new[] { new { data = oversizedData } } };
        IEnumerable<object> notifications = Enumerable.Repeat<object>(new { jsonrpc = "2.0", method = "eth_chainId" },
            RpcTestDriver.MaxBatchEnvelopes - 2);
        object[] requests = batch switch
        {
            "wallet" => [call, estimate, new { jsonrpc = "2.0", id = 3, method = "eth_chainId" }],
            "ordinary" => [call, new { jsonrpc = "2.0", id = 2, method = "eth_chainId", @params = new[] { oversizedData } }],
            "submission" => [call, new { jsonrpc = "2.0", id = 2, method = "eth_sendRawTransaction", @params = new[] { oversizedData } }],
            "limit" => [call, estimate, .. notifications],
            "boundary" => [call, estimate, .. notifications.Skip(1), oversizedCall],
            _ => [call, estimate, .. notifications, oversizedCall],
        };
        List<string> methods = [];

        (int status, JsonElement response) = await InvokeHttpAsync(JsonSerializer.SerializeToUtf8Bytes(requests),
            (method, _, _) =>
            {
                methods.Add(method);
                return Task.FromResult<object>("0x1");
            });

        Assert.That(status, Is.EqualTo(expectedStatus));
        if (expectedStatus == StatusCodes.Status200OK)
        {
            bool atExecutionLimit = batch is "limit" or "boundary";
            Assert.That(response.ValueKind, Is.EqualTo(JsonValueKind.Array));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(methods, Is.EqualTo(new[] { "eth_call", "eth_estimateGas" }
                    .Concat(Enumerable.Repeat("eth_chainId", atExecutionLimit ? RpcTestDriver.MaxBatchCount - 2 : 1))));
                Assert.That(response.EnumerateArray().Select(item => item.GetProperty("id").GetInt32()),
                    Is.EqualTo(batch == "limit" ? new[] { 1, 2 } : new[] { 1, 2, 3 }));
            }

            if (batch == "boundary")
            {
                JsonElement error = response[2].GetProperty("error");
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.LimitExceeded));
                    Assert.That(error.GetProperty("message").GetString(),
                        Does.StartWith($"A batch may execute at most {RpcTestDriver.MaxBatchCount} requests"));
                }
            }
        }
        else
        {
            Assert.That(methods, Is.Empty);
        }
    }

    [Test]
    public async Task Http_batches_above_the_envelope_cap_keep_their_limit_response([Values] bool large)
    {
        string data = "0x" + new string('0', large ? RpcTestDriver.StandardRequestBodySize : 2);
        int envelopeLimit = RpcTestDriver.MaxBatchEnvelopes;
        object[] requests =
        [
            new { jsonrpc = "2.0", id = 0, method = "eth_call", @params = new[] { new { data } } },
            .. Enumerable.Range(1, envelopeLimit + 1).Select(id => new { jsonrpc = "2.0", id, method = "eth_chainId" }),
        ];
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(requests);
        Assert.That(payload.Length > RpcTestDriver.StandardRequestBodySize, Is.EqualTo(large));
        int calls = 0;

        (int status, JsonElement response) = await InvokeHttpAsync(payload, (_, _, _) =>
        {
            calls++;
            return Task.FromResult<object>("0x1");
        });

        Assert.That(status, Is.EqualTo(StatusCodes.Status200OK));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.EqualTo(RpcTestDriver.MaxBatchCount));
            Assert.That(response.EnumerateArray().Select(item => item.GetProperty("id").GetInt32()),
                Is.EqualTo(Enumerable.Range(0, envelopeLimit + 1)));
            JsonElement error = response[envelopeLimit].GetProperty("error");
            Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.LimitExceeded));
            Assert.That(error.GetProperty("message").GetString(), Does.StartWith($"Batch exceeds {envelopeLimit} envelopes"));
        }
    }

    [Test]
    public async Task Batch_items_above_the_execution_cap_keep_their_response_ids([Values(33, 100)] int count)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(Enumerable.Range(0, count)
            .Select(id => new { jsonrpc = "2.0", id, method = "eth_chainId" }));
        int calls = 0;

        (int status, JsonElement response) = await InvokeHttpAsync(payload, (_, _, _) =>
        {
            calls++;
            return Task.FromResult<object>("0x1");
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(calls, Is.EqualTo(RpcTestDriver.MaxBatchCount));
            Assert.That(response.GetArrayLength(), Is.EqualTo(count));
            for (int i = 0; i < count; i++)
            {
                Assert.That(response[i].GetProperty("id").GetInt32(), Is.EqualTo(i));
                if (i < RpcTestDriver.MaxBatchCount) Assert.That(response[i].GetProperty("result").GetString(), Is.EqualTo("0x1"));
                else Assert.That(response[i].GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32005));
            }
        }
    }

    [Test]
    public async Task Large_scalar_batches_have_bounded_response_and_logging_work()
    {
        ILogger logger = Substitute.For<ILogger>();
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(Enumerable.Repeat(0, 32_000));
        int calls = 0;

        (int status, JsonElement response) = await InvokeHttpAsync(payload, (_, _, _) =>
        {
            calls++;
            return Task.FromResult<object>("0x1");
        }, logger);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(calls, Is.Zero);
            Assert.That(response.GetArrayLength(), Is.LessThanOrEqualTo(129));
            Assert.That(response[response.GetArrayLength() - 1].GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32005));
            Assert.That(logger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ILogger.Log)), Is.LessThanOrEqualTo(33));
        }
    }

    [Test]
    public async Task Large_notification_batches_remain_response_free([Values] bool trailingRequest)
    {
        object[] requests = [.. Enumerable.Repeat<object>(new { jsonrpc = "2.0", method = "eth_chainId" }, 200)];
        if (trailingRequest) requests[^1] = new { jsonrpc = "2.0", id = 999, method = "eth_chainId" };
        int calls = 0;

        (int status, JsonElement response) = await InvokeHttpAsync(JsonSerializer.SerializeToUtf8Bytes(requests), (_, _, _) =>
        {
            calls++;
            return Task.FromResult<object>("0x1");
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.EqualTo(32));
            Assert.That(status, Is.EqualTo(trailingRequest ? StatusCodes.Status200OK : StatusCodes.Status204NoContent));
        }
        if (trailingRequest)
        {
            Assert.That(response.GetArrayLength(), Is.EqualTo(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response[0].GetProperty("id").GetInt32(), Is.EqualTo(999));
                Assert.That(response[0].GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32005));
            }
        }
    }

    [Test]
    public async Task Disposed_rpc_dependencies_are_logged_as_server_faults()
    {
        ILogger logger = Substitute.For<ILogger>();
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = 1, method = "eth_getBalance" });

        (_, JsonElement response) = await InvokeHttpAsync(payload,
            static (_, _, _) => Task.FromException<object>(new ObjectDisposedException("execution")), logger);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32000));
            Assert.That(logger.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(ILogger.Log)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning), Is.True);
        }
    }

    private static async Task<(int, JsonElement)> InvokeHttpAsync(byte[] request,
        Func<string, JsonElement, CancellationToken, Task<object>> invoke, ILogger? logger = null)
    {
        DefaultHttpContext context = new();
        using MemoryStream input = new(request);
        using MemoryStream output = new();
        context.Request.Body = input;
        context.Response.Body = output;
        await RpcTestDriver.HandleAsync(context, invoke, logger ?? NullLogger.Instance);
        if (output.Length == 0) return (context.Response.StatusCode, default);
        using JsonDocument response = JsonDocument.Parse(output.ToArray());
        return (context.Response.StatusCode, response.RootElement.Clone());
    }

    [TestCase(null, null, 200)]
    [TestCase("local", null, 200)]
    [TestCase("https://wallet.example", null, 403)]
    [TestCase(null, "attacker.example", 403)]
    [TestCase("http://attacker.example", "attacker.example", 403)]
    [TestCase(ChromeOrigin, null, 200)]
    [TestCase(FirefoxOrigin, null, 200)]
    [TestCase(ChromeOrigin, "attacker.example", 403)]
    [TestCase("null", null, 403)]
    [TestCase("chrome-extension://abc", null, 403)]
    [TestCase("chrome-extension://nkbihfbeogaeaoehlefnkodbefgpgknz", null, 403)]
    [TestCase("https://nkbihfbeogaeaoehlefnkodbefgpgknn", null, 403)]
    [TestCase(ChromeOrigin + ".attacker.example", null, 403)]
    [TestCase(ChromeOrigin + ":8545", null, 403)]
    [TestCase("chrome-extension://user@nkbihfbeogaeaoehlefnkodbefgpgknn", null, 403)]
    [TestCase(ChromeOrigin + "/", null, 403)]
    [TestCase(ChromeOrigin + "?query", null, 403)]
    [TestCase(ChromeOrigin + "#fragment", null, 403)]
    [TestCase("moz-extension://not-a-uuid", null, 403)]
    [TestCase("moz-extension://12345678123412341234123456789abc", null, 403)]
    [TestCase(ChromeOrigin + ", " + FirefoxOrigin, null, 403)]
    [TestCase("http://attacker.example", "attacker.example", 403, "http://127.0.0.1:0;")]
    [TestCase("http://attacker.example", "attacker.example", 403, ";http://127.0.0.1:0")]
    [TestCase("http://attacker.example", "attacker.example", 403, ";;http://127.0.0.1:0;;")]
    [TestCase("http://attacker.example", "attacker.example", 403, "")]
    [TestCase("http://attacker.example", "attacker.example", 403, ";;")]
    [TestCase("http://attacker.example", "attacker.example", 200, "", "8545")]
    [TestCase("http://attacker.example", "attacker.example", 200, "", null, "8545")]
    [TestCase("http://attacker.example", "attacker.example", 200, "", " ; 8545 ; ")]
    [TestCase("http://attacker.example", "attacker.example", 200, "", null, " ; 8545 ; ")]
    [TestCase("http://attacker.example", "attacker.example", 403, "", " ; ")]
    [TestCase("http://attacker.example", "attacker.example", 403, "", null, " ; ")]
    [TestCase("http://attacker.example", "attacker.example", 403, ";;", "8545")]
    [TestCase("http://attacker.example", "attacker.example", 403, ";;", null, "8545")]
    [TestCase(null, null, 200, ";;http://127.0.0.1:0;;")]
    [TestCase("http://wallet.localhost", "wallet.localhost", 200)]
    [TestCase("http://attacker.example", "attacker.example", 403, "http://::1:0")]
    public async Task Rpc_origin_and_host_policy_rejects_cross_site_and_rebinding_requests(
        string? requestOrigin, string? requestHost, int expectedStatus, string rpcUrls = "http://127.0.0.1:0",
        string? httpPorts = null, string? httpsPorts = null)
    {
        await using WebApplication app = CreateApp(rpcUrls.Trim(';').Length == 0 ? "http://127.0.0.1:0" : rpcUrls);
        app.Configuration[WebHostDefaults.HttpPortsKey] = httpPorts;
        app.Configuration[WebHostDefaults.HttpsPortsKey] = httpsPorts;
        LightClientHost.ConfigureRequestPolicy(app, rpcUrls);
        app.MapGet("/", () => "ok");
        app.MapGet("/ws", () => "ok");
        app.MapGet("/status", () => "ok");
        LightClientStatus status = new(1, [], _ => false, _ => false);
        LightClientMetrics metrics = new("mainnet", status.Read);
        app.MapGet("/metrics", metrics.WriteAsync);
        await app.StartAsync();
        using HttpClient client = new();
        foreach (string path in new[] { "/", "/ws", "/status", "/metrics" })
        {
            using HttpRequestMessage request = new(HttpMethod.Get, app.Urls.Single() + path);
            if (requestOrigin is not null) request.Headers.Add("Origin", requestOrigin == "local" ? app.Urls.Single() : requestOrigin);
            if (requestHost is not null) request.Headers.Host = requestHost;
            using HttpResponseMessage response = await client.SendAsync(request);

            Assert.That((int)response.StatusCode, Is.EqualTo(expectedStatus), path);
        }
    }

    [Test]
    public async Task Invalid_listener_entries_are_rejected(
        [Values("not-a-url", "http://127.0.0.1:0;not-a-url", "http://0.0.0.0:8545;not-a-url")] string urls)
    {
        await using WebApplication app = CreateApp("http://127.0.0.1:0");
        Assert.Throws<FormatException>(() => LightClientHost.ConfigureRequestPolicy(app, urls));
    }

    [Test]
    public async Task Wildcard_listener_with_allowed_hosts_rejects_rebinding_and_allows_metrics_and_wallets()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1;[::1];light-client";
        builder.Logging.ClearProviders();
        builder.Services.AddCors();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication app = builder.Build();
        LightClientHost.ConfigureRequestPolicy(app, "http://0.0.0.0:8545");
        LightClientStatus status = new(1, [], _ => false, _ => false);
        LightClientMetrics metrics = new("mainnet", status.Read);
        app.MapGet("/status", status.Read);
        app.MapGet("/metrics", metrics.WriteAsync);
        using RpcService rpc = new(status, NullLogManager.Instance);
        IJsonRpcProcessor processor = rpc.CreateProcessor(new RpcServiceDiagnostics(rpc.Service, NullLogger.Instance, metrics));
        app.MapPost("/", (HttpContext context) => RpcEndpoint.HandleAsync(context, processor, NullLogger.Instance, metrics: metrics));
        await app.StartAsync();
        using HttpClient client = new();
        foreach (string host in new[] { "localhost:8545", "127.0.0.1:8545", "[::1]:8545", "light-client:8545" })
        {
            foreach (string path in new[] { "/status", "/metrics" })
            {
                using HttpRequestMessage request = new(HttpMethod.Get, app.Urls.Single() + path);
                request.Headers.Host = host;
                using HttpResponseMessage response = await client.SendAsync(request);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), host + path);
            }
        }

        foreach (string path in new[] { "/status", "/metrics", "/" })
        {
            using HttpRequestMessage request = new(HttpMethod.Get, app.Urls.Single() + path);
            request.Headers.Host = "attacker.example:8545";
            request.Headers.Add("Origin", "http://attacker.example:8545");
            using HttpResponseMessage response = await client.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), path);
        }

        using HttpRequestMessage wallet = new(HttpMethod.Post, app.Urls.Single());
        wallet.Headers.Host = "localhost:8545";
        wallet.Headers.Add("Origin", ChromeOrigin);
        wallet.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"eth_chainId","params":[]}""", Encoding.UTF8, "application/json");
        using HttpResponseMessage result = await client.SendAsync(wallet);
        using JsonDocument chainId = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(chainId.RootElement.GetProperty("result").GetString(), Is.EqualTo("0x1"));
            Assert.That(result.Headers.GetValues("Access-Control-Allow-Origin"), Is.EqualTo(new[] { ChromeOrigin }));
        }
    }

    [TestCase(ChromeOrigin)]
    [TestCase(FirefoxOrigin)]
    public async Task Wallet_extension_can_preflight_and_fetch_chain_id(string origin)
    {
        await using WebApplication app = CreateApp("http://127.0.0.1:0");
        LightClientHost.ConfigureRequestPolicy(app, "http://127.0.0.1:0");
        using RpcBackend rpc = new(null!, () => throw new AssertionException("Unexpected head read."), 1);
        app.MapPost("/", (HttpContext context) => RpcTestDriver.HandleAsync(context, rpc.InvokeAsync, NullLogger.Instance));
        await app.StartAsync();
        using HttpClient client = new();
        using HttpRequestMessage preflight = new(HttpMethod.Options, app.Urls.Single());
        preflight.Headers.Add("Origin", origin);
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        preflight.Headers.Add("Access-Control-Request-Headers", "content-type,authorization");
        using HttpResponseMessage options = await client.SendAsync(preflight);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(options.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(options.Headers.GetValues("Access-Control-Allow-Origin"), Is.EqualTo(new[] { origin }));
            Assert.That(options.Headers.GetValues("Vary"), Does.Contain("Origin"));
            Assert.That(options.Headers.GetValues("Access-Control-Allow-Methods").Single().Split(','), Does.Contain("POST"));
            Assert.That(options.Headers.GetValues("Access-Control-Allow-Headers").Single().Split(','),
                Is.EquivalentTo(new[] { "content-type", "authorization" }));
            Assert.That(options.Headers.Contains("Access-Control-Allow-Credentials"), Is.False);
            Assert.That(options.Headers.Contains("Access-Control-Allow-Private-Network"), Is.False);
        }

        using HttpRequestMessage request = new(HttpMethod.Post, app.Urls.Single());
        request.Headers.Add("Origin", origin);
        request.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"eth_chainId","params":[]}""", Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.SendAsync(request);
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Headers.GetValues("Access-Control-Allow-Origin"), Is.EqualTo(new[] { origin }));
            Assert.That(response.Headers.Contains("Access-Control-Allow-Credentials"), Is.False);
            Assert.That(json.RootElement.GetProperty("result").GetString(), Is.EqualTo("0x1"));
            Assert.That(json.RootElement.GetProperty("id").GetInt32(), Is.EqualTo(1));
        }
    }

    [TestCase(ChromeOrigin, true)]
    [TestCase(FirefoxOrigin, true)]
    [TestCase("https://wallet.example", false)]
    [TestCase("null", false)]
    public async Task Websocket_upgrade_enforces_the_wallet_origin_policy(string origin, bool allowed)
    {
        await using WebApplication app = CreateApp("http://127.0.0.1:0");
        LightClientHost.ConfigureRequestPolicy(app, "http://127.0.0.1:0");
        app.UseWebSockets();
        app.MapGet("/ws", async context =>
        {
            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "test complete", context.RequestAborted);
        });
        await app.StartAsync();
        using ClientWebSocket client = new();
        client.Options.SetRequestHeader("Origin", origin);
        Uri endpoint = new(app.Urls.Single().Replace("http://", "ws://", StringComparison.Ordinal) + "/ws");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));

        if (allowed)
        {
            await client.ConnectAsync(endpoint, timeout.Token);
            WebSocketReceiveResult result = await client.ReceiveAsync(new ArraySegment<byte>(new byte[1]), timeout.Token);
            Assert.That(result.CloseStatus, Is.EqualTo(WebSocketCloseStatus.NormalClosure));
            await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test complete", timeout.Token);
        }
        else
        {
            await Assert.ThrowsAsync<WebSocketException>(() => client.ConnectAsync(endpoint, timeout.Token));
            Assert.That(client.State, Is.EqualTo(WebSocketState.Closed));
        }
    }

    [Test]
    public async Task Failed_listener_start_does_not_launch_consensus_work()
    {
        await using WebApplication occupying = CreateApp("http://127.0.0.1:0");
        await occupying.StartAsync();
        await using WebApplication app = CreateApp(occupying.Urls.Single());
        bool launched = false;

        await Assert.CatchAsync<IOException>(async () => await LightClientHost.RunAsync(app, _ =>
        {
            launched = true;
            return Task.CompletedTask;
        }));

        Assert.That(launched, Is.False);
    }

    [Test]
    public async Task Failed_initialization_stops_the_listener([Values] bool synchronous)
    {
        await using WebApplication app = CreateApp("http://127.0.0.1:0");

        await Assert.ThrowsAsync<InvalidDataException>(() => LightClientHost.RunAsync(app, _ => synchronous
            ? throw new InvalidDataException("bootstrap failed")
            : Task.FromException(new InvalidDataException("bootstrap failed"))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(app.Lifetime.ApplicationStopping.IsCancellationRequested, Is.True);
            Assert.That(app.Lifetime.ApplicationStopped.IsCancellationRequested, Is.True);
        }
    }

    [Test]
    public async Task Initialization_timeout_is_not_reclassified_as_normal_application_shutdown()
    {
        await using WebApplication app = CreateApp("http://127.0.0.1:0");

        InvalidOperationException? failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LightClientHost.RunAsync(app, _ => Task.FromCanceled(new CancellationToken(canceled: true))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.InnerException, Is.InstanceOf<OperationCanceledException>());
            Assert.That(app.Lifetime.ApplicationStopping.IsCancellationRequested, Is.True);
            Assert.That(app.Lifetime.ApplicationStopped.IsCancellationRequested, Is.True);
        }
    }

    [Test]
    public async Task Listener_serves_startup_rpc_and_progress_during_blocked_initialization()
    {
        await using WebApplication app = CreateApp("http://127.0.0.1:0");
        LightClientStatus status = new(11155111, [], _ => false, _ => false);
        LightClientHost.ConfigureRequestPolicy(app, "http://127.0.0.1:0");
        app.UseWebSockets();
        app.MapGet("/status", status.Read);
        using RpcService rpc = new(status, NullLogManager.Instance);
        app.MapPost("/", (HttpContext context) => RpcEndpoint.HandleAsync(context, rpc.Processor, NullLogger.Instance));
        app.MapGet("/ws", status.HandleWebSocketAsync);
        TaskCompletionSource initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task run = LightClientHost.RunAsync(app, async token =>
        {
            status.SetStage(StartupStage.Bootstrap);
            initialized.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        try
        {
            await initialized.Task;
            using HttpClient client = new();
            using JsonDocument progress = JsonDocument.Parse(await client.GetStringAsync(app.Urls.Single() + "/status"));
            using StringContent request = new("""{"jsonrpc":"2.0","id":1,"method":"eth_syncing","params":[]}""", Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await client.PostAsync(app.Urls.Single(), request);
            using JsonDocument syncing = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            using HttpRequestMessage upgrade = new(HttpMethod.Get, app.Urls.Single() + "/ws");
            upgrade.Headers.Add("Connection", "Upgrade");
            upgrade.Headers.Add("Upgrade", "websocket");
            upgrade.Headers.Add("Sec-WebSocket-Version", "13");
            upgrade.Headers.Add("Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==");
            using HttpResponseMessage unavailable = await client.SendAsync(upgrade);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(run.IsCompleted, Is.False);
                Assert.That(progress.RootElement.GetProperty("startupStage").GetString(), Is.EqualTo("bootstrap"));
                Assert.That(progress.RootElement.GetProperty("latest").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(syncing.RootElement.GetProperty("result").ValueKind, Is.EqualTo(JsonValueKind.Object));
                Assert.That(syncing.RootElement.GetProperty("result").EnumerateObject().Select(item => item.Name),
                    Is.EquivalentTo(new[] { "startingBlock", "currentBlock", "highestBlock" }));
                Assert.That(unavailable.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            }
        }
        finally
        {
            app.Lifetime.StopApplication();
            await Assert.ThrowsAsync<TaskCanceledException>(async () => await run);
        }
    }

    [Test]
    public async Task Application_shutdown_cancels_pending_rpc_work()
    {
        LightClientStatus status = new(1, [], _ => false, _ => false);
        LightClientMetrics metrics = new("mainnet", status.Read);
        DefaultHttpContext context = new();
        using MemoryStream input = new(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"eth_getBalance","params":[]}"""));
        context.Request.Body = input;
        using MemoryStream output = new();
        context.Response.Body = output;
        using CancellationTokenSource stopping = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task pending = RpcTestDriver.HandleAsync(context, async (_, _, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return false;
        }, NullLogger.Instance, stoppingToken: stopping.Token, metrics: metrics);
        await entered.Task;

        await stopping.CancelAsync();

        await Assert.ThatAsync(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(output.Length, Is.Zero, "Shutdown must not manufacture a successful response.");
        string scrape = await LightClientMetricsTests.ScrapeAsync(metrics);
        using (Assert.EnterMultipleScope())
        {
            LightClientMetricsTests.AssertRpc(scrape, "eth_getBalance", "cancelled", 1);
            LightClientMetricsTests.AssertRpc(scrape, "eth_getBalance", "ok", 0);
            LightClientMetricsTests.AssertRpc(scrape, "eth_getBalance", "error", 0);
        }
    }

    [Test]
    [CancelAfter(10_000)]
    [NonParallelizable]
    public async Task Startup_rpc_wait_observes_http_initialization_and_cancellation_budget(
        [Values("initialize", "shutdown", "deadline", "mixed-cancel")] string outcome, CancellationToken token)
    {
        const string parameters = "[\"0x1000000000000000000000000000000000000001\",\"latest\"]";
        string readRequest = "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"eth_getBalance\",\"params\":" + parameters + "}";
        string request = outcome == "mixed-cancel"
            ? "[" + readRequest + ",{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"eth_sendRawTransaction\",\"params\":[\"0xc0\"]}]"
            : readRequest;
        LightClientStatus status = new(11155111, [], _ => false, _ => false);
        using MemoryStream input = new(Encoding.UTF8.GetBytes(request));
        using MemoryStream output = new();
        DefaultHttpContext context = new();
        context.Request.Body = input;
        context.Response.Body = output;
        using CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (outcome == "mixed-cancel") context.RequestAborted = stopping.Token;
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TimerCallback expire = _ => throw new AssertionException("The endpoint did not create its request deadline.");
        object? timerState = null;
        TimeSpan dueTime = default;
        TimeProvider clock = Substitute.For<TimeProvider>();
        clock.CreateTimer(Arg.Any<TimerCallback>(), Arg.Any<object?>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>()).Returns(call =>
        {
            expire = call.ArgAt<TimerCallback>(0);
            timerState = call.ArgAt<object?>(1);
            dueTime = call.ArgAt<TimeSpan>(2);
            return Substitute.For<ITimer>();
        });
        VerifiedHead head = new(400, 200, Keccak.Compute("startup head"), Keccak.Compute("startup state"));
        Address address = new("0x1000000000000000000000000000000000000001");
        List<(VerifiedHead Head, Address Address)> queried = [];
        IExecutionStateSource source = Substitute.For<IExecutionStateSource>();
        source.GetAccountAsync(Arg.Any<VerifiedHead>(), Arg.Any<Address>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            queried.Add((call.ArgAt<VerifiedHead>(0), call.ArgAt<Address>(1)));
            return Task.FromResult(new Account(7, 42));
        });
        using RpcBackend backend = new(source, () => head, 11155111, getLatestHead: () => head);
        using RpcService rpc = new(status, NullLogManager.Instance);
        IJsonRpcProcessor processor = rpc.CreateProcessor(new StartedRpcService(rpc.Service, entered));
        Task pending = RpcEndpoint.HandleAsync(context, processor, NullLogger.Instance, clock,
            outcome == "mixed-cancel" ? token : stopping.Token);
        await entered.Task.WaitAsync(token);
        bool completedBeforeInitialization = pending.IsCompleted;

        if (outcome == "initialize") Initialize();
        else if (outcome is "shutdown" or "mixed-cancel") await stopping.CancelAsync();
        else expire(timerState);

        if (outcome is "shutdown" or "mixed-cancel")
            Assert.That(async () => await pending.WaitAsync(token), Throws.InstanceOf<OperationCanceledException>());
        else
            await pending.WaitAsync(token);
        int completedCalls = queried.Count;
        if (outcome != "initialize") Initialize();

        using MemoryStream nextInput = new(Encoding.UTF8.GetBytes(readRequest));
        using MemoryStream nextOutput = new();
        DefaultHttpContext next = new();
        next.Request.Body = nextInput;
        next.Response.Body = nextOutput;
        await RpcEndpoint.HandleAsync(next, rpc.Processor, NullLogger.Instance, stoppingToken: token);
        using JsonDocument nextResponse = JsonDocument.Parse(nextOutput.ToArray());
        string nextResult = StringRpcResult(nextResponse);
        if (outcome == "initialize")
        {
            using JsonDocument response = JsonDocument.Parse(output.ToArray());
            Assert.That(StringRpcResult(response), Is.EqualTo("0x2a"));
        }
        else Assert.That(output.Length, Is.Zero, "a canceled startup read must not produce a successful response");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(completedBeforeInitialization, Is.False);
            Assert.That(dueTime, Is.EqualTo(TimeSpan.FromSeconds(90)));
            Assert.That(completedCalls, Is.EqualTo(outcome == "initialize" ? 1 : 0));
            if (outcome is "initialize" or "deadline")
                Assert.That(context.Response.StatusCode, Is.EqualTo(outcome == "deadline" ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status200OK));
            if (outcome == "mixed-cancel") Assert.That(context.RequestAborted.IsCancellationRequested, Is.True);
            Assert.That(next.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(nextResult, Is.EqualTo("0x2a"));
            Assert.That(queried, Is.EqualTo(Enumerable.Repeat((head, address), outcome == "initialize" ? 2 : 1)));
        }

        void Initialize() => status.Initialize(backend, static _ => Task.CompletedTask, () => head, () => head,
            static _ => [], static () => new(null, null, null, null, false, null));
    }

    private sealed class StartedRpcService(IJsonRpcService inner, TaskCompletionSource started) : IJsonRpcService
    {
        public ValueTask<JsonRpcResponse> SendRequestAsync(JsonRpcRequest request, JsonRpcContext context, CancellationToken token)
        {
            try { return inner.SendRequestAsync(request, context, token); }
            finally { started.TrySetResult(); }
        }
        public JsonRpcErrorResponse GetErrorResponse(int code, string message, in JsonRpcId id, string? methodName = null) =>
            inner.GetErrorResponse(code, message, in id, methodName);
        public JsonRpcErrorResponse GetErrorResponse(int code, string message, string? methodName = null) =>
            inner.GetErrorResponse(code, message, methodName);
    }

    private static string StringRpcResult(JsonDocument response)
    {
        bool hasResult = response.RootElement.TryGetProperty("result", out JsonElement result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasResult, Is.True, response.RootElement.GetRawText());
            Assert.That(result.ValueKind, Is.EqualTo(JsonValueKind.String));
        }
        return result.GetString()!;
    }

    [Test]
    public async Task Host_waits_for_consensus_work_before_disposal([Values] bool failSync)
    {
        await using WebApplication app = CreateApp("http://127.0.0.1:0");
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task run = LightClientHost.RunAsync(app, async token =>
        {
            using CancellationTokenRegistration registration = token.Register(() => canceled.SetResult());
            ready.SetResult();
            await release.Task;
            if (failSync) throw new InvalidDataException("sync failure");
        });
        await ready.Task;
        app.Lifetime.StopApplication();
        await canceled.Task;
        Assert.That(run.IsCompleted, Is.False);
        release.SetResult();
        if (failSync)
            Assert.That(async () => await run, Throws.TypeOf<InvalidDataException>().With.Message.EqualTo("sync failure"));
        else
            await run;
        Assert.That(() => app.Services.GetService(typeof(ILoggerFactory)), Throws.Nothing);
    }

    private static WebApplication CreateApp(string url)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddCors();
        builder.WebHost.UseUrls(url);
        return builder.Build();
    }

    /// <summary>Starts a process that sends the console interrupt to the child whose id is written to its standard input.</summary>
    /// <remarks>
    /// Returns once the sender is ready, so callers can start it before the child: its startup, including the
    /// Windows interop compilation, must not delay the interrupt past the child's <c>--checkpoint-timeout</c>.
    /// </remarks>
    private static async Task<Process> StartInterruptSenderAsync(CancellationToken cancellationToken)
    {
        ProcessStartInfo start = new(OperatingSystem.IsWindows() ? "powershell.exe" : "sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        if (OperatingSystem.IsWindows())
        {
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add("""
                $ErrorActionPreference = 'Stop'
                Add-Type -Name ConsoleSignal -Namespace LightClientTests -MemberDefinition @'
                [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern bool FreeConsole();
                [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern bool AttachConsole(uint pid);
                [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern bool GenerateConsoleCtrlEvent(uint signal, uint group);
                '@
                [Console]::Out.WriteLine('ready')
                $clientId = [uint32][Console]::In.ReadLine()
                [LightClientTests.ConsoleSignal]::FreeConsole() | Out-Null
                if (![LightClientTests.ConsoleSignal]::AttachConsole($clientId)) { throw 'Cannot attach to the test child console.' }
                try {
                    if (![LightClientTests.ConsoleSignal]::GenerateConsoleCtrlEvent(1, $clientId)) { throw 'Cannot send Ctrl+Break to the child process group.' }
                } finally { [LightClientTests.ConsoleSignal]::FreeConsole() | Out-Null }
                """);
        }
        else
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("echo ready && read -r id && exec kill -TERM \"$id\"");
        }
        Process sender = Process.Start(start)!;
        try
        {
            string? line;
            do line = await sender.StandardOutput.ReadLineAsync(cancellationToken);
            while (line is not null and not "ready");
            Assert.That(line, Is.EqualTo("ready"), "The interrupt sender must start before the child.");
            return sender;
        }
        catch
        {
            if (!sender.HasExited) sender.Kill(entireProcessTree: true);
            sender.Dispose();
            throw;
        }
    }

    private static async Task SendInterruptAsync(Process sender, int clientId, CancellationToken cancellationToken)
    {
        await sender.StandardInput.WriteLineAsync(clientId.ToString(CultureInfo.InvariantCulture).AsMemory(), cancellationToken);
        await sender.WaitForExitAsync(cancellationToken);
        Assert.That(sender.ExitCode, Is.Zero, "The interrupt must reach only the owned child process.");
    }
}

public class LightClientMetricsTests
{
    private const string Prefix = "nethermind_light_client_";

    [Test]
    public async Task Metrics_before_initialization_include_process_series_and_no_available_head(
        [Values("mainnet", "sepolia", "hoodi", "gnosis")] string network)
    {
        LightClientStatus status = new(1, [], _ => false, _ => false);
        LightClientMetrics metrics = new(network, status.Read);
        DefaultHttpContext context = new();
        using MemoryStream output = new();
        context.Response.Body = output;

        await metrics.WriteAsync(context);

        string scrape = Encoding.UTF8.GetString(output.ToArray());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Response.ContentType, Is.EqualTo("text/plain; version=0.0.4; charset=utf-8"));
            Assert.That(Value(scrape, Prefix + "ready", ("network", network)), Is.Zero);
            Assert.That(Value(scrape, Prefix + "initialized"), Is.Zero);
            Assert.That(Value(scrape, Prefix + "startup_stage", ("stage", "checkpoint")), Is.EqualTo(1));
            foreach (string head in new[] { "latest", "finalized" })
                Assert.That(Value(scrape, Prefix + "head_available", ("head", head)), Is.Zero);
            Assert.That(Value(scrape, "process_cpu_seconds_total"), Is.GreaterThanOrEqualTo(0));
            Assert.That(Value(scrape, "process_working_set_bytes"), Is.GreaterThan(0));
            Assert.That(Value(scrape, "process_private_memory_bytes"), Is.GreaterThan(0));
            Assert.That(scrape.Split('\n').Any(line => line.StartsWith(Prefix + "peers{", StringComparison.Ordinal)), Is.False,
                "Connected peers are unobserved until the first sample; bootstrap must not report a false zero.");
        }
    }

    [Test]
    public async Task Metrics_refresh_absolute_snapshots_and_clear_unavailable_or_stopped_state()
    {
        ClientProgress progress = new("running", true, new(100, 90, "latest-hash", true), new(80, 70, "finalized-hash", false),
        [
            new("private-address-one", 90, null, null, 12, 32, true, "ready", null, null),
            new("private-address-two", 80, null, null, 7, 0, false, "failed", 90, "unbounded-error-text"),
        ], null);
        LightClientMetrics metrics = new("mainnet", () => progress);
        metrics.SetPeers(10, 9, 8);

        string running = await ScrapeAsync(metrics);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Value(running, Prefix + "ready"), Is.EqualTo(1));
            Assert.That(Value(running, Prefix + "initialized"), Is.EqualTo(1));
            Assert.That(Value(running, Prefix + "startup_stage", ("stage", "running")), Is.EqualTo(1));
            Assert.That(Value(running, Prefix + "head_block_number", ("head", "latest")), Is.EqualTo(90));
            Assert.That(Value(running, Prefix + "head_beacon_slot", ("head", "latest")), Is.EqualTo(100));
            Assert.That(Value(running, Prefix + "head_fresh", ("head", "latest")), Is.EqualTo(1));
            Assert.That(Value(running, Prefix + "head_fresh", ("head", "finalized")), Is.Zero);
            Assert.That(Value(running, Prefix + "head_available", ("head", "finalized")), Is.EqualTo(1));
            Assert.That(Value(running, Prefix + "hosted_accounts", ("state", "total")), Is.EqualTo(2));
            Assert.That(Value(running, Prefix + "hosted_accounts", ("state", "current")), Is.EqualTo(1));
            Assert.That(Value(running, Prefix + "hosted_accounts", ("state", "failed")), Is.EqualTo(1));
            Assert.That(Value(running, Prefix + "hosted_storage_slots"), Is.EqualTo(19));
            Assert.That(Value(running, Prefix + "peers", ("layer", "beacon")), Is.EqualTo(10));
            Assert.That(Value(running, Prefix + "peers", ("layer", "execution")), Is.EqualTo(9));
            Assert.That(Value(running, Prefix + "peers", ("layer", "snap")), Is.EqualTo(8));
            Assert.That(running, Does.Not.Contain("private-address").And.Not.Contain("unbounded-error-text"));
        }

        progress = new("bootstrap", false, null, null, [], null);
        string missing = await ScrapeAsync(metrics);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Value(missing, Prefix + "ready"), Is.Zero);
            Assert.That(Value(missing, Prefix + "initialized"), Is.Zero);
            Assert.That(Value(missing, Prefix + "startup_stage", ("stage", "running")), Is.Zero);
            Assert.That(Value(missing, Prefix + "startup_stage", ("stage", "bootstrap")), Is.EqualTo(1));
            foreach (string head in new[] { "latest", "finalized" })
            {
                foreach (string metric in new[] { "head_block_number", "head_beacon_slot", "head_fresh", "head_available" })
                    Assert.That(Value(missing, Prefix + metric, ("head", head)), Is.Zero, metric + head);
            }
            foreach (string state in new[] { "total", "current", "failed" })
                Assert.That(Value(missing, Prefix + "hosted_accounts", ("state", state)), Is.Zero);
            Assert.That(Value(missing, Prefix + "hosted_storage_slots"), Is.Zero);
        }

        foreach (string terminal in new[] { "stopping", "failed" })
        {
            progress = progress with { StartupStage = terminal, RpcInitialized = true, Latest = new(100, 90, "retained-head", true) };
            metrics.SetPeers(10, 9, 8);
            string stopped = await ScrapeAsync(metrics);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Value(stopped, Prefix + "ready"), Is.Zero);
                Assert.That(Value(stopped, Prefix + "initialized"), Is.Zero);
                foreach (string layer in new[] { "beacon", "execution", "snap" })
                    Assert.That(Value(stopped, Prefix + "peers", ("layer", layer)), Is.Zero);
            }
        }
    }

    [Test]
    public async Task Metrics_count_each_http_batch_item_notification_and_error_exactly_once()
    {
        LightClientStatus status = new(1, [], _ => false, _ => false);
        LightClientMetrics metrics = new("mainnet", status.Read);
        using RpcBackend rpc = new(null!, () => throw new AssertionException("Unexpected head read."), 1);
        DefaultHttpContext context = new();
        using MemoryStream input = new(Encoding.UTF8.GetBytes("""
            [
              {"jsonrpc":"2.0","id":1,"method":"eth_chainId","params":[]},
              {"jsonrpc":"2.0","method":"eth_chainId","params":[]},
              {"jsonrpc":"2.0","id":2,"method":"eth_chainId","params":[false]},
              {"jsonrpc":"2.0","id":3,"method":"private_unknown_method","params":[]},
              false
            ]
            """));
        using MemoryStream output = new();
        context.Request.Body = input;
        context.Response.Body = output;

        await RpcTestDriver.HandleAsync(context, rpc.InvokeAsync, NullLogger.Instance, metrics: metrics);

        using JsonDocument response = JsonDocument.Parse(output.ToArray());
        string scrape = await ScrapeAsync(metrics);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RootElement.GetArrayLength(), Is.EqualTo(4));
            Assert.That(response.RootElement[0].GetProperty("result").GetString(), Is.EqualTo("0x1"));
            AssertRpc(scrape, "eth_chainId", "ok", 2);
            AssertRpc(scrape, "eth_chainId", "error", 1);
            AssertRpc(scrape, "other", "error", 2);
            Assert.That(scrape, Does.Not.Contain("private_unknown_method"));
        }
    }

    [Test]
    public async Task Batch_limit_errors_do_not_count_as_executed_methods()
    {
        LightClientStatus status = new(1, [], _ => false, _ => false);
        LightClientMetrics metrics = new("mainnet", status.Read);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(Enumerable.Range(0, 40)
            .Select(id => new { jsonrpc = "2.0", id, method = "eth_chainId" }));
        DefaultHttpContext context = new();
        using MemoryStream input = new(body);
        using MemoryStream output = new();
        context.Request.Body = input;
        context.Response.Body = output;

        await RpcTestDriver.HandleAsync(context, static (_, _, _) => Task.FromResult<object>("0x1"),
            NullLogger.Instance, metrics: metrics);

        using JsonDocument response = JsonDocument.Parse(output.ToArray());
        string scrape = await ScrapeAsync(metrics);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RootElement[39].GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32005));
            AssertRpc(scrape, "eth_chainId", "ok", RpcTestDriver.MaxBatchCount);
            AssertRpc(scrape, "eth_chainId", "error", 0);
            AssertRpc(scrape, "other", "error", 0);
        }
    }

    [Test]
    public async Task Http_envelope_failures_have_their_own_metrics(
        [Values("parse_error", "invalid_batch", "too_large")] string outcome)
    {
        LightClientStatus status = new(1, [], _ => false, _ => false);
        LightClientMetrics metrics = new("mainnet", status.Read);
        byte[] body = outcome switch
        {
            "parse_error" => Encoding.UTF8.GetBytes("{"),
            "invalid_batch" => Encoding.UTF8.GetBytes("[]"),
            _ => new byte[RpcTestDriver.MaxRequestBodySize + 1],
        };
        DefaultHttpContext context = new();
        using MemoryStream input = new(body);
        using MemoryStream output = new();
        context.Request.Body = input;
        context.Response.Body = output;

        await RpcTestDriver.HandleAsync(context, (_, _, _) => throw new AssertionException("Envelope failure must not dispatch an item."),
            NullLogger.Instance, metrics: metrics);

        string scrape = await ScrapeAsync(metrics);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Value(scrape, Prefix + "http_requests_total", ("outcome", outcome)), Is.EqualTo(1));
            Assert.That(Value(scrape, Prefix + "http_requests_total", ("outcome", "completed")), Is.Zero);
            AssertRpc(scrape, "other", "error", 0);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Http_overload_is_counted_without_inventing_dispatched_rpc_items()
    {
        LightClientStatus status = new(1, [], _ => false, _ => false);
        LightClientMetrics metrics = new("mainnet", status.Read);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int>[] active = Enumerable.Range(0, 64).Select(_ => SendAsync()).ToArray();
        try
        {
            Assert.That(await SendAsync(), Is.EqualTo(StatusCodes.Status429TooManyRequests));
            string held = await ScrapeAsync(metrics);
            Assert.That(Value(held, Prefix + "http_requests_total", ("outcome", "overloaded")), Is.EqualTo(1));
            AssertRpc(held, "eth_chainId", "ok", 0);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(active);
        }
        string scrape = await ScrapeAsync(metrics);
        Assert.That(Value(scrape, Prefix + "http_requests_total", ("outcome", "completed")), Is.EqualTo(64));
        AssertRpc(scrape, "eth_chainId", "ok", 64);

        async Task<int> SendAsync()
        {
            DefaultHttpContext context = new();
            using MemoryStream input = new(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"eth_chainId"}"""));
            using MemoryStream output = new();
            context.Request.Body = input;
            context.Response.Body = output;
            await RpcTestDriver.HandleAsync(context, async (_, _, _) => { await release.Task; return "0x1"; }, NullLogger.Instance, metrics: metrics);
            return context.Response.StatusCode;
        }
    }

    [Test]
    public async Task Concurrent_rpc_recording_and_repeated_scrapes_keep_cardinality_bounded()
    {
        LightClientStatus status = new(1, [], _ => false, _ => false);
        LightClientMetrics metrics = new("mainnet", status.Read);
        string empty = await ScrapeAsync(metrics);
        TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task[] writers = Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            await start.Task;
            for (int i = 0; i < 25; i++) metrics.RecordRpc($"unknown_{worker}_{i}", $"unbounded_error_{i}", 0.125);
        })).ToArray();
        Task<string>[] scrapes = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            return await ScrapeAsync(metrics);
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(writers);
        await Task.WhenAll(scrapes);

        string final = await ScrapeAsync(metrics);
        string repeated = await ScrapeAsync(metrics);
        using (Assert.EnterMultipleScope())
        {
            AssertRpc(final, "other", "error", 100);
            Assert.That(Value(final, Prefix + "rpc_duration_seconds_sum", ("method", "other"), ("outcome", "error")), Is.EqualTo(12.5));
            Assert.That(RpcSeries(final), Is.EqualTo(RpcSeries(empty)));
            Assert.That(RpcSeries(repeated), Is.EqualTo(RpcSeries(empty)));
            AssertRpc(repeated, "other", "error", 100);
            Assert.That(final, Does.Not.Contain("unknown_").And.Not.Contain("unbounded_error_"));
        }

        static int RpcSeries(string text) => text.Split('\n').Count(line => line.StartsWith(Prefix + "rpc_", StringComparison.Ordinal));
    }

    internal static async Task<string> ScrapeAsync(LightClientMetrics metrics)
    {
        using MemoryStream output = new();
        await metrics.Registry.CollectAndExportAsTextAsync(output);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    internal static void AssertRpc(string scrape, string method, string outcome, int count)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Value(scrape, Prefix + "rpc_requests_total", ("method", method), ("outcome", outcome)), Is.EqualTo(count), method + "/" + outcome);
            Assert.That(Value(scrape, Prefix + "rpc_duration_seconds_count", ("method", method), ("outcome", outcome)), Is.EqualTo(count), method + "/" + outcome + " duration");
        }
    }

    internal static double Value(string scrape, string name, params (string Key, string Value)[] labels)
    {
        string[] lines = scrape.Split('\n').Where(line =>
            (line.StartsWith(name + "{", StringComparison.Ordinal) || line.StartsWith(name + " ", StringComparison.Ordinal)) &&
            labels.All(label => line.Contains($"{label.Key}=\"{label.Value}\"", StringComparison.Ordinal))).ToArray();
        Assert.That(lines, Has.Length.EqualTo(1), name);
        return double.Parse(lines[0].AsSpan(lines[0].LastIndexOf(' ') + 1), CultureInfo.InvariantCulture);
    }
}

public class LightClientStatusTests
{
    private static readonly Address HostedAddress = new("0x1000000000000000000000000000000000000001");
    private static readonly VerifiedHead Head = new(400, 200, Keccak.Compute("head"), Keccak.Compute("state"));

    [Test]
    public async Task Metadata_is_available_before_authentication_starts(
        [Values("eth_chainId", "net_version", "web3_clientVersion", "eth_accounts", "net_listening")] string method)
    {
        using Runtime runtime = new();

        object result = await runtime.Rpc.InvokeAsync(method, JsonSerializer.SerializeToElement(Array.Empty<object>()), CancellationToken.None);

        string expected = method switch
        {
            "eth_chainId" => "\"0xaa36a7\"",
            "net_version" => "\"11155111\"",
            "web3_clientVersion" => JsonSerializer.Serialize(ProductInfo.ClientId),
            "eth_accounts" => "[]",
            _ => "false",
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonSerializer.Serialize(result), Is.EqualTo(expected));
            Assert.That(runtime.Status.Read().RpcInitialized, Is.False);
        }
    }

    [Test]
    public void Startup_reports_unknown_heads_and_individual_waiting_accounts(
        [Values("checkpoint", "beacon", "bootstrap", "execution")] string stageName)
    {
        StartupStage stage = Enum.Parse<StartupStage>(stageName, ignoreCase: true);
        LightClientStatus status = new(11155111, [HostedAddress], _ => false, _ => false);
        status.SetStage(stage);

        ClientProgress progress = status.Read();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(progress.StartupStage, Is.EqualTo(stage.ToString().ToLowerInvariant()));
            Assert.That(progress.RpcInitialized, Is.False);
            Assert.That(progress.Latest, Is.Null);
            Assert.That(progress.Finalized, Is.Null);
            Assert.That(progress.History, Is.Null);
            Assert.That(progress.HostedAccounts, Has.Length.EqualTo(1));
            Assert.That(progress.HostedAccounts[0], Is.EqualTo(new HostedAccountProgress(HostedAddress.ToString(),
                null, null, null, 0, 0, false, "waiting", null, null)));
        }
    }

    [TestCase("eth_chainId", "[]", "\"0xaa36a7\"")]
    [TestCase("net_peerCount", "[]", "\"0x0\"")]
    [TestCase("web3_sha3", "[\"0x\"]", "\"0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470\"")]
    [TestCase("eth_syncing", "[]", "{\"startingBlock\":\"0x0\",\"currentBlock\":\"0x0\",\"highestBlock\":\"0x0\"}")]
    public async Task Startup_metadata_preserves_standard_rpc_shapes(string method, string parameters, string expected)
    {
        using Runtime runtime = new();
        using JsonDocument input = JsonDocument.Parse(parameters);

        object result = await runtime.Rpc.InvokeAsync(method, input.RootElement, CancellationToken.None);

        Assert.That(JsonSerializer.Serialize(result), Is.EqualTo(expected));
    }

    [Test]
    public void Startup_metadata_rejects_invalid_parameters(
        [Values("eth_chainId", "eth_syncing")] string method, [Values("null", "{}", "[1]")] string parameters)
    {
        using Runtime runtime = new();
        using JsonDocument input = JsonDocument.Parse(parameters);

        Assert.That(async () => await runtime.Rpc.InvokeAsync(method, input.RootElement, CancellationToken.None),
            Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.Code)).EqualTo(-32602));
    }

    [Test]
    public async Task Startup_transaction_submission_returns_an_actionable_error()
    {
        using Runtime runtime = new();
        runtime.Status.SetStage(StartupStage.Bootstrap);

        Assert.That(async () => await runtime.Rpc.InvokeAsync("eth_sendRawTransaction", default, CancellationToken.None),
            Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.Code)).EqualTo(-32000)
                .And.Message.Contains("bootstrap").And.Message.Contains("GET /status"));
        runtime.Initialize();
        await runtime.Source.DidNotReceiveWithAnyArgs().BroadcastTransactionAsync(default!, default);
    }

    [TestCase("eth_blockNumber", "[]", "\"0xc8\"")]
    [TestCase("eth_getBalance", "[\"0x1000000000000000000000000000000000000001\",\"latest\"]", "\"0x2a\"")]
    [TestCase("eth_getTransactionCount", "[\"0x1000000000000000000000000000000000000001\",\"latest\"]", "\"0x7\"")]
    [CancelAfter(10_000)]
    public async Task Startup_requests_wait_for_runtime_and_preserve_state_selection(
        string method, string parameters, string expected, CancellationToken token)
    {
        using Runtime runtime = new();
        using JsonDocument input = JsonDocument.Parse(parameters);
        Task<object> pending = runtime.Rpc.InvokeAsync(method, input.RootElement, token);
        bool completedBeforeInitialization = pending.IsCompleted;
        object chainId = await runtime.Rpc.InvokeAsync("eth_chainId", default, token);
        object syncing = await runtime.Rpc.InvokeAsync("eth_syncing", default, token);
        ClientProgress progress = runtime.Status.Read();

        runtime.Initialize();
        object result = await pending.WaitAsync(token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(completedBeforeInitialization, Is.False);
            Assert.That(progress.RpcInitialized, Is.False);
            Assert.That(chainId, Is.EqualTo("0xaa36a7"));
            Assert.That(JsonSerializer.Serialize(syncing), Is.EqualTo("{\"startingBlock\":\"0x0\",\"currentBlock\":\"0x0\",\"highestBlock\":\"0x0\"}"));
            Assert.That(JsonSerializer.Serialize(result), Is.EqualTo(expected));
            Assert.That(runtime.Status.Read().RpcInitialized, Is.True);
        }
        if (method != "eth_blockNumber")
            await runtime.Source.Received(1).GetAccountAsync(Head, HostedAddress, token);
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Unknown_method_waits_for_runtime_then_returns_method_not_found(CancellationToken token)
    {
        using Runtime runtime = new();
        Task<object> pending = runtime.Rpc.InvokeAsync("unknown_method", default, token);
        Assert.That(pending.IsCompleted, Is.False);

        runtime.Initialize();

        Assert.That(async () => await pending.WaitAsync(token), Throws.TypeOf<RpcException>()
            .With.Property(nameof(RpcException.Code)).EqualTo(-32601));
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Intermediate_startup_stages_do_not_release_pending_requests(CancellationToken token)
    {
        using Runtime runtime = new();
        Task<object> pending = runtime.Rpc.InvokeAsync("eth_blockNumber", default, token);
        List<bool> completed = [];
        foreach (StartupStage stage in new[] { StartupStage.Checkpoint, StartupStage.Beacon, StartupStage.Bootstrap, StartupStage.Execution })
        {
            runtime.Status.SetStage(stage);
            completed.Add(pending.IsCompleted);
        }
        runtime.Initialize();
        object result = await pending.WaitAsync(token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(completed, Is.EqualTo(new[] { false, false, false, false }));
            Assert.That(result, Is.EqualTo("0xc8"));
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Concurrent_requests_capture_their_own_cancellation_tokens(CancellationToken token)
    {
        using Runtime runtime = new();
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<CancellationToken> callers = [];
        runtime.Source.GetAccountAsync(Arg.Any<VerifiedHead>(), Arg.Any<Address>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            CancellationToken request = call.ArgAt<CancellationToken>(2);
            callers.Add(request);
            await release.Task.WaitAsync(request);
            return new Account(7, 42);
        });
        runtime.Initialize();
        JsonElement parameters = JsonSerializer.SerializeToElement(new[] { HostedAddress.ToString(), "latest" });
        Task<object> canceled = runtime.Rpc.InvokeAsync("eth_getBalance", parameters, caller.Token);
        Task<object> survivor = runtime.Rpc.InvokeAsync("eth_getBalance", parameters, token);
        try
        {
            await caller.CancelAsync();
            Assert.That(async () => await canceled.WaitAsync(token), Throws.InstanceOf<OperationCanceledException>());
            Assert.That(survivor.IsCompleted, Is.False);
            release.TrySetResult();
            object result = await survivor.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo("0x2a"));
                Assert.That(callers, Is.EqualTo(new[] { caller.Token, token }));
            }
        }
        finally
        {
            release.TrySetResult();
            await ((Task)Task.WhenAll(canceled, survivor)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Canceling_one_startup_request_does_not_cancel_other_waiters(CancellationToken token)
    {
        using Runtime runtime = new();
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<object> canceled = runtime.Rpc.InvokeAsync("eth_getBalance", default, caller.Token);
        Task<object> survivor = runtime.Rpc.InvokeAsync("eth_blockNumber", default, token);
        await caller.CancelAsync();
        Assert.That(async () => await canceled.WaitAsync(token), Throws.InstanceOf<OperationCanceledException>());
        bool survivorCompleted = survivor.IsCompleted;
        runtime.Initialize();
        object result = await survivor.WaitAsync(token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(survivorCompleted, Is.False);
            Assert.That(result, Is.EqualTo("0xc8"));
        }
        await runtime.Source.DidNotReceiveWithAnyArgs().GetAccountAsync(default!, default!, default);
    }

    [Test]
    [CancelAfter(10_000)]
    public void Terminal_startup_wakes_waiters_and_rejects_late_initialization(
        [Values("stopping", "failed")] string stageName, CancellationToken token)
    {
        StartupStage terminal = Enum.Parse<StartupStage>(stageName, ignoreCase: true);
        using Runtime runtime = new();
        Task<object> pending = runtime.Rpc.InvokeAsync("eth_getBalance", default, token);
        runtime.Status.SetStage(terminal);
        runtime.Initialize();
        runtime.Status.SetStage(StartupStage.Execution);

        Assert.That(async () => await pending.WaitAsync(token), Throws.TypeOf<RpcException>()
            .With.Property(nameof(RpcException.Code)).EqualTo(-32000).And.Message.Contains(terminal.ToString().ToLowerInvariant()));
        Assert.That(async () => await runtime.Rpc.InvokeAsync("eth_blockNumber", default, token), Throws.TypeOf<RpcException>()
            .With.Property(nameof(RpcException.Code)).EqualTo(-32000));
        ClientProgress progress = runtime.Status.Read();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(progress.StartupStage, Is.EqualTo(terminal.ToString().ToLowerInvariant()));
            Assert.That(progress.RpcInitialized, Is.False);
        }
    }

    [Test]
    public async Task Running_status_keeps_freshness_cache_and_history_coverage_separate()
    {
        ulong slot = Head.Slot;
        LightClientStatus status = new(11155111, [HostedAddress],
            head => head?.IsFresh(slot, 10) ?? false, head => head?.IsFresh(slot, 300) ?? false);
        HostedAccountProgress account = new(HostedAddress.ToString(), Head.Number - 1, Keccak.Compute("previous").ToString(),
            Head.StateRoot.ToString(), 3, 4, true, "complete", null, null);
        HistoryProgress history = new(100, 200, 50, 200, true, null);
        IExecutionStateSource source = Substitute.For<IExecutionStateSource>();
        using RpcBackend backend = new(source, () => Head, 11155111, getLatestHead: () => Head);
        using RpcService rpc = new(status, NullLogManager.Instance);
        status.Initialize(backend, _ => Task.CompletedTask, () => Head, () => Head, target =>
        {
            Assert.That(target, Is.EqualTo(Head));
            return [account];
        }, () => history);

        ClientProgress current = status.Read();
        slot += 11;
        ClientProgress staleLatest = status.Read();
        slot += 290;
        ClientProgress staleFinalized = status.Read();
        object result = await rpc.InvokeAsync("eth_blockNumber", default, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(current.StartupStage, Is.EqualTo("running"));
            Assert.That(current.RpcInitialized, Is.True);
            Assert.That(current.Latest!.BlockNumber, Is.EqualTo(Head.Number));
            Assert.That(current.Latest.Fresh, Is.True);
            Assert.That(staleLatest.Latest!.Fresh, Is.False);
            Assert.That(staleLatest.Finalized!.Fresh, Is.True);
            Assert.That(staleFinalized.Finalized!.Fresh, Is.False);
            Assert.That(staleLatest.HostedAccounts, Is.EqualTo(new[] { account }));
            Assert.That(staleLatest.History, Is.SameAs(history));
            Assert.That(result, Is.EqualTo("0xc8"));
        }
    }

    [Test]
    public async Task Stopped_or_failed_runtime_rejects_data_without_touching_disposed_services(
        [Values("stopping", "failed")] string stageName)
    {
        StartupStage stage = Enum.Parse<StartupStage>(stageName, ignoreCase: true);
        using Runtime runtime = new();
        runtime.Initialize();
        runtime.Status.SetStage(stage);

        Assert.That(async () => await runtime.Rpc.InvokeAsync("eth_getBalance", default, CancellationToken.None),
            Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.Code)).EqualTo(-32000));
        await runtime.Source.DidNotReceiveWithAnyArgs().GetAccountAsync(default!, default!, default);
    }

    [Test]
    public void Startup_rpc_observes_request_cancellation(
        [Values("eth_chainId", "eth_syncing", "eth_getBalance", "eth_sendRawTransaction")] string method)
    {
        using Runtime runtime = new();
        using CancellationTokenSource stop = new();
        stop.Cancel();

        Assert.That(async () => await runtime.Rpc.InvokeAsync(method, default, stop.Token),
            Throws.TypeOf<OperationCanceledException>());
    }

    private sealed class Runtime : IDisposable
    {
        internal LightClientStatus Status { get; } = new(11155111, [], _ => true, _ => true);
        internal IExecutionStateSource Source { get; } = Substitute.For<IExecutionStateSource>();
        internal RpcBackend Backend { get; }
        internal RpcService Rpc { get; }

        internal Runtime()
        {
            Source.GetAccountAsync(Arg.Any<VerifiedHead>(), Arg.Any<Address>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new Account(7, 42)));
            Backend = new(Source, () => Head, 11155111, getLatestHead: () => Head);
            Rpc = new(Status, NullLogManager.Instance);
        }

        internal void Initialize() => Status.Initialize(Backend, static _ => Task.CompletedTask, () => Head, () => Head,
            static _ => [], static () => new(null, null, null, null, false, null));

        public void Dispose()
        {
            Rpc.Dispose();
            Backend.Dispose();
        }
    }
}
