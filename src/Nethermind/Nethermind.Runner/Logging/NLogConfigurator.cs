// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Logging.NLog;
using Nethermind.Seq.Config;
using NLog;
using NLog.Common;
using NLog.Config;
using NLog.LayoutRenderers.Wrappers;
using NLog.Layouts;
using NLog.Targets;
using NLog.Targets.Seq;
using ILogger = Nethermind.Logging.ILogger;

namespace Nethermind.Runner.Logging;

public static class NLogConfigurator
{
    private static int _customRenderersRegistered;

    private const string EmbeddedConsoleTargetName = "json-console";

    private const string WrappedTargetSuffix = "_wrapped";

    // Each format ships as an embedded NLog XML resource under Logging/Layouts/. The C# side stays
    // a thin loader: parse the resource, copy the resulting Layout onto the existing console
    // target(s). The XML is the source of truth for field shape and lets operators inspect the
    // emitted JSON layout without reading code. Custom renderers (gcp-severity, gelf-level,
    // gelf-timestamp) stay in C# because they need access to LogEventInfo.
    private static readonly IReadOnlyDictionary<LoggingFormat, string> EmbeddedLayoutResources =
        new Dictionary<LoggingFormat, string>
        {
            [LoggingFormat.Ecs] = "Nethermind.Runner.Logging.Layouts.ecs.layout.xml",
            [LoggingFormat.Gcp] = "Nethermind.Runner.Logging.Layouts.gcp.layout.xml",
            [LoggingFormat.Logstash] = "Nethermind.Runner.Logging.Layouts.logstash.layout.xml",
            [LoggingFormat.Gelf] = "Nethermind.Runner.Logging.Layouts.gelf.layout.xml"
        };

    /// <summary>
    /// Replaces the layout of the console target with a structured <see cref="JsonLayout"/>
    /// loaded from the embedded XML resource for the requested format. Has no effect when
    /// the format is <c>plain</c>.
    /// </summary>
    /// <param name="format">One of <c>plain</c>, <c>ecs</c>, <c>gcp</c>, <c>logstash</c>, <c>gelf</c> (case-insensitive).</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="format"/> is not a recognized value.</exception>
    public static void ConfigureConsoleFormat(string format)
    {
        ArgumentNullException.ThrowIfNull(format);

        LoggingFormat parsed = ParseFormat(format);

        if (parsed == LoggingFormat.Plain) return;

        LoggingConfiguration? loggingConfiguration = LogManager.Configuration;

        if (loggingConfiguration is null)
        {
            InternalLogger.Debug("NLogConfigurator: skipping console format swap, LogManager.Configuration is null.");
            return;
        }

        EnsureCustomRenderers();

        Layout layout = LoadEmbeddedLayout(parsed);

        // AllTargets already enumerates wrapped inner targets, so OfType is enough.
        foreach (ConsoleTarget consoleTarget in loggingConfiguration.AllTargets.OfType<ConsoleTarget>())
        {
            consoleTarget.Layout = layout;
        }

        foreach (ColoredConsoleTarget coloredTarget in loggingConfiguration.AllTargets.OfType<ColoredConsoleTarget>())
        {
            coloredTarget.Layout = layout;
            coloredTarget.RowHighlightingRules.Clear();
            coloredTarget.WordHighlightingRules.Clear();
        }

        LogManager.ReconfigExistingLoggers();
    }

    private static LoggingFormat ParseFormat(string format) => format.Trim().ToUpperInvariant() switch
    {
        "PLAIN" => LoggingFormat.Plain,
        "ECS" => LoggingFormat.Ecs,
        "GCP" => LoggingFormat.Gcp,
        "LOGSTASH" => LoggingFormat.Logstash,
        "GELF" => LoggingFormat.Gelf,
        _ => throw new ArgumentException(
            $"Unknown logging format '{format}'. Allowed values: plain, ecs, gcp, logstash, gelf.",
            nameof(format))
    };

    private static Layout LoadEmbeddedLayout(LoggingFormat format)
    {
        if (!EmbeddedLayoutResources.TryGetValue(format, out string? resourceName))
        {
            throw new InvalidOperationException($"No embedded layout registered for {format}.");
        }

        Assembly assembly = typeof(NLogConfigurator).Assembly;
        using Stream? stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded layout resource '{resourceName}' not found.");

        // XmlLoggingConfiguration parses the snippet into a temporary configuration whose only
        // purpose is to give us a fully constructed Layout. We never register the temp config with
        // LogManager — we just lift the Layout off the configured target.
        using StreamReader reader = new(stream);
        XmlLoggingConfiguration embeddedConfig = new(reader, resourceName);

        // ConfiguredNamedTargets only enumerates targets that have been registered with the
        // configuration (no <rules> reference required, unlike FindTargetByName).
        Target target = embeddedConfig.ConfiguredNamedTargets
            .FirstOrDefault(t => string.Equals(t.Name, EmbeddedConsoleTargetName, StringComparison.Ordinal))
            ?? embeddedConfig.AllTargets.FirstOrDefault()
            ?? throw new InvalidOperationException(
                $"Embedded layout '{resourceName}' does not contain any target (expected '{EmbeddedConsoleTargetName}').");

        return (target as TargetWithLayout)?.Layout
            ?? throw new InvalidOperationException(
                $"Embedded layout '{resourceName}' did not produce a Layout on target '{target.Name}'.");
    }

