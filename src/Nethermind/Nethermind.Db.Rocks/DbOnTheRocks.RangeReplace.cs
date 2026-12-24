// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Nethermind.Core;
using Nethermind.RocksDbBindings;
using Nethermind.RocksDbBindings.Native;

namespace Nethermind.Db.Rocks;

public partial class DbOnTheRocks : IRangeReplaceableKeyValueStore
{
    private const string IngestDirectoryName = "ingest";

    /// <inheritdoc/>
    /// <remarks>
    /// The entries go to an SST file in the DB directory, so the ingest links the file instead of copying it. The commit
    /// writes a range tombstone, drops the files lying inside the range and ingests the file above the tombstone.
    /// </remarks>
    public ISortedRangeWriter StartRangeReplace(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive)
    {
        ObjectDisposedException.ThrowIf(_isDisposing, this);
        string directory = Path.Join(_instance.FullPath, IngestDirectoryName);
        Directory.CreateDirectory(directory);
        return new SstRangeWriter(this, Path.Join(directory, $"{Name}-{Guid.NewGuid():N}.sst"), firstKeyInclusive.ToArray(), lastKeyExclusive.ToArray());
    }

    private sealed class SstRangeWriter(DbOnTheRocks db, string path, byte[] firstKey, byte[] lastKeyExclusive) : ISortedRangeWriter
    {
        private SstFileWriter? _writer;

        public unsafe void Add(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            if (_writer is null)
            {
                _writer = new SstFileWriter(new EnvOptions(), db._instance.GetColumnFamilyOptions(db.Name) ?? new ColumnFamilyOptions());
                _writer.Open(path);
            }

            fixed (byte* keyPtr = key)
            fixed (byte* valuePtr = value)
            {
                sbyte* error = null;
                RocksDbNative.rocksdb_sstfilewriter_put((rocksdb_sstfilewriter_t*)_writer.Handle, (sbyte*)keyPtr, (nuint)key.Length, (sbyte*)valuePtr, (nuint)value.Length, &error);
                if (error is not null) throw new RocksDbNativeException((nint)error);
            }
        }

        public void Commit()
        {
            // An SST file cannot be empty, so a range without entries is only removed.
            _writer?.Finish();
            db.RemoveRange(firstKey, lastKeyExclusive);
            db.ReclaimRange(firstKey, lastKeyExclusive);
            if (_writer is null) return;

            IngestExternalFileOptions options = new IngestExternalFileOptions()
                .SetMoveFiles(true)
                .SetAllowGlobalSeqno(true)
                .SetAllowBlockingFlush(true);
            db._db.IngestExternalFiles([path], options, db._columnFamily);
        }

        public void Dispose()
        {
            _writer?.Dispose();
            _writer = null;
            File.Delete(path);
        }
    }
}
