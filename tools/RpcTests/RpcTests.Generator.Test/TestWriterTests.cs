// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Net.Sockets;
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
            await writer.WriteAsync(CreateTest("B.json", 4));
            Assert.That(writer.OutputCount, Is.EqualTo(2));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(firstPath), Is.EqualTo(FormatTests(("A.json", 1), ("./A.json", 3))));
            Assert.That(File.ReadAllText(secondPath), Is.EqualTo(FormatTests(("B.json", 2), ("B.json", 4))));
        }
    }

    [TestCase("A.json", "a.json")]
    [TestCase("Net/x.json", "net/x.json")]
    public async Task Case_variants_follow_the_destination_file_system(string first, string second)
    {
        string firstPath = Path.Join(_directory.FullName, first);
        string secondPath = Path.Join(_directory.FullName, second);
        Directory.CreateDirectory(Path.Join(_directory.FullName, Path.GetDirectoryName(first)));
        Directory.CreateDirectory(Path.Join(_directory.FullName, Path.GetDirectoryName(second)));
        File.WriteAllText(secondPath, "Previous run");
        bool sameFile = File.Exists(firstPath);
        ExecutionArgs args = CreateArgs();

        await using (TestWriter writer = new(new Filter(args), args.OutputPath))
        {
            await writer.WriteAsync(CreateTest(first, 1));
            await writer.WriteAsync(CreateTest(second, 2));
            await writer.WriteAsync(CreateTest("B.json", 3));
            await writer.WriteAsync(CreateTest(first, 4));
            await writer.WriteAsync(CreateTest(second, 5));
            Assert.That(writer.OutputCount, Is.EqualTo(sameFile ? 2 : 3));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadResults(firstPath), Is.EqualTo(sameFile ? new[] { 1, 2, 4, 5 } : [1, 4]));
            Assert.That(ReadResults(secondPath), Is.EqualTo(sameFile ? new[] { 1, 2, 4, 5 } : [2, 5]));
        }
    }

    [Test]
    public async Task Output_failure_is_reported_on_first_write()
    {
        ExecutionArgs args = CreateArgs();
        await using TestWriter writer = new(new Filter(args), args.OutputPath);
        await Assert.ThatAsync(() => writer.WriteAsync(CreateTest("missing/A.json", 1)),
            Throws.TypeOf<DirectoryNotFoundException>());
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Writer_failure_stops_a_blocked_report_producer(CancellationToken ct)
    {
        string input = Path.Join(_directory.FullName, "report.jsonl");
        // Exceed both bounded queues even after the writer accepts the first test.
        File.WriteAllLines(input, new[] { "missing/A.json", "B.json", "B.json", "B.json", "B.json" }
            .Select(id => $$$"""
                {"method":"eth_blockNumber","id":"{{{id}}}"}
                {"response":{"id":"{{{id}}}","result":1}}
                """));

        await Assert.ThatAsync(() => TestGenerator.GenerateAsync(CreateArgs(input), ct),
            Throws.TypeOf<DirectoryNotFoundException>());
        Assert.That(File.Exists(Path.Join(_directory.FullName, "B.json")), Is.False);
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Failure_stops_a_blocked_live_producer([Values] bool senderFails, CancellationToken ct)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Uri client = new($"http://{listener.LocalEndpoint}/");
        string input = Path.Join(_directory.FullName, "requests.jsonl");
        File.WriteAllLines(input, Enumerable.Repeat("""{"method":"eth_blockNumber","id":"missing/A.json"}""", 5));

        // Only respond to the first request. A writer failure must also cancel any outstanding request.
        Task<int> generation = TestGenerator.GenerateAsync(CreateArgs(input, client), ct);
        using TcpClient connection = await listener.AcceptTcpClientAsync(ct);
        NetworkStream stream = connection.GetStream();
        await stream.ReadAtLeastAsync(new byte[4096], 1, cancellationToken: ct);
        byte[] response = senderFails
            ? "HTTP/1.1 500 Error\r\nContent-Length: 0\r\n\r\n"u8.ToArray()
            : "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}"u8.ToArray();
        await stream.WriteAsync(response, ct);

        if (senderFails)
            await Assert.ThatAsync(() => generation,
                Throws.TypeOf<AggregateException>().With.InnerException.TypeOf<HttpRequestException>());
        else
            await Assert.ThatAsync(() => generation, Throws.TypeOf<DirectoryNotFoundException>());
    }

    [TestCase(32, 4096)]
    [TestCase(1, 128 * 1024)]
    public async Task Large_output_is_written_before_close_and_can_be_continued(int count, int payloadSize)
    {
        ExecutionArgs args = CreateArgs();
        string path = Path.Join(_directory.FullName, "A.json");
        await using (TestWriter writer = new(new Filter(args), args.OutputPath))
        {
            TestCase test = CreateTest("A.json", 1);
            test.Request["data"] = new string('x', payloadSize);
            for (int i = 0; i < count; i++)
                await writer.WriteAsync(test);

            Assert.That(new FileInfo(path).Length, Is.Positive);
            await writer.WriteAsync(CreateTest("A.json", 2));
        }

        Assert.That(ReadResults(path), Is.EqualTo(Enumerable.Repeat(1, count).Append(2)));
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

    private ExecutionArgs CreateArgs(string? input = null, Uri? client = null) => new()
    {
        InputCapacity = 1,
        WriterCapacity = 1,
        Sources = input is null ? [] : [new FilePos(input, 0)],
        Client = client,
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
