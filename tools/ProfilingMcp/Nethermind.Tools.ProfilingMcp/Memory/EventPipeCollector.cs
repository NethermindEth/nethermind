// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.Tracing;
using System.Globalization;
using System.Text;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;
using Nethermind.Tools.ProfilingMcp.EventPipe;

namespace Nethermind.Tools.ProfilingMcp.Memory;

/// <summary>Summary of one runtime counter over the collection window.</summary>
/// <param name="IsRate">True for counters reporting an increment per interval (e.g. allocation rate), false for gauges (e.g. heap size).</param>
public sealed record CounterSummary(string Name, string DisplayName, string Units, bool IsRate, double Min, double Average, double Max, double Last);

/// <summary>Garbage collections observed through the runtime's native GC events.</summary>
/// <param name="CountsByGeneration">Number of GCs that collected up to each generation (0, 1, 2).</param>
/// <param name="TotalPauseMs">Time managed threads were suspended for GCs.</param>
/// <param name="LastHeapBytes">Generation sizes after the last GC (gen0, gen1, gen2, LOH, POH), or null if no GC finished.</param>
public sealed record GcSummary(
    IReadOnlyDictionary<int, int> CountsByGeneration,
    IReadOnlyDictionary<string, int> CountsByReason,
    double TotalPauseMs,
    double MaxPauseMs,
    IReadOnlyDictionary<string, long>? LastHeapBytes,
    long LastPromotedBytes)
{
    internal int TotalCount()
    {
        int total = 0;
        foreach (int count in CountsByGeneration.Values)
            total = checked(total + count);
        return total;
    }

    /// <summary>Counts by generation, lowest first, such as <c>gen0 12, gen2 1</c>.</summary>
    internal string FormatByGeneration()
    {
        List<KeyValuePair<int, int>> generations = [.. CountsByGeneration];
        generations.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        StringBuilder sb = new();
        foreach ((int generation, int count) in generations)
            sb.Append(sb.Length == 0 ? "" : ", ").Append($"gen{generation} {count}");
        return sb.ToString();
    }

    /// <summary>Counts by reason, most first, such as <c>AllocSmall 12, Induced 1</c>.</summary>
    internal string FormatByReason()
    {
        List<KeyValuePair<string, int>> reasons = [.. CountsByReason];
        Sorting.SortDescending(reasons, static r => r.Value);
        StringBuilder sb = new();
        foreach ((string reason, int count) in reasons)
            sb.Append(sb.Length == 0 ? "" : ", ").Append($"{reason} {count}");
        return sb.ToString();
    }
}

/// <summary>
/// Collects runtime diagnostics from a live .NET process over EventPipe.
/// </summary>
internal static class EventPipeCollector
{
    /// <remarks>
    /// Counters come from the managed <c>System.Runtime</c> EventSource, which apps can switch off with
    /// <c>System.Diagnostics.Tracing.EventSource.IsSupported=false</c> (Nethermind does). GC events come from the runtime's
    /// native provider and are available either way.
    /// </remarks>
    public static async Task<(IReadOnlyList<CounterSummary> Counters, GcSummary Gc)> CollectCountersAsync(int pid, TimeSpan duration, int intervalSeconds, CancellationToken cancellationToken)
    {
        Dictionary<string, (string DisplayName, string Units, bool IsRate, List<double> Values)> samples = [];
        EventPipeProvider counters = new("System.Runtime", EventLevel.Informational, (long)EventKeywords.All,
            new Dictionary<string, string> { ["EventCounterIntervalSec"] = intervalSeconds.ToString(CultureInfo.InvariantCulture) });
        EventPipeProvider gcEvents = new(ClrTraceEventParser.ProviderName, EventLevel.Informational, (long)ClrTraceEventParser.Keywords.GC);

        GcTracker gc = new();

        await RunSessionAsync(pid, [counters, gcEvents], duration, source =>
        {
            gc.Subscribe(source);
            source.Dynamic.All += traceEvent =>
            {
                if (traceEvent.EventName != "EventCounters" ||
                    traceEvent.PayloadValue(0) is not IDictionary<string, object> outer ||
                    !outer.TryGetValue("Payload", out object? inner) || inner is not IDictionary<string, object> payload)
                    return;

                string name = Field(payload, "Name") ?? "?";
                bool isRate = Field(payload, "CounterType") == "Sum";
                double value = 0;
                if (payload.TryGetValue(isRate ? "Increment" : "Mean", out object? raw))
                {
                    // Another EventSource of the same name can describe the field as something else.
                    if (Numeric(raw) is not { } number)
                        return;
                    value = number;
                }

                if (!samples.TryGetValue(name, out (string DisplayName, string Units, bool IsRate, List<double> Values) series))
                {
                    series = (Field(payload, "DisplayName") ?? name, Field(payload, "DisplayUnits") ?? "", isRate, []);
                    samples[name] = series;
                }
                series.Values.Add(value);
            };
        }, cancellationToken);

        List<CounterSummary> summaries = [];
        foreach ((string name, (string displayName, string units, bool isRate, List<double> values)) in samples)
        {
            if (values.Count == 0)
                continue;

            double min = values[0];
            double max = values[0];
            double sum = 0;
            foreach (double value in values)
            {
                // As Enumerable.Min and Max do: a NaN sample makes the minimum NaN, and the maximum skips NaNs.
                if (value < min || double.IsNaN(value))
                    min = value;
                if (value > max || double.IsNaN(max))
                    max = value;
                sum += value;
            }

            summaries.Add(new CounterSummary(name, displayName, units, isRate, min, sum / values.Count, max, values[^1]));
        }

        summaries.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return (summaries, gc.ToSummary());
    }

    /// <summary>The value of a counter's <c>Mean</c> or <c>Increment</c> field, or null when it is not a number.</summary>
    internal static double? Numeric(object? raw) =>
        raw is IConvertible value && value.GetTypeCode() is >= TypeCode.SByte and <= TypeCode.Decimal ? value.ToDouble(CultureInfo.InvariantCulture) : null;

    private static string? Field(IDictionary<string, object> payload, string name) =>
        payload.TryGetValue(name, out object? value) ? value?.ToString() : null;

    private static async Task RunSessionAsync(int pid, IReadOnlyList<EventPipeProvider> providers, TimeSpan duration, Action<EventPipeEventSource> subscribe, CancellationToken cancellationToken)
    {
        DiagnosticsClient client = new(pid);
        using EventPipeSession session = await client.StartEventPipeSessionAsync(providers, false, token: cancellationToken);
        using EventPipeEventSource source = new(session.EventStream);
        subscribe(source);

        Task processing = Task.Run(source.Process, CancellationToken.None);
        try
        {
            await Task.Delay(duration, cancellationToken);
        }
        finally
        {
            using CancellationTokenSource stopping = new(CpuSampler.StopTimeout);
            try
            {
                await session.StopAsync(stopping.Token);
                await processing.WaitAsync(stopping.Token);
            }
            catch (Exception e)
            {
                // As in CpuSampler.RecordAsync: disposing the session closes its stream, which ends the reading.
                session.Dispose();
                await processing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (e is OperationCanceledException && stopping.IsCancellationRequested)
                    throw new TimeoutException($"Process {pid} did not finish its EventPipe session within {CpuSampler.StopTimeout.TotalSeconds:N0} s of being asked to stop; it may have stopped responding.", e);
                throw;
            }
        }
    }
}
