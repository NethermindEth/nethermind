// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Reflection;

namespace Nethermind.DocGen;

/// <summary>
/// The Nethermind assemblies and types documented. They cannot change after startup, so they are loaded once per run.
/// </summary>
internal static class NethermindAssemblies
{
    private static readonly Lazy<Assembly[]> _assemblies = new(LoadAssemblies);
    private static readonly Lazy<Type[]> _exportedTypes = new(() => [.. _assemblies.Value.SelectMany(a => a.GetExportedTypes())]);
    private static readonly Lazy<Type[]> _types = new(() => [.. _assemblies.Value.SelectMany(a => a.GetTypes())]);

    /// <summary>
    /// Gets the version of the Nethermind sources documented, such as <c>2.3.0</c>, without the commit.
    /// </summary>
    /// <remarks>
    /// <see cref="Nethermind.Core.ProductInfo.Version"/> is that of the entry assembly, which is DocGen rather than Nethermind.
    /// </remarks>
    internal static string Version { get; } =
        typeof(Nethermind.Core.ProductInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+')[0];

    /// <summary>
    /// Gets the Nethermind assemblies the app depends on at runtime, which include every plugin the runner references,
    /// ordered by name.
    /// </summary>
    internal static IReadOnlyList<Assembly> GetAssemblies() => _assemblies.Value;

    /// <summary>
    /// Gets the types exported by the Nethermind assemblies the app depends on at runtime.
    /// </summary>
    internal static IReadOnlyList<Type> GetExportedTypes() => _exportedTypes.Value;

    /// <summary>
    /// Gets all the types, including non-public ones, of the Nethermind assemblies the app depends on at runtime.
    /// </summary>
    internal static IReadOnlyList<Type> GetTypes() => _types.Value;

    /// <remarks>
    /// The assemblies are taken from the trusted platform assemblies, which the host resolves from the app's
    /// <c>deps.json</c>, rather than from the app directory. The latter may also contain build-only assemblies,
    /// such as <c>Nethermind.Evm.Fody</c> when built with <c>--output</c>, whose dependencies are not deployed.
    /// </remarks>
    private static Assembly[] LoadAssemblies() =>
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("Nethermind.", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(Assembly.LoadFrom)
    ];
}
