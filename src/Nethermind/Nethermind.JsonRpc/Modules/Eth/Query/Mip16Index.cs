// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using System.Threading;

namespace Nethermind.JsonRpc.Modules.Eth.Query;

/// <summary>
/// Single-commit HMAN0002 + HIST0003 + LVWL0003 + MIPF0001 + MIPB0001 tiered chain index engine.
/// Byte-for-byte wire-compatible with mip16d, Go (go-ethereum/erigon), Rust (reth/ethrex), and Java (besu).
/// Uses 64-bit native MemoryMappedFile pointer views (zero 2 GiB limit) and hardware CRC32C intrinsics.
/// </summary>
internal static unsafe partial class Mip16Index
{
    public const ulong DefaultSeed = 0x9e3779b97f4a7c15UL;
    public const ulong H42Mask = (1UL << 42) - 1UL;
    public const int SubblockLen = 128;
    public const uint MaxBlockTxs = (1u << 22) - 1u;

    public const byte TagLogAddr = 0x01;
    public const byte TagLogTopic0 = 0x02;
    public const byte TagLogTopic1 = 0x03;
    public const byte TagLogTopic2 = 0x04;
    public const byte TagLogTopic3 = 0x05;
    public const byte TagLogAddrT0 = 0x06;
    public const byte TagLogT0T1 = 0x07;
    public const byte TagLogT0T2 = 0x08;
    public const byte TagLogTopicAny = 0x09;

    public const byte TagTxFrom = 0x10;
    public const byte TagTxTo = 0x11;
    public const byte TagTxToSel = 0x12;
    public const byte TagTxEthOut = 0x13;
    public const byte TagTxEthIn = 0x14;

    public const byte TagTraceFrom = 0x20;
    public const byte TagTraceTo = 0x21;
    public const byte TagTraceToSel = 0x22;
    public const byte TagEthOut = 0x23;
    public const byte TagEthIn = 0x24;
    public const byte TagIntEthOut = 0x25;
    public const byte TagIntEthIn = 0x26;

    public const uint HistFlagUntypedTopics = 1u << 0;
    public const uint HistFlagNoTx = 1u << 1;
    public const uint HistFlagHasBlk = 1u << 2;
    private const uint HistKnownFlags = HistFlagUntypedTopics | HistFlagNoTx | HistFlagHasBlk;

    private static readonly byte[] HistMagic = "HIST0003"u8.ToArray();
    private static readonly byte[] BlkMagic = "MIPB0001"u8.ToArray();
    private static readonly byte[] ManifestMagic = "HMAN0002"u8.ToArray();
    private static readonly byte[] FooterMagic = "HEND"u8.ToArray();
    private static readonly byte[] FuseMagic = "MIPF0001"u8.ToArray();
    private static readonly byte[] WalMagic = "LVWL0003"u8.ToArray();

    private const int HistHdrLen = 112;
    private const int BlkHdrLen = 32;
    private const int BrefRecLen = 92;
    private const int ManifestHdrLen = 32;
    private const int ManifestFooterLen = 8;
    private const int MaxManifestSegments = 65536;
    private const int WalHeaderLen = 16;
    private const int WalBlockHdrLen = 112;
    private const byte WalTagBlock = 1;
    private const byte WalFlagTraced = 1;

    private const int NumShards = 256;
    private const int InnerBuckets = 1024;
    private const int NumBuckets = NumShards * InnerBuckets;
    private const ulong Val40Mask = (1UL << 40) - 1UL;
    private const ulong Off39Mask = (1UL << 39) - 1UL;
    private const ulong ArenaBit = 1UL << 39;
    private const uint ChunkedBit = 1u << 31;
    private const uint CntMask = ~ChunkedBit;
    private const uint ChunkBitmapBit = 1u << 31;
    private const uint ChunkU16Bit = 1u << 30;
    private const uint ChunkLazyMask = ChunkBitmapBit | ChunkU16Bit;
    private const uint ChunkCntMask = ~ChunkLazyMask;
    private const uint BitmapMaxSpan = 2048u;
    private const int TxIdxBits = 22;
    private const ulong TxIdxMask = (1UL << TxIdxBits) - 1UL;

    private const int MadvRandom = 1;
    private const int MadvSequential = 2;
    private const int MadvWillNeed = 3;
    private const int MadvDontNeed = 4;
    private const int LockEx = 2;
    private const int LockNb = 4;

    internal static Action<string>? FailPointHook;

    private static void CheckFailPoint(string op) => FailPointHook?.Invoke(op);

    // --- POSIX Syscalls (Linux/macOS) ---

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int PosixOpen(string pathname, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int PosixFsync(int fd);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int PosixClose(int fd);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int PosixFlock(int fd, int operation);

    [LibraryImport("libc", EntryPoint = "madvise", SetLastError = true)]
    private static partial int PosixMadvise(nint addr, nuint len, int advice);

    [LibraryImport("libc", EntryPoint = "mincore", SetLastError = true)]
    private static partial int PosixMincore(nint addr, nuint len, byte* vec);

    [LibraryImport("libc", EntryPoint = "posix_fadvise", SetLastError = true)]
    private static partial int PosixFadvise(int fd, long offset, long len, int advice);

    internal static void SyncDir(string dir)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        int fd = PosixOpen(dir, 0);
        if (fd < 0)
        {
            int err = Marshal.GetLastPInvokeError();
            throw new IOException($"open dir {dir} failed with errno {err}");
        }
        try
        {
            int rc = PosixFsync(fd);
            if (rc != 0)
            {
                int err = Marshal.GetLastPInvokeError();
                // Ignore EINVAL (22), macOS ENOTSUP (45), Linux EOPNOTSUPP (95) on unsupported filesystems.
                if (err != 22 && err != 45 && err != 95) throw new IOException($"fsync dir {dir} failed with errno {err}");
            }
        }
        finally
        {
            PosixClose(fd);
        }
    }

    private static void AdvisePtr(byte* ptr, long len, int advice)
    {
        if (len <= 0 || !OperatingSystem.IsLinux()) return;
        nuint ps = (nuint)Math.Max(Environment.SystemPageSize, 4096);
        nuint addr = (nuint)ptr;
        nuint aligned = addr & ~(ps - 1);
        nuint span = (addr - aligned) + (nuint)len;
        _ = PosixMadvise((nint)aligned, span, advice);
    }

    private static void AdviseDontNeedPtr(byte* ptr, long len)
    {
        if (!OperatingSystem.IsLinux()) return;
        nuint ps = (nuint)Math.Max(Environment.SystemPageSize, 4096);
        if (len < (long)ps) return;
        nuint mask = ~(ps - 1);
        nuint start = ((nuint)ptr + (ps - 1)) & mask;
        nuint end = ((nuint)ptr + (nuint)len) & mask;
        if (end > start) _ = PosixMadvise((nint)start, end - start, MadvDontNeed);
    }

    private static bool IsPageResident(byte* ptr, long len)
    {
        if (len <= 0 || !OperatingSystem.IsLinux()) return true;
        nuint ps = (nuint)Math.Max(Environment.SystemPageSize, 4096);
        nuint aligned = (nuint)ptr & ~(ps - 1);
        byte vec = 0;
        return PosixMincore((nint)aligned, ps, &vec) == 0 && (vec & 1) != 0;
    }

    private sealed class DirLock : IDisposable
    {
        private FileStream? _fs;

        public static DirLock Acquire(string path)
        {
            bool isPosix = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
            FileStream fs = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, isPosix ? FileShare.ReadWrite : FileShare.None);
            if (isPosix)
            {
                int fd = (int)fs.SafeFileHandle.DangerousGetHandle();
                if (PosixFlock(fd, LockEx | LockNb) != 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    fs.Dispose();
                    throw new IOException($"index lock {path} busy (errno {err})");
                }
            }
            return new DirLock { _fs = fs };
        }

