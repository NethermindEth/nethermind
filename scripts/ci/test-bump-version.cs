#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:include ../version.helpers.cs
#:include script-process.helpers.cs
using System.Text;

var root = ScriptVersion.Root();
var temporary = Directory.CreateTempSubdirectory("version bump ");
var count = 0;
var failed = 0;
try
{
    foreach (var script in new[] { "bump-version", "version" })
    {
        var build = await Run("build", Path.Combine(root, "scripts", script + ".cs"), "--output", temporary.FullName);
        if (build.Code != 0) throw new InvalidOperationException($"{script} build failed: {build.Output}{build.Error}");
    }

    const string commented = "    <!-- <VersionPrefix>2.3.0</VersionPrefix> -->\n";
    const string commentedLines = "    <!--\n    <VersionPrefix>0.0.1</VersionPrefix>\n    -->\n";
    foreach (var (branch, current, expected, success, comment) in new[]
    {
        ("release/1.31.0", "1.31.0", "1.32.0", true, ""),
        ("release/2.0.0", "2.0.0", "2.1.0", true, ""),
        ("release/1.31.0", "1.32.0", "1.32.0", true, ""),
        ("release/1.31.1", "1.31.1", "1.32.0", false, ""),
        ("releases/1.31.0", "1.31.0", "1.32.0", false, ""),
        ("feature/something", "1.31.0", "1.32.0", false, ""),
        ("release/1.31.0", "1.40.0", "1.32.0", true, ""),
        ("release/1.32.0", "1.32.0", "1.33.0", true, ""),
        ("release/1.31.1", "1.31.0", "1.32.0", false, ""),
        ("release/2.3.0", "", "2.4.0", true, ""),
        ("release/2.3.0", (string?)null, "2.4.0", false, ""),
        ("release/2.3.0", null, "2.4.0", false, commented),
        ("release/2.3.0", "2.3.0", "2.4.0", true, commented),
        ("release/2.3.0", "2.3.0", "2.4.0", true, commentedLines)
    })
    {
        string Props(string? value) => $"<Project>\n  <PropertyGroup>\n{comment}{(value is null ? "" : $"    <VersionPrefix>{value}</VersionPrefix>\n")}    <VersionSuffix>preview</VersionSuffix>\n  </PropertyGroup>\n</Project>\n";
        var name = $"{branch}/{(current switch { null => "missing VersionPrefix", "" => "empty VersionPrefix", _ => current })}{(comment.Length == 0 ? "" : comment == commented ? " with commented VersionPrefix" : " with multiline commented VersionPrefix")}";
        await Bump(name, branch, Props(current), current, success ? Props(expected) : null, expected,
            error: current is null ? "declares no <VersionPrefix>" : null);
    }
    const string element = "<VersionPrefix>2.3.0</VersionPrefix>";
    const string bumped = "<VersionPrefix>2.4.0</VersionPrefix>";
    const string innerComment = "<!-- was <VersionPrefix>2.2.0</VersionPrefix> -->";
    const string cdata = "<Notes><![CDATA[<VersionPrefix>1.9.0</VersionPrefix>]]></Notes>";
    const string trailingComment = " <!-- <VersionPrefix>1.9.0</VersionPrefix> -->";
    const string equalGroups = "<PropertyGroup Condition=\"'$(Configuration)' == 'Debug'\">" + bumped + "</PropertyGroup>" +
        "<PropertyGroup Condition=\"'$(Configuration)' != 'Debug'\">" + bumped + "</PropertyGroup>";
    await Bump("self-closing prefix", "release/2.3.0", Project("<VersionPrefix />"), "", Project(bumped), "2.4.0");
    await Bump("CDATA is not a prefix", "release/2.3.0", Project(cdata), null, null, "2.4.0", error: "declares no <VersionPrefix>");
    await Bump("unrelated CDATA survives", "release/2.3.0", Project(cdata + element), "2.3.0", Project(cdata + bumped), "2.4.0");
    await Bump("closing tag in an inner comment", "release/2.3.0",
        Project("<VersionPrefix>2.3.0" + innerComment + "</VersionPrefix>"), "2.3.0",
        Project("<VersionPrefix>2.4.0" + innerComment + "</VersionPrefix>"), "2.4.0");
    await Bump("conflicting declarations", "release/2.3.0", Project(element + bumped), null, null, "2.4.0", error: "conflicting <VersionPrefix>");
    await Bump("matching conditional declarations are a no-op", "release/2.3.0",
        $"<Project>{equalGroups}</Project>\n", "2.4.0", $"<Project>{equalGroups}</Project>\n", "2.4.0");
    foreach (var tool in new[] { "2.3.0", "9.0.0" })
        await Bump($"ProjectExtensions prefix {tool} is not a declaration", "release/2.3.0",
            $"<Project><PropertyGroup>{element}</PropertyGroup>{Extension(tool)}</Project>\n", "2.3.0",
            $"<Project><PropertyGroup>{bumped}</PropertyGroup>{Extension(tool)}</Project>\n", "2.4.0");
    await Bump("nested Choose prefix is bumped", "release/2.3.0",
        $"<Project><PropertyGroup>{element}</PropertyGroup>{NestedChoose(element)}</Project>\n", "2.3.0",
        $"<Project><PropertyGroup>{bumped}</PropertyGroup>{NestedChoose(bumped)}</Project>\n", "2.4.0");
    await Bump("prefix cannot introduce extra output lines", "release/2.3.0",
        Project("<VersionPrefix>2.3.0&#10;new_version=other</VersionPrefix>"), null, null, "2.4.0", error: "unusable");
    await Bump("single-line prefix need not be a Docker tag", "release/2.3.0",
        Project("<VersionPrefix>2.3.0+ci</VersionPrefix>"), "2.3.0+ci", Project(bumped), "2.4.0");
    const string note = "<Notes Value=\"line&#xA;break\">carriage&#xD;return</Notes>";
    await Bump("unrelated XML keeps meaningful escaped whitespace", "release/2.3.0",
        Project(note + element), "2.3.0", Project(note + bumped), "2.4.0");
    foreach (var lineEnding in new[] { "\r\n", "\r" })
        await Bump($"line endings with escaped whitespace ({lineEnding.Length}-char separator)", "release/2.3.0",
            Project(note + element).Replace("\n", lineEnding), "2.3.0",
            Project(note + bumped).Replace("\n", lineEnding), "2.4.0");
    foreach (var encoding in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode })
    {
        string Encoded(string property) => $"<?xml version=\"1.0\" encoding=\"{encoding.WebName}\"?>\n{Project(property + trailingComment)}";
        var format = $"{encoding.WebName} {(encoding.Preamble.IsEmpty ? "without" : "with")} BOM";
        await Bump($"{format}, CRLF update", "release/2.3.0",
            Encoded(element).Replace("\n", "\r\n"), "2.3.0", Encoded(bumped).Replace("\n", "\r\n"), "2.4.0", encoding);
        var noOp = Encoded(bumped).Replace("\n", "\r\n");
        await Bump($"{format}, no-op preserves bytes", "release/2.3.0", noOp, "2.4.0", noOp, "2.4.0", encoding);
    }

    var props = Path.Combine(temporary.FullName, "Directory.Build.props");
    foreach (var (name, project, expected) in new[]
    {
        ("only comments", Project(trailingComment), (string?)null),
        ("only CDATA", Project(cdata), null),
        ("comment after active prefix", Project(element + trailingComment + "<VersionSuffix>preview</VersionSuffix>"), "2.3.0-preview"),
        ("comment after active suffix", Project(element + "<VersionSuffix>preview</VersionSuffix><!-- <VersionSuffix>old</VersionSuffix> -->"), "2.3.0-preview"),
        ("empty suffix", Project(element + "<VersionSuffix />"), "2.3.0"),
        ("conflicting suffix", Project(element + "<VersionSuffix>preview</VersionSuffix><VersionSuffix>old</VersionSuffix>"), null),
        ("only item metadata", "<Project><ItemGroup><Example Include=\"test\"><VersionPrefix>2.3.0</VersionPrefix></Example></ItemGroup></Project>", null),
        ("suffix only in a conditional group", $"<Project><PropertyGroup>{element}</PropertyGroup>" +
            "<PropertyGroup Condition=\"false\"><VersionSuffix>preview</VersionSuffix></PropertyGroup></Project>", null),
        ("conditional suffix", Project(element + "<VersionSuffix Condition=\"false\">preview</VersionSuffix>"), null),
        ("suffix only in a Choose branch", $"<Project><PropertyGroup>{element}</PropertyGroup><Choose><When Condition=\"false\">" +
            "<PropertyGroup><VersionSuffix>preview</VersionSuffix></PropertyGroup></When></Choose></Project>", null),
        ("conditional prefix matching an unconditional one",
            Project(element + "<VersionPrefix Condition=\"false\">2.3.0</VersionPrefix><VersionSuffix>preview</VersionSuffix>"), "2.3.0-preview"),
        ("target properties are not evaluated", $"<Project><PropertyGroup>{element}</PropertyGroup>" +
            "<Target Name=\"Example\"><PropertyGroup><VersionSuffix>old</VersionSuffix></PropertyGroup></Target></Project>", "2.3.0"),
        ("ProjectExtensions properties are not evaluated", $"<Project><PropertyGroup>{element}</PropertyGroup>{Extension("9.0.0")}</Project>", "2.3.0"),
        ("suffix only in a nested Choose branch",
            $"<Project><PropertyGroup>{element}</PropertyGroup>{NestedChoose("<VersionSuffix>preview</VersionSuffix>")}</Project>", null)
    })
    {
        File.WriteAllText(props, project);
        var result = await Run(Path.Combine(temporary.FullName, "version.dll"), props);
        Check(expected is null ? result.Code == 1 && result.Output.Length == 0 :
            result.Code == 0 && result.Output == expected + Environment.NewLine, $"read {name}", result);
    }

    if (failed != 0) throw new InvalidOperationException($"Failed {failed} test(s).");
    Console.WriteLine($"Passed {count} tests.");
}
finally
{
    temporary.Delete(recursive: true);
}

