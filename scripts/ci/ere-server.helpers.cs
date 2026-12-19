// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// The protobuf messages of ere-server's Execute, as much of them as run-ere-server.cs reads and writes
static class EreServer
{
    private const int OpenVMPublicValuesLength = 256;

    // ExecuteRequest { bytes input_stdin = 1; }
    internal static byte[] ExecuteRequest(ReadOnlySpan<byte> input)
    {
        Span<byte> header = stackalloc byte[11];
        header[0] = 0x0a;
        var length = 1;
        for (var value = (ulong)input.Length; ; value >>= 7)
        {
            if (value < 0x80)
            {
                header[length++] = (byte)value;
                break;
            }
            header[length++] = (byte)(value | 0x80);
        }

        var request = new byte[length + input.Length];
        header[..length].CopyTo(request);
        input.CopyTo(request.AsSpan(length));
        return request;
    }

    // ExecuteResponse { oneof result { ExecuteOk ok = 1 { bytes public_values = 1; ... }; string err = 2; } }, null
    // for any other response. Protobuf keeps the last member of a oneof, and merges the fields of a repeated ok.
    internal static byte[]? PublicValues(byte[] response)
    {
        var ok = false;
        byte[]? values = null;
        foreach (var (number, payload) in Delimited(response) ?? [])
        {
            if (number == 2)
            {
                (ok, values) = (false, null);
            }
            else if (number == 1)
            {
                if (Delimited(payload) is not { } fields)
                    return null;
                (ok, values) = (true, fields.LastOrDefault(field => field.Number == 1).Payload ?? values);
            }
        }

        return ok ? values : null;
    }

    // OpenVM publishes 32 bytes, the digest, in public values of a fixed size
    internal static byte[] OpenVMPublicValues(byte[] digest)
    {
        var values = new byte[OpenVMPublicValuesLength];
        digest.CopyTo(values, 0);
        return values;
    }

    // The length-delimited fields of a message in order, null if the message is malformed
    private static List<(ulong Number, byte[] Payload)>? Delimited(byte[] message)
    {
        var fields = new List<(ulong Number, byte[] Payload)>();
        var at = 0;
        while (at < message.Length)
        {
            if (Varint(message, ref at) is not { } key)
                return null;

            switch (key & 7)
            {
                case 0:
                    if (Varint(message, ref at) is null)
                        return null;
                    break;
                case 1:
                    at += 8;
                    break;
                case 2:
                    if (Varint(message, ref at) is not { } size || size > (ulong)(message.Length - at))
                        return null;
                    fields.Add((key >> 3, message[at..(at + (int)size)]));
                    at += (int)size;
                    break;
                case 5:
                    at += 4;
                    break;
                default:
                    return null;
            }
        }

        return at == message.Length ? fields : null;
    }

    private static ulong? Varint(byte[] message, ref int at)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64 && at < message.Length; shift += 7)
        {
            var b = message[at++];
            value |= (ulong)(b & 0x7f) << shift;
            if (b < 0x80)
                return value;
        }

        return null;
    }
}
