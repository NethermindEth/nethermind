// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Facade;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Facade.Simulate;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Test.Modules.Simulate;
using NSubstitute;
using NUnit.Framework;
using Nethermind.JsonRpc.Test.Modules.Eth;
using Nethermind.JsonRpc.Test.Modules.Eth.Simulate;

namespace Nethermind.JsonRpc.Test.Modules;

public class DebugSimulateTestsBlocksAndTransactions : TracedSimulateTestsBase<GethLikeTxTrace>
{
    protected override ISimulateBlockTracerFactory<GethLikeTxTrace> CreateTracerFactory() =>
        new GethStyleSimulateBlockTracerFactory(GethTraceOptions.Default);

    protected override void AssertSerializationBlockResult(SimulateBlockResult<GethLikeTxTrace> blockResult) =>
        Assert.That(blockResult.Traces.Select(static c => c.Failed), Is.EqualTo(new[] { false, false }));

    [TestCaseSource(typeof(EthRpcSimulateTestsBase), nameof(EthRpcSimulateTestsBase.GasCapSimulateCases))]
    public async Task Test_debug_simulate_respects_gas_cap(ulong gasCap, ulong? requestGas, bool expectCapped)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        chain.Container.Resolve<IJsonRpcConfig>().GasCap = gasCap;

        ResultWrapper<IReadOnlyList<SimulateBlockResult<GethLikeTxTrace>>> result = chain.DebugRpcModule.debug_simulateV1(
            EthRpcSimulateTestsBase.CreateGasProbePayload(requestGas),
            BlockParameter.Latest);
        Assert.That((bool)result.Result, Is.True, result.Result.ToString());

        GethLikeTxTrace trace = result.Data.First().Traces.First();
        Assert.That(trace.Failed, Is.False);

        UInt256 gasAvailable = new(trace.ReturnValue, isBigEndian: true);
        if (expectCapped)
        {
            Assert.That(gasAvailable, Is.LessThan((UInt256)gasCap));
        }

