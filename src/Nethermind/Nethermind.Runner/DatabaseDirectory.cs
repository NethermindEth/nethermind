// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Linq;
using Nethermind.Logging;

namespace Nethermind.Runner;

internal static class DatabaseDirectory
{
    /// <summary>
    /// Returns the database path: <paramref name="configured"/> under <paramref name="dbDir"/> when given, otherwise <paramref name="resolved"/>.
    /// </summary>
    /// <param name="dbDir">The <c>--db-dir</c> value.</param>
    /// <param name="configured">The configured <c>Init.BaseDbPath</c>, before <c>--data-dir</c> is applied.</param>
    /// <param name="resolved">The database path after <c>--data-dir</c> is applied.</param>
    /// <param name="logger">Receives a warning when an existing database is kept at the previous location.</param>
    /// <remarks>
    /// <c>--db-dir</c> is the parent directory of the configured path (bundled configs use <c>nethermind_db/&lt;network&gt;</c>),
    /// and a rooted configured path is kept as is. It is applied to <paramref name="configured"/> rather than to <paramref name="resolved"/>,
    /// which <c>--data-dir</c> has already made rooted, so <c>--db-dir</c> wins over the data directory.
    /// Earlier versions applied <c>--db-dir</c> to <paramref name="resolved"/>, so a node run with both options kept its database
    /// under the data directory. If that previous location holds a database and the <c>--db-dir</c> location does not,
    /// the previous location is kept and a warning is logged, so the node does not start over with an empty database.
    /// </remarks>
    public static string Resolve(string? dbDir, string? configured, string resolved, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(dbDir)) return resolved;

        string path = configured.GetApplicationResourcePath(dbDir);
        string previous = resolved.GetApplicationResourcePath(dbDir);

        if (path == previous || !HasEntries(previous) || HasEntries(path)) return path;

        if (logger.IsWarn) logger.Warn($"Keeping the existing database at {Path.GetFullPath(previous):hide} because the --db-dir location {Path.GetFullPath(path):hide} holds no database. To use the --db-dir location, stop the node and move the database there.");

        return previous;
    }

    /// <summary>
    /// Warns when the database at <paramref name="path"/> is empty but the same location relative to <paramref name="startDirectory"/>
    /// rather than <paramref name="executingDirectory"/> holds one.
    /// </summary>
    /// <param name="path">The full database path.</param>
    /// <param name="startDirectory">The directory of the path the process was started through, before links are followed.</param>
    /// <param name="executingDirectory">The directory relative paths are resolved against.</param>
    /// <param name="logger">Receives the warning.</param>
    /// <remarks>
    /// Earlier versions resolved relative paths against the directory of a link the node was started through on Windows,
    /// such as the WinGet command alias in <c>%LOCALAPPDATA%\Microsoft\WinGet\Links</c>, so the data of such a node is still there.
    /// </remarks>
    public static void WarnIfLeftInStartDirectory(string path, string? startDirectory, string executingDirectory, ILogger logger)
    {
        if (startDirectory is null) return;

        string relativePath = Path.GetRelativePath(executingDirectory, path);

        if (Path.IsPathRooted(relativePath) || relativePath == ".." || PathUtils.IsExplicitlyRelative(relativePath)) return;

        string previous = Path.GetFullPath(relativePath, startDirectory);

        if (previous == path || !HasEntries(previous) || HasEntries(path)) return;

        if (logger.IsWarn) logger.Warn($"Found a database at {previous:hide}, where earlier versions kept it when started through a link in {startDirectory:hide}, while this node uses {path:hide}. To keep its state, stop the node and move the database, keystore and logs to the new location, or pass an absolute --data-dir.");
    }

    private static bool HasEntries(string path) => Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();
}
