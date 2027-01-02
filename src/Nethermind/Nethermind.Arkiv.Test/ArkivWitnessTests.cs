// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Autofac;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nethermind.Api.Extensions;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain.Find;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Authentication;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Proof;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.SszRest;
using Nethermind.Merge.Plugin.SszRest.Handlers;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// An Arkiv node builds no execution witness: a block's state root is GolemDB's commitment, which the account-trie walk
/// of a witness cannot prove. The witness methods and endpoints are not advertised, over JSON-RPC or SSZ-REST, and every
/// way to a witness is refused with one message that says so.
/// </summary>
[TestFixture]
public class ArkivWitnessTests
{
    private static readonly PrivateKey Sender = ArkivHost.Keys[0];
    private static readonly Address Recipient = ArkivHost.Keys[8].Address;

    /// <summary>
    /// <c>engine_exchangeCapabilities</c> lists no witness method or endpoint, the plain methods stay, and the block
    /// processor does not capture witnesses, which it does when the witness method is advertised.
    /// </summary>
    [Test]
    public async Task The_witness_methods_are_not_advertised_and_no_witness_is_captured()
    {
        await using ArkivHost host = await ArkivHost.Start();
        FrozenDictionary<string, RpcCapabilityOptions> capabilities = host.Container.Resolve<IRpcCapabilitiesProvider>().GetEngineCapabilities();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capabilities.Keys.Where(static c => c.Contains("witness", StringComparison.OrdinalIgnoreCase)), Is.Empty);
            Assert.That(capabilities[nameof(IEngineRpcModule.engine_newPayloadV4)].IsEnabled(), Is.True, "the plain method stays");
            Assert.That(host.Container.Resolve<IMainProcessingContext>().BlockProcessor, Is.Not.InstanceOf<WitnessCapturingBlockProcessor>());
        }
    }

    /// <summary>
    /// <c>engine_newPayloadWithWitnessV4</c> is refused for a payload the node holds, and for a new one, which the refusal
    /// leaves unprocessed: <c>engine_newPayloadV4</c> imports it as before.
    /// </summary>
    [TestCase(true, TestName = "The_engine_witness_method_is_refused(known payload)")]
    [TestCase(false, TestName = "The_engine_witness_method_is_refused(new payload)")]
    public async Task The_engine_witness_method_is_refused(bool known)
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block block = known ? await host.ProduceAndImport(Transfer()) : await host.Produce(Transfer());

        using ResultWrapper<NewPayloadWithWitnessV1Result> answer = await host.Engine.engine_newPayloadWithWitnessV4(
            ExecutionPayloadV3.Create(block), [], block.ParentBeaconBlockRoot, block.ExecutionRequests ?? []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(answer.ErrorCode, Is.EqualTo(ErrorCodes.MethodNotFound));
            Assert.That(answer.Result.Error, Is.EqualTo(ArkivWitnessRefusal.Message));
            Assert.That(host.BlockTree.FindBlock(block.Hash!) is not null, Is.EqualTo(known), "a new payload is not processed");
        }
        if (!known) Assert.That((await host.NewPayload(block)).Status, Is.EqualTo(PayloadStatus.Valid), "the plain method imports it");
    }

    /// <summary>
    /// The other ways to a witness of an imported block are refused with the same code and message, which the JSON-RPC
    /// service answers an <see cref="RpcErrorException"/> with: <c>debug_executionWitness</c>, <c>proof_call</c>, and
    /// the witness builder of the Engine API's SSZ witness endpoints.
    /// </summary>
    [TestCase("debug_executionWitness")]
    [TestCase("proof_call")]
    [TestCase("payload witness builder")]
    public async Task Every_other_way_to_a_witness_is_refused(string path)
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block block = await host.ProduceAndImport(Transfer());
        Action witness = path switch
        {
            "debug_executionWitness" => () => host.Container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create().debug_executionWitness(new BlockParameter(block.Number)),
            "proof_call" => () => host.Container.Resolve<IRpcModuleFactory<IProofRpcModule>>().Create()
                .proof_call(new LegacyTransactionForRpc { To = Recipient }, new BlockParameter(block.Number)).Dispose(),
            _ => () => host.Container.Resolve<BlockWitnessGenerator>().Generate(block),
        };

        RpcErrorException refusal = Assert.Throws<RpcErrorException>(() => witness())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusal.Code, Is.EqualTo(ErrorCodes.MethodNotFound));
            Assert.That(refusal.Message, Is.EqualTo(ArkivWitnessRefusal.Message));
        }
    }

    /// <summary>
    /// Over SSZ-REST, <c>GET /engine/v1/capabilities</c> lists no witness resource and keeps the others, and an
    /// authenticated <c>GET payloads/{payload_id}/witness</c> in a supported wire fork, which reaches the endpoint's
    /// handler, answers the refusal <c>POST payloads/witness</c> answers (HTTP 404, method-not-found) before the payload
    /// is looked up. The control is the stock configurer alone over this Arkiv node's container: it lists both witness
    /// resources and reaches the node's witness builder, which refuses, so it answers a generic server error (HTTP 500).
    /// A node without the Arkiv plugin builds the witness with its own stock factory instead.
    /// </summary>
    [Test]
    public async Task The_SSZ_witness_endpoints_are_not_advertised_and_refused()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block block = await host.Produce(Transfer());
        SszMiddleware arkiv = SszEndpoints(block, host.Container.Resolve<IJsonRpcServiceConfigurer[]>());
        SszMiddleware stock = SszEndpoints(block, [new SszMiddlewareConfigurer(host.Container)]);

        (int arkivStatus, string arkivCapabilities) = await Send(arkiv, SszRestPaths.Capabilities);
        (int stockStatus, string stockCapabilities) = await Send(stock, SszRestPaths.Capabilities);
        (int refusedStatus, string refusal) = await Send(arkiv, "payloads/0x0102030405060708/witness");
        (int builtStatus, _) = await Send(stock, "payloads/0x0102030405060708/witness");

        string[] stockResources = Resources(stockCapabilities);
        using JsonDocument refused = JsonDocument.Parse(refusal);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((arkivStatus, stockStatus), Is.EqualTo((200, 200)));
            Assert.That(stockResources, Does.Contain(SszRestPaths.PayloadWithWitness).And.Contain(SszRestPaths.BuiltPayloadWithWitness), "the stock list");
            Assert.That(Resources(arkivCapabilities), Is.EqualTo(stockResources.Where(static r => !r.Contains("witness", StringComparison.OrdinalIgnoreCase))));
            Assert.That(refusedStatus, Is.EqualTo(404));
            Assert.That(refused.RootElement.GetProperty("type").GetString(), Is.EqualTo("/engine-api/errors/method-not-found"));
            Assert.That(refused.RootElement.GetProperty("detail").GetString(), Is.EqualTo(ArkivWitnessRefusal.Message));
            Assert.That(builtStatus, Is.EqualTo(500), "the stock endpoint reaches the witness builder");
        }

        static string[] Resources(string capabilities)
        {
            using JsonDocument document = JsonDocument.Parse(capabilities);
            return [.. document.RootElement.GetProperty("fork_scoped_endpoints").EnumerateArray().Select(static e => e.GetString()!)];
        }
    }

    private const int EnginePort = 8551;

    /// <summary>
    /// The SSZ-REST middleware as the JSON-RPC web host composes it from <paramref name="configurers"/>, on an
    /// authenticated engine port, with a payload build that holds <paramref name="block"/>.
    /// </summary>
    private static SszMiddleware SszEndpoints(Block block, IEnumerable<IJsonRpcServiceConfigurer> configurers)
    {
        ServiceCollection services = [];
        foreach (IJsonRpcServiceConfigurer configurer in configurers) configurer.Configure(services);
        IEngineRpcModule engine = Substitute.For<IEngineRpcModule>();
        engine.engine_getPayloadV6(Arg.Any<byte[]>()).Returns(_ =>
            ResultWrapper<GetPayloadV6Result?>.Success(new GetPayloadV6Result(block, UInt256.One, new BlobsBundleV2(block), [], false)));
        IJsonRpcUrlCollection urls = Substitute.For<IJsonRpcUrlCollection>();
        JsonRpcUrl engineUrl = new("http", "localhost", EnginePort, RpcEndpoint.Http, true, ["engine"]);
        urls.TryGetValue(EnginePort, out Arg.Any<JsonRpcUrl?>()).Returns(c =>
        {
            c[1] = engineUrl;
            return true;
        });
        services.AddSingleton(engine);
        services.AddSingleton(urls);
        services.AddSingleton<IRpcAuthentication>(NoAuthentication.Instance);
        return ActivatorUtilities.CreateInstance<SszMiddleware>(services.BuildServiceProvider(), (RequestDelegate)(static _ => Task.CompletedTask));
    }

    private static async Task<(int Status, string Body)> Send(SszMiddleware middleware, string resource)
    {
        DefaultHttpContext context = new();
        context.Connection.LocalPort = EnginePort;
        context.Request.Method = "GET";
        context.Request.Path = "/engine/v1/" + resource;
        context.Request.Headers.Authorization = "token";
        context.Request.Headers.Accept = resource == SszRestPaths.Capabilities ? "application/json" : "application/octet-stream";
        context.Request.Headers[SszMiddleware.ForkHeaderName] = "amsterdam";
        context.Request.Body = Stream.Null;
        using MemoryStream response = new();
        context.Response.Body = response;
        await middleware.InvokeAsync(context);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()));
    }

    private static Transaction Transfer() => Build.A.Transaction
        .WithType(TxType.EIP1559)
        .WithChainId(ArkivHost.ChainId)
        .WithNonce(0)
        .WithTo(Recipient)
        .WithValue(5)
        .WithGasLimit(21_000)
        .WithMaxFeePerGas(10 * Unit.GWei)
        .WithMaxPriorityFeePerGas(Unit.GWei)
        .SignedAndResolved(ArkivHost.Ecdsa, Sender)
        .TestObject;
}
