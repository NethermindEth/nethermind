#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false
#:include ere-server.helpers.cs

var count = 0;

foreach (var (length, header) in new[] { (0, "0a00"), (127, "0a7f"), (128, "0a8001"), (7703944, "0a889bd603") })
{
    var input = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
    var request = EreServer.ExecuteRequest(input);
    Assert(Convert.ToHexStringLower(request.AsSpan(0, header.Length / 2)) == header, $"request header for {length} bytes");
    Assert(request.AsSpan(header.Length / 2).SequenceEqual(input), $"request payload for {length} bytes");
    Pass($"request of {length} bytes");
}

// ere-server's response for block 25526356: ok { public_values (256 bytes), field 2 (varint) }
var digest = Convert.FromHexString("941ae43ceb9c3dc1a447e3ab5534fdb7e0cc6f8544bc2bb543c4797ee91fab3f");
var values = EreServer.OpenVMPublicValues(digest);
var real = Response(values, Convert.FromHexString("10b5bdc2ad01"));
var error = Convert.FromHexString("12056572726f72");
Assert(Convert.ToHexStringLower(real.AsSpan(0, 6)) == "0a89020a8002", "the response layout of ere-server");
foreach (var (name, response, expected) in new (string, byte[], byte[]?)[]
{
    ("response", real, values),
    ("fields of every wire type", Response(values, Convert.FromHexString("10011900000000000000002d00000000")), values),
    ("an error", error, null),
    ("ok, then an error", [.. real, .. error], null),
    ("an error, then ok", [.. error, .. real], values),
    ("ok merged with a later ok", [.. real, .. Delimited(1, Convert.FromHexString("1001"))], values),
    ("public values split over two oks", [.. Delimited(1, Delimited(1, values)[..131]), .. Delimited(1, Delimited(1, values)[131..])], null),
    ("a response cut short", real[..200], null),
    ("a field longer than the message", Convert.FromHexString("0a05aabb"), null),
    ("an unfinished varint", Convert.FromHexString("0a89"), null),
    ("public values of a varint", Convert.FromHexString("0a020801"), null)
})
{
    var actual = EreServer.PublicValues(response);
    Assert(expected is null ? actual is null : actual is not null && actual.AsSpan().SequenceEqual(expected), name);
    Pass(name);
}

Assert(values.Length == 256 && values.AsSpan(0, 32).SequenceEqual(digest) && values.AsSpan(32).IndexOfAnyExcept((byte)0) < 0, "public values");
Pass("OpenVM public values");
Console.WriteLine($"Passed {count} tests.");

static byte[] Response(byte[] publicValues, byte[] rest) => Delimited(1, [.. Delimited(1, publicValues), .. rest]);

static byte[] Delimited(int number, byte[] value)
{
    var header = EreServer.ExecuteRequest(value);
    header[0] = (byte)(number << 3 | 2);
    return header;
}

void Pass(string name)
{
    Console.WriteLine($"PASS: {name}");
    count++;
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
