#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:include sync-tests.helpers.cs
#:include ../../.github/actions/gcp-runner/gcp.helpers.cs
#:include ../../.github/actions/gcp-runner/startup-provision.helpers.cs

const string update = "update --error-on=any";
const string install = "install --no-install-recommends mdadm";
foreach (var (failing, failures, expectedApt, expectedDelays, expectedError) in new[]
{
    (update, 1, new[] { update, update, install }, new[] { 10 }, "install exited 1"),
    (install, 1, [update, install, update, install], [10], "install exited 1"),
    (update, int.MaxValue, [update, update, update, update], [10, 20, 30], "apt-get exited 100"),
})
    await Cases.Test($"apt-get {failing} failing {(failures == 1 ? "once" : "always")}", async () =>
    {
        var root = Directory.CreateTempSubdirectory("gcp-runner-startup-");
        try
        {
            var disks = Directory.CreateDirectory(Path.Combine(root.FullName, "dev/disk/by-id"));
            foreach (var disk in new[] { "google-local-nvme-ssd-0", "google-local-nvme-ssd-1" }) File.WriteAllText(Path.Combine(disks.FullName, disk), "");
            var remaining = failures;
            var apt = new List<string>();
            var delays = new List<int>();
            var stages = new List<string>();
            var errors = new List<string>();
            Task<CommandResult> Execute(string executable, string[] arguments, string? input, CancellationToken token)
            {
                var url = arguments.LastOrDefault() ?? "";
                return Task.FromResult<CommandResult>((executable, arguments) switch
                {
                    ("apt-get", ["-o", "DPkg::Lock::Timeout=900", "-o", "Acquire::Retries=3", "-y", .. var command]) => Apt(string.Join(' ', command)),
                    ("install", ["-d", "-m", "0755", "/etc/docker"]) => new(1),
                    ("curl", [.., "--data", var data, _, _, _]) when url.EndsWith("/stage", StringComparison.Ordinal) => Record(stages, data),
                    ("curl", [.., "--data", var data, _, _, _]) when url.EndsWith("/error", StringComparison.Ordinal) => Record(errors, data),
                    ("curl", _) when url.EndsWith("/runner-version", StringComparison.Ordinal) => new(0, "2.0.0\n"),
                    ("curl", _) when url.EndsWith("/local-ssd-count", StringComparison.Ordinal) => new(0, "2\n"),
                    ("curl", _) => new(1),
                    _ => new(0),
                });
            }
            CommandResult Apt(string command)
            {
                apt.Add(command);
                return new(command == failing && remaining-- > 0 ? 100 : 0);
            }
            Task Delay(TimeSpan delay, CancellationToken token)
            {
                delays.Add((int)delay.TotalSeconds);
                return Task.CompletedTask;
            }

            Cases.Equal(1, await StartupProvision.Run(root.FullName, Execute, Delay, [], CancellationToken.None));
            Cases.Equal(string.Join(", ", expectedApt), string.Join(", ", apt));
            Cases.Equal(string.Join(", ", expectedDelays), string.Join(", ", delays));
            Cases.Equal(expectedError, errors.Single());
            Cases.Equal("failed", stages[^1]);
        }
        finally { root.Delete(recursive: true); }
    });
Cases.Finish();

static CommandResult Record(List<string> values, string value)
{
    values.Add(value);
    return new(0);
}
