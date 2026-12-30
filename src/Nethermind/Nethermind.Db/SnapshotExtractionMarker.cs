// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Nethermind.Logging;

namespace Nethermind.Db;

/// <summary>
/// The file a snapshot extraction keeps in the database directory until it completes. A database directory that holds it
/// is a partial or unverified extraction, which no persistent database may open, whether or not snapshot
/// initialization is configured for this start.
/// </summary>
public static class SnapshotExtractionMarker
{
    // In the database directory, so it stays with the data when the snapshot directory and its checkpoint change or are lost.
    public const string FileName = ".nethermind-snapshot-extracting";

    public static string PathIn(string dbPath) => Path.Combine(dbPath, FileName);

    /// <summary>Whether anything is at the marker's path: an extraction began in the database directory and did not finish.</summary>
    /// <remarks>Only the metadata of whatever is there is read; it is not opened.</remarks>
    /// <exception cref="IOException">The marker's path could not be looked up, so whether it holds anything is unknown.</exception>
    public static bool Exists(string dbPath)
    {
        // A regular file at the database path counts as content and holds no marker: nothing is looked up below it, where
        // the lookup could fail, for example with a path too long for the marker's name. A link or a directory is looked
        // up, and a lookup that fails stops the start.
        if (File.Exists(dbPath) && new FileInfo(dbPath).LinkTarget is null)
            return false;

        try
        {
            _ = File.GetAttributes(PathIn(dbPath));
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            // Such as a database directory the node may not search: a marker in it would go unseen.
            throw new IOException(
                $"Could not check the database directory {(SensitiveLogMasking.Enabled ? "[redacted]" : dbPath)} for the snapshot extraction marker {FileName}, so the start stops. Make sure the node may read the directory, then restart. Error: {(SensitiveLogMasking.Enabled ? e.GetType().Name : e.Message)}",
                SensitiveLogMasking.Enabled ? null : e);
        }
    }

    /// <summary>What the marker shows and what the operator does about it; the directory is left as it is.</summary>
    public static string Description(string dbPath) =>
        $"The database directory {(SensitiveLogMasking.Enabled ? "[redacted]" : dbPath)} holds the snapshot extraction marker {FileName}: an extraction into it began and was not completed, or is still running in another process. The node leaves the directory as it is and opens no database in it. Make sure no node or container is using the directory and let a running extraction finish. Otherwise empty the directory by hand, the hidden marker included (move aside anything you do not recognise), or configure a new empty database directory, then restart to download the snapshot again or to sync from scratch.";

    /// <summary>Stops the start when the database directory holds the marker.</summary>
    /// <exception cref="IOException">The directory holds the marker, or the marker's path could not be looked up.</exception>
    public static void ThrowIfExists(string dbPath)
    {
        if (Exists(dbPath))
            throw new IOException(Description(dbPath));
    }
}
