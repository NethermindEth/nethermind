// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using NUnit.Framework;

namespace Nethermind.Evm.Test.Tracing;

/// <summary>
/// The call tracer's stack-underflow detail reports the depth at the faulting opcode, also after earlier opcodes
/// changed the depth without writing it back to the stack.
/// </summary>
[TestFixture]
public class StackHeadCallTracerTests : VirtualMachineTestsBase
{
    private static readonly JsonSerializerOptions SerializerOptions = new(EthereumJsonSerializer.JsonOptionsIndented) { NewLine = "\n" };

    [TestCase("56", "stack underflow (0 <=> 1)", TestName = "JUMP")]
    [TestCase("5f5056", "stack underflow (0 <=> 1)", TestName = "PUSH0 POP JUMP")]
    [TestCase("5f5f205056", "stack underflow (0 <=> 1)", TestName = "PUSH0 PUSH0 KECCAK256 POP JUMP")]
    [TestCase("5f545056", "stack underflow (0 <=> 1)", TestName = "PUSH0 SLOAD POP JUMP")]
    [TestCase("5f5f5f5f20205050505056", "stack underflow (0 <=> 1)", TestName = "PUSH0 x4 KECCAK256 x2 POP x4 JUMP")]
    [TestCase("5f5f205051", "stack underflow (0 <=> 1)", TestName = "PUSH0 PUSH0 KECCAK256 POP MLOAD")]
    public void Underflow_detail_reports_depth_at_faulting_opcode(string bytecode, string expectedError)
    {
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.PragueActivation, 100000, Bytes.FromHexString(bytecode));
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(MainnetSpecProvider.PragueActivation);
        using NativeCallTracer tracer = new(tx, spec, GethTraceOptions.Default with { Tracer = NativeCallTracer.CallTracer });
        _processor.CallAndRestore(tx, block.Header, tracer);
        using GethLikeTxTrace result = tracer.BuildResult();
        string json = JsonSerializer.Serialize(result.CustomTracerResult?.Value, SerializerOptions);
        using JsonDocument doc = JsonDocument.Parse(json);
        string? error = doc.RootElement.TryGetProperty("error", out JsonElement e) ? e.GetString() : null;
        Assert.That(error, Is.EqualTo(expectedError), json);
    }
}
