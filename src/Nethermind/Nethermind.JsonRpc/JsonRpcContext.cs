// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Extensions.Primitives;
using Nethermind.JsonRpc.Modules;

namespace Nethermind.JsonRpc
{
    public class JsonRpcContext
    {
        /// <summary>The context of the request whose RPC method is executing synchronously on this thread, if any.</summary>
        /// <remarks>
        /// Thread-static rather than async-local because publishing an async-local value allocates on every request.
        /// Only valid before the method's first await; after that it may be <see langword="null"/> or belong to another
        /// request, so it is no authentication signal there. Use <see cref="IContextAwareRpcModule.Context"/> instead.
        /// </remarks>
        [field: ThreadStatic]
        public static JsonRpcContext? Current { get; internal set; }

        public static JsonRpcContext Http(JsonRpcUrl url) => new(RpcEndpoint.Http, url: url);
        public static JsonRpcContext WebSocket(JsonRpcUrl url) => new(RpcEndpoint.Ws, url: url);

        public JsonRpcContext(RpcEndpoint rpcEndpoint, IJsonRpcDuplexClient? duplexClient = null, JsonRpcUrl? url = null)
        {
            RpcEndpoint = rpcEndpoint;
            DuplexClient = duplexClient;
            Url = url;
            IsAuthenticated = Url?.IsAuthenticated == true || RpcEndpoint == RpcEndpoint.IPC;
        }

        public RpcEndpoint RpcEndpoint { get; }
        public IJsonRpcDuplexClient? DuplexClient { get; }
        public JsonRpcUrl? Url { get; }
        public bool IsAuthenticated { get; }

        /// <summary>The transport cancellation signal for modules that cooperate with request cancellation.</summary>
        public CancellationToken RequestAborted { get; init; }

        /// <summary>Optional per-batch execution and envelope budgets imposed by the transport.</summary>
        public JsonRpcBatchLimits? BatchLimits { get; init; }

        /// <summary>Uses strict JSON-RPC 2.0 notification classification and invalid-envelope errors.</summary>
        public bool StrictEnvelope { get; init; }

        /// <summary>Address of the remote caller, or <see langword="null"/> when the transport has none (IPC).</summary>
        public IPAddress? RemoteAddress { get; init; }

        /// <summary>Identifies the client for per-client limits by its remote address, or <see langword="null"/> when there is none (IPC).</summary>
        /// <remarks>
        /// Keyed by address rather than connection, so opening more WebSocket connections does not lift a limit.
        /// IPv4 addresses are keyed in their IPv4-mapped IPv6 form, so both forms of one address are one client.
        /// IPv6 addresses are grouped by /64, since one host usually controls a whole /64 and could otherwise rotate addresses to dodge a limit.
        /// </remarks>
        public UInt128? ClientKey => RemoteAddress is { } address ? GetAddressKey(address) : null;

        [SkipLocalsInit]
        private static UInt128 GetAddressKey(IPAddress address)
        {
            Span<byte> bytes = stackalloc byte[16];
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                bytes[..10].Clear();
                bytes[10] = 0xFF;
                bytes[11] = 0xFF;
                address.TryWriteBytes(bytes[12..], out _);
            }
            else
            {
                address.TryWriteBytes(bytes, out _);
                if (!address.IsIPv4MappedToIPv6) bytes[8..].Clear();
            }

            return BinaryPrimitives.ReadUInt128BigEndian(bytes);
        }

        /// <summary>Raw <c>X-Forwarded-For</c> header values of the request, empty when absent.</summary>
        /// <remarks>
        /// Set by the client or any proxy on the way, so it is only fit for logging, never for trust decisions.
        /// Kept as <see cref="StringValues"/> so capturing it never builds a string; it is joined only when a debug line is formatted.
        /// </remarks>
        public StringValues ForwardedFor { get; init; }
    }
}
