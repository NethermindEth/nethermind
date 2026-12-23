// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Nethermind.Logging;

namespace Nethermind.Runner;

internal static class DataDirectory
{
    private const string Name = "nethermind";

    /// <summary>
    /// Returns the data directory used when <c>--data-dir</c> is not passed: <paramref name="configured"/> if set,
    /// otherwise the <c>nethermind</c> directory in <paramref name="userDataDirectory"/>. <paramref name="executingDirectory"/>
    /// is returned instead if it already holds a database or a keystore and <paramref name="configured"/> does not.
    /// </summary>
    /// <param name="configured">The configured <c>Init.DataDir</c>, or <see langword="null"/> if not set.</param>
    /// <param name="configuredDbPath">The configured <c>Init.BaseDbPath</c>, or <see langword="null"/> if the database does not depend on the data directory.</param>
    /// <param name="configuredKeyStoreDirectory">The configured <c>KeyStore.KeyStoreDirectory</c>.</param>
    /// <param name="executingDirectory">The directory earlier versions resolved the data directory against.</param>
    /// <param name="userDataDirectory">The per-user data directory of the OS, or an empty string if there is none.</param>
    /// <param name="logger">Receives the data directory chosen.</param>
    /// <exception cref="IOException">The default data directory cannot be created.</exception>
    /// <remarks>
    /// Earlier versions kept the data next to the executable, which a package manager may replace or remove on update,
    /// and ignored <c>Init.DataDir</c> there. The database and the keystore are checked rather than the whole directory,
    /// because the release packages ship an empty <c>keystore</c> directory, and they decide the data directory together,
    /// so the node key, the JWT secret and the database never come from different locations.
    /// </remarks>
    public static string Resolve(string? configured, string? configuredDbPath, string configuredKeyStoreDirectory, string executingDirectory,
        string userDataDirectory, ILogger logger)
    {
        bool executingDirectoryHoldsData = HoldsData(configuredDbPath, configuredKeyStoreDirectory, executingDirectory);

        if (!string.IsNullOrWhiteSpace(configured))
        {
            string configuredPath = Path.IsPathRooted(configured) || PathUtils.IsExplicitlyRelative(configured)
                ? configured
                : Path.Join(executingDirectory, configured);

            if (!executingDirectoryHoldsData || HoldsData(configuredDbPath, configuredKeyStoreDirectory, configuredPath))
                return configured;

            if (logger.IsWarn) logger.Warn($"Using the data directory next to the executable, {executingDirectory:hide}, because it holds data and Init.DataDir, {configuredPath:hide}, does not. Move the data there to use it.");

            return executingDirectory;
        }

        string path = string.IsNullOrEmpty(userDataDirectory) ? string.Empty : Path.Join(userDataDirectory, Name);

        if (executingDirectoryHoldsData)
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

    private static bool HoldsData(string? dbPath, string keyStoreDirectory, string dataDirectory) =>
        HoldsData(dbPath, dataDirectory) || HoldsData(keyStoreDirectory, dataDirectory);

    private static bool HoldsData(string? path, string dataDirectory)
    {
        // Rooted and explicitly relative paths do not depend on the data directory
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || PathUtils.IsExplicitlyRelative(path)) return false;

        return DatabaseDirectory.HasEntries(Path.Join(dataDirectory, path));
    }
}
