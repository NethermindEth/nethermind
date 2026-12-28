// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api.Extensions;
using Nethermind.Config;
using Nethermind.Core.Test.IO;
using NUnit.Framework;

namespace Nethermind.Runner.Test;

/// <summary>Runs the runner binary built next to the tests and checks how its process ends.</summary>
public partial class RunnerProcessTests
{
    [TestCase(new[] { "--version" }, ExitCodes.Ok)]
    [TestCase(new[] { "--config", "no-such-configuration" }, ExitCodes.GeneralError)]
    public async Task Exits_with(string[] args, int expectedExitCode)
    {
        using RunnerProcess runner = new(args);

        Assert.That(await runner.WaitForExitAsync(), Is.EqualTo(expectedExitCode), runner.Output);
    }

    [Test]
    public async Task Leftover_of_a_removed_plugin_does_not_stop_the_start([Values("Nethermind.Optimism", "Nethermind.Shutter", "Nethermind.StateComposition")] string plugin)
    {
        using TempPath dataDirectory = TempPath.GetTempDirectory();
        using TempPath pluginsDirectory = TempPath.GetTempDirectory();
        SaveIncompatiblePlugin(pluginsDirectory.Path, plugin);
        using RunnerProcess runner = StartIsolatedNode(dataDirectory.Path, "--plugins-dir", pluginsDirectory.Path);

        await runner.WaitForOutputAsync("Initialization Completed");

        Assert.That(runner.Output, Does.Contain($"Skipped plugin {plugin}"));
    }

