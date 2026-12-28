// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.KeyStore.Config;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.KeyStore.Test;

public class KeyStorePasswordProviderTests
{
    private static readonly List<(string Name, string Content)> _files =
    [
        ("TestingPasswordProviderFileF1", "PF1"),
        ("TestingPasswordProviderFileF2", "P    F2"),
        ("TestingPasswordProviderFileF3", "   P    F3    ")
    ];

    private string TestDir => TestContext.CurrentContext.WorkDirectory;

    [SetUp]
    public void SetUp()
    {
        foreach ((string Name, string Content) in _files)
        {
            string filePath = Path.Combine(TestDir, Name);
            if (!File.Exists(filePath))
            {
                File.Create(filePath).Close();
                File.WriteAllText(filePath, Content);
            }
        }
    }

    [TearDown]
    public void TearDown()
    {
        foreach ((string Name, string _) in _files)
        {
            string filePath = Path.Combine(TestDir, Name);
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
    }

    public static IEnumerable<KeyStorePasswordProviderTest> PasswordProviderTestCases
    {
        get
        {
            yield return new KeyStorePasswordProviderTest()
            {
                TestName = "A B both from same file",
                UnlockAccounts = new[] { TestItem.AddressA, TestItem.AddressB },
                Passwords = new[] { "A", "B" },
                PasswordFiles = [_files[0].Name],
                ExpectedPasswords = new[] { _files[0].Content.Trim(), _files[0].Content.Trim() },
                BlockAuthorAccount = TestItem.AddressA,
                ExpectedBlockAuthorAccountPassword = _files[0].Content.Trim()
            };

            yield return new KeyStorePasswordProviderTest()
            {
                TestName = "A B two different files",
                UnlockAccounts = new[] { TestItem.AddressA, TestItem.AddressB },
                Passwords = new[] { "A", "B" },
                PasswordFiles = [_files[0].Name, _files[1].Name],
                ExpectedPasswords = new[] { _files[0].Content.Trim(), _files[1].Content.Trim() },
                BlockAuthorAccount = TestItem.AddressB,
                ExpectedBlockAuthorAccountPassword = _files[1].Content.Trim()
            };

            yield return new KeyStorePasswordProviderTest()
            {
                TestName = "A B from password directly",
                UnlockAccounts = new[] { TestItem.AddressA, TestItem.AddressB },
                Passwords = new[] { "A", "B" },
                ExpectedPasswords = new[] { "A", "B" },
                BlockAuthorAccount = TestItem.AddressB,
                ExpectedBlockAuthorAccountPassword = "B"
            };

            yield return new KeyStorePasswordProviderTest()
            {
                TestName = "A B from same file but file needs to be trimmed",
                UnlockAccounts = new[] { TestItem.AddressA },
                Passwords = new[] { "A", "B" },
                PasswordFiles = [_files[2].Name],
                ExpectedPasswords = new[] { _files[2].Content.Trim() },
                BlockAuthorAccount = TestItem.AddressA,
                ExpectedBlockAuthorAccountPassword = _files[2].Content.Trim()
            };
        }
    }

    [Test]
    public void GetPassword([ValueSource(nameof(PasswordProviderTestCases))] KeyStorePasswordProviderTest test)
    {
        IKeyStoreConfig keyStoreConfig = Substitute.For<IKeyStoreConfig>();
        keyStoreConfig.Passwords.Returns(test.Passwords);
        keyStoreConfig.UnlockAccounts.Returns(test.UnlockAccounts.Select(a => a.ToString()).ToArray());
        keyStoreConfig.PasswordFiles.Returns(_files.Where(x => test.PasswordFiles.Contains(x.Name)).Select(x => x.Name).ToArray());
        KeyStorePasswordProvider passwordProvider = new(keyStoreConfig);

        for (int index = 0; index < test.PasswordFiles.Count; ++index)
        {
            SecureString actualPassword = passwordProvider.GetPassword(test.UnlockAccounts[index])!;
            string expectedPassword = test.ExpectedPasswords[index];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actualPassword.IsReadOnly(), Is.True);
                Assert.That(actualPassword.Unsecure(), Is.EqualTo(expectedPassword));
            }
        }
    }

    [Test]
    public void GetBlockAuthorPassword([ValueSource(nameof(PasswordProviderTestCases))] KeyStorePasswordProviderTest test)
    {
        IKeyStoreConfig keyStoreConfig = Substitute.For<IKeyStoreConfig>();
        keyStoreConfig.Passwords.Returns(test.Passwords);
        keyStoreConfig.PasswordFiles.Returns(_files.Where(x => test.PasswordFiles.Contains(x.Name)).Select(x => x.Name).ToArray());
        keyStoreConfig.BlockAuthorAccount.Returns(test.BlockAuthorAccount.ToString());
        keyStoreConfig.UnlockAccounts.Returns(test.UnlockAccounts.Select(a => a.ToString()).ToArray());
        KeyStorePasswordProvider passwordProvider = new(keyStoreConfig);
        SecureString blockAuthorPassword = passwordProvider.GetPassword(new Address(Bytes.FromHexString(keyStoreConfig.BlockAuthorAccount!)))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockAuthorPassword.IsReadOnly(), Is.True);
            Assert.That(blockAuthorPassword.Unsecure(), Is.EqualTo(test.ExpectedBlockAuthorAccountPassword), test.TestName);
        }
    }

    [Test]
    public void Unlock_account_matches_by_value([Values] bool withZeroX)
    {
        IKeyStoreConfig keyStoreConfig = Substitute.For<IKeyStoreConfig>();
        keyStoreConfig.UnlockAccounts.Returns(["not an address", new string('z', 40), TestItem.AddressA.ToString(withZeroX, withEip55Checksum: true)]);

        Assert.That(keyStoreConfig.FindUnlockAccountIndex(TestItem.AddressA), Is.EqualTo(2));
    }
}

public class KeyStorePasswordProviderTest
{
    public string TestName { get; set; } = string.Empty;
    public string[] Passwords { get; set; } = [];
    public List<string> PasswordFiles { get; set; } = [];
    public string[] ExpectedPasswords { get; set; } = [];
    public Address[] UnlockAccounts { get; set; } = [];
    public Address BlockAuthorAccount { get; set; } = null!;
    public string ExpectedBlockAuthorAccountPassword { get; set; } = null!;

    public override string ToString() => TestName + " " + string.Join("; ", ExpectedPasswords);
}
