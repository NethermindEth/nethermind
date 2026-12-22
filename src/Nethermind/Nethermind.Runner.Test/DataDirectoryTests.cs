// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System.IO;
using Nethermind.Core.Test;
using Nethermind.Core.Test.IO;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Runner.Test;

public class DataDirectoryTests
{
    private static readonly string DbPath = Path.Combine("nethermind_db", "mainnet");
    private const string KeyStoreDirectory = "keystore";

    private TempPath _root = null!;
    private TestLogger _logger = null!;

    private string ExecutingDirectory => Path.Combine(_root.Path, "package");
    private string UserDataDirectory => Path.Combine(_root.Path, "user");
    private string DefaultDataDirectory => Path.Combine(UserDataDirectory, "nethermind");

    [SetUp]
    public void SetUp()
    {
        _root = TempPath.GetTempDirectory();
        _logger = new TestLogger();
        // The release packages ship an empty keystore directory
        Directory.CreateDirectory(Path.Combine(ExecutingDirectory, KeyStoreDirectory));
    }

    [TearDown]
    public void TearDown() => _root.Dispose();

    [Test]
    public void Defaults_to_the_user_data_directory()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetDefault(DbPath, KeyStoreDirectory), Is.EqualTo(DefaultDataDirectory));
            Assert.That(Directory.Exists(DefaultDataDirectory), Is.True);
            Assert.That(_logger.LogList, Has.One.Contains("Using the default data directory"));
        }
    }

    [Test]
    public void Keeps_the_executing_directory_when_it_holds_data([Values] bool database)
    {
        // Earlier versions kept the data next to the executable
        CreateEntry(Path.Combine(ExecutingDirectory, database ? DbPath : KeyStoreDirectory));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetDefault(DbPath, KeyStoreDirectory), Is.EqualTo(ExecutingDirectory));
            Assert.That(Directory.Exists(DefaultDataDirectory), Is.False);
            Assert.That(_logger.LogList, Has.One.Contains("Using the data directory next to the executable"));
        }
    }

    [Test]
    public void Ignores_data_at_paths_that_do_not_depend_on_the_data_directory([Values] IndependentDbPath kind)
    {
        string? dbPath = kind switch
        {
            IndependentDbPath.Rooted => Path.Combine(ExecutingDirectory, DbPath),
            IndependentDbPath.ExplicitlyRelative => $".{Path.DirectorySeparatorChar}{DbPath}",
            // --db-dir is passed
            _ => null
        };
        CreateEntry(Path.Combine(ExecutingDirectory, DbPath));

        Assert.That(GetDefault(dbPath, KeyStoreDirectory), Is.EqualTo(DefaultDataDirectory));
    }

    [Test]
    public void Fails_without_a_usable_user_data_directory([Values] bool unknown)
    {
        string userDataDirectory = unknown ? string.Empty : UserDataDirectory;
        // A file where the directory would be created
        if (!unknown) File.WriteAllText(UserDataDirectory, string.Empty);

        Assert.That(() => DataDirectory.GetDefault(DbPath, KeyStoreDirectory, ExecutingDirectory, userDataDirectory, new ILogger(_logger)),
            Throws.InstanceOf<IOException>().With.Message.Contains("Pass --data-dir"));
    }

    public enum IndependentDbPath { Rooted, ExplicitlyRelative, DbDir }

    private string GetDefault(string? dbPath, string keyStoreDirectory) =>
        DataDirectory.GetDefault(dbPath, keyStoreDirectory, ExecutingDirectory, UserDataDirectory, new ILogger(_logger));

    private static void CreateEntry(string path) => Directory.CreateDirectory(Path.Combine(path, "entry"));
}
