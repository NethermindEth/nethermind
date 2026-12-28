// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NLog.Common;
using NLog.Config;
using NLog.Targets;
using NLog.Targets.Wrappers;
using NUnit.Framework;
using Level = NLog.LogLevel;

namespace Nethermind.Logging.NLog.Test
{
    [TestFixture]
    public class NLogManagerTests
    {
        /// <remarks>
        /// Every test in this fixture mutates the ambient <see cref="LogManager.Configuration"/>, so each one
        /// starts from a freshly loaded copy of the shipped config rather than from whatever its predecessor left.
        /// </remarks>
        [SetUp]
        public void SetUp()
        {
            SensitiveLogMasking.Enabled = false;
            LogManager.Configuration = ShippedConfiguration();
        }

        [TearDown]
        public void TearDown() => SensitiveLogMasking.Enabled = false;

        [Test]
        public void Info_masks_only_marked_interpolated_values([Values] bool maskSensitiveData)
        {
            MemoryTarget target = new() { Layout = "${message}" };
            LogManager.Configuration = ConfigurationWith(new LoggingRule("*", Level.Info, target));
            using NLogManager manager = new("test");
            ILogger logger = manager.GetLogger("SensitiveLogTests");
            SensitiveLogMasking.Enabled = maskSensitiveData;

            string endpoint = "192.0.2.42:30303";
            logger.Info($"Peer {endpoint:hide} on port {42:D5}");
            logger.Info($"Peer {endpoint,24:hide}");
            ReadOnlySpan<char> endpointSpan = endpoint.AsSpan();
            logger.Info($"Span {endpointSpan:hide}");
            logger.Info($"Aligned span {endpointSpan,24:hide}");
            string alreadyFormatted = $"Already formatted {endpoint}";
            logger.Info(alreadyFormatted);

            string displayedEndpoint = maskSensitiveData ? "[redacted]" : endpoint;
            Assert.That(target.Logs, Is.EqualTo(new[]
            {
                $"Peer {displayedEndpoint} on port 00042",
                $"Peer {displayedEndpoint,24}",
                $"Span {displayedEndpoint}",
                $"Aligned span {displayedEndpoint,24}",
                $"Already formatted {endpoint}"
            }));
        }

        [Test]
        public void Other_log_levels_mask_marked_interpolated_values([Values] bool maskSensitiveData)
        {
            MemoryTarget target = new() { Layout = "${level}|${message}" };
            LogManager.Configuration = ConfigurationWith(new LoggingRule("*", Level.Trace, target));
            using NLogManager manager = new("test");
            ILogger logger = manager.GetLogger("SensitiveLogLevelsTests");
            SensitiveLogMasking.Enabled = maskSensitiveData;

            string endpoint = "192.0.2.42:30303";
            logger.Trace($"Peer {endpoint:hide}");
            logger.Warn($"Peer {endpoint:hide} " + $"port {42:D5} " + $"protocol {"eth"}");
            logger.Debug($"Peer {endpoint:hide}");
            logger.Warn($"Peer {endpoint,24:hide}");
            Guid peerId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
            logger.Warn($"Peer ID {peerId:hide}");
            logger.Error($"Peer {endpoint:hide}");
            logger.Error($"Peer {endpoint:hide}", new InvalidOperationException("failure"));
            logger.DebugError($"Peer {endpoint:hide}");
            logger.DebugWarn($"Peer {endpoint:hide}");
            logger.TraceError($"Peer {endpoint:hide}");
            logger.TraceWarn($"Peer {endpoint:hide}");

            string displayedEndpoint = maskSensitiveData ? "[redacted]" : endpoint;
            Assert.That(target.Logs, Is.EqualTo(new[]
            {
                $"Trace|Peer {displayedEndpoint}",
                $"Warn|Peer {displayedEndpoint} port 00042 protocol eth",
                $"Debug|Peer {displayedEndpoint}",
                $"Warn|Peer {displayedEndpoint,24}",
                $"Warn|Peer ID {(maskSensitiveData ? "[redacted]" : peerId.ToString())}",
                $"Error|Peer {displayedEndpoint}",
                $"Error|Peer {displayedEndpoint}",
                $"Error|DEBUG/ERROR: Peer {displayedEndpoint}",
                $"Warn|DEBUG/WARN: Peer {displayedEndpoint}",
                $"Error|TRACE/ERROR: Peer {displayedEndpoint}",
                $"Warn|TRACE/WARN: Peer {displayedEndpoint}"
            }));
        }

