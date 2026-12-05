// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api.Monitoring;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Collections;
using Nethermind.Core.Extensions;
using Nethermind.Core.Metric;
using Nethermind.Logging;
using Prometheus;

[assembly: InternalsVisibleTo("Nethermind.Monitoring.Test")]

namespace Nethermind.Monitoring.Metrics
{
    public partial class MetricsController : IMetricsController
    {
        private const string RetryNote = "; it is retried on every update and its further failures are not logged";

        private readonly int _intervalMilliseconds;
        private static bool _staticLabelsInitialized;
        private static int _eventCountersSuppressed;

        static MetricsController() => SuppressPrometheusEventCounters();

        internal static void SuppressPrometheusEventCounters()
        {
            // The Runner enables EventSource for EVM stub resolution; without this call prometheus-net attaches
            // a permanent Informational listener on System.Runtime / Kestrel / System.Net.
            if (Interlocked.Exchange(ref _eventCountersSuppressed, 1) == 0)
            {
                Prometheus.Metrics.SuppressDefaultMetrics(new SuppressDefaultMetricOptions
                {
                    SuppressEventCounters = true
                });
            }
        }

        private readonly ILogger _logger;
        private readonly Lock _reportedFailuresLock = new();
        private readonly HashSet<object> _reportedFailures = [with(ReferenceEqualityComparer.Instance)];

        private readonly Dictionary<Type, NamedUpdater[]> _metricUpdaters = [];
        private volatile NamedUpdater[][] _updaterValues = [];

        // Largely for testing reason
        internal readonly Dictionary<string, IMetricUpdater> _individualUpdater = [];

        private readonly bool _prometheusEnabled;
        private readonly bool _useCounters;
        private readonly bool _enableDetailedMetric;

        private volatile Action[] _callbacks = [];

        public interface IMetricUpdater
        {
            void Update();
        }

        private readonly record struct NamedUpdater(string Name, IMetricUpdater Updater);

        public class GaugeMetricUpdater(Gauge gauge, Func<double> accessor, params string[] labels) : IMetricUpdater
        {
            public void Update() => SetGauge(accessor(), gauge, labels);
            public Gauge Gauge => gauge;
        }

        public class GaugePerKeyMetricUpdater(IDictionary dict, string dictionaryName) : IMetricUpdater
        {
            private readonly Dictionary<string, Gauge> _gauges = [];
            public IReadOnlyDictionary<string, Gauge> Gauges => _gauges;

            public void Update()
            {
                // Its fine that the key here need to call `ToString()`. Better here then in the metrics, where it might
                // impact the performance of whatever is updating the metrics.
                foreach (DictionaryEntry entry in dict)
                {
                    string keyStr = entry.Key.ToString()!;
                    double value = ToGaugeValue(entry.Value);
                    string gaugeName = GetGaugeNameKey(dictionaryName, keyStr);
                    ref Gauge? gauge = ref CollectionsMarshal.GetValueRefOrAddDefault(_gauges, gaugeName, out _);
                    gauge ??= CreateGauge(BuildGaugeName(keyStr));
                    SetGauge(value, gauge);
                }
            }
        }

        public class KeyIsLabelGaugeMetricUpdater(Gauge gauge, IDictionary dict) : IMetricUpdater
        {
            public void Update()
            {
                foreach (DictionaryEntry entry in dict)
                {
                    object key = entry.Key;
                    double value = ToGaugeValue(entry.Value);
                    switch (key)
                    {
                        case IMetricLabels label:
                            Update(value, label.Labels);
                            break;
                        case ITuple keyAsTuple:
                            {
                                ArrayPoolListRef<string> labels = new(keyAsTuple.Length, keyAsTuple.Length);
                                try
                                {
                                    for (int i = 0; i < keyAsTuple.Length; i++)
                                    {
                                        labels[i] = keyAsTuple[i]!.ToString()!;
                                    }

                                    Update(value, labels.AsSpan());
                                }
                                finally
                                {
                                    labels.Dispose();
                                }

                                break;
                            }
                        default:
                            Update(value, key.ToString()!);
                            break;
                    }
                }
            }

            private void Update(double value, params ReadOnlySpan<string> labels) => SetGauge(value, gauge, labels);
            public Gauge Gauge => gauge;
        }

        public class SummaryMetricUpdater(Summary summary) : IMetricUpdater, IMetricObserver
        {
            private readonly ConcurrentDictionary<IMetricLabels, Summary.Child> _stableChildren = new(ReferenceEqualityComparer.Instance);

            public void Update()
            {
                // Noop: Updated when `Observe` is called.
            }

