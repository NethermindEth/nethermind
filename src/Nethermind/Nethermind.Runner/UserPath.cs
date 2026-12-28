// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Nethermind.Config;
using Nethermind.Core.Exceptions;
using Nethermind.Logging;

namespace Nethermind.Runner;

internal static class UserPath
{
    // The default file systems of Windows and macOS are case-insensitive
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Returns the directory the user passed, with a relative one resolved against <paramref name="workingDirectory"/>.
    /// A rooted or explicitly relative path, such as <c>./data</c>, is returned as it is.
    /// </summary>
    /// <param name="path">The directory passed.</param>
    /// <param name="option">The option or setting the directory was passed with, for the error.</param>
    /// <param name="executingDirectory">The directory earlier versions resolved relative paths against.</param>
    /// <param name="workingDirectory">The working directory.</param>
    /// <param name="logger">Receives both locations when the path is ambiguous.</param>
    /// <exception cref="InvalidConfigurationException">
    /// <paramref name="path"/> is relative, names another directory under <paramref name="executingDirectory"/>, and that directory is not empty.
    /// </exception>
    /// <remarks>
    /// Earlier versions resolved a relative path against the executable directory, unless it was explicitly relative.
    /// If that location is not empty, the node may keep data there, so rather than guess which location is meant
    /// from what they hold, it stops and asks for an absolute path. Rooted and explicitly relative paths are returned
    /// unchanged, so everything that resolves them later, such as against the current directory of a drive on Windows
    /// or the JWT secret path for a shared working directory, handles them as before.
    /// </remarks>
    public static string Resolve(string path, string option, string executingDirectory, string workingDirectory, ILogger logger)
    {
        if (Path.IsPathRooted(path) || PathUtils.IsExplicitlyRelative(path)) return path;

        string fullPath = Path.GetFullPath(path, workingDirectory);
        string previous = Path.GetFullPath(path, executingDirectory);

        if (string.Equals(previous, fullPath, PathComparison) || !DatabaseDirectory.HasEntries(previous)) return fullPath;

        if (logger.IsError) logger.Error($"{option} is relative, so it names {fullPath:hide} under the working directory, but earlier versions used {previous:hide} under the executable directory, which is not empty. Set {option} to the absolute path of the directory to use.");

        throw new InvalidConfigurationException(
            $"A relative {option} is ambiguous: earlier versions resolved it against the executable directory, where it names a directory that is not empty. Set {option} to an absolute path.",
            ExitCodes.ForbiddenOptionValue);
    }
}
