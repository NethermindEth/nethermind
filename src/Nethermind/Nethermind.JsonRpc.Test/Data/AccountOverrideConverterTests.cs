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
using Nethermind.Serialization.Json;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Data;

public class AccountOverrideConverterTests
{
    private static readonly Dictionary<Type, object> SampleValues = new()
    {
        [typeof(ulong?)] = 7UL,
        [typeof(UInt256?)] = (UInt256)9,
        [typeof(byte[])] = new byte[] { 0x60, 0x00 },
        [typeof(Address)] = TestItem.AddressA,
        [typeof(Dictionary<UInt256, Hash256>)] = new Dictionary<UInt256, Hash256> { [1] = TestItem.KeccakA },
    };

    private static IEnumerable<PropertyInfo> SerializedProperties() =>
        typeof(AccountOverride).GetProperties().Where(static p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() is null);

    /// <remarks>The converter lists the fields by hand, so a property it misses would be rejected on read and dropped on write.</remarks>
    [TestCaseSource(nameof(SerializedProperties))]
    public void Converter_round_trips_every_property(PropertyInfo property)
    {
        Assert.That(SampleValues.TryGetValue(property.PropertyType, out object? sample), $"No sample value for {property.PropertyType}");
        AccountOverride original = new();
        property.SetValue(original, sample);
        EthereumJsonSerializer serializer = new();

        string json = serializer.Serialize(original);
        AccountOverride? roundTripped = serializer.Deserialize<AccountOverride>(json);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Does.Contain($"\"{JsonNamingPolicy.CamelCase.ConvertName(property.Name)}\""));
            Assert.That(property.GetValue(roundTripped), Is.EqualTo(sample));
        }
    }

    public enum RpcPath { AccountOverride, StateOverrideParameter, SimulateBlock, TraceOptions }

    private const string Account = "0x00000000000000000000000000000000000000aa";

    private const string EveryField =
        """{"nonce":"0x1","balance":"0x2","code":"0x6000","movePrecompileToAddress":"0x0000000000000000000000000000000000000001","state":{"0x1":"0x1111111111111111111111111111111111111111111111111111111111111111"},"stateDiff":{"0x2":"0x2222222222222222222222222222222222222222222222222222222222222222"}}""";

    private static IEnumerable<string> InvalidAccountOverrides() =>
    [
        """{"balance":"0x1","storage":{}}""",
        """{"balance":"0x1","Balance":"0x2"}""",
        """{"state":{"0x1":null}}""",
        """{"stateDiff":{"0x1":null}}""",
        """[]""",
    ];

    /// <remarks>Every request shape that carries a state override reads it with the RPC options.</remarks>
    private static AccountOverride? Read(RpcPath path, string accountJson) => path switch
    {
        RpcPath.AccountOverride => new EthereumJsonSerializer().Deserialize<AccountOverride>(accountJson),
        RpcPath.StateOverrideParameter => JsonSerializer.Deserialize<Dictionary<Address, AccountOverride>>(
            $$"""{"{{Account}}":{{accountJson}}}""", EthereumJsonSerializer.JsonRpcRequestOptions)![new Address(Account)],
        RpcPath.SimulateBlock => JsonSerializer.Deserialize<BlockStateCall<TransactionForRpc>>(
            $$$"""{"stateOverrides":{"{{{Account}}}":{{{accountJson}}}}}""", EthereumJsonSerializer.JsonRpcRequestOptions)!.StateOverrides![new Address(Account)],
        RpcPath.TraceOptions => JsonSerializer.Deserialize<GethTraceOptions>(
            $$$"""{"stateOverrides":{"{{{Account}}}":{{{accountJson}}}}}""", TraceOptionsSerializerOptions())!.StateOverrides![new Address(Account)],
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
    public void Account_override_with_every_field_round_trips([Values] RpcPath path)
    {
        AccountOverride? accountOverride = Read(path, EveryField);

        Assert.That(accountOverride, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(accountOverride!.Nonce, Is.EqualTo(1UL));
            Assert.That(accountOverride.Balance, Is.EqualTo((UInt256)2));
            Assert.That(accountOverride.Code, Is.EqualTo(new byte[] { 0x60, 0x00 }));
            Assert.That(accountOverride.MovePrecompileToAddress, Is.EqualTo(new Address("0x0000000000000000000000000000000000000001")));
            Assert.That(accountOverride.State, Is.EqualTo(new Dictionary<UInt256, Hash256> { [1] = new("0x1111111111111111111111111111111111111111111111111111111111111111") }));
            Assert.That(accountOverride.StateDiff, Is.EqualTo(new Dictionary<UInt256, Hash256> { [2] = new("0x2222222222222222222222222222222222222222222222222222222222222222") }));
            Assert.That(new EthereumJsonSerializer().Serialize(accountOverride), Is.EqualTo(EveryField));
        }
    }

    [Test]
    public void Invalid_account_override_is_rejected([Values] RpcPath path, [ValueSource(nameof(InvalidAccountOverrides))] string accountJson) =>
        Assert.That(() => Read(path, accountJson), Throws.InstanceOf<JsonException>());
}
