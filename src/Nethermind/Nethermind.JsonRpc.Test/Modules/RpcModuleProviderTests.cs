// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Memory;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.Core.Test.Modules;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Admin;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Net;
using Nethermind.JsonRpc.Modules.Parity;
using Nethermind.JsonRpc.Modules.Proof;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules;

[Parallelizable(ParallelScope.Self)]
[TestFixture]
public class RpcModuleProviderTests
{
    private IRpcModuleProvider _moduleProvider = null!;
    private IFileSystem _fileSystem = null!;
    private JsonRpcContext _context = null!;

    [SetUp]
    public void Initialize()
    {
        _fileSystem = Substitute.For<IFileSystem>();
        _moduleProvider = CreateProvider(fileSystem: _fileSystem);
        _context = new JsonRpcContext(RpcEndpoint.Http);
    }

    private static RpcModuleProvider CreateProvider(IJsonRpcConfig? config = null, IFileSystem? fileSystem = null, IReadOnlyList<RpcModuleInfo>? rpcModules = null) =>
        new(fileSystem ?? Substitute.For<IFileSystem>(), config ?? new JsonRpcConfig(), new EthereumJsonSerializer(), rpcModules ?? [], LimboLogs.Instance);

    [Test]
    public void Module_provider_will_recognize_disabled_modules()
    {
        JsonRpcConfig jsonRpcConfig = new() { EnabledModules = [] };
        _moduleProvider = CreateProvider(jsonRpcConfig);
        _moduleProvider.Register(new SingletonModulePool<IProofRpcModule>(Substitute.For<IProofRpcModule>(), false));
        Assert.That(_moduleProvider.Check("proof_call", _context), Is.EqualTo(ModuleResolution.Disabled));
    }

