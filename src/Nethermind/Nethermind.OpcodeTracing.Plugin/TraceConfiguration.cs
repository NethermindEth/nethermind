// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Extensions;
using Nethermind.Logging;

namespace Nethermind.OpcodeTracing.Plugin;

/// <summary>
/// Validated configuration for an opcode tracing operation.
/// </summary>
public sealed record TraceConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TraceConfiguration"/> class.
    /// </summary>
    /// <param name="enabled">Whether the plugin is enabled.</param>
    /// <param name="outputDirectory">The output directory path.</param>
    /// <param name="startBlock">The start block number (nullable).</param>
    /// <param name="endBlock">The end block number (nullable).</param>
    /// <param name="recentBlocks">The number of recent blocks to trace (nullable).</param>
    /// <param name="mode">The tracing mode.</param>
    /// <param name="maxDegreeOfParallelism">The maximum degree of parallelism.</param>
    public TraceConfiguration(
        bool enabled,
        string outputDirectory,
        ulong? startBlock,
        ulong? endBlock,
        ulong? recentBlocks,
        TracingMode mode,
        int maxDegreeOfParallelism)
    {
        Enabled = enabled;
        OutputDirectory = outputDirectory ?? throw new ArgumentNullException(nameof(outputDirectory));
        StartBlock = startBlock;
        EndBlock = endBlock;
        RecentBlocks = recentBlocks;
        Mode = mode;
        MaxDegreeOfParallelism = maxDegreeOfParallelism;
    }

    /// <summary>
    /// Gets a value indicating whether the plugin is enabled.
    /// </summary>
    public bool Enabled { get; }

    /// <summary>
    /// Gets the output directory path.
    /// </summary>
    public string OutputDirectory { get; }

    /// <summary>
    /// Gets the start block number (nullable).
    /// </summary>
    public ulong? StartBlock { get; }

    /// <summary>
    /// Gets the end block number (nullable).
    /// </summary>
    public ulong? EndBlock { get; }

    /// <summary>
    /// Gets the number of recent blocks to trace (nullable).
    /// </summary>
    public ulong? RecentBlocks { get; }

    /// <summary>
    /// Gets the tracing mode.
    /// </summary>
    public TracingMode Mode { get; }

    /// <summary>
    /// Gets the maximum degree of parallelism.
    /// </summary>
    public int MaxDegreeOfParallelism { get; }

    /// <summary>
    /// Gets the effective start block after resolving configuration.
    /// </summary>
    public ulong EffectiveStartBlock { get; init; }

    /// <summary>
    /// Gets the effective end block after resolving configuration.
    /// </summary>
    public ulong EffectiveEndBlock { get; init; }

    /// <summary>
    /// Gets the list of warnings generated during configuration resolution.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>
    /// Creates a trace configuration from the plugin configuration.
    /// </summary>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="currentChainTip">The current chain tip block number.</param>
    /// <param name="dataDirectory">The data directory a relative output directory is resolved against.</param>
    /// <returns>A validated trace configuration.</returns>
    /// <exception cref="InvalidOperationException">Thrown when configuration is invalid.</exception>
    public static TraceConfiguration FromConfig(IOpcodeTracingConfig config, ulong currentChainTip, string? dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(config);

        TracingMode mode = Enum.TryParse<TracingMode>(config.Mode, true, out TracingMode parsedMode)
            ? parsedMode
            : TracingMode.RealTime;

        TraceConfiguration traceConfig = new(
            config.Enabled,
            config.OutputDirectory.GetApplicationResourcePath(dataDirectory),
            config.StartBlock,
            config.EndBlock,
            config.RecentBlocks,
            mode,
            config.MaxDegreeOfParallelism);

        // Resolve effective block range
        ulong effectiveStart;
        ulong effectiveEnd;
        List<string> warnings = [];

        // Check for conflicting parameters
        if (config.StartBlock.HasValue && config.EndBlock.HasValue && config.RecentBlocks.HasValue)
        {
            warnings.Add("Both explicit range (StartBlock/EndBlock) and RecentBlocks specified. Using explicit range, ignoring RecentBlocks.");
            effectiveStart = config.StartBlock.Value;
            effectiveEnd = config.EndBlock.Value;
        }
        else if (config.StartBlock.HasValue && config.EndBlock.HasValue)
        {
            // Explicit range
            effectiveStart = config.StartBlock.Value;
            effectiveEnd = config.EndBlock.Value;
        }
        else if (config.RecentBlocks.HasValue)
        {
            // For RealTime mode: trace NEXT N blocks from current tip (future blocks)
            // For Retrospective/RetrospectiveExecution mode: trace LAST N blocks (historical blocks)
            if (mode == TracingMode.RealTime)
            {
                // RealTime: next N blocks starting from current chain tip + 1
                effectiveStart = currentChainTip + 1;
                effectiveEnd = currentChainTip + config.RecentBlocks.Value;
            }
            else
            {
                // Retrospective and RetrospectiveExecution: recent N blocks from chain tip
                effectiveEnd = currentChainTip;
                effectiveStart = currentChainTip.SaturatingSub(config.RecentBlocks.Value - 1);

                if (effectiveStart == 0 && config.RecentBlocks.Value > currentChainTip + 1)
                {
                    warnings.Add($"Requested {config.RecentBlocks.Value} blocks but only {currentChainTip + 1} available. Tracing all available blocks.");
                }
            }
        }
        else if (config.StartBlock.HasValue)
        {
            // Start block only, use current chain tip as end
            effectiveStart = config.StartBlock.Value;
            effectiveEnd = currentChainTip;
            warnings.Add($"Only StartBlock specified, using current chain tip ({currentChainTip}) as EndBlock.");
        }
        else if (config.EndBlock.HasValue)
        {
            // End block only, use 0 as start
            effectiveStart = 0;
            effectiveEnd = config.EndBlock.Value;
            warnings.Add("Only EndBlock specified, using 0 as StartBlock.");
        }
        else
        {
            throw new InvalidOperationException("No block range specified. Provide StartBlock/EndBlock or RecentBlocks parameter.");
        }

        return traceConfig with
        {
            EffectiveStartBlock = effectiveStart,
            EffectiveEndBlock = effectiveEnd,
            Warnings = warnings
        };
    }
}
