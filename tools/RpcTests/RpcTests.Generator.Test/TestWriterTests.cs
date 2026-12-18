// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using SmartFormat;

namespace Nethermind.RpcTests.Generator.Test;

public class TestWriterTests
{
    private DirectoryInfo _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("rpc-tests-generator-");

    [TearDown]
    public void TearDown() => _directory.Delete(recursive: true);

    [Test]
    public async Task Repeated_output_path_continues_its_file()
    {
        string firstPath = Path.Join(_directory.FullName, "A.json");
        string secondPath = Path.Join(_directory.FullName, "B.json");
        ExecutionArgs args = CreateArgs();

        await using (TestWriter writer = new(new Filter(args), args.OutputPath))
        {
            await writer.WriteAsync(CreateTest("A.json", 1));
            await writer.WriteAsync(CreateTest("B.json", 2));
            await writer.WriteAsync(CreateTest("./A.json", 3));
            await writer.WriteAsync(CreateTest("a.json", 4));
            await writer.WriteAsync(CreateTest("B.json", 5));
            Assert.That(writer.OutputCount, Is.EqualTo(2));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(firstPath), Is.EqualTo(FormatTests(("A.json", 1), ("./A.json", 3), ("a.json", 4))));
            Assert.That(File.ReadAllText(secondPath), Is.EqualTo(FormatTests(("B.json", 2), ("B.json", 5))));
        }
    }

    [Test]
    public async Task Output_failure_is_reported_on_dispose_not_while_writing()
    {
        ExecutionArgs args = CreateArgs();
        TestWriter writer = new(new Filter(args), args.OutputPath);

        await writer.WriteAsync(CreateTest(Path.Join("missing", "A.json"), 1));
        await writer.WriteAsync(CreateTest(Path.Join("missing", "A.json"), 2));

        Assert.That(async () => await writer.DisposeAsync(), Throws.InstanceOf<DirectoryNotFoundException>());
    }

    [Test]
    public async Task Consecutive_tests_share_one_output_and_replace_previous_run()
    {
        string path = Path.Join(_directory.FullName, "A.json");
        File.WriteAllText(path, "Previous run");
        ExecutionArgs args = CreateArgs();

        await using (TestWriter writer = new(new Filter(args), args.OutputPath))
        {
            await writer.WriteAsync(CreateTest("A.json", 1));
            await writer.WriteAsync(CreateTest("./A.json", 2));
            Assert.That(writer.OutputCount, Is.EqualTo(1));
        }

        Assert.That(ReadResults(path), Is.EqualTo(new[] { 1, 2 }));
    }

    private ExecutionArgs CreateArgs() => new()
    {
        Sources = [],
        Client = null,
        Parallelism = 1,
        Methods = [],
        MinBlocks = null,
        MaxBlocks = null,
        MinResultLen = null,
        OutputPath = Smart.Default.Parser.ParseFormat(Path.Join(_directory.FullName, "{RequestId}").Replace(@"\", @"\\"))
    };

    private static TestCase CreateTest(string id, int result) => new(
        new TestInfo(new FilePos("requests.jsonl", 0), 0, new JsonObject { ["id"] = id }),
        new JsonObject { ["id"] = id, ["result"] = result });

    /// <summary>Formats the tests the way one indented writer over the whole array does.</summary>
    private static string FormatTests(params (string Id, int Result)[] tests)
    {
        JsonArray array = [.. tests.Select(test => (JsonNode)new JsonObject
        {
            ["request"] = new JsonObject { ["id"] = test.Id },
            ["response"] = new JsonObject { ["id"] = test.Id, ["result"] = test.Result }
        })];
        return array.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static int[] ReadResults(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return [.. document.RootElement.EnumerateArray().Select(test => test.GetProperty("response").GetProperty("result").GetInt32())];
    }
}
