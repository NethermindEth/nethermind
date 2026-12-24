// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO;
using System.Security;
using Nethermind.Core;
using Nethermind.Crypto;
using NUnit.Framework;

namespace Nethermind.KeyStore.Test;

public class FilePasswordProviderTests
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

    [Test]
    public void GetPassword([ValueSource(nameof(PasswordProviderTestCases))]
        FilePasswordProviderTest test)
    {
        FilePasswordProvider passwordProvider = new(address => Path.Combine(TestDir, test.FileName));

        SecureString password = passwordProvider.GetPassword(Address.Zero)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(password.IsReadOnly(), Is.True);
            Assert.That(password.Unsecure(), Is.EqualTo(test.ExpectedPassword));
        }
    }

    [Test]
    public void Return_null_when_file_not_exists()
    {
        FilePasswordProvider passwordProvider = new(static address =>
        {
            if (address == Address.Zero)
            {
                return string.Empty;
            }
            else
            {
                return "NotExistingFile";
            }
        });

        SecureString password = passwordProvider.GetPassword(Address.Zero)!;
        Assert.That(password, Is.EqualTo(null));
        password = passwordProvider.GetPassword(Address.Zero)!;
        Assert.That(password, Is.EqualTo(null));
    }

    [Test]
    public void Correctly_use_alternative_provider()
    {
        BasePasswordProvider passwordProvider = new FilePasswordProvider(static a => string.Empty)
            .OrReadFromFile(Path.Combine(TestDir, _files[0].Name));

        SecureString password = passwordProvider.GetPassword(Address.Zero)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(password.IsReadOnly(), Is.True);
            Assert.That(password.Unsecure(), Is.EqualTo(_files[0].Content.Trim()));
        }
    }

    public static IEnumerable<FilePasswordProviderTest> PasswordProviderTestCases
    {
        get
        {
            yield return new FilePasswordProviderTest()
            {
                FileName = _files[0].Name,
                ExpectedPassword = _files[0].Content.Trim()
            };

            yield return new FilePasswordProviderTest()
            {
                FileName = _files[1].Name,
                ExpectedPassword = _files[1].Content.Trim()
            };

            yield return new FilePasswordProviderTest()
            {
                FileName = _files[2].Name,
                ExpectedPassword = _files[2].Content.Trim()
            };
        }
    }

    public class FilePasswordProviderTest
    {
        public string FileName { get; set; } = null!;
        public string ExpectedPassword { get; set; } = null!;

        public override string ToString() => string.Join("; ", ExpectedPassword);
    }
}
