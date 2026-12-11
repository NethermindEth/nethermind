// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Nethermind.Arkiv.Native;
using Nethermind.Core.Test.IO;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// Where the plugin looks for <c>libarkiv_ffi.so</c> with no path configured: beside the plugin's assembly, then in the
/// application's base directory, then beside the executable; with none there, the runtime's loader searches.
/// </summary>
public class ArkivNativePathTests
{
    private const string LibraryFileName = "libarkiv_ffi.so";

    [TestCase("plugin,application,executable", "plugin")]
    [TestCase("application,executable", "application")]
    [TestCase("executable", "executable")]
    [TestCase("", null)]
    public void Takes_the_first_directory_holding_the_library(string holding, string? expected)
    {
        using TempPath root = TempPath.GetTempDirectory();
        string Dir(string name) => Directory.CreateDirectory(Path.Combine(root.Path, name)).FullName;
        foreach (string name in holding.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            File.WriteAllBytes(Path.Combine(Dir(name), LibraryFileName), []);
        }

        string? result = ArkivNative.ResolveLibraryPath(
            null,
            Path.Combine(Dir("plugin"), "Nethermind.Arkiv.dll"),
            Dir("application"),
            Path.Combine(Dir("executable"), "nethermind"));

        Assert.That(result, Is.EqualTo(expected is null ? null : Path.Combine(root.Path, expected, LibraryFileName)));
    }

    // The cases this class had before the directories were parameterized, under their earlier names.
    [Test]
    public void Prefers_library_beside_plugin_when_both_locations_exist() =>
        Takes_the_first_directory_holding_the_library("plugin,application", "plugin");

    [Test]
    public void Falls_back_to_application_directory_when_plugin_library_is_absent() =>
        Takes_the_first_directory_holding_the_library("application", "application");

    [Test]
    public void Falls_back_to_application_directory_when_assembly_location_is_empty() =>
        Searches_on_when_the_assembly_and_executable_locations_are_empty();

    [Test]
    public void Searches_on_when_the_assembly_and_executable_locations_are_empty()
    {
        using TempPath applicationDirectory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(applicationDirectory.Path);
        string applicationPath = Path.Combine(applicationDirectory.Path, LibraryFileName);
        File.WriteAllBytes(applicationPath, []);

        Assert.That(ArkivNative.ResolveLibraryPath(null, string.Empty, applicationDirectory.Path, null), Is.EqualTo(applicationPath));
    }

    [Test]
    public void Preserves_explicit_library_override()
    {
        using TempPath applicationDirectory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(applicationDirectory.Path);
        File.WriteAllBytes(Path.Combine(applicationDirectory.Path, LibraryFileName), []);
        const string explicitPath = "/custom/libarkiv_ffi.so";

        Assert.That(ArkivNative.ResolveLibraryPath(explicitPath, string.Empty, applicationDirectory.Path, null), Is.EqualTo(explicitPath));
    }
}
