// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using NUnit.Framework;

namespace Nethermind.Logging.NLog.Test;

public class PathUtilsTests
{
    [Test]
    public void GetExecutableDirectory_follows_command_aliases_to_the_package()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string package = Directory.CreateDirectory(Path.Combine(root, "package")).FullName;
            string links = Directory.CreateDirectory(Path.Combine(root, "links")).FullName;
            string executable = Path.Combine(package, "nethermind");
            File.WriteAllText(executable, string.Empty);
            // A package manager alias, and an alias of that alias
            string alias = File.CreateSymbolicLink(Path.Combine(links, "nethermind"), executable).FullName;
            string chained = File.CreateSymbolicLink(Path.Combine(root, "nethermind"), alias).FullName;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(PathUtils.GetExecutableDirectory(executable), Is.EqualTo(package));
                Assert.That(PathUtils.GetExecutableDirectory(alias), Is.EqualTo(package));
                Assert.That(PathUtils.GetExecutableDirectory(chained), Is.EqualTo(package));
                Assert.That(PathUtils.GetExecutableDirectory(null), Is.Null);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
