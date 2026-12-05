#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false

// Consumer smoke test for packed Nevm packages:
//   dotnet run --file tools/Nevm/smoke-packages.cs -- <feed-directory> <version>
// Creates a console app in a temporary directory outside the repository, so no Directory.Build.props, central package
// versions or project references apply, references Nevm <version> and runs tools/Nevm/PackageSmoke/Program.cs.
// Every package in the feed restores from the feed only, through package source mapping, and everything else from
// nuget.org; the packages folder is fresh, so nothing comes from an earlier restore.
// Exit codes: 0 the consumer ran and passed its checks, 1 it failed, 2 setup failure.

using System.Diagnostics;
using System.Security;
using System.Xml.Linq;

if (args.Length != 2)
{
    Console.Error.WriteLine("usage: dotnet run --file tools/Nevm/smoke-packages.cs -- <feed-directory> <version>");
    return 2;
}

string feed = Path.GetFullPath(args[0]);
string version = args[1];
string suffix = $".{version}.nupkg";
string[] packageIds = Directory.Exists(feed)
    ? Directory.EnumerateFiles(feed, "*" + suffix).Select(path => Path.GetFileName(path)[..^suffix.Length]).Order(StringComparer.Ordinal).ToArray()
    : [];
if (!packageIds.Contains("Nevm"))
{
    Console.Error.WriteLine($"smoke-packages: no Nevm{suffix} in {feed}");
    return 2;
}

string? root = FindRepoRoot(Directory.GetCurrentDirectory());
if (root is null)
{
    Console.Error.WriteLine("smoke-packages: run from inside the repository");
    return 2;
}

string targetFramework = XDocument.Load(Path.Combine(root, "Directory.Build.props")).Descendants("TargetFramework").First().Value;
DirectoryInfo work = Directory.CreateTempSubdirectory("nevm-smoke-");
try
{
    Console.WriteLine($"smoke-packages: Nevm {version} ({targetFramework}) from {feed}: {string.Join(", ", packageIds)}");
    File.WriteAllText(Path.Combine(work.FullName, "nuget.config"), $"""
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <packageSources>
            <clear />
            <add key="local" value="{SecurityElement.Escape(feed)}" />
            <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
          </packageSources>
          <packageSourceMapping>
            <packageSource key="local">
        {string.Join(Environment.NewLine, packageIds.Select(id => $"      <package pattern=\"{id}\" />"))}
            </packageSource>
            <packageSource key="nuget.org">
              <package pattern="*" />
            </packageSource>
          </packageSourceMapping>
        </configuration>
        """);
    File.WriteAllText(Path.Combine(work.FullName, "Smoke.csproj"), $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>{targetFramework}</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
            <RestorePackagesPath>{SecurityElement.Escape(Path.Combine(work.FullName, "packages"))}</RestorePackagesPath>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Nevm" Version="{SecurityElement.Escape(version)}" />
          </ItemGroup>
        </Project>
        """);
    File.Copy(Path.Combine(root, "tools", "Nevm", "PackageSmoke", "Program.cs"), Path.Combine(work.FullName, "Program.cs"));

    ProcessStartInfo psi = new("dotnet") { WorkingDirectory = work.FullName };
    foreach (string arg in new[] { "run", "--project", "Smoke.csproj", "-c", "Release", "-nologo" })
        psi.ArgumentList.Add(arg);
    using Process run = Process.Start(psi) ?? throw new InvalidOperationException("failed to start dotnet run");
    await run.WaitForExitAsync();
    Console.WriteLine(run.ExitCode == 0 ? "smoke-packages: ok" : $"smoke-packages: the consumer failed with exit code {run.ExitCode}");
    return run.ExitCode == 0 ? 0 : 1;
}
finally
{
    try
    {
        work.Delete(recursive: true);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"smoke-packages: could not delete {work.FullName}: {exception.Message}");
    }
}

static string? FindRepoRoot(string start)
{
    for (DirectoryInfo? dir = new(start); dir is not null; dir = dir.Parent)
    {
        if (File.Exists(Path.Combine(dir.FullName, "tools", "Nevm", "PackageSmoke", "Program.cs")))
            return dir.FullName;
    }

    return null;
}
