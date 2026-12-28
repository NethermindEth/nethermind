// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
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
    /// <param name="previous">The database path earlier versions used with <c>--data-dir</c>, or <see langword="null"/> if it was not passed.</param>
    /// <param name="logger">Receives a warning when an existing database is kept at the previous location.</param>
    /// <remarks>
    /// <c>--db-dir</c> is the parent directory of the configured path (bundled configs use <c>nethermind_db/&lt;network&gt;</c>),
    /// and a rooted configured path is kept as is. It is applied to <paramref name="configured"/> rather than to <paramref name="resolved"/>,
    /// which <c>--data-dir</c> has already made rooted, so <c>--db-dir</c> wins over the data directory.
    /// Earlier versions applied <c>--db-dir</c> to the database path under the data directory, so a node run with both options
    /// kept its database there. If that <paramref name="previous"/> location holds a database and the <c>--db-dir</c> location
    /// does not, it is kept and a warning is logged, so the node does not start over with an empty database.
    /// <paramref name="previous"/> is where earlier versions resolved <c>--data-dir</c>, not <paramref name="resolved"/>,
    /// so <c>--purge-db</c> never reaches a database those versions did not use.
    /// Without <c>--data-dir</c>, earlier versions already used the <c>--db-dir</c> location, so no previous location is kept.
    /// </remarks>
    public static string Resolve(string? dbDir, string configured, string resolved, string? previous, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(dbDir)) return resolved;

        string path = configured.GetApplicationResourcePath(dbDir);

        if (previous is null || path == previous || !HasEntries(previous) || HasEntries(path)) return path;

        if (logger.IsWarn) logger.Warn($"Keeping the existing database at {Path.GetFullPath(previous):hide} because the --db-dir location {Path.GetFullPath(path):hide} holds no database. To use the --db-dir location, stop the node and move the database there.");

        return previous;
    }

    internal static bool HasEntries(string path)
    {
        if (!Directory.Exists(path)) return false;

        foreach (string _ in Directory.EnumerateFileSystemEntries(path)) return true;

        return false;
    }
}
