// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Nethermind.Core.Exceptions;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using NUnit.Framework;

namespace Nethermind.Core.Test.Json;

[TestFixture]
public class StorageIndexConverterTests
{
    [TestCase("\"0x0100000000000000000000000000000000000000000000000000000000000000\"", "0100000000000000000000000000000000000000000000000000000000000000")]
    [TestCase("\"0x0000000000000000000000000000000000000000000000000000000000000001\"", "1")]
    [TestCase("\"0x2\"", "2")]
    [TestCase("\"0x\"", "0")]
    [TestCase("\"0\\u0078\"", "0")]
    [TestCase("\"0x0\"", "0")]
    [TestCase("\"0xff\"", "ff")]
    [TestCase("\"0xabc\"", "abc")]
    [TestCase("\"0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff\"", "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")]
    public void Accepts_data_key(string json, string expectedHex)
    {
        StorageIndex result = JsonSerializer.Deserialize<StorageIndex>(json);
        Assert.That(result.Value, Is.EqualTo(UInt256.Parse(expectedHex, NumberStyles.HexNumber)));
    }

    [Test]
    public void Rejects_key_longer_than_32_bytes() =>
        Assert.That(
            () => JsonSerializer.Deserialize<StorageIndex>("\"0x" + new string('f', 65) + "\""),
            Throws.TypeOf<SafePublicMessageFormatException>()
                .With.Message.EqualTo("storage key too long (want at most 32 bytes): \"0x" + new string('f', 65) + "\""));

    [Test]
    public void Rejects_oversized_key_without_repeating_all_of_it() =>
        Assert.That(
            () => JsonSerializer.Deserialize<StorageIndex>("\"0x" + new string('f', 10_000) + "\""),
            Throws.TypeOf<SafePublicMessageFormatException>()
                .With.Message.EqualTo("storage key too long (want at most 32 bytes): \"0x" + new string('f', 130) + "...\""));

    [Test]
    public void Rejects_non_hex_key_keeping_the_cause() =>
        Assert.That(
            () => JsonSerializer.Deserialize<StorageIndex>("\"0x1zz\""),
            Throws.TypeOf<SafePublicMessageFormatException>()
                .With.Message.EqualTo("invalid hex in storage key: \"0x1zz\"")
                .And.InnerException.InstanceOf<FormatException>());

    [Test]
    public void Rejects_non_prefixed_key() =>
        Assert.That(() => JsonSerializer.Deserialize<StorageIndex>("\"10\""), Throws.InstanceOf<JsonException>());

    [Test]
    public void Rejects_long_non_prefixed_key() =>
        Assert.That(
            () => JsonSerializer.Deserialize<StorageIndex>("\"" + new string('1', 66) + "\""),
            Throws.InstanceOf<JsonException>());

    [Test]
    public void Rejects_non_string() =>
        Assert.That(() => JsonSerializer.Deserialize<StorageIndex>("2"), Throws.InstanceOf<JsonException>());

    [Test]
    public void Converts_to_underlying_uint256()
    {
        StorageIndex index = new(new UInt256(42));
        UInt256 value = index;
        Assert.That(value, Is.EqualTo(new UInt256(42)));
    }

    [Test]
    public void Storage_keys_keep_request_order_and_duplicates()
    {
        StorageKeys keys = JsonSerializer.Deserialize<StorageKeys>("[\"0x2\",\"0x1\",\"0x1\",\"0x0000000000000000000000000000000000000000000000000000000000000001\"]")!;
        Assert.That(keys.ToArray(), Is.EqualTo(new UInt256[] { 2, 1, 1, 1 }));
    }

    [Test]
    public void Storage_keys_read_empty_hex_as_zero([Values("0x", "0\\u0078")] string key) =>
        Assert.That(JsonSerializer.Deserialize<StorageKeys>($"[\"{key}\"]")!.ToArray(), Is.EqualTo(new[] { UInt256.Zero }));

    [Test]
    public void Storage_keys_honor_reader_options_in_a_stringified_array()
    {
        JsonSerializerOptions options = new() { AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip };
        string json = JsonSerializer.Serialize("""[/*key*/"0x2",]""");
        Assert.That(JsonSerializer.Deserialize<StorageKeys>(json, options)!.ToArray(), Is.EqualTo(new UInt256[] { 2 }));
    }

    [Test]
    public void Storage_keys_read_an_array_written_as_a_string_once()
    {
        string array = JsonSerializer.Serialize("[\"0x2\",\"0x1\"]");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonSerializer.Deserialize<StorageKeys>(array)!.ToArray(), Is.EqualTo(new UInt256[] { 2, 1 }));
            Assert.That(() => JsonSerializer.Deserialize<StorageKeys>(JsonSerializer.Serialize(array)), Throws.InstanceOf<JsonException>(),
                "a string that holds a string is not read again");
        }
    }
}
