#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""Build the Android variant of the pinned libp2p QUIC transport."""

import argparse
import importlib.util
from pathlib import Path
import shutil
import xml.etree.ElementTree as ET


DIRECTORY = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("native_build", DIRECTORY / "build-native.py")
native_build = importlib.util.module_from_spec(spec)
spec.loader.exec_module(native_build)
COMMIT = "4c63a35cc4fd29f522e8627f403a774f1765f37b"
VERSION = "1.2.0"
ASSEMBLY = "Nethermind.Libp2p.Protocols.Quic"
# Keep the standalone project's references aligned with the upstream net10.0 NuGet package.
DEPENDENCIES = {
    "Nethermind.Libp2p.Core": VERSION,
    "BouncyCastle.Cryptography": "2.6.2",
    "Microsoft.Extensions.Logging.Abstractions": "10.0.11",
}
ANCHOR = "                ClientCertificateRequired = true,\n"
PEER_ID_POLICY = """                // The callback authenticates the client peer ID. SNI identifies the server.
                CertificateChainPolicy = new X509ChainPolicy
                {
                    RevocationMode = X509RevocationMode.NoCheck,
                    VerificationFlags = X509VerificationFlags.IgnoreInvalidName
                },
"""


def adapt_listener(content):
    if content.count(ANCHOR) != 1 or PEER_ID_POLICY in content:
        raise RuntimeError("The pinned QUIC listener has changed; review its Android certificate policy")
    return content.replace(ANCHOR, ANCHOR + PEER_ID_POLICY)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--work-dir", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path, help="Output directory for the Android managed bindings")
    parser.add_argument("--dotnet", default="dotnet")
    args = parser.parse_args()

    versions = {item.attrib["Include"]: item.attrib["Version"] for item in
                ET.parse(native_build.REPOSITORY / "Directory.Packages.props").iter("PackageVersion")}
    if versions[ASSEMBLY] != VERSION or versions["Nethermind.Libp2p.Core"] != VERSION:
        parser.error("Review the Android QUIC adaptation after upgrading libp2p")

    work = args.work_dir.resolve()
    output = args.output.resolve()
    work.mkdir(parents=True, exist_ok=True)
    source = native_build.checkout(work, "dotnet-libp2p", {
        "repository": "https://github.com/NethermindEth/dotnet-libp2p.git", "commit": COMMIT,
    })
    project = work / "android-quic"
    project.mkdir(exist_ok=True)
    sources = source / "libp2p/Libp2p.Protocols.Quic"
    for name in ("CertificateHelper.cs", "LogMessages.cs", "QuicProtocol.cs", "WindowsProcessKey.cs"):
        path = sources / name
        content = path.read_text(encoding="utf-8-sig")
        if name == "QuicProtocol.cs":
            content = adapt_listener(content)
        (project / name).write_text(content, encoding="utf-8", newline="\n")

    references = "\n".join(f'    <PackageReference Include="{name}" Version="{version}" />'
                           for name, version in DEPENDENCIES.items())
    project_file = project / f"{ASSEMBLY}.csproj"
    project_file.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
    <!-- Preserve the upstream stream workers' cancellation and cleanup behavior. -->
    <NoWarn>$(NoWarn);CA2016</NoWarn>
    <Version>{VERSION}</Version>
    <InformationalVersion>{VERSION}+android.{COMMIT}</InformationalVersion>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="CertificateHelper.cs;LogMessages.cs;QuicProtocol.cs;WindowsProcessKey.cs" />
{references}
  </ItemGroup>
</Project>
""", encoding="utf-8")
    built = project / "out"
    native_build.run(args.dotnet, "build", project_file, "-c", "release", "-warnaserror",
                     "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                     "-p:SaveDiskSpace=true", "--output", built)
    licenses = output / "licenses"
    licenses.mkdir(parents=True, exist_ok=True)
    shutil.copy2(built / f"{ASSEMBLY}.dll", output)
    shutil.copy2(source / "LICENSE", licenses / "dotnet-libp2p.txt")


if __name__ == "__main__":
    main()
