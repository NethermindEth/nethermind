// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Logging;
using Testably.Abstractions;
using static Nethermind.BeaconChain.Test.Types.SignedBeaconBlockBuilders;

namespace Nethermind.BeaconChain.Test.Storage;

public class BeaconChainStoreTests
{
    [Test]
    public void State_range_reads_across_chunks_without_loading_unrelated_chunks()
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(db);
        const int chunkSize = 4 * 1024 * 1024;
        byte[] state = new byte[2 * chunkSize + 1];
        state[chunkSize - 1] = 42;
        state[chunkSize] = 43;
        store.PutState(Hash256.Zero, state);
        byte[] key = new byte[Hash256.Size + sizeof(uint)];
        key[^1] = 2;
        db.GetColumnDb(BeaconChainDbColumns.States).Remove(key);

        byte[] result = new byte[2];
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.TryGetStateRange(Hash256.Zero, chunkSize - 1, result), Is.True);
        Assert.That(result, Is.EqualTo(new byte[] { 42, 43 }));
        Assert.That(store.TryGetStateRange(Hash256.Zero, state.Length - 1, result.AsSpan(0, 1)), Is.False);
        Assert.That(store.TryGetStateRange(Hash256.Zero, state.Length, result), Is.False);
    }

    [Test]
    public void Canonical_slot_iteration_filters_other_key_lengths_and_includes_max_slot([Values] bool sorted, [Values] bool reverse)
    {
        using CountingStatesColumnsDb db = new(sorted, BeaconChainDbColumns.BlockIndex);
        AssertCanonicalSlotIteration(db, reverse);
    }

    [Test]
    public void Canonical_slot_iteration_obeys_rocksdb_bounds([Values] bool reverse)
    {
        using TempPath path = TempPath.GetTempDirectory();
        DbConfig config = new();
        RocksDbConfigFactory configs = new(config, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
        using HyperClockCacheWrapper cache = new();
        RocksDbFactory factory = new(configs, config, cache, new RealFileSystem(), LimboLogs.Instance, path.Path);
        using IColumnsDb<BeaconChainDbColumns> db = factory.CreateColumnsDb<BeaconChainDbColumns>(new DbSettings("BeaconChain", "canonical"));
        AssertCanonicalSlotIteration(db, reverse);
    }

    private static void AssertCanonicalSlotIteration(IColumnsDb<BeaconChainDbColumns> db, bool reverse)
    {
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(db);
        foreach (ulong slot in new ulong[] { 0, 10, 1_000_000, ulong.MaxValue })
            store.SetCanonicalRoot(slot, Hash256.Zero);
        byte[] middle = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(middle, 500_000);
        IDb index = db.GetColumnDb(BeaconChainDbColumns.BlockIndex);
        index.Set(middle[..7], [1]);
        index.Set([.. middle, 1], [1]);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        ulong[] expected = [10, 1_000_000, ulong.MaxValue];
        Assert.That(store.EnumerateCanonicalSlots(10, ulong.MaxValue, reverse: reverse), Is.EqualTo(reverse ? expected.Reverse() : expected));
        Assert.That(store.EnumerateCanonicalSlots(0, 0, reverse: reverse), Is.EqualTo((ulong[])[0]));
        Assert.That(store.EnumerateCanonicalSlots(11, 999_999, reverse: reverse), Is.Empty);
        Assert.That(store.EnumerateCanonicalSlots(11, 10, reverse: reverse), Is.Empty);
        Assert.Throws<OperationCanceledException>(() => store.EnumerateCanonicalSlots(0, ulong.MaxValue, new CancellationToken(true), reverse).ToArray());
    }

    [Test]
    public void Round_trips_blocks_canonical_index_chunked_states_metadata_and_anchor()
    {
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>());
        Hash256 blockRoot = new(Bytes.FromHexString("0x1111111111111111111111111111111111111111111111111111111111111111"));
        Hash256 missingRoot = new(Bytes.FromHexString("0x2222222222222222222222222222222222222222222222222222222222222222"));

        SignedBeaconBlock block = CreateMinimalBlock(12_345_678);
        store.PutBlock(blockRoot, block);

        store.SetCanonicalRoot(12_345_678, blockRoot);

        // ~10 MB forces three 4 MB chunks; random data also exercises barely-compressible chunks.
        byte[] stateSsz = new byte[10 * 1024 * 1024 + 17];
        new Random(42).NextBytes(stateSsz);
        store.PutState(blockRoot, stateSsz);

        store.PutMetadata("probe", [1]);
        store.SetAnchor(blockRoot, 12_345_678);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(store.TryGetForkedBlock(blockRoot, out ForkedSignedBeaconBlock? readBlock), Is.True);
        Assert.That(SignedBeaconBlock.Encode(((ForkedSignedBeaconBlock.OfFulu)readBlock!).Block), Is.EqualTo(SignedBeaconBlock.Encode(block)));
        Assert.That(store.TryGetForkedBlock(missingRoot, out _), Is.False);
        Assert.That(store.HasBlock(blockRoot), Is.True);
        Assert.That(store.HasBlock(missingRoot), Is.False);

        Assert.That(store.TryGetCanonicalRoot(12_345_678, out Hash256? canonicalRoot), Is.True);
        Assert.That(canonicalRoot, Is.EqualTo(blockRoot));
        Assert.That(store.TryGetCanonicalRoot(1, out _), Is.False);

        Assert.That(store.TryGetState(blockRoot, out byte[]? readState), Is.True);
        Assert.That(readState, Is.EqualTo(stateSsz));
        Assert.That(store.TryGetState(missingRoot, out _), Is.False);

        Assert.That(store.GetMetadata("probe"), Is.EqualTo(new byte[] { 1 }));
        Assert.That(store.GetMetadata("missing"), Is.Null);

        Assert.That(store.TryGetAnchor(out Hash256? anchorRoot, out ulong anchorSlot), Is.True);
        Assert.That(anchorRoot, Is.EqualTo(blockRoot));
        Assert.That(anchorSlot, Is.EqualTo(12_345_678ul));
    }

    [TestCase(0u, 0ul, TestName = "No chunks and no bytes")]
    [TestCase(0u, 100ul, TestName = "No chunks for a non-empty state")]
    [TestCase(1u, 5ul * 1024 * 1024, TestName = "Fewer chunks than the length needs")]
    [TestCase(1u, 0ul, TestName = "A chunk for an empty state")]
    [TestCase(1u, ulong.MaxValue, TestName = "A length no array can hold")]
    [TestCase(256u, 1024ul * 1024 * 1024 + 4 * 1024 * 1024, TestName = "A consistent length above the cap")]
    [TestCase(513u, 2ul * 1024 * 1024 * 1024 + 1, TestName = "A consistent length above int.MaxValue")]
    public void A_state_manifest_that_disagrees_with_itself_is_not_a_state(uint chunkCount, ulong length)
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(db);
        byte[] manifest = new byte[sizeof(uint) + sizeof(ulong)];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(manifest, chunkCount);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(manifest.AsSpan(sizeof(uint)), length);
        db.GetColumnDb(BeaconChainDbColumns.States).Set(BlockRoot.Bytes, manifest);

        Assert.That(store.TryGetState(BlockRoot, out _), Is.False);
    }

    [Test]
    public void A_state_longer_than_a_stored_state_may_be_is_refused_before_anything_is_written()
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(db);
        byte[] oversized = new byte[1024 * 1024 * 1024 + 1];

        Assert.That(() => store.PutState(BlockRoot, oversized), Throws.TypeOf<ArgumentException>().With.Message.Contains(oversized.Length.ToString()));
        Assert.That(db.GetColumnDb(BeaconChainDbColumns.States).GetAll(), Is.Empty, "a state that could never be read back must leave no chunks behind");
    }

    [Test]
    public void A_block_record_that_claims_an_oversized_decompressed_length_is_not_read()
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(db);
        // Raw snappy header declaring 100 MiB of output, with no body.
        db.GetColumnDb(BeaconChainDbColumns.Blocks).Set(BlockRoot.Bytes, [0x80, 0x80, 0x80, 0x32]);

        Assert.That(store.TryGetForkedBlock(BlockRoot, out _), Is.False);
    }

    [Test]
    public void An_unversioned_database_is_stamped_with_the_current_schema_version()
    {
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>());
        Assert.That(store.TryGetSchemaVersion(out _), Is.False);

        store.EnsureSchemaVersion();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.TryGetSchemaVersion(out uint version), Is.True);
            Assert.That(version, Is.EqualTo(BeaconChainStore.CurrentSchemaVersion));
        }
    }

    [Test]
    public void A_database_from_another_schema_version_is_refused_and_left_unstamped(
        [Values(0u, 1u, 2u, 3u, 4u, 5u, 6u, BeaconChainStore.CurrentSchemaVersion + 1)] uint unsupported)
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(db);
        store.SetSchemaVersion(unsupported);
        db.GetColumnDb(BeaconChainDbColumns.Blocks).Set(BlockRoot.Bytes, [0xff]);

        Assert.That(store.EnsureSchemaVersion, Throws.InvalidOperationException.With.Message.Contains("delete the beaconChain database"));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(store.TryGetSchemaVersion(out uint version), Is.True);
        Assert.That(version, Is.EqualTo(unsupported), "a refused database must not be restamped as one this build can read");
        Assert.That(db.GetColumnDb(BeaconChainDbColumns.Blocks).Get(BlockRoot.Bytes), Is.EqualTo(new byte[] { 0xff }));
        Assert.That(db.GetColumnDb(BeaconChainDbColumns.BlockIndex).GetAllKeys(), Is.Empty);
        Assert.That(db.GetColumnDb(BeaconChainDbColumns.StateSlotIndex).GetAllKeys(), Is.Empty);
    }

    [Test]
    public void A_populated_database_without_a_valid_stamp_is_refused_and_left_unchanged([Values] bool malformed)
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(db);
        byte[]? stamp = malformed ? [1, 2, 3] : null;
        if (stamp is not null) store.PutMetadata(BeaconChainMetadataKeys.SchemaVersion, stamp);
        db.GetColumnDb(BeaconChainDbColumns.Blocks).Set(BlockRoot.Bytes, [0xff]);

        Assert.That(store.EnsureSchemaVersion, Throws.InvalidOperationException.With.Message.Contains("delete the beaconChain database"));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(store.GetMetadata(BeaconChainMetadataKeys.SchemaVersion), Is.EqualTo(stamp));
        Assert.That(db.GetColumnDb(BeaconChainDbColumns.Blocks).Get(BlockRoot.Bytes), Is.EqualTo(new byte[] { 0xff }));
        Assert.That(db.GetColumnDb(BeaconChainDbColumns.BlockIndex).GetAllKeys(), Is.Empty);
        Assert.That(db.GetColumnDb(BeaconChainDbColumns.StateSlotIndex).GetAllKeys(), Is.Empty);
    }

    [Test]
    public void A_current_database_is_accepted_without_rebuilding_its_indexes()
    {
        using CountingStatesColumnsDb db = new(sorted: true);
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(db);
        store.SetSchemaVersion(BeaconChainStore.CurrentSchemaVersion);
        db.States.Set([1], [1]);
        db.GetColumnDb(BeaconChainDbColumns.Blocks).Set(BlockRoot.Bytes, [0xff]);

        Assert.That(store.EnsureSchemaVersion, Throws.Nothing);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(db.States.KeysRead, Is.Zero, "opening the current schema does not enumerate stored state keys");
        Assert.That(store.TryGetSchemaVersion(out uint version) ? version : (uint?)null, Is.EqualTo(BeaconChainStore.CurrentSchemaVersion));
        Assert.That(db.GetColumnDb(BeaconChainDbColumns.Blocks).Get(BlockRoot.Bytes), Is.EqualTo(new byte[] { 0xff }));
        Assert.That(db.GetColumnDb(BeaconChainDbColumns.BlockIndex).GetAllKeys(), Is.Empty);
        Assert.That(db.GetColumnDb(BeaconChainDbColumns.StateSlotIndex).GetAllKeys(), Is.Empty);
    }

    private static readonly Hash256 BlockRoot = new(Bytes.FromHexString("0x3333333333333333333333333333333333333333333333333333333333333333"));

    [Test]
    public void Fulu_and_gloas_blocks_read_back_in_the_shape_of_the_fork_their_slot_belongs_to()
    {
        BeaconChainStore store = new(new MemColumnsDb<BeaconChainDbColumns>(), Sepolia);
        Hash256 fuluRoot = new(Bytes.FromHexString("0x4444444444444444444444444444444444444444444444444444444444444444"));
        SignedBeaconBlock fulu = CreateMinimalBlock(FirstGloasSlot - 1);
        // The children index must follow the block's parent_root, not the bid's parent_block_root, which an unvalidated block such as an anchor may set differently.
        SignedBeaconBlockGloas gloas = CreateMinimalGloasBlock(FirstGloasSlot, parentRoot: fuluRoot, bidParentRoot: Keccak.OfAnEmptyString);

        store.PutBlock(fuluRoot, fulu);
        store.PutForkedBlock(BlockRoot, new ForkedSignedBeaconBlock.OfGloas(gloas));

        ForkedSignedBeaconBlock? readFulu;
        ForkedSignedBeaconBlock? readGloas;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.TryGetForkedBlock(fuluRoot, out readFulu), Is.True);
            Assert.That(store.TryGetForkedBlock(BlockRoot, out readGloas), Is.True);
            Assert.That(readFulu, Is.TypeOf<ForkedSignedBeaconBlock.OfFulu>());
            Assert.That(readGloas, Is.TypeOf<ForkedSignedBeaconBlock.OfGloas>());
        }
        bool hasChildren = store.TryGetChildren(fuluRoot, out Hash256[] children, out _);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(SignedBeaconBlock.Encode(((ForkedSignedBeaconBlock.OfFulu)readFulu!).Block), Is.EqualTo(SignedBeaconBlock.Encode(fulu)));
        Assert.That(SignedBeaconBlockGloas.Encode(((ForkedSignedBeaconBlock.OfGloas)readGloas!).Block), Is.EqualTo(SignedBeaconBlockGloas.Encode(gloas)));
        Assert.That(hasChildren, Is.True);
        Assert.That(children, Is.EqualTo(new[] { BlockRoot }));
    }

    [Test]
    public void The_fulu_typed_write_refuses_a_block_at_a_gloas_slot_by_name_and_stores_nothing()
    {
        BeaconChainStore store = new(new MemColumnsDb<BeaconChainDbColumns>(), Sepolia);

        Assert.That(() => store.PutBlock(BlockRoot, CreateMinimalBlock(FirstGloasSlot)),
            Throws.InvalidOperationException.With.Message.Contains(nameof(BeaconChainStore.PutForkedBlock)));
        Assert.That(store.HasBlock(BlockRoot), Is.False);
    }

    [Test]
    public void The_forked_write_refuses_a_shape_that_would_read_back_as_another_fork()
    {
        BeaconChainStore store = new(new MemColumnsDb<BeaconChainDbColumns>(), Sepolia);

        Assert.That(() => store.PutForkedBlock(BlockRoot, new ForkedSignedBeaconBlock.OfFulu(CreateMinimalBlock(FirstGloasSlot))),
            Throws.TypeOf<BeaconStateException>());
        Assert.That(store.HasBlock(BlockRoot), Is.False);
    }

    // Without a spec, no Gloas schedule is known; slots decode as Fulu.
    [Test]
    public void Without_a_spec_every_block_is_the_fulu_shape_and_a_gloas_block_is_refused()
    {
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>());
        SignedBeaconBlock fulu = CreateMinimalBlock(FirstGloasSlot);

        store.PutBlock(BlockRoot, fulu);

        Assert.That(store.TryGetForkedBlock(BlockRoot, out ForkedSignedBeaconBlock? forked), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SignedBeaconBlock.Encode(((ForkedSignedBeaconBlock.OfFulu)forked!).Block), Is.EqualTo(SignedBeaconBlock.Encode(fulu)));
            Assert.That(forked, Is.TypeOf<ForkedSignedBeaconBlock.OfFulu>());
        }

        Assert.That(() => store.PutForkedBlock(BlockRoot, new ForkedSignedBeaconBlock.OfGloas(CreateMinimalGloasBlock(FirstGloasSlot))),
            Throws.InvalidOperationException, "a Gloas block stored without a spec would read back as the Fulu shape");
    }
}
