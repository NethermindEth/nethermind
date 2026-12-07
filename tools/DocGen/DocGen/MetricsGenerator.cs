// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Nethermind.Api.Monitoring;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Extensions;
using Nethermind.Core.Metric;
using Nethermind.Monitoring.Metrics;
using Spectre.Console;

namespace Nethermind.DocGen;

internal static class MetricsGenerator
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    // The exporter's own naming and static labels, so the docs cannot drift from what Prometheus scrapes
    private static readonly Func<MemberInfo, string> _buildGaugeName = typeof(MetricsController)
        .GetMethod("BuildGaugeName", PrivateStatic, [typeof(MemberInfo)])?
        .CreateDelegate<Func<MemberInfo, string>>()
        ?? throw new MissingMethodException(nameof(MetricsController), "BuildGaugeName(MemberInfo)");

    private static readonly Func<string, string> _buildKeyGaugeName = typeof(MetricsController)
        .GetMethod("BuildGaugeName", PrivateStatic, [typeof(string)])?
        .CreateDelegate<Func<string, string>>()
        ?? throw new MissingMethodException(nameof(MetricsController), "BuildGaugeName(string)");

    internal enum MetricKind { Gauge, Histogram, Summary }

    internal sealed record MetricInfo(
        string Name,
        string? Description,
        MetricKind Kind,
        string[] Labels,
        string[] StaticLabels,
        bool IsDetailed,
        bool IsPerKey,
        string? Buckets,
        string Anchor);

    internal static void Generate(string path)
    {
        path = Path.Join(path, "docs", "monitoring", "metrics");

        List<Type> types = GetMetricsTypes().ToList();
        string[] stale = [.. _namespaceNames.Keys.Where(ns => !types.Any(t => t.FullName == $"Nethermind.{ns}.Metrics"))];

        if (stale.Length != 0)
            throw new InvalidOperationException($"Stale DocGen metrics namespaces: {string.Join(", ", stale)}");

        IEnumerable<IGrouping<string, Type>> groups = types
            .GroupBy(t => GetNamespace(t.FullName)!)
            .OrderBy(g => g.Key, StringComparer.Ordinal);

        int count = 0;

        DocsFile.ReplaceAutogen(Path.Join(path, "metrics.md"), writer =>
        {
            WriteStaticLabels(writer);

            foreach (IGrouping<string, Type> group in groups)
                count += WriteMarkdown(writer, group.Key, group.SelectMany(GetMetrics).OrderBy(m => m.Name, StringComparer.Ordinal).ToList());
        });

        AnsiConsole.MarkupLine($"[green]Documented[/] {count} metrics");
    }

    /// <summary>
    /// Gets the types the runtime registers: exported types named <c>Metrics</c> in the Nethermind assemblies.
    /// </summary>
    internal static IEnumerable<Type> GetMetricsTypes() => NethermindAssemblies
        .GetExportedTypes()
        .Where(t => t.Name.Equals("Metrics", StringComparison.Ordinal));

    /// <summary>
    /// Gets the metrics a type exposes, mirroring <c>MetricsController.RegisterMetrics</c> and <c>TryCreateMetricUpdater</c>.
    /// </summary>
    internal static IEnumerable<MetricInfo> GetMetrics(Type metricsType)
    {
        foreach (MemberInfo member in metricsType.GetProperties().Concat<MemberInfo>(metricsType.GetFields()))
        {
            // The flag that turns detailed metrics on, not a metric itself
            if (member.GetCustomAttribute<DetailedMetricOnFlagAttribute>() is not null)
                continue;

            bool isDetailed = member.GetCustomAttribute<DetailedMetricAttribute>() is not null;
            Type memberType = member.GetMemberType();
            string? description = member.GetCustomAttribute<DescriptionAttribute>()?.Description;
            string[] staticLabels = member.GetCustomAttributes<MetricsStaticDescriptionTagAttribute>().Select(a => a.Label).ToArray();
            bool isObserver = memberType.IsAssignableTo(typeof(IMetricObserver));

            MetricInfo Create(MetricKind kind, string[] labels, bool isPerKey = false, string? buckets = null, string? name = null) =>
                new(name ?? _buildGaugeName(member), description, kind, labels, staticLabels, isDetailed, isPerKey, buckets, GetAnchor(_buildGaugeName(member)));

            if (isObserver && member.GetCustomAttribute<SummaryMetricAttribute>() is { } summary)
            {
                string quantiles = string.Join(", ", summary.ObjectiveQuantile.Zip(summary.ObjectiveEpsilon)
                    .Select(o => $"{Format(o.First)} (±{Format(o.Second)})"));

                yield return Create(MetricKind.Summary, summary.LabelNames, buckets: quantiles.Length == 0 ? null : $"Quantiles: {quantiles}");
            }
            else if (isObserver && member.GetCustomAttribute<HistogramMetricAttribute>() is { } histogram)
            {
                yield return Create(MetricKind.Histogram, histogram.LabelNames,
                    buckets: $"Buckets: {string.Join(", ", histogram.Buckets.Select(Format))}");
            }
            else if (isObserver && member.GetCustomAttribute<ExponentialPowerHistogramMetric>() is { } exponential)
            {
                yield return Create(MetricKind.Histogram, exponential.LabelNames,
                    buckets: $"Buckets: {exponential.Count} exponential, starting at {Format(exponential.Start)} with factor {Format(exponential.Factor)}");
            }
            else if (!memberType.IsEnumerable())
            {
                yield return Create(MetricKind.Gauge, []);
            }
            else if (memberType.IsDictionary())
            {
                string[]? labels = member.GetCustomAttribute<KeyIsLabelAttribute>()?.LabelNames;

                yield return labels?.Length > 0
                    ? Create(MetricKind.Gauge, labels)
                    // One gauge per dictionary key, each named after its key
                    : Create(MetricKind.Gauge, [], isPerKey: true, name: _buildKeyGaugeName("<key>"));
            }
            // Other enumerables are not registered
        }
    }

    private static void WriteStaticLabels(StreamWriter file)
    {
        PropertyInfo initializeStaticLabels = typeof(IMetricsConfig).GetProperty(nameof(IMetricsConfig.InitializeStaticLabels))!;
        string? defaultValue = initializeStaticLabels.GetCustomAttribute<ConfigItemAttribute>()?.DefaultValue;
        IEnumerable<string> labels = ((IReadOnlyDictionary<string, string>)(typeof(MetricsController).GetField("_commonStaticTags", PrivateStatic)
            ?? throw new MissingFieldException(nameof(MetricsController), "_commonStaticTags"))
            .GetValue(null)!).Keys;

        file.WriteLine($"""
            ### Static labels

            When `Metrics.{nameof(IMetricsConfig.InitializeStaticLabels)}` is `true` (defaults to `{defaultValue}`), every metric carries the following labels: {string.Join(", ", labels.Select(l => $"`{l}`"))}.

            Metrics marked _detailed_ are exported only when `Metrics.{nameof(IMetricsConfig.EnableDetailedMetric)}` is `true`.

            """);
    }

    private static int WriteMarkdown(StreamWriter file, string ns, IReadOnlyList<MetricInfo> metrics)
    {
        if (metrics.Count == 0)
            return 0;

        file.WriteLine($"""
            ### {ns}

            """);

        foreach (MetricInfo metric in metrics)
        {
            file.WriteLine($"- #### `{metric.Name}` \\{{#{metric.Anchor}\\}}");
            file.WriteLine();

            if (!string.IsNullOrWhiteSpace(metric.Description))
            {
                file.WriteLine($"  {MdxText.Escape(metric.Description.Trim())}");
                file.WriteLine();
            }

            List<string> facts = [$"Type: {metric.Kind.ToString().ToLowerInvariant()}"];

            if (metric.Labels.Length > 0)
                facts.Add($"Labels: {string.Join(", ", metric.Labels.Select(l => $"`{l}`"))}");

            if (metric.StaticLabels.Length > 0)
                facts.Add($"Static labels: {string.Join(", ", metric.StaticLabels.Select(l => $"`{l}`"))}");

            if (metric.IsPerKey)
                facts.Add("One gauge per key, named after the key");

            if (metric.Buckets is not null)
                facts.Add(metric.Buckets);

            if (metric.IsDetailed)
                facts.Add("_Detailed_");

            file.WriteLine($"  {string.Join(". ", facts)}.");
            file.WriteLine();
        }

        return metrics.Count;
    }

    // Keeps the anchors of the names that start with the common prefix as they were
    private static string GetAnchor(string name) =>
        name.StartsWith("nethermind_", StringComparison.Ordinal) ? name["nethermind_".Length..] : name;

    private static string Format(double value) => value.ToString(CultureInfo.InvariantCulture);

    internal static string? GetNamespace(string? fullTypeName)
    {
        string? ns = fullTypeName?
            .Replace("Nethermind.", null, StringComparison.Ordinal)
            .Replace(".Metrics", null, StringComparison.Ordinal);

        return ns is not null && _namespaceNames.TryGetValue(ns, out string? name) ? name : ns;
    }

    // Section names of metrics namespaces that differ from their assembly's
    private static readonly Dictionary<string, string> _namespaceNames = new(StringComparer.Ordinal)
    {
        ["Consensus.AuRa"] = "Aura",
        ["Init"] = "Runner",
        ["Merge.Plugin"] = "Merge",
        ["Trie.Pruning"] = "Pruning",
    };
}
