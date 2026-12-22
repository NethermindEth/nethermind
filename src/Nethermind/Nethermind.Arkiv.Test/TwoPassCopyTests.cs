// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

public class TwoPassCopyTests
{
    private const int Block = TwoPassCopy.BlockSize;

    private string _directory = null!;
    private string Source => Path.Combine(_directory, "source");
    private string Target => Path.Combine(_directory, "target");

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-two-pass-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(Source, "nested"));
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    /// <summary>
    /// Whatever the writer did between the two passes, the copy then holds the same files with the same bytes, and only the
    /// blocks that changed were written again.
    /// </summary>
    [TestCase("nothing", 0)]
    [TestCase("one byte", 1)]
    [TestCase("a byte of the last, partial block", 1)]
    [TestCase("two blocks", 2)]
    [TestCase("grown within its last block", 1)]
    [TestCase("grown by three blocks", 4)]
    [TestCase("cut to the middle of a block", 1)]
    [TestCase("cut to whole blocks", 0)]
    [TestCase("emptied", 0)]
    [TestCase("a new file", 1)]
    [TestCase("a removed file", 0)]
    public void The_second_pass_makes_the_copy_equal_the_source(string change, int rewritten)
    {
        string data = Path.Combine(Source, "data"), nested = Path.Combine(Source, "nested", "segment");
        File.WriteAllBytes(data, Bytes(4 * Block + 10));
        File.WriteAllBytes(nested, Bytes(100));
        File.WriteAllBytes(Path.Combine(Source, "left-out"), Bytes(7));
        TwoPassCopy copy = new(Source, Target, static file => file != "left-out");
        copy.CopyAll(CancellationToken.None);
        Assert.That(Files(Target), Is.EqualTo(Files(Source).Where(static f => f.Path != "left-out")), "a first pass with no writer");

        using (FileStream writer = File.Open(data, FileMode.Open, FileAccess.ReadWrite))
        {
            switch (change)
            {
                case "one byte": Flip(writer, 2 * Block - 1); break;
                case "a byte of the last, partial block": Flip(writer, 4 * Block + 9); break;
                case "two blocks": Flip(writer, 0); Flip(writer, 3 * Block); break;
                case "grown within its last block": writer.SetLength(4 * Block + 11); break;
                case "grown by three blocks": writer.SetLength(7 * Block + 1); break;
                case "cut to the middle of a block": writer.SetLength(Block + 5); break;
                case "cut to whole blocks": writer.SetLength(2 * Block); break;
                case "emptied": writer.SetLength(0); break;
                case "a new file": File.WriteAllBytes(Path.Combine(Source, "nested", "newer"), Bytes(5)); break;
                case "a removed file": File.Delete(nested); break;
            }
        }

        int changed = copy.CopyChanged();
        copy.Flush();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Files(Target), Is.EqualTo(Files(Source).Where(static f => f.Path != "left-out")));
            Assert.That(changed, Is.EqualTo(rewritten));
        }
    }

    [Test]
    public void A_cancelled_first_pass_stops()
    {
        File.WriteAllBytes(Path.Combine(Source, "data"), Bytes(Block));
        Assert.That(() => new TwoPassCopy(Source, Target, static _ => true).CopyAll(new CancellationToken(canceled: true)), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    [Platform(Include = "Linux")] // Unix file modes
    [SupportedOSPlatform("linux")]
    public void The_copy_keeps_the_mode_of_each_file()
    {
        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        string data = Path.Combine(Source, "data");
        File.WriteAllBytes(data, Bytes(10));
        File.SetUnixFileMode(data, OwnerOnly);
        new TwoPassCopy(Source, Target, static _ => true).CopyAll(CancellationToken.None);
        Assert.That(File.GetUnixFileMode(Path.Combine(Target, "data")), Is.EqualTo(OwnerOnly));
    }

    private static byte[] Bytes(int length)
    {
        byte[] bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        return bytes;
    }

    private static void Flip(FileStream file, long at)
    {
        file.Position = at;
        int value = file.ReadByte();
        file.Position = at;
        file.WriteByte((byte)~value);
    }

    private static IEnumerable<(string Path, string Content)> Files(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => (Path.GetRelativePath(root, f), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))))).Order();
}