    [Test]
    public async Task Incompatible_third_party_plugin_stops_the_start()
    {
        using TempPath dataDirectory = TempPath.GetTempDirectory();
        using TempPath pluginsDirectory = TempPath.GetTempDirectory();
        SaveIncompatiblePlugin(pluginsDirectory.Path, "Acme.Plugin");
        using RunnerProcess runner = StartIsolatedNode(dataDirectory.Path, "--plugins-dir", pluginsDirectory.Path);

        int exitCode = await runner.WaitForExitAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(ExitCodes.GeneralError), runner.Output);
            Assert.That(runner.Output, Does.Contain("Failed to load plugin Acme.Plugin"));
        }
    }

    [TestCase("Initialization Completed")]
    // Logged in the synchronous part of the start, before System.CommandLine holds the action's task.
    [TestCase("Generating private key for the node")]
    [Platform(Exclude = "Win")]
    public async Task Sigterm_stops_the_node_with_its_exit_code(string logLine)
    {
        using TempPath dataDirectory = TempPath.GetTempDirectory();
        using RunnerProcess runner = StartIsolatedNode(dataDirectory.Path);

        await runner.WaitForOutputAsync(logLine);
        runner.Terminate();

        await AssertStoppedWith(runner, ExitCodes.SigTerm);
    }

    [Test]
    [Platform(Exclude = "Win")]
    public async Task Keccak_cache_bits_are_applied_before_cache_initialization()
    {
        using TempPath dataDirectory = TempPath.GetTempDirectory();
        using RunnerProcess runner = StartIsolatedNode(dataDirectory.Path, "--Init.KeccakCacheBits", "17");

        await runner.WaitForOutputAsync("Initialization Completed");
        Assert.That(runner.Output, Does.Contain("Keccak cache: using 17-bit (16 MiB) native cache."), runner.Output);

        runner.Terminate();
        await AssertStoppedWith(runner, ExitCodes.SigTerm);
    }

    [Test]
    [Platform(Exclude = "Win")]
    public async Task Second_sigterm_after_an_early_one_waits_for_the_node_to_stop()
    {
        using TempPath dataDirectory = TempPath.GetTempDirectory();
        using RunnerProcess runner = StartIsolatedNode(dataDirectory.Path);

        await runner.WaitForOutputAsync("Generating private key for the node");
        runner.Terminate();
        // The last line of the synchronous start. System.CommandLine then returns early and removes its signal handlers,
        // while the node stops only after a step that does not observe the cancellation, more than a second later.
        await runner.WaitForOutputAsync("System.Diagnostics.Metrics disabled");
        await Task.Delay(100);
        Assume.That(runner.HasExited, Is.False, "The node stopped before the second signal could be sent");
        runner.Terminate();

        await AssertStoppedWith(runner, ExitCodes.SigTerm);
    }

    [Test]
    [Platform("Linux")]
    public async Task Default_data_directory_follows_XDG_DATA_HOME_unless_Init_DataDir_is_set([Values] bool initDataDirSet)
    {
        // The Docker images set XDG_DATA_HOME to keep the data in their volumes, while Init.DataDir still takes precedence.
        // Unique names keep data that other tests leave next to the executable from deciding the data directory.
        string dbPath = $"db-{Guid.NewGuid():N}";
        string keyStoreDirectory = $"keystore-{Guid.NewGuid():N}";
        using TempPath userDataDirectory = TempPath.GetTempDirectory();
        using TempPath initDataDirectory = TempPath.GetTempDirectory();
        string[] arguments = ["--Init.BaseDbPath", dbPath, "--KeyStore.KeyStoreDirectory", keyStoreDirectory,
            .. initDataDirSet ? ["--Init.DataDir", initDataDirectory.Path] : Array.Empty<string>()];
        string output;
        using (RunnerProcess runner = StartIsolatedNodeWith(new Dictionary<string, string> { ["XDG_DATA_HOME"] = userDataDirectory.Path }, arguments))
        {
            await runner.WaitForOutputAsync("Initialization Completed");
            output = runner.Output;
        }

        string dataDirectory = initDataDirSet ? initDataDirectory.Path : Path.Combine(userDataDirectory.Path, "nethermind");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(Path.Combine(dataDirectory, dbPath)), Is.True, output);
            Assert.That(Directory.Exists(Path.Combine(dataDirectory, keyStoreDirectory)), Is.True, output);
        }
    }

    [Test]
    [Platform("Linux")]
    public async Task Starts_without_a_usable_default_data_directory_when_the_data_does_not_depend_on_it()
    {
        // Earlier versions started and kept the static nodes file next to the executable
        string staticNodesPath = $"static-nodes-{Guid.NewGuid():N}.json";
        using TempPath root = TempPath.GetTempDirectory();
        Directory.CreateDirectory(root.Path);
        // A file where the directory would be created, which stops root as well
        string userDataDirectory = Path.Combine(root.Path, "user");
        File.WriteAllText(userDataDirectory, string.Empty);
        string dbPath = Path.Combine(root.Path, "db");
        string keyStoreDirectory = Path.Combine(root.Path, "keystore");

        try
        {
            using (RunnerProcess runner = StartIsolatedNodeWith(new Dictionary<string, string> { ["XDG_DATA_HOME"] = userDataDirectory },
                ["--Init.BaseDbPath", dbPath, "--KeyStore.KeyStoreDirectory", keyStoreDirectory, "--Init.LogDirectory", Path.Combine(root.Path, "logs"),
                "--Init.StaticNodesPath", staticNodesPath, "--Init.TrustedNodesPath", Path.Combine(root.Path, "trusted-nodes.json")]))
            {
                await runner.WaitForOutputAsync("Initialization Completed");
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.Exists(dbPath), Is.True);
                Assert.That(File.Exists(Path.Combine(keyStoreDirectory, "jwt-secret")), Is.True);
                Assert.That(File.Exists(Path.Combine(AppContext.BaseDirectory, staticNodesPath)), Is.True);
            }
        }
        finally
        {
            File.Delete(Path.Combine(AppContext.BaseDirectory, staticNodesPath));
        }
    }

    [Test]
    public async Task Empty_paths_fall_back_to_their_defaults([Values("null", "", "   ")] string value)
    {
        // Otherwise an empty database path resolves to the data directory itself, which --purge-db deletes
        using TempPath dataDirectory = TempPath.GetTempDirectory();
        string unrelatedFile = Path.Combine(dataDirectory.Path, "unrelated");
        Directory.CreateDirectory(dataDirectory.Path);
        File.WriteAllText(unrelatedFile, string.Empty);

        using (RunnerProcess runner = StartIsolatedNode(dataDirectory.Path, "--purge-db",
            "--Init.BaseDbPath", value, "--Init.LogDirectory", value, "--KeyStore.KeyStoreDirectory", value))
        {
            await runner.WaitForOutputAsync("Initialization Completed");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(unrelatedFile), Is.True);
            Assert.That(Directory.Exists(Path.Combine(dataDirectory.Path, "db")), Is.True);
            Assert.That(Directory.Exists(Path.Combine(dataDirectory.Path, "keystore")), Is.True);
        }
    }

    [Test]
    public async Task Init_DataDir_keeps_the_JWT_secret_in_the_working_directory()
    {
        // Earlier versions ignored Init.DataDir and used this secret in place, where consensus clients may point at it
        const string secretText = "0x0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        using TempPath workingDirectory = TempPath.GetTempDirectory();
        using TempPath initDataDirectory = TempPath.GetTempDirectory();
        string keyStoreDirectory = Path.Combine(workingDirectory.Path, "keystore");
        string secret = Path.Combine(keyStoreDirectory, "jwt-secret");
        Directory.CreateDirectory(keyStoreDirectory);
        File.WriteAllText(secret, secretText);
        // A database in Init.DataDir selects it over any data next to the executable
        Directory.CreateDirectory(Path.Combine(initDataDirectory.Path, "db", "entry"));

        using (RunnerProcess runner = StartIsolatedNodeWith([], ["--Init.DataDir", initDataDirectory.Path, "--Init.BaseDbPath", "db"], workingDirectory.Path))
        {
            await runner.WaitForOutputAsync("Initialization Completed");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(secret) ? File.ReadAllText(secret) : null, Is.EqualTo(secretText));
            Assert.That(File.Exists(Path.Combine(initDataDirectory.Path, "keystore", "jwt-secret")), Is.False);
        }
    }

    [Test]
    public async Task Init_DataDir_still_locates_node_files_when_the_data_next_to_the_executable_is_kept()
    {
        // Earlier versions ignored Init.DataDir for the data, but not for the static and trusted node files
        string dbPath = $"db-{Guid.NewGuid():N}";
        string keyStoreDirectory = $"keystore-{Guid.NewGuid():N}";
        string staticNodesPath = $"static-nodes-{Guid.NewGuid():N}.json";
        using TempPath initDataDirectory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, dbPath, "entry"));

        try
        {
            using (RunnerProcess runner = StartIsolatedNodeWith([], ["--Init.DataDir", initDataDirectory.Path, "--Init.BaseDbPath", dbPath,
                "--KeyStore.KeyStoreDirectory", keyStoreDirectory, "--Init.StaticNodesPath", staticNodesPath]))
            {
                await runner.WaitForOutputAsync("Initialization Completed");
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(File.Exists(Path.Combine(initDataDirectory.Path, staticNodesPath)), Is.True);
                Assert.That(File.Exists(Path.Combine(AppContext.BaseDirectory, staticNodesPath)), Is.False);
                Assert.That(Directory.Exists(Path.Combine(initDataDirectory.Path, dbPath)), Is.False);
            }
        }
        finally
        {
            Directory.Delete(Path.Combine(AppContext.BaseDirectory, dbPath), true);
            if (Directory.Exists(Path.Combine(AppContext.BaseDirectory, keyStoreDirectory))) Directory.Delete(Path.Combine(AppContext.BaseDirectory, keyStoreDirectory), true);
            File.Delete(Path.Combine(AppContext.BaseDirectory, staticNodesPath));
        }
    }

    [Test]
    public async Task Relative_directory_resolves_against_the_working_directory_unless_only_the_previous_location_is_in_use(
        [Values("--data-dir", "--Init.DataDir", "--db-dir")] string option, [Values] bool previousInUse)
    {
        // Unique names keep data that other tests leave next to the executable from deciding the location
        string name = $"data-{Guid.NewGuid():N}";
        string dbPath = $"db-{Guid.NewGuid():N}";
        string previous = Path.Combine(AppContext.BaseDirectory, name);
        using TempPath workingDirectory = TempPath.GetTempDirectory();
        using TempPath dataDirectory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(workingDirectory.Path);
        // Earlier versions resolved the directory against the executable directory
        if (previousInUse) Directory.CreateDirectory(Path.Combine(previous, dbPath, "entry"));
        // --db-dir moves only the database, so the rest of the data goes to a directory of its own
        string[] arguments = ["--Init.BaseDbPath", dbPath, "--KeyStore.KeyStoreDirectory", $"keystore-{Guid.NewGuid():N}", option, name,
            .. option == "--db-dir" ? ["--data-dir", dataDirectory.Path] : Array.Empty<string>()];
        string current = Path.Combine(workingDirectory.Path, name);
        string expected = previousInUse ? previous : current;

        try
        {
            string output;
            using (RunnerProcess runner = StartIsolatedNodeWith([], arguments, workingDirectory.Path))
            {
                await runner.WaitForOutputAsync("Initialization Completed");
                output = runner.Output;
            }

            using (Assert.EnterMultipleScope())
            {
                // The node adds its databases next to the entry created above
                Assert.That(Directory.Exists(Path.Combine(expected, dbPath)) ? Directory.GetFileSystemEntries(Path.Combine(expected, dbPath)) : [], Has.Length.GreaterThan(previousInUse ? 1 : 0), output);
                Assert.That(Directory.Exists(Path.Combine(previousInUse ? current : previous, dbPath)), Is.False, output);
            }
        }
        finally
        {
            if (Directory.Exists(previous)) Directory.Delete(previous, true);
        }
    }

    [Test]
    public async Task Database_under_the_previous_data_directory_is_kept_over_an_empty_db_dir()
    {
        // Earlier versions kept a database under the data directory if the --db-dir location held none
        string name = $"data-{Guid.NewGuid():N}";
        string dbPath = $"db-{Guid.NewGuid():N}";
        string previous = Path.Combine(AppContext.BaseDirectory, name);
        using TempPath workingDirectory = TempPath.GetTempDirectory();
        using TempPath dbDirectory = TempPath.GetTempDirectory();
        using TempPath keyStoreDirectory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(workingDirectory.Path);
        Directory.CreateDirectory(Path.Combine(previous, dbPath, "entry"));

        try
        {
            string output;
            using (RunnerProcess runner = StartIsolatedNodeWith([], ["--data-dir", name, "--db-dir", dbDirectory.Path, "--Init.BaseDbPath", dbPath,
                "--KeyStore.KeyStoreDirectory", keyStoreDirectory.Path], workingDirectory.Path))
            {
                await runner.WaitForOutputAsync("Initialization Completed");
                output = runner.Output;
            }

            using (Assert.EnterMultipleScope())
            {
                // The node adds its databases next to the entry created above
                Assert.That(Directory.GetFileSystemEntries(Path.Combine(previous, dbPath)), Has.Length.GreaterThan(1), output);
                Assert.That(Directory.Exists(Path.Combine(dbDirectory.Path, dbPath)), Is.False, output);
            }
        }
        finally
        {
            Directory.Delete(previous, true);
        }
    }

    [Test]
    public async Task Database_at_the_db_dir_does_not_move_the_keystore_off_the_previous_data_directory()
    {
        // The --db-dir database sits where the relative data directory now resolves, while the keystore is at the previous location
        string name = $"data-{Guid.NewGuid():N}";
        string dbPath = $"db-{Guid.NewGuid():N}";
        string keyStoreDirectory = $"keystore-{Guid.NewGuid():N}";
        string previous = Path.Combine(AppContext.BaseDirectory, name);
        using TempPath workingDirectory = TempPath.GetTempDirectory();
        string current = Path.Combine(workingDirectory.Path, name);
        Directory.CreateDirectory(Path.Combine(current, dbPath, "entry"));
        Directory.CreateDirectory(Path.Combine(previous, keyStoreDirectory, "entry"));

        try
        {
            string output;
            using (RunnerProcess runner = StartIsolatedNodeWith([], ["--data-dir", name, "--db-dir", current, "--Init.BaseDbPath", dbPath,
                "--KeyStore.KeyStoreDirectory", keyStoreDirectory], workingDirectory.Path))
            {
                await runner.WaitForOutputAsync("Initialization Completed");
                output = runner.Output;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.Exists(Path.Combine(current, keyStoreDirectory)), Is.False, output);
                Assert.That(Directory.GetFileSystemEntries(Path.Combine(current, dbPath)), Has.Length.GreaterThan(1), output);
            }
        }
        finally
        {
            Directory.Delete(previous, true);
        }
    }

    [Test]
    public async Task Relative_Init_DataDir_keeps_node_files_at_the_previous_location([Values] bool emptyDbDir)
    {
        // Earlier versions resolved the static and trusted node files against Init.DataDir, even with the rest of the data next to the executable
        string name = $"data-{Guid.NewGuid():N}";
        string dbPath = $"db-{Guid.NewGuid():N}";
        string staticNodesPath = $"static-nodes-{Guid.NewGuid():N}.json";
        string previous = Path.Combine(AppContext.BaseDirectory, name);
        using TempPath workingDirectory = TempPath.GetTempDirectory();
        using TempPath dbDirectory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(workingDirectory.Path);
        Directory.CreateDirectory(previous);
        File.WriteAllText(Path.Combine(previous, staticNodesPath), "[]");
        // Without --data-dir, the database is at the --db-dir location even if it holds none, so one under Init.DataDir does not count
        if (emptyDbDir) Directory.CreateDirectory(Path.Combine(workingDirectory.Path, name, dbPath, "entry"));

        try
        {
            string output;
            using (RunnerProcess runner = StartIsolatedNodeWith([], ["--Init.DataDir", name, "--Init.StaticNodesPath", staticNodesPath,
                "--Init.BaseDbPath", dbPath, "--KeyStore.KeyStoreDirectory", $"keystore-{Guid.NewGuid():N}",
                .. emptyDbDir ? ["--db-dir", dbDirectory.Path] : Array.Empty<string>()], workingDirectory.Path))
            {
                await runner.WaitForOutputAsync("Initialization Completed");
                output = runner.Output;
            }

            Assert.That(File.Exists(Path.Combine(workingDirectory.Path, name, staticNodesPath)), Is.False, output);
        }
        finally
        {
            Directory.Delete(previous, true);
        }
    }

    [Test]
    public async Task Unhandled_exception_reaches_the_console_and_the_log_file()
    {
        using TempPath dataDirectory = TempPath.GetTempDirectory();

        string output = await Crash(dataDirectory.Path, string.Empty);

        string log = File.ReadAllText(Path.Combine(dataDirectory.Path, "logs", "hoodi.log"));
        using (Assert.EnterMultipleScope())
        {
            AssertReportedOnce(output);
            AssertReportedOnce(log);
            Assert.That(output, Does.Not.Contain("Too many open files"));
        }

        static void AssertReportedOnce(string text)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(CriticalError().Count(text), Is.EqualTo(1), text);
                Assert.That(text, Does.Contain(CrashHook.ExceptionMessage));
            }
        }
    }

    [Test]
    [Platform(Exclude = "Win")]
    public async Task Unhandled_exception_with_no_file_descriptor_left_names_the_limit([Values] bool consoleBlocked)
    {
        const int maxOpenFiles = 2048;
        using TempPath dataDirectory = TempPath.GetTempDirectory();

        string request = consoleBlocked ? $"{CrashHook.BlockConsole}, {CrashHook.UseAllDescriptors}" : CrashHook.UseAllDescriptors;
        string output = await Crash(dataDirectory.Path, request, maxOpenFiles);

        Assert.That(output, Does.Contain("Too many open files: "));
        if (OperatingSystem.IsLinux()) Assert.That(output, Does.Contain($"limit of {maxOpenFiles} open files"));
    }

    /// <summary>Starts a node, makes it crash with an exception that nothing handles and returns its output.</summary>
    private static async Task<string> Crash(string dataDirectory, string request, int? maxOpenFiles = null)
    {
        string requestFile = Path.Combine(dataDirectory, "crash-request");
        string startupHook = Path.Combine(dataDirectory, "CrashStartupHook.dll");
        Directory.CreateDirectory(dataDirectory);
        CrashHook.SaveStartupHook(startupHook);
        using RunnerProcess runner = StartIsolatedNodeWith(new Dictionary<string, string>
        {
            ["DOTNET_STARTUP_HOOKS"] = startupHook,
            // Test runs with --crashdump pass this on to child processes; this crash is wanted and needs no dump
            ["DOTNET_DbgEnableMiniDump"] = "0",
            [CrashHook.RequestFileVariable] = requestFile
        }, ["--data-dir", dataDirectory], maxOpenFiles: maxOpenFiles);

        await runner.WaitForOutputAsync("Initialization Completed");
        // Moved into place, so that the node cannot read it half written
        File.WriteAllText($"{requestFile}.tmp", request);
        File.Move($"{requestFile}.tmp", requestFile);

        Assert.That(await runner.WaitForExitAsync(), Is.Not.EqualTo(ExitCodes.Ok), runner.Output);

        return runner.Output;
    }

    [GeneratedRegex("A critical error has occurred")]
    private static partial Regex CriticalError();

    /// <summary>Saves a plugin assembly whose plugin type lacks the members of <see cref="INethermindPlugin"/>, as if built against another version.</summary>
    private static void SaveIncompatiblePlugin(string directory, string name)
    {
        PersistedAssemblyBuilder assembly = new(new AssemblyName(name), typeof(object).Assembly);
        assembly.DefineDynamicModule(name)
            .DefineType($"{name}.Plugin", TypeAttributes.Public, typeof(object), [typeof(INethermindPlugin)])
            .CreateType();
        Directory.CreateDirectory(directory);
        assembly.Save(Path.Combine(directory, $"{name}.dll"));
    }

    private static RunnerProcess StartIsolatedNode(string dataDirectory, params string[] additionalArguments) =>
        StartIsolatedNodeWith([], ["--data-dir", dataDirectory, .. additionalArguments]);

    /// <summary>Starts a node with no peers, no discovery and every listener on the loopback interface.</summary>
    private static RunnerProcess StartIsolatedNodeWith(Dictionary<string, string> environment, string[] arguments, string? workingDirectory = null, int? maxOpenFiles = null)
    {
        string[] ports = FreePorts(3);
        string p2pPort = ports[0];

        return new RunnerProcess(environment, [
            "--config", "hoodi",
            "--Init.DiscoveryEnabled", "false", "--Init.PeerManagerEnabled", "false", "--Network.MaxActivePeers", "0",
            "--Network.LocalIp", "127.0.0.1", "--Network.ExternalIp", "127.0.0.1",
            "--Network.P2PPort", p2pPort, "--Network.DiscoveryPort", p2pPort,
            "--JsonRpc.Enabled", "false", "--JsonRpc.Port", ports[1], "--JsonRpc.EnginePort", ports[2],
            "--HealthChecks.Enabled", "false",
            .. arguments], workingDirectory, maxOpenFiles);
    }

    private static async Task AssertStoppedWith(RunnerProcess runner, int expectedExitCode)
    {
        int exitCode = await runner.WaitForExitAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(expectedExitCode), runner.Output);
            Assert.That(runner.Output, Does.Contain("Nethermind is shut down"));
        }
    }

    /// <summary>Returns <paramref name="count"/> distinct free loopback ports.</summary>
    /// <remarks>
    /// All listeners stay open until every port is picked, since the OS may hand out a just-released port again.
    /// </remarks>
    private static string[] FreePorts(int count)
    {
        TcpListener[] listeners = new TcpListener[count];
        string[] ports = new string[count];

        try
        {
            for (int i = 0; i < count; i++)
            {
                TcpListener listener = listeners[i] = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                ports[i] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
            }
        }
        finally
        {
            foreach (TcpListener listener in listeners) listener?.Dispose();
        }

        return ports;
    }

    private sealed partial class RunnerProcess : IDisposable
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
        private readonly Process _process;
        private readonly StringBuilder _output = new();

        public RunnerProcess(params string[] args) : this([], args)
        {
        }

        public RunnerProcess(Dictionary<string, string> environment, string[] args, string? workingDirectory = null, int? maxOpenFiles = null)
        {
            string executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "nethermind.exe" : "nethermind");
            Assert.That(File.Exists(executable), $"The runner was not built next to the tests at {executable}");

            if (maxOpenFiles is not null)
            {
                args = ["-c", $"ulimit -n {maxOpenFiles} && exec \"$0\" \"$@\"", executable, .. args];
                executable = "/bin/sh";
            }

            ProcessStartInfo startInfo = new(executable, args) { RedirectStandardOutput = true, RedirectStandardError = true };
            if (workingDirectory is not null) startInfo.WorkingDirectory = workingDirectory;
            foreach ((string name, string value) in environment) startInfo.Environment[name] = value;

            _process = new Process { StartInfo = startInfo };
            _process.OutputDataReceived += OnOutput;
            _process.ErrorDataReceived += OnOutput;
            _process.Start();
            // Both streams are drained as they are written, so neither can fill its buffer and block the runner.
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public bool HasExited => _process.HasExited;

        /// <summary>The output so far, without the console color codes.</summary>
        public string Output
        {
            get
            {
                lock (_output) return ColorCode().Replace(_output.ToString(), string.Empty);
            }
        }

        public async Task<int> WaitForExitAsync()
        {
            using CancellationTokenSource timeout = new(Timeout);

            try
            {
                await _process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                _process.Kill(entireProcessTree: true);
                Assert.Fail($"The runner did not exit within {Timeout}:\n{Output}");
            }

            return _process.ExitCode;
        }

        public async Task WaitForOutputAsync(string text)
        {
            Stopwatch elapsed = Stopwatch.StartNew();

            while (!Output.Contains(text, StringComparison.Ordinal))
            {
                if (_process.HasExited) Assert.Fail($"The runner exited with {_process.ExitCode} before logging '{text}':\n{Output}");

                if (elapsed.Elapsed > Timeout)
                {
                    _process.Kill(entireProcessTree: true);
                    Assert.Fail($"The runner did not log '{text}' within {Timeout}:\n{Output}");
                }

                await Task.Delay(100);
            }
        }

        public void Terminate()
        {
            using Process kill = Process.Start("kill", ["-TERM", _process.Id.ToString(CultureInfo.InvariantCulture)]);
            kill.WaitForExit();

            Assert.That(kill.ExitCode, Is.Zero, "kill -TERM failed");
        }

        public void Dispose()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                // Until it exits, the node holds its files, and Windows refuses to delete them
                _process.WaitForExit();
            }

            _process.Dispose();
        }

        private void OnOutput(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is null) return;

            lock (_output) _output.AppendLine(e.Data);
        }

        [GeneratedRegex(@"\x1B\[[0-9;]*m")]
        private static partial Regex ColorCode();
    }
}
