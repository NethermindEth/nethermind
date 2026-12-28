// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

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
    private const string LogDirectory = "logs";

    private TempPath _root = null!;
    private TestLogger _logger = null!;

    private string ExecutingDirectory => Path.Combine(_root.Path, "package");
    private string UserDataDirectory => Path.Combine(_root.Path, "user");
    private string DefaultDataDirectory => Path.Combine(UserDataDirectory, "nethermind");
    private string ConfiguredDataDirectory => Path.Combine(_root.Path, "configured");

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
            Assert.That(Resolve(DbPath, KeyStoreDirectory), Is.EqualTo(DefaultDataDirectory));
            Assert.That(Directory.Exists(DefaultDataDirectory), Is.True);
            Assert.That(_logger.LogList, Has.One.Contains("Using the default data directory"));
        }
    }

    [Test]
    public void Keeps_the_executing_directory_when_it_holds_data([Values] bool database, [Values] bool dataDirConfigured)
    {
        // Earlier versions kept the data next to the executable, even with Init.DataDir set
        CreateEntry(Path.Combine(ExecutingDirectory, database ? DbPath : KeyStoreDirectory));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Resolve(DbPath, KeyStoreDirectory, dataDirConfigured ? ConfiguredDataDirectory : null), Is.EqualTo(ExecutingDirectory));
            Assert.That(Directory.Exists(DefaultDataDirectory), Is.False);
            Assert.That(_logger.LogList, Has.One.Contains("Using the data directory next to the executable"));
        }
    }

    [Test]
    public void Uses_Init_DataDir_unless_only_the_executing_directory_holds_data([Values] bool holdsData)
    {
        if (holdsData)
        {
            CreateEntry(Path.Combine(ExecutingDirectory, DbPath));
            CreateEntry(Path.Combine(ConfiguredDataDirectory, KeyStoreDirectory));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Resolve(DbPath, KeyStoreDirectory, ConfiguredDataDirectory), Is.EqualTo(ConfiguredDataDirectory));
            Assert.That(Directory.Exists(DefaultDataDirectory), Is.False);
            Assert.That(_logger.LogList, Is.Empty);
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

        Assert.That(Resolve(dbPath, KeyStoreDirectory), Is.EqualTo(DefaultDataDirectory));
    }

    [Test]
    public void Fails_without_a_usable_user_data_directory_when_a_path_depends_on_it([Values] bool unknown, [Values] DependentPath dependent) =>
        Assert.That(() => ResolveWithoutUserDataDirectory(unknown, dependent),
            Throws.InstanceOf<IOException>().With.Message.Contains("Pass --data-dir"));

    [Test]
    public void Uses_the_executing_directory_without_a_usable_user_data_directory_when_no_path_depends_on_it([Values] bool unknown)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ResolveWithoutUserDataDirectory(unknown, dependent: null), Is.EqualTo(ExecutingDirectory));
            Assert.That(_logger.LogList, Has.One.Contains(unknown ? "is unknown" : UserDataDirectory).And.One.Contains("Pass --data-dir"));
        }
    }

    public enum NodeFile { Present, Missing, Rooted }

    public enum IndependentDbPath { Rooted, ExplicitlyRelative, DbDir }

    public enum DependentPath { Database, KeyStore, Logs }

    private string ResolveWithoutUserDataDirectory(bool unknown, DependentPath? dependent)
    {
        // A file where the directory would be created
        if (!unknown) File.WriteAllText(UserDataDirectory, string.Empty);

        return DataDirectory.Resolve(null,
            dependent == DependentPath.Database ? DbPath : Path.Combine(_root.Path, DbPath),
            dependent == DependentPath.KeyStore ? KeyStoreDirectory : Path.Combine(_root.Path, KeyStoreDirectory),
            dependent == DependentPath.Logs ? LogDirectory : Path.Combine(_root.Path, LogDirectory),
            ExecutingDirectory, unknown ? string.Empty : UserDataDirectory, new ILogger(_logger));
    }

    [Test]
    public void Node_files_put_a_directory_in_use_only_at_paths_relative_to_it([Values] bool trusted, [Values] NodeFile file)
    {
        const string name = "nodes.json";
        string fullPath = Path.Combine(ConfiguredDataDirectory, name);
        Directory.CreateDirectory(ConfiguredDataDirectory);
        if (file != NodeFile.Missing) File.WriteAllText(fullPath, "[]");
        // A rooted path does not depend on the data directory, even if it points into it
        string path = file == NodeFile.Rooted ? fullPath : name;

        Assert.That(DataDirectory.IsInUse(DbPath, KeyStoreDirectory, trusted ? null : path, trusted ? path : null, ConfiguredDataDirectory),
            Is.EqualTo(file == NodeFile.Present));
    }

    private string Resolve(string? dbPath, string keyStoreDirectory, string? dataDir = null) =>
        DataDirectory.Resolve(dataDir, dbPath, keyStoreDirectory, LogDirectory, ExecutingDirectory, UserDataDirectory, new ILogger(_logger));

    private static void CreateEntry(string path) => Directory.CreateDirectory(Path.Combine(path, "entry"));
}