        public void Dispose()
        {
            _fs?.Dispose();
            _fs = null;
        }
    }

    // --- 64-bit Native Pointer Memory-Mapped View (supports >2 GiB segments with zero copies) ---

    private sealed class MappedView : IDisposable
    {
        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _acc;
        public byte* Ptr { get; private set; }
        public long Length { get; }

        private MappedView(MemoryMappedFile mmf, MemoryMappedViewAccessor acc, byte* ptr, long len)
        {
            _mmf = mmf;
            _acc = acc;
            Ptr = ptr;
            Length = len;
        }

        public static MappedView OpenReadOnly(string path, int advice)
        {
            FileInfo fi = new(path);
            long len = fi.Length;
            if (len == 0) return new MappedView(null!, null!, null, 0);
            MemoryMappedFile mmf = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            try
            {
                MemoryMappedViewAccessor acc = mmf.CreateViewAccessor(0, len, MemoryMappedFileAccess.Read);
                try
                {
                    byte* p = null;
                    acc.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
                    p += acc.PointerOffset;
                    AdvisePtr(p, len, advice);
                    return new MappedView(mmf, acc, p, len);
                }
                catch
                {
                    acc.Dispose();
                    throw;
                }
            }
            catch
            {
                mmf.Dispose();
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte ReadByte(long off) => Ptr[off];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ushort ReadU16(long off) => Unsafe.ReadUnaligned<ushort>(Ptr + off);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint ReadU32(long off) => Unsafe.ReadUnaligned<uint>(Ptr + off);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ulong ReadU64(long off) => Unsafe.ReadUnaligned<ulong>(Ptr + off);

        public void CopyTo(long off, Span<byte> dst) => new ReadOnlySpan<byte>(Ptr + off, dst.Length).CopyTo(dst);

        public void Dispose()
        {
            if (_acc is not null)
            {
                if (Ptr != null)
                {
                    _acc.SafeMemoryMappedViewHandle.ReleasePointer();
                    Ptr = null;
                }
                _acc.Dispose();
                _acc = null;
            }
            _mmf?.Dispose();
            _mmf = null;
        }
    }

    // --- Hardware CRC32C + GF(2) Combine + Wyhash64 v4 ---

    private static readonly uint[] Crc32CTable = BuildCrc32CTable();

    private static uint[] BuildCrc32CTable()
    {
        uint[] tbl = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x82F63B78u : (c >> 1);
            tbl[i] = c;
        }
        return tbl;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Crc32CUpdate(uint crc, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return crc;
        fixed (byte* p = data)
        {
            return Crc32CUpdatePtr(crc, p, data.Length);
        }
    }

    private static uint Crc32CUpdatePtr(uint crc, byte* p, long len)
    {
        long i = 0;
        if (Sse42.X64.IsSupported)
        {
            ulong c64 = ~crc;
            while (i + 8 <= len)
            {
                c64 = Sse42.X64.Crc32(c64, Unsafe.ReadUnaligned<ulong>(p + i));
                i += 8;
            }
            uint c = (uint)c64;
            while (i < len) c = Sse42.Crc32(c, p[i++]);
            return ~c;
        }
        if (Crc32.Arm64.IsSupported)
        {
            uint c = ~crc;
            while (i + 8 <= len)
            {
                c = Crc32.Arm64.ComputeCrc32C(c, Unsafe.ReadUnaligned<ulong>(p + i));
                i += 8;
            }
            while (i < len) c = Crc32.ComputeCrc32C(c, p[i++]);
            return ~c;
        }
        uint sw = ~crc;
        uint[] tbl = Crc32CTable;
        for (; i < len; i++) sw = tbl[(sw ^ p[i]) & 0xff] ^ (sw >> 8);
        return ~sw;
    }

    public static uint Crc32C(ReadOnlySpan<byte> data) => Crc32CUpdate(0, data);

    private static uint Gf2MatrixTimes(uint* mat, uint vec)
    {
        uint sum = 0;
        for (int i = 0; vec != 0; i++, vec >>= 1)
        {
            if ((vec & 1) != 0) sum ^= mat[i];
        }
        return sum;
    }

    private static void Gf2MatrixSquare(uint* dst, uint* src)
    {
        for (int i = 0; i < 32; i++) dst[i] = Gf2MatrixTimes(src, src[i]);
    }

    public static uint Crc32CCombine(uint crc1, uint crc2, ulong len2)
    {
        if (len2 == 0) return crc1;
        uint* odd = stackalloc uint[32];
        uint* even = stackalloc uint[32];
        odd[0] = 0x82F63B78u;
        uint row = 1;
        for (int i = 1; i < 32; i++)
        {
            odd[i] = row;
            row <<= 1;
        }
        Gf2MatrixSquare(even, odd);
        Gf2MatrixSquare(odd, even);
        while (len2 != 0)
        {
            Gf2MatrixSquare(even, odd);
            if ((len2 & 1) != 0) crc1 = Gf2MatrixTimes(even, crc1);
            len2 >>= 1;
            if (len2 == 0) break;
            Gf2MatrixSquare(odd, even);
            if ((len2 & 1) != 0) crc1 = Gf2MatrixTimes(odd, crc1);
            len2 >>= 1;
        }
        return crc1 ^ crc2;
    }

    private const ulong WyS0 = 0xa0761d6478bd642fUL;
    private const ulong WyS1 = 0xe7037ed1a0b428dbUL;
    private const ulong WyS2 = 0x8ebc6af09c88c6e3UL;
    private const ulong WyS3 = 0x589965cc75374cc3UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Wymix(ulong a, ulong b)
    {
        ulong hi = Math.BigMul(a, b, out ulong lo);
        return lo ^ hi;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong R4(ReadOnlySpan<byte> p, int off) => BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off, 4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong R8(ReadOnlySpan<byte> p, int off) => BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(off, 8));

    public static ulong Wyhash64(ReadOnlySpan<byte> data, ulong seed)
    {
        int len = data.Length;
        ulong s = seed ^ Wymix(seed ^ WyS0, WyS1);
        ulong a = 0, b = 0;
        if (len <= 16)
        {
            if (len >= 4)
            {
                a = (R4(data, 0) << 32) | R4(data, (len >> 3) << 2);
                b = (R4(data, len - 4) << 32) | R4(data, len - 4 - ((len >> 3) << 2));
            }
            else if (len > 0)
            {
                a = ((ulong)data[0] << 16) | ((ulong)data[len >> 1] << 8) | data[len - 1];
            }
        }
        else
        {
            int i = len;
            int p = 0;
            if (i > 48)
            {
                ulong see1 = s, see2 = s;
                while (i > 48)
                {
                    s = Wymix(R8(data, p) ^ WyS1, R8(data, p + 8) ^ s);
                    see1 = Wymix(R8(data, p + 16) ^ WyS2, R8(data, p + 24) ^ see1);
                    see2 = Wymix(R8(data, p + 32) ^ WyS3, R8(data, p + 40) ^ see2);
                    p += 48;
                    i -= 48;
                }
                s ^= see1 ^ see2;
            }
            while (i > 16)
            {
                s = Wymix(R8(data, p) ^ WyS1, R8(data, p + 8) ^ s);
                p += 16;
                i -= 16;
            }
            a = R8(data, len - 16);
            b = R8(data, len - 8);
        }
        return Wymix(WyS1 ^ (ulong)len, Wymix(a ^ WyS1, b ^ s));
    }

    public static ulong Hash42(ReadOnlySpan<byte> key, ulong seed = DefaultSeed) => Wyhash64(key, seed) & H42Mask;

    public static ulong HashTagAddr(byte tag, ReadOnlySpan<byte> addr)
    {
        Span<byte> k = stackalloc byte[21];
        k[0] = tag;
        addr[..20].CopyTo(k[1..]);
        return Hash42(k);
    }

    public static ulong HashTagTopic(int pos, ReadOnlySpan<byte> topic)
    {
        byte tag = pos switch { 0 => TagLogTopic0, 1 => TagLogTopic1, 2 => TagLogTopic2, _ => TagLogTopic3 };
        Span<byte> k = stackalloc byte[33];
        k[0] = tag;
        topic[..32].CopyTo(k[1..]);
        return Hash42(k);
    }

    public static ulong HashTagTopicAny(ReadOnlySpan<byte> topic)
    {
        Span<byte> k = stackalloc byte[33];
        k[0] = TagLogTopicAny;
        topic[..32].CopyTo(k[1..]);
        return Hash42(k);
    }

    public delegate List<ulong[]>? ClausePlan(uint flags, bool allTraced);

    public static List<ulong[]>? BuildTxClauses(
        uint flags, bool allTraced, IReadOnlyList<byte[]>? froms, IReadOnlyList<byte[]>? tos, IReadOnlyList<byte[]>? sels)
    {
        List<ulong[]> clauses = [];
        if ((flags & HistFlagNoTx) != 0)
        {
            if (!allTraced) return null;
            if (froms is { Count: > 0 })
            {
                ulong[] cl = new ulong[froms.Count];
                for (int i = 0; i < froms.Count; i++) cl[i] = HashTagAddr(TagTraceFrom, froms[i]);
                clauses.Add(cl);
            }
            if (tos is { Count: > 0 })
            {
                ulong[] cl = new ulong[tos.Count];
                for (int i = 0; i < tos.Count; i++) cl[i] = HashTagAddr(TagTraceTo, tos[i]);
                clauses.Add(cl);
            }
        }
        else
        {
            if (froms is { Count: > 0 })
            {
                ulong[] cl = new ulong[froms.Count];
                for (int i = 0; i < froms.Count; i++) cl[i] = HashTagAddr(TagTxFrom, froms[i]);
                clauses.Add(cl);
            }
            if (tos is { Count: > 0 } && sels is { Count: > 0 } && (long)tos.Count * sels.Count <= 32L)
            {
                ulong[] cl = new ulong[tos.Count * sels.Count];
                int k = 0;
                for (int i = 0; i < tos.Count; i++)
                    for (int j = 0; j < sels.Count; j++)
                        cl[k++] = HashTagAddrSel(TagTxToSel, tos[i], sels[j]);
                clauses.Add(cl);
            }
            else if (tos is { Count: > 0 })
            {
                ulong[] cl = new ulong[tos.Count];
                for (int i = 0; i < tos.Count; i++) cl[i] = HashTagAddr(TagTxTo, tos[i]);
                clauses.Add(cl);
            }
        }
        return clauses.Count == 0 ? null : clauses;
    }

    public static List<ulong[]>? BuildLogClauses(
        uint flags, IReadOnlyList<byte[]>? addrs, IReadOnlyList<IReadOnlyList<byte[]>?>? topics)
    {
        List<ulong[]> clauses = [];
        if ((flags & HistFlagUntypedTopics) != 0)
        {
            if (addrs is { Count: > 0 })
            {
                ulong[] cl = new ulong[addrs.Count];
                for (int i = 0; i < addrs.Count; i++) cl[i] = HashTagAddr(TagLogAddr, addrs[i]);
                clauses.Add(cl);
            }
            if (topics is not null)
            {
                for (int pos = 0; pos < topics.Count; pos++)
                {
                    IReadOnlyList<byte[]>? ts = topics[pos];
                    if (ts is not { Count: > 0 }) continue;
                    ulong[] cl = new ulong[ts.Count];
                    for (int i = 0; i < ts.Count; i++) cl[i] = HashTagTopicAny(ts[i]);
                    clauses.Add(cl);
                }
            }
            return clauses.Count == 0 ? null : clauses;
        }
        IReadOnlyList<byte[]>? t0s = topics is { Count: >= 1 } && topics[0] is { Count: > 0 } ? topics[0] : null;
        if (addrs is { Count: > 0 } && t0s is not null && (long)addrs.Count * t0s.Count <= 32L)
        {
            ulong[] cl = new ulong[addrs.Count * t0s.Count];
            int k = 0;
            for (int i = 0; i < addrs.Count; i++)
                for (int j = 0; j < t0s.Count; j++)
                    cl[k++] = HashTagAddrT0(addrs[i], t0s[j]);
            clauses.Add(cl);
        }
        else
        {
            if (addrs is { Count: > 0 })
            {
                ulong[] cl = new ulong[addrs.Count];
                for (int i = 0; i < addrs.Count; i++) cl[i] = HashTagAddr(TagLogAddr, addrs[i]);
                clauses.Add(cl);
            }
            if (t0s is not null)
            {
                ulong[] cl = new ulong[t0s.Count];
                for (int i = 0; i < t0s.Count; i++) cl[i] = HashTagTopic(0, t0s[i]);
                clauses.Add(cl);
            }
        }
        if (topics is not null)
        {
            for (int tp = 1; tp < Math.Min(4, topics.Count); tp++)
            {
                IReadOnlyList<byte[]>? tis = topics[tp];
                if (tis is not { Count: > 0 }) continue;
                if (t0s is not null && (tp == 1 || tp == 2) && (long)t0s.Count * tis.Count <= 32L)
                {
                    byte tag = tp == 1 ? TagLogT0T1 : TagLogT0T2;
                    ulong[] cl = new ulong[t0s.Count * tis.Count];
                    int k = 0;
                    for (int i = 0; i < t0s.Count; i++)
                        for (int j = 0; j < tis.Count; j++)
                            cl[k++] = HashTagT0Ti(tag, t0s[i], tis[j]);
                    clauses.Add(cl);
                }
                else
                {
                    ulong[] cl = new ulong[tis.Count];
                    for (int i = 0; i < tis.Count; i++) cl[i] = HashTagTopic(tp, tis[i]);
                    clauses.Add(cl);
                }
            }
        }
        return clauses.Count == 0 ? null : clauses;
    }

    public static List<ulong[]>? BuildFrameClauses(
        uint flags, bool transfersOnly, IReadOnlyList<byte[]>? froms, IReadOnlyList<byte[]>? tos, IReadOnlyList<byte[]>? sels)
    {
        // Local Nethermind segments (flags without HistFlagUntypedTopics/HistFlagNoTx) emit TagEthOut, TagEthIn,
        // and TagTraceToSel; CDN snapshot segments only guarantee TagTraceFrom/TagTraceTo.
        bool hasExtendedTraceKeys = (flags & (HistFlagUntypedTopics | HistFlagNoTx)) == 0;
        List<ulong[]> clauses = [];
        if (transfersOnly && hasExtendedTraceKeys)
        {
            if (froms is { Count: > 0 })
            {
                ulong[] cl = new ulong[froms.Count];
                for (int i = 0; i < froms.Count; i++) cl[i] = HashTagAddr(TagEthOut, froms[i]);
                clauses.Add(cl);
            }
            if (tos is { Count: > 0 })
            {
                ulong[] cl = new ulong[tos.Count];
                for (int i = 0; i < tos.Count; i++) cl[i] = HashTagAddr(TagEthIn, tos[i]);
                clauses.Add(cl);
            }
            return clauses.Count == 0 ? null : clauses;
        }

        if (froms is { Count: > 0 })
        {
            ulong[] cl = new ulong[froms.Count];
            for (int i = 0; i < froms.Count; i++) cl[i] = HashTagAddr(TagTraceFrom, froms[i]);
            clauses.Add(cl);
        }
        if (hasExtendedTraceKeys && tos is { Count: > 0 } && sels is { Count: > 0 } && (long)tos.Count * sels.Count <= 32L)
        {
            ulong[] cl = new ulong[tos.Count * sels.Count];
            int k = 0;
            for (int i = 0; i < tos.Count; i++)
                for (int j = 0; j < sels.Count; j++)
                    cl[k++] = HashTagAddrSel(TagTraceToSel, tos[i], sels[j]);
            clauses.Add(cl);
        }
        else if (tos is { Count: > 0 })
        {
            ulong[] cl = new ulong[tos.Count];
            for (int i = 0; i < tos.Count; i++) cl[i] = HashTagAddr(TagTraceTo, tos[i]);
            clauses.Add(cl);
        }
        return clauses.Count == 0 ? null : clauses;
    }

    internal readonly record struct Anchor(ulong Block, byte[] Hash);

    internal static Anchor? ReadAnchor(string dir)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "anchor.json")));
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 2 ||
                !root.TryGetProperty("block", out JsonElement height) || height.ValueKind != JsonValueKind.Number ||
                !height.TryGetUInt64(out ulong block) ||
                !root.TryGetProperty("hash", out JsonElement digest) || digest.ValueKind != JsonValueKind.String ||
                digest.GetString() is not { Length: 66 } hash || !hash.StartsWith("0x", StringComparison.Ordinal))
                throw new IOException("Invalid anchor.json");
            return new Anchor(block, Convert.FromHexString(hash.AsSpan(2)));
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception e) when (e is JsonException or FormatException) { throw new IOException("Invalid anchor.json", e); }
    }

    internal static void SaveAnchor(string dir, ulong block, byte[] hash)
    {
        string tmp = Path.Combine(dir, "anchor.json.tmp");
        string dst = Path.Combine(dir, "anchor.json");
        string body = $"{{\"block\":{block},\"hash\":\"0x{Convert.ToHexStringLower(hash)}\"}}";
        using (FileStream fs = new(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(body);
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, dst, overwrite: true);
        SyncDir(dir);
    }

    private static void ClearAnchor(string dir)
    {
        foreach (string name in new[] { "anchor.json", "anchor.json.tmp", "base_anchor.json", "base_anchor.json.tmp" })
        {
            string p = Path.Combine(dir, name);
            try { if (File.Exists(p)) File.Delete(p); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _ = e.Message; }
        }
    }

    public static ulong HashTagAddrT0(ReadOnlySpan<byte> addr, ReadOnlySpan<byte> t0)
    {
        Span<byte> k = stackalloc byte[53];
        k[0] = TagLogAddrT0;
        addr[..20].CopyTo(k.Slice(1, 20));
        t0[..32].CopyTo(k.Slice(21, 32));
        return Hash42(k);
    }

    public static ulong HashTagT0Ti(byte tag, ReadOnlySpan<byte> t0, ReadOnlySpan<byte> ti)
    {
        Span<byte> k = stackalloc byte[65];
        k[0] = tag;
        t0[..32].CopyTo(k.Slice(1, 32));
        ti[..32].CopyTo(k.Slice(33, 32));
        return Hash42(k);
    }

    public static ulong HashTagAddrSel(byte tag, ReadOnlySpan<byte> addr, ReadOnlySpan<byte> sel)
    {
        Span<byte> k = stackalloc byte[25];
        k[0] = tag;
        addr[..20].CopyTo(k.Slice(1, 20));
        sel[..4].CopyTo(k.Slice(21, 4));
        return Hash42(k);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BucketOf(ulong h42) => (int)(((h42 & 0xffUL) << 10) | ((h42 >> 8) & 0x3ffUL));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong H42Of(int b, ulong hsuf) => (hsuf << 18) | ((ulong)(uint)(b & 0x3ff) << 8) | (ulong)((uint)b >> 10);

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _ = e; }
    }

    private static string SegName(ulong id) => $"seg.{id:D6}";
    private static string LiveLogPath(string dir, ulong id) => Path.Combine(dir, $"live.{id:D6}.log");

    // --- Sharded 8-bit Binary Fuse Filter (MIPF0001) ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong FuseMix64(ulong x)
    {
        x ^= x >> 30;
        x *= 0xbf58476d1ce4e5b9UL;
        x ^= x >> 27;
        x *= 0x94d049bb133111ebUL;
        return x ^ (x >> 31);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte FuseFingerprint(ulong h)
    {
        ulong x = h ^ (h >> 32);
        return (byte)(x ^ (x >> 16) ^ (x >> 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Fastrange32(uint x, uint n) => (uint)(((ulong)x * n) >> 32);

    private static uint FuseSegLenFor(int size)
    {
        if (size == 0) return 4;
        double f = Math.Log(size) / Math.Log(3.33) + 2.25;
        int p = Math.Clamp((int)Math.Floor(f), 2, 18);
        return 1u << p;
    }

    private static double FuseSizeFactor(int size)
    {
        if (size == 0) return 1.125;
        double l = Math.Max(1.0, Math.Log(size));
        return Math.Clamp(0.875 + 0.25 * Math.Log(1_000_000.0) / l, 1.125, 2.0);
    }

    internal readonly struct Fuse8Shard(ulong seed, uint segLen, uint segCountLen, byte[] fp)
    {
        public readonly ulong Seed = seed;
        public readonly uint SegLen = segLen;
        public readonly uint SegLenMask = segLen > 0 ? segLen - 1 : 0;
        public readonly uint SegCountLen = segCountLen;
        public readonly byte[] Fp = fp;

        public static Fuse8Shard Empty() => new(0, 1, 0, []);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MayContain(ulong h)
        {
            if (Fp.Length == 0) return false;
            ulong mh = FuseMix64(h + Seed);
            uint h0 = Fastrange32((uint)(mh >> 32), SegCountLen);
            uint h1 = (h0 + SegLen) ^ ((uint)(mh >> 18) & SegLenMask);
            uint h2 = (h0 + 2 * SegLen) ^ ((uint)mh & SegLenMask);
            return (byte)(Fp[h0] ^ Fp[h1] ^ Fp[h2]) == FuseFingerprint(mh);
        }

        public static Fuse8Shard Build(ReadOnlySpan<ulong> keys, ulong baseSeed)
        {
            int size = keys.Length;
            if (size == 0) return Empty();
            uint segLen = FuseSegLenFor(size);
            int cap = (int)Math.Ceiling(size * FuseSizeFactor(size));
            int segCount = Math.Max(3, (cap + (int)segLen - 1) / (int)segLen);
            int arrLen = segCount * (int)segLen;
            if (arrLen < size + 32)
            {
                segCount++;
                arrLen = segCount * (int)segLen;
            }
            byte[] t2count = new byte[arrLen];
            ulong[] t2hash = new ulong[arrLen];
            uint[] alone = new uint[arrLen];
            ulong[] reverseOrder = new ulong[size];
            byte[] reverseH = new byte[size];

            for (ulong attempt = 0; ; attempt++)
            {
                if (attempt > 0 && (attempt % 16) == 0)
                {
                    cap = (cap * 11) / 10 + (int)segLen;
                    if (segLen < 4) segLen = 4;
                    segCount = Math.Max(3, (cap + (int)segLen - 1) / (int)segLen);
                    arrLen = segCount * (int)segLen;
                    t2count = new byte[arrLen];
                    t2hash = new ulong[arrLen];
                    alone = new uint[arrLen];
                }
                ulong seed = FuseMix64(baseSeed + attempt * DefaultSeed);
                uint segLenMask = segLen - 1;
                uint segCountLen = (uint)(segCount - 2) * segLen;
                Array.Clear(t2count);
                Array.Clear(t2hash);

                bool overflow = false;
                for (int idx = 0; idx < size; idx++)
                {
                    ulong mh = FuseMix64(keys[idx] + seed);
                    uint h0 = Fastrange32((uint)(mh >> 32), segCountLen);
                    uint h1 = (h0 + segLen) ^ ((uint)(mh >> 18) & segLenMask);
                    uint h2 = (h0 + 2 * segLen) ^ ((uint)mh & segLenMask);
                    if (t2count[h0] == 255 || t2count[h1] == 255 || t2count[h2] == 255)
                    {
                        overflow = true;
                        break;
                    }
                    t2count[h0]++; t2hash[h0] ^= mh;
                    t2count[h1]++; t2hash[h1] ^= mh;
                    t2count[h2]++; t2hash[h2] ^= mh;
                }
                if (overflow) continue;

                int aloneLen = 0;
                for (int i = 0; i < arrLen; i++)
                {
                    if (t2count[i] == 1) alone[aloneLen++] = (uint)i;
                }
                int stackSize = 0;
                while (aloneLen > 0)
                {
                    uint i = alone[--aloneLen];
                    if (t2count[i] != 1) continue;
                    ulong mh = t2hash[i];
                    uint h0 = Fastrange32((uint)(mh >> 32), segCountLen);
                    uint h1 = (h0 + segLen) ^ ((uint)(mh >> 18) & segLenMask);
                    uint h2 = (h0 + 2 * segLen) ^ ((uint)mh & segLenMask);
                    byte found = i == h0 ? (byte)0 : (i == h1 ? (byte)1 : (byte)2);
                    reverseOrder[stackSize] = mh;
                    reverseH[stackSize] = found;
                    stackSize++;
                    if (--t2count[h0] == 1) alone[aloneLen++] = h0;
                    t2hash[h0] ^= mh;
                    if (--t2count[h1] == 1) alone[aloneLen++] = h1;
                    t2hash[h1] ^= mh;
                    if (--t2count[h2] == 1) alone[aloneLen++] = h2;
                    t2hash[h2] ^= mh;
                }
                if (stackSize == size)
                {
                    byte[] fp = new byte[arrLen];
                    for (int s = stackSize - 1; s >= 0; s--)
                    {
                        ulong mh = reverseOrder[s];
                        byte found = reverseH[s];
                        uint h0 = Fastrange32((uint)(mh >> 32), segCountLen);
                        uint h1 = (h0 + segLen) ^ ((uint)(mh >> 18) & segLenMask);
                        uint h2 = (h0 + 2 * segLen) ^ ((uint)mh & segLenMask);
                        byte f = FuseFingerprint(mh);
                        if (found == 0) fp[h0] = (byte)(f ^ fp[h1] ^ fp[h2]);
                        else if (found == 1) fp[h1] = (byte)(f ^ fp[h0] ^ fp[h2]);
                        else fp[h2] = (byte)(f ^ fp[h0] ^ fp[h1]);
                    }
                    return new Fuse8Shard(seed, segLen, segCountLen, fp);
                }
            }
        }

        public void WriteTo(CrcWriter w)
        {
            Span<byte> hdr = stackalloc byte[20];
            BinaryPrimitives.WriteUInt64LittleEndian(hdr[..8], Seed);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(8, 4), SegLen);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(12, 4), SegCountLen);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), (uint)Fp.Length);
            w.Write(hdr);
            if (Fp.Length > 0) w.Write(Fp);
        }
    }

    private sealed class ShardedFuse8
    {
        public readonly Fuse8Shard[] Shards = new Fuse8Shard[NumShards];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MayContainHash(ulong h42) => Shards[h42 & 0xff].MayContain(h42);

        public static ShardedFuse8 Parse(ReadOnlySpan<byte> data)
        {
            if (data.Length < 16 || !data[..8].SequenceEqual(FuseMagic)) throw new IOException("fuse8: bad magic");
            if (BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4)) != NumShards) throw new IOException("fuse8: bad shard count");
            ShardedFuse8 sf = new();
            int pos = 16;
            for (int i = 0; i < NumShards; i++)
            {
                if (pos + 20 > data.Length) throw new IOException("fuse8: truncated shard header");
                ulong seed = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, 8));
                uint segLen = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 8, 4));
                uint segCountLen = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 12, 4));
                int fpLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 16, 4));
                pos += 20;
                if (fpLen < 0 || pos + fpLen > data.Length) throw new IOException("fuse8: truncated fp");
                sf.Shards[i] = new Fuse8Shard(seed, segLen, segCountLen, data.Slice(pos, fpLen).ToArray());
                pos += fpLen;
            }
            return sf;
        }
    }

    // --- Integrity Writers & Verifiers ---

    internal sealed class CrcWriter(string path, int bufCap) : IDisposable
    {
        private FileStream? _fs = new(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        private readonly byte[] _buf = new byte[bufCap];
        private int _pos;
        private uint _crc;

        public void Write(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty) return;
            _crc = Crc32CUpdate(_crc, data);
            int off = 0;
            while (off < data.Length)
            {
                int space = _buf.Length - _pos;
                if (space == 0)
                {
                    _fs!.Write(_buf, 0, _pos);
                    _pos = 0;
                    space = _buf.Length;
                }
                int n = Math.Min(space, data.Length - off);
                data.Slice(off, n).CopyTo(_buf.AsSpan(_pos, n));
                _pos += n;
                off += n;
            }
        }

        public void WritePtr(byte* ptr, long len)
        {
            long pos = 0;
            while (pos < len)
            {
                int n = (int)Math.Min(256 * 1024, len - pos);
                Write(new ReadOnlySpan<byte>(ptr + pos, n));
                pos += n;
            }
        }

        public void WriteU32(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            Write(b);
        }

        public void Finish()
        {
            try
            {
                if (_pos > 0)
                {
                    _fs!.Write(_buf, 0, _pos);
                    _pos = 0;
                }
                Span<byte> foot = stackalloc byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(foot[..4], _crc);
                FooterMagic.CopyTo(foot[4..]);
                _fs!.Write(foot);
                _fs.Flush(true);
                _fs.Dispose();
                _fs = null;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _fs?.Dispose();
            _fs = null;
        }
    }

    private sealed class DirWriter : IDisposable
    {
        private FileStream? _fs;
        private readonly byte[] _buf = new byte[1 << 20];
        private int _pos;
        public readonly ulong TxCumOff;
        public readonly ulong TracedBitsOff;
        public readonly ulong BucketsOff;
        public readonly ulong SlotsOff;
        public ulong SlotCount;
        private uint _slotsCrc;

        public DirWriter(string path, int txCumLen, int tracedBitsLen)
        {
            TxCumOff = HistHdrLen;
            TracedBitsOff = TxCumOff + (ulong)txCumLen * 4UL;
            BucketsOff = TracedBitsOff + (ulong)tracedBitsLen;
            SlotsOff = BucketsOff + (ulong)(NumBuckets + 1) * 8UL;
            _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
            _fs.Seek((long)SlotsOff, SeekOrigin.Begin);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void PushSlot(ulong slot)
        {
            if (_pos + 8 > _buf.Length) FlushSlots();
            BinaryPrimitives.WriteUInt64LittleEndian(_buf.AsSpan(_pos, 8), slot);
            _pos += 8;
            SlotCount++;
        }

        private void FlushSlots()
        {
            if (_pos == 0) return;
            _slotsCrc = Crc32CUpdate(_slotsCrc, _buf.AsSpan(0, _pos));
            _fs!.Write(_buf, 0, _pos);
            _pos = 0;
        }

        public void Finish(ulong loBlock, ulong hiBlock, uint flags, ReadOnlySpan<byte> hiHash, uint[] txCum, byte[] tracedBits, ulong[] buckets)
        {
            try
            {
                FlushSlots();
                byte[] prefix = new byte[(int)SlotsOff];
                HistMagic.CopyTo(prefix, 0);
                BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(8, 8), loBlock);
                BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(16, 8), hiBlock);
                BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(24, 4), txCum[^1]);
                BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(28, 4), flags);
                BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(32, 8), SlotCount);
                BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(40, 8), TxCumOff);
                BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(48, 8), BucketsOff);
                BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(56, 8), SlotsOff);
                hiHash[..32].CopyTo(prefix.AsSpan(64, 32));
                BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(96, 8), TracedBitsOff);
                BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(104, 8), (ulong)tracedBits.Length);
                int o = (int)TxCumOff;
                for (int i = 0; i < txCum.Length; i++, o += 4) BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(o, 4), txCum[i]);
                tracedBits.CopyTo(prefix, (int)TracedBitsOff);
                o = (int)BucketsOff;
                for (int i = 0; i < buckets.Length; i++, o += 8) BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(o, 8), buckets[i]);

                uint totalCrc = Crc32CCombine(Crc32C(prefix), _slotsCrc, SlotCount * 8UL);
                _fs!.Seek(0, SeekOrigin.Begin);
                _fs.Write(prefix);
                _fs.Seek((long)(SlotsOff + SlotCount * 8UL), SeekOrigin.Begin);
                Span<byte> foot = stackalloc byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(foot[..4], totalCrc);
                FooterMagic.CopyTo(foot[4..]);
                _fs.Write(foot);
                _fs.Flush(true);
                _fs.Dispose();
                _fs = null;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _fs?.Dispose();
            _fs = null;
        }
    }

    private static void VerifyFooterCrc(ReadOnlySpan<byte> data, string label)
    {
        if (data.Length < 8 || !data[^4..].SequenceEqual(FooterMagic))
            throw new IOException($"{label}: missing HEND footer");
        uint expect = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(data.Length - 8, 4));
        uint actual = Crc32C(data[..^8]);
        if (actual != expect)
            throw new IOException($"{label}: CRC32C mismatch (expected 0x{expect:x8}, got 0x{actual:x8})");
    }

    private static void VerifyFileCrc(string path, string label)
    {
        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long sz = fs.Length;
        if (sz < 8) throw new IOException($"{label}: truncated file (<8 bytes)");
        byte[] buf = new byte[256 * 1024];
        long rem = sz - 8;
        uint crc = 0;
        while (rem > 0)
        {
            int want = (int)Math.Min(buf.Length, rem);
            int n = fs.Read(buf, 0, want);
            if (n <= 0) throw new IOException($"{label}: unexpected EOF");
            crc = Crc32CUpdate(crc, buf.AsSpan(0, n));
            rem -= n;
        }
        Span<byte> foot = stackalloc byte[8];
        fs.ReadExactly(foot);
        if (!foot[4..].SequenceEqual(FooterMagic)) throw new IOException($"{label}: missing HEND footer");
        uint expect = BinaryPrimitives.ReadUInt32LittleEndian(foot[..4]);
        if (crc != expect) throw new IOException($"{label}: CRC32C mismatch (expected 0x{expect:x8}, got 0x{crc:x8})");
        if (OperatingSystem.IsLinux()) _ = PosixFadvise((int)fs.SafeFileHandle.DangerousGetHandle(), 0, 0, MadvDontNeed);
    }

    private static void VerifyViewFooterCrc(MappedView view, string label)
    {
        if (view.Length < 8) throw new IOException($"{label}: truncated view");
        for (int i = 0; i < 4; i++)
        {
            if (view.Ptr[view.Length - 4 + i] != FooterMagic[i]) throw new IOException($"{label}: missing HEND footer");
        }
        long bodyEnd = view.Length - 8;
        uint actual = Crc32CUpdatePtr(0, view.Ptr, bodyEnd);
        uint expect = view.ReadU32(bodyEnd);
        if (actual != expect) throw new IOException($"{label}: CRC32C mismatch (expected 0x{expect:x8}, got 0x{actual:x8})");
    }

    // --- Fast Byte/Uint Buffers & Varint / 3-Way Chunk Codec ---

    private sealed class ByteBuf(int cap)
    {
        public byte[] A = new byte[cap];
        public int Len;

        public void Clear() => Len = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Ensure(int add)
        {
            int need = Len + add;
            if (need > A.Length) Array.Resize(ref A, Math.Max(need, A.Length * 2));
        }

        public void PutByte(byte v) { Ensure(1); A[Len++] = v; }
        public void PutU16(ushort v) { Ensure(2); BinaryPrimitives.WriteUInt16LittleEndian(A.AsSpan(Len, 2), v); Len += 2; }
        public void PutU32(uint v) { Ensure(4); BinaryPrimitives.WriteUInt32LittleEndian(A.AsSpan(Len, 4), v); Len += 4; }
        public void PutU64(ulong v) { Ensure(8); BinaryPrimitives.WriteUInt64LittleEndian(A.AsSpan(Len, 8), v); Len += 8; }

        public void PutBytes(ReadOnlySpan<byte> s)
        {
            Ensure(s.Length);
            s.CopyTo(A.AsSpan(Len, s.Length));
            Len += s.Length;
        }

        public void PutPtr(byte* ptr, int n) => PutBytes(new ReadOnlySpan<byte>(ptr, n));

        public void PutVarint(uint v)
        {
            Ensure(5);
            while (v >= 0x80u)
            {
                A[Len++] = (byte)((v & 0x7fu) | 0x80u);
                v >>= 7;
            }
            A[Len++] = (byte)v;
        }

        public void PutChunkHdr(uint count, uint firstTx, uint lastTx, uint endOff)
        {
            PutU32(count);
            PutU32(firstTx);
            PutU32(lastTx);
            PutU32(endOff);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint GetVarint(byte* p, ref long pos, long end)
    {
        if (pos >= end) return 0;
        byte b0 = p[pos];
        if (b0 < 0x80) { pos++; return b0; }
        if (pos + 1 >= end) { pos++; return (uint)(b0 & 0x7f); }
        byte b1 = p[pos + 1];
        if (b1 < 0x80) { pos += 2; return (uint)(b0 & 0x7f) | ((uint)b1 << 7); }
        uint v = 0;
        int shift = 0;
        while (pos < end && shift < 35)
        {
            byte b = p[pos++];
            v |= (uint)(b & 0x7f) << shift;
            if (b < 0x80) break;
            shift += 7;
        }
        return v;
    }

    private static (uint first, uint last) FlatFirstLast(uint cnt, byte* pay, long payLen)
    {
        if (cnt == 0) return (0, 0);
        long pos = 0;
        uint first = GetVarint(pay, ref pos, payLen);
        uint prev = first;
        for (uint i = 1; i < cnt; i++) prev += GetVarint(pay, ref pos, payLen);
        return (first, prev);
    }

    private static void DecodeDvArray(int cnt, byte* pay, long payLen, uint[] dst)
    {
        long pos = 0;
        uint prev = 0;
        for (int i = 0; i < cnt; i++)
        {
            prev += GetVarint(pay, ref pos, payLen);
            dst[i] = prev;
        }
    }

    private static void DecodeDvChunk(int cnt, uint firstTx, byte* pay, long payLen, uint[] dst)
    {
        if (cnt == 0) return;
        dst[0] = firstTx;
        long pos = 0;
        uint prev = firstTx;
        for (int i = 1; i < cnt; i++)
        {
            prev += GetVarint(pay, ref pos, payLen);
            dst[i] = prev;
        }
    }

    private readonly struct ChunkHdr(uint count, uint firstTx, uint lastTx, uint endOff)
    {
        public readonly uint Count = count;
        public readonly uint FirstTx = firstTx;
        public readonly uint LastTx = lastTx;
        public readonly uint EndOff = endOff;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ChunkHdr ReadChunkHdr(byte* hdrs, int ci)
    {
        byte* o = hdrs + (long)ci * 16L;
        return new ChunkHdr(
            Unsafe.ReadUnaligned<uint>(o),
            Unsafe.ReadUnaligned<uint>(o + 4),
            Unsafe.ReadUnaligned<uint>(o + 8),
            Unsafe.ReadUnaligned<uint>(o + 12));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ChunkPayStart(byte* hdrs, int ci) => ci == 0 ? 0L : ReadChunkHdr(hdrs, ci - 1).EndOff;

    private static int DecodeChunkArray(ChunkHdr ch, byte* pay, int payLen, uint[] dst)
    {
        int cnt = (int)Math.Min(ch.Count & ChunkCntMask, SubblockLen);
        if ((ch.Count & ChunkBitmapBit) != 0)
        {
            uint baseTx = ch.FirstTx;
            int n = 0;
            int bi = 0;
            while (bi + 8 <= payLen && n < SubblockLen)
            {
                ulong w = Unsafe.ReadUnaligned<ulong>(pay + bi);
                uint bitBase = baseTx + (uint)(bi * 8);
                while (w != 0 && n < SubblockLen)
                {
                    dst[n++] = bitBase + (uint)BitOperations.TrailingZeroCount(w);
                    w &= w - 1;
                }
                bi += 8;
            }
            while (bi < payLen && n < SubblockLen)
            {
                uint b = pay[bi];
                uint bitBase = baseTx + (uint)(bi * 8);
                while (b != 0 && n < SubblockLen)
                {
                    dst[n++] = bitBase + (uint)BitOperations.TrailingZeroCount(b);
                    b &= b - 1;
                }
                bi++;
            }
            return n;
        }
        if ((ch.Count & ChunkU16Bit) != 0)
        {
            if (cnt == 0) return 0;
            dst[0] = ch.FirstTx;
            int inner = Math.Min(Math.Max(0, cnt - 2), payLen >> 1);
            for (int i = 0; i < inner; i++) dst[1 + i] = ch.FirstTx + Unsafe.ReadUnaligned<ushort>(pay + (i << 1));
            if (cnt >= 2) { dst[1 + inner] = ch.LastTx; return 2 + inner; }
            return 1;
        }
        DecodeDvChunk(cnt, ch.FirstTx, pay, payLen, dst);
        return cnt;
    }

    private static void EncodeChunkInto(ReadOnlySpan<uint> chunk, uint basePayOff, ByteBuf tmpHdrs, ByteBuf tmpPay)
    {
        uint first = chunk[0];
        uint last = chunk[^1];
        uint span = last - first;
        int start = tmpPay.Len;
        for (int j = 1; j < chunk.Length; j++) tmpPay.PutVarint(chunk[j] - chunk[j - 1]);
        int dvBytes = tmpPay.Len - start;
        uint flags = 0;
        int bmBytes = (int)((span + 8u) >> 3);
        if (chunk.Length >= 16 && span < BitmapMaxSpan && bmBytes <= dvBytes)
        {
            tmpPay.Len = start;
            tmpPay.Ensure(bmBytes);
            Array.Clear(tmpPay.A, start, bmBytes);
            tmpPay.Len = start + bmBytes;
            foreach (uint tx in chunk)
            {
                int r = (int)(tx - first);
                tmpPay.A[start + (r >> 3)] |= (byte)(1 << (r & 7));
            }
            flags = ChunkBitmapBit;
        }
        else if (chunk.Length >= 8 && span <= ushort.MaxValue)
        {
            tmpPay.Len = start;
            for (int j = 1; j < chunk.Length - 1; j++) tmpPay.PutU16((ushort)(chunk[j] - first));
            flags = ChunkU16Bit;
        }
        tmpHdrs.PutChunkHdr((uint)chunk.Length | flags, first, last, basePayOff + (uint)tmpPay.Len);
    }

    private static bool U16SeekGe(ChunkHdr ch, byte* pay, int payLen, uint target, out uint res)
    {
        if (target <= ch.FirstTx) { res = ch.FirstTx; return true; }
        if (target > ch.LastTx) { res = 0; return false; }
        ushort rel = (ushort)(target - ch.FirstTx);
        int n = payLen >> 1;
        int l = 0, r = n;
        while (l < r)
        {
            int m = l + ((r - l) >> 1);
            if (Unsafe.ReadUnaligned<ushort>(pay + (m << 1)) < rel) l = m + 1;
            else r = m;
        }
        res = l < n ? ch.FirstTx + Unsafe.ReadUnaligned<ushort>(pay + (l << 1)) : ch.LastTx;
        return true;
    }

    private static bool U16SeekLe(ChunkHdr ch, byte* pay, int payLen, uint target, out uint res)
    {
        if (target >= ch.LastTx) { res = ch.LastTx; return true; }
        if (target < ch.FirstTx) { res = 0; return false; }
        ushort rel = (ushort)(target - ch.FirstTx);
        int n = payLen >> 1;
        int l = 0, r = n;
        while (l < r)
        {
            int m = l + ((r - l) >> 1);
            if (Unsafe.ReadUnaligned<ushort>(pay + (m << 1)) <= rel) l = m + 1;
            else r = m;
        }
        res = l > 0 ? ch.FirstTx + Unsafe.ReadUnaligned<ushort>(pay + ((l - 1) << 1)) : ch.FirstTx;
        return true;
    }

    private static bool BitmapSeekGe(uint firstTx, byte* pay, int payLen, uint target, out uint res)
    {
        int rel = (int)(target - firstTx);
        int bi = rel >> 3;
        if (bi >= payLen) { res = 0; return false; }
        uint b0 = (uint)(pay[bi] >> (rel & 7));
        if (b0 != 0) { res = target + (uint)BitOperations.TrailingZeroCount(b0); return true; }
        bi++;
        while (bi + 8 <= payLen)
        {
            ulong w = Unsafe.ReadUnaligned<ulong>(pay + bi);
            if (w != 0) { res = firstTx + (uint)(bi * 8) + (uint)BitOperations.TrailingZeroCount(w); return true; }
            bi += 8;
        }
        while (bi < payLen)
        {
            uint b = pay[bi];
            if (b != 0) { res = firstTx + (uint)(bi * 8) + (uint)BitOperations.TrailingZeroCount(b); return true; }
            bi++;
        }
        res = 0;
        return false;
    }

    private static bool BitmapSeekLe(uint firstTx, byte* pay, int payLen, uint target, out uint res)
    {
        if (payLen == 0) { res = 0; return false; }
        int rel = (int)(target - firstTx);
        int bi = rel >> 3;
        uint mask;
        if (bi >= payLen) { bi = payLen - 1; mask = 0xffu; }
        else mask = (1u << ((rel & 7) + 1)) - 1u;
        uint b0 = pay[bi] & mask;
        if (b0 != 0) { res = firstTx + (uint)(bi * 8) + (uint)(31 - BitOperations.LeadingZeroCount(b0)); return true; }
        while (bi >= 8)
        {
            bi -= 8;
            ulong w = Unsafe.ReadUnaligned<ulong>(pay + bi);
            if (w != 0) { res = firstTx + (uint)(bi * 8) + (uint)(63 - BitOperations.LeadingZeroCount(w)); return true; }
        }
        while (bi > 0)
        {
            bi--;
            uint b = pay[bi];
            if (b != 0) { res = firstTx + (uint)(bi * 8) + (uint)(31 - BitOperations.LeadingZeroCount(b)); return true; }
        }
        res = 0;
        return false;
    }

    private static int FindFirstChunkGe(byte* hdrs, int nChunks, uint target)
    {
        int l = 0, r = nChunks;
        while (l < r)
        {
            int m = l + ((r - l) >> 1);
            if (ReadChunkHdr(hdrs, m).LastTx < target) l = m + 1;
            else r = m;
        }
        return l;
    }

    private static int FindLastChunkLe(byte* hdrs, int nChunks, uint target)
    {
        int l = 0, r = nChunks;
        while (l < r)
        {
            int m = l + ((r - l) >> 1);
            if (ReadChunkHdr(hdrs, m).FirstTx <= target) l = m + 1;
            else r = m;
        }
        return l == 0 ? -1 : l - 1;
    }

    // --- HistSlice & Lazy Zero-Decode HistIter ---

    private enum SliceKind : byte { Empty, Inline1, Inline2, Flat, Chunked }

    private readonly struct HistSlice(SliceKind kind, uint tx0, uint tx1, uint totalCount, uint lastTx, int nChunks, byte* hdrs, byte* payloads, long payLen)
    {
        public readonly SliceKind Kind = kind;
        public readonly uint Tx0 = tx0;
        public readonly uint Tx1 = tx1;
        public readonly uint TotalCount = totalCount;
        public readonly uint LastTx = lastTx;
        public readonly int NChunks = nChunks;
        public readonly byte* Hdrs = hdrs;
        public readonly byte* Payloads = payloads;
        public readonly long PayLen = payLen;

        public static HistSlice DecodeVal40(byte* arena, long arenaLen, ulong val40)
        {
            if ((val40 & ArenaBit) == 0)
            {
                uint tx0 = (uint)val40;
                uint d7 = (uint)((val40 >> 32) & 0x7fUL);
                return d7 == 0
                    ? new HistSlice(SliceKind.Inline1, tx0, 0, 1, tx0, 0, null, null, 0)
                    : new HistSlice(SliceKind.Inline2, tx0, tx0 + d7, 2, tx0 + d7, 0, null, null, 0);
            }
            long off = (long)(val40 & Off39Mask);
            if (off + 4 > arenaLen) return default;
            uint w0 = Unsafe.ReadUnaligned<uint>(arena + off);
            if ((w0 & ChunkedBit) == 0)
            {
                uint cnt = w0 & 0xffffu;
                int blen = (int)(w0 >> 16);
                if (cnt == 0 || cnt > SubblockLen || off + 4 + blen > arenaLen) return default;
                return new HistSlice(SliceKind.Flat, 0, 0, cnt, 0, 0, null, arena + off + 4, blen);
            }
            if (off + 12 > arenaLen) return default;
            uint lastTx = Unsafe.ReadUnaligned<uint>(arena + off + 4);
            int nChunks = (int)Unsafe.ReadUnaligned<uint>(arena + off + 8);
            long hdrsStart = off + 12;
            long hdrsEnd = hdrsStart + (long)nChunks * 16L;
            if (nChunks <= 0 || hdrsEnd > arenaLen) return default;
            byte* hdrs = arena + hdrsStart;
            long payLen = ReadChunkHdr(hdrs, nChunks - 1).EndOff;
            if (hdrsEnd + payLen > arenaLen) return default;
            return new HistSlice(SliceKind.Chunked, 0, 0, w0 & CntMask, lastTx, nChunks, hdrs, arena + hdrsEnd, payLen);
        }

        public bool IsEmpty => Kind == SliceKind.Empty;

        public bool TryBounds(out uint a, out uint b)
        {
            switch (Kind)
            {
                case SliceKind.Inline1: a = Tx0; b = Tx0; return true;
                case SliceKind.Inline2: a = Tx0; b = Tx1; return true;
                case SliceKind.Flat:
                    if (TotalCount == 0) { a = b = 0; return false; }
                    (a, b) = FlatFirstLast(TotalCount, Payloads, PayLen);
                    return true;
                case SliceKind.Chunked:
                    if (NChunks == 0) { a = b = 0; return false; }
                    a = ReadChunkHdr(Hdrs, 0).FirstTx;
                    b = LastTx;
                    return true;
                default: a = b = 0; return false;
            }
        }

        public ulong EstCountInRange(uint lo, uint hi)
        {
            if (lo > hi) return 0;
            switch (Kind)
            {
                case SliceKind.Inline1: return (Tx0 >= lo && Tx0 <= hi) ? 1UL : 0UL;
                case SliceKind.Inline2: return ((Tx0 >= lo && Tx0 <= hi) ? 1UL : 0UL) + ((Tx1 >= lo && Tx1 <= hi) ? 1UL : 0UL);
                case SliceKind.Flat:
                    if (TotalCount == 0) return 0;
                    (uint a, uint b) = FlatFirstLast(TotalCount, Payloads, PayLen);
                    return (b < lo || a > hi) ? 0UL : TotalCount;
                case SliceKind.Chunked:
                    if (NChunks == 0 || LastTx < lo) return 0;
                    if (lo == 0 && hi >= LastTx) return TotalCount;
                    int fc = (lo == 0 || lo <= ReadChunkHdr(Hdrs, 0).FirstTx) ? 0 : FindFirstChunkGe(Hdrs, NChunks, lo);
                    if (fc >= NChunks) return 0;
                    int lc = hi >= LastTx ? NChunks - 1 : FindLastChunkLe(Hdrs, NChunks, hi);
                    return lc < fc ? 0UL : (ulong)(lc - fc + 1) * SubblockLen;
                default: return 0;
            }
        }
    }

    private interface ISeekCursor
    {
        bool TryCurr(out ulong v);
        bool TryAdvance(out ulong v);
        bool TrySeek(ulong target, out ulong v);
        bool TryBatchSpan(out uint loT, out uint hiT, out int cnt, out int cid) { loT = hiT = 0; cnt = 0; cid = -1; return false; }
        bool PrefetchSpan(uint loT, uint hiT, int estProbes) => true;
    }

    private sealed class HistIter : ISeekCursor
    {
        private readonly uint[] _buf = new uint[SubblockLen];
        private int _pos, _end;
        private readonly bool _desc;
        private readonly uint _lo, _hi;
        private readonly byte* _hdrs;
        private readonly byte* _payloads;
        private readonly int _nChunks;
        private int _curChunk, _minChunk, _maxChunk;
        private ChunkHdr _curCh;
        private bool _chunkLoaded = true;
        private uint _lazyVal;
        private bool _exhausted = true;

        public HistIter(HistSlice sl, uint lo, uint hi, bool desc)
        {
            _desc = desc; _lo = lo; _hi = hi;
            _hdrs = sl.Hdrs; _payloads = sl.Payloads;
            if (lo > hi || sl.IsEmpty) return;
            if (sl.Kind == SliceKind.Chunked)
            {
                if (sl.NChunks == 0 || sl.LastTx < lo) return;
                int minC = (lo == 0 || ReadChunkHdr(_hdrs, 0).LastTx >= lo) ? 0 : FindFirstChunkGe(_hdrs, sl.NChunks, lo);
                if (minC >= sl.NChunks) return;
                int maxC = hi >= sl.LastTx ? sl.NChunks - 1 : FindLastChunkLe(_hdrs, sl.NChunks, hi);
                if (maxC < minC) return;
                _nChunks = sl.NChunks; _minChunk = minC; _maxChunk = maxC;
                _chunkLoaded = false; _exhausted = false;
                PointChunk(desc ? maxC : minC);
                return;
            }
            int n;
            if (sl.Kind == SliceKind.Inline1) { _buf[0] = sl.Tx0; n = 1; }
            else if (sl.Kind == SliceKind.Inline2) { _buf[0] = sl.Tx0; _buf[1] = sl.Tx1; n = 2; }
            else
            {
                if (sl.TotalCount == 0) return;
                long p0 = 0;
                if (GetVarint(sl.Payloads, ref p0, sl.PayLen) > hi) return;
                n = (int)sl.TotalCount;
                DecodeDvArray(n, sl.Payloads, sl.PayLen, _buf);
            }
            if (_buf[n - 1] < lo || _buf[0] > hi) return;
            int s = 0, r = n;
            while (s < r) { int m = s + ((r - s) >> 1); if (_buf[m] < lo) s = m + 1; else r = m; }
            int e = s; r = n;
            while (e < r) { int m = e + ((r - e) >> 1); if (_buf[m] <= hi) e = m + 1; else r = m; }
            if (s < e) { _pos = s; _end = e; _exhausted = false; }
        }

        private void PointChunk(int ci)
        {
            _curChunk = ci;
            _curCh = ReadChunkHdr(_hdrs, ci);
            if (_curCh.FirstTx >= _lo && _curCh.LastTx <= _hi)
            {
                _chunkLoaded = false;
                _lazyVal = _desc ? _curCh.LastTx : _curCh.FirstTx;
            }
            else if (!LoadCurrentChunk()) AdvanceChunk();
        }

        private bool LoadCurrentChunk()
        {
            long pStart = ChunkPayStart(_hdrs, _curChunk);
            int pLen = (int)(_curCh.EndOff - pStart);
            int cnt = DecodeChunkArray(_curCh, _payloads + pStart, pLen, _buf);
            int s = 0;
            if (_curCh.FirstTx < _lo)
            {
                int l = 0, r = cnt;
                while (l < r) { int m = l + ((r - l) >> 1); if (_buf[m] < _lo) l = m + 1; else r = m; }
                s = l;
            }
            int e = cnt;
            if (_curCh.LastTx > _hi)
            {
                int l = 0, r = cnt;
                while (l < r) { int m = l + ((r - l) >> 1); if (_buf[m] <= _hi) l = m + 1; else r = m; }
                e = l;
            }
            _pos = s; _end = e; _chunkLoaded = true;
            return s < e;
        }

        private void AdvanceChunk()
        {
            if (_nChunks == 0) { _exhausted = true; return; }
            while (true)
            {
                if (_desc) { if (_curChunk <= _minChunk) { _exhausted = true; return; } _curChunk--; }
                else { if (_curChunk >= _maxChunk) { _exhausted = true; return; } _curChunk++; }
                _curCh = ReadChunkHdr(_hdrs, _curChunk);
                if (_curCh.FirstTx >= _lo && _curCh.LastTx <= _hi)
                {
                    _chunkLoaded = false;
                    _lazyVal = _desc ? _curCh.LastTx : _curCh.FirstTx;
                    return;
                }
                if (LoadCurrentChunk()) return;
            }
        }

        private bool LazySeek(uint target, bool isGe, out uint res)
        {
            long pStart = ChunkPayStart(_hdrs, _curChunk);
            int pLen = (int)(_curCh.EndOff - pStart);
            byte* pay = _payloads + pStart;
            if ((_curCh.Count & ChunkBitmapBit) != 0)
                return isGe ? BitmapSeekGe(_curCh.FirstTx, pay, pLen, target, out res) : BitmapSeekLe(_curCh.FirstTx, pay, pLen, target, out res);
            return isGe ? U16SeekGe(_curCh, pay, pLen, target, out res) : U16SeekLe(_curCh, pay, pLen, target, out res);
        }

        public bool TryCurr(out ulong v)
        {
            if (_exhausted) { v = 0; return false; }
            if (!_chunkLoaded) { v = _lazyVal; return true; }
            if (_pos >= _end) { v = 0; return false; }
            v = _desc ? _buf[_end - 1] : _buf[_pos];
            return true;
        }

        public bool TryAdvance(out ulong v)
        {
            if (_exhausted) { v = 0; return false; }
            if (!_chunkLoaded)
            {
                if ((_curCh.Count & ChunkLazyMask) != 0)
                {
                    bool ok = false;
                    uint next = 0;
                    if (_desc) { if (_lazyVal > _curCh.FirstTx) ok = LazySeek(_lazyVal - 1, false, out next); }
                    else if (_lazyVal < _curCh.LastTx) ok = LazySeek(_lazyVal + 1, true, out next);
                    if (ok && next >= _lo && next <= _hi) { _lazyVal = next; v = next; return true; }
                    AdvanceChunk();
                    return TryCurr(out v);
                }
                uint prev = _lazyVal;
                if (!LoadCurrentChunk()) { AdvanceChunk(); return TryCurr(out v); }
                if (_desc) { if (_end > _pos && _buf[_end - 1] == prev) _end--; }
                else if (_pos < _end && _buf[_pos] == prev) _pos++;
                if (_pos >= _end) AdvanceChunk();
                return TryCurr(out v);
            }
            if (_desc) { if (_end > _pos) _end--; }
            else if (_pos < _end) _pos++;
            if (_pos >= _end) AdvanceChunk();
            return TryCurr(out v);
        }

        private int GallopChunkGe(int loC, int hiC, uint target)
        {
            if (loC >= hiC || ReadChunkHdr(_hdrs, loC).LastTx >= target) return loC;
            int step = 1, l = loC;
            while (l + step < hiC && ReadChunkHdr(_hdrs, l + step).LastTx < target) { l += step; step <<= 1; }
            int r = Math.Min(l + step + 1, hiC);
            l++;
            while (l < r) { int m = l + ((r - l) >> 1); if (ReadChunkHdr(_hdrs, m).LastTx < target) l = m + 1; else r = m; }
            return l;
        }

        private int GallopChunkLe(int loC, int hiC, uint target)
        {
            if (loC >= hiC) return -1;
            int r = hiC - 1;
            if (ReadChunkHdr(_hdrs, r).FirstTx <= target) return r;
            int step = 1;
            while (r > loC + step && ReadChunkHdr(_hdrs, r - step).FirstTx > target) { r -= step; step <<= 1; }
            int l = Math.Max(loC, r - step);
            while (l < r) { int m = l + ((r - l) >> 1); if (ReadChunkHdr(_hdrs, m).FirstTx > target) r = m; else l = m + 1; }
            return l == loC ? -1 : l - 1;
        }

        public bool TrySeek(ulong targetU, out ulong v)
        {
            if (!TryCurr(out ulong cur)) { v = 0; return false; }
            uint target = (uint)targetU;
            if (!_desc)
            {
                if (cur >= targetU) { v = cur; return true; }
                if (target > _hi) { _exhausted = true; v = 0; return false; }
                if (!_chunkLoaded)
                {
                    if (target > _curCh.LastTx)
                    {
                        int nc = GallopChunkGe(_curChunk + 1, _maxChunk + 1, target);
                        if (nc > _maxChunk) { _exhausted = true; v = 0; return false; }
                        PointChunk(nc);
                        if (_exhausted) { v = 0; return false; }
                        if (TryCurr(out cur) && cur >= targetU) { v = cur; return true; }
                    }
                    if (!_chunkLoaded && (_curCh.Count & ChunkLazyMask) != 0)
                    {
                        if (LazySeek(target, true, out uint lv) && lv <= _hi) { _lazyVal = lv; v = lv; return true; }
                        AdvanceChunk();
                        return TryCurr(out v);
                    }
                    if (!_chunkLoaded && !LoadCurrentChunk()) { AdvanceChunk(); return TryCurr(out v); }
                }
                else if (_nChunks > 0 && target > _buf[_end - 1])
                {
                    int nc = GallopChunkGe(_curChunk + 1, _maxChunk + 1, target);
                    if (nc > _maxChunk) { _exhausted = true; v = 0; return false; }
                    PointChunk(nc);
                    if (_exhausted) { v = 0; return false; }
                    if (TryCurr(out cur) && cur >= targetU) { v = cur; return true; }
                    if (!_chunkLoaded && (_curCh.Count & ChunkLazyMask) != 0)
                    {
                        if (LazySeek(target, true, out uint lv) && lv <= _hi) { _lazyVal = lv; v = lv; return true; }
                        AdvanceChunk();
                        return TryCurr(out v);
                    }
                    if (!_chunkLoaded && !LoadCurrentChunk()) { AdvanceChunk(); return TryCurr(out v); }
                }
                int l = _pos, r = _end;
                while (l < r) { int m = l + ((r - l) >> 1); if (_buf[m] < target) l = m + 1; else r = m; }
                _pos = l;
                if (_pos >= _end) AdvanceChunk();
                return TryCurr(out v);
            }
            if (cur <= targetU) { v = cur; return true; }
            if (target < _lo) { _exhausted = true; v = 0; return false; }
            if (!_chunkLoaded)
            {
                if (target < _curCh.FirstTx)
                {
                    int nc = GallopChunkLe(_minChunk, _curChunk, target);
                    if (nc < 0) { _exhausted = true; v = 0; return false; }
                    PointChunk(nc);
                    if (_exhausted) { v = 0; return false; }
                    if (TryCurr(out cur) && cur <= targetU) { v = cur; return true; }
                }
                if (!_chunkLoaded && (_curCh.Count & ChunkLazyMask) != 0)
                {
                    if (LazySeek(target, false, out uint lv) && lv >= _lo) { _lazyVal = lv; v = lv; return true; }
                    AdvanceChunk();
                    return TryCurr(out v);
                }
                if (!_chunkLoaded && !LoadCurrentChunk()) { AdvanceChunk(); return TryCurr(out v); }
            }
            else if (_nChunks > 0 && target < _buf[_pos])
            {
                int nc = GallopChunkLe(_minChunk, _curChunk, target);
                if (nc < 0) { _exhausted = true; v = 0; return false; }
                PointChunk(nc);
                if (_exhausted) { v = 0; return false; }
                if (TryCurr(out cur) && cur <= targetU) { v = cur; return true; }
                if (!_chunkLoaded && (_curCh.Count & ChunkLazyMask) != 0)
                {
                    if (LazySeek(target, false, out uint lv) && lv >= _lo) { _lazyVal = lv; v = lv; return true; }
                    AdvanceChunk();
                    return TryCurr(out v);
                }
                if (!_chunkLoaded && !LoadCurrentChunk()) { AdvanceChunk(); return TryCurr(out v); }
            }
            int ld = _pos, rd = _end;
            while (ld < rd) { int m = ld + ((rd - ld) >> 1); if (_buf[m] <= target) ld = m + 1; else rd = m; }
            if (ld > _pos) _end = ld;
            else { _end = _pos; AdvanceChunk(); }
            return TryCurr(out v);
        }

        public bool TryBatchSpan(out uint loT, out uint hiT, out int cnt, out int cid)
        {
            if (_exhausted) { loT = hiT = 0; cnt = 0; cid = -1; return false; }
            if (!_chunkLoaded) { loT = _curCh.FirstTx; hiT = _curCh.LastTx; cnt = (int)(_curCh.Count & ChunkCntMask); cid = _curChunk + 1; return true; }
            if (_pos < _end) { loT = _buf[_pos]; hiT = _buf[_end - 1]; cnt = _end - _pos; cid = _nChunks > 0 ? _curChunk + 1 : 0; return true; }
            loT = hiT = 0; cnt = 0; cid = -1; return false;
        }

        public bool PrefetchSpan(uint loT, uint hiT, int estProbes)
        {
            if (_nChunks < 8 || _exhausted || loT > hiT || estProbes < 8) return false;
            int cLo = _minChunk;
            if (loT > ReadChunkHdr(_hdrs, _minChunk).LastTx)
                cLo = Math.Clamp(FindFirstChunkGe(_hdrs, _nChunks, loT), _minChunk, _maxChunk);
            int cHi = _maxChunk;
            if (hiT < ReadChunkHdr(_hdrs, _maxChunk).FirstTx)
            {
                int lc = FindLastChunkLe(_hdrs, _nChunks, hiT);
                cHi = lc < 0 ? _minChunk : Math.Clamp(lc, _minChunk, _maxChunk);
            }
            if (cHi < cLo + 4) return false;
            long pStart = ChunkPayStart(_hdrs, cLo);
            long pEnd = ReadChunkHdr(_hdrs, cHi).EndOff;
            long spanBytes = pEnd - pStart;
            if (spanBytes < 16384 || spanBytes > (8L << 20)) return false;
            if (estProbes < 16 && spanBytes > (long)estProbes * 16384L) return false;
            long probe = _desc ? pStart : Math.Max(pStart, pEnd - 4096);
            if (IsPageResident(_payloads + probe, pEnd - probe)) return true;
            long hLen = (long)(cHi - cLo + 1) * 16L;
            if (hLen >= 8192) AdvisePtr(_hdrs + (long)cLo * 16L, hLen, MadvWillNeed);
            if (_desc && spanBytes > 262144)
            {
                for (long e = pEnd; e > pStart;)
                {
                    long st = Math.Max(pStart, e - 262144);
                    AdvisePtr(_payloads + st, e - st, MadvWillNeed);
                    e = st;
                }
            }
            else AdvisePtr(_payloads + pStart, spanBytes, MadvWillNeed);
            return false;
        }
    }

    private sealed class OrCursor : ISeekCursor
    {
        private readonly ISeekCursor? _single;
        private readonly ISeekCursor[]? _iters;
        private readonly bool _desc;
        private ulong _cur;
        private bool _hasCur;

        public OrCursor(List<ISeekCursor> list, bool desc)
        {
            _desc = desc;
            if (list.Count == 1)
            {
                _single = list[0];
                _hasCur = _single.TryCurr(out _cur);
            }
            else
            {
                _iters = list.ToArray();
                _hasCur = PickBest(out _cur);
            }
        }

        private bool PickBest(out ulong best)
        {
            best = 0;
            bool ok = false;
            foreach (ISeekCursor it in _iters!)
            {
                if (it.TryCurr(out ulong v))
                {
                    if (!ok || (_desc ? v > best : v < best)) { best = v; ok = true; }
                }
            }
            return ok;
        }

        public bool TryCurr(out ulong v)
        {
            if (_single is not null) return _single.TryCurr(out v);
            v = _cur;
            return _hasCur;
        }

        public bool TryAdvance(out ulong v)
        {
            if (_single is not null) return _single.TryAdvance(out v);
            if (!_hasCur) { v = 0; return false; }
            ulong prev = _cur;
            foreach (ISeekCursor it in _iters!)
            {
                if (it.TryCurr(out ulong iv) && iv == prev) it.TryAdvance(out _);
            }
            _hasCur = PickBest(out _cur);
            v = _cur;
            return _hasCur;
        }

        public bool TrySeek(ulong target, out ulong v)
        {
            if (_single is not null) return _single.TrySeek(target, out v);
            if (!_hasCur) { v = 0; return false; }
            if ((!_desc && _cur >= target) || (_desc && _cur <= target)) { v = _cur; return true; }
            ulong best = 0;
            bool ok = false;
            foreach (ISeekCursor it in _iters!)
            {
                if (it.TrySeek(target, out ulong iv))
                {
                    if (!ok || (_desc ? iv > best : iv < best)) { best = iv; ok = true; }
                }
            }
            _cur = best; _hasCur = ok; v = best;
            return ok;
        }

        public bool TryBatchSpan(out uint loT, out uint hiT, out int cnt, out int cid)
        {
            if (_single is not null) return _single.TryBatchSpan(out loT, out hiT, out cnt, out cid);
            loT = hiT = 0; cnt = 0; cid = -1; return false;
        }

        public bool PrefetchSpan(uint loT, uint hiT, int estProbes)
        {
            if (_single is not null) return _single.PrefetchSpan(loT, hiT, estProbes);
            bool hot = true;
            foreach (ISeekCursor it in _iters!) if (!it.PrefetchSpan(loT, hiT, estProbes)) hot = false;
            return hot;
        }
    }

    private sealed class AndCursor
    {
        private readonly OrCursor[] _clauses;
        private int _lastPrefetchChunk = -1;
        private bool _prefetchHot;
        private bool _done;

        public AndCursor(List<OrCursor> list, bool enablePrefetch)
        {
            _clauses = list.ToArray();
            _done = _clauses.Length == 0;
            _prefetchHot = !enablePrefetch || _clauses.Length < 2;
            MaybePrefetch();
        }

        private void MaybePrefetch()
        {
            if (_prefetchHot || _clauses.Length < 2) return;
            if (!_clauses[0].TryBatchSpan(out uint loT, out uint hiT, out int cnt, out int cid) || cid == _lastPrefetchChunk) return;
            _lastPrefetchChunk = cid;
            bool allHot = true;
            for (int i = 1; i < _clauses.Length; i++) if (!_clauses[i].PrefetchSpan(loT, hiT, cnt)) allHot = false;
            if (allHot) _prefetchHot = true;
        }

        public bool TryNext(out ulong res)
        {
            if (_done || _clauses.Length == 0) { res = 0; return false; }
            if (_clauses.Length == 1)
            {
                if (!_clauses[0].TryCurr(out ulong v)) { _done = true; res = 0; return false; }
                if (!_clauses[0].TryAdvance(out _)) _done = true;
                res = v;
                return true;
            }
            MaybePrefetch();
            if (!_clauses[0].TryCurr(out ulong target)) { _done = true; res = 0; return false; }
            int k = _clauses.Length;
            int i = 1, matched = 1;
            while (true)
            {
                if (!_clauses[i].TrySeek(target, out ulong v)) { _done = true; res = 0; return false; }
                if (v == target)
                {
                    matched++;
                    if (matched == k)
                    {
                        if (!_clauses[0].TryAdvance(out _)) _done = true;
                        res = target;
                        return true;
                    }
                }
                else
                {
                    target = v;
                    matched = 1;
                    if (i == 0) MaybePrefetch();
                }
                i++;
                if (i == k) i = 0;
            }
        }
    }

    // --- Public Value Types ---

    public readonly record struct BlockRef(ulong Number, byte[] Hash, byte[] ParentHash, byte[] Miner, ulong Timestamp);
    public readonly record struct Posting(ulong H42, uint TxIdx);
    public readonly record struct BlockTx(ulong BlockNum, uint TxIndex);

    public sealed class BlockEvent
    {
        public ulong BlockNum { get; }
        public byte[] BlockHash { get; }
        public byte[] ParentHash { get; }
        public byte[] Miner { get; }
        public ulong Timestamp { get; }
        public bool Traced { get; }
        public uint TxCount { get; }
        public List<Posting> Postings { get; }

        public BlockEvent(ulong blockNum, byte[] blockHash, byte[] parentHash, bool traced, uint txCount, List<Posting> postings)
            : this(blockNum, blockHash, parentHash, new byte[20], 0, traced, txCount, postings) { }

        public BlockEvent(ulong blockNum, byte[] blockHash, byte[] parentHash, byte[] miner, ulong timestamp, bool traced, uint txCount, List<Posting> postings)
        {
            BlockNum = blockNum;
            BlockHash = blockHash;
            ParentHash = parentHash;
            Miner = miner is { Length: 20 } ? miner : new byte[20];
            Timestamp = timestamp;
            Traced = traced;
            TxCount = txCount;
            Postings = postings;
        }
    }

    private sealed class TipBlock(BlockRef bref, uint txCount, bool hasTraces, ulong[] postings)
    {
        public readonly BlockRef Ref = bref;
        public readonly uint TxCount = txCount;
        public readonly bool HasTraces = hasTraces;
        public readonly ulong[] Postings = postings;

        public static TipBlock FromEvent(BlockEvent ev)
        {
            if (ev.TxCount > MaxBlockTxs) throw new IOException($"block {ev.BlockNum} txCount {ev.TxCount} exceeds 22-bit limit");
            int n = ev.Postings.Count;
            ulong[] raw = new ulong[n];
            for (int i = 0; i < n; i++)
            {
                Posting p = ev.Postings[i];
                if (p.TxIdx >= ev.TxCount) throw new IOException("posting txIdx >= txCount");
                raw[i] = ((ulong)p.TxIdx << 42) | (p.H42 & H42Mask);
            }
            Array.Sort(raw);
            int u = 0;
            for (int i = 0; i < n; i++) if (i == 0 || raw[i] != raw[i - 1]) raw[u++] = raw[i];
            ulong[] dedup = u == n ? raw : raw[..u];
            byte[] bh = new byte[32]; ev.BlockHash.AsSpan(0, 32).CopyTo(bh);
            byte[] ph = new byte[32]; ev.ParentHash.AsSpan(0, 32).CopyTo(ph);
            byte[] mn = new byte[20]; ev.Miner.AsSpan(0, 20).CopyTo(mn);
            return new TipBlock(new BlockRef(ev.BlockNum, bh, ph, mn, ev.Timestamp), ev.TxCount, ev.Traced, dedup);
        }
    }

    // --- Immutable HIST0003 HistorySegment ---

    private sealed class HistorySegment : IDisposable
    {
        public readonly ulong Id;
        public readonly string DirPath, ArenaPath, FusePath;
        public readonly string? BlkPath;
        public readonly ulong LoBlock, HiBlock;
        public readonly uint Flags;
        public readonly byte[] HiHash;
        public readonly uint TotalTxs;
        public readonly bool AllTracedFlag;
        public readonly MappedView DirView, ArenaView;
        public readonly MappedView? BlkView;
        public readonly ShardedFuse8 Fuse;
        public readonly uint[] TxCum;
        public readonly uint[] Buckets;
        public readonly long TracedBitsOff, SlotsOff;
        public readonly ulong FuseSize;

        private HistorySegment(
            ulong id, string dirPath, string arenaPath, string fusePath, string? blkPath,
            ulong loBlock, ulong hiBlock, uint flags, byte[] hiHash, uint totalTxs, bool allTracedFlag,
            MappedView dirView, MappedView arenaView, MappedView? blkView, ShardedFuse8 fuse,
            uint[] txCum, uint[] buckets, long tracedBitsOff, long slotsOff, ulong fuseSize)
        {
            Id = id; DirPath = dirPath; ArenaPath = arenaPath; FusePath = fusePath; BlkPath = blkPath;
            LoBlock = loBlock; HiBlock = hiBlock; Flags = flags; HiHash = hiHash; TotalTxs = totalTxs; AllTracedFlag = allTracedFlag;
            DirView = dirView; ArenaView = arenaView; BlkView = blkView; Fuse = fuse;
            TxCum = txCum; Buckets = buckets; TracedBitsOff = tracedBitsOff; SlotsOff = slotsOff; FuseSize = fuseSize;
        }

        public static HistorySegment Open(string dir, ulong id, bool requireBlk, bool verifyCrc)
        {
            string name = SegName(id);
            string dirPath = Path.Combine(dir, name + ".dir");
            string arenaPath = Path.Combine(dir, name + ".arena");
            string fusePath = Path.Combine(dir, name + ".fuse");
            string blkCandidate = Path.Combine(dir, name + ".blk");
            if (verifyCrc)
            {
                VerifyFileCrc(dirPath, name + ".dir");
                VerifyFileCrc(arenaPath, name + ".arena");
            }
            MappedView dirView = MappedView.OpenReadOnly(dirPath, MadvRandom);
            MappedView? arenaView = null;
            MappedView? blkView = null;
            try
            {
                if (dirView.Length < HistHdrLen + 8) throw new IOException($"{name}.dir: truncated");
                for (int i = 0; i < 8; i++) if (dirView.Ptr[i] != HistMagic[i]) throw new IOException($"{name}.dir: bad HIST0003 magic");
                for (int i = 0; i < 4; i++) if (dirView.Ptr[dirView.Length - 4 + i] != FooterMagic[i]) throw new IOException($"{name}.dir: missing HEND");
                ulong loBlock = dirView.ReadU64(8);
                ulong hiBlock = dirView.ReadU64(16);
                if (hiBlock < loBlock) throw new IOException($"{name}.dir: bad block range");
                uint totalTxs = dirView.ReadU32(24);
                uint flags = dirView.ReadU32(28);
                if ((flags & ~HistKnownFlags) != 0) throw new IOException($"{name}.dir: unknown flags 0x{flags:x}");
                ulong totalKeys = dirView.ReadU64(32);
                ulong txCumOffU = dirView.ReadU64(40);
                ulong bucketsOffU = dirView.ReadU64(48);
                ulong slotsOffU = dirView.ReadU64(56);
                byte[] hiHash = new byte[32];
                dirView.CopyTo(64, hiHash);
                ulong tracedBitsOffU = dirView.ReadU64(96);
                ulong tracedBitsLenU = dirView.ReadU64(104);

                long bodyEnd = dirView.Length - 8;
                ulong bodyEndU = (ulong)bodyEnd;
                ulong blockSpan = hiBlock - loBlock;
                ulong maxBlockSpan = (ulong)Math.Min(bodyEnd / 4, int.MaxValue - 8);
                if (totalKeys > uint.MaxValue || blockSpan >= maxBlockSpan)
                    throw new IOException($"{name}.dir: bounds overflow");
                int nBlks = (int)(blockSpan + 1);
                ulong txCumBytes = (ulong)(nBlks + 1) * 4UL;
                ulong minTracedBytes = (ulong)((nBlks + 7) / 8);
                ulong bucketsBytes = (ulong)(NumBuckets + 1) * 8UL;
                ulong slotsBytes = totalKeys * 8UL;
                if (txCumOffU < (ulong)HistHdrLen || txCumOffU > bodyEndU || txCumBytes > bodyEndU - txCumOffU ||
                    tracedBitsOffU < (ulong)HistHdrLen || tracedBitsOffU > bodyEndU || tracedBitsLenU < minTracedBytes || tracedBitsLenU > bodyEndU - tracedBitsOffU ||
                    bucketsOffU < (ulong)HistHdrLen || bucketsOffU > bodyEndU || bucketsBytes > bodyEndU - bucketsOffU ||
                    slotsOffU < (ulong)HistHdrLen || slotsOffU > bodyEndU || slotsBytes > bodyEndU - slotsOffU)
                    throw new IOException($"{name}.dir: truncated section bounds");

                long txCumOff = (long)txCumOffU;
                long bucketsOff = (long)bucketsOffU;
                long slotsOff = (long)slotsOffU;
                long tracedBitsOff = (long)tracedBitsOffU;
                long tracedBitsLen = (long)tracedBitsLenU;

                arenaView = MappedView.OpenReadOnly(arenaPath, MadvRandom);
                if (arenaView.Length < 8) throw new IOException($"{name}.arena: truncated");
                for (int i = 0; i < 4; i++) if (arenaView.Ptr[arenaView.Length - 4 + i] != FooterMagic[i]) throw new IOException($"{name}.arena: missing HEND");

                byte[] fuseRaw = File.ReadAllBytes(fusePath);
                VerifyFooterCrc(fuseRaw, name + ".fuse");
                ShardedFuse8 fuse = ShardedFuse8.Parse(fuseRaw.AsSpan(0, fuseRaw.Length - 8));

                string? blkPath = null;
                if (File.Exists(blkCandidate))
                {
                    if (verifyCrc) VerifyFileCrc(blkCandidate, name + ".blk");
                    blkView = MappedView.OpenReadOnly(blkCandidate, MadvRandom);
                    if (blkView.Length < BlkHdrLen + (long)nBlks * BrefRecLen + 8) throw new IOException($"{name}.blk: truncated");
                    for (int i = 0; i < 8; i++) if (blkView.Ptr[i] != BlkMagic[i]) throw new IOException($"{name}.blk: bad MIPB0001 magic");
                    for (int i = 0; i < 4; i++) if (blkView.Ptr[blkView.Length - 4 + i] != FooterMagic[i]) throw new IOException($"{name}.blk: missing HEND");
                    if (blkView.ReadU64(8) != loBlock || blkView.ReadU64(16) != hiBlock) throw new IOException($"{name}.blk: bounds mismatch");
                    blkPath = blkCandidate;
                }
                else if (requireBlk || (flags & HistFlagHasBlk) != 0) throw new FileNotFoundException($"{name}.blk missing");

                bool allTraced = true;
                for (int i = 0; i < nBlks; i++)
                {
                    if ((dirView.Ptr[tracedBitsOff + (i >> 3)] & (1 << (i & 7))) == 0) { allTraced = false; break; }
                }
                uint[] txCum = new uint[nBlks + 1];
                uint prevTx = 0;
                for (int i = 0; i <= nBlks; i++)
                {
                    uint v = dirView.ReadU32(txCumOff + (long)i * 4);
                    if ((i == 0 && v != 0) || (i > 0 && v < prevTx)) throw new IOException($"{name}.dir: non-monotonic tx_cum");
                    prevTx = v;
                    txCum[i] = v;
                }
                if (prevTx != totalTxs) throw new IOException($"{name}.dir: tx_cum tail mismatch");

                uint[] buckets = new uint[NumBuckets + 1];
                ulong prevB = 0;
                for (int i = 0; i <= NumBuckets; i++)
                {
                    ulong v = dirView.ReadU64(bucketsOff + (long)i * 8);
                    if ((i == 0 && v != 0) || v > totalKeys || (i > 0 && v < prevB)) throw new IOException($"{name}.dir: corrupt buckets");
                    prevB = v;
                    buckets[i] = (uint)v;
                }
                if (prevB != totalKeys) throw new IOException($"{name}.dir: buckets tail mismatch");

                return new HistorySegment(id, dirPath, arenaPath, fusePath, blkPath, loBlock, hiBlock, flags, hiHash, totalTxs, allTraced,
                    dirView, arenaView, blkView, fuse, txCum, buckets, tracedBitsOff, slotsOff, (ulong)fuseRaw.Length);
            }
            catch
            {
                blkView?.Dispose();
                arenaView?.Dispose();
                dirView.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            BlkView?.Dispose();
            ArenaView.Dispose();
            DirView.Dispose();
        }

        public int NumBlocks => (int)(HiBlock - LoBlock) + 1;
        public ulong TotalBytes => (ulong)DirView.Length + (ulong)ArenaView.Length + FuseSize + (ulong)(BlkView?.Length ?? 0);

        public void VerifyIntegrity()
        {
            VerifyFileCrc(DirPath, DirPath);
            VerifyFileCrc(ArenaPath, ArenaPath);
            VerifyFooterCrc(File.ReadAllBytes(FusePath), FusePath);
            if (BlkPath is not null) VerifyFileCrc(BlkPath, BlkPath);
        }

        public bool IsBlockTraced(ulong blk)
        {
            if (blk < LoBlock || blk > HiBlock) return false;
            if (AllTracedFlag) return true;
            int i = (int)(blk - LoBlock);
            return (DirView.Ptr[TracedBitsOff + (i >> 3)] & (1 << (i & 7))) != 0;
        }

        public bool AllTracedIn(ulong lo, ulong hi)
        {
            ulong a = Math.Max(lo, LoBlock);
            ulong b = Math.Min(hi, HiBlock);
            if (a > b || AllTracedFlag) return true;
            byte* bits = DirView.Ptr + TracedBitsOff;
            int i = (int)(a - LoBlock);
            int end = (int)(b - LoBlock) + 1;
            while (i < end && (i & 7) != 0)
            {
                if ((bits[i >> 3] & (1 << (i & 7))) == 0) return false;
                i++;
            }
            if (i >= end) return true;
            int byteI = i >> 3;
            int fullBytes = end >> 3;
            while (byteI + 8 <= fullBytes)
            {
                if (Unsafe.ReadUnaligned<ulong>(bits + byteI) != ulong.MaxValue) return false;
                byteI += 8;
            }
            while (byteI < fullBytes) { if (bits[byteI++] != 0xff) return false; }
            for (i = byteI << 3; i < end; i++) if ((bits[i >> 3] & (1 << (i & 7))) == 0) return false;
            return true;
        }

        public BlockRef? BlockRefAt(ulong blk)
        {
            if (blk < LoBlock || blk > HiBlock || BlkView is null) return null;
            long off = BlkHdrLen + (long)(blk - LoBlock) * BrefRecLen;
            byte[] h = new byte[32]; BlkView.CopyTo(off, h);
            byte[] ph = new byte[32]; BlkView.CopyTo(off + 32, ph);
            byte[] m = new byte[20]; BlkView.CopyTo(off + 64, m);
            return new BlockRef(blk, h, ph, m, BlkView.ReadU64(off + 84));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ulong ReadSlot(int idx) => DirView.ReadU64(SlotsOff + (long)idx * 8L);

        public HistSlice LookupHash(ulong h42)
        {
            ulong h = h42 & H42Mask;
            if (!Fuse.MayContainHash(h)) return default;
            int b = BucketOf(h);
            ulong wantSuf = h >> 18;
            int l = (int)Buckets[b], r = (int)Buckets[b + 1];
            while (l < r)
            {
                int m = l + ((r - l) >> 1);
                ulong sl = ReadSlot(m);
                ulong suf = sl >> 40;
                if (suf < wantSuf) l = m + 1;
                else if (suf > wantSuf) r = m;
                else return HistSlice.DecodeVal40(ArenaView.Ptr, ArenaView.Length, sl & Val40Mask);
            }
            return default;
        }

        public bool LocalTxToBlock(uint localTx, out ulong blockNum, out uint txIdx)
        {
            int n = NumBlocks;
            int l = 0, r = n;
            while (l < r)
            {
                int m = l + ((r - l) >> 1);
                if (TxCum[m + 1] <= localTx) l = m + 1;
                else r = m;
            }
            if (l >= n) { blockNum = 0; txIdx = 0; return false; }
            blockNum = LoBlock + (ulong)l;
            txIdx = localTx - TxCum[l];
            return true;
        }

        internal sealed class BlockBatchState(List<BlockTx> outList, int maxBlocks)
        {
            public readonly List<BlockTx> Out = outList;
            public readonly int MaxBlocks = maxBlocks;
            public int SeenBlocks;
            public bool HasLast;
            public ulong LastBlock;
            public bool Stopped;

            public bool Push(BlockTx bt)
            {
                if (HasLast)
                {
                    if (bt.BlockNum != LastBlock)
                    {
                        if (MaxBlocks > 0 && SeenBlocks >= MaxBlocks)
                        {
                            Stopped = true;
                            return false;
                        }
                        LastBlock = bt.BlockNum;
                        SeenBlocks++;
                    }
                }
                else
                {
                    HasLast = true;
                    LastBlock = bt.BlockNum;
                    SeenBlocks = 1;
                }
                Out.Add(bt);
                return true;
            }
        }

        public void QueryClauseTxs(List<ulong[]> clauses, ulong loBlk, ulong hiBlk, bool desc, List<BlockTx> outList) =>
            QueryClauseTxsBatch(clauses, loBlk, hiBlk, desc, new BlockBatchState(outList, 0));

        internal void QueryClauseTxsBatch(List<ulong[]> clauses, ulong loBlk, ulong hiBlk, bool desc, BlockBatchState batch)
        {
            ulong aBlk = Math.Max(loBlk, LoBlock);
            ulong bBlk = Math.Min(hiBlk, HiBlock);
            if (aBlk > bBlk || clauses.Count == 0 || batch.Stopped) return;
            uint loTx = TxCum[aBlk - LoBlock];
            uint hiExcl = TxCum[bBlk - LoBlock + 1];
            if (hiExcl <= loTx) return;
            uint hiTx = hiExcl - 1;

            List<List<HistSlice>> raw = [with(clauses.Count)];
            foreach (ulong[] cl in clauses)
            {
                List<HistSlice> scl = [with(cl.Length)];
                foreach (ulong h in cl)
                {
                    HistSlice sl = LookupHash(h);
                    if (!sl.IsEmpty) scl.Add(sl);
                }
                if (scl.Count == 0) return;
                raw.Add(scl);
            }

            int nBlks = NumBlocks;
            int curBlk = -1;
            uint blkLo = 0, blkHi = 0;
            uint[] txCum = TxCum;
            ulong loBlock = LoBlock;
            bool EmitTx(uint tx)
            {
                if (curBlk >= 0)
                {
                    if (tx >= blkLo && tx < blkHi)
                    {
                        return batch.Push(new BlockTx(loBlock + (ulong)curBlk, tx - blkLo));
                    }
                    if (!desc)
                    {
                        int nxt = curBlk + 1;
                        if (nxt < nBlks && tx >= blkHi && tx < txCum[nxt + 1])
                        {
                            curBlk = nxt;
                            blkLo = blkHi;
                            blkHi = txCum[nxt + 1];
                            return batch.Push(new BlockTx(loBlock + (ulong)nxt, tx - blkLo));
                        }
                    }
                    else if (curBlk > 0)
                    {
                        int prv = curBlk - 1;
                        if (tx < blkLo && tx >= txCum[prv])
                        {
                            curBlk = prv;
                            blkHi = blkLo;
                            blkLo = txCum[prv];
                            return batch.Push(new BlockTx(loBlock + (ulong)prv, tx - blkLo));
                        }
                    }
                }
                int l = 0, r = nBlks;
                if (curBlk >= 0)
                {
                    if (!desc && tx >= blkHi) l = curBlk + 1;
                    else if (desc && tx < blkLo) r = curBlk;
                }
                while (l < r)
                {
                    int mid = l + ((r - l) >> 1);
                    if (txCum[mid + 1] <= tx) l = mid + 1;
                    else r = mid;
                }
                if (l < nBlks)
                {
                    curBlk = l;
                    blkLo = txCum[l];
                    blkHi = txCum[l + 1];
                    return batch.Push(new BlockTx(loBlock + (ulong)l, tx - blkLo));
                }
                return true;
            }

            if (raw.Count == 1 && raw[0].Count == 1)
            {
                HistIter direct = new(raw[0][0], loTx, hiTx, desc);
                if (direct.TryCurr(out ulong tx))
                {
                    do { if (!EmitTx((uint)tx)) return; } while (direct.TryAdvance(out tx));
                }
                return;
            }

            AndCursor cursor;
            if (raw.Count == 1)
            {
                List<ISeekCursor> its = [with(raw[0].Count)];
                foreach (HistSlice sl in raw[0])
                {
                    HistIter it = new(sl, loTx, hiTx, desc);
                    if (it.TryCurr(out _)) its.Add(it);
                }
                if (its.Count == 0) return;
                cursor = new AndCursor([new OrCursor(its, desc)], false);
            }
            else
            {
                uint lo = loTx, hi = hiTx;
                List<List<HistSlice>> nonempty = [with(raw.Count)];
                foreach (List<HistSlice> cl in raw)
                {
                    uint clLo = uint.MaxValue, clHi = 0;
                    List<HistSlice> kept = [with(cl.Count)];
                    foreach (HistSlice sl in cl)
                    {
                        if (sl.TryBounds(out uint a, out uint b) && b >= lo && a <= hi)
                        {
                            if (a < clLo) clLo = a;
                            if (b > clHi) clHi = b;
                            kept.Add(sl);
                        }
                    }
                    if (kept.Count == 0) return;
                    if (clLo > lo) lo = clLo;
                    if (clHi < hi) hi = clHi;
                    if (lo > hi) return;
                    nonempty.Add(kept);
                }
                List<(ulong est, List<HistSlice> sls)> scored = [with(nonempty.Count)];
                foreach (List<HistSlice> cl in nonempty)
                {
                    ulong est = 0;
                    List<HistSlice> kept = [with(cl.Count)];
                    foreach (HistSlice sl in cl)
                    {
                        if (sl.TryBounds(out uint a, out uint b) && b >= lo && a <= hi)
                        {
                            est += sl.EstCountInRange(lo, hi);
                            kept.Add(sl);
                        }
                    }
                    if (kept.Count == 0 || est == 0) return;
                    scored.Add((est, kept));
                }
                scored.Sort((x, y) => x.est.CompareTo(y.est));
                List<OrCursor> ors = [with(scored.Count)];
                foreach ((_, List<HistSlice> sls) in scored)
                {
                    List<ISeekCursor> its = [with(sls.Count)];
                    foreach (HistSlice sl in sls)
                    {
                        HistIter it = new(sl, lo, hi, desc);
                        if (it.TryCurr(out _)) its.Add(it);
                    }
                    if (its.Count == 0) return;
                    ors.Add(new OrCursor(its, desc));
                }
                cursor = new AndCursor(ors, true);
            }

            while (cursor.TryNext(out ulong tx))
            {
                if (!EmitTx((uint)tx)) return;
            }
        }

        public static void RemoveFiles(string dir, ulong id)
        {
            string name = SegName(id);
            foreach (string ext in (ReadOnlySpan<string>)[".dir", ".arena", ".fuse", ".blk", ".dir.tmp", ".arena.tmp", ".fuse.tmp", ".blk.tmp"])
            {
                TryDeleteFile(Path.Combine(dir, name + ext));
            }
        }
    }

    // --- Shared SegWriters for Build & Zero-Decompression Streaming Merge ---

    private sealed class SegWriters
    {
        public readonly string Dir;
        public readonly ulong Id;
        public readonly CrcWriter Aw;
        public readonly DirWriter Dw;
        public readonly CrcWriter Fw;
        public readonly CrcWriter? Bw;
        public readonly ulong[] Buckets = new ulong[NumBuckets + 1];
        public ulong ArenaOff;
        public readonly List<uint> TmpVals = [with(256)];
        public readonly ByteBuf TmpHdrs = new(1024);
        public readonly ByteBuf TmpPay = new(4096);

        public SegWriters(string dir, ulong id, ulong lo, ulong hi, int txCumLen, int tracedBitsLen, bool writeBlk)
        {
            Directory.CreateDirectory(dir);
            Dir = dir; Id = id;
            string name = SegName(id);
            CrcWriter? aw = null; DirWriter? dw = null; CrcWriter? fw = null; CrcWriter? bw = null;
            try
            {
                aw = new CrcWriter(Path.Combine(dir, name + ".arena.tmp"), 1 << 20);
                dw = new DirWriter(Path.Combine(dir, name + ".dir.tmp"), txCumLen, tracedBitsLen);
                fw = new CrcWriter(Path.Combine(dir, name + ".fuse.tmp"), 256 * 1024);
                Span<byte> fhdr = stackalloc byte[16];
                FuseMagic.CopyTo(fhdr[..8]);
                BinaryPrimitives.WriteUInt32LittleEndian(fhdr.Slice(8, 4), NumShards);
                fw.Write(fhdr);
                if (writeBlk)
                {
                    bw = new CrcWriter(Path.Combine(dir, name + ".blk.tmp"), 256 * 1024);
                    Span<byte> bhdr = stackalloc byte[BlkHdrLen];
                    BlkMagic.CopyTo(bhdr[..8]);
                    BinaryPrimitives.WriteUInt64LittleEndian(bhdr.Slice(8, 8), lo);
                    BinaryPrimitives.WriteUInt64LittleEndian(bhdr.Slice(16, 8), hi);
                    BinaryPrimitives.WriteUInt64LittleEndian(bhdr.Slice(24, 8), id);
                    bw.Write(bhdr);
                }
            }
            catch
            {
                aw?.Dispose(); dw?.Dispose(); fw?.Dispose(); bw?.Dispose();
                HistorySegment.RemoveFiles(dir, id);
                throw;
            }
            Aw = aw; Dw = dw; Fw = fw; Bw = bw;
        }

        public void Abort()
        {
            Aw.Dispose(); Dw.Dispose(); Fw.Dispose(); Bw?.Dispose();
            HistorySegment.RemoveFiles(Dir, Id);
        }

        private ulong CheckArenaOff()
        {
            if (ArenaOff > Off39Mask) throw new IOException("HIST0003: arena offset exceeds 39-bit cap");
            return ArenaOff;
        }

        private void PushArenaSlot(ulong h42, ulong off) => Dw.PushSlot(((h42 >> 18) << 40) | ArenaBit | (off & Off39Mask));

        private void WriteArenaFlat(ulong h42, uint cnt, ReadOnlySpan<byte> pay)
        {
            ulong off = CheckArenaOff();
            Aw.WriteU32(((uint)pay.Length << 16) | cnt);
            Aw.Write(pay);
            ArenaOff += 4UL + (ulong)pay.Length;
            PushArenaSlot(h42, off);
        }

        private void WriteArenaChunked(ulong h42, uint totalCount, uint lastTx, uint nChunks, ReadOnlySpan<byte> hdrs, byte* prefixPtr, long prefixLen, ReadOnlySpan<byte> tail)
        {
            ulong off = CheckArenaOff();
            Aw.WriteU32(totalCount | ChunkedBit);
            Aw.WriteU32(lastTx);
            Aw.WriteU32(nChunks);
            Aw.Write(hdrs);
            if (prefixLen > 0) Aw.WritePtr(prefixPtr, prefixLen);
            if (!tail.IsEmpty) Aw.Write(tail);
            ArenaOff += 12UL + (ulong)hdrs.Length + (ulong)prefixLen + (ulong)tail.Length;
            PushArenaSlot(h42, off);
        }

        public void WriteEntry(ulong h42, ReadOnlySpan<uint> vals)
        {
            if (vals.IsEmpty) return;
            ulong hsuf = h42 >> 18;
            if (vals.Length == 1) { Dw.PushSlot((hsuf << 40) | vals[0]); return; }
            if (vals.Length == 2)
            {
                uint d = vals[1] - vals[0];
                if (d > 0 && d <= 127) { Dw.PushSlot((hsuf << 40) | ((ulong)d << 32) | vals[0]); return; }
            }
            if (vals.Length <= SubblockLen)
            {
                TmpPay.Clear();
                TmpPay.PutVarint(vals[0]);
                for (int j = 1; j < vals.Length; j++) TmpPay.PutVarint(vals[j] - vals[j - 1]);
                WriteArenaFlat(h42, (uint)vals.Length, TmpPay.A.AsSpan(0, TmpPay.Len));
                return;
            }
            TmpHdrs.Clear();
            TmpPay.Clear();
            uint nChunks = 0;
            for (int pos = 0; pos < vals.Length; pos += SubblockLen)
            {
                EncodeChunkInto(vals.Slice(pos, Math.Min(SubblockLen, vals.Length - pos)), 0, TmpHdrs, TmpPay);
                nChunks++;
            }
            WriteArenaChunked(h42, (uint)vals.Length, vals[^1], nChunks, TmpHdrs.A.AsSpan(0, TmpHdrs.Len), null, 0, TmpPay.A.AsSpan(0, TmpPay.Len));
        }

        private static uint ShiftTx(uint v, uint b)
        {
            ulong s = (ulong)v + b;
            if (s > uint.MaxValue) throw new IOException("HIST0003: shifted txNum overflow");
            return (uint)s;
        }

        public void CopySliceShifted(ulong h42, HistSlice sl, uint baseTx)
        {
            ulong hsuf = h42 >> 18;
            switch (sl.Kind)
            {
                case SliceKind.Inline1:
                    Dw.PushSlot((hsuf << 40) | ShiftTx(sl.Tx0, baseTx));
                    break;
                case SliceKind.Inline2:
                    Dw.PushSlot((hsuf << 40) | ((ulong)(sl.Tx1 - sl.Tx0) << 32) | ShiftTx(sl.Tx0, baseTx));
                    break;
                case SliceKind.Flat:
                    if (baseTx == 0)
                    {
                        WriteArenaFlat(h42, sl.TotalCount, new ReadOnlySpan<byte>(sl.Payloads, (int)sl.PayLen));
                        return;
                    }
                    long p0 = 0;
                    uint first = GetVarint(sl.Payloads, ref p0, sl.PayLen);
                    TmpPay.Clear();
                    TmpPay.PutVarint(ShiftTx(first, baseTx));
                    int rest = (int)(sl.PayLen - p0);
                    if (rest > 0) TmpPay.PutPtr(sl.Payloads + p0, rest);
                    WriteArenaFlat(h42, sl.TotalCount, TmpPay.A.AsSpan(0, TmpPay.Len));
                    break;
                case SliceKind.Chunked:
                    if (baseTx == 0)
                    {
                        WriteArenaChunked(h42, sl.TotalCount, sl.LastTx, (uint)sl.NChunks, new ReadOnlySpan<byte>(sl.Hdrs, sl.NChunks * 16), sl.Payloads, sl.PayLen, []);
                        return;
                    }
                    TmpHdrs.Clear();
                    for (int ci = 0; ci < sl.NChunks; ci++)
                    {
                        ChunkHdr ch = ReadChunkHdr(sl.Hdrs, ci);
                        TmpHdrs.PutChunkHdr(ch.Count, ShiftTx(ch.FirstTx, baseTx), ShiftTx(ch.LastTx, baseTx), ch.EndOff);
                    }
                    WriteArenaChunked(h42, sl.TotalCount, ShiftTx(sl.LastTx, baseTx), (uint)sl.NChunks, TmpHdrs.A.AsSpan(0, TmpHdrs.Len), sl.Payloads, sl.PayLen, []);
                    break;
            }
        }

        public void AppendSliceZeroCopy(ulong h42, HistSlice old, ReadOnlySpan<uint> addVals)
        {
            if (addVals.IsEmpty) { CopySliceShifted(h42, old, 0); return; }
            switch (old.Kind)
            {
                case SliceKind.Empty: WriteEntry(h42, addVals); break;
                case SliceKind.Inline1:
                case SliceKind.Inline2:
                    TmpVals.Clear();
                    TmpVals.Add(old.Tx0);
                    if (old.Kind == SliceKind.Inline2) TmpVals.Add(old.Tx1);
                    foreach (uint t in addVals) TmpVals.Add(t);
                    WriteEntry(h42, CollectionsMarshal.AsSpan(TmpVals));
                    break;
                case SliceKind.Flat:
                    int tot = (int)old.TotalCount + addVals.Length;
                    if (tot <= SubblockLen)
                    {
                        (_, uint prev) = FlatFirstLast(old.TotalCount, old.Payloads, old.PayLen);
                        TmpPay.Clear();
                        TmpPay.PutPtr(old.Payloads, (int)old.PayLen);
                        foreach (uint t in addVals)
                        {
                            if (t < prev) throw new IOException("HIST0003: non-monotonic flat postings during merge");
                            TmpPay.PutVarint(t - prev);
                            prev = t;
                        }
                        WriteArenaFlat(h42, (uint)tot, TmpPay.A.AsSpan(0, TmpPay.Len));
                    }
                    else
                    {
                        uint[] arr = new uint[SubblockLen];
                        DecodeDvArray((int)old.TotalCount, old.Payloads, old.PayLen, arr);
                        TmpVals.Clear();
                        for (int i = 0; i < old.TotalCount; i++) TmpVals.Add(arr[i]);
                        foreach (uint t in addVals) TmpVals.Add(t);
                        WriteEntry(h42, CollectionsMarshal.AsSpan(TmpVals));
                    }
                    break;
                case SliceKind.Chunked:
                    if (old.NChunks == 0) throw new IOException("HIST0003: zero-chunk entry during merge");
                    int lastIdx = old.NChunks - 1;
                    ChunkHdr lastCh = ReadChunkHdr(old.Hdrs, lastIdx);
                    int fullChunks;
                    ReadOnlySpan<uint> tailSlice;
                    if ((lastCh.Count & ChunkCntMask) == SubblockLen)
                    {
                        fullChunks = old.NChunks;
                        tailSlice = addVals;
                    }
                    else
                    {
                        uint[] arr = new uint[SubblockLen];
                        long ps = ChunkPayStart(old.Hdrs, lastIdx);
                        int nDec = DecodeChunkArray(lastCh, old.Payloads + ps, (int)(lastCh.EndOff - ps), arr);
                        TmpVals.Clear();
                        for (int i = 0; i < nDec; i++) TmpVals.Add(arr[i]);
                        foreach (uint t in addVals) TmpVals.Add(t);
                        fullChunks = lastIdx;
                        tailSlice = CollectionsMarshal.AsSpan(TmpVals);
                    }
                    uint prefixPayEnd = fullChunks > 0 ? ReadChunkHdr(old.Hdrs, fullChunks - 1).EndOff : 0u;
                    TmpHdrs.Clear();
                    if (fullChunks > 0) TmpHdrs.PutPtr(old.Hdrs, fullChunks * 16);
                    TmpPay.Clear();
                    uint nNew = 0;
                    for (int pos = 0; pos < tailSlice.Length; pos += SubblockLen)
                    {
                        EncodeChunkInto(tailSlice.Slice(pos, Math.Min(SubblockLen, tailSlice.Length - pos)), prefixPayEnd, TmpHdrs, TmpPay);
                        nNew++;
                    }
                    ulong totU = (ulong)old.TotalCount + (ulong)addVals.Length;
                    if (totU > 0x7fffffffUL) throw new IOException("HIST0003: posting count overflow");
                    WriteArenaChunked(h42, (uint)totU, addVals[^1], (uint)fullChunks + nNew,
                        TmpHdrs.A.AsSpan(0, TmpHdrs.Len), old.Payloads, prefixPayEnd, TmpPay.A.AsSpan(0, TmpPay.Len));
                    break;
            }
        }

        public HistorySegment Commit(ulong loBlock, ulong hiBlock, uint flags, ReadOnlySpan<byte> hiHash, uint[] txCum, byte[] tracedBits)
        {
            Buckets[NumBuckets] = Dw.SlotCount;
            try
            {
                CheckFailPoint("seg.write");
                Aw.Finish();
                Dw.Finish(loBlock, hiBlock, flags, hiHash, txCum, tracedBits, Buckets);
                Fw.Finish();
                bool hasBlk = Bw is not null;
                Bw?.Finish();
                string name = SegName(Id);
                string[] exts = hasBlk ? [".arena", ".fuse", ".dir", ".blk"] : [".arena", ".fuse", ".dir"];
                foreach (string ext in exts)
                {
                    File.Move(Path.Combine(Dir, name + ext + ".tmp"), Path.Combine(Dir, name + ext), overwrite: true);
                }
                SyncDir(Dir);
                return HistorySegment.Open(Dir, Id, hasBlk, verifyCrc: false);
            }
            catch
            {
                Abort();
                throw;
            }
        }
    }

    private static void DecodeSliceShiftedInto(HistSlice sl, uint baseTx, List<uint> outList)
    {
        switch (sl.Kind)
        {
            case SliceKind.Inline1: outList.Add(sl.Tx0 + baseTx); break;
            case SliceKind.Inline2: outList.Add(sl.Tx0 + baseTx); outList.Add(sl.Tx1 + baseTx); break;
            case SliceKind.Flat:
                uint[] flat = new uint[SubblockLen];
                DecodeDvArray((int)sl.TotalCount, sl.Payloads, sl.PayLen, flat);
                for (int i = 0; i < sl.TotalCount; i++) outList.Add(flat[i] + baseTx);
                break;
            case SliceKind.Chunked:
                uint[] tmp = new uint[SubblockLen];
                for (int ci = 0; ci < sl.NChunks; ci++)
                {
                    ChunkHdr ch = ReadChunkHdr(sl.Hdrs, ci);
                    long ps = ChunkPayStart(sl.Hdrs, ci);
                    int cnt = DecodeChunkArray(ch, sl.Payloads + ps, (int)(ch.EndOff - ps), tmp);
                    for (int i = 0; i < cnt; i++) outList.Add(tmp[i] + baseTx);
                }
                break;
        }
    }

    private readonly struct KvPair(ulong h42, uint tx)
    {
        public readonly ulong H42 = h42;
        public readonly uint Tx = tx;
    }

    private static HistorySegment BuildSegmentFromBlocks(string dir, ulong id, List<TipBlock> blocks, int startIdx, int count, bool writeBlk) =>
        BuildSegmentFromBlocksWithFlags(dir, id, blocks, startIdx, count, writeBlk, writeBlk ? HistFlagHasBlk : 0u, count > 0 ? blocks[startIdx + count - 1].Ref.Hash : new byte[32]);

    internal static void BuildCdnSnapshotForTest(string dir, ulong id, List<BlockEvent> events, uint extraFlags)
    {
        List<TipBlock> blocks = [with(events.Count)];
        foreach (BlockEvent ev in events)
        {
            ulong[] posts = new ulong[ev.Postings.Count];
            for (int i = 0; i < ev.Postings.Count; i++)
                posts[i] = ((ulong)ev.Postings[i].TxIdx << 42) | (ev.Postings[i].H42 & H42Mask);
            Array.Sort(posts);
            BlockRef br = new(ev.BlockNum, ev.BlockHash, ev.ParentHash, ev.Miner, ev.Timestamp);
            blocks.Add(new TipBlock(br, ev.TxCount, ev.Traced, posts));
        }
        using HistorySegment _ = BuildSegmentFromBlocksWithFlags(dir, id, blocks, 0, blocks.Count, writeBlk: false, extraFlags, new byte[32]);
        File.WriteAllBytes(Path.Combine(dir, "MANIFEST"), new Manifest(id + 1, 0, [id]).Encode());
    }

    private static HistorySegment BuildSegmentFromBlocksWithFlags(string dir, ulong id, List<TipBlock> blocks, int startIdx, int count, bool writeBlk, uint extraFlags, byte[] hiHash)
    {
        if (count == 0) throw new IOException("cannot build empty segment");
        ulong lo = blocks[startIdx].Ref.Number;
        ulong hi = blocks[startIdx + count - 1].Ref.Number;
        if (hi - lo + 1 != (ulong)count) throw new IOException("non-contiguous blocks in segment build");
        uint[] txCum = new uint[count + 1];
        byte[] tracedBits = new byte[(count + 7) / 8];
        ulong totalTxs = 0;
        List<KvPair>[] shardPairs = new List<KvPair>[NumShards];
        for (int i = 0; i < NumShards; i++) shardPairs[i] = [];

        for (int i = 0; i < count; i++)
        {
            TipBlock blk = blocks[startIdx + i];
            uint txBase = (uint)totalTxs;
            totalTxs += blk.TxCount;
            if (totalTxs > uint.MaxValue) throw new IOException("segment total_txs exceeds uint32");
            txCum[i + 1] = (uint)totalTxs;
            if (blk.HasTraces) tracedBits[i >> 3] |= (byte)(1 << (i & 7));
            foreach (ulong p in blk.Postings)
            {
                ulong h42 = p & H42Mask;
                shardPairs[h42 & 0xff].Add(new KvPair(h42, txBase + (uint)(p >> 42)));
            }
        }

        uint flags = writeBlk ? (extraFlags | HistFlagHasBlk) : (extraFlags & ~HistFlagHasBlk);
        SegWriters w = new(dir, id, lo, hi, txCum.Length, tracedBits.Length, writeBlk);
        try
        {
            if (writeBlk)
            {
                byte[] rec = new byte[BrefRecLen];
                for (int i = 0; i < count; i++)
                {
                    BlockRef r = blocks[startIdx + i].Ref;
                    r.Hash.CopyTo(rec, 0);
                    r.ParentHash.CopyTo(rec, 32);
                    r.Miner.CopyTo(rec, 64);
                    BinaryPrimitives.WriteUInt64LittleEndian(rec.AsSpan(84, 8), r.Timestamp);
                    w.Bw!.Write(rec);
                }
            }
            List<KvPair>[] inBuckets = new List<KvPair>[InnerBuckets];
            for (int i = 0; i < InnerBuckets; i++) inBuckets[i] = [];
            List<ulong> shardKeys = [];
            List<uint> vals = [];

            for (int outer = 0; outer < NumShards; outer++)
            {
                List<KvPair> pairs = shardPairs[outer];
                shardPairs[outer] = null!;
                pairs.Sort((a, b) =>
                {
                    int c = a.H42.CompareTo(b.H42);
                    return c != 0 ? c : a.Tx.CompareTo(b.Tx);
                });
                shardKeys.Clear();
                ulong prevH = ulong.MaxValue;
                KvPair prevP = default;
                for (int idx = 0; idx < pairs.Count; idx++)
                {
                    KvPair p = pairs[idx];
                    if (idx > 0 && p.H42 == prevP.H42 && p.Tx == prevP.Tx) continue;
                    prevP = p;
                    if (p.H42 != prevH) { shardKeys.Add(p.H42); prevH = p.H42; }
                    inBuckets[(int)((p.H42 >> 8) & 0x3ff)].Add(p);
                }
                Fuse8Shard.Build(CollectionsMarshal.AsSpan(shardKeys), (ulong)outer + 1UL).WriteTo(w.Fw);
                for (int inner = 0; inner < InnerBuckets; inner++)
                {
                    w.Buckets[(outer << 10) | inner] = w.Dw.SlotCount;
                    List<KvPair> entries = inBuckets[inner];
                    for (int i = 0; i < entries.Count;)
                    {
                        ulong h42 = entries[i].H42;
                        vals.Clear();
                        while (i < entries.Count && entries[i].H42 == h42) vals.Add(entries[i++].Tx);
                        w.WriteEntry(h42, CollectionsMarshal.AsSpan(vals));
                    }
                    entries.Clear();
                }
            }
            return w.Commit(lo, hi, flags, hiHash, txCum, tracedBits);
        }
        catch
        {
            w.Abort();
            throw;
        }
    }

    private static HistorySegment MergeSegments(string dir, ulong id, List<HistorySegment> segs)
    {
        int k = segs.Count;
        if (k == 0) throw new IOException("cannot merge empty segment list");
        ulong lo = segs[0].LoBlock, hi = segs[k - 1].HiBlock;
        uint segFlags = segs[0].Flags;
        for (int j = 1; j < k; j++) if (segs[j].Flags != segFlags) throw new IOException("merge: mismatched capability flags");
        byte[] hiHash = segs[k - 1].HiHash;
        int nBlks = (int)(hi - lo) + 1;
        bool writeBlk = true;
        foreach (HistorySegment s in segs) if (s.BlkView is null) { writeBlk = false; break; }
        uint outFlags = writeBlk ? (segFlags | HistFlagHasBlk) : (segFlags & ~HistFlagHasBlk);

        uint[] txCum = new uint[nBlks + 1];
        byte[] tracedBits = new byte[(nBlks + 7) / 8];
        uint[] segBases = new uint[k];
        ulong txBase = 0;
        int blkOff = 0;
        ulong expectLo = lo;
        for (int j = 0; j < k; j++)
        {
            HistorySegment s = segs[j];
            if (s.LoBlock != expectLo) throw new IOException("merge: non-contiguous segment");
            segBases[j] = (uint)txBase;
            int sn = s.NumBlocks;
            for (int i = 0; i < sn; i++)
            {
                if (s.IsBlockTraced(s.LoBlock + (ulong)i)) { int gi = blkOff + i; tracedBits[gi >> 3] |= (byte)(1 << (gi & 7)); }
                ulong c = txBase + s.TxCum[i + 1];
                if (c > uint.MaxValue) throw new IOException("merge: total_txs exceeds uint32");
                txCum[blkOff + i + 1] = (uint)c;
            }
            txBase += s.TotalTxs;
            blkOff += sn;
            expectLo = s.HiBlock + 1;
        }

        foreach (HistorySegment s in segs)
        {
            VerifyViewFooterCrc(s.DirView, SegName(s.Id) + ".dir");
            VerifyViewFooterCrc(s.ArenaView, SegName(s.Id) + ".arena");
            if (writeBlk) VerifyViewFooterCrc(s.BlkView!, SegName(s.Id) + ".blk");
        }

        SegWriters w = new(dir, id, lo, hi, txCum.Length, tracedBits.Length, writeBlk);
        try
        {
            if (writeBlk)
            {
                foreach (HistorySegment s in segs) w.Bw!.WritePtr(s.BlkView!.Ptr + BlkHdrLen, (long)s.NumBlocks * BrefRecLen);
            }
            int[] curPos = new int[k];
            int[] curEnd = new int[k];
            int[] hits = new int[k];
            List<uint> tmpAdd = [with(256)];
            List<ulong> shardKeys = [with(256)];

            for (int outer = 0; outer < NumShards; outer++)
            {
                shardKeys.Clear();
                for (int inner = 0; inner < InnerBuckets; inner++)
                {
                    int b = (outer << 10) | inner;
                    w.Buckets[b] = w.Dw.SlotCount;
                    for (int j = 0; j < k; j++) { curPos[j] = (int)segs[j].Buckets[b]; curEnd[j] = (int)segs[j].Buckets[b + 1]; }
                    while (true)
                    {
                        ulong minSuf = ulong.MaxValue;
                        int nHits = 0;
                        for (int j = 0; j < k; j++)
                        {
                            if (curPos[j] < curEnd[j])
                            {
                                ulong suf = segs[j].ReadSlot(curPos[j]) >> 40;
                                if (suf < minSuf) { minSuf = suf; hits[0] = j; nHits = 1; }
                                else if (suf == minSuf) hits[nHits++] = j;
                            }
                        }
                        if (nHits == 0) break;
                        ulong h42 = H42Of(b, minSuf);
                        shardKeys.Add(h42);
                        if (nHits == 1)
                        {
                            int j = hits[0];
                            ulong val40 = segs[j].ReadSlot(curPos[j]++) & Val40Mask;
                            w.CopySliceShifted(h42, HistSlice.DecodeVal40(segs[j].ArenaView.Ptr, segs[j].ArenaView.Length, val40), segBases[j]);
                        }
                        else
                        {
                            bool hasZC = hits[0] == 0;
                            HistSlice sl0 = default;
                            int startIdx = 0;
                            if (hasZC)
                            {
                                ulong val40 = segs[0].ReadSlot(curPos[0]++) & Val40Mask;
                                sl0 = HistSlice.DecodeVal40(segs[0].ArenaView.Ptr, segs[0].ArenaView.Length, val40);
                                startIdx = 1;
                            }
                            tmpAdd.Clear();
                            for (int hiIdx = startIdx; hiIdx < nHits; hiIdx++)
                            {
                                int j = hits[hiIdx];
                                ulong val40 = segs[j].ReadSlot(curPos[j]++) & Val40Mask;
                                DecodeSliceShiftedInto(HistSlice.DecodeVal40(segs[j].ArenaView.Ptr, segs[j].ArenaView.Length, val40), segBases[j], tmpAdd);
                            }
                            if (hasZC) w.AppendSliceZeroCopy(h42, sl0, CollectionsMarshal.AsSpan(tmpAdd));
                            else w.WriteEntry(h42, CollectionsMarshal.AsSpan(tmpAdd));
                        }
                    }
                }
                Fuse8Shard.Build(CollectionsMarshal.AsSpan(shardKeys), (ulong)outer + 1UL).WriteTo(w.Fw);
            }
            return w.Commit(lo, hi, outFlags, hiHash, txCum, tracedBits);
        }
        catch
        {
            w.Abort();
            throw;
        }
    }

    // --- Append-Only LVWL0003 Live Log + Pure-RAM LiveRam ---

    private static void EncodeLiveRecord(TipBlock blk, ByteBuf outBuf)
    {
        if (blk.TxCount > MaxBlockTxs) throw new IOException("txCount out of 22-bit bounds");
        int recStart = outBuf.Len;
        outBuf.Ensure(WalBlockHdrLen + blk.Postings.Length * 8 + 4);
        outBuf.PutByte(WalTagBlock);
        outBuf.PutByte(blk.HasTraces ? WalFlagTraced : (byte)0);
        outBuf.PutU16(0);
        outBuf.PutU64(blk.Ref.Number);
        outBuf.PutU32(blk.TxCount);
        outBuf.PutU32((uint)blk.Postings.Length);
        outBuf.PutBytes(blk.Ref.Hash);
        outBuf.PutBytes(blk.Ref.ParentHash);
        outBuf.PutBytes(blk.Ref.Miner);
        outBuf.PutU64(blk.Ref.Timestamp);
        foreach (ulong p in blk.Postings) outBuf.PutU64(p);
        outBuf.PutU32(Crc32C(outBuf.A.AsSpan(recStart, outBuf.Len - recStart)));
    }

    private sealed class LiveSliceIter : ISeekCursor
    {
        private readonly List<ulong> _list;
        public int Pos, End;
        private readonly bool _desc;

        private LiveSliceIter(List<ulong> list, int pos, int end, bool desc) { _list = list; Pos = pos; End = end; _desc = desc; }

        public static LiveSliceIter? Create(List<ulong> v, ulong loKey, ulong hiKey, bool desc)
        {
            int n = v.Count;
            if (n == 0 || v[n - 1] < loKey || v[0] > hiKey) return null;
            int l = 0, r = n;
            while (l < r) { int m = l + ((r - l) >> 1); if (v[m] < loKey) l = m + 1; else r = m; }
            int pos = l; l = pos; r = n;
            while (l < r) { int m = l + ((r - l) >> 1); if (v[m] <= hiKey) l = m + 1; else r = m; }
            return pos < l ? new LiveSliceIter(v, pos, l, desc) : null;
        }

        public bool TryCurr(out ulong v)
        {
            if (Pos >= End) { v = 0; return false; }
            v = _desc ? _list[End - 1] : _list[Pos];
            return true;
        }

        public bool TryAdvance(out ulong v)
        {
            if (Pos >= End) { v = 0; return false; }
            if (_desc) End--; else Pos++;
            return TryCurr(out v);
        }

        public bool TrySeek(ulong target, out ulong v)
        {
            if (!TryCurr(out ulong c)) { v = 0; return false; }
            if (!_desc)
            {
                if (c >= target) { v = c; return true; }
                int l = Pos + 1, r = End;
                while (l < r) { int m = l + ((r - l) >> 1); if (_list[m] < target) l = m + 1; else r = m; }
                Pos = l;
            }
            else
            {
                if (c <= target) { v = c; return true; }
                int l = Pos, r = End;
                while (l < r) { int m = l + ((r - l) >> 1); if (_list[m] <= target) l = m + 1; else r = m; }
                End = l;
            }
            return TryCurr(out v);
        }
    }

    private sealed class LiveRam
    {
        public readonly List<TipBlock> Blocks = [];
        public readonly Dictionary<ulong, List<ulong>> Inv = [];
        public readonly List<ulong> Untraced = [];

        public bool IsEmpty => Blocks.Count == 0;
        public int Count => Blocks.Count;
        public ulong LoBlock => Blocks[0].Ref.Number;
        public ulong HiBlock => Blocks[^1].Ref.Number;

        public TipBlock? GetBlock(ulong num)
        {
            if (Blocks.Count == 0 || num < LoBlock) return null;
            int idx = (int)(num - LoBlock);
            return idx < Blocks.Count ? Blocks[idx] : null;
        }

        public void PushRam(TipBlock blk)
        {
            ulong bnum = blk.Ref.Number;
            foreach (ulong p in blk.Postings)
            {
                ulong txIdx = p >> 42;
                ulong h42 = p & H42Mask;
                ulong entry = (bnum << TxIdxBits) | (txIdx & TxIdxMask);
                if (!Inv.TryGetValue(h42, out List<ulong>? v)) { v = []; Inv[h42] = v; }
                if (v.Count == 0 || v[^1] != entry) v.Add(entry);
            }
            if (!blk.HasTraces) Untraced.Add(bnum);
            Blocks.Add(blk);
        }

        public bool AllTracedIn(ulong lo, ulong hi)
        {
            if (Untraced.Count == 0 || lo > hi) return true;
            int l = 0, r = Untraced.Count;
            while (l < r) { int m = l + ((r - l) >> 1); if (Untraced[m] < lo) l = m + 1; else r = m; }
            return l >= Untraced.Count || Untraced[l] > hi;
        }

        public void RollbackRam(ulong keepBlock)
        {
            while (Blocks.Count > 0 && Blocks[^1].Ref.Number > keepBlock)
            {
                TipBlock back = Blocks[^1];
                Blocks.RemoveAt(Blocks.Count - 1);
                if (!back.HasTraces && Untraced.Count > 0 && Untraced[^1] == back.Ref.Number) Untraced.RemoveAt(Untraced.Count - 1);
                ulong bnum = back.Ref.Number;
                foreach (ulong p in back.Postings)
                {
                    ulong h42 = p & H42Mask;
                    if (!Inv.TryGetValue(h42, out List<ulong>? v)) continue;
                    while (v.Count > 0 && (v[^1] >> TxIdxBits) >= bnum) v.RemoveAt(v.Count - 1);
                    if (v.Count == 0) Inv.Remove(h42);
                }
            }
        }

        public void PopFrontN(int n)
        {
            if (n >= Blocks.Count) { Clear(); return; }
            ulong cutBlk = Blocks[n].Ref.Number;
            for (int i = 0; i < n; i++)
            {
                foreach (ulong p in Blocks[i].Postings)
                {
                    ulong h42 = p & H42Mask;
                    if (!Inv.TryGetValue(h42, out List<ulong>? v)) continue;
                    int l = 0, r = v.Count;
                    while (l < r) { int m = l + ((r - l) >> 1); if ((v[m] >> TxIdxBits) < cutBlk) l = m + 1; else r = m; }
                    if (l >= v.Count) Inv.Remove(h42);
                    else if (l > 0) v.RemoveRange(0, l);
                }
            }
            Blocks.RemoveRange(0, n);
            int ul = 0, ur = Untraced.Count;
            while (ul < ur) { int m = ul + ((ur - ul) >> 1); if (Untraced[m] < cutBlk) ul = m + 1; else ur = m; }
            if (ul > 0) Untraced.RemoveRange(0, ul);
        }

        public void Clear() { Blocks.Clear(); Inv.Clear(); Untraced.Clear(); }

        public void QueryClauseTxsBatch(List<ulong[]> clauses, ulong loBlk, ulong hiBlk, bool desc, HistorySegment.BlockBatchState batch)
        {
            if (clauses.Count == 0 || loBlk > hiBlk || Inv.Count == 0 || batch.Stopped) return;
            ulong loKey = loBlk << TxIdxBits;
            ulong hiKey = (hiBlk << TxIdxBits) | TxIdxMask;
            List<(int est, OrCursor oc)> scored = [with(clauses.Count)];
            foreach (ulong[] cl in clauses)
            {
                List<ISeekCursor> its = [with(cl.Length)];
                int est = 0;
                foreach (ulong h in cl)
                {
                    if (Inv.TryGetValue(h & H42Mask, out List<ulong>? v))
                    {
                        LiveSliceIter? it = LiveSliceIter.Create(v, loKey, hiKey, desc);
                        if (it is not null) { est += it.End - it.Pos; its.Add(it); }
                    }
                }
                if (its.Count == 0) return;
                scored.Add((est, new OrCursor(its, desc)));
            }
            if (scored.Count > 1) scored.Sort((a, b) => a.est.CompareTo(b.est));
            List<OrCursor> ors = [with(scored.Count)];
            foreach ((_, OrCursor oc) in scored) ors.Add(oc);
            AndCursor cur = new(ors, false);
            while (cur.TryNext(out ulong v))
            {
                if (!batch.Push(new BlockTx(v >> TxIdxBits, (uint)(v & TxIdxMask)))) return;
            }
        }
    }

    private static byte[] ReadLiveLog(string path)
    {
        using FileStream reader = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] bytes = new byte[checked((int)reader.Length)];
        reader.ReadExactly(bytes);
        return bytes;
    }

    private static (LiveRam ram, FileStream? file, long validLen, bool torn) OpenAndReplayLiveLog(string path, ulong expectFirst, byte[]? prevHash, bool writable)
    {
        byte[] raw = ReadLiveLog(path);
        if (raw.Length < WalHeaderLen || !raw.AsSpan(0, 8).SequenceEqual(WalMagic))
            throw new IOException($"{path}: bad LVWL0003 header");
        ulong fileFirst = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(8, 8));
        if (fileFirst != expectFirst)
            throw new IOException($"{path}: live log first_block {fileFirst} != expected {expectFirst}");
        LiveRam ram = new();
        int pos = WalHeaderLen;
        ulong expectBlk = expectFirst;
        while (pos + WalBlockHdrLen + 4 <= raw.Length && raw[pos] == WalTagBlock)
        {
            byte flags = raw[pos + 1];
            ulong bnum = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(pos + 4, 8));
            uint txCount = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pos + 12, 4));
            if (txCount > MaxBlockTxs) break;
            int nPost = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pos + 16, 4));
            long recLenL = WalBlockHdrLen + (long)nPost * 8L + 4L;
            if (nPost < 0 || recLenL > raw.Length - pos) break;
            int recLen = (int)recLenL;
            if (Crc32C(raw.AsSpan(pos, recLen - 4)) != BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pos + recLen - 4, 4))) break;
            byte[] hash = raw.AsSpan(pos + 20, 32).ToArray();
            byte[] parentHash = raw.AsSpan(pos + 52, 32).ToArray();
            byte[] miner = raw.AsSpan(pos + 84, 20).ToArray();
            ulong timestamp = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(pos + 104, 8));
            if (bnum != expectBlk || (prevHash is not null && !parentHash.AsSpan().SequenceEqual(prevHash)))
                throw new IOException($"{path}: chain mismatch at block {bnum}");
            int pOff = pos + WalBlockHdrLen;
            ulong[] posts = new ulong[nPost];
            bool sorted = true;
            for (int i = 0; i < nPost; i++)
            {
                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(pOff + i * 8, 8));
                if (i > 0 && v <= posts[i - 1]) sorted = false;
                posts[i] = v;
            }
            if (!sorted)
            {
                Array.Sort(posts);
                int u = 0;
                for (int i = 0; i < nPost; i++) if (i == 0 || posts[i] != posts[i - 1]) posts[u++] = posts[i];
                if (u != nPost) posts = posts[..u];
            }
            pos += recLen;
            prevHash = hash;
            expectBlk++;
            ram.PushRam(new TipBlock(new BlockRef(bnum, hash, parentHash, miner, timestamp), txCount, (flags & WalFlagTraced) != 0, posts));
        }
        bool torn = pos < raw.Length;
        FileStream? fs = null;
        if (writable)
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            fs.Seek(pos, SeekOrigin.Begin);
        }
        return (ram, fs, pos, torn);
    }

    private static (FileStream file, long len) WriteNewLiveLog(string dir, ulong id, ulong firstBlock, List<TipBlock> blocks, int startIdx, int count, string failpoint)
    {
        CheckFailPoint(failpoint);
        string path = LiveLogPath(dir, id);
        FileStream? fs = null;
        try
        {
            fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            ByteBuf buf = new(64 * 1024);
            buf.PutBytes(WalMagic);
            buf.PutU64(firstBlock);
            for (int i = 0; i < count; i++) EncodeLiveRecord(blocks[startIdx + i], buf);
            fs.Write(buf.A, 0, buf.Len);
            fs.Flush(true);
            SyncDir(dir);
            return (fs, buf.Len);
        }
        catch
        {
            fs?.Dispose();
            TryDeleteFile(path);
            throw;
        }
    }

    // --- HMAN0002 Manifest, GC & Compaction Policy ---

    private enum CommitKind { Durable, RenamedDirDirty, FailedBeforeRename }

    private readonly struct Manifest(ulong nextGen, ulong liveGen, ulong[] segGens)
    {
        public readonly ulong NextGen = nextGen;
        public readonly ulong LiveGen = liveGen;
        public readonly ulong[] SegGens = segGens;

        public static Manifest Empty() => new(1, 0, []);

        public byte[] Encode()
        {
            byte[] buf = new byte[ManifestHdrLen + SegGens.Length * 8 + ManifestFooterLen];
            ManifestMagic.CopyTo(buf, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), NextGen);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), LiveGen);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), (uint)SegGens.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), 0u);
            for (int i = 0; i < SegGens.Length; i++) BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(ManifestHdrLen + i * 8, 8), SegGens[i]);
            int bodyEnd = buf.Length - ManifestFooterLen;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(bodyEnd, 4), Crc32C(buf.AsSpan(0, bodyEnd)));
            FooterMagic.CopyTo(buf, bodyEnd + 4);
            return buf;
        }

        public static Manifest Parse(ReadOnlySpan<byte> raw)
        {
            if (raw.Length < ManifestHdrLen + ManifestFooterLen || !raw[..8].SequenceEqual(ManifestMagic))
                throw new IOException("MANIFEST: bad HMAN0002 magic");
            VerifyFooterCrc(raw, "MANIFEST");
            ulong nextGen = BinaryPrimitives.ReadUInt64LittleEndian(raw.Slice(8, 8));
            ulong liveGen = BinaryPrimitives.ReadUInt64LittleEndian(raw.Slice(16, 8));
            int segCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(24, 4));
            uint reserved = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(28, 4));
            if (reserved != 0 || segCount < 0 || segCount > MaxManifestSegments || raw.Length != ManifestHdrLen + segCount * 8 + ManifestFooterLen)
                throw new IOException("MANIFEST: corrupt length");
            if (nextGen == 0 || (liveGen > 0 && liveGen >= nextGen))
                throw new IOException("MANIFEST: invalid generation counters");
            HashSet<ulong> seen = [with(segCount + 1)];
            if (liveGen > 0) seen.Add(liveGen);
            ulong[] gens = new ulong[segCount];
            for (int i = 0; i < segCount; i++)
            {
                ulong g = BinaryPrimitives.ReadUInt64LittleEndian(raw.Slice(ManifestHdrLen + i * 8, 8));
                if (g == 0 || g >= nextGen || !seen.Add(g)) throw new IOException($"MANIFEST: invalid/dup seg id {g}");
                gens[i] = g;
            }
            return new Manifest(nextGen, liveGen, gens);
        }

        public static bool TryLoad(string dir, out Manifest m)
        {
            string p = Path.Combine(dir, "MANIFEST");
            if (!File.Exists(p)) { m = Empty(); return false; }
            m = Parse(File.ReadAllBytes(p));
            return true;
        }

        public (CommitKind kind, Exception? err) SaveAtomic(string dir)
        {
            string tmp = Path.Combine(dir, "MANIFEST.tmp");
            string dst = Path.Combine(dir, "MANIFEST");
            byte[] data = Encode();
            try
            {
                CheckFailPoint("manifest.write");
                using FileStream fs = new(tmp, FileMode.Create, FileAccess.Write, FileShare.None);
                fs.Write(data);
                fs.Flush(true);
            }
            catch (Exception e)
            {
                TryDeleteFile(tmp);
                return (CommitKind.FailedBeforeRename, e);
            }
            try
            {
                CheckFailPoint("manifest.rename");
                File.Move(tmp, dst, overwrite: true);
            }
            catch (Exception e)
            {
                TryDeleteFile(tmp);
                return (CommitKind.FailedBeforeRename, e);
            }
            try
            {
                CheckFailPoint("manifest.syncdir");
                SyncDir(dir);
                return (CommitKind.Durable, null);
            }
            catch (Exception e)
            {
                return (CommitKind.RenamedDirDirty, e);
            }
        }
    }

    private readonly record struct GenRef(bool IsLive, ulong Id);

    private static void RemoveGen(string dir, GenRef r)
    {
        if (r.IsLive) TryDeleteFile(LiveLogPath(dir, r.Id));
        else HistorySegment.RemoveFiles(dir, r.Id);
    }

    private static void GcOrphans(string dir, ulong liveGen, ulong[] segGens)
    {
        HashSet<ulong> keepSegs = [.. segGens];
        try
        {
            foreach (string path in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(path);
                if (name == "MANIFEST.tmp") { TryDeleteFile(path); continue; }
                if (name.StartsWith("seg.", StringComparison.Ordinal))
                {
                    string rest = name[4..];
                    int dot = rest.IndexOf('.');
                    if (dot <= 0 || !ulong.TryParse(rest[..dot], out ulong id)) continue;
                    string ext = rest[(dot + 1)..];
                    if (ext is not ("dir" or "arena" or "fuse" or "blk" or "dir.tmp" or "arena.tmp" or "fuse.tmp" or "blk.tmp")) continue;
                    if (!keepSegs.Contains(id) || ext.EndsWith(".tmp", StringComparison.Ordinal))
                    {
                        TryDeleteFile(path);
                    }
                }
                else if (name.StartsWith("live.", StringComparison.Ordinal) && name.EndsWith(".log", StringComparison.Ordinal))
                {
                    if (!ulong.TryParse(name[5..^4], out ulong id)) continue;
                    if (liveGen == 0 || id != liveGen) TryDeleteFile(path);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _ = e; }
    }

    private static byte SizeBand(ulong bytes, ulong maxSegBytes)
    {
        if (bytes >= maxSegBytes) return byte.MaxValue;
        ulong m = Math.Max(1UL, bytes >> 20);
        int log2 = 63 - BitOperations.LeadingZeroCount(m);
        return (byte)(Math.Max(0, log2 - 2) >> 1);
    }

    private static bool TryPickCompactGroup(List<HistorySegment> segs, ulong maxSegBytes, ulong maxSegTxs, int rawFanin, out int idxStart, out List<HistorySegment> group)
    {
        int fanin = Math.Max(2, rawFanin);
        for (int i = 0; i + 1 < segs.Count; i++)
        {
            if (segs[i].Flags != segs[i + 1].Flags) continue;
            uint flags = segs[i].Flags;
            ulong a = segs[i].TotalBytes, b = segs[i + 1].TotalBytes;
            if (a * 2 < b && b < maxSegBytes)
            {
                int l = i;
                ulong sumB = a + b;
                ulong sumT = (ulong)segs[i].TotalTxs + segs[i + 1].TotalTxs;
                if (sumB > maxSegBytes || sumT > maxSegTxs) continue;
                while (l > 0 && (i + 2 - l) < fanin)
                {
                    if (segs[l - 1].Flags != flags) break;
                    ulong pb = segs[l - 1].TotalBytes, pt = segs[l - 1].TotalTxs;
                    if (pb * 2 < b && sumB + pb <= maxSegBytes && sumT + pt <= maxSegTxs)
                    {
                        l--; sumB += pb; sumT += pt;
                    }
                    else break;
                }
                idxStart = l;
                group = segs.GetRange(l, i + 2 - l);
                return true;
            }
        }
        if (segs.Count >= fanin)
        {
            for (int i = 0; i + fanin <= segs.Count; i++)
            {
                byte band = SizeBand(segs[i].TotalBytes, maxSegBytes);
                uint flags = segs[i].Flags;
                if (band == byte.MaxValue) continue;
                bool same = true;
                for (int j = i; j < i + fanin; j++)
                {
                    if (segs[j].Flags != flags || SizeBand(segs[j].TotalBytes, maxSegBytes) != band) { same = false; break; }
                }
                if (!same) continue;
                for (int k = fanin; k >= 2; k--)
                {
                    ulong sumB = 0, sumT = 0;
                    for (int j = i; j < i + k; j++) { sumB += segs[j].TotalBytes; sumT += segs[j].TotalTxs; }
                    if (sumB <= maxSegBytes && sumT <= maxSegTxs)
                    {
                        idxStart = i;
                        group = segs.GetRange(i, k);
                        return true;
                    }
                }
            }
        }
        idxStart = 0; group = null!;
        return false;
    }

    // --- Engine ---

    internal sealed class Engine : IDisposable
    {
        public const int DefaultSealBlocks = 128;
        public const int DefaultUnfinalizedWindow = 64;
        public const ulong DefaultMaxSegBytes = 16UL << 30;
        public const ulong DefaultMaxSegTxs = uint.MaxValue;
        public const int DefaultCompactFanin = 4;

        private const int ReadLockTimeoutMs = 25;

        // Lock ordering: always acquire _writeGate before _rw; readers only acquire _rw.
        private readonly Lock _writeGate = new();
        private readonly ReaderWriterLockSlim _rw = new();
        private readonly string _dir;
        private ulong _startBlock;
        private readonly int _sealBlocks, _unfinalizedWindow, _compactFanin;
        private readonly ulong _maxSegBytes, _maxSegTxs;
        private readonly bool _writeBlk;

        private ulong _nextGen, _liveGen;
        private Anchor? _anchor;
        private readonly List<HistorySegment> _segs;
        private readonly LiveRam _live;
        private FileStream? _liveFile;
        private long _liveLen;
        private bool _liveTailTorn;
        private bool _manifestDirDirty;
        private readonly List<GenRef> _pendingGcGens = [];
        private DirLock? _lock;
        private int _disposed;

        public bool Recovered => _liveTailTorn;

        private Engine(
            string dir, ulong startBlock, int sealBlocks, int unfinalizedWindow,
            ulong maxSegBytes, ulong maxSegTxs, int compactFanin, bool writeBlk,
            ulong nextGen, ulong liveGen, Anchor? anchor, List<HistorySegment> segs, LiveRam live,
            FileStream? liveFile, long liveLen, bool liveTailTorn, DirLock? dirLock)
        {
            _dir = dir; _startBlock = startBlock;
            _sealBlocks = sealBlocks; _unfinalizedWindow = unfinalizedWindow;
            _maxSegBytes = maxSegBytes; _maxSegTxs = maxSegTxs;
            _compactFanin = Math.Max(2, compactFanin); _writeBlk = writeBlk;
            _nextGen = nextGen; _liveGen = liveGen; _anchor = anchor;
            _segs = segs; _live = live; _liveFile = liveFile; _liveLen = liveLen;
            _liveTailTorn = liveTailTorn; _lock = dirLock;
        }

        public static Engine Open(
            string dir, ulong startBlock = 1,
            int sealBlocks = DefaultSealBlocks,
            int unfinalizedWindow = DefaultUnfinalizedWindow,
            ulong maxSegBytes = DefaultMaxSegBytes,
            ulong maxSegTxs = DefaultMaxSegTxs,
            int compactFanin = DefaultCompactFanin,
            bool writeBlk = true) =>
            OpenWithMode(dir, startBlock, sealBlocks, unfinalizedWindow, maxSegBytes, maxSegTxs, compactFanin, writeBlk, writable: true);

        public static Engine OpenReadOnly(string dir)
        {
            Exception? last = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    return OpenWithMode(dir, 0, DefaultSealBlocks, DefaultUnfinalizedWindow, DefaultMaxSegBytes, DefaultMaxSegTxs, DefaultCompactFanin, true, writable: false);
                }
                catch (FileNotFoundException e)
                {
                    last = e;
                    Thread.Sleep(5);
                }
            }
            throw last!;
        }

        private static ulong DetectExistingStart(string dir, ulong defaultStart)
        {
            if (!Manifest.TryLoad(dir, out Manifest m)) return defaultStart;
            if (m.SegGens.Length > 0)
            {
                string name = SegName(m.SegGens[0]);
                string dirPath = Path.Combine(dir, name + ".dir");
                Span<byte> hdr = stackalloc byte[24];
                using (FileStream fs = File.OpenRead(dirPath))
                {
                    if (fs.ReadAtLeast(hdr, hdr.Length, throwOnEndOfStream: false) < hdr.Length)
                        throw new IOException($"{name}.dir: truncated");
                }
                if (!hdr[..8].SequenceEqual(HistMagic))
                    throw new IOException($"{name}.dir: bad HIST0003 magic");
                ulong loBlock = BinaryPrimitives.ReadUInt64LittleEndian(hdr[8..16]);
                ulong hiBlock = BinaryPrimitives.ReadUInt64LittleEndian(hdr[16..24]);
                if (hiBlock < loBlock)
                    throw new IOException($"{name}.dir: bad block range");
                return loBlock;
            }
            if (m.LiveGen > 0)
            {
                Span<byte> hdr = stackalloc byte[WalHeaderLen];
                using FileStream fs = new(LiveLogPath(dir, m.LiveGen), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.ReadAtLeast(hdr, hdr.Length, throwOnEndOfStream: false) >= WalHeaderLen &&
                    hdr[..8].SequenceEqual(WalMagic))
                    return BinaryPrimitives.ReadUInt64LittleEndian(hdr[8..16]);
            }
            return defaultStart;
        }

        private static Engine OpenWithMode(
            string dir, ulong startBlock, int sealBlocks, int unfinalizedWindow,
            ulong maxSegBytes, ulong maxSegTxs, int compactFanin, bool writeBlk, bool writable)
        {
            DirLock? lk = null;
            List<HistorySegment> segs = [];
            FileStream? liveFile = null;
            try
            {
                if (writable)
                {
                    Directory.CreateDirectory(dir);
                    lk = DirLock.Acquire(Path.Combine(dir, ".lock"));
                }
                ulong actualStart = DetectExistingStart(dir, startBlock);
                Anchor? savedAnchor = ReadAnchor(dir);
                Manifest.TryLoad(dir, out Manifest m);

                ulong expectLo = actualStart;
                byte[]? prevHash = actualStart == 0
                    ? new byte[32]
                    : (savedAnchor is { } a0 && a0.Block == actualStart - 1 ? a0.Hash : null);
                bool seenHashed = false;
                ulong? boundary = null;
                foreach (ulong g in m.SegGens)
                {
                    HistorySegment seg = HistorySegment.Open(dir, g, false, verifyCrc: true);
                    bool zeroHash = IsZero32(seg.HiHash);
                    if (zeroHash)
                    {
                        if (seenHashed) { seg.Dispose(); throw new IOException("MANIFEST has hashless segment after hashed segment"); }
                        boundary = seg.HiBlock;
                    }
                    else seenHashed = true;
                    if (seg.LoBlock != expectLo) { seg.Dispose(); throw new IOException($"MANIFEST gap/overlap: expected {expectLo}, got {seg.LoBlock}"); }
                    if (prevHash is not null && seg.BlockRefAt(seg.LoBlock) is { } fr && !fr.ParentHash.AsSpan().SequenceEqual(prevHash))
                    {
                        seg.Dispose();
                        throw new IOException($"MANIFEST chain mismatch at block {seg.LoBlock}");
                    }
                    prevHash = zeroHash
                        ? (savedAnchor is { } ah && ah.Block == seg.HiBlock ? ah.Hash : null)
                        : seg.HiHash;
                    expectLo = seg.HiBlock + 1;
                    segs.Add(seg);
                }
                if (boundary is { } last && savedAnchor is { } pin && pin.Block != last)
                    throw new IOException("Anchor does not match the snapshot boundary");

                LiveRam live;
                long liveLen = 0;
                bool torn = false;
                if (m.LiveGen > 0)
                {
                    (live, liveFile, liveLen, torn) = OpenAndReplayLiveLog(LiveLogPath(dir, m.LiveGen), expectLo, prevHash, writable);
                }
                else live = new LiveRam();

                if (writable)
                {
                    SyncDir(dir);
                    GcOrphans(dir, m.LiveGen, m.SegGens);
                }
                return new Engine(dir, actualStart, sealBlocks, unfinalizedWindow, maxSegBytes, maxSegTxs, compactFanin, writeBlk,
                    m.NextGen, m.LiveGen, savedAnchor, segs, live, liveFile, liveLen, torn, lk);
            }
            catch
            {
                liveFile?.Dispose();
                foreach (HistorySegment s in segs) s.Dispose();
                lk?.Dispose();
                throw;
            }
        }

        private static bool IsZero32(ReadOnlySpan<byte> h)
        {
            foreach (byte b in h) if (b != 0) return false;
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (_writeGate)
            {
                _rw.EnterWriteLock();
                try
                {
                    _liveFile?.Dispose();
                    _liveFile = null;
                    foreach (HistorySegment s in _segs) s.Dispose();
                    _segs.Clear();
                    _lock?.Dispose();
                    _lock = null;
                }
                finally { _rw.ExitWriteLock(); }
                _rw.Dispose();
            }
        }

        public void MarkClean() { }

        public int SegmentCount { get { _rw.EnterReadLock(); try { return _segs.Count; } finally { _rw.ExitReadLock(); } } }

        public ulong LiveBaseBlock { get { _rw.EnterReadLock(); try { return SegNextLoLocked(); } finally { _rw.ExitReadLock(); } } }

        public bool HasUnanchoredHashlessSnapshot
        {
            get
            {
                _rw.EnterReadLock();
                try { return TryHashlessBoundaryLocked(out ulong hb) && HashlessAnchorHashLocked(hb) is null; }
                finally { _rw.ExitReadLock(); }
            }
        }

        public (ulong lo, ulong hi)? IndexedRange()
        {
            _rw.EnterReadLock();
            try
            {
                return TrySyncedHiLocked(out ulong hi) ? (_startBlock, hi) : null;
            }
            finally { _rw.ExitReadLock(); }
        }

        public void SetStartBlockIfEmpty(ulong start)
        {
            lock (_writeGate)
            {
                _rw.EnterWriteLock();
                try
                {
                    if (_segs.Count == 0 && _live.Count == 0 && start > _startBlock)
                        _startBlock = start;
                }
                finally { _rw.ExitWriteLock(); }
            }
        }

        public void ResetToStart(ulong newStart)
        {
            lock (_writeGate)
            {
                _rw.EnterWriteLock();
                try
                {
                    RequireWritableLocked();
                    FlushDirtyDirLocked();
                    RollbackToLocked(0, false);
                    _anchor = null;
                    ClearAnchor(_dir);
                    _startBlock = newStart;
                }
                finally { _rw.ExitWriteLock(); }
            }
        }

        public void VerifyIntegrity()
        {
            _rw.EnterReadLock();
            try
            {
                if (Manifest.TryLoad(_dir, out Manifest m) && (m.LiveGen != _liveGen || m.SegGens.Length != _segs.Count))
                    throw new IOException("MANIFEST diverged from open Engine");
                foreach (HistorySegment s in _segs) s.VerifyIntegrity();
                if (_liveGen > 0)
                {
                    byte[] raw = ReadLiveLog(LiveLogPath(_dir, _liveGen));
                    if (raw.Length < WalHeaderLen || !raw.AsSpan(0, 8).SequenceEqual(WalMagic))
                        throw new IOException("corrupt LVWL0003 header");
                }
            }
            finally { _rw.ExitReadLock(); }
        }

        private void RequireWritableLocked()
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_lock is null) throw new IOException("cannot mutate read-only Engine");
        }
        private ulong SegNextLoLocked() => _segs.Count == 0 ? _startBlock : _segs[^1].HiBlock + 1;

        private bool TrySyncedHiLocked(out ulong hi)
        {
            if (!_live.IsEmpty) { hi = _live.HiBlock; return true; }
            if (_segs.Count > 0) { hi = _segs[^1].HiBlock; return true; }
            hi = 0; return false;
        }

        private ulong NextBlockLocked() => TrySyncedHiLocked(out ulong hi) ? hi + 1 : _startBlock;

        private ulong[] SegIdsLocked()
        {
            ulong[] ids = new ulong[_segs.Count];
            for (int i = 0; i < _segs.Count; i++) ids[i] = _segs[i].Id;
            return ids;
        }

        private bool TryHashlessBoundaryLocked(out ulong boundary)
        {
            for (int i = _segs.Count - 1; i >= 0; i--)
            {
                if (IsZero32(_segs[i].HiHash)) { boundary = _segs[i].HiBlock; return true; }
            }
            boundary = 0;
            return false;
        }

        private byte[]? HashlessAnchorHashLocked(ulong boundary)
        {
            ulong nextBlk = boundary + 1;
            if (_live.GetBlock(nextBlk) is { } lb) return lb.Ref.ParentHash;
            int l = 0, r = _segs.Count;
            while (l < r) { int m = l + ((r - l) >> 1); if (_segs[m].HiBlock < nextBlk) l = m + 1; else r = m; }
            if (l < _segs.Count && _segs[l].LoBlock <= nextBlk && _segs[l].BlockRefAt(nextBlk) is { } br) return br.ParentHash;
            if (_anchor is { } a && a.Block == boundary) return a.Hash;
            return null;
        }

        private void HealAnchorLocked(bool hasHb, ulong hb)
        {
            if (!hasHb) return;
            byte[]? ah = HashlessAnchorHashLocked(hb);
            if (ah is not null && (_anchor is not { } cur || cur.Block != hb || !cur.Hash.AsSpan().SequenceEqual(ah)))
            {
                SaveAnchor(_dir, hb, ah);
                _anchor = new Anchor(hb, [.. ah]);
            }
        }

        private byte[]? ExpectedParentHashLocked(ulong nextBlk)
        {
            if (nextBlk == 0) return new byte[32];
            ulong prev = nextBlk - 1;
            if (_live.GetBlock(prev) is { } lb) return lb.Ref.Hash;
            for (int i = _segs.Count - 1; i >= 0; i--)
            {
                HistorySegment s = _segs[i];
                if (prev >= s.LoBlock && prev <= s.HiBlock)
                {
                    if (prev == s.HiBlock && !IsZero32(s.HiHash)) return s.HiHash;
                    if (s.BlockRefAt(prev) is { } br) return br.Hash;
                }
            }
            if (_anchor is { } a && a.Block == prev) return a.Hash;
            return null;
        }

        private byte[]? StoredHashAtLocked(ulong blk)
        {
            if (_live.GetBlock(blk) is { } lb) return lb.Ref.Hash;
            int l = 0, r = _segs.Count;
            while (l < r) { int m = l + ((r - l) >> 1); if (_segs[m].HiBlock < blk) l = m + 1; else r = m; }
            if (l >= _segs.Count || blk < _segs[l].LoBlock) return null;
            HistorySegment s = _segs[l];
            if (blk == s.HiBlock && !IsZero32(s.HiHash)) return s.HiHash;
            return s.BlockRefAt(blk)?.Hash;
        }

        private void FlushDirtyDirLocked()
        {
            if (!_manifestDirDirty) return;
            CheckFailPoint("manifest.syncdir");
            SyncDir(_dir);
            _manifestDirDirty = false;
            foreach (GenRef g in _pendingGcGens) RemoveGen(_dir, g);
            _pendingGcGens.Clear();
        }

        private void SetLiveStateLocked(ulong ng, ulong lg, FileStream? f, long len)
        {
            if (_liveFile is not null && !ReferenceEquals(_liveFile, f)) _liveFile.Dispose();
            _nextGen = ng; _liveGen = lg; _liveFile = f; _liveLen = len; _liveTailTorn = false;
        }

        private void PublishManifestLocked(ulong ng, ulong newLg, ulong[] segGens, List<GenRef> obsolete, Action onApply, Action onAbort)
        {
            (CommitKind kind, Exception? err) = new Manifest(ng, newLg, segGens).SaveAtomic(_dir);
            switch (kind)
            {
                case CommitKind.Durable:
                    onApply();
                    foreach (GenRef g in obsolete) RemoveGen(_dir, g);
                    break;
                case CommitKind.RenamedDirDirty:
                    onApply();
                    _manifestDirDirty = true;
                    _pendingGcGens.AddRange(obsolete);
                    throw err!;
                default:
                    onAbort();
                    throw err!;
            }
        }

        private void HealTornLiveLocked()
        {
            if (!_liveTailTorn || _liveGen == 0) { _liveTailTorn = false; return; }
            ulong oldLg = _liveGen;
            ulong newLg = _nextGen;
            ulong ng = newLg + 1;
            (FileStream f, long len) = WriteNewLiveLog(_dir, newLg, SegNextLoLocked(), _live.Blocks, 0, _live.Count, "live.heal.write");
            PublishManifestLocked(ng, newLg, SegIdsLocked(), [new GenRef(true, oldLg)],
                () => SetLiveStateLocked(ng, newLg, f, len),
                () => { f.Dispose(); RemoveGen(_dir, new GenRef(true, newLg)); });
        }

        public void PushBlock(BlockEvent ev)
        {
            TipBlock tb = TipBlock.FromEvent(ev);
            lock (_writeGate)
            {
                int sealN = 0;
                _rw.EnterWriteLock();
                try
                {
                    RequireWritableLocked();
                    FlushDirtyDirLocked();
                    HealTornLiveLocked();
                    ulong expect = NextBlockLocked();
                    if (tb.Ref.Number != expect) throw new IOException($"expected block {expect}, got {tb.Ref.Number}");
                    if (TryHashlessBoundaryLocked(out ulong hb) && tb.Ref.Number == hb + 1 && HashlessAnchorHashLocked(hb) is null)
                        throw new IOException($"cannot extend unanchored hashless snapshot at block {hb} without anchor.json");
                    byte[]? expParent = ExpectedParentHashLocked(tb.Ref.Number);
                    if (expParent is not null && !tb.Ref.ParentHash.AsSpan().SequenceEqual(expParent))
                        throw new IOException($"parent hash mismatch at block {tb.Ref.Number}");

                    if (_liveGen == 0)
                    {
                        ulong newLg = _nextGen;
                        ulong ng = newLg + 1;
                        (FileStream f, long len) = WriteNewLiveLog(_dir, newLg, SegNextLoLocked(), [tb], 0, 1, "live.write");
                        PublishManifestLocked(ng, newLg, SegIdsLocked(), [],
                            () => { SetLiveStateLocked(ng, newLg, f, len); _live.PushRam(tb); },
                            () => { f.Dispose(); RemoveGen(_dir, new GenRef(true, newLg)); });
                    }
                    else
                    {
                        ByteBuf rec = new(WalBlockHdrLen + tb.Postings.Length * 8 + 4);
                        EncodeLiveRecord(tb, rec);
                        long oldLen = _liveLen;
                        long newLen = oldLen + rec.Len;
                        try
                        {
                            CheckFailPoint("live.write");
                            _liveFile!.Seek(oldLen, SeekOrigin.Begin);
                            _liveFile.Write(rec.A, 0, rec.Len);
                            CheckFailPoint("live.sync");
                            _liveFile.Flush(true);
                        }
                        catch
                        {
                            _liveTailTorn = true;
                            throw;
                        }
                        _liveLen = newLen;
                        _live.PushRam(tb);
                    }

                    if (_sealBlocks > 0 && _live.Count >= _sealBlocks + _unfinalizedWindow)
                        sealN = _live.Count - _unfinalizedWindow;
                }
                finally { _rw.ExitWriteLock(); }

                if (sealN > 0)
                {
                    SealPrefixUnderWriteGate(sealN);
                    CompactUnderWriteGate();
                }
            }
        }

        public void FlushSealed()
        {
            lock (_writeGate)
            {
                int sealN;
                _rw.EnterWriteLock();
                try
                {
                    RequireWritableLocked();
                    FlushDirtyDirLocked();
                    sealN = _live.Count;
                }
                finally { _rw.ExitWriteLock(); }

                if (sealN > 0) SealPrefixUnderWriteGate(sealN);
                CompactUnderWriteGate();
            }
        }

        private void SealPrefixUnderWriteGate(int totalN)
        {
            List<TipBlock> snapshot;
            List<TipBlock> tail;
            ulong ng;
            ulong oldLg;
            ulong[] existingSegIds;
            _rw.EnterReadLock();
            try
            {
                if (totalN <= 0 || totalN > _live.Count) return;
                ng = _nextGen;
                oldLg = _liveGen;
                existingSegIds = SegIdsLocked();
                snapshot = _live.Blocks.GetRange(0, totalN);
                tail = _live.Count > totalN ? _live.Blocks.GetRange(totalN, _live.Count - totalN) : [];
            }
            finally { _rw.ExitReadLock(); }

            // Build sealed segments and replacement tail WAL outside _rw so RPC readers are never stalled.
            List<HistorySegment> built = [];
            void CleanupBuilt()
            {
                foreach (HistorySegment s in built) { s.Dispose(); HistorySegment.RemoveFiles(_dir, s.Id); }
            }
            try
            {
                int pos = 0;
                while (pos < totalN)
                {
                    int end = pos;
                    ulong txSum = 0;
                    while (end < totalN)
                    {
                        ulong tc = snapshot[end].TxCount;
                        if (end > pos && txSum + tc > _maxSegTxs) break;
                        txSum += tc;
                        end++;
                    }
                    ulong segId = ng++;
                    built.Add(BuildSegmentFromBlocks(_dir, segId, snapshot, pos, end - pos, _writeBlk));
                    pos = end;
                }
            }
            catch { CleanupBuilt(); throw; }

            ulong newLg = 0;
            FileStream? newFile = null;
            long newLen = 0;
            if (tail.Count > 0)
            {
                newLg = ng++;
                try
                {
                    (newFile, newLen) = WriteNewLiveLog(_dir, newLg, built[^1].HiBlock + 1, tail, 0, tail.Count, "live.seal.write");
                }
                catch { CleanupBuilt(); throw; }
            }
            ulong[] nextSegGens = new ulong[existingSegIds.Length + built.Count];
            existingSegIds.CopyTo(nextSegGens, 0);
            for (int i = 0; i < built.Count; i++) nextSegGens[existingSegIds.Length + i] = built[i].Id;
            List<GenRef> obs = oldLg > 0 ? [new GenRef(true, oldLg)] : [];

            _rw.EnterWriteLock();
            try
            {
                PublishManifestLocked(ng, newLg, nextSegGens, obs,
                    () => { SetLiveStateLocked(ng, newLg, newFile, newLen); _segs.AddRange(built); _live.PopFrontN(totalN); },
                    () => { newFile?.Dispose(); if (newLg > 0) RemoveGen(_dir, new GenRef(true, newLg)); CleanupBuilt(); });
            }
            finally { _rw.ExitWriteLock(); }
        }

        private void CompactUnderWriteGate()
        {
            while (true)
            {
                int idx;
                List<HistorySegment> group;
                ulong mergedId;
                _rw.EnterReadLock();
                try
                {
                    if (!TryPickCompactGroup(_segs, _maxSegBytes, _maxSegTxs, _compactFanin, out idx, out group))
                        return;
                    mergedId = _nextGen;
                }
                finally { _rw.ExitReadLock(); }

                // Merge segments outside _rw so RPC readers can query concurrently while _writeGate protects _segs.
                ulong ng = mergedId + 1;
                HistorySegment merged = MergeSegments(_dir, mergedId, group);
                int count = group.Count;

                _rw.EnterWriteLock();
                try
                {
                    ulong[] nextSegGens = new ulong[_segs.Count - count + 1];
                    for (int i = 0; i < idx; i++) nextSegGens[i] = _segs[i].Id;
                    nextSegGens[idx] = mergedId;
                    for (int i = idx + count; i < _segs.Count; i++) nextSegGens[i - count + 1] = _segs[i].Id;
                    List<GenRef> obs = [with(count)];
                    foreach (HistorySegment s in group) obs.Add(new GenRef(false, s.Id));
                    PublishManifestLocked(ng, _liveGen, nextSegGens, obs,
                        () =>
                        {
                            _nextGen = ng;
                            _segs.RemoveRange(idx, count);
                            _segs.Insert(idx, merged);
                            foreach (HistorySegment s in group) s.Dispose();
                        },
                        () => { merged.Dispose(); HistorySegment.RemoveFiles(_dir, mergedId); });
                }
                finally { _rw.ExitWriteLock(); }
            }
        }

        public void RollbackTo(ulong keepBlock)
        {
            lock (_writeGate)
            {
                _rw.EnterWriteLock();
                try
                {
                    RequireWritableLocked();
                    FlushDirtyDirLocked();
                    RollbackToLocked(keepBlock, keepBlock >= _startBlock);
                    if (_anchor is { } a && (!TryHashlessBoundaryLocked(out ulong hb) || hb != a.Block))
                    {
                        _anchor = null;
                        ClearAnchor(_dir);
                    }
                }
                finally { _rw.ExitWriteLock(); }
            }
        }

        private void RollbackToLocked(ulong keepBlk, bool hasKeep)
        {
            bool shallow = hasKeep
                ? (_segs.Count == 0 ? keepBlk >= _startBlock : keepBlk >= _segs[^1].HiBlock)
                : _segs.Count == 0;
            ulong oldLg = _liveGen;
            if (shallow)
            {
                if (_live.IsEmpty || (hasKeep && _live.HiBlock <= keepBlk)) return;
                int keepCount = 0;
                if (hasKeep) while (keepCount < _live.Count && _live.Blocks[keepCount].Ref.Number <= keepBlk) keepCount++;
                ulong ng = _nextGen;
                ulong newLg = 0;
                FileStream? newFile = null;
                long newLen = 0;
                if (keepCount > 0)
                {
                    newLg = ng++;
                    (newFile, newLen) = WriteNewLiveLog(_dir, newLg, SegNextLoLocked(), _live.Blocks, 0, keepCount, "live.rollback.write");
                }
                List<GenRef> obs = oldLg > 0 ? [new GenRef(true, oldLg)] : [];
                PublishManifestLocked(ng, newLg, SegIdsLocked(), obs,
                    () =>
                    {
                        SetLiveStateLocked(ng, newLg, newFile, newLen);
                        if (hasKeep) _live.RollbackRam(keepBlk);
                        else _live.Clear();
                    },
                    () => { newFile?.Dispose(); if (newLg > 0) RemoveGen(_dir, new GenRef(true, newLg)); });
                return;
            }
            int keepSegs = 0;
            if (hasKeep) while (keepSegs < _segs.Count && _segs[keepSegs].HiBlock <= keepBlk) keepSegs++;
            ulong[] nextSegGens = new ulong[keepSegs];
            for (int i = 0; i < keepSegs; i++) nextSegGens[i] = _segs[i].Id;
            List<HistorySegment> dropped = _segs.GetRange(keepSegs, _segs.Count - keepSegs);
            List<GenRef> obsDeep = [with(dropped.Count + 1)];
            foreach (HistorySegment s in dropped) obsDeep.Add(new GenRef(false, s.Id));
            if (oldLg > 0) obsDeep.Add(new GenRef(true, oldLg));
            ulong ngDeep = _nextGen;
            PublishManifestLocked(ngDeep, 0, nextSegGens, obsDeep,
                () =>
                {
                    _live.Clear();
                    SetLiveStateLocked(ngDeep, 0, null, 0);
                    _segs.RemoveRange(keepSegs, _segs.Count - keepSegs);
                    foreach (HistorySegment s in dropped) s.Dispose();
                },
                () => { });
        }

        public ulong Reconcile(ulong headNum, Func<ulong, byte[]?> getHash)
        {
            lock (_writeGate)
            {
                _rw.EnterWriteLock();
                try
                {
                    RequireWritableLocked();
                    FlushDirtyDirLocked();
                    if (!TrySyncedHiLocked(out ulong hi)) return _startBlock;
                    bool hasHb = TryHashlessBoundaryLocked(out ulong hb);
                    // A syncing node cannot establish a fork below the imported snapshot yet.
                    if (hasHb && headNum < hb) return NextBlockLocked();
                    if (headNum < _startBlock) return NextBlockLocked();
                    ulong checkHi = Math.Min(hi, headNum);
                    if (!_live.IsEmpty && checkHi >= _live.LoBlock)
                    {
                        ulong liveLo = _live.LoBlock;
                        for (ulong b = checkHi; b >= liveLo; b--)
                        {
                            byte[] canon = getHash(b) ?? throw new IOException($"canonical hash unavailable at block {b}");
                            if (canon.AsSpan().SequenceEqual(_live.GetBlock(b)!.Ref.Hash))
                            {
                                if (b == headNum && b < hi)
                                {
                                    // Head temporarily lies inside the live log with a matching canonical hash;
                                    // preserve the indexed tail instead of truncating and rebuilding it.
                                    HealAnchorLocked(hasHb, hb);
                                    return NextBlockLocked();
                                }
                                if (b < hi) RollbackToLocked(b, true);
                                HealAnchorLocked(hasHb, hb);
                                return b + 1;
                            }
                            if (b == liveLo) break;
                        }
                    }
                    for (int i = _segs.Count - 1; i >= 0; i--)
                    {
                        HistorySegment seg = _segs[i];
                        if (seg.LoBlock > checkHi) continue;
                        ulong top = Math.Min(checkHi, seg.HiBlock);
                        if (IsZero32(seg.HiHash))
                        {
                            if (hasHb && hb == seg.HiBlock && checkHi >= seg.HiBlock)
                            {
                                ulong b = seg.HiBlock;
                                byte[]? exp = HashlessAnchorHashLocked(b);
                                if (exp is null)
                                {
                                    // Never mint an anchor from local canonical hashes alone; keep uncertified
                                    // until an external anchor.json pins the hashless snapshot boundary.
                                    return NextBlockLocked();
                                }
                                byte[] canon = getHash(b) ?? throw new IOException($"canonical hash unavailable at block {b}");
                                if (canon.AsSpan().SequenceEqual(exp))
                                {
                                    if (_anchor is not { } cur || cur.Block != b || !cur.Hash.AsSpan().SequenceEqual(exp))
                                    {
                                        SaveAnchor(_dir, b, exp);
                                        _anchor = new Anchor(b, [.. exp]);
                                    }
                                    if (b == headNum && b < hi) return NextBlockLocked();
                                    if (b < hi) RollbackToLocked(b, true);
                                    return b + 1;
                                }
                            }
                            break;
                        }
                        if (top == seg.HiBlock)
                        {
                            byte[] canon = getHash(top) ?? throw new IOException($"canonical hash unavailable at block {top}");
                            if (canon.AsSpan().SequenceEqual(seg.HiHash))
                            {
                                if (top == headNum && top < hi) return NextBlockLocked();
                                if (top < hi) RollbackToLocked(top, true);
                                HealAnchorLocked(hasHb, hb);
                                return top + 1;
                            }
                        }
                        else if (seg.BlockRefAt(top) is { } br)
                        {
                            byte[] canon = getHash(top) ?? throw new IOException($"canonical hash unavailable at block {top}");
                            if (canon.AsSpan().SequenceEqual(br.Hash))
                            {
                                // Head temporarily lies inside a sealed segment whose canonical hash still matches;
                                // preserve the sealed history instead of dropping and rebuilding it.
                                HealAnchorLocked(hasHb, hb);
                                return NextBlockLocked();
                            }
                        }
                    }
                    RollbackToLocked(0, false);
                    _anchor = null;
                    ClearAnchor(_dir);
                    return _startBlock;
                }
                finally { _rw.ExitWriteLock(); }
            }
        }

        public bool CoversRange(ulong lo, ulong hi, bool needTraces, Func<ulong, byte[]?> getHash)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            try
            {
                if (!_rw.TryEnterReadLock(ReadLockTimeoutMs)) return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            try { return CoversRangeLocked(lo, hi, needTraces, getHash); }
            finally { _rw.ExitReadLock(); }
        }

        private bool CoversRangeLocked(ulong lo, ulong hi, bool needTraces, Func<ulong, byte[]?> getHash)
        {
            if (lo > hi) return true;
            if (lo == 0)
            {
                if (getHash(0) is null) return false;
                if (hi == 0) return true;
                if (_startBlock == 1) lo = 1;
            }
            if (!TrySyncedHiLocked(out ulong idxHi) || lo < _startBlock || hi > idxHi) return false;
            bool hasHb = TryHashlessBoundaryLocked(out ulong hb);
            if (hasHb)
            {
                byte[]? ah = HashlessAnchorHashLocked(hb);
                if (ah is null) return false;
                byte[]? canonHb = getHash(hb);
                if (canonHb is null || !canonHb.AsSpan().SequenceEqual(ah)) return false;
            }
            if (!CheckHashLocked(idxHi, hasHb, hb, getHash)) return false;
            if (hi != idxHi && !CheckHashLocked(hi, hasHb, hb, getHash)) return false;
            if (lo != hi && lo != idxHi && !CheckHashLocked(lo, hasHb, hb, getHash)) return false;
            int l = 0, r = _segs.Count;
            while (l < r) { int m = l + ((r - l) >> 1); if (_segs[m].HiBlock < lo) l = m + 1; else r = m; }
            for (int i = l; i < _segs.Count; i++)
            {
                HistorySegment seg = _segs[i];
                if (seg.LoBlock > hi) break;
                if (needTraces && !seg.AllTracedIn(lo, hi)) return false;
                if (seg.HiBlock != idxHi && seg.HiBlock != hi && seg.HiBlock != lo && !CheckHashLocked(seg.HiBlock, hasHb, hb, getHash)) return false;
            }
            if (needTraces && !_live.IsEmpty)
            {
                ulong a = Math.Max(lo, _live.LoBlock);
                ulong b = Math.Min(hi, _live.HiBlock);
                if (a <= b && !_live.AllTracedIn(a, b)) return false;
            }
            return true;
        }

        private bool CheckHashLocked(ulong blk, bool hasHb, ulong hb, Func<ulong, byte[]?> getHash)
        {
            if (hasHb && blk <= hb) return true;
            byte[]? stored = StoredHashAtLocked(blk);
            if (stored is null) return false;
            byte[]? canon = getHash(blk);
            return canon is not null && canon.AsSpan().SequenceEqual(stored);
        }

        public bool TryQueryCandidates(
            List<ulong[]> clauses, ulong fromBlock, ulong toBlock, bool desc, bool needTraces,
            Func<ulong, byte[]?> getHash, out List<BlockTx> candidates) =>
            TryQueryCandidatesBatch(clauses, fromBlock, toBlock, desc, needTraces, 0, getHash, out candidates, out _, out _);

        public bool TryQueryCandidatesBatch(
            List<ulong[]> clauses, ulong fromBlock, ulong toBlock, bool desc, bool needTraces, int maxBlocks,
            Func<ulong, byte[]?> getHash, out List<BlockTx> candidates, out ulong lastBlock, out bool hasMore) =>
            clauses.Count == 0
                ? FailBatch(out candidates, out lastBlock, out hasMore)
                : TryQueryCandidatesBatchPlan((_, _) => clauses, fromBlock, toBlock, desc, needTraces, maxBlocks, getHash, out candidates, out lastBlock, out hasMore);

        private static bool FailBatch(out List<BlockTx> candidates, out ulong lastBlock, out bool hasMore)
        {
            candidates = [];
            lastBlock = 0;
            hasMore = false;
            return false;
        }

        public bool TryQueryCandidatesBatchPlan(
            ClausePlan plan, ulong fromBlock, ulong toBlock, bool desc, bool needTraces, int maxBlocks,
            Func<ulong, byte[]?> getHash, out List<BlockTx> candidates, out ulong lastBlock, out bool hasMore)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return FailBatch(out candidates, out lastBlock, out hasMore);
            try
            {
                if (!_rw.TryEnterReadLock(ReadLockTimeoutMs))
                    return FailBatch(out candidates, out lastBlock, out hasMore);
            }
            catch (ObjectDisposedException)
            {
                return FailBatch(out candidates, out lastBlock, out hasMore);
            }
            try
            {
                if (!CoversRangeLocked(fromBlock, toBlock, needTraces, getHash))
                    return FailBatch(out candidates, out lastBlock, out hasMore);
                HistorySegment.BlockBatchState? batch = QueryCandidatesBatchPlanLocked(plan, fromBlock, toBlock, desc, maxBlocks);
                if (batch is null) return FailBatch(out candidates, out lastBlock, out hasMore);
                candidates = batch.Out;
                lastBlock = batch.LastBlock;
                hasMore = batch.Stopped;
                return true;
            }
            finally { _rw.ExitReadLock(); }
        }

        public List<BlockTx> QueryCandidates(List<ulong[]> clauses, ulong fromBlock, ulong toBlock, bool desc)
        {
            _rw.EnterReadLock();
            try { return QueryCandidatesBatchPlanLocked((_, _) => clauses, fromBlock, toBlock, desc, 0)?.Out ?? []; }
            finally { _rw.ExitReadLock(); }
        }

        private HistorySegment.BlockBatchState? QueryCandidatesBatchPlanLocked(ClausePlan plan, ulong fromBlock, ulong toBlock, bool desc, int maxBlocks)
        {
            HistorySegment.BlockBatchState batch = new([], maxBlocks);
            if (fromBlock == 0 && _startBlock == 1) fromBlock = 1;
            if (fromBlock > toBlock)
            {
                List<ulong[]>? chk = plan(0u, true);
                return chk is { Count: > 0 } ? batch : null;
            }
            int l = 0, r = _segs.Count;
            while (l < r) { int m = l + ((r - l) >> 1); if (_segs[m].HiBlock < fromBlock) l = m + 1; else r = m; }
            List<(HistorySegment Seg, List<ulong[]> Clauses)> segPlans = [];
            for (int i = l; i < _segs.Count; i++)
            {
                HistorySegment seg = _segs[i];
                if (seg.LoBlock > toBlock) break;
                List<ulong[]>? cl = plan(seg.Flags, seg.AllTracedIn(fromBlock, toBlock));
                if (cl is not { Count: > 0 }) return null;
                segPlans.Add((seg, cl));
            }
            List<ulong[]>? liveClauses = null;
            ulong liveA = 0, liveB = 0;
            bool hasLive = false;
            if (!_live.IsEmpty)
            {
                liveA = Math.Max(fromBlock, _live.LoBlock);
                liveB = Math.Min(toBlock, _live.HiBlock);
                if (liveA <= liveB)
                {
                    liveClauses = plan(0u, _live.AllTracedIn(liveA, liveB));
                    if (liveClauses is not { Count: > 0 }) return null;
                    hasLive = true;
                }
            }
            if (segPlans.Count == 0 && !hasLive)
            {
                List<ulong[]>? chk = plan(0u, true);
                return chk is { Count: > 0 } ? batch : null;
            }
            if (desc)
            {
                if (hasLive) _live.QueryClauseTxsBatch(liveClauses!, liveA, liveB, true, batch);
                for (int i = segPlans.Count - 1; i >= 0 && !batch.Stopped; i--)
                    segPlans[i].Seg.QueryClauseTxsBatch(segPlans[i].Clauses, fromBlock, toBlock, true, batch);
            }
            else
            {
                for (int i = 0; i < segPlans.Count && !batch.Stopped; i++)
                    segPlans[i].Seg.QueryClauseTxsBatch(segPlans[i].Clauses, fromBlock, toBlock, false, batch);
                if (!batch.Stopped && hasLive) _live.QueryClauseTxsBatch(liveClauses!, liveA, liveB, false, batch);
            }
            return batch;
        }
    }
}
