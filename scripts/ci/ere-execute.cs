#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false

// Usage: ere-execute.cs <server URL> <input> <expected public values, hex>
// Executes <input> as the guest's stdin on a running ere-server and checks the public values it returns.
// ere-server speaks Twirp: ExecuteRequest { bytes input_stdin = 1; } and ExecuteResponse { oneof result
// { ExecuteOk ok = 1; string err = 2; } } with ExecuteOk { bytes public_values = 1; uint64 duration_nanos = 2; }.

if (args.Length != 3)
{
    Console.Error.WriteLine("Usage: ere-execute.cs <server URL> <input> <expected public values, hex>");
    return 2;
}

var input = File.ReadAllBytes(args[1]);
var request = new MemoryStream();
request.WriteByte(0x0A);
WriteVarint(request, (ulong)input.Length);
request.Write(input);

using var client = new HttpClient { Timeout = TimeSpan.FromHours(1) };
using var content = new ByteArrayContent(request.ToArray());
content.Headers.ContentType = new("application/protobuf");
using var response = await client.PostAsync($"{args[0].TrimEnd('/')}/twirp/api.ZkvmService/Execute", content);
var body = await response.Content.ReadAsByteArrayAsync();
if (!response.IsSuccessStatusCode)
{
    Console.Error.WriteLine($"::error::{args[1]}: HTTP {(int)response.StatusCode}: {System.Text.Encoding.UTF8.GetString(body)}");
    return 1;
}

var (field, value) = ReadField(body, 0, out _);
if (field == 2)
{
    Console.Error.WriteLine($"::error::{args[1]}: {System.Text.Encoding.UTF8.GetString(value)}");
    return 1;
}

var publicValues = Array.Empty<byte>();
ulong nanos = 0;
for (var offset = 0; field == 1 && offset < value.Length;)
{
    var (inner, payload) = ReadField(value, offset, out offset);
    if (inner == 1)
        publicValues = payload;
    else if (inner == 2)
        nanos = ReadVarint(payload, 0, out _);
}

var got = Convert.ToHexStringLower(publicValues);
Console.WriteLine($"{Path.GetFileName(args[1])} public_values={got} executed in {nanos / 1e9:F1} s");
if (field != 1 || got != args[2].ToLowerInvariant())
{
    Console.Error.WriteLine($"::error::{args[1]}: expected public values {args[2]}");
    return 1;
}

return 0;

static void WriteVarint(Stream stream, ulong value)
{
    for (; value >= 0x80; value >>= 7)
        stream.WriteByte((byte)(value | 0x80));
    stream.WriteByte((byte)value);
}

static ulong ReadVarint(byte[] data, int offset, out int next)
{
    ulong value = 0;
    for (var shift = 0; ; shift += 7)
    {
        var b = data[offset++];
        value |= (ulong)(b & 0x7F) << shift;
        if (b < 0x80)
        {
            next = offset;
            return value;
        }
    }
}

// A field of a message: its number and, for a length-delimited field, its bytes; a varint comes back encoded.
static (int Field, byte[] Value) ReadField(byte[] data, int offset, out int next)
{
    var key = ReadVarint(data, offset, out offset);
    var field = (int)(key >> 3);
    switch (key & 7)
    {
        case 0:
            var start = offset;
            ReadVarint(data, offset, out next);
            return (field, data[start..next]);
        case 2:
            var length = (int)ReadVarint(data, offset, out offset);
            next = offset + length;
            return (field, data[offset..next]);
        default:
            throw new InvalidDataException($"unexpected wire type {key & 7} for field {field}");
    }
}
