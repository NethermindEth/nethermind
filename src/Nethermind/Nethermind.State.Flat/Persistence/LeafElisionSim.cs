// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Threading;
using Nethermind.Core.Crypto;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Measurement probe (not for merge): for every storage-trie leaf read from the database, rebuilds the same leaf from the
/// flat storage column with a range seek and compares bytes and latency, as if leaves were not persisted.
/// </summary>
public static class LeafElisionSim
{
    private static readonly double TicksPerMicro = Stopwatch.Frequency / 1_000_000.0;
    private static readonly double[] Buckets = [5, 20, 50, 100, 200, 500, double.MaxValue];
    private static readonly Lock _lock = new();
    // [main=0/other=1]
    private static readonly long[] Leaves = new long[2], Matches = new long[2], Mismatches = new long[2], Multi = new long[2], None = new long[2];
    private static readonly long[] GetTicks = new long[2], SeekTicks = new long[2], NonLeafGets = new long[2], NonLeafTicks = new long[2];
    private static readonly long[,] SeekHist = new long[2, 7], GetHist = new long[2, 7];

    public static bool IsLeaf(ReadOnlySpan<byte> rlp)
    {
        int pos = 0;
        if (!ReadHeader(rlp, ref pos, out bool isList, out int length) || !isList) return false;
        int end = Math.Min(rlp.Length, pos + length);
        int items = 0;
        int firstStart = -1;
        while (pos < end)
        {
            int start = pos;
            if (!ReadHeader(rlp, ref pos, out _, out int itemLength)) return false;
            if (items == 0) firstStart = pos == start ? start : pos;
            pos += pos == start ? 1 : itemLength;
            items++;
        }

        return items == 2 && firstStart >= 0 && (rlp[firstStart] >> 4) >= 2;
    }

    public static void RecordNonLeaf(long ticks)
    {
        int t = Nethermind.Core.Threading.ProcessingThread.IsBlockProcessingThread ? 0 : 1;
        lock (_lock) { NonLeafGets[t]++; NonLeafTicks[t] += ticks; }
    }

    public static void Simulate(IPersistence.IPersistenceReader reader, in ValueHash256 address, in TreePath path, ReadOnlySpan<byte> leafRlp, long getTicks)
    {
        int t = Nethermind.Core.Threading.ProcessingThread.IsBlockProcessingThread ? 0 : 1;
        long start = Stopwatch.GetTimestamp();
        int count = 0;
        ValueHash256 key = default;
        Span<byte> value = stackalloc byte[33];
        int valueLength = 0;
        using (IPersistence.IFlatIterator iterator = reader.CreateStorageIterator(address, path.ToLowerBoundPath(), path.ToUpperBoundPath()))
        {
            while (iterator.MoveNext())
            {
                if (count == 0)
                {
                    key = iterator.CurrentKey;
                    ReadOnlySpan<byte> current = iterator.CurrentValue;
                    valueLength = Math.Min(current.Length, 32);
                    current[..valueLength].CopyTo(value);
                }

                if (++count > 1) break;
            }
        }

        long seekTicks = Stopwatch.GetTimestamp() - start;
        int outcome; // 0 match, 1 mismatch, 2 multi, 3 none
        if (count == 0) outcome = 3;
        else if (count > 1) outcome = 2;
        else
        {
            int remainder = 64 - path.Length;
            Span<byte> nibbles = stackalloc byte[64];
            ReadOnlySpan<byte> keyBytes = key.Bytes;
            for (int i = 0; i < remainder; i++)
            {
                int nibble = path.Length + i;
                nibbles[i] = (byte)((nibble & 1) == 0 ? keyBytes[nibble >> 1] >> 4 : keyBytes[nibble >> 1] & 0x0F);
            }

            Span<byte> valueItem = stackalloc byte[34];
            int valueItemLength = Nethermind.Serialization.Rlp.Rlp.Encode(value[..valueLength], valueItem);
            Span<byte> rebuilt = stackalloc byte[128];
            int length = NodeRlp.WriteLeaf(nibbles[..remainder], valueItem[..valueItemLength], rebuilt);
            outcome = rebuilt[..length].SequenceEqual(leafRlp) ? 0 : 1;
        }

        lock (_lock)
        {
            Leaves[t]++;
            GetTicks[t] += getTicks;
            SeekTicks[t] += seekTicks;
            SeekHist[t, Bucket(seekTicks)]++;
            GetHist[t, Bucket(getTicks)]++;
            switch (outcome)
            {
                case 0: Matches[t]++; break;
                case 1: Mismatches[t]++; break;
                case 2: Multi[t]++; break;
                default: None[t]++; break;
            }
        }
    }

    private static int Bucket(long ticks)
    {
        double us = ticks / TicksPerMicro;
        int b = 0;
        while (us >= Buckets[b]) b++;
        return b;
    }

    public static string FormatAndReset()
    {
        lock (_lock)
        {
            System.Text.StringBuilder sb = new("leafSim");
            string[] names = ["main", "other"];
            for (int t = 0; t < 2; t++)
            {
                sb.Append($" {names[t]}: leaves={Leaves[t]} match={Matches[t]} mismatch={Mismatches[t]} multi={Multi[t]} none={None[t]}")
                  .Append($" getMs={GetTicks[t] / TicksPerMicro / 1000:F1} seekMs={SeekTicks[t] / TicksPerMicro / 1000:F1}")
                  .Append($" nonLeafGets={NonLeafGets[t]} nonLeafMs={NonLeafTicks[t] / TicksPerMicro / 1000:F1} getHist=");
                for (int b = 0; b < 7; b++) sb.Append(GetHist[t, b]).Append(b < 6 ? "," : "");
                sb.Append(" seekHist=");
                for (int b = 0; b < 7; b++) sb.Append(SeekHist[t, b]).Append(b < 6 ? "," : "");
                sb.Append(';');
                Leaves[t] = Matches[t] = Mismatches[t] = Multi[t] = None[t] = GetTicks[t] = SeekTicks[t] = NonLeafGets[t] = NonLeafTicks[t] = 0;
                for (int b = 0; b < 7; b++) SeekHist[t, b] = GetHist[t, b] = 0;
            }

            return sb.ToString();
        }
    }

    private static bool ReadHeader(ReadOnlySpan<byte> rlp, ref int pos, out bool isList, out int length)
    {
        isList = false; length = 0;
        if (pos >= rlp.Length) return false;
        byte b = rlp[pos];
        if (b < 0x80) { length = 1; return true; }
        if (b <= 0xb7) { length = b - 0x80; pos += 1; return true; }
        if (b <= 0xbf) { int ll = b - 0xb7; pos += 1; for (int i = 0; i < ll && pos < rlp.Length; i++) length = (length << 8) | rlp[pos++]; return true; }
        isList = true;
        if (b <= 0xf7) { length = b - 0xc0; pos += 1; return true; }
        int lll = b - 0xf7; pos += 1; for (int i = 0; i < lll && pos < rlp.Length; i++) length = (length << 8) | rlp[pos++];
        return true;
    }
}
