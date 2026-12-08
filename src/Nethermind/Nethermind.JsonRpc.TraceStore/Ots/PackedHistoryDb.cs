// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Nethermind.JsonRpc.TraceStore.Ots;

/// <summary>Owns a native read-only handle to an independently verified, immutable PK64v1 snapshot.</summary>
/// <remarks>IDbFactory's read-only wrappers still open writable databases, so this uses the read-only C API.</remarks>
internal sealed class PackedHistoryDb : IDisposable
{
    private IntPtr _db, _options, _read;
    private readonly DirectoryInfo _logs;
    private bool _retainLogs;
    private bool _disposed;
    private readonly Dictionary<string, IntPtr> _columns = [with(StringComparer.Ordinal)];

    internal PackedHistoryDb(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path))
            throw new InvalidDataException("Packed history requires an existing absolute snapshot path.");
        _logs = Directory.CreateTempSubdirectory("nethermind-pk64-");
        try
        {
            _options = Native.rocksdb_options_create();
            Native.rocksdb_options_set_db_log_dir(_options, _logs.FullName);
            Native.rocksdb_options_set_disable_auto_compactions(_options, 1);
            Native.rocksdb_options_set_paranoid_checks(_options, 1);
            Native.rocksdb_options_set_max_open_files(_options, 64);
            IntPtr list = Native.rocksdb_list_column_families(_options, path, out nuint count, out IntPtr error);
            string[] labels;
            try
            {
                Check(error);
                Require(count == 3 && list != IntPtr.Zero, "Packed history column family count/pointer");
                labels = new string[(int)count];
                for (int i = 0; i < labels.Length; i++)
                    labels[i] = ColumnName(Marshal.ReadIntPtr(list, i * IntPtr.Size));
                Require(new HashSet<string>(labels, StringComparer.Ordinal).SetEquals(["default", "Meta", "Packed"]), "Packed history column families");
            }
            finally { if (list != IntPtr.Zero) Native.rocksdb_list_column_families_destroy(list, count); }
            IntPtr[] names = new IntPtr[labels.Length], options = new IntPtr[labels.Length], handles = new IntPtr[labels.Length];
            try
            {
                for (int i = 0; i < labels.Length; i++)
                {
                    names[i] = Marshal.StringToHGlobalAnsi(labels[i]);
                    options[i] = _options;
                }
                _db = Native.rocksdb_open_for_read_only_column_families(_options, path, labels.Length, names, options, handles, 0, out error);
                for (int i = 0; i < labels.Length; i++)
                    if (handles[i] != IntPtr.Zero) _columns.Add(labels[i], handles[i]);
                Check(error);
                Require(_db != IntPtr.Zero && _columns.Count == 3, "Packed history open");
            }
            finally { foreach (IntPtr name in names) if (name != IntPtr.Zero) Marshal.FreeHGlobal(name); }
            _read = Native.rocksdb_readoptions_create();
            Native.rocksdb_readoptions_set_verify_checksums(_read, 1);
            Native.rocksdb_readoptions_set_fill_cache(_read, 0);
            using Cursor empty = new(this, "default");
            empty.First();
            Require(!empty.Valid, "Packed history default column must be empty");
        }
        catch (Exception error)
        {
            _retainLogs = true;
            Dispose();
            throw new IOException($"Packed history open failed; native logs retained at {_logs.FullName}.", error);
        }
    }

    internal byte[] Get(string column, byte[] key, int cap = 1024 * 1024)
    {
        IntPtr value = Native.rocksdb_get_cf(_db, _read, _columns[column], key, (nuint)key.Length, out nuint length, out IntPtr error);
        try
        {
            Check(error);
            Require(value != IntPtr.Zero, "Missing packed history metadata");
            return Copy(value, length, cap);
        }
        finally { if (value != IntPtr.Zero) Native.rocksdb_free(value); }
    }

    internal IEnumerable<(byte[] Key, byte[] Value)> Chunks(byte[] address, ulong lower, ulong upper, bool backwards, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using Cursor cursor = new(this, "Packed");
        byte[] key = new byte[28];
        address.CopyTo(key, 0);
        BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(20), backwards ? upper : lower);
        cursor.Before(key);
        if (!backwards)
        {
            if (!cursor.Valid) cursor.Seek(key);
            else
            {
                byte[] preceding = cursor.Key;
                Require(preceding.Length == 28, "Packed history key width");
                if (!preceding.AsSpan(0, 20).SequenceEqual(address)) cursor.Seek(key);
            }
        }
        while (cursor.Valid)
        {
            ct.ThrowIfCancellationRequested();
            byte[] current = cursor.Key;
            Require(current.Length == 28, "Packed history key width");
            if (!current.AsSpan(0, 20).SequenceEqual(address)) yield break;
            ulong first = BinaryPrimitives.ReadUInt64BigEndian(current.AsSpan(20));
            if (!backwards && first > upper) yield break;
            yield return (current, cursor.Value);
            if (backwards && first <= lower) yield break;
            cursor.Move(backwards);
        }
    }

    internal static void Require([DoesNotReturnIf(false)] bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }

    private static string ColumnName(IntPtr pointer)
    {
        Require(pointer != IntPtr.Zero, "Packed history column name pointer");
        for (int length = 0; length <= 7; length++)
            if (Marshal.ReadByte(pointer, length) == 0) return Marshal.PtrToStringUTF8(pointer, length) ?? throw new InvalidDataException("Packed column name is null");
        throw new InvalidDataException("Packed history column name width");
    }

    private static byte[] Copy(IntPtr pointer, nuint length, int cap)
    {
        Require(length <= (nuint)cap && (pointer != IntPtr.Zero || length == 0), "Packed history native value size/pointer");
        byte[] bytes = new byte[(int)length];
        if (bytes.Length != 0) Marshal.Copy(pointer, bytes, 0, bytes.Length);
        return bytes;
    }

    private static void Check(IntPtr error)
    {
        if (error == IntPtr.Zero) return;
        try { throw new IOException(Marshal.PtrToStringUTF8(error)); }
        finally { Native.rocksdb_free(error); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (IntPtr column in _columns.Values) Native.rocksdb_column_family_handle_destroy(column);
        _columns.Clear();
        if (_db != IntPtr.Zero) { Native.rocksdb_close(_db); _db = IntPtr.Zero; }
        if (_read != IntPtr.Zero) { Native.rocksdb_readoptions_destroy(_read); _read = IntPtr.Zero; }
        if (_options != IntPtr.Zero) { Native.rocksdb_options_destroy(_options); _options = IntPtr.Zero; }
        if (!_retainLogs)
        {
            try
            {
                _logs.Refresh();
                if (!_logs.Exists) return;
                if (_logs.LinkTarget is not null) throw new IOException("Owned native log directory was replaced by a link.");
                foreach (FileInfo file in _logs.EnumerateFiles()) file.Delete();
                _logs.Delete();
            }
            catch (IOException error) { System.Diagnostics.Trace.TraceWarning($"Packed history log cleanup failed at {_logs.FullName}: {error.Message}"); }
            catch (UnauthorizedAccessException error) { System.Diagnostics.Trace.TraceWarning($"Packed history log cleanup failed at {_logs.FullName}: {error.Message}"); }
        }
    }

    private sealed class Cursor : IDisposable
    {
        private readonly IntPtr _iterator;
        internal Cursor(PackedHistoryDb owner, string column)
        {
            _iterator = Native.rocksdb_create_iterator_cf(owner._db, owner._read, owner._columns[column]);
            Require(_iterator != IntPtr.Zero, "Packed history iterator");
        }
        internal bool Valid
        {
            get
            {
                bool valid = Native.rocksdb_iter_valid(_iterator) != 0;
                if (!valid) { Native.rocksdb_iter_get_error(_iterator, out IntPtr error); Check(error); }
                return valid;
            }
        }
        internal byte[] Key => Copy(Native.rocksdb_iter_key(_iterator, out nuint length), length, 28);
        internal byte[] Value => Copy(Native.rocksdb_iter_value(_iterator, out nuint length), length, 65536);
        internal void First() => Native.rocksdb_iter_seek_to_first(_iterator);
        internal void Seek(byte[] key) => Native.rocksdb_iter_seek(_iterator, key, (nuint)key.Length);
        internal void Before(byte[] key) => Native.rocksdb_iter_seek_for_prev(_iterator, key, (nuint)key.Length);
        internal void Move(bool backwards)
        {
            if (backwards) Native.rocksdb_iter_prev(_iterator);
            else Native.rocksdb_iter_next(_iterator);
        }
        public void Dispose() => Native.rocksdb_iter_destroy(_iterator);
    }

    private static class Native
    {
        private const string Library = "rocksdb";
        [DllImport(Library)] internal static extern IntPtr rocksdb_options_create();
        [DllImport(Library)] internal static extern void rocksdb_options_destroy(IntPtr p);
        [DllImport(Library)] internal static extern void rocksdb_options_set_db_log_dir(IntPtr p, string path);
        [DllImport(Library)] internal static extern void rocksdb_options_set_disable_auto_compactions(IntPtr p, int value);
        [DllImport(Library)] internal static extern void rocksdb_options_set_paranoid_checks(IntPtr p, int value);
        [DllImport(Library)] internal static extern void rocksdb_options_set_max_open_files(IntPtr p, int value);
        [DllImport(Library)] internal static extern IntPtr rocksdb_list_column_families(IntPtr options, string path, out nuint count, out IntPtr error);
        [DllImport(Library)] internal static extern void rocksdb_list_column_families_destroy(IntPtr list, nuint count);
        [DllImport(Library)] internal static extern IntPtr rocksdb_open_for_read_only_column_families(IntPtr options, string path, int count, IntPtr[] names, IntPtr[] columnOptions, [Out] IntPtr[] handles, byte errorIfWalExists, out IntPtr error);
        [DllImport(Library)] internal static extern void rocksdb_column_family_handle_destroy(IntPtr column);
        [DllImport(Library)] internal static extern void rocksdb_close(IntPtr db);
        [DllImport(Library)] internal static extern void rocksdb_free(IntPtr p);
        [DllImport(Library)] internal static extern IntPtr rocksdb_readoptions_create();
        [DllImport(Library)] internal static extern void rocksdb_readoptions_destroy(IntPtr p);
        [DllImport(Library)] internal static extern void rocksdb_readoptions_set_verify_checksums(IntPtr p, byte value);
        [DllImport(Library)] internal static extern void rocksdb_readoptions_set_fill_cache(IntPtr p, byte value);
        [DllImport(Library)] internal static extern IntPtr rocksdb_get_cf(IntPtr db, IntPtr read, IntPtr column, byte[] key, nuint keyLength, out nuint length, out IntPtr error);
        [DllImport(Library)] internal static extern IntPtr rocksdb_create_iterator_cf(IntPtr db, IntPtr read, IntPtr column);
        [DllImport(Library)] internal static extern void rocksdb_iter_seek_to_first(IntPtr iterator);
        [DllImport(Library)] internal static extern void rocksdb_iter_seek(IntPtr iterator, byte[] key, nuint length);
        [DllImport(Library)] internal static extern void rocksdb_iter_seek_for_prev(IntPtr iterator, byte[] key, nuint length);
        [DllImport(Library)] internal static extern byte rocksdb_iter_valid(IntPtr iterator);
        [DllImport(Library)] internal static extern IntPtr rocksdb_iter_key(IntPtr iterator, out nuint length);
        [DllImport(Library)] internal static extern IntPtr rocksdb_iter_value(IntPtr iterator, out nuint length);
        [DllImport(Library)] internal static extern void rocksdb_iter_next(IntPtr iterator);
        [DllImport(Library)] internal static extern void rocksdb_iter_prev(IntPtr iterator);
        [DllImport(Library)] internal static extern void rocksdb_iter_get_error(IntPtr iterator, out IntPtr error);
        [DllImport(Library)] internal static extern void rocksdb_iter_destroy(IntPtr iterator);
    }
}