            public void Observe(double value, IMetricLabels? labels = null)
            {
                if (labels is IStableMetricLabels)
                {
                    Summary.Child child = _stableChildren.GetOrAdd(labels, static (l, s) => s.WithLabels(l.Labels), summary);
                    child.Observe(value);
                }
                else if (labels is not null)
                {
                    summary.WithLabels(labels.Labels).Observe(value);
                }
                else
                {
                    summary.Observe(value);
                }
            }
        }

        public class HistogramMetricUpdater(Histogram histogram) : IMetricUpdater, IMetricObserver
        {
            private readonly ConcurrentDictionary<IMetricLabels, Histogram.Child> _stableChildren = new(ReferenceEqualityComparer.Instance);

            public void Update()
            {
                // Noop: Updated when `Observe` is called.
            }

            public void Observe(double value, IMetricLabels? labels = null)
            {
                if (labels is IStableMetricLabels)
                {
                    Histogram.Child child = _stableChildren.GetOrAdd(labels, static (l, h) => h.WithLabels(l.Labels), histogram);
                    child.Observe(value);
                }
                else if (labels is not null)
                {
                    histogram.WithLabels(labels.Labels).Observe(value);
                }
                else
                {
                    histogram.Observe(value);
                }
            }
        }

        internal record CommonMetricInfo(string Name, string Description, Dictionary<string, string> Tags);

        private static CommonMetricInfo DetermineMetricInfo(MemberInfo member)
        {
            string name = BuildGaugeName(member);
            string description = member.GetCustomAttribute<DescriptionAttribute>()?.Description!;

            Dictionary<string, string> CreateTags() =>
                member.GetCustomAttributes<MetricsStaticDescriptionTagAttribute>().ToDictionary(
                    attribute => attribute.Label,
                    attribute => GetStaticMemberInfo(attribute.Informer, attribute.Label));

            return new CommonMetricInfo(name, description, CreateTags());
        }

        private static Gauge CreateMemberInfoMetricsGauge(MemberInfo member, params string[] labels)
        {
            CommonMetricInfo metricInfo = DetermineMetricInfo(member);
            return CreateGauge(metricInfo.Name, metricInfo.Description, metricInfo.Tags, labels);
        }

        // Tags that all metrics share
        private static readonly Dictionary<string, string> _commonStaticTags = new()
        {
            { nameof(ProductInfo.Instance), ProductInfo.Instance },
            { nameof(ProductInfo.Network), ProductInfo.Network },
            { nameof(ProductInfo.SyncType), ProductInfo.SyncType },
            { nameof(ProductInfo.PruningMode), ProductInfo.PruningMode },
            { nameof(ProductInfo.Version), ProductInfo.Version },
            { nameof(ProductInfo.Commit), ProductInfo.Commit },
            { nameof(ProductInfo.Runtime), ProductInfo.Runtime },
            { nameof(ProductInfo.SourceDate), ProductInfo.SourceDate.ToUnixTimeSeconds().ToString() },
        };

        private static ObservableInstrument<double> CreateDiagnosticsMetricsObservableGauge(Meter meter, MemberInfo member, Func<double> observer)
        {
            string description = member.GetCustomAttribute<DescriptionAttribute>()?.Description!;
            string name = member.GetCustomAttribute<DataMemberAttribute>()?.Name ?? member.Name;

            return member.GetCustomAttribute<CounterMetricAttribute>() is not null
                ? meter.CreateObservableCounter(name, observer, description: description)
                : meter.CreateObservableGauge(name, observer, description: description);
        }

        private static string GetStaticMemberInfo([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type givenInformer, string givenName)
        {
            Type type = givenInformer;
            PropertyInfo[] tagsData = type.GetProperties(BindingFlags.Static | BindingFlags.Public);
            PropertyInfo info = tagsData.FirstOrDefault(info => info.Name == givenName) ?? throw new NotSupportedException("Developer error: a requested static description field was not implemented!");
            object value = info.GetValue(null) ?? throw new NotSupportedException("Developer error: a requested static description field was not initialized!");
            return value.ToString()!;
        }

        public void RegisterMetrics([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)] Type type)
        {
            if (!_metricUpdaters.ContainsKey(type))
            {
                Meter? meter = null;
                if (_useCounters)
                {
                    meter = new(type.Namespace!);
                }

                IList<NamedUpdater> metricUpdaters = [];
                IEnumerable<MemberInfo> members = type.GetProperties().Concat<MemberInfo>(type.GetFields());
                foreach (MemberInfo member in members)
                {
                    if (member.GetCustomAttribute<DetailedMetricOnFlagAttribute>() is not null)
                    {
                        (member as PropertyInfo)?.SetValue(null, _enableDetailedMetric);
                        continue;
                    }
                    if (member.GetCustomAttribute<DetailedMetricAttribute>() is not null && !_enableDetailedMetric) continue;
                    if (TryCreateMetricUpdater(type, meter, member, out IMetricUpdater updater))
                    {
                        metricUpdaters.Add(new($"{type.FullName}.{member.Name}", updater));
                    }
                }
                _metricUpdaters[type] = metricUpdaters.ToArray();
                _updaterValues = [.. _metricUpdaters.Values];
            }
        }

