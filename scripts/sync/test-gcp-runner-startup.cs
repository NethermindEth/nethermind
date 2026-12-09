#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:include sync-tests.helpers.cs
#:include ../../.github/actions/gcp-runner/gcp.helpers.cs
#:include ../../.github/actions/gcp-runner/startup-provision.helpers.cs

await Cases.Test("apt-get update retries a transient failure", async () =>
{
    var root = Directory.CreateTempSubdirectory("gcp-runner-startup-");
    try
    {
        Directory.CreateDirectory(Path.Combine(root.FullName, "dev/disk/by-id"));
        var updates = 0;
        var stages = new List<string>();
        var errors = new List<string>();
        Task<CommandResult> Execute(string executable, string[] arguments, string? input, CancellationToken token)
        {
            var url = arguments.LastOrDefault() ?? "";
            return Task.FromResult<CommandResult>((executable, arguments) switch
            {
                ("apt-get", [.., "update"]) => new(++updates == 1 ? 100 : 0),
                ("install", ["-d", "-m", "0755", "/etc/docker"]) => new(1),
                ("curl", [.., "--data", var data, _, _, _]) when url.EndsWith("/stage", StringComparison.Ordinal) => Record(stages, data),
                ("curl", [.., "--data", var data, _, _, _]) when url.EndsWith("/error", StringComparison.Ordinal) => Record(errors, data),
                ("curl", _) when url.EndsWith("/runner-version", StringComparison.Ordinal) => new(0, "2.0.0\n"),
                ("curl", _) => new(1),
                _ => new(0),
            });
        }

        Cases.Equal(1, await StartupProvision.Run(root.FullName, Execute, [], CancellationToken.None));
        Cases.Equal(2, updates);
        Cases.True(stages.Contains("docker"), "provisioning continues past the retried apt-get update");
        Cases.Equal("install exited 1", errors.Single());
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
