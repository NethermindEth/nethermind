// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using Nethermind.Core.Test.IO;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

/// <summary>The upstream signer fixtures: streaming cases and the genesis and identity files of each fixture.</summary>
internal static class RollupXUpstreamCases
{
    internal static string Root => UpstreamVectors.PathOf(UpstreamVectors.RollupXSigner);

    internal static JsonDocument ReadCase(string directory, string file) => ReadFixture(directory, "streaming-v2", file);

    internal static JsonDocument ReadFixture(string directory, string fixture, string file)
    {
        if (fixture.Contains('/') || fixture.Contains('\\') || fixture.Contains("..") || file.Contains('/') || file.Contains('\\'))
            throw new InvalidDataException("upstream vector files must be direct children of their fixture directory");
        string path = Path.Combine(directory, fixture, file);
        Assert.That(new FileInfo(path).Length, Is.InRange(1L, 8L * 1024 * 1024), "the upstream vector has a bounded size");
        return JsonDocument.Parse(File.ReadAllBytes(path));
    }
}

public class RollupXUpstreamCasesTests
{
    [TestCase(null, true, typeof(AssertionException), TestName = "UpstreamRoot_MissingRequiredCheckout_Fails")]
    [TestCase("", true, typeof(AssertionException), TestName = "UpstreamRoot_EmptyRequiredCheckout_Fails")]
    [TestCase(null, false, typeof(IgnoreException), TestName = "UpstreamRoot_MissingOptionalCheckout_Ignores")]
    public void UpstreamRoot_MissingCheckout_FailsOnlyWhenRequired(string? root, bool required, Type error) =>
        Assert.That(() => UpstreamVectors.Root(root, required, UpstreamVectors.RollupXVariable), Throws.TypeOf(error),
            "a broken CI checkout cannot silently skip the upstream vectors");

    [Test]
    public void ReadCase_UpstreamLayout_ReadsStreamingCaseAndFixtureGenesis()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "streaming-v2"));
        Directory.CreateDirectory(Path.Combine(directory.Path, "native"));
        File.WriteAllText(Path.Combine(directory.Path, "streaming-v2", "baseline-lookup.json"), "{\"selected\":77}");
        File.WriteAllText(Path.Combine(directory.Path, "native", "l2-genesis.json"), "{\"selectedGenesis\":42}");

        using JsonDocument data = RollupXUpstreamCases.ReadCase(directory.Path, "baseline-lookup.json");
        using JsonDocument genesis = RollupXUpstreamCases.ReadFixture(directory.Path, "native", "l2-genesis.json");

        Assert.That((data.RootElement.GetProperty("selected").GetInt32(), genesis.RootElement.GetProperty("selectedGenesis").GetInt32()), Is.EqualTo((77, 42)),
            "a case and its fixture genesis come from the upstream directory layout");
    }

    [TestCase("streaming-v2", "../other.json", TestName = "ReadFixture_ParentPath_Rejects")]
    [TestCase("streaming-v2", "sub/other.json", TestName = "ReadFixture_Subdirectory_Rejects")]
    [TestCase("..", "l2-genesis.json", TestName = "ReadFixture_ParentFixture_Rejects")]
    public void ReadFixture_UnsafeName_RejectsBeforeReading(string fixture, string file) =>
        Assert.That(() => RollupXUpstreamCases.ReadFixture("unused", fixture, file), Throws.TypeOf<InvalidDataException>(),
            "fixture identities cannot escape the upstream directory");
}
