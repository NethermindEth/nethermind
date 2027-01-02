// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NLog.Common;
using NLog.Config;
using NLog.Targets;
using NLog.Targets.Wrappers;
using Level = NLog.LogLevel;

namespace Nethermind.Logging.NLog;

public partial class NLogManager : ILogManager, IDisposable
{
    private const string DefaultFileTargetName = "file-async_wrapped";
    private const string DefaultFolder = "logs";
    private const string SeqTargetName = "seq";

    /// <summary>
    /// The constructor to use when the configuration is not yet initialized.
    /// </summary>
    public NLogManager() { /* Log in temp dir? */ }

    public NLogManager(string logFileName, string? logDirectory = null, string? logRules = null)
    {
        Setup(logFileName, logDirectory, logRules);
        // Required since 'NLog.config' could change during runtime, we need to re-apply the configuration.
        // Shutdown raises the event without a configuration; reading LogManager.Configuration then would load NLog.config again.
        _logManagerOnConfigurationChanged = (sender, args) =>
        {
            if (args.ActivatedConfiguration is not null) Setup(logFileName, logDirectory, logRules);
        };
        LogManager.ConfigurationChanged += _logManagerOnConfigurationChanged;
        Static.LogManager = this;
    }

    private static void Setup(string logFileName, string? logDirectory = null, string? logRules = null)
    {
        logDirectory = SetupLogDirectory(logDirectory);
        SetupLogFile(logFileName, logDirectory);
        SetupLogRules(logRules);
        LogManager.ReconfigExistingLoggers();
    }

    private static void SetupLogFile(string logFileName, string logDirectory)
    {
        if (LogManager.Configuration?.AllTargets is { } allTargets)
        {
            foreach (FileTarget target in allTargets.OfType<FileTarget>())
            {
                string fileNameToUse = (target.Name == DefaultFileTargetName) ? logFileName : target.FileName.Render(LogEventInfo.CreateNullEvent());
                bool archiveFollowsFileName = target.ArchiveFileName is null || ReferenceEquals(target.ArchiveFileName, target.FileName);
                target.FileName = !Path.IsPathFullyQualified(fileNameToUse) ? Path.GetFullPath(Path.Combine(logDirectory, fileNameToUse)) : fileNameToUse;
                // Without an archive file name, NLog 6 archives by moving on to a new active file, so the log file name would keep changing.
                if (archiveFollowsFileName) target.ArchiveFileName = target.FileName;
            }
        }
    }

    private static string SetupLogDirectory(string? logDirectory)
    {
        logDirectory = (string.IsNullOrEmpty(logDirectory) ? DefaultFolder : logDirectory).GetApplicationResourcePath();
        if (!Directory.Exists(logDirectory))
        {
            Directory.CreateDirectory(logDirectory);
        }

        return logDirectory;
    }

    private static readonly ConcurrentDictionary<string, ILogger> s_namedLoggers = new();
    private static readonly Func<string, ILogger> s_namedLoggerBuilder = BuildNamedLogger;
    private readonly EventHandler<LoggingConfigurationChangedEventArgs>? _logManagerOnConfigurationChanged;

    private static ILogger BuildLogger(Type type)
        => new(new NLogLogger(type));
    private static ILogger BuildNamedLogger(string loggerName)
        => new(new NLogLogger(loggerName));

    public ILogger GetLogger(string loggerName) => s_namedLoggers.GetOrAdd(loggerName, s_namedLoggerBuilder);

    public void SetGlobalVariable(string name, object? value) =>
        GlobalDiagnosticsContext.Set(name, value is string text ? IpMasker.MaskIfEnabled(text) : value);

