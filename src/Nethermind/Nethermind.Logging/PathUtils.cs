// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;

namespace Nethermind.Logging;

public static class PathUtils
{
    static PathUtils() => ExecutingDirectory = GetExecutingDirectory(Environment.ProcessPath);

    public static string ExecutingDirectory { get; }

    /// <summary>
    /// Gets the directory application resources are resolved against for a process started from <paramref name="processPath"/>.
    /// </summary>
    /// <remarks>
    /// Symbolic links are followed to the executable. On Windows, <see cref="Environment.ProcessPath"/> is the path the process
    /// was started through, so the WinGet command alias (a symbolic link in its shared <c>Links</c> directory) would otherwise
    /// resolve resources such as <c>NLog.config</c> and <c>plugins</c> there. Linux and macOS already report the resolved path.
    /// <see cref="AppContext.BaseDirectory"/> is not the executable's directory in the release packages: they are self-extracting
    /// single-file apps, which report their extraction directory there.
    /// </remarks>
    public static string GetExecutingDirectory(string? processPath)
    {
        string? processName = Path.GetFileNameWithoutExtension(processPath);

        return processName is not null && (processName.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("ReSharperTestRunner", StringComparison.OrdinalIgnoreCase))
            // A workaround for tests in JetBrains Rider ignoring MTP:
            // https://youtrack.jetbrains.com/projects/RIDER/issues/RIDER-131530
            ? AppContext.BaseDirectory
            : Path.GetDirectoryName(ResolveLinks(processPath)) ?? AppContext.BaseDirectory;
    }

    private static string? ResolveLinks(string? path)
    {
        if (path is null) return null;

        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A missing path, a link cycle or an inaccessible link: keep the path the process was started through
            return path;
        }
    }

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
