// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Persistence;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using Nethermind.Trie.Pruning;

namespace Nethermind.State.Flat;

public partial class FlatTrieVerifier
{
    private const int StreamPartitionCount = 256;
    private const int StorageSplitCount = 16;
    private const int StoredNodeBufferLength = 1024;

    /// <summary>
    /// Verifies the state by rebuilding the tries from the flat columns in key order and comparing every node with the one
    /// stored at its path, so the trie is never walked node by node.
    /// </summary>
    /// <returns>Whether the state was verified; false when the full trie walk is needed.</returns>
    /// <remarks>
    /// <para>
    /// The account key space is cut into <see cref="StreamPartitionCount"/> ranges built in parallel and joined into the
    /// root. Each flat account's storage is rebuilt from its flat slots and must hash to the account's storage root. A node
    /// the build references by hash must be stored with that hash at its path in <paramref name="nodeReader"/>.
    /// </para>
    /// <para>
    /// Rebuilt tries that agree with the stores prove what the trie walk would: every flat entry is in the trie, every leaf
    /// is in flat, and every stored node on the way hashes to its parent's reference. Storage diagnostics wait for
    /// the state root to match, since a stale flat account can point at an entirely unrelated storage trie.
    /// </para>
    /// <para>
    /// The storage of a flat account is checked against the flat account's storage root, and its code against the flat
    /// account's code hash; once the state trie agrees, these are the trie account's.
    /// </para>
    /// </remarks>
    private bool TryVerifyStreaming(IPersistence.IPersistenceReader reader, IPersistence.IPersistenceReader nodeReader, Hash256 stateRoot, CancellationToken cancellationToken)
    {
        if (reader.IsPreimageMode || reader.GetMigrationCursor() is not null) return false;

        StreamContext context = new(reader, nodeReader,
            new HashVerifyingTrieStore(new PersistenceReaderTrieStore(nodeReader, null), null, this), cancellationToken);

        StreamPartition[] partitions = new StreamPartition[StreamPartitionCount];
        RunParallel(StreamPartitionCount, partition =>
        {
            if (context.FallbackRequired) return;
            partitions[partition] = VerifyStreamPartition(partition, context);
            if (!partitions[partition].StateMatches) context.FallbackRequired = true;
        }, cancellationToken);
        bool tooManyWalks = context.StorageWalks > StorageChannelCapacity;
        if (context.FallbackRequired || !JoinStateTrie(partitions, context, stateRoot))
        {
            if (_logger.IsWarn) _logger.Warn(tooManyWalks
                ? "Too many pending storage checks. Checking accounts and storage against the trie."
                : "The state rebuilt from flat differs from the stored one. Checking accounts and storage against the trie.");
            ResetCounters(_verifyCode);
            return false;
        }

        foreach (string warning in context.CodeWarnings) _logger.Warn(warning);
        if (_logger.IsWarn && _missingCode > StorageChannelCapacity)
            _logger.Warn($"Only the first {StorageChannelCapacity} code verification failures are shown.");

        long accounts = 0;
        foreach (StreamPartition partition in partitions) accounts += partition.Accounts;
        Interlocked.Add(ref _accountCount, accounts);
        foreach (StorageVerificationJob job in context.PendingStorage)
        {
            cancellationToken.ThrowIfCancellationRequested();
            VerifyStorageHashed(job, reader, context.FallbackStore, cancellationToken);
        }

        if (_logger.IsInfo) _logger.Info($"Verify flat: rebuilt storage for {accounts:N0} accounts from flat and walked {context.StorageWalks:N0} storage tries");
        return true;
    }

    /// <summary>Runs <paramref name="body"/> for every index on the thread pool, rethrowing the first failure as itself.</summary>
    private static void RunParallel(int count, Action<int> body, CancellationToken cancellationToken)
    {
        try
        {
            Parallel.For(0, count, new ParallelOptions { CancellationToken = cancellationToken }, body);
        }
        catch (AggregateException ex)
        {
            AggregateException flattened = ex.Flatten();
            foreach (Exception error in flattened.InnerExceptions)
            {
                if (error is not OperationCanceledException) ExceptionDispatchInfo.Throw(error);
            }
            ExceptionDispatchInfo.Throw(flattened.InnerExceptions[0]);
        }
    }

