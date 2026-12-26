// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Runtime.Versioning;
using Nethermind.Core.Test;
using Nethermind.JsonRpc;
using Nethermind.KeyStore.Config;
using Nethermind.Logging;
using Nethermind.Runner.Ethereum.Steps;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Ethereum.Steps;

public class StartRpcJwtSecretTests
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode GroupWritable = OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute;
    private const UnixFileMode OthersWritable = OwnerOnly | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    [Test, NonParallelizable, Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void ConfigureJwtSecret_keeps_the_working_directory_secret_when_only_the_owner_can_write()
    {
        string keyStoreDirectory = $"keystore-{Guid.NewGuid():N}";
        InWorkingDirectory(OwnerOnly, workingDirectory =>
        {
            WriteSecret(Path.Join(workingDirectory, keyStoreDirectory));
            JsonRpcConfig jsonRpcConfig = new();

            StartRpc.ConfigureJwtSecret(new KeyStoreConfig { KeyStoreDirectory = keyStoreDirectory }, jsonRpcConfig, LimboLogs.Instance.GetClassLogger<StartRpcJwtSecretTests>());

            Assert.That(jsonRpcConfig.JwtSecretFile, Is.EqualTo(Path.Join(Directory.GetCurrentDirectory(), keyStoreDirectory, "jwt-secret")));
        });
    }

    [Test, NonParallelizable, Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void ConfigureJwtSecret_does_not_read_a_secret_from_a_working_directory_others_can_write([Values("", "./")] string prefix, [Values] bool groupWritable)
    {
        string keyStoreName = $"keystore-{Guid.NewGuid():N}";
        string keyStoreDirectory = prefix + keyStoreName;
        string appSecretPath = Path.GetFullPath(Path.Join(PathUtils.ExecutingDirectory, keyStoreName, "jwt-secret"));
        InWorkingDirectory(groupWritable ? GroupWritable : OthersWritable, workingDirectory =>
        {
            WriteSecret(Path.Join(workingDirectory, keyStoreName));
            string legacySecret = WriteSecret(Path.Join(workingDirectory, "keystore"));
            JsonRpcConfig jsonRpcConfig = new();
            TestLogger logger = new();

            StartRpc.ConfigureJwtSecret(new KeyStoreConfig { KeyStoreDirectory = keyStoreDirectory }, jsonRpcConfig, new ILogger(logger));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(jsonRpcConfig.JwtSecretFile, Is.EqualTo(appSecretPath));
                Assert.That(File.Exists(legacySecret), Is.True);
                Assert.That(logger.LogList, Has.One.Contains("Set JsonRpc.JwtSecretFile to keep the previous path."));
            }
        });
    }

    [Test, NonParallelizable, Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void KeepWorkingDirectorySecret_keeps_the_secret_in_place_unless_others_can_write([Values] bool othersCanWrite)
    {
        // Without --data-dir, earlier versions read the secret from the working directory, so consensus clients may point there
        string keyStoreDirectory = $"keystore-{Guid.NewGuid():N}";
        InWorkingDirectory(othersCanWrite ? OthersWritable : OwnerOnly, workingDirectory =>
        {
            string workingDirectorySecret = WriteSecret(Path.Join(workingDirectory, keyStoreDirectory));
            JsonRpcConfig jsonRpcConfig = new();

            StartRpc.KeepWorkingDirectorySecret(new KeyStoreConfig { KeyStoreDirectory = keyStoreDirectory }, jsonRpcConfig);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(jsonRpcConfig.JwtSecretFile, othersCanWrite ? Is.Null : Is.EqualTo(Path.Join(Directory.GetCurrentDirectory(), keyStoreDirectory, "jwt-secret")));
                Assert.That(File.Exists(workingDirectorySecret), Is.True);
            }
        });
    }

    [Test, NonParallelizable, Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void ConfigureJwtSecret_does_not_warn_when_no_secret_is_moved_away_from_a_shared_working_directory()
    {
        string keyStoreDirectory = $"keystore-{Guid.NewGuid():N}";
        InWorkingDirectory(GroupWritable, _ =>
        {
            TestLogger logger = new();

            StartRpc.ConfigureJwtSecret(new KeyStoreConfig { KeyStoreDirectory = keyStoreDirectory }, new JsonRpcConfig(), new ILogger(logger));

            Assert.That(logger.LogList, Is.Empty);
        });
    }

    /// <summary>Runs <paramref name="test"/> with a new temporary directory, given <paramref name="mode"/>, as the working directory.</summary>
    [UnsupportedOSPlatform("windows")]
    private static void InWorkingDirectory(UnixFileMode mode, Action<string> test)
    {
        string previousWorkingDirectory = Directory.GetCurrentDirectory();
        DirectoryInfo workingDirectory = Directory.CreateTempSubdirectory();
        try
        {
            File.SetUnixFileMode(workingDirectory.FullName, mode);
            Directory.SetCurrentDirectory(workingDirectory.FullName);
            test(workingDirectory.FullName);
        }
        finally
        {
            Directory.SetCurrentDirectory(previousWorkingDirectory);
            workingDirectory.Delete(recursive: true);
        }
    }

    /// <summary>Writes a <c>jwt-secret</c> file to <paramref name="keyStoreDirectory"/> and returns its path.</summary>
    private static string WriteSecret(string keyStoreDirectory)
    {
        Directory.CreateDirectory(keyStoreDirectory);
        string path = Path.Join(keyStoreDirectory, "jwt-secret");
        File.WriteAllText(path, "secret");
        return path;
    }
}
