// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.Serialization.Json;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Data;

public class BlockOverrideConverterTests
{
    private static readonly Dictionary<Type, object> SampleValues = new()
    {
        [typeof(ulong?)] = 7UL,
        [typeof(UInt256?)] = (UInt256)9,
        [typeof(Hash256)] = TestItem.KeccakA,
        [typeof(Address)] = TestItem.AddressA,
        [typeof(Withdrawal[])] = Array.Empty<Withdrawal>(),
    };

    private static IEnumerable<PropertyInfo> SerializedProperties() =>
        typeof(BlockOverride).GetProperties().Where(static p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() is null);

    /// <remarks>The converter lists the fields by hand, so a property it misses would be rejected on read and dropped on write.</remarks>
    [TestCaseSource(nameof(SerializedProperties))]
    public void Converter_round_trips_every_property(PropertyInfo property)
    {
        Assert.That(SampleValues.TryGetValue(property.PropertyType, out object? sample), $"No sample value for {property.PropertyType}");
        BlockOverride original = new();
        property.SetValue(original, sample);
        EthereumJsonSerializer serializer = new();

        string json = serializer.Serialize(original);
        BlockOverride? roundTripped = serializer.Deserialize<BlockOverride>(json);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Does.Contain($"\"{JsonNamingPolicy.CamelCase.ConvertName(property.Name)}\""));
            Assert.That(property.GetValue(roundTripped), Is.EqualTo(sample));
        }
    }

    [TestCase("""{"fooBar":"0x1"}""", "unknown field")]
    [TestCase("""{"difficulty":"0x1"}""", "unknown field")]
    [TestCase("""{"time":"0x1","Time":"0x1"}""", "name the same field")]
    [TestCase("\"0x1\"", "Expected an object")]
    [TestCase("[]", "Expected an object")]
    public void Converter_rejects_invalid_input(string json, string expectedMessage)
    {
        EthereumJsonSerializer serializer = new();
        Assert.That(() => serializer.Deserialize<BlockOverride>(json), Throws.TypeOf<JsonException>()
            .With.Message.Contain(expectedMessage));
    }

    [Test]
    public void Converter_writes_empty_object_under_WhenWritingDefault()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        };

        string empty = JsonSerializer.Serialize(new BlockOverride(), options);
        string zeroNumber = JsonSerializer.Serialize(new BlockOverride { Number = 0 }, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(empty, Is.EqualTo("{}"));
            Assert.That(zeroNumber, Does.Contain("\"number\""));
            Assert.That(zeroNumber, Does.Contain("0x0"));
        }
    }

    public enum RpcPath { BlockOverride, BlockOverrideParameter, SimulateBlock, TraceOptions, TransactionBundle }

    private const string EveryField =
        """{"number":"0x1","prevRandao":"0x1111111111111111111111111111111111111111111111111111111111111111","time":"0x2","gasLimit":"0x3","feeRecipient":"0x00000000000000000000000000000000000000aa","baseFeePerGas":"0x4","blobBaseFee":"0x5","withdrawals":[{"index":"0x6","validatorIndex":"0x7","address":"0x00000000000000000000000000000000000000bb","amount":"0x8"}],"beaconRoot":"0x2222222222222222222222222222222222222222222222222222222222222222"}""";

    private static IEnumerable<string> InvalidBlockOverrides() =>
    [
        """{"number":"0x1","difficulty":"0x1"}""",
        """{"time":"0x1","Time":"0x2"}""",
        """[]""",
    ];

    /// <remarks>Every request shape that carries a block override reads it with the RPC options.</remarks>
    private static BlockOverride? Read(RpcPath path, string blockJson) => path switch
    {
        RpcPath.BlockOverride => new EthereumJsonSerializer().Deserialize<BlockOverride>(blockJson),
        RpcPath.BlockOverrideParameter => JsonSerializer.Deserialize<BlockOverride>(blockJson, EthereumJsonSerializer.JsonRpcRequestOptions),
        RpcPath.SimulateBlock => JsonSerializer.Deserialize<BlockStateCall<TransactionForRpc>>(
            $$"""{"blockOverrides":{{blockJson}}}""", EthereumJsonSerializer.JsonRpcRequestOptions)!.BlockOverrides,
        RpcPath.TraceOptions => JsonSerializer.Deserialize<GethTraceOptions>(
            $$"""{"blockOverrides":{{blockJson}}}""", TraceOptionsSerializerOptions())!.BlockOverrides,
        RpcPath.TransactionBundle => JsonSerializer.Deserialize<TransactionBundle>(
            $$"""{"blockOverride":{{blockJson}}}""", EthereumJsonSerializer.JsonRpcRequestOptions)!.BlockOverride,
        _ => throw new ArgumentOutOfRangeException(nameof(path)),
    };

    /// <remarks>The options the RPC module provider builds for a <see cref="GethTraceOptions"/> parameter.</remarks>
    private static JsonSerializerOptions TraceOptionsSerializerOptions()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonRpcRequestOptions);
        options.Converters.Insert(0, new GethTraceOptionsConverter());
        return options;
    }

    [Test]
    public void Block_override_with_every_field_round_trips([Values] RpcPath path)
    {
        BlockOverride? blockOverride = Read(path, EveryField);

        Assert.That(blockOverride, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockOverride!.Number, Is.EqualTo(1UL));
            Assert.That(blockOverride.Time, Is.EqualTo(2UL));
            Assert.That(blockOverride.GasLimit, Is.EqualTo(3UL));
            Assert.That(blockOverride.BaseFeePerGas, Is.EqualTo((UInt256)4));
            Assert.That(blockOverride.BlobBaseFee, Is.EqualTo((UInt256)5));
            Assert.That(blockOverride.FeeRecipient, Is.EqualTo(new Address("0x00000000000000000000000000000000000000aa")));
            Assert.That(blockOverride.Withdrawals, Has.Length.EqualTo(1));
            Assert.That(new EthereumJsonSerializer().Serialize(blockOverride), Is.EqualTo(EveryField));
        }
    }

    [Test]
    public void Invalid_block_override_is_rejected([Values] RpcPath path, [ValueSource(nameof(InvalidBlockOverrides))] string blockJson) =>
        Assert.That(() => Read(path, blockJson), Throws.InstanceOf<JsonException>());
}
