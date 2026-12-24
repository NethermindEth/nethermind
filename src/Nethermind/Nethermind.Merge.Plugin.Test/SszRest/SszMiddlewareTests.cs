// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Nethermind.Config;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Authentication;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.SszRest;
using Nethermind.Merge.Plugin.SszRest.Handlers;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.ChainSpecStyle.Json;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NSubstitute;
using NSubstitute.Core;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test.SszRest;

[TestFixture]
public class SszMiddlewareTests
{
    private IEngineRpcModule _engineModule = null!;
    private ISpecProvider _specProvider = null!;
    private Nethermind.Blockchain.Find.IBlockFinder _blockFinder = null!;
    private IStateReader _stateReader = null!;
    private IWitnessGeneratingBlockProcessingEnvFactory _witnessEnvFactory = null!;

    private IJsonRpcUrlCollection _urlCollection = null!;
    private IRpcAuthentication _auth = null!;
    private IProcessExitSource _processExitSource = null!;
    private IJsonRpcLocalStats _localStats = null!;
    private SszMiddleware _middleware = null!;
    private IContainer? _container;
    private ServiceProvider? _services;

    private const int AuthenticatedPort = 8551;
    private const string OctetStream = "application/octet-stream";
    private const string BearerToken =
        "Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9" +
        ".eyJpYXQiOjE2NDQ5OTQ5NzF9" +
        ".RmIbZajyYGF9fhAq7A9YrTetdf15ebHIJiSdAhX7PME";

    [SetUp]
    public void SetUp()
    {
        _engineModule = Substitute.For<IEngineRpcModule>();
        _specProvider = Substitute.For<ISpecProvider>();
        _specProvider.GetFinalSpec().Returns(Amsterdam.Instance);
        _blockFinder = Substitute.For<Nethermind.Blockchain.Find.IBlockFinder>();
        _stateReader = Substitute.For<IStateReader>();
        _witnessEnvFactory = Substitute.For<IWitnessGeneratingBlockProcessingEnvFactory>();

        _urlCollection = Substitute.For<IJsonRpcUrlCollection>();
        _auth = Substitute.For<IRpcAuthentication>();
        _processExitSource = Substitute.For<IProcessExitSource>();
        _processExitSource.Token.Returns(CancellationToken.None);
        _localStats = Substitute.For<IJsonRpcLocalStats>();

        JsonRpcUrl engineUrl = new("http", "localhost", AuthenticatedPort, RpcEndpoint.Http, true, ["engine"]);
        _urlCollection.TryGetValue(AuthenticatedPort, out Arg.Any<JsonRpcUrl?>())
            .Returns(x => { x[1] = engineUrl; return true; });
        _auth.Authenticate(Arg.Any<string>()).Returns(true);

        _middleware = BuildMiddleware();
    }

    [TearDown]
    public void TearDown() => DisposeServices();

    private void DisposeServices()
    {
        _services?.Dispose();
        _container?.Dispose();
    }

    private SszMiddleware BuildMiddleware(RequestDelegate? next = null)
    {
        DisposeServices();
        _container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddModule(new BaseMergePluginModule())
            .AddSingleton(_engineModule)
            .AddSingleton(_specProvider)
            .AddSingleton(_blockFinder)
            .AddSingleton(_stateReader)
            .AddSingleton(_witnessEnvFactory)
            .AddSingleton(_auth)
            .AddSingleton(_processExitSource)
            .AddSingleton(_localStats)
            .Build();

        ServiceCollection services = [];
        new SszMiddlewareConfigurer(_container).Configure(services);
        services.AddSingleton(_urlCollection);
        _services = services.BuildServiceProvider();

        return ActivatorUtilities.CreateInstance<SszMiddleware>(_services, next ?? (_ => Task.CompletedTask));
    }

    private ISszEndpointHandler[] BuildHandlers() => _services!.GetServices<ISszEndpointHandler>().ToArray();

    private static ChainSpecBasedSpecProvider CreateChainSpecProvider() => new(new ChainSpec
    {
        ChainId = 12345,
        Parameters = new ChainParameters
        {
            TerminalTotalDifficulty = UInt256.Zero,
            Eip4895TransitionTimestamp = 1_000,
            Eip4844TransitionTimestamp = 2_000,
            Eip6110TransitionTimestamp = 3_000,
            Eip7594TransitionTimestamp = 4_000,
            Eip7928TransitionTimestamp = 6_000,
            Eip7805TransitionTimestamp = 7_000,
            BlobSchedule =
            [
                new BlobScheduleSettings { Timestamp = 4_500, Target = 9, Max = 15 },
                new BlobScheduleSettings { Timestamp = 5_000, Target = 12, Max = 21 },
            ],
        }
    });

    private static readonly TestCaseData[] ChainSpecReleaseEngineApiForkCases =
    [
        new TestCaseData(999UL, "paris"),
        new TestCaseData(1_000UL, "shanghai"),
        new TestCaseData(1_999UL, "shanghai"),
        new TestCaseData(2_000UL, "cancun"),
        new TestCaseData(3_000UL, "prague"),
        new TestCaseData(4_000UL, "osaka"),
        new TestCaseData(4_500UL, "osaka"),
        new TestCaseData(5_000UL, "osaka"),
        new TestCaseData(6_000UL, "amsterdam"),
        new TestCaseData(7_000UL, "bogota"),
    ];

    [TestCaseSource(nameof(ChainSpecReleaseEngineApiForkCases))]
    public void Chain_spec_release_resolves_engine_api_fork(ulong timestamp, string expectedFork)
    {
        ChainSpecBasedSpecProvider provider = CreateChainSpecProvider();
        IReleaseSpec spec = provider.GetSpec(ForkActivation.TimestampOnly(timestamp));

        Assert.That(SszRestPaths.GetEngineApiForkName(spec), Is.EqualTo(expectedFork));
    }

    private static readonly TestCaseData[] NamedReleaseEngineApiForkCases =
    [
        new TestCaseData(London.Instance, "paris"),
        new TestCaseData(Paris.Instance, "paris"),
        new TestCaseData(Shanghai.Instance, "shanghai"),
        new TestCaseData(Cancun.Instance, "cancun"),
        new TestCaseData(Prague.Instance, "prague"),
        new TestCaseData(Osaka.Instance, "osaka"),
        new TestCaseData(BPO1.Instance, "osaka"),
        new TestCaseData(BPO5.Instance, "osaka"),
        new TestCaseData(Amsterdam.Instance, "amsterdam"),
        new TestCaseData(Eip8141Prototype.Instance, "amsterdam"),
        new TestCaseData(Bogota.Instance, "amsterdam"),
        new TestCaseData(CreateFocilBogotaSpec(), "bogota"),
    ];

    [TestCaseSource(nameof(NamedReleaseEngineApiForkCases))]
    public void Named_release_resolves_engine_api_fork(IReleaseSpec spec, string expectedFork) =>
        Assert.That(SszRestPaths.GetEngineApiForkName(spec), Is.EqualTo(expectedFork));