        private bool TryCreateMetricUpdater(Type type, Meter? meter, MemberInfo memberInfo, out IMetricUpdater metricUpdater)
        {
            Type memberType = memberInfo.GetMemberType();

            if (memberType.IsAssignableTo(typeof(IMetricObserver)) && memberInfo.GetCustomAttribute<SummaryMetricAttribute>() is SummaryMetricAttribute summaryAttribute)
            {
                CommonMetricInfo metricInfo = DetermineMetricInfo(memberInfo);

                Summary summary = Prometheus.Metrics.WithLabels(metricInfo.Tags).CreateSummary(metricInfo.Name, metricInfo.Description,
                    new SummaryConfiguration()
                    {
                        LabelNames = summaryAttribute.LabelNames,
                        Objectives = summaryAttribute.ObjectiveQuantile.Zip(summaryAttribute.ObjectiveEpsilon).Select(o => new QuantileEpsilonPair(o.Item1, o.Item2)).ToArray(),
                    });

                metricUpdater = new SummaryMetricUpdater(summary);
                memberInfo.SetValue(metricUpdater);

                _individualUpdater.Add(GetGaugeNameKey(type.Name, memberInfo.Name), metricUpdater);
                return true;
            }

            if (memberType.IsAssignableTo(typeof(IMetricObserver)) && memberInfo.GetCustomAttribute<HistogramMetricAttribute>() is HistogramMetricAttribute explicitHistogramAttribute)
            {
                CommonMetricInfo metricInfo = DetermineMetricInfo(memberInfo);

                Histogram histogram = Prometheus.Metrics.WithLabels(metricInfo.Tags).CreateHistogram(metricInfo.Name, metricInfo.Description,
                    new HistogramConfiguration()
                    {
                        LabelNames = explicitHistogramAttribute.LabelNames,
                        Buckets = explicitHistogramAttribute.Buckets
                    });

                metricUpdater = new HistogramMetricUpdater(histogram);
                memberInfo.SetValue(metricUpdater);

                _individualUpdater.Add(GetGaugeNameKey(type.Name, memberInfo.Name), metricUpdater);
                return true;
            }

            if (memberType.IsAssignableTo(typeof(IMetricObserver)) && memberInfo.GetCustomAttribute<ExponentialPowerHistogramMetric>() is ExponentialPowerHistogramMetric histogramAttribute)
            {
                CommonMetricInfo metricInfo = DetermineMetricInfo(memberInfo);

                Histogram histogram = Prometheus.Metrics.WithLabels(metricInfo.Tags).CreateHistogram(metricInfo.Name, metricInfo.Description,
                    new HistogramConfiguration()
                    {
                        LabelNames = histogramAttribute.LabelNames,
                        Buckets = Histogram.ExponentialBuckets(histogramAttribute.Start, histogramAttribute.Factor, histogramAttribute.Count)
                    });

                metricUpdater = new HistogramMetricUpdater(histogram);
                memberInfo.SetValue(metricUpdater);

                _individualUpdater.Add(GetGaugeNameKey(type.Name, memberInfo.Name), metricUpdater);
                return true;
            }

            if (!memberType.IsEnumerable())
            {
                Func<double> accessor = memberInfo.GetValueAccessor<double>();

                if (meter is not null)
                {
                    CreateDiagnosticsMetricsObservableGauge(meter, memberInfo, accessor);
                }

                Gauge gauge = CreateMemberInfoMetricsGauge(memberInfo);
                metricUpdater = new GaugeMetricUpdater(gauge, accessor);
                _individualUpdater.Add(GetGaugeNameKey(type.Name, memberInfo.Name), metricUpdater);
                return true;
            }

            if (memberType.IsDictionary())
            {
                IDictionary dict = memberInfo.GetValue<IDictionary>();
                string[]? labelNames = memberInfo.GetCustomAttribute<KeyIsLabelAttribute>()?.LabelNames;
                metricUpdater = labelNames?.Length > 0
                    ? new KeyIsLabelGaugeMetricUpdater(CreateMemberInfoMetricsGauge(memberInfo, labelNames), dict)
                    : new GaugePerKeyMetricUpdater(dict, memberInfo.Name);
                _individualUpdater.Add(GetGaugeNameKey(type.Name, memberInfo.Name), metricUpdater);
                return true;
            }

            metricUpdater = null!;
            return false;
        }

