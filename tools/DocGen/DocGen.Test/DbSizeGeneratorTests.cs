// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using NUnit.Framework;

namespace Nethermind.DocGen.Test;

public class DbSizeGeneratorTests
{
    private const string Template = "Intro\n<!--[start autogen]-->\nOld sizes\n<!--[end autogen]-->\n";

    private DirectoryInfo _docsRoot = null!;
    private string _reportsPath = null!;
    private string _currentPage = null!;
    private string _versionedPage = null!;

    [SetUp]
    public void SetUp()
    {
        _docsRoot = Directory.CreateTempSubdirectory("nethermind-docgen-");
        _reportsPath = _docsRoot.CreateSubdirectory("reports").FullName;
        _currentPage = Path.Combine(_docsRoot.CreateSubdirectory("docs/fundamentals").FullName, "database.md");
        _versionedPage = Path.Combine(_docsRoot.CreateSubdirectory("versioned_docs/version-2.3.0/fundamentals").FullName, "database.md");
        File.WriteAllText(Path.Combine(_docsRoot.FullName, "versions.json"), """["2.3.0"]""");
        File.WriteAllText(_currentPage, Template);
        File.WriteAllText(_versionedPage, Template);
    }

    [TearDown]
    public void TearDown() => _docsRoot.Delete(recursive: true);

    [Test]
    public void Only_json_reports_generate_chain_tabs([Values("mainnet.txt", "README.txt")] string otherFile)
    {
        File.WriteAllText(Path.Combine(_reportsPath, "mainnet.json"), """{"state":"1G","nethermind_db":"2G"}""");
        File.WriteAllText(Path.Combine(_reportsPath, otherFile), "Size report notes");

        int exitCode = Program.Main([_docsRoot.FullName, "--dbsize", "--dbsize-src", _reportsPath]);

        Assert.That(exitCode, Is.Zero);
        foreach (string page in new[] { _currentPage, _versionedPage })
        {
            using (Assert.EnterMultipleScope())
            {
                string[] tabs = [.. File.ReadLines(page).Where(line => line.StartsWith("<TabItem", StringComparison.Ordinal))];
                Assert.That(tabs, Is.EqualTo(new[] { "<TabItem value=\"mainnet\" label=\"Mainnet\">" }), page);
                Assert.That(File.ReadAllText(page), Does.Contain("**Total: 2 GB**"), page);
            }
        }
    }

    [Test]
    public void Reports_without_json_fail_and_leave_database_pages_unchanged()
    {
        const string metricsTemplate = "<!--[start autogen]-->\nOld metrics\n<!--[end autogen]-->\n";
        File.WriteAllText(Path.Combine(_reportsPath, "README.txt"), "Size report notes");
        string metricsPage = Path.Combine(_docsRoot.CreateSubdirectory("docs/monitoring/metrics").FullName, "metrics.md");
        File.WriteAllText(metricsPage, metricsTemplate);

        int exitCode = Program.Main([_docsRoot.FullName, "--dbsize", "--dbsize-src", _reportsPath, "--metrics"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(File.ReadAllText(_currentPage), Is.EqualTo(Template), _currentPage);
            Assert.That(File.ReadAllText(_versionedPage), Is.EqualTo(Template), _versionedPage);
            Assert.That(File.ReadAllText(metricsPage), Does.Not.Contain("Old metrics"), metricsPage);
        }
    }
}
