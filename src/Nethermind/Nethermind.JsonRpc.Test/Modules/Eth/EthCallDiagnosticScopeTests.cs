// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.JsonRpc.Modules.Eth;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules.Eth;

[TestFixture]
public class EthCallDiagnosticScopeTests
{
    [Test]
    public void FormatMarker_UsesStableAsciiFields()
    {
        string marker = EthCallDiagnosticScope.FormatMarker(1234, 10, 25, 7, 99);

        Assert.That(marker, Is.EqualTo("NM_CALL_V1 1234 10 25 7 99"));
        Assert.That(marker, Does.Not.Contain("\r"));
        Assert.That(marker, Does.Not.Contain("\n"));
    }

    [Test]
    public void DisabledScope_IsSafeOnUnsupportedPlatforms()
    {
        using EthCallDiagnosticScope scope = EthCallDiagnosticScope.Start();
    }

    [Test]
    [NonParallelizable]
    public void StartDispose_OnLinuxX64_EmitsOneValidMarker()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            Assert.Ignore("The native marker is intentionally enabled only on Linux x64.");

        TextWriter originalOutput = Console.Out;
        using StringWriter output = new(CultureInfo.InvariantCulture);
        try
        {
            Console.SetOut(output);
            using EthCallDiagnosticScope scope = EthCallDiagnosticScope.Start();
            Thread.SpinWait(10_000);
        }
        finally
        {
            Console.SetOut(originalOutput);
        }

        string[] fields = output.ToString().TrimEnd('\r', '\n').Split(' ');
        Assert.That(fields, Has.Length.EqualTo(6));
        if (fields.Length != 6)
            return;

        bool tidParsed = long.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long tid);
        bool startParsed = long.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long start);
        bool endParsed = long.TryParse(fields[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long end);
        bool cpuParsed = long.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out long cpu);
        bool allocatedParsed = long.TryParse(fields[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out long allocated);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fields[0], Is.EqualTo("NM_CALL_V1"));
            Assert.That(tidParsed, Is.True);
            Assert.That(startParsed, Is.True);
            Assert.That(endParsed, Is.True);
            Assert.That(cpuParsed, Is.True);
            Assert.That(allocatedParsed, Is.True);
            Assert.That(tid, Is.GreaterThan(0));
            Assert.That(end, Is.GreaterThan(start));
            Assert.That(cpu, Is.GreaterThanOrEqualTo(0));
            Assert.That(allocated, Is.GreaterThanOrEqualTo(0));
        }
    }
}
