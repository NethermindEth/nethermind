// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;

namespace Nethermind.Logging;

public static class PathUtils
{
    static PathUtils()
    {
        string? processName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);

        ExecutingDirectory = (processName is not null && (processName.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("ReSharperTestRunner", StringComparison.OrdinalIgnoreCase)))
            // A workaround for tests in JetBrains Rider ignoring MTP:
            // https://youtrack.jetbrains.com/projects/RIDER/issues/RIDER-131530
            ? AppContext.BaseDirectory
            : GetExecutableDirectory(Environment.ProcessPath) ?? AppContext.BaseDirectory;
    }

    public static string ExecutingDirectory { get; }

    /// <summary>
    /// Gets the directory of an executable, following symbolic links to the final target.
    /// </summary>
    /// <remarks>
    /// On Windows, <see cref="Environment.ProcessPath"/> is the path the process was started through, so the WinGet
    /// command alias (a symbolic link in its shared <c>Links</c> directory) would otherwise resolve resources such as
    /// <c>NLog.config</c> there instead of next to the executable. Linux and macOS already report the resolved path.
    /// </remarks>
    public static string? GetExecutableDirectory(string? executablePath) =>
        executablePath is null
            ? null
            : Path.GetDirectoryName(File.ResolveLinkTarget(executablePath, returnFinalTarget: true)?.FullName ?? executablePath);

    public static string GetApplicationResourcePath(this string resourcePath, string? overridePrefixPath = null)
    {
        if (string.IsNullOrWhiteSpace(resourcePath))
        {
            resourcePath = string.Empty;
        }

        if (Path.IsPathRooted(resourcePath) || IsExplicitlyRelative(resourcePath))
        {
            return resourcePath;
        }

        if (string.IsNullOrEmpty(overridePrefixPath))
        {
            return Path.Combine(ExecutingDirectory, resourcePath);
        }

        return Path.IsPathRooted(overridePrefixPath) || IsExplicitlyRelative(overridePrefixPath)
            ? Path.Combine(overridePrefixPath, resourcePath)
            : Path.Combine(ExecutingDirectory, overridePrefixPath, resourcePath);
    }

    static readonly string[] RelativePrefixes = [.. new[]
    {
        $".{Path.DirectorySeparatorChar}",
        $".{Path.AltDirectorySeparatorChar}",
        $"..{Path.DirectorySeparatorChar}",
        $"..{Path.AltDirectorySeparatorChar}",
    }.Distinct()];

    public static bool IsExplicitlyRelative(string resourcePath) => RelativePrefixes.Any(resourcePath.StartsWith);
}
