// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Logging;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Api.Extensions;

public class PluginLoader(string pluginPath, IFileSystem fileSystem, ILogger logger, params IReadOnlyList<Type> embedded) : IPluginLoader
{
    /// <summary>The plugin assemblies that releases since 1.31 shipped in the plugins directory and this one does not.</summary>
    /// <remarks>Extracting a release over an earlier one leaves them behind. A build that works with this version still loads.</remarks>
    private static readonly string[] RemovedPlugins = ["Nethermind.Optimism", "Nethermind.Shutter", "Nethermind.StateComposition"];

    private readonly List<Type> _pluginTypes = [];
    private readonly IFileSystem _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
    private readonly string _pluginsDirectory = pluginPath ?? throw new ArgumentNullException(nameof(pluginPath));
    private (string Directory, int? AssemblyCount)? _pendingDiagnostics;
    private readonly List<(string Plugin, Exception Error)> _loadErrors = [];

    public IEnumerable<Type> PluginTypes => _pluginTypes;

    public void Load()
    {
        if (logger.IsInfo) logger.Info("Loading embedded plugins");
        foreach (Type embeddedPlugin in embedded)
        {
            if (logger.IsInfo) logger.Info($"  Found plugin type {embeddedPlugin}");
            _pluginTypes.Add(embeddedPlugin);
        }

        string baseDir = string.Empty.GetApplicationResourcePath();
        string pluginAssembliesDir = _pluginsDirectory.GetApplicationResourcePath();
        _pendingDiagnostics = (pluginAssembliesDir, null);
        if (!_fileSystem.Directory.Exists(pluginAssembliesDir))
        {
            return;
        }

        string[] assemblies = _fileSystem.Directory.GetFiles(pluginAssembliesDir, "*.dll");
        _pendingDiagnostics = (pluginAssembliesDir, assemblies.Length);

        foreach (string assemblyName in assemblies)
        {
            string pluginAssembly = _fileSystem.Path.GetFileNameWithoutExtension(assemblyName);
            Assembly? assembly = null;

            try
            {
                if (logger.IsInfo) logger.Info($"Loading assembly {pluginAssembly}");
                assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyName);
                AssemblyLoadContext.Default.Resolving += (_, name) =>
                {
                    string fileName = name.Name + ".dll";
                    try
                    {
                        return AssemblyLoadContext.Default.LoadFromAssemblyPath(_fileSystem.Path.Combine(pluginAssembliesDir, fileName));
                    }
                    catch (FileNotFoundException)
                    {
                        return AssemblyLoadContext.Default.LoadFromAssemblyPath(_fileSystem.Path.Combine(baseDir, fileName));
                    }
                };

                bool isPlugin = false;
                foreach (Type type in assembly.GetExportedTypes().Where(t => !t.IsInterface))
                {
                    if (typeof(INethermindPlugin).IsAssignableFrom(type))
                    {
                        isPlugin = true;
                        if (!PluginTypes.Contains(type))
                        {
                            if (logger.IsInfo) logger.Info($"  Found plugin type {pluginAssembly}");
                            _pluginTypes.Add(type);
                        }
                    }
                }

                // A plugin can ship named configurations for --config, as configs/<name>.json resources.
                if (isPlugin)
                {
                    foreach (string configName in BuiltInConfigs.AddFrom(assembly))
                        if (logger.IsInfo) logger.Info($"  Found configuration {configName}");
                }
            }
            catch (Exception e)
            {
                if (assembly is not null && RemovedPlugins.Contains(pluginAssembly)) TypeDiscovery.Ignore(assembly);
                _loadErrors.Add((pluginAssembly, e));
            }
        }
    }

    /// <summary>Logs pending discovery diagnostics using the current masking setting.</summary>
    /// <remarks>Discovery precedes configuration. Flush after applying the configured masking policy, or with startup masking if configuration fails.</remarks>
    public void LogDiagnostics()
    {
        if (_pendingDiagnostics is not { } diagnostics) return;
        _pendingDiagnostics = null;

        if (diagnostics.AssemblyCount is null)
        {
            if (logger.IsWarn) logger.Warn($"Plugin assemblies folder {diagnostics.Directory:hide} was not found. Skipping.");
        }
        else if (diagnostics.AssemblyCount > 0)
        {
            if (logger.IsInfo) logger.Info($"Loading {diagnostics.AssemblyCount} plugin assemblies from {diagnostics.Directory:hide}");
        }

        foreach ((string plugin, Exception error) in _loadErrors)
        {
            if (RemovedPlugins.Contains(plugin))
            {
                if (logger.IsWarn) logger.Warn($"Skipped plugin {plugin}: it is no longer part of Nethermind, and {plugin}.dll in the plugins directory does not work with this version ({error.GetType().Name}). Delete the file, or replace it with a compatible build if you need the plugin.");
            }
            else
            {
                logger.Error($"Failed to load plugin {plugin}: {error.GetType().Name}", SensitiveLogMasking.Enabled ? null : error);
            }
        }
        _loadErrors.Clear();
    }

    public void OrderPlugins(IPluginConfig pluginConfig)
    {
        // A null order (e.g. --Plugin.PluginOrder null) is no order.
        string[] pluginOrder = pluginConfig.PluginOrder ?? [];
        Dictionary<string, int> pluginPriorities = new(pluginOrder.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < pluginOrder.Length; i++)
        {
            // A plugin's priority is its position, so a name listed twice has no single priority.
            if (!pluginPriorities.TryAdd(pluginOrder[i] + "plugin", i))
                throw new InvalidConfigurationException(
                    $"Plugin.{nameof(IPluginConfig.PluginOrder)} lists the plugin '{pluginOrder[i]}' more than once.",
                    ExitCodes.ForbiddenOptionValue);
        }

        CollectionsMarshal.AsSpan(_pluginTypes).Sort(new PluginPriorityComparer(pluginPriorities));
    }

    private readonly struct PluginPriorityComparer(Dictionary<string, int> priorities) : IComparer<Type>
    {
        private readonly Dictionary<string, int> _priorities = priorities;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(Type? firstPlugin, Type? secondPlugin)
        {
            // The IComparer<Type> signature requires nullable parameters but the only caller
            // is the sort over _pluginTypes, which is populated exclusively from non-null Type
            // instances. The `!` dereference is safe at this call site.
            bool firstHasPriority = _priorities.TryGetValue(firstPlugin!.Name, out int firstPriorityIndex);
            bool secondHasPriority = _priorities.TryGetValue(secondPlugin!.Name, out int secondPriorityIndex);

            return (firstHasPriority, secondHasPriority) switch
            {
                (true, true) => firstPriorityIndex.CompareTo(secondPriorityIndex),
                (true, false) => -1,
                (false, true) => 1,
                (false, false) => string.Compare(firstPlugin.Name, secondPlugin.Name, StringComparison.OrdinalIgnoreCase)
            };
        }
    }

    public async Task<IList<INethermindPlugin>> LoadPlugins(IConfigProvider configProvider, ChainSpec chainSpec)
    {
        ContainerBuilder builder = new ContainerBuilder()
            .AddSingleton(configProvider)
            .AddSingleton(chainSpec)
            .AddSource(new ConfigRegistrationSource());

        foreach (Type pluginType in PluginTypes)
        {
            builder
                .RegisterType(pluginType)
                .ExternallyOwned()
                .As<INethermindPlugin>()
                .SingleInstance();
        }

        await using IContainer container = builder.Build();
        IList<INethermindPlugin> allPlugins = container.Resolve<IList<INethermindPlugin>>();
        IList<INethermindPlugin> plugins = [];
        if (logger.IsInfo) logger.Info($"Detected {PluginTypes.Count()} plugins");
        foreach (INethermindPlugin plugin in allPlugins)
        {
            try
            {
                if (logger.IsInfo)
                {
                    string pluginName = $"{plugin.Name} by {plugin.Author}";
                    logger.Info($"  {pluginName,-30} {(plugin.Enabled ? "Enabled" : "Disabled")}");
                }
                if (plugin.Enabled)
                {
                    plugins.Add(plugin);
                }
            }
            catch (Exception ex)
            {
                if (logger.IsError) logger.Error($"Failed to load plugin {plugin.Name}", SensitiveLogMasking.Enabled ? null : ex);
            }
        }

        if (plugins.OfType<IConsensusPlugin>().Count() > 1)
        {
            throw new InvalidOperationException(
                $"Only one consensus plugin can be enabled at any one time. Enabled plugins: {string.Join(", ", plugins.OfType<IConsensusPlugin>())}"
            );
        }

        return plugins;
    }
}
