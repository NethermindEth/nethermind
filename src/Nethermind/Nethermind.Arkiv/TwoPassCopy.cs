// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Hashing;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Nethermind.Arkiv;

/// <summary>Copies a directory whose files are still written to: <see cref="CopyAll"/> beside the writer, then <see cref="CopyChanged"/> with the writer stopped.</summary>
internal sealed class TwoPassCopy(string source, string target, Func<string, bool> included)
{
    // Small, as a commit rewrites pages all over the file, and the second pass writes whole blocks.
    internal const int BlockSize = 1 << 16;
    // The disk syncs of a block's import wait for whatever the disk has to write already, which without this is the whole copy.
    private const int FlushInterval = 1 << 23;
    private static readonly ParallelOptions Readers = new() { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) };

    // Seeded per copy: whoever writes into the store cannot prepare two contents of a block with one hash.
    private readonly long _seed = Random.Shared.NextInt64();
    private readonly Dictionary<string, List<UInt128>> _copied = [];

    /// <summary>Copies every file, whatever is written meanwhile, and remembers what each block held.</summary>
    public void CopyAll(CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        try
        {
            foreach (string file in Files())
            {
                using SafeFileHandle from = OpenSource(file);
                using SafeFileHandle to = OpenTarget(file, from);
                List<UInt128> blocks = [];
                int read;
                for (long offset = 0; (read = ReadBlock(from, buffer, offset)) > 0; offset += BlockSize)
                {
                    token.ThrowIfCancellationRequested();
                    RandomAccess.Write(to, buffer.AsSpan(0, read), offset);
                    blocks.Add(Hash(buffer.AsSpan(0, read)));
                    if ((offset + BlockSize) % FlushInterval == 0) RandomAccess.FlushToDisk(to);
                }
                _copied[file] = blocks;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Reads every file again and writes only the blocks that differ from the ones copied before.</summary>
    /// <returns>The number of blocks written.</returns>
    public int CopyChanged()
    {
        int written = 0;
        HashSet<string> current = [.. Files()];
        foreach (string file in _copied.Keys)
        {
            if (!current.Contains(file)) File.Delete(Path.Combine(target, file));
        }

        foreach (string file in current)
        {
            List<UInt128> before = _copied.GetValueOrDefault(file) ?? [];
            using SafeFileHandle from = OpenSource(file);
            using SafeFileHandle to = OpenTarget(file, from);
            long length = RandomAccess.GetLength(from);
            Parallel.For(0, (int)((length + BlockSize - 1) / BlockSize), Readers, static () => ArrayPool<byte>.Shared.Rent(BlockSize), (block, _, buffer) =>
            {
                Span<byte> data = buffer.AsSpan(0, ReadBlock(from, buffer, (long)block * BlockSize));
                if (block >= before.Count || Hash(data) != before[block])
                {
                    RandomAccess.Write(to, data, (long)block * BlockSize);
                    Interlocked.Increment(ref written);
                }
                return buffer;
            }, static buffer => ArrayPool<byte>.Shared.Return(buffer));
            if (RandomAccess.GetLength(to) != length) RandomAccess.SetLength(to, length);
        }
        return written;
    }

    public void Flush()
    {
        foreach (string file in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories))
        {
            using SafeFileHandle handle = File.OpenHandle(file, FileMode.Open, FileAccess.ReadWrite);
            RandomAccess.FlushToDisk(handle);
        }
    }

    private IEnumerable<string> Files()
    {
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            if (included(relative)) yield return relative;
        }
    }

    private SafeFileHandle OpenSource(string file) =>
        File.OpenHandle(Path.Combine(source, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private SafeFileHandle OpenTarget(string file, SafeFileHandle from)
    {
        string path = Path.Combine(target, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SafeFileHandle to = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        // Before any data is in it: the copy is readable by whoever can read the original.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(to, File.GetUnixFileMode(from));
        return to;
    }

    /// <summary>Reads up to <see cref="BlockSize"/> bytes at <paramref name="offset"/>: fewer only at the end of the file.</summary>
    private static int ReadBlock(SafeFileHandle file, byte[] buffer, long offset)
    {
        int total = 0;
        while (total < BlockSize)
        {
            int read = RandomAccess.Read(file, buffer.AsSpan(total, BlockSize - total), offset + total);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    private UInt128 Hash(ReadOnlySpan<byte> data) => XxHash128.HashToUInt128(data, _seed);
}