        [Test]
        public void SafeUrl_never_exposes_credentials_or_request_path([Values] bool maskSensitiveData)
        {
            SensitiveLogMasking.Enabled = maskSensitiveData;
            const string url = "https://user:password@example.org:8545/private?token=secret";
            string expected = maskSensitiveData ? "[redacted]" : "https://example.org:8545";

            using (Assert.EnterMultipleScope())
            {
                Assert.That(SensitiveLogMasking.SafeUrl(url), Is.EqualTo(expected));
                Assert.That(SensitiveLogMasking.SafeUrl(new Uri(url)), Is.EqualTo(expected));
                Assert.That(SensitiveLogMasking.SafeUrl("https://example.org/era/mainnet/"),
                    Is.EqualTo(maskSensitiveData ? "[redacted]" : "https://example.org"));
                Assert.That(SensitiveLogMasking.SafeUrl("https://example.org/api-key/secret?token=secret"),
                    Is.EqualTo(maskSensitiveData ? "[redacted]" : "https://example.org"));
                Assert.That(SensitiveLogMasking.SafeUrl("not a URL"), Is.EqualTo("[redacted]"));
            }
        }

        [Test]
        public void Interpolation_skips_values_when_level_is_disabled()
        {
            MemoryTarget target = new() { Layout = "${message}" };
            LogManager.Configuration = ConfigurationWith(new LoggingRule("OtherLogger", Level.Trace, target));
            using NLogManager manager = new("test");
            ILogger logger = manager.GetLogger("DisabledSensitiveLogTests");
            int evaluated = 0;

            logger.Info($"Peer {GetEndpoint():hide}");
            logger.Debug($"Peer {GetEndpoint():hide}");
            logger.Trace($"Peer {GetEndpoint():hide}");
            logger.Warn($"Peer {GetEndpoint():hide}");
            logger.Error($"Peer {GetEndpoint():hide}");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(evaluated, Is.Zero);
                Assert.That(target.Logs, Is.Empty);
            }

            string GetEndpoint()
            {
                evaluated++;
                return "192.0.2.42:30303";
            }
        }

        [Test]
        public void Logger_name_is_set_to_full_class_name()
        {
            using NLogManager manager = new("test", null);
            NLogLogger logger = (NLogLogger)manager.GetClassLogger<NLogManagerTests>().UnderlyingLogger;
            Assert.That(logger.Name, Is.EqualTo(GetType().FullName!.Replace("Nethermind.", string.Empty)));
        }

        [Test]
        public void Create_defines_rules_correctly()
        {
            void CheckRules(string[] rules, bool shouldExist)
            {
                for (int i = 0; i < rules.Length; i++)
                {
                    IEnumerable<LoggingRule> foundRules = LogManager.Configuration!.LoggingRules.Where(r => r.LoggerNamePattern == rules[i]);
                    if (shouldExist)
                    {
                        Assert.That(foundRules, Is.Not.Empty);
                    }
                    else
                    {
                        Assert.That(foundRules, Is.Empty);
                    }
                }

            }

            string[] rulePatterns = { "Abc.*", "Cdf.efg" };
            CheckRules(rulePatterns, false);
            string logRules = string.Join(";", rulePatterns.Select(r => $"{r}:Warn"));
            using (new NLogManager("test", null, logRules)) { }
            CheckRules(rulePatterns, true);
        }