    [Test]
    public void Standard_fork_registry_excludes_Bogota_but_explicit_FOCIL_adds_it()
    {
        IReleaseSpec focilBogota = CreateFocilBogotaSpec();
        IReadOnlyList<string> firstSupportedForks = SszRestPaths.GetSupportedForks(focilBogota);
        IReadOnlyList<string> secondSupportedForks = SszRestPaths.GetSupportedForks(focilBogota);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SszRestPaths.SupportedForksOrdered, Does.Not.Contain("bogota"));
            Assert.That(SszRestPaths.GetSupportedForks(Bogota.Instance), Does.Not.Contain("bogota"));
            Assert.That(firstSupportedForks, Does.Contain("bogota"));
            Assert.That(firstSupportedForks, Is.SameAs(secondSupportedForks));
        }
    }

    private static IReleaseSpec CreateFocilBogotaSpec() => TestReleaseSpecs.FocilBogota;

    [Test]
    public void Chain_spec_release_covers_every_supported_engine_api_fork()
    {
        ChainSpecBasedSpecProvider provider = CreateChainSpecProvider();
        HashSet<string> forks = [SszRestPaths.GetEngineApiForkName(provider.GenesisSpec)];
        foreach (ForkActivation activation in provider.TransitionActivations)
            forks.Add(SszRestPaths.GetEngineApiForkName(provider.GetSpec(activation)));

        Assert.That(forks, Is.EquivalentTo(SszRestPaths.GetSupportedForks(provider.GetFinalSpec())));
    }

    // A resource mapped to a method version with no registered handler is advertised and recognised but
    // unservable, and nothing else catches that since the handler set is assembled by hand.
    [Test]
    public void Every_route_a_fork_resolves_has_a_handler()
    {
        ISszEndpointHandler[] handlers = BuildHandlers();

        List<string> missing = [];
        foreach (string fork in SszRestPaths.SupportedForksOrdered)
        {
            foreach ((string httpMethod, string resource) in SszRestPaths.ForkScopedEndpoints)
            {
                int? version = SszRestPaths.MapForkToVersion(fork, resource, httpMethod, out _);
                if (version is null) continue;
                if (!handlers.Any(h => h.HttpMethod == httpMethod && h.Resource == resource && h.Version == version))
                    missing.Add($"{fork}: {httpMethod} {resource} -> v{version}");
            }
        }

        Assert.That(missing, Is.Empty);
    }

    private static readonly (string Method, string Resource, int ExpectedVersion)[] ExplicitFocilRoutes =
    [
        ("POST", SszRestPaths.Payloads, EngineApiVersions.NewPayload.V6),
        ("GET", SszRestPaths.Payloads, EngineApiVersions.GetPayload.V6),
        ("POST", SszRestPaths.Forkchoice, EngineApiVersions.Fcu.V5),
        ("POST", SszRestPaths.PayloadBodiesByHash, EngineApiVersions.PayloadBodiesByHash.V2),
        ("GET", SszRestPaths.PayloadBodiesByRange, EngineApiVersions.PayloadBodiesByRange.V2),
        ("POST", SszRestPaths.PayloadWithWitness, EngineApiVersions.NewPayload.V6),
        ("GET", SszRestPaths.BuiltPayloadWithWitness, EngineApiVersions.GetPayload.V6),
        ("GET", SszRestPaths.InclusionList, EngineApiVersions.GetInclusionList.V1),
    ];

    [Test]
    public void Every_explicit_FOCIL_route_resolves_to_a_registered_handler()
    {
        ISszEndpointHandler[] handlers = BuildHandlers();
        List<string> failures = [];

        foreach ((string method, string resource, int expectedVersion) in ExplicitFocilRoutes)
        {
            int? version = SszRestPaths.MapForkToVersion(
                "bogota",
                resource,
                method,
                TestReleaseSpecs.FocilBogota,
                out bool recognizedResource);

            if (!recognizedResource || version != expectedVersion)
            {
                failures.Add(
                    $"bogota: {method} {resource} expected v{expectedVersion}, got {(version?.ToString() ?? "null")}");
                continue;
            }

            if (!handlers.Any(h =>
                h.HttpMethod == method &&
                h.Resource == resource &&
                h.Version == expectedVersion))
            {
                failures.Add($"bogota: {method} {resource} -> v{expectedVersion} has no registered handler");
            }
        }

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
    }

    [Test]
    public async Task NewPayloadV6_bogota_routes_to_engine_for_explicit_FOCIL()
    {
        _specProvider.GetFinalSpec().Returns(TestReleaseSpecs.FocilBogota);
        _specProvider.GetSpec(Arg.Any<ForkActivation>())
            .Returns(TestReleaseSpecs.FocilBogota);

        _engineModule.engine_newPayloadV6(
                Arg.Any<ExecutionPayloadV4>(),
                Arg.Any<Hash256?[]>(),
                Arg.Any<Hash256?>(),
                Arg.Any<byte[][]?>(),
                Arg.Any<byte[][]?>())
            .Returns(ResultWrapper<PayloadStatusV2>.Success(new PayloadStatusV2
            {
                Status = PayloadStatus.Valid,
                LatestValidHash = TestItem.KeccakA,
                InclusionListSatisfied = true
            }));

        // Reuse the NewPayloadV6RequestWire construction from the existing
        // NewPayloadV6_bogota_is_not_a_standard_fork_route test.
        byte[] body = NewPayloadV6RequestWire.Encode(new NewPayloadV6RequestWire
        {
            ExecutionPayload = new SszExecutionPayloadV4(
                SszTestData.MakeV4Payload(blockAccessList: [0xc0], slotNumber: 0)),
            ParentBeaconBlockRoot = TestItem.KeccakA,
        });

        DefaultHttpContext ctx = MakePostContext(
            "/engine/v1/payloads", body, fork: "bogota");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));

        await _engineModule.Received(1).engine_newPayloadV6(
            Arg.Any<ExecutionPayloadV4>(),
            Arg.Any<Hash256?[]>(),
            Arg.Any<Hash256?>(),
            Arg.Any<byte[][]?>(),
            Arg.Any<byte[][]?>());
    }

    [Test]
    public async Task GetInclusionList_bogota_routes_to_engine_for_explicit_FOCIL()
    {
        _specProvider.GetFinalSpec().Returns(TestReleaseSpecs.FocilBogota);

        InclusionListBytes inclusionList = new(1)
        {
            new ArrayPoolList<byte>((ReadOnlySpan<byte>)[0x01, 0x02])
        };

        _engineModule.engine_getInclusionListV1(Arg.Any<Hash256?>())
            .Returns(ResultWrapper<InclusionListBytes>.Success(inclusionList));

        DefaultHttpContext ctx = MakeGetContext(
            "/engine/v1/inclusion_list", fork: "bogota");

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(ctx.Response.ContentType, Does.Contain(OctetStream));
            Assert.That(ResponseBytes(ctx), Is.Not.Empty);
        }

        await _engineModule.Received(1).engine_getInclusionListV1(
            Arg.Is<Hash256?>(hash => hash == null));
    }

    private static DefaultHttpContext MakeBaseContext(string method, string path, int port)
    {
        DefaultHttpContext ctx = new();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Connection.LocalPort = port;
        ctx.Request.Headers.Authorization = BearerToken;
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static DefaultHttpContext MakePostContext(string path, byte[] body, int port = AuthenticatedPort, string? fork = null)
    {
        DefaultHttpContext ctx = MakeBaseContext("POST", path, port);
        ctx.Request.ContentType = OctetStream;
        ctx.Request.ContentLength = body.Length;
        ctx.Request.Body = new MemoryStream(body);
        if (fork is not null) ctx.Request.Headers[SszMiddleware.ForkHeaderName] = fork;
        return ctx;
    }

    private static DefaultHttpContext MakeGetContext(string path, int port = AuthenticatedPort, string? fork = null)
    {
        DefaultHttpContext ctx = MakeBaseContext("GET", path, port);
        ctx.Request.Headers.Accept = OctetStream;
        ctx.Request.Body = Stream.Null;
        if (fork is not null) ctx.Request.Headers[SszMiddleware.ForkHeaderName] = fork;
        return ctx;
    }

    private static byte[] ResponseBytes(HttpContext ctx)
    {
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        using MemoryStream ms = new();
        ctx.Response.Body.CopyTo(ms);
        return ms.ToArray();
    }

    private static readonly TestCaseData[] NewPayloadRoutingCases =
    [
        new TestCaseData(EngineApiVersions.NewPayload.V1, "paris").SetName("NewPayload_paris_routes_to_V1"),
        new TestCaseData(EngineApiVersions.NewPayload.V2, "shanghai").SetName("NewPayload_shanghai_routes_to_V2"),
    ];

    [TestCaseSource(nameof(NewPayloadRoutingCases))]
    public async Task NewPayload_routes_to_correct_engine_module_version(int version, string fork)
    {
        PayloadStatusV1 status = new() { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA };
        _engineModule.engine_newPayloadV1(Arg.Any<ExecutionPayload>())
            .Returns(ResultWrapper<PayloadStatusV1>.Success(status));
        _engineModule.engine_newPayloadV2(Arg.Any<ExecutionPayload>())
            .Returns(ResultWrapper<PayloadStatusV1>.Success(status));

        byte[] body = version == 1 ? BuildMinimalV1NewPayloadRequest() : BuildMinimalV2NewPayloadRequest();
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", body, fork: fork);

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(ctx.Response.ContentType, Does.Contain(OctetStream));
        }
        await _engineModule.Received(version == 1 ? 1 : 0).engine_newPayloadV1(Arg.Any<ExecutionPayload>());
        await _engineModule.Received(version == 2 ? 1 : 0).engine_newPayloadV2(Arg.Any<ExecutionPayload>());
    }

    [TestCase(StatusCodes.Status200OK, TestName = "NewPayload_success_is_reported_to_json_rpc_stats")]
    [TestCase(StatusCodes.Status422UnprocessableEntity, TestName = "NewPayload_client_error_is_reported_to_json_rpc_stats")]
    [TestCase(StatusCodes.Status500InternalServerError, TestName = "NewPayload_server_error_is_reported_to_json_rpc_stats")]
    public async Task NewPayload_is_reported_to_json_rpc_stats_with_handling_time(int expectedStatus)
    {
        PayloadStatusV1 status = new() { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA };
        _engineModule.engine_newPayloadV1(Arg.Any<ExecutionPayload>())
            .Returns(async _ =>
            {
                await Task.Delay(50);
                return expectedStatus switch
                {
                    StatusCodes.Status200OK => ResultWrapper<PayloadStatusV1>.Success(status),
                    StatusCodes.Status422UnprocessableEntity => ResultWrapper<PayloadStatusV1>.Fail("invalid", ErrorCodes.InvalidParams),
                    _ => throw new InvalidOperationException("simulated server error")
                };
            });

        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", BuildMinimalV1NewPayloadRequest(), fork: "paris");

        await _middleware.InvokeAsync(ctx);

        object?[] args = _localStats.ReceivedCalls()
            .Single(static c => c.GetMethodInfo().Name == nameof(IJsonRpcLocalStats.ReportCall))
            .GetArguments();
        RpcReport report = (RpcReport)args[0]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(expectedStatus));
            Assert.That(report.Method, Is.EqualTo(nameof(IEngineRpcModule.engine_newPayloadV1)));
            Assert.That(report.Transport, Is.EqualTo(RpcTransport.SszRest));
            Assert.That(report.Success, Is.EqualTo(expectedStatus == StatusCodes.Status200OK));
            Assert.That(report.HandlingTimeMicroseconds, Is.GreaterThanOrEqualTo(40_000));
            Assert.That(args[1], Is.EqualTo(report.HandlingTimeMicroseconds));
            Assert.That(args[2], Is.EqualTo(ResponseBytes(ctx).LongLength).And.GreaterThan(0));
        }
    }

    [Test]
    public void Handlers_report_engine_methods_of_their_requested_version()
    {
        HashSet<string> engineMethods = typeof(IEngineRpcModule).GetMethods().Select(static m => m.Name).ToHashSet();
        ISszEndpointHandler[] handlers = BuildHandlers();

        using (Assert.EnterMultipleScope())
        {
            foreach (ISszEndpointHandler handler in handlers)
            {
                string route = $"{handler.HttpMethod} {SszRestPaths.BasePath}{handler.Resource}";
                if (handler.Resource == SszRestPaths.BuiltPayloadWithWitness)
                {
                    // No JSON-RPC equivalent, so it keeps its route name.
                    Assert.That(handler.ReportName, Is.EqualTo(route));
                    continue;
                }

                Assert.That(engineMethods, Does.Contain(handler.ReportName), route);
                if (handler.Version is int version)
                    Assert.That(handler.ReportName, Does.EndWith($"V{version}"), $"{route} v{version}");
            }

            Assert.That(handlers.Select(static h => h.ReportName), Is.Unique);
            Assert.That(handlers.Select(static h => h.ReportName), Does.Contain(nameof(IEngineRpcModule.engine_getPayloadV1)));
        }
    }

    private static readonly TestCaseData[] GetPayloadRoutingCases =
    [
        new TestCaseData(EngineApiVersions.GetPayload.V1, "paris").SetName("GetPayload_paris_routes_to_V1"),
        new TestCaseData(EngineApiVersions.GetPayload.V2, "shanghai").SetName("GetPayload_shanghai_routes_to_V2"),
    ];

    [TestCaseSource(nameof(GetPayloadRoutingCases))]
    public async Task GetPayload_routes_to_correct_handler_with_no_store_header(int version, string fork)
    {
        // BuiltPayloadParis needs block_value, sourced from engine_getPayloadV2.
        _engineModule.engine_getPayloadV2(Arg.Any<byte[]>())
            .Returns(ResultWrapper<GetPayloadV2Result?>.Success(new GetPayloadV2Result(MakeMinimalBlock(), UInt256.One)));

        DefaultHttpContext ctx = MakeGetContext("/engine/v1/payloads/0x0102030405060708", fork: fork);

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(ctx.Response.Headers["Cache-Control"].ToString(), Does.Contain("no-store"));
        }
        await _engineModule.DidNotReceive().engine_getPayloadV1(Arg.Any<byte[]>());
        await _engineModule.Received(1).engine_getPayloadV2(Arg.Any<byte[]>());
    }

    private static readonly TestCaseData[] ForkchoiceRoutingCases =
    [
        new TestCaseData("paris", EngineApiVersions.Fcu.V1).SetName("Forkchoice_paris_routes_to_V1"),
        new TestCaseData("shanghai", EngineApiVersions.Fcu.V2).SetName("Forkchoice_shanghai_routes_to_V2"),
        new TestCaseData("cancun", EngineApiVersions.Fcu.V3).SetName("Forkchoice_cancun_routes_to_V3"),
        new TestCaseData("amsterdam", EngineApiVersions.Fcu.V4).SetName("Forkchoice_amsterdam_routes_to_V4"),
    ];

    [TestCaseSource(nameof(ForkchoiceRoutingCases))]
    public async Task Forkchoice_calls_correct_engine_module_version(string fork, int version)
    {
        ForkchoiceUpdatedV1Result fcuResult = new()
        {
            PayloadStatus = new PayloadStatusV1 { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA }
        };
        _engineModule.engine_forkchoiceUpdatedV1(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>())
            .Returns(ResultWrapper<ForkchoiceUpdatedV1Result>.Success(fcuResult));
        _engineModule.engine_forkchoiceUpdatedV2(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>())
            .Returns(ResultWrapper<ForkchoiceUpdatedV1Result>.Success(fcuResult));
        _engineModule.engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>())
            .Returns(ResultWrapper<ForkchoiceUpdatedV1Result>.Success(fcuResult));
        _engineModule.engine_forkchoiceUpdatedV4(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>(), Arg.Any<BitArray?>())
            .Returns(ResultWrapper<ForkchoiceUpdatedV1Result>.Success(fcuResult));

        byte[] body = version == 4 ? BuildForkchoiceV4Request() : BuildForkchoiceRequest();
        DefaultHttpContext ctx = MakePostContext("/engine/v1/forkchoice", body, fork: fork);

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));

        int v1Calls = version == 1 ? 1 : 0;
        int v2Calls = version == 2 ? 1 : 0;
        int v3Calls = version == 3 ? 1 : 0;
        int v4Calls = version == 4 ? 1 : 0;
        await _engineModule.Received(v1Calls).engine_forkchoiceUpdatedV1(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>());
        await _engineModule.Received(v2Calls).engine_forkchoiceUpdatedV2(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>());
        await _engineModule.Received(v3Calls).engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>());
        await _engineModule.Received(v4Calls).engine_forkchoiceUpdatedV4(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>(), Arg.Any<BitArray?>());
    }

    [Test]
    public async Task Forkchoice_v4_passes_custody_columns()
    {
        ForkchoiceUpdatedV1Result fcuResult = new()
        {
            PayloadStatus = new PayloadStatusV1 { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA }
        };
        _engineModule.engine_forkchoiceUpdatedV4(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>(), Arg.Any<BitArray?>())
            .Returns(ResultWrapper<ForkchoiceUpdatedV1Result>.Success(fcuResult));

        BitArray custodyColumns = CustodyColumnsFixture();
        DefaultHttpContext ctx = MakePostContext("/engine/v1/forkchoice", BuildForkchoiceV4Request(custodyColumns), fork: "amsterdam");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        await _engineModule.Received(1).engine_forkchoiceUpdatedV4(
            Arg.Any<ForkchoiceStateV1>(),
            Arg.Any<PayloadAttributes?>(),
            Arg.Is<BitArray>(actual => BitsEqual(actual, custodyColumns)));
    }

    [Test]
    public async Task Forkchoice_v5_passes_custody_columns_for_explicit_FOCIL()
    {
        ForkchoiceUpdatedV2Result fcuResult = new()
        {
            PayloadStatus = new PayloadStatusV2 { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA }
        };
        _engineModule.engine_forkchoiceUpdatedV5(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>(), Arg.Any<BitArray?>())
            .Returns(ResultWrapper<ForkchoiceUpdatedV2Result>.Success(fcuResult));

        BitArray custodyColumns = CustodyColumnsFixture();
        IReleaseSpec focilBogota = CreateFocilBogotaSpec();
        _specProvider.GetFinalSpec().Returns(focilBogota);
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(focilBogota);
        DefaultHttpContext ctx = MakePostContext("/engine/v1/forkchoice", BuildForkchoiceV5Request(custodyColumns), fork: "bogota");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        await _engineModule.Received(1).engine_forkchoiceUpdatedV5(
            Arg.Any<ForkchoiceStateV1>(),
            Arg.Any<PayloadAttributes?>(),
            Arg.Is<BitArray>(actual => BitsEqual(actual, custodyColumns)));
    }

    [Test]
    public async Task GetBlobsV1_returns_200_when_all_blobs_present()
    {
        byte[] blob = new byte[131072];
        byte[] proof = new byte[48];
        BlobAndProofV1 bap = new(blob, proof);
        _engineModule.engine_getBlobsV1(Arg.Any<byte[][]>())
            .Returns(ResultWrapper<IReadOnlyList<BlobAndProofV1?>>.Success([bap]));

        byte[] body = BuildHashListRequest([TestItem.KeccakA.Bytes.ToArray()]);
        DefaultHttpContext ctx = MakePostContext("/engine/v1/blobs/v1", body);

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        await _engineModule.Received(1).engine_getBlobsV1(Arg.Any<byte[][]>());
        await _engineModule.DidNotReceive().engine_getBlobsV2(Arg.Any<byte[][]>());
        await _engineModule.DidNotReceive().engine_getBlobsV3(Arg.Any<byte[][]>());
    }

    [TestCase("/engine/v1/blobs/v2", false)]
    [TestCase("/engine/v1/blobs/v3", true)]
    public async Task GetBlobsV2V3_routes_to_correct_engine_method(string path, bool isV3)
    {
        _engineModule.engine_getBlobsV2(Arg.Any<byte[][]>())
            .Returns(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Success(null));
        _engineModule.engine_getBlobsV3(Arg.Any<byte[][]>())
            .Returns(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Success(null));

        DefaultHttpContext ctx = MakePostContext(path, BuildHashListRequest([]));

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status204NoContent));
        await _engineModule.Received(isV3 ? 0 : 1).engine_getBlobsV2(Arg.Any<byte[][]>());
        await _engineModule.Received(isV3 ? 1 : 0).engine_getBlobsV3(Arg.Any<byte[][]>());
    }

    [Test]
    public async Task GetBlobsV4_routes_to_engine_getBlobsV4()
    {
        _engineModule.engine_getBlobsV4(Arg.Any<byte[][]>(), Arg.Any<System.Collections.BitArray>())
            .Returns(ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?>.Success(null));

        GetBlobsV4RequestWire request = new()
        {
            BlobVersionedHashes = [],
            IndicesBitarray = new System.Collections.BitArray(128)
        };
        byte[] body = GetBlobsV4RequestWire.Encode(request);
        DefaultHttpContext ctx = MakePostContext("/engine/v1/blobs/v4", body);

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status204NoContent));
        await _engineModule.Received(1).engine_getBlobsV4(Arg.Any<byte[][]>(), Arg.Any<System.Collections.BitArray>());
    }

    [Test]
    public async Task GetBlobsV4_accepts_indices_with_fewer_set_bits_than_hashes()
    {
        Hash256[] requestHashes = [TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC, TestItem.KeccakD, TestItem.KeccakE];
        System.Collections.BitArray indices = new(BlobCellMask.CellCount);
        indices.Set(0, true);
        indices.Set(2, true);
        indices.Set(4, true);

        byte[][]? forwardedHashes = null;
        System.Collections.BitArray? forwardedIndices = null;
        _engineModule.engine_getBlobsV4(
                Arg.Do<byte[][]>(h => forwardedHashes = h),
                Arg.Do<System.Collections.BitArray>(i => forwardedIndices = i))
            .Returns(ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?>.Success(new BlobCellsAndProofs?[requestHashes.Length]));

        byte[] body = GetBlobsV4RequestWire.Encode(new GetBlobsV4RequestWire
        {
            BlobVersionedHashes = requestHashes,
            IndicesBitarray = indices
        });
        DefaultHttpContext ctx = MakePostContext("/engine/v1/blobs/v4", body);

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        await _engineModule.Received(1).engine_getBlobsV4(Arg.Any<byte[][]>(), Arg.Any<System.Collections.BitArray>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forwardedHashes, Is.Not.Null);
            Assert.That(forwardedIndices, Is.Not.Null);
        }
        GetBlobsV4ResponseWire.Decode(new ReadOnlySequence<byte>(ResponseBytes(ctx)), out GetBlobsV4ResponseWire decoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(forwardedHashes!, Is.EqualTo(requestHashes.Select(h => h.Bytes.ToArray()).ToArray()),
                "hashes must reach the engine verbatim");
            Assert.That(BitsEqual(forwardedIndices!, indices), Is.True,
                "indices must reach the engine verbatim");
            Assert.That(decoded.Entries, Has.Length.EqualTo(requestHashes.Length),
                "the encoder must emit exactly one entry per engine-result element");
        }
    }

    [Test]
    public async Task GetBlobsV4_response_entries_mirror_request_with_unavailable_entries()
    {
        System.Collections.BitArray indices = new(BlobCellMask.CellCount);
        indices.Set(0, true);

        BlobCellsAndProofs available = new()
        {
            Available = true,
            BlobCells = [new byte[SszBlobCell.BlobCellLength]],
            Proofs = [new byte[SszKzgCommitment.KzgCommitmentLength]],
            RequestedMask = BlobCellMask.FromIndices([0])
        };

        _engineModule.engine_getBlobsV4(Arg.Any<byte[][]>(), Arg.Any<System.Collections.BitArray>())
            .Returns(ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?>.Success(new BlobCellsAndProofs?[] { available, null }));

        byte[] body = GetBlobsV4RequestWire.Encode(new GetBlobsV4RequestWire
        {
            BlobVersionedHashes = [TestItem.KeccakA, TestItem.KeccakB],
            IndicesBitarray = indices
        });
        DefaultHttpContext ctx = MakePostContext("/engine/v1/blobs/v4", body);

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        GetBlobsV4ResponseWire.Decode(new ReadOnlySequence<byte>(ResponseBytes(ctx)), out GetBlobsV4ResponseWire decoded);
        BlobV4EntryWire[]? entries = decoded.Entries;
        Assert.That(entries, Has.Length.EqualTo(2),
            "the encoder must emit exactly one entry per engine-result element");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries![0].Available, Is.True);
            Assert.That(entries[1].Available, Is.False, "missing blob surfaces as available=false, not a dropped entry");
        }
    }

    [Test]
    public async Task GetBlobsV4_truncated_body_returns_400_decode_error_without_reaching_engine()
    {
        byte[] body = GetBlobsV4RequestWire.Encode(new GetBlobsV4RequestWire
        {
            BlobVersionedHashes = [TestItem.KeccakA],
            IndicesBitarray = new System.Collections.BitArray(BlobCellMask.CellCount)
        });
        DefaultHttpContext ctx = MakePostContext("/engine/v1/blobs/v4", body[..^1]);

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest),
                "a malformed V4 body is a 400 ssz-decode-error like on every other SSZ endpoint");
            Assert.That(System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx)), Does.Contain("ssz-decode-error"));
        }
        await _engineModule.DidNotReceive().engine_getBlobsV4(Arg.Any<byte[][]>(), Arg.Any<System.Collections.BitArray>());
    }

    private static readonly TestCaseData[] BodiesByHashRoutingCases =
    [
        new TestCaseData(EngineApiVersions.PayloadBodiesByHash.V1, "shanghai").SetName("BodiesByHash_shanghai_routes_to_V1"),
        new TestCaseData(EngineApiVersions.PayloadBodiesByHash.V2, "amsterdam").SetName("BodiesByHash_amsterdam_routes_to_V2"),
    ];

    [TestCaseSource(nameof(BodiesByHashRoutingCases))]
    public async Task GetPayloadBodiesByHash_routes_to_correct_engine_method(int version, string fork)
    {
        _engineModule.engine_getPayloadBodiesByHashV1(Arg.Any<IReadOnlyList<Hash256>>())
            .Returns(ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV1Result?>>.Success(
                [new ExecutionPayloadBodyV1Result([], null)]));
        _engineModule.engine_getPayloadBodiesByHashV2(Arg.Any<IReadOnlyList<Hash256>>())
            .Returns(ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV2Result?>>.Success(
                [new ExecutionPayloadBodyV2Result([], null, null)]));

        byte[] body = BuildPayloadBodiesByHashRequest([TestItem.KeccakA]);
        DefaultHttpContext ctx = MakePostContext("/engine/v1/bodies/hash", body, fork: fork);

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        _engineModule.Received(version == 1 ? 1 : 0).engine_getPayloadBodiesByHashV1(Arg.Any<IReadOnlyList<Hash256>>());
        await _engineModule.Received(version == 2 ? 1 : 0).engine_getPayloadBodiesByHashV2(Arg.Any<IReadOnlyList<Hash256>>());
    }

    [Test]
    public async Task GetPayloadBodiesByHash_marks_out_of_fork_blocks_unavailable([Values] bool chainSpecBased)
    {
        Hash256 inFork = TestItem.KeccakA;
        Hash256 outOfFork = TestItem.KeccakB;
        _engineModule.engine_getPayloadBodiesByHashV1(Arg.Any<IReadOnlyList<Hash256>>())
            .Returns(ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV1Result?>>.Success(
                [new ExecutionPayloadBodyV1Result([], null), new ExecutionPayloadBodyV1Result([], null)]));

        BlockHeader shanghaiHeader = Build.A.BlockHeader.WithNumber(10).WithTimestamp(1_000UL).TestObject;
        BlockHeader cancunHeader = Build.A.BlockHeader.WithNumber(20).WithTimestamp(2_000UL).TestObject;
        _blockFinder.FindHeader(inFork).Returns(shanghaiHeader);
        _blockFinder.FindHeader(outOfFork).Returns(cancunHeader);
        if (chainSpecBased)
        {
            _specProvider = CreateChainSpecProvider();
            _middleware = BuildMiddleware();
        }
        else
        {
            _specProvider.GetSpec(Arg.Is<ForkActivation>(fa => fa.Timestamp == 1_000UL)).Returns(Shanghai.Instance);
            _specProvider.GetSpec(Arg.Is<ForkActivation>(fa => fa.Timestamp == 2_000UL)).Returns(Cancun.Instance);
        }

        byte[] body = BuildPayloadBodiesByHashRequest([inFork, outOfFork]);
        DefaultHttpContext ctx = MakePostContext("/engine/v1/bodies/hash", body, fork: "shanghai");

        await _middleware.InvokeAsync(ctx);

        byte[] resp = ResponseBytes(ctx);
        PayloadBodiesV1ResponseWire.Decode(new ReadOnlySequence<byte>(resp), out PayloadBodiesV1ResponseWire decoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(decoded.Entries, Has.Length.EqualTo(2));
            Assert.That(decoded.Entries![0].Available, Is.True, "Shanghai block at /shanghai/bodies must stay available");
            Assert.That(decoded.Entries[1].Available, Is.False, "Cancun block at /shanghai/bodies must surface as unavailable");
        }
    }

    [Test]
    public async Task GetPayloadBodiesByRange_marks_out_of_fork_chainspec_blocks_unavailable()
    {
        _specProvider = CreateChainSpecProvider();
        _middleware = BuildMiddleware();
        _engineModule.engine_getPayloadBodiesByRangeV1(10, 2)
            .Returns(ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV1Result?>>.Success(
                [new ExecutionPayloadBodyV1Result([], null), new ExecutionPayloadBodyV1Result([], null)]));

        _blockFinder.FindHeader(10UL).Returns(Build.A.BlockHeader.WithNumber(10).WithTimestamp(1_000UL).TestObject);
        _blockFinder.FindHeader(11UL).Returns(Build.A.BlockHeader.WithNumber(11).WithTimestamp(2_000UL).TestObject);

        DefaultHttpContext ctx = MakeGetContext("/engine/v1/bodies", fork: "shanghai");
        ctx.Request.QueryString = new QueryString("?from=10&count=2");

        await _middleware.InvokeAsync(ctx);

        PayloadBodiesV1ResponseWire.Decode(new ReadOnlySequence<byte>(ResponseBytes(ctx)), out PayloadBodiesV1ResponseWire decoded);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(decoded.Entries, Has.Length.EqualTo(2));
            Assert.That(decoded.Entries![0].Available, Is.True);
            Assert.That(decoded.Entries[1].Available, Is.False);
        }
    }

    private static readonly TestCaseData[] BodiesByRangeRoutingCases =
    [
        new TestCaseData(EngineApiVersions.PayloadBodiesByRange.V1, "shanghai").SetName("BodiesByRange_shanghai_routes_to_V1"),
        new TestCaseData(EngineApiVersions.PayloadBodiesByRange.V2, "amsterdam").SetName("BodiesByRange_amsterdam_routes_to_V2"),
    ];

    [TestCaseSource(nameof(BodiesByRangeRoutingCases))]
    public async Task GetPayloadBodiesByRange_routes_to_correct_engine_method_with_correct_args(int version, string fork)
    {
        const ulong expectedStart = 7;
        const ulong expectedCount = 3;

        ulong v1Start = ulong.MaxValue, v1Count = ulong.MaxValue;
        ulong v2Start = ulong.MaxValue, v2Count = ulong.MaxValue;

        _engineModule
            .engine_getPayloadBodiesByRangeV1(Arg.Do<ulong>(s => v1Start = s), Arg.Do<ulong>(c => v1Count = c))
            .Returns(ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV1Result?>>.Success([]));
        _engineModule
            .engine_getPayloadBodiesByRangeV2(Arg.Do<ulong>(s => v2Start = s), Arg.Do<ulong>(c => v2Count = c))
            .Returns(ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV2Result?>>.Success([]));

        // The range endpoint is now GET with from/count as query parameters.
        DefaultHttpContext ctx = MakeGetContext("/engine/v1/bodies", fork: fork);
        ctx.Request.QueryString = new QueryString($"?from={expectedStart}&count={expectedCount}");

        await _middleware.InvokeAsync(ctx);

        await _engineModule.Received(version == 1 ? 1 : 0).engine_getPayloadBodiesByRangeV1(Arg.Any<ulong>(), Arg.Any<ulong>());
        await _engineModule.Received(version == 2 ? 1 : 0).engine_getPayloadBodiesByRangeV2(Arg.Any<ulong>(), Arg.Any<ulong>());

        ulong capturedStart = version == 1 ? v1Start : v2Start;
        ulong capturedCount = version == 1 ? v1Count : v2Count;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(capturedStart, Is.EqualTo(expectedStart));
            Assert.That(capturedCount, Is.EqualTo(expectedCount));
        }
    }

    [Test]
    public async Task Capabilities_advertises_all_supported_fork_schemas()
    {
        DefaultHttpContext ctx = MakeGetContext("/engine/v1/capabilities");
        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        using System.Text.Json.JsonDocument response = System.Text.Json.JsonDocument.Parse(ResponseBytes(ctx));
        string[] forks = response.RootElement.GetProperty("supported_forks").EnumerateArray()
            .Select(static fork => fork.GetString()!).ToArray();
        Assert.That(forks, Is.EqualTo(SszRestPaths.SupportedForksOrdered));
    }

    [Test]
    public async Task Capabilities_advertises_bogota_for_explicit_FOCIL()
    {
        _specProvider.GetFinalSpec().Returns(TestReleaseSpecs.FocilBogota);
        DefaultHttpContext ctx = MakeGetContext("/engine/v1/capabilities");

        await _middleware.InvokeAsync(ctx);

        using System.Text.Json.JsonDocument response = System.Text.Json.JsonDocument.Parse(ResponseBytes(ctx));
        string[] forks = response.RootElement.GetProperty("supported_forks").EnumerateArray()
            .Select(static fork => fork.GetString()!).ToArray();
        Assert.That(forks, Is.EqualTo(SszRestPaths.GetSupportedForks(TestReleaseSpecs.FocilBogota)));
    }

    [Test]
    public async Task Capabilities_advertises_inclusion_list_only_for_explicit_FOCIL()
    {
        foreach (IReleaseSpec spec in new[] { Bogota.Instance, TestReleaseSpecs.FocilBogota })
        {
            _specProvider.GetFinalSpec().Returns(spec);
            DefaultHttpContext ctx = MakeGetContext("/engine/v1/capabilities");

            await _middleware.InvokeAsync(ctx);

            using System.Text.Json.JsonDocument response = System.Text.Json.JsonDocument.Parse(ResponseBytes(ctx));
            string[] forks = response.RootElement.GetProperty("supported_forks").EnumerateArray()
                .Select(static fork => fork.GetString()!).ToArray();
            string[] endpoints = response.RootElement.GetProperty("fork_scoped_endpoints").EnumerateArray()
                .Select(static endpoint => endpoint.GetString()!).ToArray();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(forks, Is.EqualTo(SszRestPaths.GetSupportedForks(spec)));
                Assert.That(endpoints.Contains(SszRestPaths.InclusionList), Is.EqualTo(spec.IsEip7805Enabled));
            }
        }
    }

    [Test]
    public async Task Capabilities_selects_the_cached_variant_for_alternating_specs()
    {
        foreach (IReleaseSpec spec in new[] { Bogota.Instance, TestReleaseSpecs.FocilBogota, Bogota.Instance, TestReleaseSpecs.FocilBogota })
        {
            _specProvider.GetFinalSpec().Returns(spec);
            DefaultHttpContext ctx = MakeGetContext("/engine/v1/capabilities");

            await _middleware.InvokeAsync(ctx);

            using System.Text.Json.JsonDocument response = System.Text.Json.JsonDocument.Parse(ResponseBytes(ctx));
            string[] forks = response.RootElement.GetProperty("supported_forks").EnumerateArray()
                .Select(static fork => fork.GetString()!).ToArray();
            string[] endpoints = response.RootElement.GetProperty("fork_scoped_endpoints").EnumerateArray()
                .Select(static endpoint => endpoint.GetString()!).ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(forks, Is.EqualTo(SszRestPaths.GetSupportedForks(spec)));
                Assert.That(endpoints.Contains(SszRestPaths.InclusionList), Is.EqualTo(spec.IsEip7805Enabled));
            }
        }
    }

    [Test]
    public async Task Capabilities_advertises_every_fork_scoped_endpoint_for_explicit_FOCIL()
    {
        _specProvider.GetFinalSpec().Returns(TestReleaseSpecs.FocilBogota);
        DefaultHttpContext ctx = MakeGetContext("/engine/v1/capabilities");
        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        using System.Text.Json.JsonDocument response = System.Text.Json.JsonDocument.Parse(ResponseBytes(ctx));
        string[] endpoints = response.RootElement.GetProperty("fork_scoped_endpoints").EnumerateArray()
            .Select(static endpoint => endpoint.GetString()!).ToArray();
        Assert.That(endpoints, Is.EquivalentTo(new[] { "payloads", "forkchoice", "bodies", "payloads/witness", "payloads/{payloadId}/witness", "inclusion_list" }));
    }

    [Test]
    public async Task Capabilities_advertises_exactly_the_registered_blob_versions()
    {
        DefaultHttpContext ctx = MakeGetContext("/engine/v1/capabilities");
        await _middleware.InvokeAsync(ctx);

        using System.Text.Json.JsonDocument response = System.Text.Json.JsonDocument.Parse(ResponseBytes(ctx));
        string[] advertised = response.RootElement.GetProperty("independently_versioned").GetProperty(SszRestPaths.Blobs).EnumerateArray()
            .Select(static version => version.GetString()!).ToArray();
        Assert.That(advertised, Is.EquivalentTo(BuildHandlers().Where(static h => h.Resource == SszRestPaths.Blobs).Select(static h => $"v{h.Version}")));
    }

    [Test]
    public async Task ClientVersion_returns_non_empty_response()
    {
        ClientVersionV1[] response = [new ClientVersionV1()];
        _engineModule.engine_getClientVersionV1(default)
            .ReturnsForAnyArgs(ResultWrapper<ClientVersionV1[]>.Success(response));

        DefaultHttpContext ctx = MakeGetContext("/engine/v1/identity");

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(ctx.Response.ContentType, Does.Contain("application/json"));
            Assert.That(ResponseBytes(ctx).Length, Is.GreaterThan(0));
        }
    }

    [Test]
    public async Task Authentication_failure_returns_401_and_does_not_call_engine_module()
    {
        _auth.Authenticate(Arg.Any<string>()).Returns(false);

        byte[] body = BuildMinimalV1NewPayloadRequest();
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", body, fork: "paris");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status401Unauthorized));
        await _engineModule.DidNotReceive().engine_newPayloadV1(Arg.Any<ExecutionPayload>());
    }

    [Test]
    public async Task Oversized_body_returns_413_without_calling_engine_module()
    {
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", [], fork: "paris");
        ctx.Request.ContentLength = SszMiddleware.MaxBodySize + 1;
        ctx.Request.Body = new MemoryStream(new byte[1]);

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status413PayloadTooLarge));
        await _engineModule.DidNotReceive().engine_newPayloadV1(Arg.Any<ExecutionPayload>());
    }

    [Test]
    public async Task Unknown_engine_path_returns_404_without_delegating_to_next()
    {
        bool nextInvoked = false;
        SszMiddleware mw = BuildMiddleware(_ => { nextInvoked = true; return Task.CompletedTask; });
        DefaultHttpContext ctx = MakePostContext("/engine/v1/unknown-resource", [], fork: "paris");

        await mw.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status404NotFound));
            Assert.That(nextInvoked, Is.False, "SSZ middleware should reply 404 itself, not delegate to JSON-RPC");
        }
    }

    // Each case is a different routing rejection that must NOT reach the engine module:
    // extra segments on a non-AcceptsPathExtra handler, runs of '/' inside the path.
    [TestCase("/engine/v1/payloads/foo/bar", TestName = "Extra_segments_on_non_path_handler_404")]
    [TestCase("/engine/v1/payloads//abc", TestName = "Consecutive_slashes_404")]
    public async Task POST_with_malformed_path_returns_404(string path)
    {
        DefaultHttpContext ctx = MakePostContext(path, [], fork: "paris");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status404NotFound));
        await _engineModule.DidNotReceive().engine_newPayloadV1(Arg.Any<ExecutionPayload>());
    }

    private static readonly TestCaseData[] MalformedSszBodyCases =
    [
        new TestCaseData("/engine/v1/payloads", "paris").SetName("Malformed_ssz_payloads_returns_400"),
        new TestCaseData(WitnessPath, WitnessFork).SetName("Malformed_ssz_payloads_witness_returns_400"),
    ];

    [TestCaseSource(nameof(MalformedSszBodyCases))]
    public async Task Malformed_ssz_body_returns_400_without_propagating_exception(string path, string fork)
    {
        byte[] garbage = new byte[64];
        new Random(42).NextBytes(garbage);

        DefaultHttpContext ctx = MakePostContext(path, garbage, fork: fork);

        Func<Task> act = () => _middleware.InvokeAsync(ctx);

        Assert.That(async () => await act(), Throws.Nothing);
        // Per execution-apis #793: malformed SSZ encoding maps to 400 Bad Request.
        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
    }

    [Test]
    public async Task Truncated_body_with_overstated_content_length_returns_400()
    {
        byte[] body = new byte[16];
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", body, fork: "paris");
        // Declare more bytes than the stream will deliver — ReadAtLeastAsync returns short.
        ctx.Request.ContentLength = body.Length + 64;

        Func<Task> act = () => _middleware.InvokeAsync(ctx);

        Assert.That(async () => await act(), Throws.Nothing);
        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
    }

    [Test]
    public async Task GetBlobsV1_null_result_data_returns_204_no_content()
    {
        _engineModule.engine_getBlobsV1(Arg.Any<byte[][]>())
            .Returns(ResultWrapper<IReadOnlyList<BlobAndProofV1?>>.Success(null!));

        byte[] body = BuildHashListRequest([TestItem.KeccakA.Bytes.ToArray()]);
        DefaultHttpContext ctx = MakePostContext("/engine/v1/blobs/v1", body);

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status204NoContent));
            Assert.That(ResponseBytes(ctx), Is.Empty, "204 responses must have no body");
        }
    }

    [Test]
    public async Task Unknown_version_for_versioned_endpoint_returns_404()
    {
        DefaultHttpContext ctx = MakeGetContext("/engine/v99/payloads/0x0102030405060708");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status404NotFound));
    }

    [Test]
    public async Task Server_error_skips_WriteError_when_request_already_aborted()
    {
        // Engine module throws — the middleware's outer catch normally writes a 500 error
        // and calls ctx.Response.WriteAsync. If the inner code already aborted the request
        // (encode failure path: WriteSszAsync calls ctx.Abort), the WriteAsync would throw
        // a secondary OperationCanceledException, producing a duplicate exception log.
        // The fix: the outer catch checks RequestAborted and skips the error write.
        // Simulate the encode-failure → ctx.Abort() effect by cancelling RequestAborted after the body is read.
        // DefaultHttpContext's Abort() is a no-op without a real lifetime feature, so we
        // signal the cancellation directly to drive the catch's IsCancellationRequested branch.
        using CancellationTokenSource cts = new();
        _engineModule.engine_newPayloadV1(Arg.Any<ExecutionPayload>())
            .Returns<Task<ResultWrapper<PayloadStatusV1>>>(_ =>
            {
                cts.Cancel();
                throw new InvalidOperationException("simulated server error");
            });

        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", BuildMinimalV1NewPayloadRequest(), fork: "paris");
        ctx.RequestAborted = cts.Token;

        await _middleware.InvokeAsync(ctx);

        // With the fix: the outer catch sees RequestAborted is cancelled and does NOT
        // call WriteErrorAsync. StatusCode remains the DefaultHttpContext default (200);
        // crucially it must NOT be 500.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.Not.EqualTo(StatusCodes.Status500InternalServerError));
            Assert.That(ResponseBytes(ctx), Is.Empty, "aborted request must not have an error body written");
        }
    }

    [TestCaseSource(nameof(DisconnectAfterBodyReadCases))]
    public async Task Client_disconnect_after_the_body_is_read_is_a_client_error_unless_the_handler_fails(Exception? handlerError, bool expectsError)
    {
        TestErrorLogManager logManager = new();
        SszMiddleware middleware = ActivatorUtilities.CreateInstance<SszMiddleware>(_services!, (RequestDelegate)(_ => Task.CompletedTask), logManager);
        using CancellationTokenSource cts = new();
        _engineModule.engine_newPayloadV1(Arg.Any<ExecutionPayload>())
            .Returns<Task<ResultWrapper<PayloadStatusV1>>>(_ =>
            {
                cts.Cancel();
                return handlerError is null
                    ? Task.FromResult(ResultWrapper<PayloadStatusV1>.Success(new PayloadStatusV1 { Status = PayloadStatus.Valid }))
                    : Task.FromException<ResultWrapper<PayloadStatusV1>>(handlerError);
            });
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", BuildMinimalV1NewPayloadRequest(), fork: "paris");
        ctx.RequestAborted = cts.Token;
        long clientErrors = Metrics.SszRestRequestsClientErrorTotal;
        long serverErrors = Metrics.SszRestRequestsServerErrorTotal;

        await middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logManager.Errors, expectsError ? Has.Count.EqualTo(1) : Is.Empty);
            Assert.That(Metrics.SszRestRequestsClientErrorTotal, Is.EqualTo(clientErrors + (expectsError ? 0 : 1)));
            Assert.That(Metrics.SszRestRequestsServerErrorTotal, Is.EqualTo(serverErrors + (expectsError ? 1 : 0)));
        }
    }

    private static IEnumerable<TestCaseData> DisconnectAfterBodyReadCases()
    {
        yield return new TestCaseData(null, false).SetArgDisplayNames("Response is not written");
        yield return new TestCaseData(new OperationCanceledException(), false).SetArgDisplayNames("Handler is canceled");
        yield return new TestCaseData(new InvalidOperationException("handler"), true).SetArgDisplayNames("Handler fails");
    }

    [TestCaseSource(nameof(BodyReadErrorCases))]
    public async Task Body_the_client_does_not_send_is_a_client_error_without_an_error_log(Exception readError, bool abortOnRead, int? expectedStatus, string? expectedMessage)
    {
        TestErrorLogManager logManager = new();
        SszMiddleware middleware = ActivatorUtilities.CreateInstance<SszMiddleware>(_services!, (RequestDelegate)(_ => Task.CompletedTask), logManager);
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", BuildMinimalV1NewPayloadRequest(), fork: "paris");
        using CancellationTokenSource cts = new();
        ctx.Request.Body = new UnreadableBodyStream(readError, abortOnRead ? cts : null);
        ctx.RequestAborted = cts.Token;
        long clientErrors = Metrics.SszRestRequestsClientErrorTotal;
        long serverErrors = Metrics.SszRestRequestsServerErrorTotal;

        await middleware.InvokeAsync(ctx);

        string response = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logManager.Errors, Is.Empty);
            Assert.That(Metrics.SszRestRequestsClientErrorTotal, Is.EqualTo(clientErrors + 1));
            Assert.That(Metrics.SszRestRequestsServerErrorTotal, Is.EqualTo(serverErrors));
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(expectedStatus ?? StatusCodes.Status200OK));
            Assert.That(response, expectedMessage is null ? Is.Empty : Does.Contain(expectedMessage));
        }
        await _engineModule.DidNotReceive().engine_newPayloadV1(Arg.Any<ExecutionPayload>());
    }

    private static IEnumerable<TestCaseData> BodyReadErrorCases()
    {
        yield return new TestCaseData(new BadHttpRequestException("Unexpected end of request content.", StatusCodes.Status400BadRequest), false, StatusCodes.Status400BadRequest, "Request body could not be read")
            .SetArgDisplayNames("Kestrel short body");
        yield return new TestCaseData(new BadHttpRequestException("Request body too large. The max request body size is 10 bytes.", StatusCodes.Status413PayloadTooLarge), false, StatusCodes.Status413PayloadTooLarge, "The max request body size is 10 bytes.")
            .SetArgDisplayNames("Kestrel body over its limit");
        yield return new TestCaseData(new OperationCanceledException(), false, StatusCodes.Status400BadRequest, "Request body could not be read")
            .SetArgDisplayNames("Read canceled with a live token");
        yield return new TestCaseData(new ConnectionResetException("An existing connection was forcibly closed by the remote host."), false, null, null)
            .SetArgDisplayNames("Connection reset");
        yield return new TestCaseData(new IOException("The client reset the request stream."), false, null, null)
            .SetArgDisplayNames("HTTP2 stream reset with a live token");
        yield return new TestCaseData(new Exception("transport"), true, null, null)
            .SetArgDisplayNames("Read fails after the client aborts");
    }

    /// <summary>A request body that Kestrel cannot read, optionally aborting the request before the read fails.</summary>
    private sealed class UnreadableBodyStream(Exception readError, CancellationTokenSource? abortOnRead) : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw Fail();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(Fail());

        private Exception Fail()
        {
            abortOnRead?.Cancel();
            return readError;
        }
    }

    [Test]
    public async Task Engine_cancellation_after_the_body_is_read_is_a_server_error()
    {
        TestErrorLogManager logManager = new();
        SszMiddleware middleware = ActivatorUtilities.CreateInstance<SszMiddleware>(_services!, (RequestDelegate)(_ => Task.CompletedTask), logManager);
        _engineModule.engine_newPayloadV1(Arg.Any<ExecutionPayload>())
            .Returns<Task<ResultWrapper<PayloadStatusV1>>>(_ => throw new OperationCanceledException());
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", BuildMinimalV1NewPayloadRequest(), fork: "paris");
        long clientErrors = Metrics.SszRestRequestsClientErrorTotal;
        long serverErrors = Metrics.SszRestRequestsServerErrorTotal;

        await middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status500InternalServerError));
            Assert.That(Metrics.SszRestRequestsClientErrorTotal, Is.EqualTo(clientErrors));
            Assert.That(Metrics.SszRestRequestsServerErrorTotal, Is.EqualTo(serverErrors + 1));
            Assert.That(logManager.Errors, Is.Not.Empty);
        }
    }

    [Test]
    public async Task Concurrent_requests_are_each_counted_once()
    {
        const int requestCount = 40_000;
        const int wrongMediaTypeEvery = 4;
        const int wrongMediaTypeCount = requestCount / wrongMediaTypeEvery;
        _engineModule.engine_newPayloadV1(Arg.Any<ExecutionPayload>())
            .Returns(ResultWrapper<PayloadStatusV1>.Success(new PayloadStatusV1 { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA }));
        byte[] body = BuildMinimalV1NewPayloadRequest();
        long requests = Metrics.SszRestRequestsTotal;
        long successes = Metrics.SszRestRequestsSuccessTotal;
        long clientErrors = Metrics.SszRestRequestsClientErrorTotal;
        long bytes = Metrics.SszRestRequestBytesTotal;
        long decodeFailures = Metrics.SszRestDecodeFailuresTotal;

        await Parallel.ForAsync(0, requestCount, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) =>
        {
            DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", body, fork: "paris");
            if (i % wrongMediaTypeEvery == 0) ctx.Request.ContentType = "text/plain";
            else if (i % wrongMediaTypeEvery == 1) ctx.Request.ContentLength = body.Length + 64;
            await _middleware.InvokeAsync(ctx);
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Metrics.SszRestRequestsTotal - requests, Is.EqualTo(requestCount));
            Assert.That(Metrics.SszRestRequestsSuccessTotal - successes, Is.EqualTo(requestCount - 2 * wrongMediaTypeCount));
            Assert.That(Metrics.SszRestRequestsClientErrorTotal - clientErrors, Is.EqualTo(2 * wrongMediaTypeCount));
            Assert.That(Metrics.SszRestDecodeFailuresTotal - decodeFailures, Is.EqualTo(wrongMediaTypeCount));
            Assert.That(Metrics.SszRestRequestBytesTotal - bytes, Is.EqualTo((long)body.Length * (requestCount - 2 * wrongMediaTypeCount)));
        }
    }

    [Test]
    public async Task Encoder_returning_zero_length_for_non_null_data_yields_204()
    {
        // Build a middleware whose only handler succeeds with a non-null result through
        // an encoder that produces no bytes. WriteSszAsync should treat empty-success as
        // 204 No Content rather than 200 OK with Content-Length: 0.
        ZeroLengthEncodeHandler handler = new();
        SszMiddleware middleware = new(_ => Task.CompletedTask, _urlCollection, _auth, _specProvider, [handler], _processExitSource, _localStats, LimboLogs.Instance);

        DefaultHttpContext ctx = MakePostContext($"/engine/v1/{ZeroLengthEncodeHandler.ResourceName}", [], fork: "paris");

        await middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status204NoContent));
            Assert.That(ResponseBytes(ctx), Is.Empty);
        }
    }

    private sealed class ZeroLengthEncodeHandler : SszEndpointHandlerBase
    {
        // Route under a known fork-scoped resource so TryRoute can map it to a version.
        public const string ResourceName = "payloads";
        public override string HttpMethod => "POST";
        public override string Resource => ResourceName;
        public override int? Version => 1;
        public override string ReportName => nameof(IEngineRpcModule.engine_newPayloadV1);

        public override Task HandleAsync(HttpContext ctx, int version, ReadOnlyMemory<char> extra, ReadOnlySequence<byte> body) =>
            WriteSszResultAsync(ctx, ResultWrapper<int>.Success(42), static (_, _) => 0);
    }

    private static Block MakeMinimalBlock()
    {
        BlockHeader header = new(
            parentHash: TestItem.KeccakA,
            unclesHash: Keccak.OfAnEmptySequenceRlp,
            beneficiary: TestItem.AddressA,
            difficulty: 0,
            number: 1,
            gasLimit: 1_000_000,
            timestamp: 1_700_000_000,
            extraData: [])
        {
            StateRoot = TestItem.KeccakB,
            ReceiptsRoot = TestItem.KeccakC,
            Bloom = Bloom.Empty,
            MixHash = TestItem.KeccakD,
            GasUsed = 0,
            BaseFeePerGas = 1,
            Hash = TestItem.KeccakE
        };
        return new Block(header);
    }

    private static byte[] BuildMinimalV1NewPayloadRequest() =>
        NewPayloadV1RequestWire.Encode(new NewPayloadV1RequestWire
        {
            ExecutionPayload = new SszExecutionPayloadV1(SszTestData.MakeMinimalPayload())
        });

    private static byte[] BuildMinimalV2NewPayloadRequest() =>
        NewPayloadV2RequestWire.Encode(new NewPayloadV2RequestWire
        {
            ExecutionPayload = new SszExecutionPayloadV2(SszTestData.MakeMinimalPayload())
        });

    private static byte[] BuildForkchoiceRequest()
    {
        byte[] body = new byte[100];
        Buffer.BlockCopy(TestItem.KeccakA.Bytes.ToArray(), 0, body, 0, 32);
        Buffer.BlockCopy(TestItem.KeccakB.Bytes.ToArray(), 0, body, 32, 32);
        Buffer.BlockCopy(Keccak.Zero.Bytes.ToArray(), 0, body, 64, 32);
        BitConverter.TryWriteBytes(body.AsSpan(96, 4), (uint)100);
        return body;
    }

    private static byte[] BuildForkchoiceV4Request(BitArray? custodyColumns = null) =>
        ForkchoiceUpdatedRequestWire.Encode(new ForkchoiceUpdatedRequestWire
        {
            ForkchoiceState = new ForkchoiceStateWire
            {
                HeadBlockHash = TestItem.KeccakA,
                SafeBlockHash = TestItem.KeccakB,
                FinalizedBlockHash = Keccak.Zero,
            },
            PayloadAttributes = [],
            CustodyColumns = custodyColumns is null ? [] : [new SszCustodyColumns { Bits = custodyColumns }],
        });

    private static byte[] BuildForkchoiceV5Request(BitArray? custodyColumns = null) =>
        ForkchoiceUpdatedV5RequestWire.Encode(new ForkchoiceUpdatedV5RequestWire
        {
            ForkchoiceState = new ForkchoiceStateWire
            {
                HeadBlockHash = TestItem.KeccakA,
                SafeBlockHash = TestItem.KeccakB,
                FinalizedBlockHash = Keccak.Zero,
            },
            PayloadAttributes = [],
            CustodyColumns = custodyColumns is null ? [] : [new SszCustodyColumns { Bits = custodyColumns }],
        });

    private static BitArray CustodyColumnsFixture()
    {
        BitArray custodyColumns = new(128);
        custodyColumns.Set(0, true);
        custodyColumns.Set(3, true);
        custodyColumns.Set(127, true);
        return custodyColumns;
    }

    private static bool BitsEqual(BitArray actual, BitArray expected)
    {
        if (actual.Length != expected.Length)
        {
            return false;
        }

        for (int i = 0; i < actual.Length; i++)
        {
            if (actual[i] != expected[i])
            {
                return false;
            }
        }

        return true;
    }

    private static byte[] BuildHashListRequest(byte[][] hashes)
    {
        byte[] result = new byte[4 + hashes.Length * 32];
        BitConverter.TryWriteBytes(result.AsSpan(0, 4), (uint)4);
        for (int i = 0; i < hashes.Length; i++)
            Buffer.BlockCopy(hashes[i], 0, result, 4 + i * 32, 32);
        return result;
    }

    private static byte[] BuildPayloadBodiesByHashRequest(Hash256[] hashes) =>
        BuildHashListRequest(Array.ConvertAll(hashes, h => h.Bytes.ToArray()));

    [Test]
    public async Task ClientVersion_reads_X_Engine_Client_Version_header()
    {
        ClientVersionV1 clVersion = new()
        {
            Code = "NB",
            Name = "Nimbus",
            Version = "v26.5.0",
            Commit = "0df2a74"
        };

        string jsonHeader = System.Text.Json.JsonSerializer.Serialize(clVersion);

        ClientVersionV1[] response = [new()];
        _engineModule.engine_getClientVersionV1(default)
            .ReturnsForAnyArgs(ResultWrapper<ClientVersionV1[]>.Success(response));

        DefaultHttpContext ctx = MakeGetContext("/engine/v1/identity");
        ctx.Request.Headers["X-Engine-Client-Version"] = jsonHeader;

        await _middleware.InvokeAsync(ctx);

        ICall[] calls = _engineModule.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IEngineRpcModule.engine_getClientVersionV1))
            .ToArray();
        Assert.That(calls.Length, Is.EqualTo(1));
        ClientVersionV1 arg = (ClientVersionV1)calls[0].GetArguments()[0]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(arg.Code, Is.EqualTo("NB"));

            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(ctx.Response.ContentType, Does.Contain("application/json"));
        }
    }

    [Test]
    public async Task ClientVersion_header_omitting_fields_leaves_them_empty()
    {
        // As the JSON-RPC engine API reads it: Nethermind's own identity must not stand in for fields the consensus client omits.
        _engineModule.engine_getClientVersionV1(default)
            .ReturnsForAnyArgs(ResultWrapper<ClientVersionV1[]>.Success([new()]));

        DefaultHttpContext ctx = MakeGetContext("/engine/v1/identity");
        ctx.Request.Headers["X-Engine-Client-Version"] = """{"name":"Lighthouse"}""";

        await _middleware.InvokeAsync(ctx);

        ClientVersionV1 arg = (ClientVersionV1)_engineModule.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IEngineRpcModule.engine_getClientVersionV1))
            .GetArguments()[0]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(arg.Name, Is.EqualTo("Lighthouse"));
            Assert.That(arg.Code, Is.Null);
        }
    }

    [Test]
    public async Task Forkchoice_unsupported_fork_returns_400([Values] bool chainSpecBased)
    {
        const ulong payloadTs = 1_500UL;
        if (chainSpecBased)
        {
            _specProvider = CreateChainSpecProvider();
            _middleware = BuildMiddleware();
        }
        else
        {
            _specProvider.GetSpec(Arg.Is<ForkActivation>(fa => fa.Timestamp == payloadTs))
                .Returns(Shanghai.Instance);
        }

        ForkchoiceUpdatedV3RequestWire request = new()
        {
            ForkchoiceState = new ForkchoiceStateWire
            {
                HeadBlockHash = TestItem.KeccakA,
                SafeBlockHash = TestItem.KeccakB,
                FinalizedBlockHash = Keccak.Zero
            },
            PayloadAttributes = [new PayloadAttributesV3Wire
            {
                Timestamp = payloadTs,
                SuggestedFeeRecipient = TestItem.AddressA,
                PrevRandao = Keccak.Zero,
                Withdrawals = [],
                ParentBeaconBlockRoot = Keccak.Zero
            }]
        };
        byte[] body = ForkchoiceUpdatedV3RequestWire.Encode(request);

        DefaultHttpContext ctx = MakePostContext("/engine/v1/forkchoice", body, fork: "cancun");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        string respBody = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        Assert.That(respBody, Does.Contain("unsupported-fork"));
    }

    [TestCase(7_000UL, StatusCodes.Status200OK, TestName = "ForkchoiceV5_chain_spec_bogota_payload_accepted")]
    [TestCase(6_000UL, StatusCodes.Status400BadRequest, TestName = "ForkchoiceV5_chain_spec_amsterdam_payload_rejected")]
    public async Task ForkchoiceV5_validates_payload_fork_against_chain_spec(ulong payloadTs, int expectedStatus)
    {
        _specProvider = CreateChainSpecProvider();
        _middleware = BuildMiddleware();

        ForkchoiceUpdatedV2Result fcuResult = new()
        {
            PayloadStatus = new PayloadStatusV2 { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA, InclusionListSatisfied = true }
        };
        _engineModule.engine_forkchoiceUpdatedV5(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>(), Arg.Any<BitArray?>())
            .Returns(ResultWrapper<ForkchoiceUpdatedV2Result>.Success(fcuResult));

        ForkchoiceUpdatedV5RequestWire request = new()
        {
            ForkchoiceState = new ForkchoiceStateWire
            {
                HeadBlockHash = TestItem.KeccakA,
                SafeBlockHash = TestItem.KeccakB,
                FinalizedBlockHash = Keccak.Zero,
            },
            PayloadAttributes =
            [
                new PayloadAttributesV5Wire
                {
                    Timestamp = payloadTs,
                    SuggestedFeeRecipient = TestItem.AddressA,
                    PrevRandao = Keccak.Zero,
                    Withdrawals = [],
                    ParentBeaconBlockRoot = Keccak.Zero,
                    SlotNumber = 1,
                    TargetGasLimit = 30_000_000,
                    InclusionListTransactions = [],
                }
            ],
            CustodyColumns = [],
        };
        byte[] body = ForkchoiceUpdatedV5RequestWire.Encode(request);

        DefaultHttpContext ctx = MakePostContext("/engine/v1/forkchoice", body, fork: "bogota");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(expectedStatus));
        if (expectedStatus == StatusCodes.Status200OK)
        {
            await _engineModule.Received(1).engine_forkchoiceUpdatedV5(
                Arg.Any<ForkchoiceStateV1>(),
                Arg.Is<PayloadAttributes?>(attributes => attributes != null && attributes.Timestamp == payloadTs),
                Arg.Any<BitArray?>());
        }
        else
        {
            string respBody = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
            Assert.That(respBody, Does.Contain("unsupported-fork"));
            await _engineModule.DidNotReceive().engine_forkchoiceUpdatedV5(
                Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>(), Arg.Any<BitArray?>());
        }
    }

    [Test]
    public async Task Forkchoice_stale_fork_url_without_attributes_is_allowed()
    {
        ForkchoiceUpdatedV1Result fcuResult = new()
        {
            PayloadStatus = new PayloadStatusV1 { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA }
        };
        _engineModule.engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>())
            .Returns(ResultWrapper<ForkchoiceUpdatedV1Result>.Success(fcuResult));

        ForkchoiceUpdatedV3RequestWire request = new()
        {
            ForkchoiceState = new ForkchoiceStateWire
            {
                HeadBlockHash = TestItem.KeccakA,
                SafeBlockHash = TestItem.KeccakB,
                FinalizedBlockHash = Keccak.Zero
            },
            PayloadAttributes = []
        };
        byte[] body = ForkchoiceUpdatedV3RequestWire.Encode(request);

        DefaultHttpContext ctx = MakePostContext("/engine/v1/forkchoice", body, fork: "cancun");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        await _engineModule.Received(1).engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>());
        // ISpecProvider must NOT have been consulted — no timestamp to validate.
        _specProvider.DidNotReceive().GetSpec(Arg.Any<ForkActivation>());
    }

    [Test]
    public async Task Forkchoice_payload_in_BPO_fork_routes_to_parent_url([Values] bool chainSpecBased)
    {
        ForkchoiceUpdatedV1Result fcuResult = new()
        {
            PayloadStatus = new PayloadStatusV1 { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA }
        };
        _engineModule.engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>())
            .Returns(ResultWrapper<ForkchoiceUpdatedV1Result>.Success(fcuResult));

        const ulong payloadTs = 5_000UL;
        if (chainSpecBased)
        {
            _specProvider = CreateChainSpecProvider();
            _middleware = BuildMiddleware();
        }
        else
        {
            _specProvider.GetSpec(Arg.Is<ForkActivation>(fa => fa.Timestamp == payloadTs))
                .Returns(BPO1.Instance);
        }

        ForkchoiceUpdatedV3RequestWire request = new()
        {
            ForkchoiceState = new ForkchoiceStateWire
            {
                HeadBlockHash = TestItem.KeccakA,
                SafeBlockHash = TestItem.KeccakB,
                FinalizedBlockHash = Keccak.Zero
            },
            PayloadAttributes = [new PayloadAttributesV3Wire
            {
                Timestamp = payloadTs,
                SuggestedFeeRecipient = TestItem.AddressA,
                PrevRandao = Keccak.Zero,
                Withdrawals = [],
                ParentBeaconBlockRoot = Keccak.Zero
            }]
        };
        byte[] body = ForkchoiceUpdatedV3RequestWire.Encode(request);

        DefaultHttpContext ctx = MakePostContext("/engine/v1/forkchoice", body, fork: "osaka");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        await _engineModule.Received(1).engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>());
    }

    [Test]
    public async Task Capabilities_returns_200_json_regardless_of_Accept_header([Values("application/json", "*/*", "text/html, application/json;q=0.9, */*;q=0.8")] string accept)
    {
        DefaultHttpContext ctx = MakeBaseContext("GET", "/engine/v1/capabilities", AuthenticatedPort);
        ctx.Request.Headers.Accept = accept;
        ctx.Request.Body = Stream.Null;

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(ctx.Response.ContentType, Does.Contain("application/json"));
        }
        string body = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        Assert.That(body, Does.Contain("supported_forks"));
    }

    [Test]
    public async Task Identity_returns_200_json_regardless_of_Accept_header([Values("application/json", "*/*")] string accept)
    {
        ClientVersionV1[] response = [new ClientVersionV1()];
        _engineModule.engine_getClientVersionV1(default)
            .ReturnsForAnyArgs(ResultWrapper<ClientVersionV1[]>.Success(response));

        DefaultHttpContext ctx = MakeBaseContext("GET", "/engine/v1/identity", AuthenticatedPort);
        ctx.Request.Headers.Accept = accept;
        ctx.Request.Body = Stream.Null;

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(ctx.Response.ContentType, Does.Contain("application/json"));
        }
    }

    // Unknown extra path segments still 404; trailing slashes are accepted (covered below).
    private static readonly TestCaseData[] MalformedPathCases =
    [
        new TestCaseData("GET", "/engine/v1/capabilities/foo", true, null).SetName("Malformed_capabilities_extra_segment_404"),
        new TestCaseData("GET", "/engine/v1/identity/foo", true, null).SetName("Malformed_identity_extra_segment_404"),
        new TestCaseData("POST", "/engine/v1/forkchoice/whatever", false, "cancun").SetName("Malformed_forkchoice_extra_segment_404"),
    ];

    [TestCaseSource(nameof(MalformedPathCases))]
    public async Task Malformed_or_trailing_path_returns_404(string method, string path, bool assertMethodNotFoundBody, string? fork)
    {
        DefaultHttpContext ctx = method == "POST"
            ? MakePostContext(path, [], fork: fork)
            : MakeBaseContext("GET", path, AuthenticatedPort);
        if (method == "GET")
        {
            ctx.Request.Headers.Accept = "application/json";
            ctx.Request.Body = Stream.Null;
        }

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status404NotFound));
        if (assertMethodNotFoundBody)
        {
            string body = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
            Assert.That(body, Does.Contain("method-not-found"));
        }
    }

    [Test]
    public async Task Trailing_slash_on_unscoped_endpoint_returns_404([Values("/engine/v1/capabilities/", "/engine/v1/identity/")] string path)
    {
        DefaultHttpContext ctx = MakeBaseContext("GET", path, AuthenticatedPort);
        ctx.Request.Headers.Accept = "application/json";
        ctx.Request.Body = Stream.Null;

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status404NotFound));
    }

    [Test]
    public async Task Trailing_slash_on_fork_scoped_path_with_id_does_not_leak_into_extra()
    {
        _engineModule.engine_getPayloadV2(Arg.Any<byte[]>())
            .Returns(ResultWrapper<GetPayloadV2Result?>.Success(new GetPayloadV2Result(MakeMinimalBlock(), UInt256.One)));

        DefaultHttpContext ctx = MakeGetContext("/engine/v1/payloads/0x0102030405060708/", fork: "paris");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
    }

    [Test]
    public async Task Unknown_fork_in_header_returns_400_unsupported_fork()
    {
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", [], fork: "atlantis");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        string body = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        Assert.That(body, Does.Contain("unsupported-fork"));
    }

    [Test]
    public async Task Missing_fork_header_on_fork_scoped_endpoint_returns_400()
    {
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", BuildMinimalV1NewPayloadRequest());

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        string body = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        Assert.That(body, Does.Contain("unsupported-fork"));
        await _engineModule.DidNotReceive().engine_newPayloadV1(Arg.Any<ExecutionPayload>());
    }

    [Test]
    public async Task Fork_that_predates_endpoint_returns_400_unsupported_fork()
    {
        // Paris is a supported fork but predates getPayloadBodies (introduced in Shanghai), so the
        // endpoint is recognised yet unavailable for this fork — 400 unsupported-fork, not 404.
        DefaultHttpContext ctx = MakePostContext("/engine/v1/bodies/hash",
            BuildPayloadBodiesByHashRequest([TestItem.KeccakA]), fork: "paris");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        string body = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        Assert.That(body, Does.Contain("unsupported-fork"));
        _engineModule.DidNotReceive().engine_getPayloadBodiesByHashV1(Arg.Any<IReadOnlyList<Hash256>>());
    }

    [Test]
    public async Task Unknown_blob_version_returns_404()
    {
        DefaultHttpContext ctx = MakePostContext("/engine/v1/blobs/v99", []);

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status404NotFound));
    }

    [Test]
    public async Task Invalid_payload_id_in_path_returns_400()
    {
        DefaultHttpContext ctx = MakeGetContext("/engine/v1/payloads/0xZZZZZZZZZZZZZZZZ", fork: "paris");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
    }

    [Test]
    public async Task GetPayloadBodiesByRange_over_limit_returns_413_request_too_large()
    {
        DefaultHttpContext ctx = MakeGetContext("/engine/v1/bodies", fork: "shanghai");
        ctx.Request.QueryString = new QueryString("?from=1&count=1000");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status413PayloadTooLarge));
        string body = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        Assert.That(body, Does.Contain("request-too-large"));
    }

    /// <remarks>
    /// The query string accepts <c>from=0</c>; the engine handler then rejects <c>start &lt; 1</c> with -32602,
    /// which the spec's error table maps to 422 invalid-body.
    /// </remarks>
    [Test]
    public async Task GetPayloadBodiesByRange_from_zero_is_rejected_by_the_engine_as_invalid_body()
    {
        GetPayloadBodiesByRangeV1Handler handler = new(Substitute.For<Blockchain.IBlockTree>(), Substitute.For<State.Repositories.IChainLevelInfoRepository>(), Substitute.For<Blockchain.Blocks.IBlockStore>(), LimboLogs.Instance);
        _engineModule.engine_getPayloadBodiesByRangeV1(Arg.Any<ulong>(), Arg.Any<ulong>())
            .Returns(call => handler.Handle(call.ArgAt<ulong>(0), call.ArgAt<ulong>(1)));

        DefaultHttpContext ctx = MakeGetContext("/engine/v1/bodies", fork: "shanghai");
        ctx.Request.QueryString = new QueryString("?from=0&count=1");

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            await _engineModule.Received(1).engine_getPayloadBodiesByRangeV1(0, 1);
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status422UnprocessableEntity));
            Assert.That(System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx)), Does.Contain("invalid-body"));
        }
    }

    [Test]
    public async Task Error_response_has_correct_RFC7807_shape_type_only_for_canned_errors()
    {
        byte[] garbage = new byte[64];
        new Random(42).NextBytes(garbage);
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", garbage, fork: "paris");

        await _middleware.InvokeAsync(ctx);

        string body = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(body);
        System.Text.Json.JsonElement root = doc.RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.TryGetProperty("type", out _), Is.True, "RFC 7807 body must contain 'type'");
            Assert.That(root.TryGetProperty("detail", out _), Is.False, "ssz-decode-error must NOT include 'detail'");
            Assert.That(root.EnumerateObject().Count(), Is.EqualTo(1), "ssz-decode-error body must have exactly one key");
        }
    }

    [Test]
    public async Task Error_response_has_correct_RFC7807_shape_with_detail_for_non_canned_errors()
    {
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", [], fork: "atlantis");

        await _middleware.InvokeAsync(ctx);

        string body = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(body);
        System.Text.Json.JsonElement root = doc.RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.TryGetProperty("type", out _), Is.True);
            Assert.That(root.TryGetProperty("detail", out _), Is.True, "unsupported-fork must include 'detail'");
            Assert.That(root.EnumerateObject().Count(), Is.EqualTo(2), "error body must have exactly two keys: type + detail");
        }
    }

    private const string WitnessPath = "/engine/v1/payloads/witness";
    private const string WitnessFork = "amsterdam";

    [TestCase(true, TestName = "NewPayloadWithWitness_valid_with_generated_witness_encodes_witness_present")]
    [TestCase(false, TestName = "NewPayloadWithWitness_valid_without_witness_encodes_witness_absent")]
    public async Task NewPayloadWithWitness_valid_status_encodes_witness_presence(bool withWitness)
    {
        Witness? stubWitness = withWitness
            ? new Witness
            {
                State = new ArrayPoolList<byte[]>(1) { new byte[] { 0xDE, 0xAD, 0xBE, 0xEF } },
                Codes = new ArrayPoolList<byte[]>(0),
                Keys = new ArrayPoolList<byte[]>(0),
                Headers = new ArrayPoolList<byte[]>(0),
            }
            : null;

        NewPayloadWithWitnessV1Result witnessResult = NewPayloadWithWitnessV1Result.FromPayloadStatus(
            new PayloadStatusV1 { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA },
            stubWitness);

        _engineModule.engine_newPayloadWithWitnessV5(
                Arg.Any<ExecutionPayloadV4>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>())
            .Returns(ResultWrapper<NewPayloadWithWitnessV1Result>.Success(witnessResult));

        byte[] body = BuildMinimalWitnessRequestBody();
        DefaultHttpContext ctx = MakePostContext(WitnessPath, body, fork: WitnessFork);

        await _middleware.InvokeAsync(ctx);

        await _engineModule.Received(1).engine_newPayloadWithWitnessV5(
            Arg.Any<ExecutionPayloadV4>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK),
                "a VALID status must return 200 OK whether or not a witness was produced");
            Assert.That(ctx.Response.ContentType, Does.Contain(OctetStream),
                "successful SSZ responses must use application/octet-stream");
        }

        byte[] responseBody = ResponseBytes(ctx);
        Assert.That(responseBody, Is.Not.Empty, "the SSZ body must contain the encoded response");

        (byte decodedStatus, Hash256? decodedLvh, bool witnessPresent) = SszCodec.DecodeNewPayloadWithWitnessResponse(responseBody);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decodedStatus, Is.EqualTo(0), "decoded status byte must match VALID");
            Assert.That(decodedLvh, Is.EqualTo(TestItem.KeccakA),
                "latest_valid_hash Union Some variant must round-trip the hash correctly");
            Assert.That(witnessPresent, Is.EqualTo(withWitness),
                "the witness Union must be Some iff a witness was generated");
        }
    }

    [Test]
    public async Task NewPayloadWithWitness_bogota_routes_to_v6_engine_method()
    {
        _specProvider.GetFinalSpec().Returns(TestReleaseSpecs.FocilBogota);

        _engineModule.engine_newPayloadWithWitnessV6(
                Arg.Any<ExecutionPayloadV4>(),
                Arg.Any<Hash256?[]>(),
                Arg.Any<Hash256?>(),
                Arg.Any<byte[][]?>(),
                Arg.Any<byte[][]?>())
            .Returns(ResultWrapper<NewPayloadWithWitnessV1Result>.Success(
                NewPayloadWithWitnessV1Result.FromPayloadStatus(
                    new PayloadStatusV1
                    {
                        Status = PayloadStatus.Valid,
                        LatestValidHash = TestItem.KeccakA
                    })));

        byte[] body = NewPayloadV6RequestWire.Encode(new NewPayloadV6RequestWire
        {
            ExecutionPayload = new SszExecutionPayloadV4(
                SszTestData.MakeV4Payload(blockAccessList: [0xc0], slotNumber: 0)),
            ParentBeaconBlockRoot = TestItem.KeccakA,
        });
        DefaultHttpContext ctx = MakePostContext(WitnessPath, body, fork: "bogota");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        await _engineModule.Received(1).engine_newPayloadWithWitnessV6(
            Arg.Any<ExecutionPayloadV4>(),
            Arg.Any<Hash256?[]>(),
            Arg.Any<Hash256?>(),
            Arg.Any<byte[][]?>(),
            Arg.Any<byte[][]?>());
    }

    [Test]
    public async Task NewPayloadWithWitness_over_bound_witness_returns_500_without_aborting()
    {
        Witness overBoundWitness = new()
        {
            State = new ArrayPoolList<byte[]>(1) { new byte[SszRestLimits.MaxBytesPerWitnessNode + 1] },
            Codes = new ArrayPoolList<byte[]>(0),
            Keys = new ArrayPoolList<byte[]>(0),
            Headers = new ArrayPoolList<byte[]>(0),
        };
        _engineModule.engine_newPayloadWithWitnessV5(
                Arg.Any<ExecutionPayloadV4>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>())
            .Returns(ResultWrapper<NewPayloadWithWitnessV1Result>.Success(NewPayloadWithWitnessV1Result.FromPayloadStatus(
                new PayloadStatusV1 { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA },
                overBoundWitness)));

        DefaultHttpContext ctx = MakePostContext(WitnessPath, BuildMinimalWitnessRequestBody(), fork: WitnessFork);
        AbortableLifetimeFeature lifetime = new();
        ctx.Features.Set<IHttpRequestLifetimeFeature>(lifetime);

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status500InternalServerError),
                "a witness over the SSZ bounds is a server-side failure, not a client decode error");
            Assert.That(lifetime.RequestAborted.IsCancellationRequested, Is.False,
                "nothing was written before the bound check, so the connection must stay open for the 500");
        }
    }

    private sealed class AbortableLifetimeFeature : IHttpRequestLifetimeFeature
    {
        private readonly CancellationTokenSource _cts = new();

        public CancellationToken RequestAborted { get => _cts.Token; set { } }

        public void Abort() => _cts.Cancel();
    }

    [Test]
    public async Task NewPayloadWithWitness_wrong_content_type_post_returns_415()
    {
        DefaultHttpContext ctx = MakeBaseContext("POST", WitnessPath, AuthenticatedPort);
        ctx.Request.ContentType = "text/plain";
        ctx.Request.Body = Stream.Null;

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status415UnsupportedMediaType),
                "a POST with wrong Content-Type must receive 415, like every other SSZ POST endpoint");
            Assert.That(ctx.Response.ContentType, Does.Contain("application/problem+json"));
        }
    }

    [Test]
    public async Task NewPayloadWithWitness_non_valid_status_returns_200_with_ssz_body()
    {
        NewPayloadWithWitnessV1Result witnessResult = NewPayloadWithWitnessV1Result.FromPayloadStatus(
            new PayloadStatusV1 { Status = PayloadStatus.Syncing });

        _engineModule.engine_newPayloadWithWitnessV5(
                Arg.Any<ExecutionPayloadV4>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>())
            .Returns(ResultWrapper<NewPayloadWithWitnessV1Result>.Success(witnessResult));

        byte[] body = BuildMinimalWitnessRequestBody();
        DefaultHttpContext ctx = MakePostContext(WitnessPath, body, fork: WitnessFork);

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK),
                "SYNCING is a normal processing outcome and must return 200, not an HTTP error");
            Assert.That(ctx.Response.ContentType, Does.Contain(OctetStream));
            Assert.That(ResponseBytes(ctx), Is.Not.Empty, "the SSZ body must contain the status fields");
        }
    }

    [Test]
    public async Task NewPayloadWithWitness_non_post_method_returns_404()
    {
        DefaultHttpContext ctx = MakeGetContext(WitnessPath, fork: WitnessFork);

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status404NotFound),
                "the witness resource is POST-only; a GET resolves no handler, like every other POST endpoint");
            Assert.That(ctx.Response.ContentType, Does.Contain("application/problem+json"));
        }
    }

    [Test]
    public async Task NewPayloadWithWitness_on_pre_Amsterdam_fork_returns_400()
    {
        byte[] body = BuildMinimalWitnessRequestBody();
        DefaultHttpContext ctx = MakePostContext(WitnessPath, body, fork: "cancun");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest),
            "the witness endpoint is gated to Amsterdam+; a recognized pre-EIP-7928 fork is 400 unsupported-fork");
        await _engineModule.DidNotReceive().engine_newPayloadWithWitnessV5(
            Arg.Any<ExecutionPayloadV4>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>());
    }

    private static readonly TestCaseData[] WitnessEngineErrorCases =
    [
        new TestCaseData(MergeErrorCodes.UnsupportedFork, "Unsupported fork", StatusCodes.Status400BadRequest, "/engine-api/errors/unsupported-fork")
            .SetName("NewPayloadWithWitness_unsupported_fork_maps_to_400"),
        new TestCaseData(ErrorCodes.InternalError, "Something exploded", StatusCodes.Status500InternalServerError, "/engine-api/errors/internal")
            .SetName("NewPayloadWithWitness_internal_error_maps_to_500"),
        new TestCaseData(ErrorCodes.InvalidParams, "Invalid requests", StatusCodes.Status422UnprocessableEntity, "/engine-api/errors/invalid-body")
            .SetName("NewPayloadWithWitness_invalid_params_maps_to_422"),
    ];

    [TestCaseSource(nameof(WitnessEngineErrorCases))]
    public async Task NewPayloadWithWitness_engine_error_maps_to_http_status(
        int errorCode, string error, int expectedStatus, string expectedTypeUri)
    {
        _engineModule.engine_newPayloadWithWitnessV5(
                Arg.Any<ExecutionPayloadV4>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>())
            .Returns(ResultWrapper<NewPayloadWithWitnessV1Result>.Fail(error, errorCode));

        byte[] body = BuildMinimalWitnessRequestBody();
        DefaultHttpContext ctx = MakePostContext(WitnessPath, body, fork: WitnessFork);

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(expectedStatus));
            Assert.That(ctx.Response.ContentType, Does.Contain("application/problem+json"));
        }
        string responseBody = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        Assert.That(responseBody, Does.Contain(expectedTypeUri));
    }

    private const string BuiltPayloadWitnessPath = "/engine/v1/payloads/0x0102030405060708/witness";

    private IExistingBlockWitnessCollector SetUpBuiltPayload(bool payloadKnown, bool hasParentState, Witness witness, Action? onGenerate = null)
    {
        Block block = (Block)SszTestData.MakeV4Payload(blockAccessList: [0xc0], slotNumber: 42UL).TryGetBlock();
        BlockHeader parent = Build.A.BlockHeader.TestObject;

        _engineModule.engine_getPayloadV6(Arg.Any<byte[]>()).Returns(_ => payloadKnown
            ? ResultWrapper<GetPayloadV6Result?>.Success(new GetPayloadV6Result(block, UInt256.One, new BlobsBundleV2(block), [], shouldOverrideBuilder: false))
            : ResultWrapper<GetPayloadV6Result?>.Fail("unknown payload", MergeErrorCodes.UnknownPayload));
        _blockFinder.FindHeader(block.ParentHash!).Returns(parent);
        _stateReader.HasStateForBlock(parent).Returns(hasParentState);
        IExistingBlockWitnessCollector collector = _witnessEnvFactory.CreateScope().Env.CreateExistingBlockWitnessCollector();
        collector.GetWitnessForExistingBlock(parent, block, Arg.Any<CancellationToken>()).Returns(call =>
        {
            onGenerate?.Invoke();
            call.Arg<CancellationToken>().ThrowIfCancellationRequested();
            return witness;
        });
        return collector;
    }

    [TestCase("amsterdam", 1)]
    [TestCase("amsterdam", 3)]
    [TestCase("bogota", 1)]
    [TestCase("bogota", 3)]
    public async Task GetPayloadWithWitness_returns_the_built_payload_and_its_witness(string fork, int requests)
    {
        if (fork == "bogota")
            _specProvider.GetFinalSpec().Returns(TestReleaseSpecs.FocilBogota);

        byte[] stateNode = [0xde, 0xad];
        byte[] header = [0xbe, 0xef];
        IExistingBlockWitnessCollector collector = SetUpBuiltPayload(payloadKnown: true, hasParentState: true, new Witness
        {
            State = new ArrayPoolList<byte[]>(1) { stateNode },
            Codes = new ArrayPoolList<byte[]>(0),
            Keys = new ArrayPoolList<byte[]>(0),
            Headers = new ArrayPoolList<byte[]>(1) { header },
        });

        for (int i = 0; i < requests; i++)
        {
            DefaultHttpContext ctx = MakeGetContext(BuiltPayloadWitnessPath, fork: fork);
            await _middleware.InvokeAsync(ctx);

            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            BuiltPayloadWithWitnessV6Wire.Decode(ResponseBytes(ctx), out BuiltPayloadWithWitnessV6Wire wire);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.Response.Headers.CacheControl.ToString(), Is.EqualTo("no-store"));
                Assert.That(wire.BuiltPayload.BlockValue, Is.EqualTo(UInt256.One));
                Assert.That(wire.Witness.State!.Select(static n => n.Bytes), Is.EqualTo(new[] { stateNode }));
                Assert.That(wire.Witness.Codes, Is.Empty);
                Assert.That(wire.Witness.Headers!.Select(static h => h.Bytes), Is.EqualTo(new[] { header }));
            }
        }
        await _engineModule.Received(requests).engine_getPayloadV6(
            Arg.Is<byte[]>(static id => Convert.ToHexString(id) == "0102030405060708"));
        collector.Received(1).GetWitnessForExistingBlock(Arg.Any<BlockHeader>(), Arg.Any<Block>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task GetPayloadWithWitness_aborted_request_cancels_witness_generation()
    {
        AbortableLifetimeFeature lifetime = new();
        IExistingBlockWitnessCollector collector = SetUpBuiltPayload(payloadKnown: true, hasParentState: true, new Witness
        {
            State = new ArrayPoolList<byte[]>(0),
            Codes = new ArrayPoolList<byte[]>(0),
            Keys = new ArrayPoolList<byte[]>(0),
            Headers = new ArrayPoolList<byte[]>(0),
        }, onGenerate: lifetime.Abort);

        DefaultHttpContext ctx = MakeGetContext(BuiltPayloadWitnessPath, fork: "amsterdam");
        ctx.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        await _middleware.InvokeAsync(ctx);

        collector.Received(1).GetWitnessForExistingBlock(
            Arg.Any<BlockHeader>(), Arg.Any<Block>(), Arg.Is<CancellationToken>(static t => t.IsCancellationRequested));
        Assert.That(ResponseBytes(ctx), Is.Empty, "an aborted request must not be answered");
    }

    private static readonly TestCaseData[] GetPayloadWithWitnessErrorCases =
    [
        new TestCaseData("osaka", BuiltPayloadWitnessPath, true, true, StatusCodes.Status400BadRequest, "/engine-api/errors/unsupported-fork")
            .SetName("GetPayloadWithWitness_before_Amsterdam_is_unsupported_fork"),
        new TestCaseData("amsterdam", "/engine/v1/payloads/0xZZZZZZZZZZZZZZZZ/witness", true, true, StatusCodes.Status400BadRequest, "/engine-api/errors/invalid-request")
            .SetName("GetPayloadWithWitness_malformed_payload_id_is_invalid_request"),
        new TestCaseData("amsterdam", BuiltPayloadWitnessPath, false, true, StatusCodes.Status404NotFound, "/engine-api/errors/unknown-payload")
            .SetName("GetPayloadWithWitness_unknown_payload_is_not_found"),
        new TestCaseData("amsterdam", BuiltPayloadWitnessPath, true, false, StatusCodes.Status500InternalServerError, "/engine-api/errors/internal")
            .SetName("GetPayloadWithWitness_without_a_witness_is_internal_error"),
    ];

    [TestCaseSource(nameof(GetPayloadWithWitnessErrorCases))]
    public async Task GetPayloadWithWitness_error_maps_to_http_status(
        string fork, string path, bool payloadKnown, bool hasParentState, int expectedStatus, string expectedTypeUri)
    {
        SetUpBuiltPayload(payloadKnown, hasParentState, null!);

        DefaultHttpContext ctx = MakeGetContext(path, fork: fork);
        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(expectedStatus));
            Assert.That(System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx)), Does.Contain(expectedTypeUri));
        }
    }

    private static byte[] BuildMinimalWitnessRequestBody() =>
        NewPayloadV5RequestWire.Encode(new NewPayloadV5RequestWire
        {
            ExecutionPayload = new SszExecutionPayloadV4(SszTestData.MakeV4Payload(blockAccessList: [0xc0], slotNumber: 0)),
            ParentBeaconBlockRoot = TestItem.KeccakA,
        });

    [Test]
    public async Task NewPayloadV5_empty_block_access_list_returns_invalid_status()
    {
        _engineModule.engine_newPayloadV5(Arg.Any<ExecutionPayloadV4>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>())
            .Returns(static call =>
            {
                ExecutionPayloadParams<ExecutionPayloadV4> payloadParams = new(
                    call.ArgAt<ExecutionPayloadV4>(0), call.ArgAt<Hash256?[]>(1), call.ArgAt<Hash256?>(2), call.ArgAt<byte[][]?>(3));
                bool invalid = payloadParams.ValidateParams(Amsterdam.Instance, EngineApiVersions.NewPayload.V5, out string? error) is Nethermind.Merge.Plugin.Data.ValidationResult.Invalid;
                return ResultWrapper<PayloadStatusV1>.Success(invalid
                    ? new PayloadStatusV1 { Status = PayloadStatus.Invalid, ValidationError = error }
                    : new PayloadStatusV1 { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA });
            });

        byte[] body = NewPayloadV5RequestWire.Encode(new NewPayloadV5RequestWire
        {
            ExecutionPayload = new SszExecutionPayloadV4(SszTestData.MakeV4Payload(blockAccessList: [], slotNumber: 0)),
            ParentBeaconBlockRoot = TestItem.KeccakA,
        });
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", body, fork: "amsterdam");

        await _middleware.InvokeAsync(ctx);

        PayloadStatusWire.Decode(new ReadOnlySequence<byte>(ResponseBytes(ctx)), out PayloadStatusWire status);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(status.Status, Is.EqualTo((byte)1), "an empty block_access_list is present and must be INVALID, as over JSON-RPC");
        }
    }

    [Test]
    public async Task NewPayloadV6_bogota_is_not_a_standard_fork_route()
    {
        _engineModule.engine_newPayloadV6(
                Arg.Any<ExecutionPayloadV4>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>(), Arg.Any<byte[][]?>())
            .Returns(ResultWrapper<PayloadStatusV2>.Success(new PayloadStatusV2
            {
                Status = PayloadStatus.Valid,
                LatestValidHash = TestItem.KeccakA,
                InclusionListSatisfied = true
            }));

        byte[] body = NewPayloadV6RequestWire.Encode(new NewPayloadV6RequestWire
        {
            ExecutionPayload = new SszExecutionPayloadV4(SszTestData.MakeV4Payload(blockAccessList: [0xc0], slotNumber: 0)),
            ParentBeaconBlockRoot = TestItem.KeccakA,
        });
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", body, fork: "bogota");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        await _engineModule.DidNotReceive().engine_newPayloadV6(
            Arg.Any<ExecutionPayloadV4>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>(), Arg.Any<byte[][]?>());
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_bogota_is_not_a_standard_fork_route()
    {
        ForkchoiceUpdatedV2Result fcuResult = new()
        {
            PayloadStatus = new PayloadStatusV2 { Status = PayloadStatus.Valid, LatestValidHash = TestItem.KeccakA, InclusionListSatisfied = true }
        };
        _engineModule.engine_forkchoiceUpdatedV5(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>(), Arg.Any<BitArray?>())
            .Returns(ResultWrapper<ForkchoiceUpdatedV2Result>.Success(fcuResult));

        DefaultHttpContext ctx = MakePostContext("/engine/v1/forkchoice", BuildForkchoiceV5Request(), fork: "bogota");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        await _engineModule.DidNotReceive().engine_forkchoiceUpdatedV5(
            Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>(), Arg.Any<BitArray?>());
    }

    [Test]
    public async Task GetInclusionList_bogota_is_not_a_standard_fork_route()
    {
        DefaultHttpContext ctx = MakeGetContext("/engine/v1/inclusion_list", fork: "bogota");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        await _engineModule.DidNotReceive().engine_getInclusionListV1();
    }

    [Test]
    public async Task GetInclusionList_bogota_does_not_forward_the_parent_block_hash()
    {
        DefaultHttpContext ctx = MakeGetContext($"/engine/v1/inclusion_list/{TestItem.KeccakA}", fork: "bogota");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        await _engineModule.DidNotReceive().engine_getInclusionListV1(TestItem.KeccakA);
    }

    [Test]
    public async Task GetInclusionList_bogota_rejects_a_malformed_parent_block_hash()
    {
        _specProvider.GetFinalSpec().Returns(TestReleaseSpecs.FocilBogota);
        DefaultHttpContext ctx = MakeGetContext("/engine/v1/inclusion_list/0xdeadbeef", fork: "bogota");

        await _middleware.InvokeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
            Assert.That(System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx)), Does.Contain("invalid-request"));
        }
        await _engineModule.DidNotReceive().engine_getInclusionListV1(Arg.Any<Hash256?>());
    }

    [Test]
    public async Task Legacy_v2_base_path_is_no_longer_routed()
    {
        DefaultHttpContext ctx = MakePostContext("/engine/v2/payloads", BuildMinimalV1NewPayloadRequest(), fork: "paris");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status404NotFound));
    }

    [TestCase(null, TestName = "Get_accept_absent_is_served")]
    [TestCase("*/*", TestName = "Get_accept_wildcard_is_served")]
    [TestCase("application/*", TestName = "Get_accept_application_wildcard_is_served")]
    [TestCase("application/json, */*;q=0.8", TestName = "Get_accept_list_with_wildcard_is_served")]
    public async Task GetPayload_accept_variants_are_served(string? accept)
    {
        _engineModule.engine_getPayloadV2(Arg.Any<byte[]>())
            .Returns(ResultWrapper<GetPayloadV2Result?>.Success(new GetPayloadV2Result(MakeMinimalBlock(), UInt256.One)));

        DefaultHttpContext ctx = MakeGetContext("/engine/v1/payloads/0x0102030405060708", fork: "paris");
        ctx.Request.Headers.Accept = accept is null ? StringValues.Empty : accept;

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
    }

    [TestCase("text/html", TestName = "Get_accept_unrelated_type_returns_415")]
    [TestCase("*/*;q=0", TestName = "Get_accept_wildcard_refused_by_q0_returns_415")]
    [TestCase("application/octet-stream;q=0.0", TestName = "Get_accept_octet_refused_by_q0_returns_415")]
    [TestCase("application/octet-stream;q=0, text/html", TestName = "Get_accept_octet_refused_but_html_offered_returns_415")]
    public async Task GetPayload_with_unacceptable_accept_returns_415(string accept)
    {
        DefaultHttpContext ctx = MakeGetContext("/engine/v1/payloads/0x0102030405060708", fork: "paris");
        ctx.Request.Headers.Accept = accept;

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status415UnsupportedMediaType));
        await _engineModule.DidNotReceive().engine_getPayloadV2(Arg.Any<byte[]>());
    }

    [Test]
    public async Task GetPayload_accept_with_nonzero_quality_is_served()
    {
        _engineModule.engine_getPayloadV2(Arg.Any<byte[]>())
            .Returns(ResultWrapper<GetPayloadV2Result?>.Success(new GetPayloadV2Result(MakeMinimalBlock(), UInt256.One)));

        DefaultHttpContext ctx = MakeGetContext("/engine/v1/payloads/0x0102030405060708", fork: "paris");
        ctx.Request.Headers.Accept = "text/html;q=0.9, application/octet-stream;q=0.1";

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
    }

    [Test]
    public async Task Duplicate_fork_header_returns_invalid_request()
    {
        DefaultHttpContext ctx = MakePostContext("/engine/v1/payloads", BuildMinimalV1NewPayloadRequest());
        ctx.Request.Headers[SszMiddleware.ForkHeaderName] = new StringValues(["paris", "shanghai"]);

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        string body = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        Assert.That(body, Does.Contain("invalid-request"));
        await _engineModule.DidNotReceive().engine_newPayloadV1(Arg.Any<ExecutionPayload>());
    }

    [Test]
    public async Task GetPayloadBodiesByHash_over_limit_is_rejected_before_the_engine_module()
    {
        Hash256[] hashes = new Hash256[SszRestLimits.MaxBodiesRequest + 1];
        Array.Fill(hashes, TestItem.KeccakA);
        DefaultHttpContext ctx = MakePostContext(
            "/engine/v1/bodies/hash", BuildPayloadBodiesByHashRequest(hashes), fork: "shanghai");

        await _middleware.InvokeAsync(ctx);

        Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        string body = System.Text.Encoding.UTF8.GetString(ResponseBytes(ctx));
        Assert.That(body, Does.Contain("ssz-decode-error"));
        _engineModule.DidNotReceive().engine_getPayloadBodiesByHashV1(Arg.Any<IReadOnlyList<Hash256>>());
    }
}
