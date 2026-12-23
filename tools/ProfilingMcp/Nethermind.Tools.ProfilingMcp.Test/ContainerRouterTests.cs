// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Text.Json;
using NUnit.Framework;

namespace Nethermind.Tools.ProfilingMcp.Test;

public class ContainerRouterTests
{
    [Test]
    public void Splits_the_target_from_the_tool_arguments()
    {
        Dictionary<string, JsonElement> arguments = new()
        {
            ["pid"] = JsonSerializer.SerializeToElement(1),
            ["container"] = JsonSerializer.SerializeToElement("nethermind-hoodi"),
            ["dockerHost"] = JsonSerializer.SerializeToElement("node1"),
        };

        bool routed = ContainerRouter.TryTakeTarget(arguments, out string? dockerHost, out string? container, out Dictionary<string, JsonElement> rest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(routed, Is.True);
            Assert.That((dockerHost, container), Is.EqualTo(("node1", "nethermind-hoodi")));
            Assert.That(rest.Keys, Is.EquivalentTo(new[] { "pid" }));
        }
    }

    [TestCase(null)]
    [TestCase("null")]
    public void Leaves_calls_without_a_container_on_this_machine(string? container)
    {
        Dictionary<string, JsonElement> arguments = new() { ["pid"] = JsonSerializer.SerializeToElement(1) };
        if (container is not null)
            arguments["container"] = JsonElement.Parse(container);

        Assert.That(ContainerRouter.TryTakeTarget(arguments, out _, out _, out _), Is.False);
    }

    [TestCase("container", "\"\"")]
    [TestCase("container", "\" \"")]
    [TestCase("container", "5")]
    [TestCase("dockerHost", "\"\"")]
    [TestCase("dockerHost", "[\"node1\"]")]
    public void Refuses_a_target_argument_that_is_not_a_name(string argument, string json)
    {
        Dictionary<string, JsonElement> arguments = new()
        {
            ["container"] = JsonSerializer.SerializeToElement("nethermind-hoodi"),
            [argument] = JsonElement.Parse(json),
        };

        Assert.That(() => ContainerRouter.TryTakeTarget(arguments, out _, out _, out _), Throws.InstanceOf<ModelContextProtocol.McpException>());
    }

    [Test]
    public void Refuses_an_engine_without_a_container()
    {
        Dictionary<string, JsonElement> arguments = new() { ["dockerHost"] = JsonSerializer.SerializeToElement("node1") };

        Assert.That(() => ContainerRouter.TryTakeTarget(arguments, out _, out _, out _), Throws.InstanceOf<ModelContextProtocol.McpException>());
    }

