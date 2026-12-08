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
    public async Task Rejects_nonconsecutive_output_path_and_keeps_both_files(
        [Values("A.json", "./A.json")] string repeatedPath)
    {
        string firstPath = Path.Join(_directory.FullName, "A.json");
        string secondPath = Path.Join(_directory.FullName, "B.json");
        ExecutionArgs args = CreateArgs();

        await using (TestWriter writer = new(new Filter(args), args.OutputPath))
        {
            await writer.WriteAsync(CreateTest("A.json", 1));
            await writer.WriteAsync(CreateTest("B.json", 2));

            await Assert.ThatAsync(() => writer.WriteAsync(CreateTest(repeatedPath, 3)),
                Throws.TypeOf<IOException>().With.Message.Contains(firstPath));
            Assert.That(writer.OutputCount, Is.EqualTo(2));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadResults(firstPath), Is.EqualTo(new[] { 1 }));
            Assert.That(ReadResults(secondPath), Is.EqualTo(new[] { 2 }));
        }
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

    [Test]
    [CancelAfter(15_000)]
    public async Task Generation_stops_reading_when_a_repeated_path_faults_the_writer(CancellationToken ct)
    {
        string input = Path.Join(_directory.FullName, "requests.jsonl");
        using (StreamWriter report = File.CreateText(input))
        {
            report.WriteLine("""
                {"method":"eth_blockNumber","id":"A.json"}
                {"response":{"id":"A.json","result":1}}
                {"method":"eth_blockNumber","id":"B.json"}
                {"response":{"id":"B.json","result":2}}
                {"method":"eth_blockNumber","id":"A.json"}
                {"response":{"id":"A.json","result":3}}
                """);

            // More accepted tests than the input queue can hold once the writer stops draining it.
            for (int i = 0; i < 100_001; i++)
            {
                report.WriteLine("""{"method":"eth_blockNumber","id":"C.json"}""");
                report.WriteLine("""{"response":{"id":"C.json","result":"0x1"}}""");
            }
        }

        string firstPath = Path.Join(_directory.FullName, "A.json");
        await Assert.ThatAsync(() => TestGenerator.GenerateAsync(CreateArgs(new FilePos(input, 0)), ct),
            Throws.TypeOf<IOException>().With.Message.Contains(firstPath));
        Assert.That(ReadResults(firstPath), Is.EqualTo(new[] { 1 }));
    }

    private ExecutionArgs CreateArgs(params FilePos[] sources) => new()
    {
        Sources = sources,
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

    private static int[] ReadResults(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return [.. document.RootElement.EnumerateArray().Select(test => test.GetProperty("response").GetProperty("result").GetInt32())];
    }
}
