// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Abstractions;
using System.Security;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.KeyStore;
using Nethermind.KeyStore.Config;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Wallet.Test
{
    [Parallelizable(ParallelScope.All)]
    public class NodeKeyManagerTests
    {
        [Test]
        public void LoadNodeKey_loads_TestNodeKey()
        {
            NodeKeyManagerTest test = CreateTest();
            test.KeyStoreConfig.TestNodeKey = TestItem.PrivateKeyA.ToString();
            Assert.That(test.NodeKeyManager.LoadNodeKey().Unprotect(), Is.EqualTo(TestItem.PrivateKeyA));
        }

        [Test]
        public void LoadNodeKey_loads_key_for_EnodeAccount()
        {
            NodeKeyManagerTest test = CreateTest();
            test.KeyStoreConfig.EnodeAccount = TestItem.AddressA.ToString();
            test.PasswordProvider.GetPassword(TestItem.AddressA).Returns("p1".Secure());
            test.KeyStore.GetProtectedKey(TestItem.AddressA, Arg.Any<SecureString>()).Returns(
                static c => ((SecureString)c[1]).Unsecure() == "p1"
                    ? (new ProtectedPrivateKey(TestItem.PrivateKeyA, Path.Combine("testKeyStoreDir", Path.GetRandomFileName())), Result.Success)
                    : ((ProtectedPrivateKey?)null, Result.Fail("nope")));
            Assert.That(test.NodeKeyManager.LoadNodeKey().Unprotect(), Is.EqualTo(TestItem.PrivateKeyA));
        }

        [Test]
        public void LoadNodeKey_creates_file([Values(null, "testFile")] string? filePath)
        {
            NodeKeyManagerTest test = CreateTest();
            test.KeyStoreConfig.EnodeKeyFile = filePath;
            test.CryptoRandom.GenerateRandomBytes(32).Returns(TestItem.PrivateKeyA.KeyBytes);
            filePath ??= NodeKeyManager.UnsecuredNodeKeyFilePath;
            filePath = filePath.GetApplicationResourcePath(test.KeyStoreConfig.KeyStoreDirectory);
            test.FileSystem.File.ReadAllBytes(filePath).Returns(TestItem.PrivateKeyA.KeyBytes);
            MemoryStream written = new();
            FileStreamOptions? options = null;
            test.FileSystem.FileStream.New(filePath, Arg.Do<FileStreamOptions>(o => options = o)).Returns(new TestFileSystemStream(written, filePath));
            PrivateKey nodeKey = test.NodeKeyManager.LoadNodeKey().Unprotect();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(nodeKey, Is.EqualTo(TestItem.PrivateKeyA));
                Assert.That(written.ToArray(), Is.EqualTo(nodeKey.KeyBytes));
                Assert.That(options!.Mode, Is.EqualTo(FileMode.Create));
            }
            if (!OperatingSystem.IsWindows())
            {
                Assert.That(options.UnixCreateMode, Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
            }
        }

        [Test]
        public void LoadNodeKey_loads_file([Values(null, "testFile")] string? filePath)
        {
            NodeKeyManagerTest test = CreateTest();
            test.KeyStoreConfig.EnodeKeyFile = filePath;
            filePath ??= NodeKeyManager.UnsecuredNodeKeyFilePath;
            filePath = filePath.GetApplicationResourcePath(test.KeyStoreConfig.KeyStoreDirectory);
            test.FileSystem.File.ReadAllBytes(filePath).Returns(TestItem.PrivateKeyA.KeyBytes);
            test.FileSystem.File.Exists(filePath).Returns(true);
            PrivateKey nodeKey = test.NodeKeyManager.LoadNodeKey().Unprotect();
            Assert.That(nodeKey, Is.EqualTo(TestItem.PrivateKeyA));
            test.FileSystem.FileStream.DidNotReceive().New(filePath, Arg.Any<FileStreamOptions>());
        }

        [Test]
        public void LoadSignerKey_defaults_to_LoadNodeKey()
        {
            NodeKeyManagerTest test = CreateTest();
            test.KeyStoreConfig.TestNodeKey = TestItem.PrivateKeyA.ToString();
            Assert.That(test.NodeKeyManager.LoadSignerKey().Unprotect(), Is.EqualTo(TestItem.PrivateKeyA));
        }

        [Test]
        public void LoadSignerKey_loads_key_for_BlockAuthorAccount()
        {
            NodeKeyManagerTest test = CreateTest();
            test.KeyStoreConfig.BlockAuthorAccount = TestItem.AddressA.ToString();
            test.PasswordProvider.GetPassword(TestItem.AddressA).Returns("p1".Secure());
            test.KeyStore.GetProtectedKey(TestItem.AddressA, Arg.Any<SecureString>()).Returns(
                static c => ((SecureString)c[1]).Unsecure() == "p1"
                    ? (new ProtectedPrivateKey(TestItem.PrivateKeyA, Path.Combine("testKeyStoreDir", Path.GetRandomFileName())), Result.Success)
                    : ((ProtectedPrivateKey?)null, Result.Fail("nope")));
            Assert.That(test.NodeKeyManager.LoadSignerKey().Unprotect(), Is.EqualTo(TestItem.PrivateKeyA));
        }

        [Test]
        public void LoadSignerKey_throws_when_BlockAuthorAccount_key_cannot_be_loaded([Values] bool keyStoreThrows, [Values] bool hasPassword)
        {
            NodeKeyManagerTest test = CreateTest();
            test.KeyStoreConfig.TestNodeKey = TestItem.PrivateKeyB.ToString();
            test.KeyStoreConfig.BlockAuthorAccount = TestItem.AddressA.ToString();
            test.PasswordProvider.GetPassword(TestItem.AddressA).Returns(hasPassword ? "p1".Secure() : null);
            test.KeyStore.GetProtectedKey(TestItem.AddressA, Arg.Any<SecureString>()).Returns(_ => keyStoreThrows
                ? throw new InvalidOperationException("key store unavailable")
                : ((ProtectedPrivateKey?)null, Result.Fail("not found")));
            Assert.That(() => test.NodeKeyManager.LoadSignerKey(), Throws.TypeOf<InvalidConfigurationException>()
                .With.Property(nameof(InvalidConfigurationException.ExitCode)).EqualTo(ExitCodes.ForbiddenOptionValue));
        }

        private NodeKeyManagerTest CreateTest()
        {
            IKeyStore keyStore = Substitute.For<IKeyStore>();
            ICryptoRandom cryptoRandom = Substitute.For<ICryptoRandom>();
            KeyStoreConfig keyStoreConfig = new();
            IPasswordProvider passwordProvider = Substitute.For<IPasswordProvider>();
            IFileSystem fileSystem = Substitute.For<IFileSystem>();

            return new NodeKeyManagerTest()
            {
                NodeKeyManager = new NodeKeyManager(cryptoRandom, keyStore, keyStoreConfig, LimboLogs.Instance, passwordProvider, fileSystem),
                KeyStore = keyStore,
                CryptoRandom = cryptoRandom,
                KeyStoreConfig = keyStoreConfig,
                PasswordProvider = passwordProvider,
                FileSystem = fileSystem
            };
        }

        private class NodeKeyManagerTest
        {
            public NodeKeyManager NodeKeyManager { get; set; } = null!;
            public IKeyStore KeyStore { get; set; } = null!;
            public ICryptoRandom CryptoRandom { get; set; } = null!;
            public KeyStoreConfig KeyStoreConfig { get; set; } = null!;
            public IPasswordProvider PasswordProvider { get; set; } = null!;
            public IFileSystem FileSystem { get; set; } = null!;
        }

        private sealed class TestFileSystemStream(Stream stream, string path) : FileSystemStream(stream, path, false);
    }
}
