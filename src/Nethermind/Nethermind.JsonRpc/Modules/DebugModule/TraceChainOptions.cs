// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Blockchain.Tracing.GethStyle;

namespace Nethermind.JsonRpc.Modules.DebugModule;

// Geth TraceConfig, not TraceCallConfig: unknown call-only fields must not even be deserialized.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
internal sealed class TraceChainOptions
{
    private bool _enableMemory;
    private bool _disableStack;
    private bool _disableStorage;
    private bool _enableReturnData;
    private long _limit;

    public bool? EnableMemory { get => _enableMemory; init { if (value is { } v) _enableMemory = v; } }
    public bool? DisableStack { get => _disableStack; init { if (value is { } v) _disableStack = v; } }
    public bool? DisableStorage { get => _disableStorage; init { if (value is { } v) _disableStorage = v; } }
    public bool? EnableReturnData { get => _enableReturnData; init { if (value is { } v) _enableReturnData = v; } }
    [JsonConverter(typeof(GethTraceOptions.LimitConverter))]
    public long? Limit { get => _limit; init { if (value is { } v) _limit = v; } }
    public string? Tracer { get; init; }
    public string? Timeout { get; init; }
    [JsonConverter(typeof(GethTraceOptions.TracerConfigConverter))]
    public JsonElement? TracerConfig { get; init; }

    internal TimeProvider? DeadlineClock { get; set; }

    internal TimeSpan ParseTimeout() => Timeout is null ? TimeSpan.FromSeconds(5) : CustomTimeDurationConverter.ParseGo(Timeout);

    internal GethTraceOptions ToTraceOptions() => new()
    {
        EnableMemory = _enableMemory,
        DisableStack = _disableStack,
        DisableStorage = _disableStorage,
        EnableReturnData = _enableReturnData,
        Limit = _limit,
        Tracer = Tracer!,
        TracerConfig = TracerConfig
    };
}