    private static void SetupLogRules(string? logRules)
    {
        //Add rules here for e.g. 'JsonRpc.*: Warn; Block.*: Error;',
        if (logRules is not null)
        {
            if (LogManager.Configuration?.LoggingRules is not { } configurationLoggingRules)
            {
                InternalLogger.Warn("Ignoring Init.LogRules '{0}': there is no NLog configuration.", logRules);
                return;
            }

            lock (configurationLoggingRules)
            {
                Target[] targets = GetTargets(configurationLoggingRules);
                if (targets.Length == 0)
                {
                    InternalLogger.Warn("Ignoring Init.LogRules '{0}': the NLog configuration has no target other than '{1}'.", logRules, SeqTargetName);
                    return;
                }

                IEnumerable<LoggingRule> loggingRules = ParseRules(logRules, targets);
                foreach (LoggingRule loggingRule in loggingRules)
                {
                    RemoveOverriddenRules(configurationLoggingRules, loggingRule);
                    configurationLoggingRules.Add(loggingRule);
                }
            }
        }
    }

    /// <remarks>
    /// Excludes anything that reaches the seq target: its floor is <c>Seq.MinLevel</c>, which the runner's
    /// <c>NLogConfigurator</c> applies only to a catch-all ("*") rule whose target is named <c>seq</c> so that
    /// <c>NLog.config</c> can still opt a single namespace into seq with an explicit <c>writeTo="seq"</c> rule
    /// (#4835). A rule synthesised from <c>Init.LogRules</c> that fanned out to seq would bypass that floor
    /// (#6911), and removing a seq-writing rule as "overridden" would leave seq with no rule at all.
    /// A group target such as <c>all</c> is descended into rather than excluded whole, so a configuration
    /// whose only route to console and file is that group still has <c>Init.LogRules</c> applied; where such
    /// a group rule is not <c>final</c>, both its own delivery and the synthesised rule's reach those targets,
    /// so any level they share is written twice. Give that group rule <c>final="true"</c> to clear it; do not
    /// suppress the duplication here instead, since ordering the synthesised rule ahead of a
    /// <c>final="true"</c> group rule would also block the group's own seq delivery for that namespace,
    /// reopening the inverse of #6911.
    /// </remarks>
    private static Target[] GetTargets(IList<LoggingRule> configurationLoggingRules) =>
        configurationLoggingRules.SelectMany(static r => r.Targets).SelectMany(static t => NonSeqTargets(t, [])).Distinct().ToArray();

    /// <remarks>
    /// A wrapper is unwrapped only to look for a group behind it; its contents are never yielded, since the
    /// targets inside the seq wrapper chain are unnamed and would slip past the name check.
    /// <paramref name="visited"/> bounds the walk the way <see cref="WritesToSeq(Target, HashSet{Target})"/> does.
    /// It records what has been yielded or accounted for, so the unwrap below keeps its own set: a target
    /// merely passed through on the way to a group can still be a group member in its own right.
    /// </remarks>
    private static IEnumerable<Target> NonSeqTargets(Target target, HashSet<Target> visited)
    {
        if (!visited.Add(target))
        {
            yield break;
        }

        if (!WritesToSeq(target))
        {
            yield return target;
            yield break;
        }

        Target inner = target;
        HashSet<Target> chain = [];
        while (inner is WrapperTargetBase wrapper && wrapper.WrappedTarget is not null && chain.Add(wrapper.WrappedTarget))
        {
            inner = wrapper.WrappedTarget;
        }

        if (inner is CompoundTargetBase compound)
        {
            foreach (Target member in compound.Targets)
            {
                foreach (Target nonSeq in NonSeqTargets(member, visited))
                {
                    yield return nonSeq;
                }
            }
        }
    }

