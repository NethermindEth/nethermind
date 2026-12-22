using System.Runtime.CompilerServices;
using System.Security.Cryptography;

/// <summary>The checks that every test file uses. A failed check stops the run with the place of the failure.</summary>
internal static class Check
{
    /// <summary>The number of checks that have passed.</summary>
    internal static long Count;

    internal static void True(bool condition, string? what = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (!condition) throw new InvalidOperationException($"FAIL {Path.GetFileName(file)}:{line} {what}");
        Count++;
    }

    internal static void Equal(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, string? what = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (!expected.SequenceEqual(actual))
            throw new InvalidOperationException($"FAIL {Path.GetFileName(file)}:{line} {what}\n  expected {Hex(expected)}\n  actual   {Hex(actual)}");
        Count++;
    }

    internal static void Equal<T>(T expected, T actual, string? what = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        where T : IEquatable<T>
    {
        if (!expected.Equals(actual)) throw new InvalidOperationException($"FAIL {Path.GetFileName(file)}:{line} {what}: expected {expected}, actual {actual}");
        Count++;
    }

    internal static T Throws<T>(Action action, string? what = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        where T : Exception
    {
        try { action(); }
        catch (T error) { Count++; return error; }
        throw new InvalidOperationException($"FAIL {Path.GetFileName(file)}:{line} {what}: expected {typeof(T).Name}");
    }

    internal static string Hex(ReadOnlySpan<byte> bytes) =>
        bytes.Length <= 96 ? Convert.ToHexStringLower(bytes) : Convert.ToHexStringLower(bytes[..96]) + $"... ({bytes.Length} bytes)";

    internal static byte[] FromHex(string hex) => Convert.FromHexString(hex.Replace(" ", "").Replace("\n", "").Replace("\r", ""));

    /// <summary>The path of a file in the Data folder of the tests, which is copied next to the program.</summary>
    internal static string DataFile(string name) => Path.Combine(AppContext.BaseDirectory, "Data", name);

    internal static byte[] ReadVerifiedData(string name, string sha256)
    {
        byte[] content = File.ReadAllBytes(DataFile(name));
        string actual = Convert.ToHexStringLower(SHA256.HashData(content));
        if (actual != sha256 && content.AsSpan().IndexOf("\r\n"u8) >= 0)
            throw new InvalidDataException($"SHA-256 mismatch for {name}. The file contains CRLF. Restore tests/Nethermind.PQ.Tests/Data/{name} with LF endings and rebuild.");
        Equal(sha256, actual, $"SHA-256 of {name}");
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
        Nethermind.PQ.Hashing.Keccak.Shake256(System.Text.Encoding.UTF8.GetBytes(label), output);
        return output;
    }
}
