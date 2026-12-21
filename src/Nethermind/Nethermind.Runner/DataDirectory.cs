// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using Nethermind.Logging;

namespace Nethermind.Runner;

internal static class DataDirectory
{
    private const string Name = "nethermind";

    /// <summary>
    /// Returns the data directory used when none is configured: the <c>nethermind</c> directory in <paramref name="userDataDirectory"/>,
    /// or <paramref name="executingDirectory"/> if it already holds a database or a keystore.
    /// </summary>
    /// <param name="configuredDbPath">The configured <c>Init.BaseDbPath</c>.</param>
    /// <param name="configuredKeyStoreDirectory">The configured <c>KeyStore.KeyStoreDirectory</c>.</param>
    /// <param name="executingDirectory">The directory earlier versions resolved the data directory against.</param>
    /// <param name="userDataDirectory">The per-user data directory of the OS, or an empty string if there is none.</param>
    /// <param name="logger">Receives the data directory chosen.</param>
    /// <exception cref="IOException">The default data directory cannot be created.</exception>
    /// <remarks>
    /// Earlier versions kept the data next to the executable, which a package manager may replace or remove on update.
    /// The database and the keystore are checked rather than the whole directory, because the release packages ship
    /// an empty <c>keystore</c> directory, and they decide the data directory together, so the node key, the JWT secret
    /// and the database never come from different locations.
    /// </remarks>
    public static string GetDefault(string? configuredDbPath, string? configuredKeyStoreDirectory, string executingDirectory,
        string userDataDirectory, ILogger logger)
    {
        string path = string.IsNullOrEmpty(userDataDirectory) ? string.Empty : Path.Join(userDataDirectory, Name);

        if (HoldsData(configuredDbPath, executingDirectory) || HoldsData(configuredKeyStoreDirectory, executingDirectory))
        {
            if (logger.IsInfo) logger.Info($"Using the data directory next to the executable, {executingDirectory:hide}, because it holds data. Without it, the data directory defaults to {path:hide}. Pass --data-dir to choose one.");

            return executingDirectory;
        }

        if (path.Length == 0)
            throw new IOException("The per-user data directory is unknown. Pass --data-dir.");

        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException("Cannot create the default data directory. Pass --data-dir.", e);
        }

        if (logger.IsInfo) logger.Info($"Using the default data directory {path:hide}. Pass --data-dir to choose another one, such as on a larger disk.");

        return path;
    }

    private static bool HoldsData(string? path, string executingDirectory)
    {
        // Rooted and explicitly relative paths do not depend on the data directory
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || PathUtils.IsExplicitlyRelative(path)) return false;

        string fullPath = Path.Join(executingDirectory, path);

        return Directory.Exists(fullPath) && Directory.EnumerateFileSystemEntries(fullPath).Any();
    }
}
