// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Reflection;
using Nethermind.Api.Monitoring;
using Nethermind.Core;
using Nethermind.Monitoring.Metrics;
using NUnit.Framework;
using Prometheus;

namespace Nethermind.DocGen.Test;

public class MetricsGeneratorTests
{
    /// <summary>
    /// Compares the metrics documented with the Prometheus collectors <see cref="MetricsController"/> creates for them,
    /// so that a change to how the exporter registers metrics fails here rather than leaving the docs stale.
    /// </summary>
    [Test]
    public void Documents_the_metrics_the_exporter_registers()
    {
        Type[] types = [.. MetricsGenerator.GetMetricsTypes()];
        MetricsController controller = new(new MetricsConfig { EnableDetailedMetric = true, InitializeStaticLabels = false });

        foreach (Type type in types)
            controller.RegisterMetrics(type);

        Dictionary<string, MetricsController.IMetricUpdater> updaters = (Dictionary<string, MetricsController.IMetricUpdater>)typeof(MetricsController)
            .GetField("_individualUpdater", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(controller)!;

        string[] documented = [.. types.SelectMany(MetricsGenerator.GetMetrics).Select(m => Describe(m.Name, m.Kind.ToString(), m.Labels)).Order(StringComparer.Ordinal)];
        string[] registered = [.. updaters.Values.Select(Describe).Order(StringComparer.Ordinal)];

        Assert.That(documented, Is.EqualTo(registered));
    }

    [Test]
    public void Documents_every_metrics_type_the_runtime_discovers()
    {
        // Loads every assembly first, as the discovery sees only those loaded, and those they reference, when first used
        Type[] documented = [.. MetricsGenerator.GetMetricsTypes()];

        Assert.That(documented, Is.SupersetOf(TypeDiscovery.FindNethermindBasedTypes("Metrics")));
    }

    private static string Describe(MetricsController.IMetricUpdater updater) => updater switch
    {
        MetricsController.GaugeMetricUpdater gauge => Describe(gauge.Gauge),
        MetricsController.KeyIsLabelGaugeMetricUpdater gauge => Describe(gauge.Gauge),
        // Creates a gauge per key on update, named after the key
        MetricsController.GaugePerKeyMetricUpdater => Describe("nethermind_<key>", nameof(Gauge), []),
        // Summaries and histograms keep their collector private
        _ => Describe((Collector)updater.GetType()
            .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(f => f.FieldType.IsAssignableTo(typeof(Collector)))
            .GetValue(updater)!)
    };

    private static string Describe(Collector collector) => Describe(collector.Name, collector.GetType().Name, collector.LabelNames);

    private static string Describe(string name, string kind, string[] labels) => $"{name} {kind} [{string.Join(", ", labels)}]";
}
