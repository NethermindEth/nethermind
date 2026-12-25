// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.JsonRpc;

/// <summary>Transport an <see cref="RpcReport"/> call arrived on, kept apart in the JSON RPC report and metrics.</summary>
public enum RpcTransport : byte
{
    /// <summary>JSON-RPC over HTTP, WebSockets or IPC.</summary>
    JsonRpc,

    /// <summary>Binary SSZ-REST Engine API.</summary>
    SszRest
}

public static class RpcTransportExtensions
{
    /// <summary>Value of the <c>transport</c> label of <see cref="Metrics.JsonRpcCallDurationMicros"/>.</summary>
    public static string ToLabel(this RpcTransport transport) => transport switch
    {
        RpcTransport.SszRest => "ssz_rest",
        _ => "json_rpc"
    };
}
