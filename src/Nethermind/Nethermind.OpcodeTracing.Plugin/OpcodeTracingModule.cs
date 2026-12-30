// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Api.Steps;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Evm.Tracing;
using Nethermind.OpcodeTracing.Plugin.Tracing;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.OpcodeTracing.Plugin;

/// <summary>
/// Autofac module for registering opcode tracing services. The configured tracing mode decides the wiring:
/// RealTime attaches a live block tracer to the main processor, while the Retrospective modes analyse
/// historical blocks via <see cref="StartOpcodeRetrospectiveTracing"/>.
/// </summary>
public class OpcodeTracingModule(IOpcodeTracingConfig config) : Module
{
    /// <summary>
    /// Loads services into the dependency injection container.
    /// </summary>
    /// <param name="builder">The container builder.</param>
    protected override void Load(ContainerBuilder builder)
    {
        builder
            .AddSingleton(config)
            .AddSingleton<OpcodeTraceRecorder>();

        TracingMode mode = Enum.TryParse(config.Mode, ignoreCase: true, out TracingMode parsed)
            ? parsed
            : TracingMode.RealTime;

        if (mode == TracingMode.RealTime)
        {
            builder
                .AddSingleton<IMainProcessingModule, OpcodeRealTimeModule>()
                // Attached here rather than injected into the recorder, because with fast sync the selector depends on
                // the main block processor, which depends on the recorder.
                .Intercept<ISyncModeSelector>(static (syncModeSelector, ctx) =>
                    ctx.Resolve<OpcodeTraceRecorder>().TrackSyncMode(syncModeSelector));
        }
        else
        {
            builder.AddStep(typeof(StartOpcodeRetrospectiveTracing));
        }
    }

    /// <summary>
    /// Contributes the live opcode block tracer to the main block processor. Only loaded for RealTime mode.
    /// </summary>
    private class OpcodeRealTimeModule : Module, IMainProcessingModule
    {
        protected override void Load(ContainerBuilder builder) =>
            builder
                .AddSingleton<IBlockTracer>(ctx =>
                {
                    OpcodeTraceRecorder recorder = ctx.Resolve<OpcodeTraceRecorder>();
                    // PrepareAsync has no real await; resolve synchronously. An invalid config throws here and
                    // aborts startup by design rather than silently running with tracing off.
                    recorder.PrepareAsync().GetAwaiter().GetResult();
                    return recorder.AttachRealTime();
                });
    }
}