    /// <summary>Verifies the storage of the flat accounts of one key range and builds their part of the state trie.</summary>
    private StreamPartition VerifyStreamPartition(int partition, StreamContext context)
    {
        CancellationToken cancellationToken = context.CancellationToken;
        (ValueHash256 startKey, ValueHash256 endKey) = StreamPartitionBounds(partition);

        StreamingTrieBuilder stateBuilder = new();
        stateBuilder.Reset(new StateNodeSink(context));
        StorageStream storage = new(context);

        long accounts = 0;
        long slots = 0;
        Span<byte> accountRlp = stackalloc byte[StreamingTrieBuilder.MaxValueLength];
        using (IPersistence.IFlatIterator flatIter = context.Reader.CreateAccountIterator(startKey, endKey))
        {
            while (flatIter.MoveNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (context.FallbackRequired) return default;
                accounts++;
                ValueHash256 accountKey = flatIter.CurrentKey;
                AccountStruct account;
                try
                {
                    if (!AccountDecoder.Slim.TryDecodeStruct(flatIter.CurrentValue, out account))
                        return default;
                }
                catch (RlpReaderException)
                {
                    // Only the trie walk can distinguish an extra flat row from a damaged matching account.
                    return default;
                }

                int contentLength = AccountDecoder.Instance.GetContentLength(account);
                int length = Rlp.LengthOfSequence(contentLength);
                RlpWriter writer = RlpWriter.ContentWriter(accountRlp[..length]);
                AccountDecoder.Instance.Encode(account, ref writer, contentLength);
                if (!stateBuilder.AddLeaf(accountKey, accountRlp[..length])) return default;

                if (_verifyCode && account.HasCode) VerifyCodeHash(account.CodeHash, cancellationToken, context);

                try
                {
                    slots += VerifyStorageStreaming(storage, accountKey, account.StorageRoot);
                }
                catch (Exception ex) when (ex is RlpReaderException or InvalidConfigurationException)
                {
                    // The flat iterator rejects a malformed slot, but the account leaf is not yet compared with the
                    // trie: only the trie walk can tell an extra flat account from damaged storage of a matching one.
                    return default;
                }
            }
        }

        Interlocked.Add(ref _slotCount, slots);

        StreamPartition result = new() { Accounts = accounts };
        result.StateMatches = stateBuilder.TryFinish(out result.IsEmpty, out result.Top);

        int done = Interlocked.Increment(ref context.PartitionsDone);
        if (done % (StreamPartitionCount / 16) == 0 && _logger.IsInfo)
        {
            _logger.Info($"Verify flat: {done}/{StreamPartitionCount} account ranges, {Interlocked.Add(ref context.AccountsDone, accounts):N0} accounts, {Interlocked.Read(ref _slotCount):N0} slots");
        }
        else
        {
            Interlocked.Add(ref context.AccountsDone, accounts);
        }

        return result;
    }

    /// <summary>Joins the state trie parts of every range into the root and compares it with <paramref name="stateRoot"/>.</summary>
    /// <returns>Whether every range and the nodes above them match the stored state trie.</returns>
    private static bool JoinStateTrie(StreamPartition[] partitions, StreamContext context, Hash256 stateRoot)
    {
        StreamingTrieBuilder joiner = new();
        joiner.Reset(new StateNodeSink(context));
        foreach (ref StreamPartition partition in partitions.AsSpan())
        {
            if (!partition.StateMatches) return false;
            if (!partition.IsEmpty && !joiner.Add(partition.Top)) return false;
        }

        return joiner.TryFinishRoot(out ValueHash256 root) && root == stateRoot.ValueHash256;
    }

