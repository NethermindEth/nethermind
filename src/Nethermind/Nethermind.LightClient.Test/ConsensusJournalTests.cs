// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.LightClient.Consensus;

namespace Nethermind.LightClient.Test;

[TestFixture]
public class ConsensusJournalTests
{
    private string _directory = null!;
    private RecordingLogger _logger = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(OperatingSystem.IsWindows() ? "C:/Temp" : Path.GetTempPath(),
            "NethermindLightClientJournalTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _logger = new RecordingLogger();
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public async Task A_full_replayable_journal_compacts_before_append_and_remains_usable_after_restart()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientOptimisticUpdate first = AsOptimistic(ConsensusTests.Update(1, 2, 3, 1, participants: 1));
        store.Process(first, 3);
        await journal.AppendAsync(first, store, CancellationToken.None);
        List<(byte Kind, byte[] Data)> records = (List<(byte, byte[])>)typeof(ConsensusJournal)
            .GetField("_updates", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(journal)!;
        while (records.Count < 4096) records.Add(records[0]);
        LightClientOptimisticUpdate second = AsOptimistic(ConsensusTests.Update(1, 3, 4, 1, participants: 2));
        store.Process(second, 4);

        await journal.AppendAsync(second, store, CancellationToken.None);
        LightClientStore resumed = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(4, CancellationToken.None))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.HasSameAuthenticatedState(store), Is.True);
            Assert.That(records.Count, Is.LessThan(8));
            Assert.That(resumed.CurrentMaxParticipants, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task Participation_history_compacts_at_capacity_without_replaying_every_rotation()
    {
        BeaconChainSpec spec = ConsensusTests.Spec with { GloasForkEpoch = ulong.MaxValue };
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(spec, checkpoint, bootstrap, 1);
        ConsensusJournal journal = Journal(spec, checkpoint);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        for (byte period = 0; period < 4; period++)
        {
            ulong start = period == 0 ? 1 : (ulong)period * 8192;
            byte key = (byte)(period + 1);
            LightClientUpdate learning = ConsensusTests.Update(start, start + 1, start + 2, key, nextKey: (byte)(key + 1));
            store.Process(learning, start + 2);
            await journal.AppendAsync(learning, store, CancellationToken.None);
            foreach (int participants in new[] { 350, 400, 450, 512 })
            {
                ulong attested = start + (ulong)(participants - 340);
                LightClientOptimisticUpdate peak = AsOptimistic(ConsensusTests.Update(start, attested, attested + 1, key, participants));
                store.Process(peak, attested + 1);
                await journal.AppendAsync(peak, store, CancellationToken.None);
            }
            ulong boundary = (ulong)(period + 1) * 8192;
            LightClientFinalityUpdate rotation = AsFinality(ConsensusTests.Update(boundary, boundary + 1, boundary + 2, (byte)(key + 1)));
            store.Process(rotation, boundary + 2);
            await journal.AppendAsync(rotation, store, CancellationToken.None);
            journal = Journal(spec, checkpoint);
            LightClientStore resumed = (await journal.LoadAsync(boundary + 2, CancellationToken.None))!;
            Assert.That(resumed.HasSameAuthenticatedState(store), Is.True);
            store = resumed;
        }
        byte[] chain = await File.ReadAllBytesAsync(Directory.GetFiles(_directory, "*.chain").Single());
        int bootstrapLength = BinaryPrimitives.ReadInt32LittleEndian(chain.AsSpan(39));
        int count = BinaryPrimitives.ReadInt32LittleEndian(chain.AsSpan(43 + bootstrapLength));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.AsSpan(7, Hash256.Size).ToArray(), Is.EqualTo(checkpoint.Bytes.ToArray()));
            Assert.That(count, Is.EqualTo(24), "period rotation does not repeatedly replay the retained prefix");
            Assert.That(store.PreviousMaxParticipants, Is.EqualTo(512));
            Assert.That(store.CurrentMaxParticipants, Is.Zero);
        }

