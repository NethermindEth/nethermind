// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Nethermind.Logging;

namespace Nethermind.Runner;

internal static class PluginsDirectory
{
    private const string Bundled = "plugins";

    /// <summary>
    /// Returns the plugins directory to load assemblies from: <paramref name="path"/> resolved by <see cref="UserPath.Resolve"/>,
    /// or the <c>plugins</c> directory shipped next to the executable if no path is passed.
    /// </summary>
    /// <param name="path">The <c>--plugins-dir</c> value.</param>
    /// <param name="executingDirectory">The directory earlier versions resolved a relative path against.</param>
    /// <param name="workingDirectory">The working directory.</param>
    /// <remarks>
    /// A directory is in use only if it holds assemblies, the only files the plugin loader loads.
    /// Keeping the previous location is not logged, because the masking configuration is not loaded yet;
    /// the plugin loader logs the directory it loads from.
    /// </remarks>
    public static string Resolve(string? path, string executingDirectory, string workingDirectory) =>
        string.IsNullOrWhiteSpace(path)
            ? Bundled
            : UserPath.Resolve(path, "--plugins-dir", HoldsAssemblies, executingDirectory, workingDirectory, NullLogger.Instance);

    private static bool HoldsAssemblies(string path)
    {
        if (!Directory.Exists(path)) return false;

        foreach (string _ in Directory.EnumerateFiles(path, "*.dll")) return true;

        return false;
    }
}