    [Test]
    public void TraceChain_registration_requires_debug_and_duplex_transport(
        [Values] bool debugEnabled, [Values(RpcEndpoint.Http, RpcEndpoint.Ws, RpcEndpoint.IPC)] RpcEndpoint endpoint)
    {
        RpcModuleProvider provider = CreateProvider(new JsonRpcConfig { EnabledModules = debugEnabled ? [ModuleType.Debug] : [ModuleType.Subscribe] });
        provider.Register(new BoundedModulePool<IDebugRpcModule>(Substitute.For<IRpcModuleFactory<IDebugRpcModule>>(), 1, 0));
        JsonRpcContext context = new(endpoint);
        ModuleResolution expected = endpoint == RpcEndpoint.Http ? ModuleResolution.EndpointDisabled
            : debugEnabled ? ModuleResolution.Enabled : ModuleResolution.Disabled;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Check("debug_subscribe", context, out _, out RpcModuleProvider.ResolvedMethodInfo? subscription), Is.EqualTo(expected));
            Assert.That(subscription?.ExclusiveRentalExtension, Is.EqualTo(typeof(IDebugSubscriptionRpcModule)));
            Assert.That(provider.Resolve("debug_traceTransaction")!.ExclusiveRentalExtension, Is.Null);
            Assert.That(provider.Check("debug_unsubscribe", context, out _, out _), Is.EqualTo(expected));
            Assert.That(provider.Check("debug_traceChain", context, out _, out _), Is.EqualTo(ModuleResolution.Unknown));
        }
    }

    [Test]
    public async Task TraceChain_does_not_require_plugins_to_implement_internal_interface([Values] bool exclusivePool)
    {
        JsonRpcConfig config = new() { EnabledModules = [ModuleType.Debug] };
        RpcModuleProvider provider = CreateProvider(config);
        IDebugRpcModule module = Substitute.For<IDebugRpcModule>();
        if (exclusivePool)
        {
            IRpcModuleFactory<IDebugRpcModule> factory = Substitute.For<IRpcModuleFactory<IDebugRpcModule>>();
            factory.Create().Returns(module);
            provider.Register(new BoundedModulePool<IDebugRpcModule>(factory, 1, 0));
        }
        else
        {
            provider.Register(new SingletonModulePool<IDebugRpcModule>(module, true));
        }
        using GCKeeper keeper = new(NoGCStrategy.Instance, LimboLogs.Instance);
        JsonRpcService service = new(provider, LimboLogs.Instance, config, keeper);
        JsonRpcContext context = new(RpcEndpoint.Ws, Substitute.For<IJsonRpcDuplexClient>());
        using JsonRpcResponse response = await service.SendRequestAsync(RpcTest.BuildJsonRequest("debug_subscribe", "traceChain", "0x0", "0x1"), context);
        Assert.That(RpcTest.AssertError(response).Code, Is.EqualTo(ErrorCodes.MethodNotFound));
    }

    [Test]
    public async Task TraceChain_factory_uses_shared_registration_even_when_manager_is_decorated([Values] bool decorate)
    {
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new JsonRpcConfig { PreloadRpcModules = false }));
        ISubscriptionManager? undecorated = null;
        if (decorate)
        {
            builder.AddDecorator<ISubscriptionManager>((_, manager) =>
            {
                undecorated = manager;
                return Substitute.For<ISubscriptionManager>();
            });
        }
        await using IContainer container = builder.Build();

        ISubscriptionManager subscriptionManager = container.Resolve<ISubscriptionManager>();
        SubscriptionManager concrete = container.Resolve<SubscriptionManager>();
        ISubscriptionRegistration registration = container.Resolve<ISubscriptionRegistration>();
        IDebugSubscriptionRpcModule module = (IDebugSubscriptionRpcModule)container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        client.Id.Returns("trace-chain-registration");
        using TraceChainSubscription subscription = new(client, registration, LimboLogs.Instance.GetClassLogger<RpcModuleProviderTests>(), (_, _) => Task.CompletedTask);
        registration.AddSubscription(subscription);
        using ResultWrapper<bool> result = RpcTest.WithContext(new JsonRpcContext(RpcEndpoint.Ws, client),
            () => module.debug_unsubscribe(subscription.Id));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registration, Is.SameAs(concrete));
            Assert.That(decorate ? undecorated : subscriptionManager, Is.SameAs(concrete));
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(result.Data, Is.True);
        }
    }

    [Test]
    public async Task TraceChain_factory_preserves_plugin_module_registration()
    {
        IDebugRpcModule plugin = Substitute.For<IDebugRpcModule>();
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new JsonRpcConfig { PreloadRpcModules = false }))
            .AddScoped<IDebugRpcModule>(plugin)
            .Build();

        IDebugRpcModule module = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();

        Assert.That(module, Is.SameAs(plugin));
    }

    [Test]
    public void TraceChain_lazy_pool_requires_explicit_safe_rental_capability([Values] bool supportsRental)
    {
        bool created = false;
        LazyModulePool<IDebugRpcModule> pool = new(new Lazy<IRpcModulePool<IDebugRpcModule>>(() =>
        {
            created = true;
            return new BoundedModulePool<IDebugRpcModule>(Substitute.For<IRpcModuleFactory<IDebugRpcModule>>(), 1, 0);
        }))
        { SupportsExclusiveRental = supportsRental };
        RpcModuleProvider provider = CreateProvider(new JsonRpcConfig { EnabledModules = [ModuleType.Debug] });
        provider.Register<IDebugRpcModule>(pool);
        JsonRpcContext context = new(RpcEndpoint.Ws);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Check("debug_subscribe", context, out _, out _), Is.EqualTo(supportsRental ? ModuleResolution.Enabled : ModuleResolution.Unknown));
            Assert.That(created, Is.False, "capability discovery must not preload environments");
        }
    }

    [Test]
    public void TraceChain_bounded_pool_requires_positive_capacity([Values(0, 1)] int capacity)
    {
        BoundedModulePool<IDebugRpcModule> pool = new(Substitute.For<IRpcModuleFactory<IDebugRpcModule>>(), capacity, 0);
        IRpcModuleProvider provider = CreateProvider(new JsonRpcConfig { EnabledModules = [ModuleType.Debug] });
        provider.Register(pool);
        JsonRpcContext context = new(RpcEndpoint.Ws);
        ModuleResolution expected = capacity > 0 ? ModuleResolution.Enabled : ModuleResolution.Unknown;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(((IExclusiveRpcModulePool)pool).SupportsExclusiveRental, Is.EqualTo(capacity > 0));
            Assert.That(provider.Check("debug_subscribe", context), Is.EqualTo(expected));
            Assert.That(provider.Check("debug_unsubscribe", context), Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task TraceChain_production_lazy_pool_requires_positive_capacity([Values(0, 1)] int capacity)
    {
        bool created = false;
        IRpcModuleFactory<IDebugRpcModule> factory = Substitute.For<IRpcModuleFactory<IDebugRpcModule>>();
        factory.Create().Returns(_ =>
        {
            created = true;
            return Substitute.For<IDebugRpcModule>();
        });
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new JsonRpcConfig
            {
                PreloadRpcModules = false,
                EnabledModules = [ModuleType.Debug],
                DebugModuleConcurrentInstances = capacity
            }))
            .AddSingleton(factory)
            .Build();
        IRpcModuleProvider provider = container.Resolve<IRpcModuleProvider>();
        JsonRpcContext context = new(RpcEndpoint.Ws);
        ModuleResolution expected = capacity > 0 ? ModuleResolution.Enabled : ModuleResolution.Unknown;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Check("debug_subscribe", context), Is.EqualTo(expected));
            Assert.That(provider.Check("debug_unsubscribe", context), Is.EqualTo(expected));
            Assert.That(created, Is.False);
        }
    }

    [Test]
    public void TraceChain_replacement_without_exclusive_capacity_removes_subscription_methods([Values] bool singleton)
    {
        IRpcModuleProvider provider = CreateProvider(new JsonRpcConfig { EnabledModules = [ModuleType.Debug] });
        IRpcModuleFactory<IDebugRpcModule> factory = Substitute.For<IRpcModuleFactory<IDebugRpcModule>>();
        provider.Register(new BoundedModulePool<IDebugRpcModule>(factory, 1, 0));
        JsonRpcContext context = new(RpcEndpoint.Ws);
        Assert.That(provider.Check("debug_subscribe", context), Is.EqualTo(ModuleResolution.Enabled));

        if (singleton)
            provider.Register(new SingletonModulePool<IDebugRpcModule>(Substitute.For<IDebugRpcModule>(), true));
        else
            provider.Register(new BoundedModulePool<IDebugRpcModule>(factory, 0, 0));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Check("debug_subscribe", context), Is.EqualTo(ModuleResolution.Unknown));
            Assert.That(provider.Check("debug_unsubscribe", context), Is.EqualTo(ModuleResolution.Unknown));
            Assert.That(provider.Check("debug_traceBlockByNumber", context), Is.EqualTo(ModuleResolution.Enabled));
        }
    }

    [Test]
    public void Method_resolution_is_case_sensitive()
    {
        SingletonModulePool<INetRpcModule> pool = new(new NetRpcModule(Substitute.For<INetBridge>()), true);
        _moduleProvider.Register(pool);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_moduleProvider.Check("net_VeRsIoN", _context), Is.EqualTo(ModuleResolution.Unknown));
            Assert.That(_moduleProvider.Check("net_Version", _context), Is.EqualTo(ModuleResolution.Unknown));
            Assert.That(_moduleProvider.Check("Net_Version", _context), Is.EqualTo(ModuleResolution.Unknown));
            Assert.That(_moduleProvider.Check("net_version", _context), Is.EqualTo(ModuleResolution.Enabled));
        }
    }

    [TestCase("eth_.*", ModuleResolution.Unknown)]
    [TestCase("net_.*", ModuleResolution.Enabled)]
    public void With_filter_can_reject(string regex, ModuleResolution expectedResult)
    {
        JsonRpcConfig config = new();
        _fileSystem.File.Exists(Arg.Any<string>()).Returns(true);
        _fileSystem.File.ReadLines(Arg.Any<string>()).Returns([regex]);
        _moduleProvider = CreateProvider(config, _fileSystem);

        SingletonModulePool<INetRpcModule> pool = new(new NetRpcModule(Substitute.For<INetBridge>()), true);
        _moduleProvider.Register(pool);

        ModuleResolution resolution = _moduleProvider.Check("net_version", _context);
        Assert.That(resolution, Is.EqualTo(expectedResult));
    }

    [Test]
    public void Log_scans_are_rented_from_the_exclusive_pool(
        [Values(nameof(IEthRpcModule.eth_getLogs), nameof(IEthRpcModule.eth_getFilterLogs))] string methodName)
    {
        _moduleProvider.Register(new SingletonModulePool<IEthRpcModule>(Substitute.For<IEthRpcModule>(), true));

        Assert.That(_moduleProvider.Resolve(methodName)!.ReadOnly, Is.False);
    }

    [Test]
    public void Returns_politely_when_no_method_found()
    {
        SingletonModulePool<INetRpcModule> pool = new(Substitute.For<INetRpcModule>(), true);
        _moduleProvider.Register(pool);

        Assert.That(_moduleProvider.Check("unknown_method", _context), Is.EqualTo(ModuleResolution.Unknown));
    }

    [Test]
    public void Method_resolution_is_scoped_to_url_enabled_modules()
    {
        _moduleProvider.Register(new SingletonModulePool<INetRpcModule>(Substitute.For<INetRpcModule>(), true));
        _moduleProvider.Register(new SingletonModulePool<IProofRpcModule>(Substitute.For<IProofRpcModule>(), true));

        JsonRpcUrl url = new("http", "127.0.0.1", 8888, RpcEndpoint.Http, false, new[] { "net" });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_moduleProvider.Check("net_version", JsonRpcContext.Http(url)), Is.EqualTo(ModuleResolution.Enabled));
            Assert.That(_moduleProvider.Check("proof_call", JsonRpcContext.Http(url)), Is.EqualTo(ModuleResolution.Disabled));
            Assert.That(_moduleProvider.Check("proof_call", new JsonRpcContext(RpcEndpoint.Http)), Is.EqualTo(ModuleResolution.Enabled));
        }
    }

    [Test]
    public async Task Allows_to_replace_modules()
    {
        INetRpcModule first = Substitute.For<INetRpcModule>();
        _moduleProvider.Register(new SingletonModulePool<INetRpcModule>(first));
        Assert.That(await _moduleProvider.Rent(nameof(INetRpcModule.net_listening), true), Is.SameAs(first));

        INetRpcModule second = Substitute.For<INetRpcModule>();
        _moduleProvider.Register(new SingletonModulePool<INetRpcModule>(second));

        Assert.That(await _moduleProvider.Rent(nameof(INetRpcModule.net_listening), true), Is.SameAs(second));
    }

    [TestCase("engine_newPayloadV4", ModuleType.Engine)]
    [TestCase("engine_getBlobsV2", ModuleType.Engine)]
    [TestCase("engine_forkchoiceUpdatedV3", ModuleType.Engine)]
    [TestCase("eth_call", ModuleType.Eth)]
    [TestCase("eth_getBlockByNumber", ModuleType.Eth)]
    [TestCase("eth_chainId", ModuleType.Eth)]
    public void Hot_method_resolution_matches_dictionary_resolution(string methodName, string moduleType)
    {
        RegisterHotModules();

        string internedMethodName = string.Intern(methodName);
        string nonInternedMethodName = new(methodName.ToCharArray());
        Assert.That(ReferenceEquals(nonInternedMethodName, internedMethodName), Is.False);

        ModuleResolution internedResolution = _moduleProvider.Check(internedMethodName, _context, out string? internedModule, out RpcModuleProvider.ResolvedMethodInfo? internedMethod);
        ModuleResolution nonInternedResolution = _moduleProvider.Check(nonInternedMethodName, _context, out string? nonInternedModule, out RpcModuleProvider.ResolvedMethodInfo? nonInternedMethod);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(internedResolution, Is.EqualTo(ModuleResolution.Enabled));
            Assert.That(nonInternedResolution, Is.EqualTo(ModuleResolution.Enabled));
            Assert.That(internedModule, Is.EqualTo(moduleType));
            Assert.That(nonInternedModule, Is.EqualTo(moduleType));
            Assert.That(internedMethod, Is.SameAs(nonInternedMethod));
            Assert.That(internedMethod!.ToString(), Is.EqualTo(methodName));
        }
    }

    [Test]
    public async Task Hot_method_cache_updates_after_module_replacement()
    {
        HotEngineRpcModule first = new();
        _moduleProvider.Register(new TestModulePool<HotEngineRpcModule>(first));
        Assert.That(await _moduleProvider.Rent("engine_newPayloadV4", true), Is.SameAs(first));

        HotEngineRpcModule second = new();
        _moduleProvider.Register(new TestModulePool<HotEngineRpcModule>(second));

        Assert.That(await _moduleProvider.Rent("engine_newPayloadV4", true), Is.SameAs(second));
    }

    [Test]
    public async Task Caches_direct_invokers_for_result_wrapper_methods()
    {
        DirectInvokerRpcModule module = new();
        _moduleProvider.Register(new TestModulePool<DirectInvokerRpcModule>(module));

        RpcModuleProvider.ResolvedMethodInfo syncMethod = _moduleProvider.Resolve(nameof(DirectInvokerRpcModule.direct_sync))!;
        RpcModuleProvider.ResolvedMethodInfo asyncMethod = _moduleProvider.Resolve(nameof(DirectInvokerRpcModule.direct_async))!;
        RpcModuleProvider.ResolvedMethodInfo parameterMethod = _moduleProvider.Resolve(nameof(DirectInvokerRpcModule.direct_with_param))!;
        RpcModuleProvider.ResolvedMethodInfo fourParameterMethod = _moduleProvider.Resolve(nameof(DirectInvokerRpcModule.direct_with_four_params))!;
        RpcModuleProvider.ResolvedMethodInfo requiredValueParameterMethod = _moduleProvider.Resolve(nameof(DirectInvokerRpcModule.direct_required_value_param))!;
        RpcModuleProvider.ResolvedMethodInfo typedErrorDataMethod = _moduleProvider.Resolve(nameof(DirectInvokerRpcModule.direct_typed_error_data))!;
        RpcModuleProvider.ResolvedMethodInfo asyncTypedErrorDataMethod = _moduleProvider.Resolve(nameof(DirectInvokerRpcModule.direct_async_typed_error_data))!;
        RpcModuleProvider.ResolvedMethodInfo polymorphicMethod = _moduleProvider.Resolve(nameof(DirectInvokerRpcModule.direct_polymorphic))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(syncMethod.DirectNoParameterInvoker, Is.Not.Null);
            Assert.That(asyncMethod.DirectNoParameterInvoker, Is.Not.Null);
            Assert.That(parameterMethod.DirectNoParameterInvoker, Is.Null);
            Assert.That(parameterMethod.DirectParameterInvoker, Is.Not.Null);
            Assert.That(fourParameterMethod.DirectParameterInvoker, Is.Not.Null);
            Assert.That(requiredValueParameterMethod.DirectParameterInvoker, Is.Null);
            Assert.That(requiredValueParameterMethod.ExpectedParameters[0].TypeInfo, Is.Not.Null);
            Assert.That(RpcParameterTypeInfo.Get(typeof(int)), Is.Not.Null);
        }

        AssertResultMetadata(syncMethod, typeof(ResultWrapper<string>), typeof(string));
        AssertResultMetadata(asyncMethod, typeof(ResultWrapper<long>), typeof(long), isTaskWrapped: true);
        AssertResultMetadata(typedErrorDataMethod, typeof(ResultWrapper<string, bool>), typeof(string), typeof(bool));
        AssertResultMetadata(asyncTypedErrorDataMethod, typeof(ResultWrapper<string, string>), typeof(string), typeof(string), isTaskWrapped: true);
        AssertResultMetadata(polymorphicMethod, typeof(ResultWrapper<PolymorphicPayload>), typeof(PolymorphicPayload), successPayloadCanHaveDerivedRuntimeType: true);

        object? syncResultObject = syncMethod.DirectNoParameterInvoker!(module);
        Assert.That(syncResultObject, Is.AssignableTo<IResultWrapper>());
        IResultWrapper syncResult = (IResultWrapper)syncResultObject!;
        Assert.That(syncResult.Data, Is.EqualTo("sync"));

        object? asyncResultObject = asyncMethod.DirectNoParameterInvoker!(module);
        Assert.That(asyncResultObject, Is.AssignableTo<Task<ResultWrapper<long>>>());
        Task<ResultWrapper<long>> asyncResult = (Task<ResultWrapper<long>>)asyncResultObject!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((await asyncResult).Data, Is.EqualTo(5));
            Assert.That(asyncMethod.ReadTaskResult(asyncResult)!.Data, Is.EqualTo(5));
        }

        object? parameterResultObject = parameterMethod.DirectParameterInvoker!(module, ["param"]);
        Assert.That(parameterResultObject, Is.AssignableTo<IResultWrapper>());
        IResultWrapper parameterResult = (IResultWrapper)parameterResultObject!;
        Assert.That(parameterResult.Data, Is.EqualTo("param"));

        object? fourParameterResultObject = fourParameterMethod.DirectParameterInvoker!(module, ["a", "b", "c", "d"]);
        Assert.That(fourParameterResultObject, Is.AssignableTo<IResultWrapper>());
        IResultWrapper fourParameterResult = (IResultWrapper)fourParameterResultObject!;
        Assert.That(fourParameterResult.Data, Is.EqualTo("abcd"));

        object? asyncTypedErrorResultObject = asyncTypedErrorDataMethod.DirectNoParameterInvoker!(module);
        Assert.That(asyncTypedErrorResultObject, Is.AssignableTo<Task<ResultWrapper<string, string>>>());
        Task<ResultWrapper<string, string>> asyncTypedErrorResult = (Task<ResultWrapper<string, string>>)asyncTypedErrorResultObject!;
        Assert.That(asyncTypedErrorDataMethod.ReadTaskResult(asyncTypedErrorResult)!.Data, Is.EqualTo("error-data"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(module.SyncCalls, Is.EqualTo(1));
            Assert.That(module.AsyncCalls, Is.EqualTo(1));
            Assert.That(module.ParameterCalls, Is.EqualTo(1));
            Assert.That(module.FourParameterCalls, Is.EqualTo(1));
        }
    }

    [Test]
    public void Trailing_cancellation_token_is_supplied_by_the_dispatcher_not_the_request()
    {
        _moduleProvider.Register(new TestModulePool<DirectInvokerRpcModule>(new DirectInvokerRpcModule()));
        RpcModuleProvider.ResolvedMethodInfo method = _moduleProvider.Resolve(nameof(DirectInvokerRpcModule.direct_with_cancellation_token))!;
        MethodInfo misplaced = typeof(MisplacedCancellationTokenModule).GetMethod(nameof(MisplacedCancellationTokenModule.misplaced_cancellation_token))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(method.HasCancellationToken, Is.True);
            Assert.That(method.ExpectedParameters, Has.Length.EqualTo(1));
            Assert.That(method.DirectParameterInvoker, Is.Not.Null);
            Assert.That(() => new RpcModuleProvider.ResolvedMethodInfo(ModuleType.Net, misplaced, true, RpcEndpoint.All), Throws.InvalidOperationException);
            foreach (string fiveParameterMethod in new[] { nameof(IEthRpcModule.eth_call), nameof(IEthRpcModule.eth_estimateGas), nameof(IEthRpcModule.eth_createAccessList) })
            {
                MethodInfo ethMethod = typeof(IEthRpcModule).GetMethod(fiveParameterMethod)!;
                Assert.That(new RpcModuleProvider.ResolvedMethodInfo(ModuleType.Eth, ethMethod, true, RpcEndpoint.All).DirectParameterInvoker, Is.Not.Null, fiveParameterMethod);
            }
        }
    }

    [Test]
    public void Parameter_specific_converter_is_used_for_reparsed_strings()
    {
        _moduleProvider.Register(new TestModulePool<DirectInvokerRpcModule>(new DirectInvokerRpcModule()));
        RpcModuleProvider.ResolvedMethodInfo method = _moduleProvider.Resolve(nameof(DirectInvokerRpcModule.direct_with_converter))!;
        RpcModuleProvider.ResolvedMethodInfo.ExpectedParameter parameter = method.ExpectedParameters[0];

        int[]? value = (int[]?)JsonSerializer.Deserialize("[1,2]"u8, parameter.TypeInfo!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(value, Is.EqualTo(new[] { 42 }));
            Assert.That(parameter.ReparseString, Is.True);
        }
    }

    [TestCase(nameof(DirectInvokerRpcModule.direct_with_converter), "[[1,2],3]", new[] { 42 })]
    [TestCase(nameof(DirectInvokerRpcModule.direct_with_base_type_converter), "[[1,2],3]", new[] { 42 })]
    [TestCase(nameof(DirectInvokerRpcModule.direct_required_value_param), "[5,3]", 5)]
    public void Parameter_value_reader_stops_on_the_last_token_of_its_value(string methodName, string json, object expected)
    {
        _moduleProvider.Register(new TestModulePool<DirectInvokerRpcModule>(new DirectInvokerRpcModule()));
        RpcModuleProvider.ResolvedMethodInfo.ExpectedParameter parameter = _moduleProvider.Resolve(methodName)!.ExpectedParameters[0];

        Utf8JsonReader reader = new(Encoding.UTF8.GetBytes(json));
        reader.Read();
        reader.Read();
        object? value = parameter.ValueReader!(ref reader);
        reader.Read();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(value, Is.EqualTo(expected));
            Assert.That(reader.TokenType, Is.EqualTo(JsonTokenType.Number), "the next parameter must start where this one ended");
            Assert.That(reader.GetInt32(), Is.EqualTo(3));
        }
    }

    [TestCase(nameof(DirectInvokerRpcModule.direct_with_underreading_converter))]
    [TestCase(nameof(DirectInvokerRpcModule.direct_with_overreading_converter))]
    public void Parameter_value_reader_rejects_a_converter_that_does_not_read_exactly_one_value(string methodName)
    {
        _moduleProvider.Register(new TestModulePool<DirectInvokerRpcModule>(new DirectInvokerRpcModule()));
        RpcModuleProvider.ResolvedMethodInfo.ExpectedParameter parameter = _moduleProvider.Resolve(methodName)!.ExpectedParameters[0];

        Assert.That(() => ReadFirstElement(parameter, "[[1,2],3]"u8.ToArray()), Throws.TypeOf<JsonException>());

        static object? ReadFirstElement(RpcModuleProvider.ResolvedMethodInfo.ExpectedParameter parameter, byte[] json)
        {
            Utf8JsonReader reader = new(json);
            reader.Read();
            reader.Read();
            return parameter.ValueReader!(ref reader);
        }
    }

    /// <remarks>
    /// At node startup the modules resolve parameter metadata from options no serializer call has used, so they are
    /// still mutable. STJ's object converters re-resolve metadata on <c>Read</c>, which fails on mutable options.
    /// </remarks>
    [Test]
    public void Parameter_value_reader_reads_an_object_whose_options_no_serializer_has_used()
    {
        JsonSerializerOptions unusedOptions = new(EthereumJsonSerializer.JsonRpcRequestOptions);
        JsonTypeInfo typeInfo = unusedOptions.GetTypeInfo(typeof(ObjectParameter));
        ParameterInfo info = typeof(DirectInvokerRpcModule).GetMethod(nameof(DirectInvokerRpcModule.direct_with_object_param))!.GetParameters()[0];
        RpcModuleProvider.ResolvedMethodInfo.ExpectedParameter parameter = new(
            info, typeof(ObjectParameter), typeInfo, null,
            RpcModuleProvider.ResolvedMethodInfo.ParameterKind.Typed, null, false,
            RpcModuleProvider.ResolvedMethodInfo.ParameterDetails.None);

        Assert.That(ReadObject(parameter, """{"value":7}"""u8.ToArray()), Has.Property(nameof(ObjectParameter.Value)).EqualTo(7));

        static object? ReadObject(RpcModuleProvider.ResolvedMethodInfo.ExpectedParameter parameter, byte[] json)
        {
            Utf8JsonReader reader = new(json);
            reader.Read();
            return parameter.ValueReader!(ref reader);
        }
    }

    [Test]
    public void Rpc_payload_type_info_caches_generated_metadata_and_resolves_fallbacks()
    {
        JsonTypeInfo<StorageValuesResult> firstGeneratedLookup = RpcPayloadTypeInfo<StorageValuesResult>.Get(EthereumJsonSerializer.JsonOptions);
        JsonTypeInfo<StorageValuesResult> secondGeneratedLookup = RpcPayloadTypeInfo<StorageValuesResult>.Get(EthereumJsonSerializer.JsonOptions);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RpcPayloadTypeInfo<FallbackPayload>.Get(EthereumJsonSerializer.JsonOptions), Is.Not.Null);

            Assert.That(firstGeneratedLookup, Is.SameAs(secondGeneratedLookup));
        }
    }

    [Test]
    public void Runtime_collection_payload_serializes_through_covered_interface([Values] bool canonicalOptions)
    {
        ParityLikeTxTrace[] traces = [new() { Output = [1] }];
        IEnumerable<ParityTxTraceFromReplay> payload = traces.Select(static trace => new ParityTxTraceFromReplay(trace));
        JsonSerializerOptions options = canonicalOptions
            ? EthereumJsonSerializer.JsonOptions
            : new(EthereumJsonSerializer.JsonOptions);
        using ResultWrapper<IEnumerable<ParityTxTraceFromReplay>> response = ResultWrapper<IEnumerable<ParityTxTraceFromReplay>>.Success(payload);
        response.Id = 67;
        ArrayBufferWriter<byte> buffer = new();

        JsonRpcResponseWriter.Write(buffer, response, options);

        Assert.That(Encoding.UTF8.GetString(buffer.WrittenSpan), Is.EqualTo(
            """{"jsonrpc":"2.0","result":[{"output":"0x01","stateDiff":null,"trace":[],"vmTrace":null}],"id":67}"""));
    }

    [Test]
    public void Generated_rpc_type_info_covers_json_rpc_assembly_modules()
    {
        List<string> missing = [];
        AddMissingAssemblyPayloadTypes(typeof(IEthRpcModule).Assembly, missing);

        Assert.That(missing, Is.Empty);
    }

    private static void AddMissingAssemblyPayloadTypes(Assembly assembly, List<string> missing)
    {
        Type[] assemblyTypes = assembly.GetTypes();
        for (int i = 0; i < assemblyTypes.Length; i++)
        {
            Type moduleType = assemblyTypes[i];
            if (!typeof(IRpcModule).IsAssignableFrom(moduleType))
            {
                continue;
            }

            AddMissingModulePayloadTypes(moduleType, missing);
        }
    }

    [Test]
    public void Can_register_via_constructor()
    {
        IRpcModuleProvider moduleProvider = CreateEraAdminModuleProvider();
        Assert.That(moduleProvider.Check("admin_exportHistory", _context), Is.EqualTo(ModuleResolution.Enabled));
    }

    [Test]
    public async Task Can_register_multiple_module_interface_of_same_rpc_module()
    {
        IRpcModuleProvider moduleProvider = CreateEraAdminModuleProvider();

        moduleProvider.RegisterBounded<IAdminRpcModule>(new SingletonFactory<IAdminRpcModule>(Substitute.For<IAdminRpcModule>()), 1, Int32.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(moduleProvider.Check("admin_exportHistory", _context), Is.EqualTo(ModuleResolution.Enabled));
            Assert.That(moduleProvider.Check("admin_addPeer", _context), Is.EqualTo(ModuleResolution.Enabled));
        }

        IRpcModule adminClass = await moduleProvider.Rent("admin_addPeer", true);
        Assert.That((adminClass is IAdminRpcModule), Is.True);
        IRpcModule historyClass = await moduleProvider.Rent("admin_exportHistory", true);
        Assert.That((historyClass is ITestAdminRpcModule), Is.True);
    }

    [Test]
    public void Registers_ordinary_methods_only()
    {
        _moduleProvider.Register(new TestModulePool<IAdminRpcModule>(Substitute.For<IAdminRpcModule>()));
        _moduleProvider.Register(new TestModulePool<ISubscribeRpcModule>(Substitute.For<ISubscribeRpcModule>()));
        _moduleProvider.Register(new TestModulePool<DirectInvokerRpcModule>(new DirectInvokerRpcModule()));

        using (Assert.EnterMultipleScope())
        {
            // Context is inherited through IContextAwareRpcModule; SyncCalls is declared on a class-typed module.
            foreach (string accessor in new[] { "get_Context", "set_Context", "get_SyncCalls" })
            {
                Assert.That(_moduleProvider.Resolve(accessor), Is.Null, accessor);
            }

            foreach (Type type in new[] { typeof(IAdminRpcModule), typeof(ISubscribeRpcModule), typeof(DirectInvokerRpcModule) })
            {
                foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(static m => !m.IsSpecialName))
                {
                    Assert.That(_moduleProvider.Resolve(method.Name), Is.Not.Null, $"{type.Name}.{method.Name}");
                }
            }
        }
    }

    [Test]
    public void ModuleFactory_FromDI_IsLazy([Values] bool preload)
    {
        IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new JsonRpcConfig { PreloadRpcModules = preload }))
            .AddSingleton<TestRpcModuleDependencies>()
            .RegisterSingletonJsonRpcModule<ITestRpcModule, TestRpcModule>()
            .Build();

        _ = container.Resolve<IRpcModuleProvider>();

        Assert.That(container.Resolve<TestRpcModuleDependencies>().WasRequested, Is.EqualTo(preload));
    }

    [TestCase(null)]
    [TestCase(2)]
    public async Task Trace_module_pool_uses_default_or_configured_capacity(int? configuredCapacity)
    {
        JsonRpcConfig config = new()
        {
            EnabledModules = [ModuleType.Trace],
            Timeout = 0,
            TraceModuleConcurrentInstances = configuredCapacity,
        };
        List<ITraceRpcModule> createdModules = [];
        IRpcModuleFactory<ITraceRpcModule> factory = Substitute.For<IRpcModuleFactory<ITraceRpcModule>>();
        factory.Create().Returns(_ =>
        {
            ITraceRpcModule module = Substitute.For<ITraceRpcModule>();
            createdModules.Add(module);
            return module;
        });

        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(config))
            .AddSingleton(factory)
            .Build();

        IRpcModuleProvider provider = container.Resolve<IRpcModuleProvider>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.Resolve<IRpcModuleFactory<ITraceRpcModule>>(), Is.SameAs(factory));
            Assert.That(createdModules, Is.Empty);
        }

        int expectedCapacity = configuredCapacity ?? Environment.ProcessorCount;
        List<IRpcModule> rentedModules = [];
        try
        {
            for (int i = 0; i < expectedCapacity; i++)
            {
                rentedModules.Add(await provider.Rent(nameof(ITraceRpcModule.trace_block), canBeShared: false));
            }

            await Assert.ThrowsAsync<ModuleRentalTimeoutException>(() =>
                provider.Rent(nameof(ITraceRpcModule.trace_block), canBeShared: false).AsTask());
            Assert.That(createdModules, Has.Count.EqualTo(expectedCapacity + 1));
        }
        finally
        {
            foreach (IRpcModule module in rentedModules)
            {
                provider.Return(nameof(ITraceRpcModule.trace_block), module);
            }
        }
    }

    [Test]
    public async Task Preloading_subscribe_module_does_not_construct_module_provider_recursively()
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new JsonRpcConfig { PreloadRpcModules = true }))
            .AddSingleton(Substitute.For<ISubscriptionManager>())
            .RegisterBoundedJsonRpcModule<ISubscribeRpcModule, AutoRpcModuleFactory<ISubscribeRpcModule>>(2, new JsonRpcConfig().Timeout)
            .AddScoped<ISubscribeRpcModule, SubscribeRpcModule>()
            .Build();

        IRpcModuleProvider provider = container.Resolve<IRpcModuleProvider>();

        Assert.That(await provider.Rent("eth_subscribe", false), Is.InstanceOf<SubscribeRpcModule>());
    }

    [Test]
    public async Task Preloaded_subscribe_module_checks_admin_for_peer_events_after_caller_scope_is_disposed([Values] bool adminOnEndpoint)
    {
        ISubscriptionManager manager = Substitute.For<ISubscriptionManager>();
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        manager.AddSubscription(client, SubscriptionType.AdminSubscription.PeerEvents, null).Returns("subscription");
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new JsonRpcConfig { PreloadRpcModules = true }))
            .AddSingleton(manager)
            .RegisterBoundedJsonRpcModule<ISubscribeRpcModule, AutoRpcModuleFactory<ISubscribeRpcModule>>(2, new JsonRpcConfig().Timeout)
            .AddScoped<ISubscribeRpcModule, SubscribeRpcModule>()
            .Build();

        IRpcModuleProvider provider;
        using (ILifetimeScope caller = container.BeginLifetimeScope())
        {
            provider = caller.Resolve<IRpcModuleProvider>();
        }

        SubscribeRpcModule module = (SubscribeRpcModule)await provider.Rent("eth_subscribe", false);
        string[] modules = adminOnEndpoint ? [ModuleType.Eth, ModuleType.Admin] : [ModuleType.Eth];
        module.Context = new JsonRpcContext(RpcEndpoint.Ws, client, new JsonRpcUrl("ws", "localhost", 8546, RpcEndpoint.Ws, isAuthenticated: false, modules));

        ResultWrapper<string> result = module.eth_subscribe(SubscriptionType.AdminSubscription.PeerEvents);
        provider.Return("eth_subscribe", module);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(adminOnEndpoint ? ResultType.Success : ResultType.Failure));
            manager.Received(adminOnEndpoint ? 1 : 0).AddSubscription(client, SubscriptionType.AdminSubscription.PeerEvents, null);
        }
    }

    [Test]
    public void Eth_calls_within_the_limit_start_at_once()
    {
        using IContainer container = CreateEthCallLimitedContainer(limit: 2);
        IRpcModuleProvider provider = container.Resolve<IRpcModuleProvider>();

        ValueTask<IRpcModule> first = provider.Rent("eth_call", true);
        ValueTask<IRpcModule> second = provider.Rent("eth_estimateGas", true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.IsCompletedSuccessfully, Is.True);
            Assert.That(second.IsCompletedSuccessfully, Is.True);
        }
    }

    [Test]
    public async Task Eth_call_above_the_limit_waits_until_a_call_returns()
    {
        using IContainer container = CreateEthCallLimitedContainer(limit: 1);
        IRpcModuleProvider provider = container.Resolve<IRpcModuleProvider>();
        IRpcModule held = await provider.Rent("eth_call", true);

        ValueTask<IRpcModule> waiting = provider.Rent("eth_createAccessList", true);
        Assert.That(waiting.IsCompleted, Is.False);

        provider.Return("eth_call", held);

        Assert.That(await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(10)), Is.Not.Null);
    }

    [Test]
    public async Task Eth_call_wait_times_out_without_holding_a_slot()
    {
        using IContainer container = CreateEthCallLimitedContainer(limit: 1, timeout: 200);
        IRpcModuleProvider provider = container.Resolve<IRpcModuleProvider>();
        IRpcModule held = await provider.Rent("eth_call", true);

        Assert.That(async () => await provider.Rent("eth_call", true), Throws.TypeOf<ModuleRentalTimeoutException>());

        provider.Return("eth_call", held);
        ValueTask<IRpcModule> next = provider.Rent("eth_call", true);
        ValueTask<IRpcModule> overLimit = provider.Rent("eth_call", true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(next.IsCompletedSuccessfully, Is.True);
            Assert.That(overLimit.IsCompleted, Is.False);
        }

        Assert.That(async () => await overLimit, Throws.TypeOf<ModuleRentalTimeoutException>());
    }

    [Test]
    public async Task Cancelled_eth_call_wait_does_not_hold_a_slot()
    {
        using IContainer container = CreateEthCallLimitedContainer(limit: 1);
        IRpcModuleProvider provider = container.Resolve<IRpcModuleProvider>();
        IRpcModule held = await provider.Rent("eth_call", true);
        using CancellationTokenSource cancellation = new();

        ValueTask<IRpcModule> cancelled = provider.Rent("eth_call", true, cancellation.Token);
        await cancellation.CancelAsync();

        Assert.That(async () => await cancelled, Throws.InstanceOf<OperationCanceledException>());

        provider.Return("eth_call", held);
        ValueTask<IRpcModule> next = provider.Rent("eth_call", true);
        ValueTask<IRpcModule> overLimit = provider.Rent("eth_call", true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(next.IsCompletedSuccessfully, Is.True);
            Assert.That(overLimit.IsCompleted, Is.False);
        }

        provider.Return("eth_call", await next);
        Assert.That(await overLimit.AsTask().WaitAsync(TimeSpan.FromSeconds(10)), Is.Not.Null);
    }

    [Test]
    public async Task Other_eth_methods_do_not_wait_for_the_eth_call_limit()
    {
        using IContainer container = CreateEthCallLimitedContainer(limit: 1);
        IRpcModuleProvider provider = container.Resolve<IRpcModuleProvider>();
        await provider.Rent("eth_call", true);

        Assert.That(provider.Rent("eth_blockNumber", true).IsCompletedSuccessfully, Is.True);
    }

    private static IContainer CreateEthCallLimitedContainer(int limit, int timeout = 30_000)
    {
        IRpcModuleFactory<IEthRpcModule> ethModuleFactory = Substitute.For<IRpcModuleFactory<IEthRpcModule>>();
        ethModuleFactory.Create().Returns(Substitute.For<IEthRpcModule>());
        return new ContainerBuilder()
            .AddModule(new TestNethermindModule(new JsonRpcConfig { EthCallMaxConcurrentRequests = limit, Timeout = timeout }))
            .AddSingleton(ethModuleFactory)
            .Build();
    }

    [Test]
    public void Engine_signer_methods_are_served_only_to_authenticated_callers(
        [Values("parity_setEngineSigner", "parity_setEngineSignerSecret", "parity_clearEngineSigner")] string method)
    {
        RegisterParityModule();
        JsonRpcUrl authenticatedUrl = new("http", "127.0.0.1", 8551, RpcEndpoint.Http, true, [ModuleType.Parity]);
        JsonRpcUrl urlWithoutParity = new("http", "127.0.0.1", 8545, RpcEndpoint.Http, false, [ModuleType.Eth]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_moduleProvider.Check(method, new JsonRpcContext(RpcEndpoint.Http)), Is.EqualTo(ModuleResolution.NotAuthenticated));
            Assert.That(_moduleProvider.Check(method, new JsonRpcContext(RpcEndpoint.Ws)), Is.EqualTo(ModuleResolution.NotAuthenticated));
            Assert.That(_moduleProvider.Check(method, new JsonRpcContext(RpcEndpoint.Http, url: authenticatedUrl)), Is.EqualTo(ModuleResolution.Enabled));
            Assert.That(_moduleProvider.Check(method, new JsonRpcContext(RpcEndpoint.Http, url: urlWithoutParity)), Is.EqualTo(ModuleResolution.Disabled));
            Assert.That(_moduleProvider.Check(method, new JsonRpcContext(RpcEndpoint.IPC)), Is.EqualTo(ModuleResolution.Enabled));
        }
    }

    [Test]
    public void Parity_methods_without_the_authentication_flag_are_served_to_unauthenticated_callers()
    {
        RegisterParityModule();

        Assert.That(_moduleProvider.Check("parity_enode", new JsonRpcContext(RpcEndpoint.Http)), Is.EqualTo(ModuleResolution.Enabled));
    }

    private void RegisterParityModule()
    {
        _moduleProvider = CreateProvider(new JsonRpcConfig { EnabledModules = [ModuleType.Parity] });
        _moduleProvider.Register(new SingletonModulePool<IParityRpcModule>(Substitute.For<IParityRpcModule>(), true));
    }

    private static IRpcModuleProvider CreateEraAdminModuleProvider() =>
        CreateProvider(
            new JsonRpcConfig { EnabledModules = [ModuleType.Admin] },
            rpcModules:
            [
                new RpcModuleInfo(typeof(ITestAdminRpcModule), new SingletonModulePool<ITestAdminRpcModule>(Substitute.For<ITestAdminRpcModule>()))
            ]);

    private void RegisterHotModules()
    {
        JsonRpcConfig config = new() { EnabledModules = [ModuleType.Engine, ModuleType.Eth] };
        _moduleProvider = CreateProvider(config, _fileSystem);
        _moduleProvider.Register(new TestModulePool<HotEngineRpcModule>(new HotEngineRpcModule()));
        _moduleProvider.Register(new TestModulePool<HotEthRpcModule>(new HotEthRpcModule()));
    }

    private static void AssertResultMetadata(
        RpcModuleProvider.ResolvedMethodInfo method,
        Type resultWrapperType,
        Type successPayloadType,
        Type? errorDataPayloadType = null,
        bool isTaskWrapped = false,
        bool successPayloadCanHaveDerivedRuntimeType = false)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(method.IsTaskWrapped, Is.EqualTo(isTaskWrapped));
            Assert.That(method.ResultWrapperType, Is.EqualTo(resultWrapperType));
            Assert.That(method.SuccessPayloadType, Is.EqualTo(successPayloadType));
            Assert.That(method.SuccessPayloadTypeInfo, Is.Not.Null);
            Assert.That(method.SuccessPayloadCanHaveDerivedRuntimeType, Is.EqualTo(successPayloadCanHaveDerivedRuntimeType));
            Assert.That(method.ErrorDataPayloadType, Is.EqualTo(errorDataPayloadType));
            Assert.That(method.ErrorDataPayloadCanHaveDerivedRuntimeType, Is.False);
            Assert.That((method.TaskResultAccessor is not null), Is.EqualTo(isTaskWrapped));

            if (errorDataPayloadType is not null)
            {
                Assert.That(method.ErrorDataPayloadTypeInfo, Is.Not.Null);
            }
        }
    }

    private static void AddMissingModulePayloadTypes(Type moduleType, List<string> missing)
    {
        AddMissingMethodPayloadTypes(moduleType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly), missing);

        Type[] interfaceTypes = moduleType.GetInterfaces();
        for (int i = 0; i < interfaceTypes.Length; i++)
        {
            Type interfaceType = interfaceTypes[i];
            if (typeof(IRpcModule).IsAssignableFrom(interfaceType))
            {
                AddMissingMethodPayloadTypes(interfaceType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly), missing);
            }
        }
    }

    private static void AddMissingMethodPayloadTypes(MethodInfo[] methods, List<string> missing)
    {
        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo method = methods[i];
            if (method.IsStatic || method.IsSpecialName || method.ContainsGenericParameters)
            {
                continue;
            }

            AddMissingResultPayloadTypes(method, missing);
            ParameterInfo[] parameters = method.GetParameters();
            for (int j = 0; j < parameters.Length; j++)
            {
                // The dispatcher supplies a CancellationToken, so it is never read from JSON.
                if (parameters[j].ParameterType != typeof(CancellationToken))
                {
                    AddMissingPayloadType(method, $"parameter {parameters[j].Name}", parameters[j].ParameterType, missing);
                }
            }
        }
    }

    private static void AddMissingResultPayloadTypes(MethodInfo method, List<string> missing)
    {
        Type resultType = UnwrapTaskLike(method.ReturnType);
        if (!resultType.IsGenericType)
        {
            return;
        }

        Type genericTypeDefinition = resultType.GetGenericTypeDefinition();
        if (genericTypeDefinition != typeof(ResultWrapper<>) && genericTypeDefinition != typeof(ResultWrapper<,>))
        {
            return;
        }

        Type[] genericArguments = resultType.GetGenericArguments();
        AddMissingPayloadType(method, "result", genericArguments[0], missing);
        if (genericTypeDefinition == typeof(ResultWrapper<,>))
        {
            AddMissingPayloadType(method, "error data", genericArguments[1], missing);
        }
    }

    private static Type UnwrapTaskLike(Type type)
    {
        if (!type.IsGenericType)
        {
            return type;
        }

        Type genericTypeDefinition = type.GetGenericTypeDefinition();
        return genericTypeDefinition == typeof(Task<>) || genericTypeDefinition == typeof(ValueTask<>)
            ? type.GetGenericArguments()[0]
            : type;
    }

    private static void AddMissingPayloadType(MethodInfo method, string role, Type type, List<string> missing)
    {
        if (type.IsByRef)
        {
            type = type.GetElementType()!;
        }

        if (type.ContainsGenericParameters || type == typeof(void))
        {
            return;
        }

        if (!RpcGeneratedTypeInfoRegistry.TryGet(type, out _))
        {
            missing.Add($"{method.DeclaringType?.FullName}.{method.Name} {role}: {type.FullName ?? type.Name}");
        }
    }

    [RpcModule(ModuleType.Engine)]
    private sealed class HotEngineRpcModule : IRpcModule
    {
        public ResultWrapper<string> engine_newPayloadV4() => ResultWrapper<string>.Success(string.Empty);

        public ResultWrapper<string> engine_getBlobsV2() => ResultWrapper<string>.Success(string.Empty);

        public ResultWrapper<string> engine_forkchoiceUpdatedV3() => ResultWrapper<string>.Success(string.Empty);
    }

    [RpcModule(ModuleType.Eth)]
    private sealed class HotEthRpcModule : IRpcModule
    {
        public ResultWrapper<HexBytes> eth_call() => ResultWrapper<HexBytes>.Success(default);

        public ResultWrapper<string> eth_getBlockByNumber() => ResultWrapper<string>.Success(string.Empty);

        public ResultWrapper<string> eth_chainId() => ResultWrapper<string>.Success(string.Empty);
    }

    [RpcModule(ModuleType.Net)]
    private sealed class DirectInvokerRpcModule : IRpcModule
    {
        public int SyncCalls { get; private set; }
        public int AsyncCalls { get; private set; }
        public int ParameterCalls { get; private set; }
        public int FourParameterCalls { get; private set; }

        public ResultWrapper<string> direct_sync()
        {
            SyncCalls++;
            return ResultWrapper<string>.Success("sync");
        }

        public Task<ResultWrapper<long>> direct_async()
        {
            AsyncCalls++;
            return Task.FromResult(ResultWrapper<long>.Success(5));
        }

        public ResultWrapper<string> direct_with_param(string value)
        {
            ParameterCalls++;
            return ResultWrapper<string>.Success(value);
        }

        public ResultWrapper<string> direct_with_four_params(string first, string second, string third, string fourth)
        {
            FourParameterCalls++;
            return ResultWrapper<string>.Success(first + second + third + fourth);
        }

        public ResultWrapper<int> direct_required_value_param(int value) => ResultWrapper<int>.Success(value);

        public ResultWrapper<bool> direct_with_cancellation_token(string value, CancellationToken cancellationToken) =>
            ResultWrapper<bool>.Success(cancellationToken.CanBeCanceled);

        public ResultWrapper<int> direct_with_converter(
            [JsonRpcParameter(ConverterType = typeof(SingleIntArrayConverter))] int[] values) =>
            ResultWrapper<int>.Success(values[0]);

        public ResultWrapper<int> direct_with_base_type_converter(
            [JsonRpcParameter(ConverterType = typeof(IntListConverter))] int[] values) =>
            ResultWrapper<int>.Success(values[0]);

        public ResultWrapper<int> direct_with_object_param(ObjectParameter parameter) => ResultWrapper<int>.Success(parameter.Value);

        public ResultWrapper<int> direct_with_underreading_converter(
            [JsonRpcParameter(ConverterType = typeof(UnderReadingIntArrayConverter))] int[] values) =>
            ResultWrapper<int>.Success(values.Length);

        public ResultWrapper<int> direct_with_overreading_converter(
            [JsonRpcParameter(ConverterType = typeof(OverReadingIntArrayConverter))] int[] values) =>
            ResultWrapper<int>.Success(values.Length);

        public ResultWrapper<string, bool> direct_typed_error_data() =>
            ResultWrapper<string, bool>.Fail("typed", ErrorCodes.InvalidParams, false);

        public Task<ResultWrapper<string, string>> direct_async_typed_error_data() =>
            Task.FromResult(ResultWrapper<string, string>.Fail("typed", ErrorCodes.InvalidParams, "error-data"));

        public ResultWrapper<PolymorphicPayload> direct_polymorphic() => ResultWrapper<PolymorphicPayload>.Success(new());
    }

    [RpcModule(ModuleType.Eth)]
    private interface ITestRpcModule : IRpcModule { }

    private sealed class MisplacedCancellationTokenModule
    {
        public ResultWrapper<bool> misplaced_cancellation_token(CancellationToken cancellationToken, string value) =>
            ResultWrapper<bool>.Success(cancellationToken.CanBeCanceled);
    }

    [RpcModule(ModuleType.Admin)]
    public interface ITestAdminRpcModule : IRpcModule
    {
        [JsonRpcMethod(Description = "Test admin history export method.")]
        ResultWrapper<string> admin_exportHistory();
    }

    private class TestRpcModuleDependencies { internal bool WasRequested; }

    private class TestRpcModule : ITestRpcModule { public TestRpcModule(TestRpcModuleDependencies dependencies) => dependencies.WasRequested = true; }

    private sealed class FallbackPayload { public string? Value { get; set; } }

    public sealed class SingleIntArrayConverter : JsonConverter<int[]>
    {
        public override int[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            reader.Skip();
            return [42];
        }

        public override void Write(Utf8JsonWriter writer, int[] value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    public sealed class IntListConverter : JsonConverter<IReadOnlyList<int>>
    {
        public override bool CanConvert(Type typeToConvert) => typeof(IReadOnlyList<int>).IsAssignableFrom(typeToConvert);

        public override IReadOnlyList<int> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            reader.Skip();
            return new[] { 42 };
        }

        public override void Write(Utf8JsonWriter writer, IReadOnlyList<int> value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    public sealed class ObjectParameter
    {
        public int Value { get; set; }
    }

    public sealed class UnderReadingIntArrayConverter : JsonConverter<int[]>
    {
        public override int[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => [];

        public override void Write(Utf8JsonWriter writer, int[] value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    public sealed class OverReadingIntArrayConverter : JsonConverter<int[]>
    {
        public override int[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            reader.Skip();
            reader.Read();
            return [];
        }

        public override void Write(Utf8JsonWriter writer, int[] value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    private class PolymorphicPayload { }

    private sealed class TestModulePool<T>(T module) : IRpcModulePool<T> where T : IRpcModule
    {
        public IRpcModuleFactory<T> Factory { get; } = new TestModuleFactory(module);

        public Task<T> GetModule(bool canBeShared) => Task.FromResult(module);

        public void ReturnModule(T module) { }

        private sealed class TestModuleFactory(T module) : IRpcModuleFactory<T> { public T Create() => module; }
    }
}