        List<(byte Kind, byte[] Data)> records = (List<(byte, byte[])>)typeof(ConsensusJournal)
            .GetField("_updates", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(journal)!;
        LightClientFinalityUpdate repeated = LightClientWireCodec.DecodeFinality(records[^1].Data, spec);
        store.Process(repeated, repeated.SignatureSlot);
        while (records.Count < 4096) records.Add(records[^1]);
        LightClientOptimisticUpdate latest = AsOptimistic(ConsensusTests.Update(32768, 32771, 32772, 5, participants: 512));
        store.Process(latest, latest.SignatureSlot);
        await journal.AppendAsync(latest, store, CancellationToken.None);
        LightClientStore compacted = (await Journal(spec, checkpoint).LoadAsync(latest.SignatureSlot, CancellationToken.None))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(compacted.HasSameAuthenticatedState(store), Is.True);
            Assert.That(records.Count, Is.LessThanOrEqualTo(10), "participation peaks older than the previous period are obsolete");
            Assert.That(_logger.Entries, Is.Empty);
        }
    }

    [Test]
    public async Task A_forced_journal_record_replays_the_optimistic_head_without_a_separate_head_file()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        foreach (LightClientUpdate update in new[]
        {
            ConsensusTests.Update(2, 3, 4, 1, nextKey: 2),
            ConsensusTests.Update(8192, 8193, 8194, 2, participants: 1, nextKey: 3),
        })
        {
            store.Process(update, update.SignatureSlot);
            await journal.AppendAsync(update, store, CancellationToken.None);
        }
        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(3));
        LightClientUpdate candidate = store.BestUpdate!;
        Assert.That(store.ForceUpdate(8195), Is.True);
        await journal.AppendForcedAsync(candidate, 8195, store, CancellationToken.None);
        Assert.That(Directory.GetFiles(_directory, "*.optimistic"), Is.Empty);
        string chainPath = Directory.GetFiles(_directory, "*.chain").Single();
        byte[] chain = await File.ReadAllBytesAsync(chainPath);

        journal = Journal(ConsensusTests.Spec, checkpoint);
        LightClientStore? resumed = await journal.LoadAsync(8195, CancellationToken.None);

        Assert.That(resumed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed!.Period, Is.EqualTo(1));
            Assert.That(resumed.FinalizedHeader.Beacon!.Slot, Is.EqualTo(2));
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(8192));
            Assert.That(resumed.NextSyncCommitteeKnown, Is.True);
            Assert.That(resumed.PreviousMaxParticipants, Is.EqualTo(342));
            Assert.That(resumed.CurrentMaxParticipants, Is.Zero);
            Assert.That(resumed.BestUpdate, Is.Null);
            Assert.That(await File.ReadAllBytesAsync(chainPath), Is.EqualTo(chain));
            Assert.That(_logger.Entries, Is.Empty);
        }
        LightClientOptimisticUpdate latest = AsOptimistic(ConsensusTests.Update(8192, 8196, 8197, 2));
        resumed!.Process(latest, latest.SignatureSlot);
        await journal.AppendAsync(latest, resumed, CancellationToken.None);
        LightClientStore? continued = await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(latest.SignatureSlot, CancellationToken.None);
        Assert.That(continued, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(continued!.HasSameAuthenticatedState(resumed), Is.True);
            Assert.That(_logger.Entries, Is.Empty);
        }
    }

    [Test]
    public async Task Forced_replay_uses_the_recorded_candidate_after_restart(
        [Values] bool keepCandidate, [Values] bool carriesCommittee)
    {
        BeaconChainSpec spec = ConsensusTests.Spec;
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(spec, checkpoint, bootstrap, 1);
        ConsensusJournal journal = Journal(spec, checkpoint);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        ConsensusTests.RepairClock clock = new(DateTimeOffset.FromUnixTimeSeconds((long)(spec.GenesisTime + 4 * spec.SecondsPerSlot)));
        using SemaphoreSlim gate = new(1, 1);
        int published = 0, stopped = 0;
        ConsensusSync.Processor Processor(LightClientStore current, ConsensusJournal currentJournal) =>
            new(current, currentJournal, spec, clock, gate, () => published++, () => stopped++, _logger, CancellationToken.None);

        LightClientUpdate strong = ConsensusTests.Update(1, 3, 4, 1, participants: 300);
        Assert.That(await Processor(store, journal).ProcessAsync(AsOptimistic(strong), CancellationToken.None), Is.True);
        if (!keepCandidate) File.Delete(Directory.GetFiles(_directory, "*.best").Single());
        journal = Journal(spec, checkpoint);
        store = (await journal.LoadAsync(6, CancellationToken.None))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.HasBestUpdate, Is.EqualTo(keepCandidate));
            Assert.That(store.CurrentMaxParticipants, Is.EqualTo(300));
        }

        clock.Advance(TimeSpan.FromSeconds(2 * spec.SecondsPerSlot));
        ConsensusSync.Processor processor = Processor(store, journal);
        LightClientUpdate weak = ConsensusTests.Update(1, 5, 6, 1, participants: 1, nextKey: carriesCommittee ? (byte)2 : null);
        if (carriesCommittee) await processor.ProcessAsync(weak, CancellationToken.None);
        else await processor.ProcessAsync(AsOptimistic(weak), CancellationToken.None);
        Assert.That(store.BestUpdate!.AttestedHeader!.Beacon!.Slot, Is.EqualTo(keepCandidate ? 3UL : 5UL));
        clock.Advance(TimeSpan.FromSeconds((8194 - 6) * spec.SecondsPerSlot));

        Assert.That(await processor.ForceUpdateAsync(CancellationToken.None), Is.True);

        ulong targetSlot = keepCandidate ? 3UL : 5UL;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(targetSlot));
            Assert.That(store.NextSyncCommitteeKnown, Is.EqualTo(!keepCandidate && carriesCommittee));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
            Assert.That(store.BestUpdate, Is.Null);
        }
        ulong replaySlot = 8194;
        if (!keepCandidate && carriesCommittee)
        {
            clock.Advance(TimeSpan.FromSeconds(2 * spec.SecondsPerSlot));
            LightClientUpdate nextPeriod = ConsensusTests.Update(8192, 8195, 8196, 2, nextKey: 3);
            await processor.ProcessAsync(nextPeriod, CancellationToken.None);
            Assert.That(store.Period, Is.EqualTo(1));
            replaySlot = 8196;
        }
        LightClientStore replay = (await Journal(spec, checkpoint).LoadAsync(replaySlot, CancellationToken.None))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replay.HasSameAuthenticatedState(store), Is.True);
            Assert.That(replay.BestUpdate, Is.Null);
            Assert.That(stopped, Is.Zero);
            Assert.That(published, Is.EqualTo(replaySlot == 8196 ? 4 : 3));
            string[] committeeEvents = _logger.Entries
                .Where(static entry => entry.Level == LogLevel.Information &&
                    (entry.Message.StartsWith("Verified next sync committee", StringComparison.Ordinal) ||
                     entry.Message.StartsWith("Sync committee rotated", StringComparison.Ordinal)))
                .Select(static entry => entry.Message).ToArray();
            Assert.That(committeeEvents, Is.EqualTo(!keepCandidate && carriesCommittee
                ? new[] { "Verified next sync committee for period 1", "Sync committee rotated from period 0 to 1", "Verified next sync committee for period 2" }
                : Array.Empty<string>()));
            Assert.That(gate.CurrentCount, Is.EqualTo(1));
            Assert.That(_logger.Entries.Where(entry => entry.Level >= LogLevel.Warning), Is.EqualTo(new[]
            {
                (LogLevel.Warning, "Advanced sync committee without finality after the update timeout; finalized RPC head remains unchanged", (Exception?)null),
            }));
        }
    }

    [Test]
    public async Task A_saved_forced_update_cannot_claim_a_future_timeout()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientUpdate update = ConsensusTests.Update(2, 3, 4, 1, participants: 341);
        store.Process(update, 4);
        await journal.AppendAsync(update, store, CancellationToken.None);
        LightClientUpdate candidate = store.BestUpdate!;
        Assert.That(store.ForceUpdate(8194), Is.True);
        await journal.AppendForcedAsync(candidate, 8194, store, CancellationToken.None);
        string path = Directory.GetFiles(_directory, "*.chain").Single();
        byte[] chain = await File.ReadAllBytesAsync(path);
        int offset = 43 + BinaryPrimitives.ReadInt32LittleEndian(chain.AsSpan(39));
        int count = BinaryPrimitives.ReadInt32LittleEndian(chain.AsSpan(offset));
        offset += sizeof(int);
        bool modified = false;
        for (int i = 0; i < count; i++)
        {
            byte kind = chain[offset++];
            int length = BinaryPrimitives.ReadInt32LittleEndian(chain.AsSpan(offset));
            offset += sizeof(int);
            if (kind == 3)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(chain.AsSpan(offset), 8195);
                modified = true;
            }
            offset += length;
        }
        Assert.That(modified, Is.True);
        SHA256.HashData(chain.AsSpan(0, chain.Length - 32), chain.AsSpan(chain.Length - 32));
        await File.WriteAllBytesAsync(path, chain);
        Assert.That(async () => await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(8194, CancellationToken.None),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("future"));
    }

    [Test]
    public async Task Capacity_compaction_keeps_the_last_finality_advance_with_unchanged_participation()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientUpdate initial = ConsensusTests.Update(2, 3, 4, 1);
        store.Process(initial, 4);
        await journal.AppendAsync(initial, store, CancellationToken.None);
        LightClientFinalityUpdate finality = AsFinality(ConsensusTests.Update(5, 6, 7, 1));
        store.Process(finality, 7);
        await journal.AppendAsync(finality, store, CancellationToken.None);
        List<(byte Kind, byte[] Data)> records = (List<(byte, byte[])>)typeof(ConsensusJournal)
            .GetField("_updates", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(journal)!;
        while (records.Count < 4096) records.Add(records[0]);
        LightClientOptimisticUpdate peak = AsOptimistic(ConsensusTests.Update(1, 8, 9, 1, participants: 512));
        store.Process(peak, 9);

        await journal.AppendAsync(peak, store, CancellationToken.None);
        LightClientStore resumed = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(9, CancellationToken.None))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.HasSameAuthenticatedState(store), Is.True);
            Assert.That(resumed.FinalizedHeader.Beacon!.Slot, Is.EqualTo(5));
            Assert.That(records.Count, Is.LessThan(8));
            Assert.That(_logger.Entries, Is.Empty);
        }
    }

    [Test]
    public async Task Replays_committee_rotation_and_latest_finality_from_the_trusted_checkpoint()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(8190, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        Assert.That(await journal.LoadAsync(8190, CancellationToken.None), Is.Null);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 8190);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);

        LightClientUpdate learning = ConsensusTests.Update(8190, 8190, 8191, 1, nextKey: 2);
        store.Process(learning, 8191);
        await journal.AppendAsync(learning, store, CancellationToken.None);
        LightClientUpdate rotation = ConsensusTests.Update(8192, 8193, 8194, 2);
        LightClientFinalityUpdate finality = AsFinality(rotation);
        store.Process(finality, 8194);
        await journal.AppendAsync(finality, store, CancellationToken.None);
        LightClientUpdate latest = ConsensusTests.Update(8195, 8196, 8197, 2);
        store.Process(latest, 8197);
        await journal.AppendAsync(latest, store, CancellationToken.None);

        LightClientStore? resumed = await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(8197, CancellationToken.None);
        Assert.That(resumed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed!.FinalizedHeader.Beacon!.Slot, Is.EqualTo(8195));
            Assert.That(resumed.Period, Is.EqualTo(1));
            Assert.That(resumed.NextSyncCommitteeKnown, Is.False);
            Assert.That(resumed.FinalizedHeader.Execution!.StateRoot, Is.EqualTo(latest.FinalizedHeader!.Execution!.StateRoot));
            Assert.That(_logger.Entries, Is.Empty);
        }
    }

    [Test]
    public async Task Corrupt_optional_head_falls_back_to_authenticated_committee_chain()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientOptimisticUpdate participation = AsOptimistic(ConsensusTests.Update(1, 2, 3, 1));
        store.Process(participation, 3);
        await journal.AppendAsync(participation, store, CancellationToken.None);
        LightClientUpdate update = ConsensusTests.Update(3, 4, 5, 1);
        store.Process(update, 5);
        await journal.AppendAsync(update, store, CancellationToken.None);
        string head = Directory.GetFiles(_directory, "*.head").Single();
        byte[] bytes = await File.ReadAllBytesAsync(head);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(head, bytes);

        LightClientStore? resumed = await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(5, CancellationToken.None);
        Assert.That(_logger.Entries, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed!.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
            Assert.That(_logger.Entries[0].Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(_logger.Entries[0].Message, Does.Contain(head));
            Assert.That(_logger.Entries[0].Exception, Is.TypeOf<InvalidDataException>());
        }
    }

    [Test]
    public async Task Replays_forced_committee_rotation_without_promoting_optimistic_state_to_finality()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(8190, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 8190);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientUpdate learning = ConsensusTests.Update(8190, 8190, 8191, 1, nextKey: 2);
        store.Process(learning, 8191);
        await journal.AppendAsync(learning, store, CancellationToken.None);
        LightClientFinalityUpdate finality = AsFinality(ConsensusTests.Update(8191, 8191, 8192, 2));
        store.Process(finality, 8192);
        await journal.AppendAsync(finality, store, CancellationToken.None);
        LightClientUpdate weak = ConsensusTests.Update(8192, 8193, 8194, 2, participants: 341);
        store.Process(weak, 8194);
        LightClientUpdate best = store.BestUpdate!;
        Assert.That(store.ForceUpdate(16384), Is.True);
        await journal.AppendForcedAsync(best, 16384, store, CancellationToken.None);
        LightClientUpdate nextCommittee = ConsensusTests.Update(8193, 8194, 8195, 2, participants: 341, nextKey: 3);
        store.Process(nextCommittee, 16385);
        await journal.AppendAsync(nextCommittee, store, CancellationToken.None);
        best = store.BestUpdate!;
        Assert.That(store.ForceUpdate(16385), Is.True);
        await journal.AppendForcedAsync(best, 16385, store, CancellationToken.None);
        LightClientUpdate nextPeriod = ConsensusTests.Update(16384, 16385, 16386, 3, participants: 341);
        store.Process(nextPeriod, 16386);
        await journal.AppendAsync(nextPeriod, store, CancellationToken.None);
        best = store.BestUpdate!;
        Assert.That(store.ForceUpdate(16387), Is.True);
        await journal.AppendForcedAsync(best, 16387, store, CancellationToken.None);

        LightClientStore? resumed = await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(16387, CancellationToken.None);
        Assert.That(resumed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed!.Period, Is.EqualTo(2));
            Assert.That(resumed.FinalizedHeader.Beacon!.Slot, Is.EqualTo(8191));
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(16385));
        }
    }

    [Test]
    public async Task Replays_participation_maximum_across_committee_rotation_before_optimistic_reads()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(8188, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 8188);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientUpdate learning = ConsensusTests.Update(8188, 8188, 8189, 1, participants: 342, nextKey: 2);
        store.Process(learning, 8189);
        await journal.AppendAsync(learning, store, CancellationToken.None);
        LightClientUpdate peak = ConsensusTests.Update(8188, 8190, 8191, 1, participants: 500);
        store.Process(peak, 8191);
        await journal.AppendAsync(peak, store, CancellationToken.None);
        LightClientUpdate rotation = ConsensusTests.Update(8192, 8193, 8194, 2, participants: 342);
        store.Process(rotation, 8194);
        await journal.AppendAsync(rotation, store, CancellationToken.None);
        LightClientUpdate weak = ConsensusTests.Update(8193, 8195, 8196, 2, participants: 200);
        LightClientOptimisticUpdate optimistic = AsOptimistic(weak);
        store.Process(optimistic, 8196);
        await journal.AppendAsync(optimistic, store, CancellationToken.None);

        LightClientStore? resumed = await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(8196, CancellationToken.None);
        Assert.That(resumed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.PreviousMaxParticipants, Is.EqualTo(500));
            Assert.That(resumed!.PreviousMaxParticipants, Is.EqualTo(store.PreviousMaxParticipants));
            Assert.That(resumed.CurrentMaxParticipants, Is.EqualTo(store.CurrentMaxParticipants));
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(store.OptimisticHeader.Beacon!.Slot));
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(8193));
        }
    }

    [Test]
    public async Task Committee_learning_preserves_an_earlier_finalized_head_from_the_optional_file()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientOptimisticUpdate participation = AsOptimistic(ConsensusTests.Update(1, 2, 3, 1));
        store.Process(participation, 3);
        await journal.AppendAsync(participation, store, CancellationToken.None);
        LightClientFinalityUpdate finality = AsFinality(ConsensusTests.Update(3, 4, 5, 1));
        store.Process(finality, 5);
        await journal.AppendAsync(finality, store, CancellationToken.None);
        LightClientUpdate committee = ConsensusTests.Update(2, 5, 6, 1, nextKey: 2);
        store.Process(committee, 6);
        await journal.AppendAsync(committee, store, CancellationToken.None);

        LightClientStore? resumed = await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(6, CancellationToken.None);
        Assert.That(resumed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed!.FinalizedHeader.Beacon!.Slot, Is.EqualTo(3));
            Assert.That(resumed.NextSyncCommitteeKnown, Is.True);
        }
    }

    [Test]
    public async Task Rejects_truncated_and_modified_committee_chains([Values] bool truncate)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientUpdate update = ConsensusTests.Update(2, 3, 4, 1, nextKey: 2);
        store.Process(update, 4);
        await journal.AppendAsync(update, store, CancellationToken.None);
        string chain = Directory.GetFiles(_directory, "*.chain").Single();
        byte[] bytes = await File.ReadAllBytesAsync(chain);
        if (truncate) bytes = bytes[..^20];
        else
        {
            bytes[^40] ^= 1;
            SHA256.HashData(bytes.AsSpan(0, bytes.Length - 32), bytes.AsSpan(bytes.Length - 32));
        }
        await File.WriteAllBytesAsync(chain, bytes);

        Assert.That(async () => await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(4, CancellationToken.None),
            Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public async Task Rejects_a_journal_copied_to_another_network([Values("hoodi", "gnosis")] string network)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        await Journal(ConsensusTests.Spec, checkpoint).InitializeAsync(bootstrap, store, CancellationToken.None);
        string chain = Directory.GetFiles(_directory, "*.chain").Single();
        File.Copy(chain, Path.Combine(_directory, Path.GetFileName(chain).Replace("mainnet", network)));

        Assert.That(async () => await Journal(ConsensusTests.Spec, checkpoint, network).LoadAsync(1, CancellationToken.None),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("different network"));
    }

    [TestCase(8195, true)]
    [TestCase(8196, false)]
    public async Task Restart_requires_recent_authenticated_state_rather_than_a_recent_checkpoint(int currentSlot, bool accepted)
    {
        BeaconChainSpec spec = ConsensusTests.Spec with { GloasForkEpoch = ulong.MaxValue };
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(spec, checkpoint, bootstrap, 1);
        ConsensusJournal journal = Journal(spec, checkpoint);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientUpdate update = ConsensusTests.Update(2, 3, 4, 1);
        store.Process(update, 4);
        await journal.AppendAsync(update, store, CancellationToken.None);

        Task<LightClientStore?> Load() => Journal(spec, checkpoint).LoadAsync((ulong)currentSlot, CancellationToken.None);

        if (accepted)
            Assert.That((await Load())!.FinalizedHeader.Beacon!.Slot, Is.EqualTo(2));
        else
            Assert.That(async () => await Load(), Throws.TypeOf<LightClientLocalStateException>().With.Message.Contains("256-epoch"));
    }

    [Test]
    public async Task Committee_chain_record_supersedes_the_saved_head()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientOptimisticUpdate participation = AsOptimistic(ConsensusTests.Update(1, 2, 3, 1));
        store.Process(participation, 3);
        await journal.AppendAsync(participation, store, CancellationToken.None);
        LightClientUpdate head = ConsensusTests.Update(3, 4, 5, 1);
        store.Process(head, 5);
        await journal.AppendAsync(head, store, CancellationToken.None);
        Assert.That(Directory.GetFiles(_directory, "*.head"), Has.Length.EqualTo(1));
        LightClientUpdate learning = ConsensusTests.Update(5, 6, 7, 1, nextKey: 2);
        store.Process(learning, 7);
        await journal.AppendAsync(learning, store, CancellationToken.None);

        LightClientStore? resumed = await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(7, CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(Directory.GetFiles(_directory, "*.head"), Is.Empty);
        Assert.That(_logger.Entries, Is.Empty);
        Assert.That(resumed!.FinalizedHeader.Beacon!.Slot, Is.EqualTo(5));
        Assert.That(resumed.NextSyncCommitteeKnown, Is.True);
    }

    [Test]
    public async Task Latest_optimistic_progress_survives_restart_and_a_later_committee_record(
        [Values("full", "finality", "optimistic")] string shape)
    {
        (LightClientStore store, ConsensusJournal journal, Hash256 checkpoint) = await JournalWithOptionalFinalizedHeadAsync();
        LightClientUpdate later = ConsensusTests.Update(4, 7, 8, 1);
        switch (shape)
        {
            case "full":
                store.Process(later, 8);
                await journal.AppendAsync(later, store, CancellationToken.None);
                break;
            case "finality":
                LightClientFinalityUpdate finality = AsFinality(later);
                store.Process(finality, 8);
                await journal.AppendAsync(finality, store, CancellationToken.None);
                break;
            case "optimistic":
                LightClientOptimisticUpdate optimistic = AsOptimistic(later);
                store.Process(optimistic, 8);
                await journal.AppendAsync(optimistic, store, CancellationToken.None);
                break;
        }
        LightClientStore? resumed = await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(8, CancellationToken.None);
        Assert.That(resumed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed!.FinalizedHeader.Beacon!.Slot, Is.EqualTo(4));
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(7));
            Assert.That(resumed.OptimisticHeader.Execution!.BlockHash, Is.EqualTo(later.AttestedHeader!.Execution!.BlockHash));
            Assert.That(resumed.CurrentMaxParticipants, Is.EqualTo(store.CurrentMaxParticipants));
            Assert.That(Directory.GetFiles(_directory, "*.optimistic"), Has.Length.EqualTo(1));
            Assert.That(_logger.Entries, Is.Empty);
        }

        LightClientUpdate committee = ConsensusTests.Update(4, 8, 9, 1, nextKey: 2);
        store.Process(committee, 9);
        await journal.AppendAsync(committee, store, CancellationToken.None);
        resumed = await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(9, CancellationToken.None);
        Assert.That(resumed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed!.FinalizedHeader.Beacon!.Slot, Is.EqualTo(4));
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(8));
            Assert.That(resumed.NextSyncCommitteeKnown, Is.True);
            Assert.That(Directory.GetFiles(_directory, "*.head"), Is.Empty);
            Assert.That(Directory.GetFiles(_directory, "*.optimistic"), Is.Empty);
            Assert.That(_logger.Entries, Is.Empty);
        }
    }

    [Test]
    public async Task Authenticated_future_records_survive_a_clock_correction(
        [Values("head", "optimistic", "best")] string record)
    {
        (LightClientStore store, ConsensusJournal journal, Hash256 checkpoint) = record == "best"
            ? await JournalWithWeakCandidateAsync()
            : await JournalWithOptionalFinalizedHeadAsync();
        ulong currentSlot = 5, correctedSlot = 6;
        if (record == "optimistic")
        {
            LightClientOptimisticUpdate update = AsOptimistic(ConsensusTests.Update(4, 8, 9, 1));
            store.Process(update, 9);
            await journal.AppendAsync(update, store, CancellationToken.None);
            currentSlot = 8;
            correctedSlot = 9;
        }
        else if (record == "best")
        {
            LightClientUpdate update = ConsensusTests.Update(2, 49, 200, 1, participants: 100, nextKey: 2);
            store.Process(update, 200);
            await journal.AppendAsync(update, store, CancellationToken.None);
            Assert.That(store.BestUpdate!.SignatureSlot, Is.EqualTo(200));
            currentSlot = 150;
            correctedSlot = 200;
        }
        Dictionary<string, byte[]> files = Directory.GetFiles(_directory).ToDictionary(static path => path, File.ReadAllBytes);
        ConsensusJournal replay = Journal(ConsensusTests.Spec, checkpoint);

        Assert.That(async () => await replay.LoadAsync(currentSlot, CancellationToken.None), Throws.InstanceOf<LightClientFutureUpdateException>());
        foreach ((string path, byte[] data) in files)
            Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(data), path);
        Assert.That(_logger.Entries, Is.Empty);

        LightClientStore resumed = (await replay.LoadAsync(correctedSlot, CancellationToken.None))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.HasSameAuthenticatedState(store), Is.True);
            Assert.That(resumed.BestUpdate?.SignatureSlot, Is.EqualTo(store.BestUpdate?.SignatureSlot));
            Assert.That(_logger.Entries, Is.Empty);
            Assert.That(Directory.GetFiles(_directory), Is.EquivalentTo(files.Keys));
        }
    }

    [Test]
    public async Task An_authenticated_saved_checkpoint_in_the_future_is_a_clock_error()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(2, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 2);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);

        Assert.That(async () => await journal.LoadAsync(1, CancellationToken.None), Throws.TypeOf<LightClientClockException>());
        LightClientStore resumed = (await journal.LoadAsync(2, CancellationToken.None))!;
        Assert.That(resumed.HasSameAuthenticatedState(store), Is.True);
    }

    [Test]
    public async Task Live_processor_owns_the_recency_guard_for_updates_and_forced_recovery(
        [Values("full", "finality", "optimistic", "forced")] string route, [Values] bool stale)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientUpdate candidate = ConsensusTests.Update(2, 3, 4, 1, participants: 1, nextKey: 2);
        store.Process(candidate, 4);
        await journal.AppendAsync(candidate, store, CancellationToken.None);
        LightClientStore before = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(4, CancellationToken.None))!;
        byte[] savedCandidate = LightClientWireCodec.EncodeUpdate(store.BestUpdate!, ConsensusTests.Spec);
        Dictionary<string, byte[]> files = Directory.GetFiles(_directory).ToDictionary(static path => path, File.ReadAllBytes);
        ulong slot = stale ? 8196UL : 8195UL;
        ConsensusTests.RepairClock clock = new(DateTimeOffset.FromUnixTimeSeconds((long)(ConsensusTests.Spec.GenesisTime + slot * ConsensusTests.Spec.SecondsPerSlot)));
        using SemaphoreSlim gate = new(1, 1);
        int stopped = 0, published = 0;
        ConsensusSync.Processor processor = new(store, journal, ConsensusTests.Spec, clock, gate,
            () => published++, () => stopped++, _logger, CancellationToken.None);
        LightClientUpdate update = ConsensusTests.Update(4, 5, 6, 1);
        Task Process() => route switch
        {
            "full" => processor.ProcessAsync(update, CancellationToken.None),
            "finality" => processor.ProcessAsync(AsFinality(update), CancellationToken.None),
            "optimistic" => processor.ProcessAsync(AsOptimistic(update), CancellationToken.None),
            _ => processor.ForceUpdateAsync(CancellationToken.None),
        };

        if (stale)
            Assert.That(async () => await Process(), Throws.TypeOf<InvalidOperationException>().With.InnerException.TypeOf<LightClientLocalStateException>());
        else
            await Process();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped, Is.EqualTo(stale ? 1 : 0));
            Assert.That(published, Is.EqualTo(stale ? 0 : 1));
            Assert.That(gate.CurrentCount, Is.EqualTo(1));
        }
        if (stale)
        {
            LightClientUpdate? retained = store.BestUpdate;
            Assert.That(retained, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.HasSameAuthenticatedState(before), Is.True);
                Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
                Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(3));
                Assert.That(retained!.SignatureSlot, Is.EqualTo(4));
                Assert.That(LightClientWireCodec.EncodeUpdate(retained!, ConsensusTests.Spec), Is.EqualTo(savedCandidate));
                Assert.That(store.NextSyncCommitteeKnown, Is.False);
                Assert.That(Directory.GetFiles(_directory), Is.EquivalentTo(files.Keys));
            }
            foreach ((string path, byte[] data) in files)
                Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(data), path);
        }
        else
        {
            LightClientStore resumed = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(slot, CancellationToken.None))!;
            Assert.That(resumed.HasSameAuthenticatedState(store), Is.True);
        }
    }

    [Test]
    public async Task Live_finality_processing_reports_only_actual_finalized_progress([Values] bool advances)
    {
        (LightClientStore store, ConsensusJournal journal, Hash256 checkpoint) = await JournalWithOptionalFinalizedHeadAsync();
        ConsensusTests.RepairClock clock = new(DateTimeOffset.FromUnixTimeSeconds((long)(ConsensusTests.Spec.GenesisTime + 8 * ConsensusTests.Spec.SecondsPerSlot)));
        using SemaphoreSlim gate = new(1, 1);
        int published = 0;
        ConsensusSync.Processor processor = new(store, journal, ConsensusTests.Spec, clock, gate,
            () => published++, static () => Assert.Fail("Valid progress must not stop the client."), _logger, CancellationToken.None);
        LightClientFinalityUpdate update = AsFinality(ConsensusTests.Update(advances ? 5UL : 4UL, 7, 8, 1));

        bool advanced = await processor.ProcessAsync(update, CancellationToken.None);

        LightClientStore resumed = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(8, CancellationToken.None))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(advanced, Is.EqualTo(advances));
            Assert.That(published, Is.EqualTo(1));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(advances ? 5UL : 4UL));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(7));
            Assert.That(resumed.HasSameAuthenticatedState(store), Is.True);
            Assert.That(_logger.Entries.Where(static entry => entry.Level == LogLevel.Information).Select(static entry => entry.Message),
                Is.EqualTo(new[] { $"Verified beacon head (342/512 sync committee participants, optimistic slot 7, finalized slot {(advances ? 5 : 4)})" }));
        }
    }

    [Test]
    public async Task A_live_persistence_failure_stops_processing_before_publication()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        ConsensusTests.RepairClock clock = new(DateTimeOffset.FromUnixTimeSeconds((long)(ConsensusTests.Spec.GenesisTime + 4 * ConsensusTests.Spec.SecondsPerSlot)));
        using SemaphoreSlim gate = new(1, 1);
        int stopped = 0, published = 0;
        ConsensusSync.Processor processor = new(store, Journal(ConsensusTests.Spec, checkpoint), ConsensusTests.Spec, clock, gate,
            () => published++, () => stopped++, _logger, CancellationToken.None);

        Assert.That(async () => await processor.ProcessAsync(ConsensusTests.Update(2, 3, 4, 1), CancellationToken.None),
            Throws.TypeOf<IOException>().With.InnerException.TypeOf<InvalidOperationException>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped, Is.EqualTo(1));
            Assert.That(published, Is.Zero);
            Assert.That(gate.CurrentCount, Is.EqualTo(1));
            Assert.That(_logger.Entries.Count(static entry => entry.Level == LogLevel.Critical), Is.EqualTo(1));
            Assert.That(_logger.Entries.Any(static entry => entry.Level == LogLevel.Information), Is.False);
        }
    }

    [Test]
    public async Task Corrupt_optimistic_head_preserves_the_latest_authenticated_finalized_head()
    {
        (LightClientStore store, ConsensusJournal journal, Hash256 checkpoint) = await JournalWithOptionalFinalizedHeadAsync();
        LightClientOptimisticUpdate optimistic = AsOptimistic(ConsensusTests.Update(4, 7, 8, 1));
        store.Process(optimistic, 8);
        await journal.AppendAsync(optimistic, store, CancellationToken.None);
        string path = Directory.GetFiles(_directory, "*.optimistic").Single();
        byte[] bytes = await File.ReadAllBytesAsync(path);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(path, bytes);

        LightClientStore? resumed = await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(8, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed, Is.Not.Null);
            Assert.That(_logger.Entries, Has.Count.EqualTo(2));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed!.FinalizedHeader.Beacon!.Slot, Is.EqualTo(4));
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(5));
            Assert.That(_logger.Entries[0].Exception, Is.TypeOf<InvalidDataException>());
            Assert.That(_logger.Entries[0].Message, Does.Contain(path));
        }
    }

    [TestCase(8199UL, true)]
    [TestCase(8200UL, false)]
    public async Task Restart_age_uses_latest_optimistic_progress_even_when_participation_is_unchanged(ulong currentSlot, bool accepted)
    {
        BeaconChainSpec spec = ConsensusTests.Spec with { GloasForkEpoch = ulong.MaxValue };
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(spec, checkpoint, bootstrap, 1);
        ConsensusJournal journal = Journal(spec, checkpoint);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientOptimisticUpdate peak = AsOptimistic(ConsensusTests.Update(1, 2, 3, 1));
        store.Process(peak, 3);
        await journal.AppendAsync(peak, store, CancellationToken.None);
        LightClientOptimisticUpdate latest = AsOptimistic(ConsensusTests.Update(1, 7, 8, 1));
        store.Process(latest, 8);
        await journal.AppendAsync(latest, store, CancellationToken.None);

        Task<LightClientStore?> Load() => Journal(spec, checkpoint).LoadAsync(currentSlot, CancellationToken.None);
        if (accepted) Assert.That((await Load())!.OptimisticHeader.Beacon!.Slot, Is.EqualTo(7));
        else Assert.That(async () => await Load(), Throws.TypeOf<LightClientLocalStateException>().With.Message.Contains("256-epoch"));
    }

    [Test]
    public async Task A_better_committee_candidate_survives_restart_and_later_optimistic_progress(
        [Values] bool advanceOptimistic)
    {
        (LightClientStore store, ConsensusJournal journal, Hash256 checkpoint) = await JournalWithWeakCandidateAsync();
        if (advanceOptimistic)
        {
            LightClientOptimisticUpdate later = AsOptimistic(ConsensusTests.Update(1, 200, 201, 1, participants: 100));
            store.Process(later, 201);
            await journal.AppendAsync(later, store, CancellationToken.None);
        }
        LightClientStore resumed = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(8194, CancellationToken.None))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(advanceOptimistic ? 200 : 100));
            Assert.That(resumed.BestUpdate!.SignatureSlot, Is.EqualTo(51));
            Assert.That(resumed.BestUpdate.AttestedHeader!.Beacon!.Slot, Is.EqualTo(50));
            Assert.That(resumed.CurrentMaxParticipants, Is.EqualTo(100));
            Assert.That(resumed.NextSyncCommitteeKnown, Is.False);
            Assert.That(_logger.Entries, Is.Empty);
        }
        Assert.That(resumed.ForceUpdate(8194), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.NextSyncCommitteeKnown, Is.True);
            Assert.That(resumed.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task A_candidate_received_after_the_optional_finalized_head_restores_without_changing_other_state()
    {
        (LightClientStore store, ConsensusJournal journal, Hash256 checkpoint) = await JournalWithOptionalFinalizedHeadAsync();
        LightClientUpdate weak = ConsensusTests.Update(5, 50, 51, 1, participants: 100, nextKey: 2);
        store.Process(weak, 51);
        await journal.AppendAsync(weak, store, CancellationToken.None);
        LightClientStore resumed = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(8197, CancellationToken.None))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.FinalizedHeader.Beacon!.Slot, Is.EqualTo(store.FinalizedHeader.Beacon!.Slot));
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(store.OptimisticHeader.Beacon!.Slot));
            Assert.That(resumed.CurrentMaxParticipants, Is.EqualTo(store.CurrentMaxParticipants));
            Assert.That(resumed.PreviousMaxParticipants, Is.EqualTo(store.PreviousMaxParticipants));
            Assert.That(resumed.NextSyncCommitteeKnown, Is.False);
            Assert.That(resumed.BestUpdate!.SignatureSlot, Is.EqualTo(51));
        }
        bool forced = resumed.ForceUpdate(8197);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forced, Is.True);
            Assert.That(resumed.NextSyncCommitteeKnown, Is.True);
            Assert.That(resumed.FinalizedHeader.Beacon!.Slot, Is.EqualTo(4));
        }
    }

    [Test]
    public async Task A_candidate_cleared_by_finality_cannot_be_resurrected_by_a_stale_side_file()
    {
        (LightClientStore store, ConsensusJournal journal, Hash256 checkpoint) = await JournalWithOptionalFinalizedHeadAsync();
        LightClientUpdate weak = ConsensusTests.Update(5, 50, 51, 1, participants: 100, nextKey: 2);
        store.Process(weak, 51);
        await journal.AppendAsync(weak, store, CancellationToken.None);
        string path = Directory.GetFiles(_directory, "*.best").Single();
        byte[] previous = await File.ReadAllBytesAsync(path);
        LightClientFinalityUpdate finality = AsFinality(ConsensusTests.Update(6, 60, 61, 1));
        store.Process(finality, 61);
        await journal.AppendAsync(finality, store, CancellationToken.None);
        Assert.That(store.BestUpdate, Is.Null);
        await File.WriteAllBytesAsync(path, previous);

        LightClientStore resumed = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(61, CancellationToken.None))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.FinalizedHeader.Beacon!.Slot, Is.EqualTo(6));
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(60));
            Assert.That(resumed.BestUpdate, Is.Null);
            Assert.That(resumed.ForceUpdate(8200), Is.False);
            Assert.That(_logger.Entries, Has.Count.EqualTo(1));
            Assert.That(_logger.Entries[0].Message, Does.Contain(path));
        }
    }

    [Test]
    public async Task A_candidate_cannot_survive_an_interrupted_optimistic_generation_change()
    {
        (LightClientStore store, ConsensusJournal journal, Hash256 checkpoint) = await JournalWithWeakCandidateAsync();
        string path = Directory.GetFiles(_directory, "*.best").Single();
        byte[] previous = await File.ReadAllBytesAsync(path);
        LightClientOptimisticUpdate later = AsOptimistic(ConsensusTests.Update(1, 200, 201, 1, participants: 100));
        store.Process(later, 201);
        await journal.AppendAsync(later, store, CancellationToken.None);
        await File.WriteAllBytesAsync(path, previous);

        LightClientStore resumed = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(8194, CancellationToken.None))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(200));
            Assert.That(resumed.BestUpdate, Is.Null);
            Assert.That(resumed.ForceUpdate(8194), Is.False);
        }
    }

    [Test]
    public async Task Candidate_signature_and_committee_proof_are_reverified_even_with_a_valid_checksum(
        [Values] bool signature)
    {
        (LightClientStore _, ConsensusJournal _, Hash256 checkpoint) = await JournalWithWeakCandidateAsync();
        string path = Directory.GetFiles(_directory, "*.best").Single();
        byte[] file = await File.ReadAllBytesAsync(path);
        LightClientUpdate candidate = LightClientWireCodec.DecodeUpdate(file.AsSpan(140, file.Length - 172), ConsensusTests.Spec);
        if (signature) candidate.SyncAggregate!.SyncCommitteeSignature = default;
        else candidate.NextSyncCommitteeBranch![0] = Keccak.Compute("invalid recovery proof");
        LightClientWireCodec.EncodeUpdate(candidate, ConsensusTests.Spec).CopyTo(file, 140);
        SHA256.HashData(file.AsSpan(0, file.Length - 32), file.AsSpan(file.Length - 32));
        await File.WriteAllBytesAsync(path, file);

        LightClientStore resumed = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(8194, CancellationToken.None))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.BestUpdate, Is.Null);
            Assert.That(resumed.NextSyncCommitteeKnown, Is.False);
            Assert.That(resumed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(100));
            Assert.That(_logger.Entries, Has.Count.EqualTo(1));
            Assert.That(_logger.Entries[0].Exception, Is.TypeOf<InvalidDataException>());
        }
    }

    [Test]
    public async Task Candidate_replacements_remain_bounded_without_growing_the_committee_chain()
    {
        (LightClientStore store, ConsensusJournal journal, Hash256 checkpoint) = await JournalWithWeakCandidateAsync();
        string chainPath = Directory.GetFiles(_directory, "*.chain").Single();
        byte[] chain = await File.ReadAllBytesAsync(chainPath);
        for (ulong attested = 49; attested >= 40; attested--)
        {
            LightClientUpdate candidate = ConsensusTests.Update(2, attested, attested + 1, 1, participants: 100, nextKey: 2);
            store.Process(candidate, 101);
            await journal.AppendAsync(candidate, store, CancellationToken.None);
        }

        LightClientStore resumed = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(101, CancellationToken.None))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await File.ReadAllBytesAsync(chainPath), Is.EqualTo(chain));
            Assert.That(resumed.BestUpdate!.AttestedHeader!.Beacon!.Slot, Is.EqualTo(40));
            Assert.That(new FileInfo(Directory.GetFiles(_directory, "*.best").Single()).Length, Is.LessThanOrEqualTo(256 * 1024 + 172));
        }
    }

    [Test]
    public async Task A_saved_candidate_is_folded_into_the_chain_before_timeout_recovery()
    {
        (LightClientStore _, ConsensusJournal _, Hash256 checkpoint) = await JournalWithWeakCandidateAsync();
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        LightClientStore resumed = (await journal.LoadAsync(8194, CancellationToken.None))!;
        LightClientUpdate candidate = resumed.BestUpdate!;
        Assert.That(resumed.ForceUpdate(8194), Is.True);
        await journal.AppendForcedAsync(candidate, 8194, resumed, CancellationToken.None);

        LightClientStore recovered = (await Journal(ConsensusTests.Spec, checkpoint).LoadAsync(8194, CancellationToken.None))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovered.NextSyncCommitteeKnown, Is.True);
            Assert.That(recovered.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
            Assert.That(recovered.OptimisticHeader.Beacon!.Slot, Is.EqualTo(100));
            Assert.That(recovered.BestUpdate, Is.Null);
            Assert.That(_logger.Entries, Is.Empty);
        }
    }

    private async Task<(LightClientStore Store, ConsensusJournal Journal, Hash256 Checkpoint)> JournalWithWeakCandidateAsync()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientOptimisticUpdate optimistic = AsOptimistic(ConsensusTests.Update(1, 100, 101, 1, participants: 100));
        store.Process(optimistic, 101);
        await journal.AppendAsync(optimistic, store, CancellationToken.None);
        LightClientUpdate candidate = ConsensusTests.Update(2, 50, 51, 1, participants: 100, nextKey: 2);
        store.Process(candidate, 101);
        await journal.AppendAsync(candidate, store, CancellationToken.None);
        return (store, journal, checkpoint);
    }

    private ConsensusJournal Journal(BeaconChainSpec spec, Hash256 checkpoint, string network = "mainnet") =>
        new(_directory, spec, network, checkpoint, _logger);

    private async Task<(LightClientStore Store, ConsensusJournal Journal, Hash256 Checkpoint)> JournalWithOptionalFinalizedHeadAsync()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(ConsensusTests.Spec, checkpoint, bootstrap, 1);
        ConsensusJournal journal = Journal(ConsensusTests.Spec, checkpoint);
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientUpdate peak = ConsensusTests.Update(2, 3, 4, 1);
        store.Process(peak, 4);
        await journal.AppendAsync(peak, store, CancellationToken.None);
        LightClientUpdate head = ConsensusTests.Update(4, 5, 6, 1);
        store.Process(head, 6);
        await journal.AppendAsync(head, store, CancellationToken.None);
        return (store, journal, checkpoint);
    }

    private static LightClientFinalityUpdate AsFinality(LightClientUpdate update) => new()
    {
        AttestedHeader = update.AttestedHeader,
        FinalizedHeader = update.FinalizedHeader,
        FinalityBranch = update.FinalityBranch,
        SyncAggregate = update.SyncAggregate,
        SignatureSlot = update.SignatureSlot,
    };

    private static LightClientOptimisticUpdate AsOptimistic(LightClientUpdate update) => new()
    {
        AttestedHeader = update.AttestedHeader,
        SyncAggregate = update.SyncAggregate,
        SignatureSlot = update.SignatureSlot,
    };

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