        private static double ToGaugeValue(object? value) => value is MetricCounter counter ? counter.Value : Convert.ToDouble(value);

        private static string BuildGaugeName(MemberInfo propertyInfo) =>
            propertyInfo.GetCustomAttribute<DataMemberAttribute>()?.Name ?? BuildGaugeName(propertyInfo.Name);

        private static string BuildGaugeName(string propertyName) =>
            $"nethermind_{GetGaugeNameRegex().Replace(propertyName, "$1_$2").ToLowerInvariant()}";

        private static Gauge CreateGauge(string name, string? help = null, IDictionary<string, string>? staticLabels = null, params string[] labels) => staticLabels is null
            ? Prometheus.Metrics.CreateGauge(name, help ?? string.Empty, labels)
            : Prometheus.Metrics.WithLabels(staticLabels).CreateGauge(name, help ?? string.Empty, labels);

        public MetricsController(IMetricsConfig metricsConfig) : this(metricsConfig, NullLogManager.Instance)
        {
        }

        public MetricsController(IMetricsConfig metricsConfig, ILogManager logManager)
        {
            _logger = logManager.GetClassLogger<MetricsController>();

            if (metricsConfig.InitializeStaticLabels && !_staticLabelsInitialized)
            {
                _staticLabelsInitialized = true;
                Prometheus.Metrics.DefaultRegistry.SetStaticLabels(_commonStaticTags);
            }

            _intervalMilliseconds = (metricsConfig.IntervalSeconds == 0 ? 5 : metricsConfig.IntervalSeconds) * 1000 / 2;
            _prometheusEnabled = metricsConfig.Enabled;
            _useCounters = metricsConfig.CountersEnabled;
            _enableDetailedMetric = metricsConfig.EnableDetailedMetric;
        }

        public async Task RunTimer(CancellationToken cancellationToken)
        {
            using PeriodicTimer standardTimer = new(TimeSpan.FromMilliseconds(_intervalMilliseconds));

            try
            {
                while (await standardTimer.WaitForNextTickAsync(cancellationToken))
                {
                    UpdateAllMetrics();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        /// <summary>
        /// Runs every registered update action, then, when Prometheus is enabled, every metric updater.
        /// </summary>
        /// <remarks>
        /// A failing action or updater does not stop the others: it is retried on the next call, and only its
        /// first failure is logged, at Error. An <see cref="OperationCanceledException"/> is not caught and stops the update.
        /// </remarks>
        public void UpdateAllMetrics()
        {
            Action[] callbacks = _callbacks;
            for (int i = 0; i < callbacks.Length; i++)
            {
                Action callback = callbacks[i];
                try
                {
                    callback();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (ShouldLogFailure(callback))
                    {
                        _logger.Error($"Metrics update action #{i} ({callback.Method.DeclaringType?.FullName}.{callback.Method.Name}) failed{RetryNote}", ex);
                    }
                }
            }

            if (!_prometheusEnabled) return;

            foreach (NamedUpdater[] updaters in _updaterValues)
            {
                foreach (NamedUpdater metric in updaters)
                {
                    try
                    {
                        metric.Updater.Update();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (ShouldLogFailure(metric.Updater))
                        {
                            _logger.Error($"Metric {metric.Name} failed to update{RetryNote}", ex);
                        }
                    }
                }
            }
        }

        private bool ShouldLogFailure(object item)
        {
            if (!_logger.IsError) return false;

            lock (_reportedFailuresLock)
            {
                return _reportedFailures.Add(item);
            }
        }

        public void AddMetricsUpdateAction(Action callback) => _callbacks = [.. _callbacks, callback];

        private static string GetGaugeNameKey(params string[] par) => string.Join('.', par);

        [GeneratedRegex("(\\p{Ll})(\\p{Lu})")]
        private static partial Regex GetGaugeNameRegex();

        private static void SetGauge(double value, Gauge gauge, params ReadOnlySpan<string> labels)
        {
            IGauge gaugeToSet = labels.Length > 0 ? gauge.WithLabels(labels) : gauge;
            if (Math.Abs(gaugeToSet.Value - value) > double.Epsilon)
                gaugeToSet.Set(value);
        }
    }
}
