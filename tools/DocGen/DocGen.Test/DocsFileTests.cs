// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using NUnit.Framework;

namespace Nethermind.DocGen.Test;

public class DocsFileTests
{
    private DirectoryInfo _directory = null!;
    private string _page = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("nethermind-docgen-");
        _page = Path.Join(_directory.FullName, "page.md");
    }

    [TearDown]
    public void TearDown() => _directory.Delete(recursive: true);

    [Test]
    public void Replaces_the_content_between_the_marks_keeping_the_rest()
    {
        File.WriteAllText(_page, "Intro\n<!--[start autogen]-->\nOld\nlines\n<!--[end autogen]-->\nOutro\n");

        DocsFile.ReplaceAutogen(_page, writer => writer.WriteLine("New"));

        Assert.That(File.ReadAllText(_page), Is.EqualTo("Intro\n<!--[start autogen]-->\n\nNew\n<!--[end autogen]-->\nOutro\n"));
    }

    [TestCase("Intro\nOld\n<!--[end autogen]-->\nOutro\n", TestName = "No start mark")]
    [TestCase("Intro\n<!--[start autogen]-->\nOld\nOutro\n", TestName = "No end mark")]
    public void Leaves_a_page_without_both_marks_unchanged(string page)
    {
        File.WriteAllText(_page, page);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => DocsFile.ReplaceAutogen(_page, writer => writer.WriteLine("New")), Throws.InstanceOf<InvalidDataException>());
            Assert.That(File.ReadAllText(_page), Is.EqualTo(page));
            Assert.That(_directory.GetFiles().Select(f => f.Name), Is.EquivalentTo(new[] { "page.md" }), "the temp file is deleted");
        }
    }

    [TestCase("Plain text", ExpectedResult = "Plain text")]
    [TestCase("Less than a < b", ExpectedResult = @"Less than a \< b")]
    [TestCase("An {expression}", ExpectedResult = @"An \{expression}")]
    [TestCase("`<code>` and <tag>", ExpectedResult = @"`<code>` and \<tag>")]
    [TestCase("`{code}` and {expression}", ExpectedResult = @"`{code}` and \{expression}")]
    public string Escapes_jsx_outside_code_spans(string text) => MdxText.Escape(text);

    [TestCase("Plain text", ExpectedResult = "\"Plain text\"")]
    [TestCase("A \"quoted\" word", ExpectedResult = "\"A \\\"quoted\\\" word\"")]
    [TestCase(@"C:\path", ExpectedResult = "\"C:\\\\path\"")]
    [TestCase("Colon: and # hash", ExpectedResult = "\"Colon: and # hash\"")]
    public string Quotes_yaml_strings(string text) => MdxText.YamlString(text);
}
