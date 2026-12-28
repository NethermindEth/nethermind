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
    /// is returned instead if it already holds a database or a keystore and <paramref name="configured"/> does not,
    /// or if the default cannot be created and the database, the keystore and the logs do not depend on it.
    /// </summary>
    /// <param name="configured">The full path of the configured <c>Init.DataDir</c>, or <see langword="null"/> if not set.</param>
    /// <param name="configuredDbPath">The configured <c>Init.BaseDbPath</c>, or <see langword="null"/> if the database does not depend on the data directory.</param>
    /// <param name="configuredKeyStoreDirectory">The configured <c>KeyStore.KeyStoreDirectory</c>.</param>
    /// <param name="configuredLogDirectory">The configured <c>Init.LogDirectory</c>.</param>
    /// <param name="executingDirectory">The directory earlier versions resolved the data directory against.</param>
    /// <param name="userDataDirectory">The per-user data directory of the OS, or an empty string if there is none.</param>
    /// <param name="logger">Receives the data directory chosen.</param>
    /// <exception cref="IOException">The default data directory cannot be created, and the database, the keystore or the logs depend on it.</exception>
    /// <remarks>
    /// Earlier versions kept the data next to the executable, which a package manager may replace or remove on update,
    /// and ignored <c>Init.DataDir</c> there. The database and the keystore are checked rather than the whole directory,
    /// because the release packages ship an empty <c>keystore</c> directory, and they decide the data directory together,
    /// so the node key, the JWT secret and the database never come from different locations.
    /// </remarks>
    public static string Resolve(string? configured, string? configuredDbPath, string configuredKeyStoreDirectory, string configuredLogDirectory,
        string executingDirectory, string userDataDirectory, ILogger logger)
    {
        bool executingDirectoryHoldsData = HoldsData(configuredDbPath, configuredKeyStoreDirectory, executingDirectory);

        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!executingDirectoryHoldsData || HoldsData(configuredDbPath, configuredKeyStoreDirectory, configured))
                return configured;

            if (logger.IsWarn) logger.Warn($"Using the data directory next to the executable, {executingDirectory:hide}, because it holds data and Init.DataDir, {configured:hide}, does not. Move the data there to use it.");

            return executingDirectory;
        }

        string path = string.IsNullOrEmpty(userDataDirectory) ? string.Empty : Path.Join(userDataDirectory, Name);

        if (executingDirectoryHoldsData)
        {
            if (logger.IsInfo) logger.Info($"Using the data directory next to the executable, {executingDirectory:hide}, because it holds data. Without it, the data directory defaults to {path:hide}. Pass --data-dir to choose one.");

            return executingDirectory;
        }

        IOException? error = path.Length == 0 ? new IOException("The per-user data directory is unknown. Pass --data-dir.") : TryCreateDefault(path);

        if (error is not null)
        {
            if (DependsOnDataDirectory(configuredDbPath) || DependsOnDataDirectory(configuredKeyStoreDirectory) || DependsOnDataDirectory(configuredLogDirectory))
                throw error;

            string reason = error.InnerException?.Message ?? "The per-user data directory is unknown.";
            if (logger.IsWarn) logger.Warn($"The default data directory cannot be used: {reason:hide} The database, keystore and logs do not depend on it, but other relative paths, such as the static and trusted node files, resolve against the executable directory, {executingDirectory:hide}. Pass --data-dir to choose another one.");

            return executingDirectory;
        }

        if (logger.IsInfo) logger.Info($"Using the default data directory {path:hide}. Pass --data-dir to choose another one, such as on a larger disk.");

        return path;
    }

    /// <summary>Returns whether <paramref name="dataDirectory"/> holds a database or a keystore at the configured relative paths.</summary>
    internal static bool HoldsData(string? dbPath, string keyStoreDirectory, string dataDirectory) =>
        HoldsData(dbPath, dataDirectory) || HoldsData(keyStoreDirectory, dataDirectory);

    internal static bool HoldsData(string? path, string dataDirectory) =>
        DependsOnDataDirectory(path) && DatabaseDirectory.HasEntries(Path.Join(dataDirectory, path));

    /// <summary>
    /// Returns whether a node would use anything in <paramref name="dataDirectory"/>: a database or a keystore,
    /// or the static or trusted node files.
    /// </summary>
    internal static bool IsInUse(string? dbPath, string keyStoreDirectory, string? staticNodesPath, string? trustedNodesPath, string dataDirectory) =>
        HoldsData(dbPath, keyStoreDirectory, dataDirectory) || HoldsFile(staticNodesPath, dataDirectory) || HoldsFile(trustedNodesPath, dataDirectory);

    private static bool HoldsFile(string? path, string dataDirectory) =>
        DependsOnDataDirectory(path) && File.Exists(Path.Join(dataDirectory, path));

    private static bool DependsOnDataDirectory(string? path) =>
        !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) && !PathUtils.IsExplicitlyRelative(path);

    private static IOException? TryCreateDefault(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new IOException("Cannot create the default data directory. Pass --data-dir.", e);
        }
    }
}
