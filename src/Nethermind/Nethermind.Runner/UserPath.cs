// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Nethermind.Logging;

namespace Nethermind.Runner;

internal static class UserPath
{
    /// <summary>
    /// Returns the full path of a directory the user passed, resolving a relative one against <paramref name="workingDirectory"/>.
    /// </summary>
    /// <param name="path">The directory passed.</param>
    /// <param name="option">The option or setting the directory was passed with, for the log.</param>
    /// <param name="isInUse">Whether a location already holds what the directory is for, such as a database.</param>
    /// <param name="executingDirectory">The directory earlier versions resolved relative paths against.</param>
    /// <param name="workingDirectory">The working directory.</param>
    /// <param name="logger">Receives a warning when the location earlier versions used is kept.</param>
    /// <remarks>
    /// Earlier versions resolved a relative path against the executable directory, unless it was explicitly relative,
    /// such as <c>./data</c>. If that location is in use and the one under the working directory is not, it is kept,
    /// so an existing node does not start over with empty directories.
    /// </remarks>
    public static string Resolve(string path, string option, Func<string, bool> isInUse, string executingDirectory, string workingDirectory, ILogger logger)
    {
        string fullPath = Path.GetFullPath(path, workingDirectory);

        if (Path.IsPathRooted(path) || PathUtils.IsExplicitlyRelative(path)) return fullPath;

        string previous = Path.GetFullPath(path, executingDirectory);

        if (previous == fullPath || !isInUse(previous) || isInUse(fullPath)) return fullPath;

        if (logger.IsWarn) logger.Warn($"Using {previous:hide} for {option} because it is in use and {fullPath:hide} is not. A relative {option} now resolves against the working directory rather than the executable directory. Pass an absolute path, or stop the node and move the contents there.");

        return previous;
    }
}
