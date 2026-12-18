// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Compose;

/// <summary>compose.v1's presence rules: an absent required scalar is an error, never zero, and a hash or address has its exact length.</summary>
internal static class Wire
{
    /// <summary>The cap on one message, on encode and on decode.</summary>
    public const int MaxMessageBytes = 16 * 1024 * 1024;

    public static T Required<T>(bool present, T value, string field) => present ? value : throw Malformed($"{field} is absent");

    public static Hash256 Hash(ByteString bytes, string field) =>
        bytes.Length == Hash256.Size ? new Hash256(bytes.Span) : throw Malformed($"{field} has {bytes.Length} bytes, not {Hash256.Size}");

    public static Core.Address Address(ByteString bytes, string field) =>
        bytes.Length == Core.Address.Size ? new Core.Address(bytes.ToByteArray()) : throw Malformed($"{field} has {bytes.Length} bytes, not {Core.Address.Size}");

    /// <summary>The bytes that name a process: a sequencer's in its welcome, a composer's as the first of its secret's keccak256.</summary>
    public const int InstanceSize = 16;

    /// <summary>The composer process whose secret, 32 random bytes only that process holds, is <paramref name="secret"/>.</summary>
    public static UInt128 ComposerInstance(ByteString secret, string field = "secret") =>
        secret.Length == Hash256.Size
            ? BinaryPrimitives.ReadUInt128BigEndian(Keccak.Compute(secret.Span).Bytes)
            : throw Malformed($"{field} has {secret.Length} bytes, not {Hash256.Size}");

    public static string Describe(UInt128 instance) => $"0x{instance:x32}";

    public static RpcException Malformed(string detail) => new(new Status(StatusCode.InvalidArgument, detail));
}
