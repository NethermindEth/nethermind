// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Int256;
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
}