        [Test]
        public void Create_removes_overwritten_rules()
        {
            using (new NLogManager("test", null, "*:Error")) { }

            // Every shipped rule that does not reach seq matches "*" and is replaced by the synthesised one,
            // so exactly one non-seq rule is left however many rules NLog.config grows.
            LoggingRule seqRule = LogManager.Configuration!.LoggingRules.Single(r => r.Targets.Any(t => t.Name == "seq"));
            LoggingRule synthesisedRule = LogManager.Configuration.LoggingRules.Single(r => r.Targets.All(t => t.Name != "seq"));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(seqRule.LoggerNamePattern, Is.EqualTo("*"));
                Assert.That(seqRule.Targets.Select(t => t.Name), Is.EqualTo(new[] { "seq" }));

                Assert.That(synthesisedRule.LoggerNamePattern, Is.EqualTo("*"));
                Assert.That(synthesisedRule.Targets.Select(t => t.Name), Does.Not.Contain("seq"));
                Assert.That(synthesisedRule.IsLoggingEnabledForLevel(global::NLog.LogLevel.Trace), Is.False);
                Assert.That(synthesisedRule.IsLoggingEnabledForLevel(global::NLog.LogLevel.Debug), Is.False);
                Assert.That(synthesisedRule.IsLoggingEnabledForLevel(global::NLog.LogLevel.Info), Is.False);
                Assert.That(synthesisedRule.IsLoggingEnabledForLevel(global::NLog.LogLevel.Warn), Is.False);
                Assert.That(synthesisedRule.IsLoggingEnabledForLevel(global::NLog.LogLevel.Error), Is.True);
                Assert.That(synthesisedRule.IsLoggingEnabledForLevel(global::NLog.LogLevel.Fatal), Is.True);
            }
        }

        [TestCase("Outer+Inner:Warn", "Outer+Inner", "OuterInner")]
        [TestCase("Worker?:Warn", "Worker1", "Worker")]
        public void Init_LogRules_override_only_matching_logger_names(string logRules, string matchingName, string otherName)
        {
            MemoryTarget target = new() { Layout = "${message}" };
            LogManager.Configuration = ConfigurationWith(
                new LoggingRule(matchingName, Level.Info, target),
                new LoggingRule(otherName, Level.Info, target));
            using NLogManager manager = new("test", logRules: logRules);

            Logger logger = LogManager.GetLogger(matchingName);
            logger.Info("filtered");
            logger.Warn("warning");
            LogManager.GetLogger(otherName).Info("unaffected");

            Assert.That(target.Logs, Is.EqualTo(new[] { "warning", "unaffected" }));
        }

        [TestCase("Worker*", "Worker?:Warn", "Worker", true)]
        [TestCase("Worker*AA", "Worker?A*:Warn", "WorkerXXAA", true)]
        [TestCase("Worker?*", "Worker?*:Warn", "Worker1", false)]
        public void Init_LogRules_with_question_marks_preserve_distinct_star_patterns(
            string pattern, string logRules, string loggerName, bool infoEnabled)
        {
            LogManager.Configuration = ConfigurationWith(new LoggingRule(pattern, Level.Info, new MemoryTarget()));
            using NLogManager manager = new("test", logRules: logRules);

            Assert.That(LogManager.GetLogger(loggerName).IsInfoEnabled, Is.EqualTo(infoEnabled));
        }

        [Test]
        public void Log_rules_do_not_write_to_seq_target()
        {
            using (new NLogManager("test", null, "Synchronization.*:Trace"))
            {
                LoggingRule rule = LogManager.Configuration!.LoggingRules.Single(r => r.LoggerNamePattern == "Synchronization.*");
                string[] targetNames = rule.Targets.Select(t => t.Name).ToArray();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(targetNames, Does.Not.Contain("seq"));
                    Assert.That(targetNames, Does.Contain("file-async"));
                    Assert.That(targetNames, Does.Contain("auto-colored-console-async"));
                }
            }
        }

        [Test]
        public void Shutdown_does_not_load_the_configuration_again()
        {
            try
            {
                using (new NLogManager("test", null, "Abc.*:Warn"))
                {
                    NLogManager.Shutdown();

                    Assert.That(LogManager.Configuration, Is.Null);
                }
            }
            finally
            {
                LogManager.Configuration = ShippedConfiguration();
            }
        }

        [Test]
        public void Init_LogRules_are_ignored_without_a_configuration()
        {
            TextWriter previousWriter = InternalLogger.LogWriter!;
            Level previousLevel = InternalLogger.LogLevel;
            using StringWriter internalLog = new();
            try
            {
                NLogManager.Shutdown();
                Assert.That(LogManager.Configuration, Is.Null, "precondition");

                InternalLogger.LogWriter = internalLog;
                InternalLogger.LogLevel = Level.Warn;

                Assert.DoesNotThrow(() => new NLogManager("test", null, "Abc.*:Warn").Dispose());
            }
            finally
            {
                InternalLogger.LogWriter = previousWriter;
                InternalLogger.LogLevel = previousLevel;
                LogManager.Configuration = ShippedConfiguration();
            }

            Assert.That(internalLog.ToString(), Does.Contain("Ignoring Init.LogRules 'Abc.*:Warn': there is no NLog configuration."));
        }

        [Test]
        public void Log_file_keeps_its_name_when_archived()
        {
            string directory = Path.Combine(Path.GetTempPath(), $"{nameof(NLogManagerTests)}-{Guid.NewGuid():N}");
            try
            {
                using (new NLogManager("test.log", directory))
                {
                    foreach (FileTarget target in LogManager.Configuration!.AllTargets.OfType<FileTarget>()) target.ArchiveAboveSize = 1;
                    Logger logger = LogManager.GetLogger("Test");
                    logger.Info("first");
                    LogManager.Flush();
                    logger.Info("second");
                    LogManager.Flush();
                }

                LogManager.Configuration = ShippedConfiguration();
                Assert.That(File.ReadAllText(Path.Combine(directory, "test.log")), Does.Contain("second").And.Not.Contain("first"));
            }
            finally
            {
                LogManager.Configuration = ShippedConfiguration();
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            }
        }

        [Test]
        public void Archive_file_name_follows_a_later_log_file_name()
        {
            string directory = Path.Combine(Path.GetTempPath(), $"{nameof(NLogManagerTests)}-{Guid.NewGuid():N}");
            try
            {
                using (new NLogManager("a.log", directory))
                using (new NLogManager("b.log", directory))
                {
                    FileTarget target = LogManager.Configuration!.AllTargets.OfType<FileTarget>().Single(t => t.Name == "file-async_wrapped");
                    Assert.That(target.ArchiveFileName!.Render(LogEventInfo.CreateNullEvent()), Is.EqualTo(Path.GetFullPath(Path.Combine(directory, "b.log"))));
                }
            }
            finally
            {
                LogManager.Configuration = ShippedConfiguration();
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            }
        }

        /// <summary>Loads the linked <c>NLog.config</c> into a fresh configuration.</summary>
        private static LoggingConfiguration ShippedConfiguration() =>
            new XmlLoggingConfiguration(Path.Combine(AppContext.BaseDirectory, "NLog.config"));

        private static LoggingConfiguration ConfigurationWith(params LoggingRule[] rules)
        {
            LoggingConfiguration configuration = new();
            foreach (LoggingRule rule in rules)
            {
                configuration.LoggingRules.Add(rule);
            }

            return configuration;
        }

        [TestCase("*:Warn", false, TestName = "Seq_writing_rules_survive_Init_LogRules(catch_all_override)")]
        [TestCase("Network.*:Trace", true, TestName = "Seq_writing_rules_survive_Init_LogRules(overlapping_namespace_override)")]
        public void Seq_writing_rules_survive_Init_LogRules(string logRules, bool fileRuleSurvives)
        {
            MemoryTarget seq = new() { Name = "seq" };
            MemoryTarget file = new() { Name = "file" };
            LoggingRule seqCatchAll = new("*", Level.Trace, Level.Fatal, seq);
            LoggingRule seqNetwork = new("Network.*", Level.Trace, Level.Fatal, seq);
            LoggingRule fileCatchAll = new("*", Level.Trace, Level.Fatal, file);
            LogManager.Configuration = ConfigurationWith(seqCatchAll, seqNetwork, fileCatchAll);

            using (new NLogManager("test", null, logRules))
            {
                IList<LoggingRule> rules = LogManager.Configuration.LoggingRules;
                // The synthesised rule shares its pattern with a pre-set seq rule in the catch-all case,
                // so it is identified by not writing to seq as well as by pattern.
                string expectedPattern = logRules.Split(':')[0];
                LoggingRule synthesised = rules.Single(r => r.LoggerNamePattern == expectedPattern && r.Targets.All(t => t.Name != "seq"));

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(rules, Does.Contain(seqCatchAll));
                    Assert.That(rules, Does.Contain(seqNetwork));
                    Assert.That(seqCatchAll.Targets.Select(t => t.Name), Is.EqualTo(new[] { "seq" }));
                    Assert.That(seqNetwork.Targets.Select(t => t.Name), Is.EqualTo(new[] { "seq" }));
                    Assert.That(seqCatchAll.IsLoggingEnabledForLevel(Level.Trace), Is.True);
                    Assert.That(seqNetwork.IsLoggingEnabledForLevel(Level.Trace), Is.True);
                    Assert.That(synthesised.Targets.Select(t => t.Name), Does.Not.Contain("seq"));
                    Assert.That(rules.Contains(fileCatchAll), Is.EqualTo(fileRuleSurvives));
                }
            }
        }

        /// <remarks>
        /// The two shapes a target can reach seq through, built per test rather than shared, since NLog
        /// closes a target graph when the configuration holding it is replaced.
        /// </remarks>
        private static IEnumerable<TestCaseData> SeqReachingTargets()
        {
            yield return new TestCaseData((Func<Target, Target, Target>)((seq, file) =>
            {
                SplitGroupTarget all = new() { Name = "all" };
                all.Targets.Add(seq);
                all.Targets.Add(file);
                return all;
            }), "all")
            { TestName = "Group containing seq" };

            yield return new TestCaseData(
                (Func<Target, Target, Target>)((seq, _) => new BufferingTargetWrapper("seq-buffer", seq)),
                "seq-buffer")
            { TestName = "Wrapper around seq" };
        }

        [TestCaseSource(nameof(SeqReachingTargets))]
        public void Seq_reaching_target_is_excluded_when_walked(Func<Target, Target, Target> buildSeqReaching, string excludedName)
        {
            MemoryTarget seq = new() { Name = "seq" };
            MemoryTarget file = new() { Name = "file" };
            LogManager.Configuration = ConfigurationWith(
                new LoggingRule("*", Level.Trace, Level.Fatal, buildSeqReaching(seq, file)),
                new LoggingRule("*", Level.Trace, Level.Fatal, file));

            using (new NLogManager("test", null, "Synchronization.*:Trace"))
            {
                LoggingRule synthesised = LogManager.Configuration.LoggingRules.Single(r => r.LoggerNamePattern == "Synchronization.*");
                string[] targetNames = synthesised.Targets.Select(t => t.Name).ToArray();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(targetNames, Does.Not.Contain(excludedName));
                    Assert.That(targetNames, Does.Not.Contain("seq"));
                    Assert.That(targetNames, Does.Contain("file"));
                }
            }
        }

        // Contrived - it takes a target literally named "seq" wrapping a sink that is also a sibling
        // member - but it is what keeps the unwrap walk from claiming a target on the yielding walk's
        // behalf, which would drop the only sink Init.LogRules could still reach.
        [Test]
        public void Group_member_reachable_through_the_seq_target_is_still_written_to()
        {
            MemoryTarget file = new() { Name = "file" };
            SplitGroupTarget all = new() { Name = "all" };
            all.Targets.Add(new BufferingTargetWrapper("seq", file));
            all.Targets.Add(file);
            LogManager.Configuration = ConfigurationWith(new LoggingRule("*", Level.Trace, Level.Fatal, all));

            using (new NLogManager("test", null, "Synchronization.*:Trace"))
            {
                LoggingRule? synthesised = LogManager.Configuration.LoggingRules.SingleOrDefault(r => r.LoggerNamePattern == "Synchronization.*");

                Assert.That(synthesised, Is.Not.Null);
                Assert.That(synthesised!.Targets.Select(t => t.Name), Does.Contain("file"));
            }
        }

        [Test]
        public void Rule_reaching_seq_through_a_group_is_not_overridden_by_Init_LogRules()
        {
            MemoryTarget seq = new() { Name = "seq" };
            MemoryTarget file = new() { Name = "file" };
            SplitGroupTarget all = new() { Name = "all" };
            all.Targets.Add(seq);
            all.Targets.Add(file);
            LoggingRule networkAll = new("Network.*", Level.Trace, Level.Fatal, all);
            LoggingRule fileCatchAll = new("*", Level.Trace, Level.Fatal, file);
            LogManager.Configuration = ConfigurationWith(networkAll, fileCatchAll);

            using (new NLogManager("test", null, "Network.*:Warn"))
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(LogManager.Configuration.LoggingRules, Does.Contain(networkAll));
                    Assert.That(networkAll.IsLoggingEnabledForLevel(Level.Trace), Is.True);
                }
            }
        }

        [Test]
        public void No_rule_synthesised_when_every_target_reaches_seq()
        {
            MemoryTarget seq = new() { Name = "seq" };
            LoggingRule seqCatchAll = new("*", Level.Trace, Level.Fatal, seq);
            LogManager.Configuration = ConfigurationWith(seqCatchAll);

            Assert.DoesNotThrow(() =>
            {
                using (new NLogManager("test", null, "Synchronization.*:Trace")) { }
            });

            Assert.That(LogManager.Configuration.LoggingRules.Any(r => r.LoggerNamePattern == "Synchronization.*"), Is.False);
        }

        [Test]
        public void Init_LogRules_that_cannot_be_applied_are_reported()
        {
            MemoryTarget seq = new() { Name = "seq" };
            LogManager.Configuration = ConfigurationWith(new LoggingRule("*", Level.Trace, Level.Fatal, seq));

            TextWriter previousWriter = InternalLogger.LogWriter!;
            Level previousLevel = InternalLogger.LogLevel;
            using StringWriter internalLog = new();
            InternalLogger.LogWriter = internalLog;
            InternalLogger.LogLevel = Level.Warn;
            try
            {
                using (new NLogManager("test", null, "Synchronization.*:Trace")) { }
            }
            finally
            {
                InternalLogger.LogWriter = previousWriter;
                InternalLogger.LogLevel = previousLevel;
            }

            Assert.That(internalLog.ToString(), Does.Contain("Synchronization.*:Trace"));
        }

        [Test]
        public void Target_graph_with_a_cycle_is_walked_once()
        {
            MemoryTarget file = new() { Name = "file" };
            MemoryTarget seq = new() { Name = "seq" };
            SplitGroupTarget cyclic = new() { Name = "cyclic" };
            cyclic.Targets.Add(file);
            cyclic.Targets.Add(seq);
            cyclic.Targets.Add(cyclic);
            LogManager.Configuration = ConfigurationWith(new LoggingRule("*", Level.Trace, Level.Fatal, cyclic));

            try
            {
                using (new NLogManager("test", null, "Synchronization.*:Trace"))
                {
                    LoggingRule synthesised = LogManager.Configuration.LoggingRules.Single(r => r.LoggerNamePattern == "Synchronization.*");
                    string[] targetNames = synthesised.Targets.Select(t => t.Name).ToArray();

                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(targetNames, Does.Contain("file"));
                        Assert.That(targetNames, Does.Not.Contain("seq"));
                    }
                }
            }
            finally
            {
                // NLog closes the outgoing configuration when the next one is installed, and closing a
                // target graph that still contains the cycle overflows the stack and kills the test host.
                cyclic.Targets.Remove(cyclic);
                LogManager.Configuration = new LoggingConfiguration();
            }
        }

        // Without final="true" the group rule's own Info-and-above delivery and the synthesised rule's
        // both reach `file`, so the Info level they share is written twice; `seq` gets it once either
        // way, since the synthesised rule excludes seq entirely.
        [TestCase(true, new[] { "Trace|raised", "Info|baseline" }, TestName = "Final group rule")]
        [TestCase(false, new[] { "Trace|raised", "Info|baseline", "Info|baseline" }, TestName = "Non-final group rule duplicates the shared level")]
        public void Init_LogRules_reach_the_non_seq_members_of_a_group_target(bool final, string[] expectedFileLogs)
        {
            MemoryTarget seq = new() { Name = "seq", Layout = "${level}|${message}" };
            MemoryTarget file = new() { Name = "file", Layout = "${level}|${message}" };
            SplitGroupTarget all = new() { Name = "all" };
            all.Targets.Add(seq);
            all.Targets.Add(file);
            LogManager.Configuration = ConfigurationWith(new LoggingRule("*", Level.Info, Level.Fatal, all) { Final = final });

            using (new NLogManager("test", null, "Synchronization.*:Trace"))
            {
                Logger logger = LogManager.GetLogger("Synchronization.Foo");
                logger.Trace("raised");
                logger.Info("baseline");
                LogManager.Flush();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(file.Logs, Is.EqualTo(expectedFileLogs));
                    Assert.That(seq.Logs, Is.EqualTo(new[] { "Info|baseline" }));
                }
            }
        }

        [Test]
        public void Group_target_of_the_shipped_config_contributes_no_target_of_its_own()
        {
            LoggingConfiguration configuration = ShippedConfiguration();
            Target all = configuration.FindTargetByName("all")!;
            configuration.LoggingRules.Add(new LoggingRule("Network.*", Level.Trace, Level.Fatal, all));
            LogManager.Configuration = configuration;

            using (new NLogManager("test", null, "Synchronization.*:Trace"))
            {
                LoggingRule synthesised = LogManager.Configuration.LoggingRules.Single(r => r.LoggerNamePattern == "Synchronization.*");

                // The group's members are the very targets the shipped catch-all rules already name, so
                // descending into it must neither add a target nor repeat one.
                Assert.That(synthesised.Targets.Select(t => t.Name), Is.EquivalentTo(new[] { "file-async", "auto-colored-console-async" }));
            }
        }
    }
}