    [Test]
    public void Adds_the_target_to_a_tool_schema()
    {
        JsonElement schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { pid = new { type = "integer" } }, required = new[] { "pid" } });

        JsonElement properties = ContainerRouter.WithTargetArguments(schema).GetProperty("properties");

        Assert.That(properties.EnumerateObject().Select(static p => p.Name), Is.EquivalentTo(new[] { "pid", "container", "dockerHost" }));
    }

    [TestCase(null, new string[0])]
    [TestCase("node1", new[] { "--context", "node1" })]
    [TestCase("ssh://ahk@node1", new[] { "--host", "ssh://ahk@node1" })]
    public void Selects_the_engine(string? dockerHost, string[] expected) =>
        Assert.That(ContainerSidecar.EngineArguments(dockerHost), Is.EqualTo(expected));

    [TestCase("linux/amd64", ExpectedResult = "linux-x64")]
    [TestCase("linux/arm64", ExpectedResult = "linux-arm64")]
    [TestCase("windows/amd64", ExpectedResult = null)]
    public string? Picks_the_linux_build_for_the_engine(string platform) => ContainerSidecar.BuildFolder(platform);

    [TestCase("/profmcp/Nethermind.Tools.ProfilingMcp\0", ExpectedResult = true)]
    [TestCase("/profmcp/Nethermind.Tools.ProfilingMcp\0--sidecar-idle\0", ExpectedResult = false)]
    [TestCase("/nethermind/nethermind\0--config=hoodi\0", ExpectedResult = false)]
    [TestCase("", ExpectedResult = false)]
    public bool Tells_servers_from_the_idle_process_and_the_target(string cmdline) => ContainerSidecar.IsServer(cmdline);

    [TestCase(null, ExpectedResult = null)]
    [TestCase("", ExpectedResult = null)]
    [TestCase("host", ExpectedResult = "shares the host's process namespace (--pid=host)")]
    [TestCase("container:3f2a6b", ExpectedResult = "shares the process namespace of another container (--pid=container:3f2a6b)")]
    public string? Refuses_a_target_without_a_process_namespace_of_its_own(string? pidMode) => ContainerSidecar.CheckPidMode(pidMode);

    [TestCase("PATH=/usr/bin\0", null, null)]
    [TestCase("TMPDIR=/data/tmp/\0", "/data/tmp", null)]
    [TestCase("TMPDIR=/tmp\0", null, null)]
    [TestCase("TMPDIR=/data/tmp\0", null, "runs with TMPDIR=/data/tmp, but the container's configuration has TMPDIR=unset (/tmp),")]
    [TestCase("PATH=/usr/bin\0", "/data/tmp", "runs with TMPDIR=unset (/tmp), but the container's configuration has TMPDIR=/data/tmp,")]
    [TestCase("TMPDIR=/data/tmp\0DOTNET_EnableDiagnostics=0\0", null, "disables the .NET diagnostics port")]
    [TestCase("DOTNET_EnableDiagnostics=0\0PROFILING_MCP_SIDECAR=profmcp-3f2a6b9c1d0e-0123456789ab\0", null, null)]
    public void Tells_why_the_sidecar_cannot_see_a_process(string environ, string? configured, string? expected) =>
        Assert.That(ContainerSidecar.UnreachableReason(environ, configured), expected is null ? Is.Null : Does.StartWith(expected));

    [TestCase(null, ExpectedResult = true)]
    [TestCase("NETHERMIND", ExpectedResult = true)]
    [TestCase("/APP/", ExpectedResult = true)]
    [TestCase("geth", ExpectedResult = false)]
    public bool Lists_unreachable_processes_only_when_they_match_the_filter(string? filter) =>
        ProcessTools.Matches(filter, "nethermind", "/app/nethermind");

    [Test]
    public void Keeps_the_results_of_a_container_apart_from_one_that_later_takes_its_name() =>
        Assert.That(ContainerSidecar.VolumeName("3f2a6b9c1d0e" + new string('a', 52)), Is.Not.EqualTo(ContainerSidecar.VolumeName("9c1d0e3f2a6b" + new string('a', 52))));

    [TestCase("/tmp", ExpectedResult = null)]
    [TestCase("/tmp/dotnet", ExpectedResult = null)]
    [TestCase("/var/tmp", ExpectedResult = null)]
    [TestCase("/nethermind/tmp", ExpectedResult = null)]
    [TestCase("/etc/ld.so.preload", ExpectedResult = "is under /etc, a system folder of the sidecar, so it is not linked")]
    [TestCase("/usr/local/sbin/perf", ExpectedResult = "is under /usr, a system folder of the sidecar, so it is not linked")]
    [TestCase("/var/lib/tmp", ExpectedResult = "is under /var, a system folder of the sidecar, so it is not linked")]
    [TestCase("/tmp/../etc/ld.so.preload", ExpectedResult = "is not a normalized path")]
    [TestCase("tmp", ExpectedResult = "is not an absolute path")]
    [TestCase("/", ExpectedResult = "is the root folder")]
    public string? Links_a_target_temp_folder_only_outside_sidecar_system_folders(string tmpdir) => ContainerSidecar.CheckTargetTempFolder(tmpdir);

    [TestCase(null, ExpectedResult = 30)]
    [TestCase("", ExpectedResult = 30)]
    [TestCase("5", ExpectedResult = 5)]
    [TestCase("0", ExpectedResult = 0)]
    [TestCase("-1", ExpectedResult = 30)]
    public double Reads_the_sidecar_idle_limit(string? minutes) => ContainerSidecar.IdleLimit(minutes).TotalMinutes;

    [TestCase("/tmp", ExpectedResult = "/data/tmp")]
    [TestCase("/var/tmp/x", ExpectedResult = "/data/tmp/x")]
    [TestCase("/app/tmp", ExpectedResult = "/app/scratch")]
    [TestCase("/up/tmp", ExpectedResult = "/data/tmp")]
    [TestCase("/missing/tmp", ExpectedResult = "/missing/tmp")]
    [TestCase("/", ExpectedResult = "/")]
    public string Resolves_a_temp_folder_within_the_target_root(string path)
    {
        // /tmp -> /data/tmp, /var/tmp -> ../tmp (so /tmp again), /app/tmp -> scratch, /up -> /app/.. (the root).
        Dictionary<string, string> links = new()
        {
            ["/tmp"] = "/data/tmp",
            ["/var/tmp"] = "../tmp",
            ["/app/tmp"] = "scratch",
            ["/up"] = "/app/..",
        };

        return ContainerSidecar.ResolveWithinRoot(path, links.GetValueOrDefault);
    }

    [Test]
    public void Refuses_a_loop_of_symlinks() =>
        Assert.That(() => ContainerSidecar.ResolveWithinRoot("/a/tmp", new Dictionary<string, string> { ["/a"] = "/b", ["/b"] = "/a" }.GetValueOrDefault),
            Throws.InstanceOf<IOException>());

    [Test]
    [CancelAfter(30_000)]
    public void Stops_a_command_that_hangs([Values] bool requestCancelled)
    {
        (string command, string[] arguments) = OperatingSystem.IsWindows() ? ("ping", new[] { "-n", "30", "127.0.0.1" }) : ("sleep", new[] { "30" });
        using CancellationTokenSource request = new();
        if (requestCancelled)
            request.CancelAfter(TimeSpan.FromSeconds(1));
        Stopwatch elapsed = Stopwatch.StartNew();

        Assert.That(async () => await ContainerSidecar.RunAsync(command, arguments, requestCancelled ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(1), request.Token),
            requestCancelled ? Throws.InstanceOf<OperationCanceledException>() : Throws.InvalidOperationException.With.Message.Contains("did not finish within"));
        Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "the command is killed, not waited for");
    }

    [Test]
    public async Task Replaces_a_sidecar_that_is_gone_before_calling_it()
    {
        int starts = 0;
        ContainerRouter router = new((_, _) =>
        {
            starts++;
            return Task.FromException<ModelContextProtocol.Client.McpClient>(new InvalidOperationException("container restarted"));
        });

        Lazy<Task<ModelContextProtocol.Client.McpClient>> first = await router.LiveSidecarAsync((null, "node"));
        _ = first.Value;
        Lazy<Task<ModelContextProtocol.Client.McpClient>> second = await router.LiveSidecarAsync((null, "node"));
        _ = second.Value;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(starts, Is.EqualTo(2));
        }
    }

    [TestCase(null, ExpectedResult = "/tmp")]
    [TestCase("", ExpectedResult = "/tmp")]
    [TestCase("/", ExpectedResult = "/")]
    [TestCase("//", ExpectedResult = "/")]
    [TestCase("/data/tmp/", ExpectedResult = "/data/tmp")]
    public string Finds_the_target_temp_folder(string? tmpdir) => ContainerSidecar.TempFolder(tmpdir);

    [Test]
    public void Keeps_a_sidecar_that_is_starting_and_drops_one_that_failed_to_start()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ContainerRouter.IsGone(new TaskCompletionSource<ModelContextProtocol.Client.McpClient>().Task), Is.False);
            Assert.That(ContainerRouter.IsGone(Task.FromException<ModelContextProtocol.Client.McpClient>(new InvalidOperationException())), Is.True);
        }
    }
}
