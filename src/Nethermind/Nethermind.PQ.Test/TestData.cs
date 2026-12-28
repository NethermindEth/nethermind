// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Nethermind.PQ.Hashing;
using NUnit.Framework;

namespace Nethermind.PQ.Test;

/// <summary>The files of the Data folder, repeatable bytes and cases that take long.</summary>
internal static class TestData
{
    /// <summary>One case for each value; those that take long run only on demand, like the tests marked so.</summary>
    internal static IEnumerable<TestCaseData> Cases<T>(IEnumerable<T> values, Func<T, bool> isLong) =>
        values.Select(value => isLong(value) ? new TestCaseData(value).Explicit("Takes long").SetCategory("LongRunning") : new TestCaseData(value));

    internal static byte[] FromHex(string hex) => Convert.FromHexString(hex.Replace(" ", "").Replace("\n", "").Replace("\r", ""));

    /// <summary>The path of a file in the Data folder of the tests, which is copied next to the program.</summary>
    internal static string DataFile(string name) => Path.Combine(AppContext.BaseDirectory, "Data", name);

    internal static byte[] ReadVerifiedData(string name, string sha256)
    {
        byte[] content = File.ReadAllBytes(DataFile(name));
        string actual = Convert.ToHexStringLower(SHA256.HashData(content));
        if (actual != sha256 && content.AsSpan().IndexOf("\r\n"u8) >= 0)
            throw new InvalidDataException($"SHA-256 mismatch for {name}. The file contains CRLF. Restore Nethermind.PQ.Test/Data/{name} with LF endings and rebuild.");
        Assert.That(actual, Is.EqualTo(sha256), $"SHA-256 of {name}");
        return content;
    }

    /// <summary>Reads a file of lines "name = value" from the Data folder.</summary>
    internal static Dictionary<string, string> DataFields(string name) =>
        File.ReadLines(DataFile(name)).Where(line => line.Contains('=')).Select(line => line.Split('=', 2))
            .ToDictionary(parts => parts[0].Trim(), parts => parts[1].Trim());

    /// <summary>Repeatable bytes for tests: SHAKE256 of the label.</summary>
    internal static byte[] Bytes(string label, int length)
    {
        byte[] output = new byte[length];
        Keccak.Shake256(Encoding.UTF8.GetBytes(label), output);
        return output;
    }
}