        Assert.That(gasAvailable, Is.GreaterThan(UInt256.Zero));
    }

    [Test]
    public async Task Debug_simulate_traces_report_remaining_gas_when_omitted(
        [Values("callTracer", "flatCallTracer", "{fault:function(){},result:function(ctx){return ctx.gas;}}")] string tracer,
        [Values(200_000_000UL, 60_000UL)] ulong gasCap)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        chain.Container.Resolve<IJsonRpcConfig>().GasCap = gasCap;
        const ulong blockGasLimit = 4_000_000;
        LegacyTransactionForRpc transfer = new() { From = TestItem.AddressA, To = TestItem.AddressB, GasPrice = 0 };
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls = [new() { BlockOverrides = new() { GasLimit = blockGasLimit }, Calls = [transfer, transfer] }]
        };

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_simulateV1", payload, "latest", new { tracer });

        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement traces = document.RootElement.GetProperty("result")[0].GetProperty("traces");
        ulong available = Math.Min(blockGasLimit, gasCap);
        Assert.That(traces.EnumerateArray().Select(trace => tracer switch
        {
            "callTracer" => Convert.ToUInt64(trace.GetProperty("gas").GetString(), 16),
            "flatCallTracer" => Convert.ToUInt64(trace[0].GetProperty("action").GetProperty("gas").GetString(), 16),
            _ => trace.GetUInt64()
        }), Is.EqualTo(new[] { available, available - 21_000 }));
    }

    /// <summary>The call tracer reports the gas the call runs with, after the RPC gas cap clamps the requested gas.</summary>
    [Test]
    public async Task Test_debug_simulate_call_tracer_reports_the_gas_capped_gas([Values] bool validation)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        chain.Container.Resolve<IJsonRpcConfig>().GasCap = 30_000;
        SimulatePayload<TransactionForRpc> payload = EthRpcSimulateTestsBase.CreateGasProbePayload(50_000);
        payload.BlockStateCalls![0].BlockOverrides = new BlockOverride { GasLimit = 100_000, BaseFeePerGas = 0 };
        payload.Validation = validation;

        string serialized = await RpcTest.TestSerializedRequest(
            chain.DebugRpcModule, "debug_simulateV1", payload, "latest", new GethTraceOptions { Tracer = "callTracer" });

        using JsonDocument document = JsonDocument.Parse(serialized);
        JsonElement root = document.RootElement;
        Assert.That(root.TryGetProperty("result", out JsonElement result), Is.True, serialized);
        string gas = result[0].GetProperty("traces")[0].GetProperty("gas").GetString()!;
        Assert.That(Convert.ToUInt64(gas, 16), Is.EqualTo(30_000UL));
    }

    private const string HashTracer = """
        {fault:function(){}, result:function(ctx){
            return {transactionHash:toHex(ctx.txHash), blockHash:ctx.blockHash === null ? null : toHex(ctx.blockHash)};
        }}
        """;

    [Test]
    public async Task Debug_simulate_reports_only_final_hashes([Values("flatCallTracer", "muxTracer", HashTracer)] string tracer)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        // Omit gas and nonce so the simulation rehashes each transaction. CALL creates a second flat frame.
        LegacyTransactionForRpc call = new() { From = TestItem.AddressA, To = TestItem.AddressB, GasPrice = 0 };
        byte[] code = Bytes.FromHexString($"6000600060006000600073{TestItem.AddressC.Bytes.ToHexString()}5af100");
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride> { [TestItem.AddressB] = new() { Code = code } },
                    Calls = [call]
                },
                new() { Calls = [call, call] }
            ]
        };
        object options = tracer == "muxTracer" ? new { tracer, tracerConfig = new { flatCallTracer = new { } } } : new { tracer };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_simulateV1", payload, "latest", options);

        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement blocks = document.RootElement.GetProperty("result");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks.GetArrayLength(), Is.EqualTo(2));
            for (int i = 0; i < blocks.GetArrayLength(); i++)
            {
                JsonElement block = blocks[i];
                JsonElement traces = block.GetProperty("traces");
                JsonElement transactions = block.GetProperty("transactions");
                Assert.That(traces.GetArrayLength(), Is.EqualTo(i + 1));
                for (int j = 0; j < traces.GetArrayLength(); j++)
                {
                    string? txHash = transactions[j].GetString();
                    JsonElement trace = traces[j];
                    if (tracer == HashTracer)
                    {
                        Assert.That(trace.GetProperty("transactionHash").GetString(), Is.EqualTo(txHash));
                        Assert.That(trace.GetProperty("blockHash").ValueKind, Is.EqualTo(JsonValueKind.Null));
                        continue;
                    }

                    JsonElement frames = tracer == "muxTracer" ? trace.GetProperty("flatCallTracer") : trace;
                    Assert.That(frames.GetArrayLength(), Is.EqualTo(2));
                    foreach (JsonElement frame in frames.EnumerateArray())
                    {
                        Assert.That(frame.GetProperty("transactionHash").GetString(), Is.EqualTo(txHash));
                        Assert.That(frame.GetProperty("blockHash").GetString(), Is.EqualTo(block.GetProperty("hash").GetString()));
                    }
                }
            }
        }
    }

    [Test]
    public async Task Test_debug_simulate_mux_reports_the_trace_data_limit()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        chain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize = 1;
        SimulatePayload<TransactionForRpc> payload = EthRpcSimulateTestsBase.CreateGasProbePayload(50_000);

        string serialized = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_simulateV1", payload, "latest",
            new { tracer = "muxTracer", tracerConfig = new { callTracer = new { } } });

        using JsonDocument document = JsonDocument.Parse(serialized);
        int? code = document.RootElement.TryGetProperty("error", out JsonElement error) ? error.GetProperty("code").GetInt32() : null;
        Assert.That(code, Is.EqualTo(ErrorCodes.ClientLimitExceededError), serialized);
    }

    [Test]
    public async Task TestTransferLogsAddress()
    {
        SimulatePayload<TransactionForRpc> payload = EthSimulateTestsBlocksAndTransactions.CreateTransferLogsAddressPayload();
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        Console.WriteLine("current test: simulateTransferOverBlockStateCalls");
        ResultWrapper<IReadOnlyList<SimulateBlockResult<GethLikeTxTrace>>> result = chain.DebugRpcModule.debug_simulateV1(payload!, BlockParameter.Latest);
        Assert.That(result.Data.First().Traces.First().TxHash, Is.EqualTo(new Core.Crypto.Hash256("0xe690a6e09e13d163bc8b92c725202e9633770b14c8541a0ee48794ae014351f0")));
    }

    [Test]
    public async Task TestSerializationDebugSimulate()
    {
        SimulatePayload<TransactionForRpc> payload = EthSimulateTestsBlocksAndTransactions.CreateTransferLogsAddressPayload();
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        JsonRpcResponse response = await RpcTest.TestRequest(chain.DebugRpcModule, "debug_simulateV1", payload!, "latest");
        IReadOnlyList<SimulateBlockResult<GethLikeTxTrace>> data = RpcTest.AssertSuccess<IReadOnlyList<SimulateBlockResult<GethLikeTxTrace>>>(response);
        Assert.That(data.First().Traces.First().TxHash, Is.EqualTo(new Core.Crypto.Hash256("0xe690a6e09e13d163bc8b92c725202e9633770b14c8541a0ee48794ae014351f0")));
    }

    [Test]
    public async Task TestSerializationDebugSimulate_ensure_have_traces_instead_of_calls()
    {
        SimulatePayload<TransactionForRpc> payload = EthSimulateTestsBlocksAndTransactions.CreateTransferLogsAddressPayload();
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        string serialized = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_simulateV1", payload!, "latest");

        Assert.That(serialized, Does.Contain("\"traces\":"));
    }

    [Test]
    public async Task Test_simulate_error_message_includes_block_number()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        // Create a simple payload
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls = [new BlockStateCall<TransactionForRpc>
            {
                Calls = [new LegacyTransactionForRpc
                {
                    From = TestItem.AddressA,
                    To = TestItem.AddressB,
                    Value = 1000.Ether
                }]
            }]
        };

        // Mock the blockchain bridge to return false for HasStateForBlock
        IBlockchainBridge mockBridge = Substitute.For<IBlockchainBridge>();
        mockBridge.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(false);

        SimulateTxExecutor<GethLikeTxTrace> executor = new(mockBridge, chain.BlockFinder, new JsonRpcConfig(), chain.SpecProvider, new GethStyleSimulateBlockTracerFactory(GethTraceOptions.Default));

        // Execute and verify the error message includes block number
        ResultWrapper<IReadOnlyList<SimulateBlockResult<GethLikeTxTrace>>> result = executor.Execute(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Failure));
            Assert.That(result.Result.Error, Does.Contain("No state available for block"));
        }
        // Verify the error message includes both block number and hash (format: "{number} ({hash})")
        Assert.That(result.Result.Error, Does.Match(@"No state available for block \d+ \(0x[a-fA-F0-9]{64}\)"));
    }

    [Test]
    public async Task Simulate_disposes_the_block_tracer_it_created([Values] bool tracerThrows)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        IBlockTracer<GethLikeTxTrace> tracer = Substitute.For<IBlockTracer<GethLikeTxTrace>, IDisposable>();
        if (tracerThrows)
        {
            tracer.When(static t => t.StartNewBlockTrace(Arg.Any<Block>())).Do(static _ => throw new ArgumentException("invalid tracer"));
        }

        ISimulateBlockTracerFactory<GethLikeTxTrace> tracerFactory = Substitute.For<ISimulateBlockTracerFactory<GethLikeTxTrace>>();
        tracerFactory.CreateSimulateBlockTracer(Arg.Any<bool>(), Arg.Any<IWorldState>(), Arg.Any<ISpecProvider>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>()).Returns(tracer);
        SimulatePayload<TransactionWithSourceDetails> payload = new() { BlockStateCalls = [new BlockStateCall<TransactionWithSourceDetails>()] };

        SimulateOutput<GethLikeTxTrace> result = chain.Bridge.Simulate(chain.BlockFinder.Head!.Header, payload, tracerFactory, 10_000_000, default);

        Assert.That(result.IsInvalidInput, Is.EqualTo(tracerThrows));
        ((IDisposable)tracer).Received(1).Dispose();
    }
}