    internal enum LoggingFormat
    {
        Plain,
        Ecs,
        Gcp,
        Logstash,
        Gelf
    }

    private static void EnsureCustomRenderers()
    {
        if (Volatile.Read(ref _customRenderersRegistered) == 1) return;
        if (Interlocked.CompareExchange(ref _customRenderersRegistered, 1, 0) != 0) return;

        LogManager.Setup().SetupExtensions(ext =>
        {
            // The embedded layouts strip ANSI codes with it, whether or not NLog.config loads NLog.RegEx.
            ext.RegisterLayoutRenderer<RegexReplaceLayoutRendererWrapper>();
            ext.RegisterLayoutRenderer("gcp-severity", logEvent => MapGcpSeverity(logEvent.Level));
            ext.RegisterLayoutRenderer("gelf-level", logEvent => MapGelfLevel(logEvent.Level).ToString(CultureInfo.InvariantCulture));
            ext.RegisterLayoutRenderer("gelf-timestamp", logEvent =>
            {
                double seconds = (logEvent.TimeStamp.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;
                return seconds.ToString("0.000", CultureInfo.InvariantCulture);
            });
        });
    }

    // https://cloud.google.com/logging/docs/reference/v2/rest/v2/LogEntry#LogSeverity
    private static string MapGcpSeverity(LogLevel level) => level.Ordinal switch
    {
        0 => "DEBUG",    // Trace
        1 => "DEBUG",    // Debug
        2 => "INFO",
        3 => "WARNING",
        4 => "ERROR",
        5 => "CRITICAL", // Fatal
        _ => "DEFAULT"
    };

    // RFC 5424 syslog severity used by GELF 1.1
    private static int MapGelfLevel(LogLevel level) => level.Ordinal switch
    {
        0 => 7, // Trace -> debug
        1 => 7, // Debug
        2 => 6, // Info -> informational
        3 => 4, // Warn -> warning
        4 => 3, // Error
        5 => 2, // Fatal -> critical
        _ => 6
    };

    /// <summary>
    /// Applies the <c>--log</c> level and <c>--logging-format</c> to the current configuration, and again every time
    /// NLog swaps in a reloaded one.
    /// </summary>
    /// <remarks>
    /// Call before constructing the <c>NLogManager</c>, so that <c>Init.LogRules</c> keep their own levels as at startup.
    /// See <see cref="ReapplyOnReload"/> for how the order carries over to a reload.
    /// </remarks>
    /// <returns>A subscription that stops the re-application when disposed.</returns>
    internal static IDisposable ConfigureCommandLineOverrides(string? logLevel, string loggingFormat, ILogger logger)
    {
        ApplyLogLevel();

        try
        {
            ConfigureConsoleFormat(loggingFormat);
        }
        catch (ArgumentException ex)
        {
            // Startup already rejected the format, so a reload must not report it again.
            logger.Error(ex.Message);
            return ReapplyOnReload(logger, ApplyLogLevel);
        }

        return ReapplyOnReload(logger, ApplyLogLevel, () => ConfigureConsoleFormat(loggingFormat));

        void ApplyLogLevel()
        {
            // TODO: dynamically switch log levels from CLI
            if (logLevel is not null) ConfigureLogLevels(logLevel);
        }
    }

    /// <summary>
    /// Applies the Seq settings to the current configuration, and again every time NLog swaps in a reloaded one.
    /// </summary>
    /// <remarks>Call after constructing the <c>NLogManager</c>, as startup applies Seq last.</remarks>
    /// <returns>A subscription that stops the re-application when disposed.</returns>
    internal static IDisposable ConfigureSeq(ISeqConfig seqConfig, ILogger logger)
    {
        ApplySeq();
        return ReapplyOnReload(logger, ApplySeq);

        void ApplySeq()
        {
            if (!seqConfig.MinLevel.Equals("Off", StringComparison.Ordinal))
            {
                ConfigureSeqBufferTarget(seqConfig.ServerUrl, seqConfig.ApiKey, seqConfig.MinLevel);
            }
            else
            {
                // Clear it up; otherwise, internally it will keep requesting localhost as `all` target includes this.
                ClearSeqTarget();
            }
        }
    }

    /// <summary>
    /// Restores the <c>regex</c> word-highlighting rules that <paramref name="configFilePath"/> gives the colored console
    /// targets of the current configuration, and again every time NLog swaps in a reloaded one.
    /// </summary>
    /// <remarks>
    /// NLog 6 dropped <c>regex</c> from <c>highlight-word</c>: it parses each such element into a rule that matches nothing,
    /// so this replaces the rule with a <see cref="RegexWordHighlightingRule"/> read from the same element. Call before
    /// <see cref="ConfigureCommandLineOverrides"/>, whose console format then clears the rules for a structured format.
    /// A rule that cannot be restored is logged and left as NLog parsed it.
    /// </remarks>
    /// <returns>A subscription that stops the re-application when disposed.</returns>
    internal static IDisposable ConfigureWordHighlighting(string configFilePath, ILogger logger)
    {
        ApplyWordHighlighting();
        return ReapplyOnReload(logger, ApplyWordHighlighting);

        void ApplyWordHighlighting() => RestoreRegexWordHighlighting(configFilePath, logger);
    }

    private static void RestoreRegexWordHighlighting(string configFilePath, ILogger logger)
    {
        if (LogManager.Configuration is not { } configuration) return;

        Dictionary<string, List<XElement>> rulesByTarget;
        try
        {
            rulesByTarget = ReadWordHighlightingRules(configFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            if (logger.IsWarn) logger.Warn($"Console word highlighting is off: cannot read {configFilePath}: {ex.Message}");
            return;
        }

        foreach (ColoredConsoleTarget target in configuration.AllTargets.OfType<ColoredConsoleTarget>())
        {
            // An async wrapper takes the name of the target it wraps, which NLog then renames.
            if (!rulesByTarget.TryGetValue(target.Name, out List<XElement>? elements)
                && !(target.Name.EndsWith(WrappedTargetSuffix, StringComparison.Ordinal)
                     && rulesByTarget.TryGetValue(target.Name[..^WrappedTargetSuffix.Length], out elements)))
            {
                continue;
            }

            IList<ConsoleWordHighlightingRule> rules = target.WordHighlightingRules;
            if (rules.Count != elements.Count)
            {
                if (logger.IsWarn) logger.Warn($"Console word highlighting is off for {target.Name}: NLog parsed {rules.Count} highlight-word rules, {configFilePath} has {elements.Count}.");
                continue;
            }

            for (int i = 0; i < elements.Count; i++)
            {
                if (GetAttribute(elements[i], "regex") is not { } pattern) continue;

                try
                {
                    rules[i] = new RegexWordHighlightingRule(pattern, rules[i]);
                }
                catch (ArgumentException ex)
                {
                    if (logger.IsWarn) logger.Warn($"Ignoring highlight-word regex '{pattern}' of {target.Name}: {ex.Message}");
                }
            }
        }
    }

    /// <returns>The <c>highlight-word</c> elements of each named target that has one with <c>regex</c>, in document order.</returns>
    private static Dictionary<string, List<XElement>> ReadWordHighlightingRules(string configFilePath)
    {
        Dictionary<string, List<XElement>> rulesByTarget = [with(StringComparer.Ordinal)];
        foreach (XElement target in XDocument.Load(configFilePath).Descendants())
        {
            if (!IsNamed(target, "target") || GetAttribute(target, "name") is not { } name) continue;

            List<XElement> rules = [];
            bool hasRegex = false;
            foreach (XElement rule in target.Elements())
            {
                if (!IsNamed(rule, "highlight-word")) continue;

                rules.Add(rule);
                hasRegex |= GetAttribute(rule, "regex") is not null;
            }

            if (hasRegex) rulesByTarget[name] = rules;
        }

        return rulesByTarget;
    }

    // NLog matches element and attribute names case-insensitively.
    private static bool IsNamed(XElement element, string name) =>
        string.Equals(element.Name.LocalName, name, StringComparison.OrdinalIgnoreCase);

    private static string? GetAttribute(XElement element, string name)
    {
        foreach (XAttribute attribute in element.Attributes())
        {
            if (string.Equals(attribute.Name.LocalName, name, StringComparison.OrdinalIgnoreCase)) return attribute.Value;
        }

        return null;
    }

    /// <summary>Returns the logger for errors that end the process.</summary>
    /// <remarks>
    /// Reuses the configured <see cref="NLogManager"/> so the errors reach the configured log file: setting up another
    /// one retargets the shared file target to its own file. A default <c>nethermind.log</c> setup is created only when
    /// none has been configured yet, and <paramref name="fallback"/> is returned when that fails.
    /// </remarks>
    internal static ILogger GetCriticalLogger(ILogger fallback)
    {
        if (Nethermind.Logging.Static.LogManager is NLogManager configured)
            return configured.GetClassLogger<Program>();

        try
        {
            return new NLogManager("nethermind.log").GetClassLogger<Program>();
        }
        catch
        {
            if (fallback.IsWarn) fallback.Warn("File logging failed. Using console logging.");

            return fallback;
        }
    }

    /// <remarks>
    /// <c>autoReload</c> on <c>NLog.config</c> replaces the whole configuration, discarding everything applied in code.
    /// NLog invokes <see cref="LogManager.ConfigurationChanged"/> handlers in subscription order once the reloaded
    /// configuration is live, so subscribing each override where startup applies it makes a reload replay the startup
    /// sequence, with the <c>NLogManager</c> restoring the log file and <c>Init.LogRules</c> in between. A handler
    /// subscribed later, such as the <c>NLogManager</c> created for a critical error, runs after all of them, so no
    /// step relies on running last. Within this handler, each step's failure is logged on its own, so it neither skips the
    /// handler's remaining steps nor escapes into NLog's reload. Shutdown raises the event without a configuration, which is left alone.
    /// </remarks>
    private static IDisposable ReapplyOnReload(ILogger logger, params Action[] steps)
    {
        void OnConfigurationChanged(object? sender, LoggingConfigurationChangedEventArgs args)
        {
            if (args.ActivatedConfiguration is null) return;

            foreach (Action step in steps)
            {
                try
                {
                    step();
                }
                catch (Exception ex)
                {
                    if (logger.IsError) logger.Error("Failed to reapply a logging override after the NLog configuration changed.", ex);
                }
            }
        }

        LogManager.ConfigurationChanged += OnConfigurationChanged;
        return new Reactive.AnonymousDisposable(() => LogManager.ConfigurationChanged -= OnConfigurationChanged);
    }

    public static void ConfigureSeqBufferTarget(
        string url = "http://localhost:5341",
        string apiKey = "",
        string minLevel = "Off")
    {
        LoggingConfiguration? loggingConfiguration = LogManager.Configuration;
        if (loggingConfiguration is not null)
        {
            if (loggingConfiguration.AllTargets is not null)
            {
                foreach (SeqTarget target in loggingConfiguration.AllTargets.OfType<SeqTarget>())
                {
                    target.ApiKey = apiKey;
                    target.ServerUrl = url;
                    foreach (LoggingRule? rule in loggingConfiguration.LoggingRules)
                    {
                        foreach (Target? ruleTarget in rule.Targets)
                        {
                            if (ruleTarget.Name == "seq" && rule.LoggerNamePattern == "*")
                            {
                                rule.EnableLoggingForLevels(LogLevel.FromString(minLevel), LogLevel.Fatal);
                            }
                        }
                    }
                }
            }

            // // // re-initialize single target
            loggingConfiguration.AllTargets?.OfType<SeqTarget>().ForEach(static t => t.Dispose());
            LogManager.ReconfigExistingLoggers();
        }
    }

    public static void ClearSeqTarget()
    {
        LoggingConfiguration? loggingConfiguration = LogManager.Configuration;
        loggingConfiguration?.RemoveTarget("seq");
    }

    public static void ConfigureLogLevels(string logLevel)
    {
        LogLevel nLogLevel = logLevel.ToUpperInvariant() switch
        {
            "OFF" => LogLevel.Off,
            "ERROR" => LogLevel.Error,
            "WARN" => LogLevel.Warn,
            "INFO" => LogLevel.Info,
            "DEBUG" => LogLevel.Debug,
            "TRACE" => LogLevel.Trace,
            _ => LogLevel.Info
        };

        //Console.WriteLine($"Enabling log level override: {logLevel.ToUpperInvariant()}");

        // There are some rules for which we don't want to override the log level
        // but instead preserve the original config defined in the 'NLog.config' file
        string[] ignoredRuleNames =
        {
            "JsonWebAPI*",
            "JsonWebAPI.Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService",
        };
        foreach (LoggingRule rule in LogManager.Configuration!.LoggingRules)
        {
            if (ignoredRuleNames.Contains(rule.LoggerNamePattern)) { continue; }

            foreach (Target ruleTarget in rule.Targets)
            {
                if (ruleTarget.Name != "seq")
                {
                    //Console.WriteLine($"{ruleTarget.Name} TEST");
                    rule.DisableLoggingForLevels(LogLevel.Trace, nLogLevel);
                    rule.EnableLoggingForLevels(nLogLevel, LogLevel.Off);
                }
            }
        }

        LogManager.ReconfigExistingLoggers();
    }
}
