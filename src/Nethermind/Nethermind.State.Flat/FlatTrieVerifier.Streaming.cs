// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Sync.Snap;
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
    /// The most leaves under a storage node found absent from the store and still served by the reader, rebuilt from flat.
    /// A node with no more leaves is not read: the reader would rebuild it from the slots the build hashed.
    /// </summary>
    private int _elidedStorageLeaves;

    /// <summary>Whether the reader was seen to rebuild a state leaf from its stub; until then a stub is checked through the reader.</summary>
    private int _stateStubsRebuilt;

    /// <summary>
    /// Verifies the state by rebuilding the tries from the flat columns in key order and comparing every node with the one
    /// stored at its path, so the trie is never walked node by node.
    /// </summary>
    /// <returns>Whether the state was verified; false when the layout gives no access to the stored nodes, and nothing was counted.</returns>
    /// <remarks>
    /// <para>
    /// The account key space is cut into <see cref="StreamPartitionCount"/> ranges built in parallel and joined into the
    /// root. Each flat account's storage is rebuilt from its flat slots and must hash to the account's storage root. A node
    /// the build hashes must be stored with that hash at its path, or be served with it by <paramref name="nodeReader"/>,
    /// which rebuilds a node its layout does not store. Nothing is read for a storage node whose leaves are within what the
    /// reader was already seen to rebuild, see <see cref="_elidedStorageLeaves"/>.
    /// </para>
    /// <para>
    /// Rebuilt tries that agree with the stores prove what the trie walk would: every flat entry is in the trie, every leaf
    /// is in flat, and every stored node on the way hashes to its parent's reference. A disagreement is counted by the walk
    /// instead: a storage trie that disagrees is co-iterated alone, and a state trie that disagrees anywhere has its
    /// accounts co-iterated whole, without their storage, which was verified already.
    /// </para>
    /// <para>
    /// The storage of a flat account is checked against the flat account's storage root, and its code against the flat
    /// account's code hash; once the state trie agrees, these are the trie account's.
    /// </para>
    /// </remarks>
    private bool TryVerifyStreaming(IPersistence.IPersistenceReader reader, IPersistence.IPersistenceReader nodeReader, Hash256 stateRoot, CancellationToken cancellationToken)
    {
        if (reader.IsPreimageMode || reader.GetMigrationCursor() is not null ||
            PersistenceTrieStoreAdapter.UnwrapOwnedReader(nodeReader) is not IStoredTrieNodeReader stored)
        {
            return false;
        }

        Volatile.Write(ref _elidedStorageLeaves, 0);
        Volatile.Write(ref _stateStubsRebuilt, 0);
        StreamContext context = new(this, reader, nodeReader, stored,
            new HashVerifyingTrieStore(new PersistenceReaderTrieStore(nodeReader, null), null, this), cancellationToken);

        StreamPartition[] partitions = new StreamPartition[StreamPartitionCount];
        RunParallel(StreamPartitionCount, partition => partitions[partition] = VerifyStreamPartition(partition, context), cancellationToken);
        if (_logger.IsInfo) _logger.Info($"Verify flat: rebuilt the storage of {Interlocked.Read(ref context.AccountsDone):N0} accounts from flat; {context.StorageWalks:N0} disagreed with the stored trie and were walked");

        if (JoinStateTrie(partitions, context, stateRoot))
        {
            long accounts = 0;
            foreach (StreamPartition partition in partitions) accounts += partition.Accounts;
            Interlocked.Add(ref _accountCount, accounts);
        }
        else
        {
            if (_logger.IsWarn) _logger.Warn("The state trie rebuilt from flat accounts differs from the stored one; comparing the accounts with the trie.");
            VisitorProgressTracker progressTracker = new("Verify flat accounts", _logManager, printNodes: false);
            VerifyHashedMode(reader, context.FallbackStore, stateRoot, storageWriter: null, progressTracker, cancellationToken);
            progressTracker.Finish();
        }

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
            Exception first = ex.Flatten().InnerExceptions.FirstOrDefault(static e => e is not OperationCanceledException)
                ?? ex.Flatten().InnerExceptions[0];
            ExceptionDispatchInfo.Capture(first).Throw();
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

        bool stateMatches = true;
        long accounts = 0;
        long slots = 0;
        Span<byte> accountRlp = stackalloc byte[StreamingTrieBuilder.MaxValueLength];
        using (IPersistence.IFlatIterator flatIter = context.Reader.CreateAccountIterator(startKey, endKey))
        {
            while (flatIter.MoveNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                accounts++;
                ValueHash256 accountKey = flatIter.CurrentKey;
                if (!AccountDecoder.Slim.TryDecodeStruct(flatIter.CurrentValue, out AccountStruct account))
                {
                    stateMatches = false;
                    continue;
                }

                if (stateMatches)
                {
                    int contentLength = AccountDecoder.Instance.GetContentLength(account);
                    int length = Rlp.LengthOfSequence(contentLength);
                    RlpWriter writer = RlpWriter.ContentWriter(accountRlp[..length]);
                    AccountDecoder.Instance.Encode(account, ref writer, contentLength);
                    stateMatches = stateBuilder.AddLeaf(accountKey, accountRlp[..length]);
                }

                if (_verifyCode && account.HasCode && !IsCodeValid(account.CodeHash, cancellationToken))
                {
                    Interlocked.Increment(ref _missingCode);
                }

                slots += VerifyStorageStreaming(storage, accountKey, account.StorageRoot);
            }
        }

        Interlocked.Add(ref _slotCount, slots);

        StreamPartition result = new() { Accounts = accounts, StateMatches = stateMatches };
        if (stateMatches) result.StateMatches = stateBuilder.TryFinish(out result.IsEmpty, out result.Top);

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
    /// <returns>The slots counted when the storage matches; zero when the walk counted them.</returns>
    private long VerifyStorageStreaming(StorageStream storage, in ValueHash256 accountKey, in ValueHash256 storageRoot)
    {
        StreamContext context = storage.Context;
        StorageBuild build = storageRoot == Keccak.EmptyTreeHash.ValueHash256
            ? CheckNoStorage(context.Reader, accountKey)
            : IsLargeStorage(context.Stored, accountKey, storage.Buffer)
                ? BuildStorageSplit(context, accountKey)
                : storage.Build(accountKey, ValueKeccak.Zero, ValueKeccak.MaxValue, endExclusive: false);

        if (build.Completed && (!build.HasZeroSlot || !build.AssumedElided) && build.Root == storageRoot)
        {
            return build.Slots;
        }

        Interlocked.Increment(ref context.StorageWalks);
        Hash256 account = new(accountKey);
        VerifyStorageHashed(new StorageVerificationJob(accountKey, account, new Hash256(storageRoot), IsPreimageMode: false), context.Reader, context.FallbackStore, context.CancellationToken);
        return 0;
    }

    /// <summary>Checks that an account with an empty storage root has no non-zero flat slot.</summary>
    private static StorageBuild CheckNoStorage(IPersistence.IPersistenceReader reader, in ValueHash256 accountKey)
    {
        using IPersistence.IFlatIterator flatIter = reader.CreateStorageIterator(accountKey, ValueKeccak.Zero, ValueKeccak.MaxValue);
        while (flatIter.MoveNext())
        {
            if (!IsZeroValue(flatIter.CurrentValue)) return default;
        }

        return new StorageBuild { Completed = true, Root = Keccak.EmptyTreeHash.ValueHash256 };
    }

    /// <summary>
    /// Whether the storage trie is large enough to build in parts: its stored root and every child of it are branches
    /// with all sixteen children.
    /// </summary>
    /// <remarks>The same size heuristic as <see cref="ShouldSplitStorage"/>, read from the store as it is.</remarks>
    private static bool IsLargeStorage(IStoredTrieNodeReader stored, in ValueHash256 accountKey, Span<byte> buffer)
    {
        int length = stored.CopyStoredStorageNode(accountKey, TreePath.Empty, buffer);
        if (length <= 0 || !IsFullBranch(buffer[..length], hashedChildrenOnly: true)) return false;

        for (int i = 0; i < 16; i++)
        {
            length = stored.CopyStoredStorageNode(accountKey, TreePath.Empty.Append(i), buffer);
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
    private static StorageBuild BuildStorageSplit(StreamContext context, ValueHash256 accountKey)
    {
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

            StorageStream stream = new(context);
            parts[part] = stream.Build(accountKey, start, end, endExclusive: part < StorageSplitCount - 1, finishRoot: false, out tops[part]);
        }, context.CancellationToken);

        StorageBuild joined = new() { Completed = true };
        StorageStream joinStream = new(context);
        StreamingTrieBuilder joiner = joinStream.Begin(accountKey);
        for (int part = 0; part < StorageSplitCount; part++)
        {
            ref StorageBuild build = ref parts[part];
            joined.Slots += build.Slots;
            joined.HasZeroSlot |= build.HasZeroSlot;
            joined.AssumedElided |= build.AssumedElided;
            if (!build.Completed || (!build.IsEmpty && !joiner.Add(tops[part]))) return default;
        }

        joined.Completed = joiner.TryFinishRoot(out joined.Root);
        joined.AssumedElided |= joinStream.Sink.AssumedElided;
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

    /// <summary>Records that the reader rebuilt a storage node with <paramref name="leaves"/> leaves that is not stored.</summary>
    private void RecordElidedStorageNode(long leaves)
    {
        int current = Volatile.Read(ref _elidedStorageLeaves);
        while (leaves > current)
        {
            int seen = Interlocked.CompareExchange(ref _elidedStorageLeaves, (int)Math.Min(leaves, int.MaxValue), current);
            if (seen == current) return;
            current = seen;
        }
    }

    private sealed class StreamContext(
        FlatTrieVerifier owner,
        IPersistence.IPersistenceReader reader,
        IPersistence.IPersistenceReader nodeReader,
        IStoredTrieNodeReader stored,
        IScopedTrieStore fallbackStore,
        CancellationToken cancellationToken)
    {
        public FlatTrieVerifier Owner { get; } = owner;
        public IPersistence.IPersistenceReader Reader { get; } = reader;
        public IPersistence.IPersistenceReader NodeReader { get; } = nodeReader;
        public IStoredTrieNodeReader Stored { get; } = stored;
        public IScopedTrieStore FallbackStore { get; } = fallbackStore;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public int PartitionsDone;
        public long AccountsDone;
        public long StorageWalks;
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

        /// <summary>Whether a flat slot holds zero, which is not in the trie and stops the reader from rebuilding a node over it.</summary>
        public bool HasZeroSlot;

        /// <summary>Whether a node was taken as rebuilt by the reader without reading it.</summary>
        public bool AssumedElided;
    }

    /// <summary>A storage trie builder and its sink, reused across the accounts of one thread.</summary>
    private sealed class StorageStream(StreamContext context)
    {
        private readonly StreamingTrieBuilder _builder = new();

        public StreamContext Context { get; } = context;
        public StorageNodeSink Sink { get; } = new(context);
        public byte[] Buffer => Sink.Buffer;

        public StreamingTrieBuilder Begin(in ValueHash256 accountKey)
        {
            Sink.Reset(accountKey);
            _builder.Reset(Sink);
            return _builder;
        }

        public StorageBuild Build(in ValueHash256 accountKey, in ValueHash256 start, in ValueHash256 end, bool endExclusive) =>
            Build(accountKey, start, end, endExclusive, finishRoot: true, out _);

        /// <summary>Builds the storage trie of the flat slots in <c>[start, end]</c>, or <c>[start, end)</c> when <paramref name="endExclusive"/>.</summary>
        /// <param name="finishRoot">Whether to encode the root; otherwise <paramref name="top"/> is what a joining builder adds.</param>
        public StorageBuild Build(in ValueHash256 accountKey, in ValueHash256 start, in ValueHash256 end, bool endExclusive, bool finishRoot, out StreamingTrieBuilder.Entry top)
        {
            top = default;
            StreamingTrieBuilder builder = Begin(accountKey);
            StorageBuild build = default;
            using (IPersistence.IFlatIterator flatIter = Context.Reader.CreateStorageIterator(accountKey, start, end))
            {
                while (MoveNextFlat(flatIter, endExclusive, end))
                {
                    build.Slots++;
                    ReadOnlySpan<byte> value = flatIter.CurrentValue.WithoutLeadingZeros();
                    if (value.IsEmpty)
                    {
                        build.HasZeroSlot = true;
                        continue;
                    }

                    if (!builder.AddSlot(flatIter.CurrentKey, value)) return build;
                }
            }

            build.Completed = finishRoot
                ? builder.TryFinishRoot(out build.Root)
                : builder.TryFinish(out build.IsEmpty, out top);
            build.AssumedElided = Sink.AssumedElided;
            return build;
        }
    }

    /// <summary>Compares the storage trie nodes a build hashes with the ones stored for one account.</summary>
    private sealed class StorageNodeSink(StreamContext context) : StreamingTrieBuilder.ISink
    {
        private ValueHash256 _account;

        public byte[] Buffer { get; } = new byte[StoredNodeBufferLength];
        public bool AssumedElided { get; private set; }

        public void Reset(in ValueHash256 account)
        {
            _account = account;
            AssumedElided = false;
        }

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
            if (leaves <= Volatile.Read(ref context.Owner._elidedStorageLeaves))
            {
                AssumedElided = true;
                return true;
            }

            int length = context.Stored.CopyStoredStorageNode(_account, path, Buffer);
            if (length > 0 && ValueKeccak.Compute(Buffer.AsSpan(0, length)) == hash) return true;
            if (!ReaderServes(context.NodeReader, _account, path, hash)) return false;

            if (length == IStoredTrieNodeReader.NotStored) context.Owner.RecordElidedStorageNode(leaves);
            return true;
        }

        private static bool ReaderServes(IPersistence.IPersistenceReader reader, in ValueHash256 account, in TreePath path, in ValueHash256 hash)
        {
            ValueHash256 served = default;
            bool found = reader.TryLoadStorageRlp(account, path, hash, ReadFlags.None,
                static (rlp, result) => result[0] = ValueKeccak.Compute(rlp), new Span<ValueHash256>(ref served));
            return found && served == hash;
        }
    }

    /// <summary>
    /// Completes state trie leaves with the key bytes the flat account key lacks, read from the node stored at the leaf's
    /// path, and compares the state trie nodes a build hashes with the stored ones.
    /// </summary>
    /// <remarks>
    /// A flat account key keeps the first 20 bytes of the account hash. The stored leaf, or the stub a layout keeps in its
    /// place, holds the rest. A stub carries no hash: once the reader has rebuilt one leaf from its stub, which only a layout
    /// with state stubs does, every stub is taken as rebuilt from its flat account, as the build does.
    /// </remarks>
    private sealed class StateNodeSink(StreamContext context) : StreamingTrieBuilder.ISink
    {
        private const int FlatKeyLength = 20;
        private const int StubLeaf = -1;

        private readonly byte[] _buffer = new byte[StoredNodeBufferLength];

        /// <summary>The length of the stored leaf the last <see cref="WriteLeaf"/> read, or <see cref="StubLeaf"/>.</summary>
        private int _leafLength;

        [SkipLocalsInit]
        public int WriteLeaf(in StreamingTrieBuilder.Entry leaf, in TreePath path, Span<byte> destination)
        {
            int length = context.Stored.CopyStoredStateNode(path, _buffer);
            ReadOnlySpan<byte> stored = length > 0 ? _buffer.AsSpan(0, length) : default;
            ValueHash256 key = leaf.Key;
            if (StateLeafElision.IsStub(stored))
            {
                stored[1..].CopyTo(key.BytesAsSpan[FlatKeyLength..]);
                _leafLength = StubLeaf;
            }
            else if (StorageLeafElision.IsLeaf(stored))
            {
                key = StateLeafElision.FullKey(path, stored);
                if (!key.Bytes[..FlatKeyLength].SequenceEqual(leaf.Key.Bytes[..FlatKeyLength])) return -1;
                _leafLength = length;
            }
            else
            {
                return -1;
            }

            Span<byte> nibbles = stackalloc byte[64];
            int count = 64 - path.Length;
            StreamingTrieBuilder.CopyNibbles(key, path.Length, 64, nibbles);
            return NodeRlp.WriteLeaf(nibbles[..count], leaf.LeafValue, destination);
        }

        public bool OnNode(in TreePath path, ReadOnlySpan<byte> rlp, in ValueHash256 hash, bool isLeaf, long leaves)
        {
            if (isLeaf)
            {
                if (_leafLength == StubLeaf)
                {
                    if (Volatile.Read(ref context.Owner._stateStubsRebuilt) != 0) return true;
                    if (!ReaderServes(context.NodeReader, path, hash)) return false;
                    Volatile.Write(ref context.Owner._stateStubsRebuilt, 1);
                    return true;
                }

                return ValueKeccak.Compute(_buffer.AsSpan(0, _leafLength)) == hash || ReaderServes(context.NodeReader, path, hash);
            }

            int length = context.Stored.CopyStoredStateNode(path, _buffer);
            return (length > 0 && ValueKeccak.Compute(_buffer.AsSpan(0, length)) == hash) || ReaderServes(context.NodeReader, path, hash);
        }

        private static bool ReaderServes(IPersistence.IPersistenceReader reader, in TreePath path, in ValueHash256 hash)
        {
            ValueHash256 served = default;
            bool found = reader.TryLoadStateRlp(path, hash, ReadFlags.None,
                static (rlp, result) => result[0] = ValueKeccak.Compute(rlp), new Span<ValueHash256>(ref served));
            return found && served == hash;
        }
    }
}