    /// <summary>Verifies the storage of one flat account, counting a disagreement with the trie walk.</summary>
    /// <returns>The slots counted when the storage matches; zero when a walk is pending.</returns>
    private long VerifyStorageStreaming(StorageStream storage, in ValueHash256 accountKey, in ValueHash256 storageRoot)
    {
        StreamContext context = storage.Context;
        if (storageRoot == Keccak.EmptyTreeHash.ValueHash256)
        {
            StorageBuild empty = CheckNoStorage(context.Reader, accountKey, context.CancellationToken);
            if (empty.Completed) return empty.Slots;
        }
        else
        {
            Hash256 address = new(accountKey);
            int rootLength = CopyStoredNode(context.NodeReader, address, TreePath.Empty, storage.StoredRoot);
            StorageBuild build = IsLargeStorage(context.NodeReader, address, storage.StoredRoot.AsSpan(0, Math.Max(rootLength, 0)), storage.Buffer)
                ? BuildStorageSplit(storage, address, rootLength)
                : storage.Build(address, rootLength);
            if (build.Completed && build.Root == storageRoot) return build.Slots;
        }

        // Bound pending diagnostics even when an entire column is corrupt.
        if (Interlocked.Increment(ref context.StorageWalks) <= StorageChannelCapacity)
            context.PendingStorage.Enqueue(new StorageVerificationJob(accountKey, new Hash256(accountKey), new Hash256(storageRoot), IsPreimageMode: false));
        else
            context.FallbackRequired = true;
        return 0;
    }

    /// <summary>Checks that an account with an empty storage root has no non-zero flat slot.</summary>
    private static StorageBuild CheckNoStorage(IPersistence.IPersistenceReader reader, in ValueHash256 accountKey, CancellationToken cancellationToken)
    {
        using IPersistence.IFlatIterator flatIter = reader.CreateStorageIterator(accountKey, ValueKeccak.Zero, ValueKeccak.MaxValue);
        while (flatIter.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsZeroValue(flatIter.CurrentValue)) return default;
        }