    /// <remarks>
    /// Never removes a rule that writes to seq, for the same reason <see cref="GetTargets"/> excludes it from
    /// the targets a synthesised rule can use — dropping it as "overridden" would leave seq with no rule at all.
    /// A surviving rule keeps its own levels and targets, so <c>Init.LogRules</c> cannot lower a namespace
    /// that <c>NLog.config</c> already routes to seq, directly or through a group such as <c>all</c>, and a
    /// <c>final="true"</c> rule of that shape suppresses the synthesised rule on the levels it covers itself.
    /// That matches the node's behaviour with no <c>Init.LogRules</c> set: for those namespaces the config
    /// file is authoritative.
    /// </remarks>
    private static void RemoveOverriddenRules(IList<LoggingRule> configurationLoggingRules, LoggingRule loggingRule)
    {
        for (int j = 0; j < configurationLoggingRules.Count;)
        {
            LoggingRule existing = configurationLoggingRules[j];
            if (MatchesExistingRule(loggingRule, existing.LoggerNamePattern) && !existing.Targets.Any(WritesToSeq))
            {
                configurationLoggingRules.RemoveAt(j);
            }
            else
            {
                j++;
            }
        }
    }

    private static bool MatchesExistingRule(LoggingRule rule, string pattern)
    {
        // NameMatches treats its argument as a logger name. "Worker?" matches the '*' in
        // "Worker*" even though the latter also covers "Worker", so only replace identical patterns here.
        if (rule.LoggerNamePattern.Contains('?') && pattern.Contains('*'))
        {
            return rule.LoggerNamePattern == pattern;
        }

        return rule.NameMatches(pattern);
    }

    private static bool WritesToSeq(Target target) => WritesToSeq(target, []);

    /// <remarks>
    /// <paramref name="visited"/> bounds the walk: NLog drops a target cycle declared in XML, but a
    /// configuration assembled in code can hold one, and re-entering it would overflow the stack.
    /// </remarks>
    private static bool WritesToSeq(Target target, HashSet<Target> visited) =>
        target.Name == SeqTargetName || visited.Add(target) && target switch
        {
            WrapperTargetBase wrapper => wrapper.WrappedTarget is not null && WritesToSeq(wrapper.WrappedTarget, visited),
            CompoundTargetBase compound => compound.Targets.Any(t => WritesToSeq(t, visited)),
            _ => false
        };

    private static IEnumerable<LoggingRule> ParseRules(string logRules, Target[] targets)
    {
        string[] rules = logRules.Split(";", StringSplitOptions.RemoveEmptyEntries);
        foreach (string rule in rules)
        {
            string loggerNamePattern;
            Level logLevel;
            try
            {
                string[] ruleBreakdown = rule.Split(":");
                if (ruleBreakdown.Length == 2)
                {
                    loggerNamePattern = ruleBreakdown[0].Trim();
                    logLevel = Level.FromString(ruleBreakdown[1].Trim());
                }
                else
                {
                    throw new ArgumentException($"Invalid rule '{rule}' in InitConfig.LogRules '{logRules}'");
                }
            }
            catch (ArgumentException e)
            {
                throw new ArgumentException($"Invalid rule '{rule}' in InitConfig.LogRules '{logRules}'", e);
            }

            yield return CreateLoggingRule(targets, logLevel, loggerNamePattern);
        }
    }

    private static LoggingRule CreateLoggingRule(Target[] targets, Level level, string loggerNamePattern)
    {
        LoggingRule loggingRule = new(loggerNamePattern, level, Level.Fatal, targets[0]);
        for (int i = 1; i < targets.Length; i++)
        {
            loggingRule.Targets.Add(targets[i]);
        }

        return loggingRule;
    }

    /// <summary>Waits until the asynchronous targets have written what is logged so far, for at most <paramref name="timeout"/>.</summary>
    /// <remarks>The timeout does not cover the lock that NLog takes first, which a shutdown or a configuration change can hold for longer.</remarks>
    public static void Flush(TimeSpan timeout) => LogManager.Flush(timeout);

    public static void Shutdown() => LogManager.Shutdown();

    public void Dispose() => LogManager.ConfigurationChanged -= _logManagerOnConfigurationChanged;

    private static class TypedLogger<T>
    {
        public static ILogger Logger { get; } = BuildLogger(typeof(T));
    }
}