static string Project(string declaration) => $"<Project>\n  <PropertyGroup>\n    {declaration}\n  </PropertyGroup>\n</Project>\n";
// MSBuild does not evaluate tool data in ProjectExtensions, even when it looks like project XML.
static string Extension(string version) => "<ProjectExtensions><Choose><When Condition=\"true\"><PropertyGroup>" +
    $"<VersionPrefix>{version}</VersionPrefix></PropertyGroup></When></Choose></ProjectExtensions>";
static string NestedChoose(string declaration) =>
    $"<Choose><When Condition=\"true\"><Choose><Otherwise><PropertyGroup>{declaration}</PropertyGroup></Otherwise></Choose></When></Choose>";

async Task Bump(string name, string branch, string contents, string? current, string? expectedContents, string expected,
    Encoding? encoding = null, string? error = null)
{
    var file = Path.Combine(temporary.FullName, "Directory.Build.props");
    encoding ??= new UTF8Encoding(false);
    File.WriteAllText(file, contents, encoding);
    var result = await Run(Path.Combine(temporary.FullName, "bump-version.dll"), $"refs/heads/{branch}", file);
    var output = $"needs_update={(current != expected ? "true" : "false")}\ncurrent_version={current}\nnew_version={expected}{Environment.NewLine}";
    var success = expectedContents is not null;
    var expectedBytes = encoding.GetPreamble().Concat(encoding.GetBytes(expectedContents ?? contents)).ToArray();
    Check(File.ReadAllBytes(file).AsSpan().SequenceEqual(expectedBytes) && (success
        ? result.Code == 0 && result.Output.EndsWith(output, StringComparison.Ordinal)
        : result.Code == 1 && result.Output.Length == 0 && (error is null || result.Error.Contains(error, StringComparison.Ordinal))), name, result);
}

static async Task<(int Code, string Output, string Error)> Run(params string[] args)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    return await ScriptProcess.Run("dotnet", args, timeout.Token);
}

void Check(bool condition, string name, (int Code, string Output, string Error) result)
{
    if (condition)
    {
        Console.WriteLine($"PASS: {name}");
        count++;
    }
    else
    {
        Console.Error.WriteLine($"FAIL: {name}: exit {result.Code}\n{result.Output}{result.Error}");
        failed++;
    }
}