        return new StorageBuild { Completed = true, Root = Keccak.EmptyTreeHash.ValueHash256 };
    }

    /// <summary>
    /// Whether the storage trie is large enough to build in parts: its stored root and every child of it are branches
    /// with all sixteen children.
    /// </summary>
    /// <remarks>Like <see cref="ShouldSplitStorage"/>, but also counts inline grandchildren.</remarks>
    private static bool IsLargeStorage(IPersistence.IPersistenceReader nodeReader, Hash256 address, ReadOnlySpan<byte> storedRoot, Span<byte> buffer)
    {
        if (!IsFullBranch(storedRoot, hashedChildrenOnly: true)) return false;

        for (int i = 0; i < 16; i++)
        {
            int length = CopyStoredNode(nodeReader, address, TreePath.Empty.Append(i), buffer);
            if (length <= 0 || !IsFullBranch(buffer[..length], hashedChildrenOnly: false)) return false;
        }

        return true;
    }

    /// <summary>Whether <paramref name="rlp"/> is a branch with all sixteen children, each a hash when <paramref name="hashedChildrenOnly"/>.</summary>
    private static bool IsFullBranch(ReadOnlySpan<byte> rlp, bool hashedChildrenOnly)
    {
        if (rlp.IsEmpty || rlp[0] < 0xf8) return false;
        int position = 1 + (rlp[0] - 0xf7);
        for (int i = 0; i < 16; i++)
        {
            if (position >= rlp.Length) return false;
            byte prefix = rlp[position];
            if (prefix == 0xa0) position += 1 + ValueHash256.MemorySize;
            else if (!hashedChildrenOnly && prefix is >= 0xc1 and <= 0xf7) position += 1 + (prefix - 0xc0);
            else return false;
        }

        return position < rlp.Length;
    }

    /// <summary>Builds the storage trie of a large account in <see cref="StorageSplitCount"/> slot ranges in parallel and joins them.</summary>
    /// <param name="storage">The stream that joins the ranges; its <see cref="StorageStream.StoredRoot"/> holds the stored root.</param>
    /// <param name="storedRootLength">The length <see cref="CopyStoredNode"/> returned for the root.</param>
    private static StorageBuild BuildStorageSplit(StorageStream storage, Hash256 address, int storedRootLength)
    {
        StreamContext context = storage.Context;
        StorageBuild[] parts = new StorageBuild[StorageSplitCount];
        StreamingTrieBuilder.Entry[] tops = new StreamingTrieBuilder.Entry[StorageSplitCount];
        RunParallel(StorageSplitCount, part =>
        {
            ValueHash256 start = default;
            start.BytesAsSpan[0] = (byte)(part << 4);
            ValueHash256 end = ValueKeccak.MaxValue;
            if (part < StorageSplitCount - 1)
            {
                end = default;
                end.BytesAsSpan[0] = (byte)((part + 1) << 4);
            }

            StorageStream stream = context.SplitStreams.TryDequeue(out StorageStream? pooled) ? pooled : new(context);
            try
            {
                parts[part] = stream.Build(address, start, end, endExclusive: part < StorageSplitCount - 1, finishRoot: false, StorageNodeSink.RootNotRead, out tops[part]);
            }
            finally
            {
                context.SplitStreams.Enqueue(stream);
            }
        }, context.CancellationToken);

        StorageBuild joined = new() { Completed = true };
        StreamingTrieBuilder joiner = storage.Begin(address, storedRootLength);
        for (int part = 0; part < StorageSplitCount; part++)
        {
            ref StorageBuild build = ref parts[part];
            joined.Slots += build.Slots;
            if (!build.Completed || (!build.IsEmpty && !joiner.Add(tops[part]))) return default;
        }

        joined.Completed = joiner.TryFinishRoot(out joined.Root);
        return joined;
    }

    /// <summary>The bounds of an account range, by the first byte of the account key; the end is exclusive.</summary>
    private static (ValueHash256 start, ValueHash256 end) StreamPartitionBounds(int partition)
    {
        ValueHash256 start = default;
        start.BytesAsSpan[0] = (byte)partition;
        if (partition == StreamPartitionCount - 1) return (start, ValueKeccak.MaxValue);

        ValueHash256 end = default;
        end.BytesAsSpan[0] = (byte)(partition + 1);
        return (start, end);
    }

    /// <summary>Copies the node stored at <paramref name="path"/> of the storage trie of <paramref name="address"/>, or of the state trie when null.</summary>
    /// <returns>The node length; zero or less when no node is stored there or it is longer than <paramref name="buffer"/>.</returns>
    private static int CopyStoredNode(IPersistence.IPersistenceReader reader, Hash256? address, in TreePath path, Span<byte> buffer)
    {
        int length = 0;
        _ = address is null
            ? reader.TryLoadStateRlp(path, ReadFlags.None, CopyStored.Action, new CopyStored(buffer, ref length))
            : reader.TryLoadStorageRlp(address, path, ReadFlags.None, CopyStored.Action, new CopyStored(buffer, ref length));
        return length;
    }

    private ref struct CopyStored(Span<byte> buffer, ref int length)
    {
        public static readonly ReadOnlySpanAction<byte, CopyStored> Action = static (rlp, copy) =>
        {
            if (rlp.Length > copy._buffer.Length) return;

            rlp.CopyTo(copy._buffer);
            copy._length = rlp.Length;
        };

        private readonly Span<byte> _buffer = buffer;
        private ref int _length = ref length;
    }

    /// <summary>Whether the node stored at <paramref name="path"/> of the storage trie of <paramref name="address"/>, or of the state trie when null, is <paramref name="expected"/>.</summary>
    /// <remarks>Compares in the read callback, so the stored node is not copied.</remarks>
    private static bool StoredNodeEquals(IPersistence.IPersistenceReader reader, Hash256? address, in TreePath path, ReadOnlySpan<byte> expected)
    {
        bool equal = false;
        _ = address is null
            ? reader.TryLoadStateRlp(path, ReadFlags.None, CompareStored.Action, new CompareStored(expected, ref equal))
            : reader.TryLoadStorageRlp(address, path, ReadFlags.None, CompareStored.Action, new CompareStored(expected, ref equal));
        return equal;
    }

    private ref struct CompareStored(ReadOnlySpan<byte> expected, ref bool equal)
    {
        public static readonly ReadOnlySpanAction<byte, CompareStored> Action = static (rlp, compare) =>
            compare._equal = rlp.SequenceEqual(compare._expected);

        private readonly ReadOnlySpan<byte> _expected = expected;
        private ref bool _equal = ref equal;
    }

    private sealed class StreamContext(
        IPersistence.IPersistenceReader reader,
        IPersistence.IPersistenceReader nodeReader,
        IScopedTrieStore fallbackStore,
        CancellationToken cancellationToken)
    {
        public IPersistence.IPersistenceReader Reader { get; } = reader;
        public IPersistence.IPersistenceReader NodeReader { get; } = nodeReader;
        public IScopedTrieStore FallbackStore { get; } = fallbackStore;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public int PartitionsDone;
        public long AccountsDone;
        public readonly ConcurrentQueue<StorageVerificationJob> PendingStorage = new();
        public int StorageWalks;
        public volatile bool FallbackRequired;
        public readonly ConcurrentQueue<string> CodeWarnings = new();

        /// <summary>The streams that build the parts of split storage, reused so a run keeps no more of them than run at once.</summary>
        public readonly ConcurrentQueue<StorageStream> SplitStreams = new();
    }

    private struct StreamPartition
    {
        public long Accounts;
        public bool StateMatches;
        public bool IsEmpty;
        public StreamingTrieBuilder.Entry Top;
    }

    private struct StorageBuild
    {
        /// <summary>Whether every node the build hashed matches the store; false when it stopped at one that does not.</summary>
        public bool Completed;
        public bool IsEmpty;
        public ValueHash256 Root;
        public long Slots;
    }

    /// <summary>A storage trie builder and its sink, reused across the accounts of one thread.</summary>
    private sealed class StorageStream(StreamContext context)
    {
        private readonly StreamingTrieBuilder _builder = new();

        public StreamContext Context { get; } = context;
        public StorageNodeSink Sink { get; } = new(context);
        public byte[] Buffer { get; } = new byte[StoredNodeBufferLength];
        public byte[] StoredRoot => Sink.StoredRoot;

        /// <param name="storedRootLength">The length of the stored root already copied into <see cref="StoredRoot"/>, or <see cref="StorageNodeSink.RootNotRead"/>.</param>
        public StreamingTrieBuilder Begin(Hash256 address, int storedRootLength = StorageNodeSink.RootNotRead)
        {
            Sink.Address = address;
            Sink.StoredRootLength = storedRootLength;
            _builder.Reset(Sink);
            return _builder;
        }

        /// <summary>Builds the whole storage trie of <paramref name="address"/>, whose stored root is already in <see cref="StoredRoot"/>.</summary>
        /// <param name="storedRootLength">The length <see cref="CopyStoredNode"/> returned for the root.</param>
        public StorageBuild Build(Hash256 address, int storedRootLength) =>
            Build(address, ValueKeccak.Zero, ValueKeccak.MaxValue, endExclusive: false, finishRoot: true, storedRootLength, out _);

        /// <summary>Builds the storage trie of the flat slots in <c>[start, end]</c>, or <c>[start, end)</c> when <paramref name="endExclusive"/>.</summary>
        /// <param name="finishRoot">Whether to encode the root; otherwise <paramref name="top"/> is what a joining builder adds.</param>
        /// <param name="storedRootLength">The length of the stored root already copied into <see cref="StoredRoot"/>, or <see cref="StorageNodeSink.RootNotRead"/>.</param>
        public StorageBuild Build(Hash256 address, in ValueHash256 start, in ValueHash256 end, bool endExclusive, bool finishRoot, int storedRootLength, out StreamingTrieBuilder.Entry top)
        {
            top = default;
            StreamingTrieBuilder builder = Begin(address, storedRootLength);
            StorageBuild build = default;
            using (IPersistence.IFlatIterator flatIter = Context.Reader.CreateStorageIterator(address.ValueHash256, start, end))
            {
                while (MoveNextFlat(flatIter, endExclusive, end))
                {
                    if ((build.Slots & 1023) == 0)
                    {
                        Context.CancellationToken.ThrowIfCancellationRequested();
                        if (Context.FallbackRequired) return build;
                    }
                    build.Slots++;
                    ReadOnlySpan<byte> value = flatIter.CurrentValue.WithoutLeadingZeros();
                    // A zero-valued slot is not in the trie.
                    if (value.IsEmpty) continue;

                    if (!builder.AddSlot(flatIter.CurrentKey, value)) return build;
                }
            }

            build.Completed = finishRoot
                ? builder.TryFinishRoot(out build.Root)
                : builder.TryFinish(out build.IsEmpty, out top);
            return build;
        }
    }

    /// <summary>Compares the storage trie nodes a build hashes with the ones stored for one account.</summary>
    private sealed class StorageNodeSink(StreamContext context) : StreamingTrieBuilder.ISink
    {
        public const int RootNotRead = int.MinValue;

        public Hash256 Address { get; set; } = null!;

        /// <summary>The root stored for <see cref="Address"/>, when the build read it before it started.</summary>
        public byte[] StoredRoot { get; } = new byte[StoredNodeBufferLength];

        /// <summary>The length <see cref="CopyStoredNode"/> returned for <see cref="StoredRoot"/>, or <see cref="RootNotRead"/>.</summary>
        public int StoredRootLength { get; set; } = RootNotRead;

        [SkipLocalsInit]
        public int WriteLeaf(in StreamingTrieBuilder.Entry leaf, in TreePath path, Span<byte> destination)
        {
            Span<byte> nibbles = stackalloc byte[64];
            int count = 64 - path.Length;
            StreamingTrieBuilder.CopyNibbles(leaf.Key, path.Length, 64, nibbles);
            return NodeRlp.WriteLeaf(nibbles[..count], leaf.LeafValue, destination);
        }

        public bool OnNode(in TreePath path, ReadOnlySpan<byte> rlp, in ValueHash256 hash, bool isLeaf, long leaves)
        {
            if (path.Length == 0 && StoredRootLength != RootNotRead)
                return StoredRootLength > 0 && StoredRoot.AsSpan(0, StoredRootLength).SequenceEqual(rlp);

            return StoredNodeEquals(context.NodeReader, Address, path, rlp);
        }
    }

    /// <summary>
    /// Completes state trie leaves with the key bytes the flat account key lacks, read from the leaf stored at the leaf's
    /// path, and compares the state trie nodes a build hashes with the stored ones.
    /// </summary>
    /// <remarks>A flat account key keeps the first 20 bytes of the account hash; the stored leaf holds the rest.</remarks>
    private sealed class StateNodeSink(StreamContext context) : StreamingTrieBuilder.ISink
    {
        private const int FlatKeyLength = 20;

        private readonly byte[] _buffer = new byte[StoredNodeBufferLength];

        /// <summary>The length of the stored leaf the last <see cref="WriteLeaf"/> read.</summary>
        private int _leafLength;

        [SkipLocalsInit]
        public int WriteLeaf(in StreamingTrieBuilder.Entry leaf, in TreePath path, Span<byte> destination)
        {
            int length = CopyStoredNode(context.NodeReader, null, path, _buffer);
            ReadOnlySpan<byte> stored = _buffer.AsSpan(0, length);
            if (!LeafRlp.IsLeaf(stored)) return -1;

            ValueHash256 key = LeafRlp.FullKey(path, stored);
            if (!key.Bytes[..FlatKeyLength].SequenceEqual(leaf.Key.Bytes[..FlatKeyLength])) return -1;
            _leafLength = length;

            Span<byte> nibbles = stackalloc byte[64];
            int count = 64 - path.Length;
            StreamingTrieBuilder.CopyNibbles(key, path.Length, 64, nibbles);
            return NodeRlp.WriteLeaf(nibbles[..count], leaf.LeafValue, destination);
        }

        public bool OnNode(in TreePath path, ReadOnlySpan<byte> rlp, in ValueHash256 hash, bool isLeaf, long leaves)
        {
            if (isLeaf) return _buffer.AsSpan(0, _leafLength).SequenceEqual(rlp);

            return StoredNodeEquals(context.NodeReader, null, path, rlp);
        }
    }
}
