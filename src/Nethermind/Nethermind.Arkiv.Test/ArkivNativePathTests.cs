// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Nethermind.Arkiv.Native;
using Nethermind.Core.Test.IO;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

public class ArkivNativePathTests
{
    private const string LibraryFileName = "libarkiv_ffi.so";

    [Test]
    public void Prefers_library_beside_plugin_when_both_locations_exist()
    {
        using TempPath pluginDirectory = TempPath.GetTempDirectory();
        using TempPath applicationDirectory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(pluginDirectory.Path);
        Directory.CreateDirectory(applicationDirectory.Path);
        string pluginPath = Path.Combine(pluginDirectory.Path, LibraryFileName);
        string applicationPath = Path.Combine(applicationDirectory.Path, LibraryFileName);
        File.WriteAllBytes(pluginPath, []);
        File.WriteAllBytes(applicationPath, []);

        string result = ArkivNative.ResolveLibraryPath(null, Path.Combine(pluginDirectory.Path, "Nethermind.Arkiv.dll"), applicationDirectory.Path);

        Assert.That(result, Is.EqualTo(pluginPath));
    }

    [Test]
    public void Falls_back_to_application_directory_when_plugin_library_is_absent()
    {
        using TempPath pluginDirectory = TempPath.GetTempDirectory();
        using TempPath applicationDirectory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(pluginDirectory.Path);
        Directory.CreateDirectory(applicationDirectory.Path);
        string applicationPath = Path.Combine(applicationDirectory.Path, LibraryFileName);
        File.WriteAllBytes(applicationPath, []);

        string result = ArkivNative.ResolveLibraryPath(null, Path.Combine(pluginDirectory.Path, "Nethermind.Arkiv.dll"), applicationDirectory.Path);

        Assert.That(result, Is.EqualTo(applicationPath));
    }

    [Test]
    public void Falls_back_to_application_directory_when_assembly_location_is_empty()
    {
        using TempPath applicationDirectory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(applicationDirectory.Path);
        string applicationPath = Path.Combine(applicationDirectory.Path, LibraryFileName);
        File.WriteAllBytes(applicationPath, []);

        string result = ArkivNative.ResolveLibraryPath(null, string.Empty, applicationDirectory.Path);

        Assert.That(result, Is.EqualTo(applicationPath));
    }

    [Test]
    public void Preserves_explicit_library_override()
    {
        using TempPath applicationDirectory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(applicationDirectory.Path);
        const string explicitPath = "/custom/libarkiv_ffi.so";

        string result = ArkivNative.ResolveLibraryPath(explicitPath, string.Empty, applicationDirectory.Path);

        Assert.That(result, Is.EqualTo(explicitPath));
    }
}
