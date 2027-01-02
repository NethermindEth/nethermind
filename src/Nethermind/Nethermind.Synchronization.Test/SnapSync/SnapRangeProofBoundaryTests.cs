// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Autofac;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.State.Proofs;
using Nethermind.State.Snap;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.SnapSync;

/// <summary>
/// Range proofs whose start or end runs through an extension node. The state trie, and the storage trie of the account
/// at <see cref="KeyD"/>, hold the keys A to D:
/// <code>
/// R = branch { 3: leaf A, b: E, f: leaf D }
/// E = extension [1] -> branch { 0: leaf B, 1: leaf C }
/// </code>
/// The storage trie of the account at <see cref="KeyA"/> holds two slots that share their first two nibbles, so its
/// root is an extension.
/// </summary>
[TestFixture]
public class SnapRangeProofBoundaryTests
{
    private static readonly ValueHash256 KeyA = new("0x3000000000000000000000000000000000000000000000000000000000000001");
    private static readonly ValueHash256 KeyB = new("0xb10aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
    private static readonly ValueHash256 KeyC = new("0xb11aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
    private static readonly ValueHash256 KeyD = new("0xf000000000000000000000000000000000000000000000000000000000000001");
    private static readonly ValueHash256[] Keys = [KeyA, KeyB, KeyC, KeyD];

    // Just before leaf D: the proof of this key ends at leaf D, which a range ending here keeps as a hash.
    private static readonly ValueHash256 KeyBeforeD = new("0xf000000000000000000000000000000000000000000000000000000000000000");

    private static readonly ValueHash256 RootExtensionSlot1 = new("0xab1ccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc");
    private static readonly ValueHash256 RootExtensionSlot2 = new("0xab2ccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc");

    private const int ParityKeyCount = 1000;
    private const long ParityRangeBytes = 4000;

    private static readonly FlatDbColumns[] TrieNodeColumns = [FlatDbColumns.StateNodes, FlatDbColumns.StateTopNodes, FlatDbColumns.StorageNodes, FlatDbColumns.FallbackNodes];

    [Test]
    public void AddAccountRange_OriginUnderAnExtensionWhoseChildIsNotInTheProof_IsAnInvalidProof()
    {
        using FactoryScope factory = new();
        Source source = new();

        // The keys B and C, at and after the origin, are left out together with the extension's child.
        (AddRangeResult result, _, ArrayPoolList<PathWithAccount>? accountsWithStorage,
            ArrayPoolList<ValueHash256>? codeHashes, _) = SnapProviderHelper.AddAccountRange(
            factory.Factory, 0, source.StateRoot, KeyB, ValueKeccak.MaxValue,
            [source.AccountEntry(KeyD)], Proofs(WithoutExtensionChild(source.AccountProof(KeyB))));
        accountsWithStorage?.Dispose();
        codeHashes?.Dispose();

        Assert.That(result, Is.EqualTo(AddRangeResult.InvalidProof));
    }

    [Test]
    public void AddAccountRange_OriginUnderAnExtension_IsAcceptedFromTheSnapServer()
    {
        using FactoryScope factory = new();
        Source source = new();
        (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
            source.Server.GetAccountRanges(source.StateRoot, KeyB, ValueKeccak.MaxValue, 1.MB, CancellationToken.None);
        using (accounts)
        using (proofs)
        {
            Assert.That(accounts.Select(static a => a.Path), Is.EqualTo(new[] { KeyB, KeyC, KeyD }), "guards the premise");

            (AddRangeResult result, _, ArrayPoolList<PathWithAccount>? accountsWithStorage,
                ArrayPoolList<ValueHash256>? codeHashes, _) = SnapProviderHelper.AddAccountRange(
                factory.Factory, 0, source.StateRoot, KeyB, ValueKeccak.MaxValue, accounts, proofs);
            accountsWithStorage?.Dispose();
            codeHashes?.Dispose();

            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
        }
    }

    // The origin passes the extension by: the proof of the origin ends at the extension, whose keys all lie before the
    // range, so the extension rightly keeps its child as a hash.
    [Test]
    public void AddAccountRange_ExtensionWhollyBeforeTheOrigin_IsAcceptedFromTheSnapServerWithoutItsChild()
    {
        using FactoryScope factory = new();
        Source source = new();
        ValueHash256 origin = new("0xb200000000000000000000000000000000000000000000000000000000000000");
        (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
            source.Server.GetAccountRanges(source.StateRoot, origin, ValueKeccak.MaxValue, 1.MB, CancellationToken.None);
        using (accounts)
        using (proofs)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(accounts.Select(static a => a.Path), Is.EqualTo(new[] { KeyD }), "guards the premise");
                Assert.That(ContainsExtensionChild(proofs), Is.False, "guards the premise");
            }

            (AddRangeResult result, _, ArrayPoolList<PathWithAccount>? accountsWithStorage,
                ArrayPoolList<ValueHash256>? codeHashes, _) = SnapProviderHelper.AddAccountRange(
                factory.Factory, 0, source.StateRoot, origin, ValueKeccak.MaxValue, accounts, proofs);
            accountsWithStorage?.Dispose();
            codeHashes?.Dispose();

            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
        }
    }

    [Test]
    public void AddAccountRange_LastEntryUnderAnExtensionWhoseChildIsNotInTheProof_IsAnInvalidProof()
    {
        Source source = new();
        using FactoryScope scope = new();

        (AddRangeResult result, _, ArrayPoolList<PathWithAccount>? accountsWithStorage,
            ArrayPoolList<ValueHash256>? codeHashes, _) = SnapProviderHelper.AddAccountRange(
            scope.Factory, 0, source.StateRoot, ValueKeccak.Zero, ValueKeccak.MaxValue,
            [source.AccountEntry(KeyA), source.AccountEntry(KeyB)],
            Proofs([.. source.AccountProof(ValueKeccak.Zero), .. WithoutExtensionChild(source.AccountProof(KeyB))]));
        accountsWithStorage?.Dispose();
        codeHashes?.Dispose();

        Assert.That(result, Is.EqualTo(AddRangeResult.InvalidProof));
    }

    [Test]
    public void AddStorageRange_ContinuationUnderAnExtensionWhoseChildIsNotInTheProof_IsAnInvalidProof()
    {
        using FactoryScope factory = new();
        Source source = new();

        (AddRangeResult result, _, _, _) = SnapProviderHelper.AddStorageRange(
            factory.Factory, source.AccountD, [source.SlotEntry(KeyD)], KeyB, KeyB, null,
            Proofs(WithoutExtensionChild(source.StorageProof(KeyD, KeyB))));

        Assert.That(result, Is.EqualTo(AddRangeResult.InvalidProof));
    }

    [Test]
    public void AddStorageRange_ContinuationUnderAnExtension_IsAcceptedFromTheSnapServer()
    {
        using FactoryScope factory = new();
        Source source = new();
        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList? proofs) = source.Server.GetStorageRanges(
            source.StateRoot, [source.AccountD], KeyB, ValueKeccak.MaxValue, 1.MB, CancellationToken.None);
        try
        {
            Assert.That(slots[0].Select(static s => s.Path), Is.EqualTo(new[] { KeyB, KeyC, KeyD }), "guards the premise");

            (AddRangeResult result, _, _, _) = SnapProviderHelper.AddStorageRange(
                factory.Factory, source.AccountD, slots[0], KeyB, KeyB, null, proofs);

            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
        }
        finally
        {
            slots.DisposeRecursive();
            proofs?.Dispose();
        }
    }

    // A proof of absence for [0x40.., 0xb0ff..] built from the proofs of both ends: the extension lies wholly after the
    // range, so it keeps its child as a hash.
    [Test]
    public void AddStorageRange_ProofOfAbsenceBeforeAnExtension_IsAcceptedWithoutItsChild()
    {
        using FactoryScope factory = new();
        Source source = new();
        ValueHash256 origin = new("0x4000000000000000000000000000000000000000000000000000000000000000");
        ValueHash256 limit = new("0xb0ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff");
        byte[][] proof = [.. source.StorageProof(KeyD, origin), .. source.StorageProof(KeyD, limit)];
        Assert.That(ContainsExtensionChild(Proofs(proof)), Is.False, "guards the premise");

        (AddRangeResult result, bool moreChildrenToRight, _, _) = SnapProviderHelper.AddStorageRange(
            factory.Factory, source.AccountD, [], origin, origin, limit, Proofs(proof));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
            Assert.That(moreChildrenToRight, Is.False);
        }
    }

    [Test]
    public void Stitching_an_extension_checks_the_unresolved_child_at_its_full_path([Values] bool persisted)
    {
        TrieNode child = new(NodeType.Unknown, TestItem.KeccakA);
        TrieNode extension = Nethermind.Trie.TrieNodeFactory.CreateExtension(new byte[] { 1, 2 }, child);
        extension.IsBoundaryProofNode = true;
        using ISnapTree<PathWithStorageSlot> tree = Substitute.For<ISnapTree<PathWithStorageSlot>>();
        tree.IsPersisted(TreePath.FromHexString("b12"), TestItem.KeccakA.ValueHash256).Returns(persisted);

        PatriciaSnapProof.StitchBoundaries([(extension, TreePath.FromHexString("b"))], tree);

        Assert.That(extension.IsBoundaryProofNode, Is.EqualTo(!persisted));
    }

    // The extension is the storage root: on its own it "proves" that no slot follows the origin.
    [Test]
    public void AddStorageRange_ProofOfAbsenceOfOnlyTheRootExtension_IsAnInvalidProofAndTheRangeIsRetriedFromItsOrigin()
    {
        Source source = new();
        ValueHash256 origin = RootExtensionSlot1;
        byte[][] proof = WithoutExtensionChild(source.StorageProof(KeyA, origin));
        Assert.That(proof, Has.Length.EqualTo(1), "guards the premise: the proof is the root extension alone");

        using IContainer container = CreateContainer(source.StateRoot);
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ProgressTracker progressTracker = container.Resolve<ProgressTracker>();
        DrainAccountRangePartition(progressTracker);

        Assert.That(AnswerStorageContinuationWithProofOnly(snapProvider, progressTracker, source.AccountA, origin, proof),
            Is.EqualTo(AddRangeResult.InvalidProof));

        // An invalid proof is the serving peer's failure, so the range goes back to the storage queue from its origin.
        progressTracker.IsFinished(out SnapSyncBatch? retry);
        using (retry)
        {
            Assert.That(retry?.StorageRangeRequest?.StartingHash, Is.EqualTo(origin), "the range is retried from its origin, not completed");
        }
    }

    [Test]
    public void AddStorageRange_ProofOfAbsenceUnderTheRootExtension_IsAcceptedFromTheSnapServer()
    {
        Source source = new();
        ValueHash256 origin = RootExtensionSlot2.IncrementPath();
        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList? proofs) = source.Server.GetStorageRanges(
            source.StateRoot, [source.AccountA], origin, ValueKeccak.MaxValue, 1.MB, CancellationToken.None);
        byte[][] proof;
        try
        {
            Assert.That(slots, Is.Empty, "guards the premise: the server answers with a proof of absence");
            IByteArrayList serverProofs = proofs!;
            proof = [.. Enumerable.Range(0, serverProofs.Count).Select(i => serverProofs[i].ToArray())];
        }
        finally
        {
            slots.DisposeRecursive();
            proofs?.Dispose();
        }

        using IContainer container = CreateContainer(source.StateRoot);
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ProgressTracker progressTracker = container.Resolve<ProgressTracker>();
        DrainAccountRangePartition(progressTracker);

        AddRangeResult result = AnswerStorageContinuationWithProofOnly(snapProvider, progressTracker, source.AccountA, origin, proof);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
            Assert.That(progressTracker.IsSnapGetRangesFinished(), Is.True, "nothing is queued again for the account");
        }
    }

    // Slots made up under the root extension, with only the extension as proof. The extension lies inside the range, so
    // its missing child is caught before the bulk set.
    [Test]
    public void AddStorageRange_SlotsUnderAnExtensionWhoseChildIsNotInTheProof_AreAnInvalidProof()
    {
        Source source = new();
        using FactoryScope scope = new();

        List<PathWithStorageSlot> slots = [];
        for (int nibble = 0; nibble < 16; nibble++)
        {
            for (int i = 0; i < (nibble == 0xa ? 1 : 9); i++)
            {
                byte[] key = Keccak.Compute(new byte[] { (byte)nibble, (byte)i }).BytesToArray();
                key[0] = nibble == 0xa ? (byte)0xab : (byte)((nibble << 4) | (key[0] & 0x0f));
                if (nibble == 0xa) key[1] = (byte)(0x30 | (key[1] & 0x0f));
                slots.Add(new PathWithStorageSlot(new ValueHash256(key), Rlp.Encode(new byte[] { 1 })));
            }
        }
        slots.Sort(static (x, y) => x.Path.CompareTo(y.Path));

        (AddRangeResult result, _, _, _) = SnapProviderHelper.AddStorageRange(
            scope.Factory, source.AccountA, slots, null, ValueKeccak.Zero, null, Proofs(WithoutExtensionChild(source.StorageProof(KeyA, RootExtensionSlot1))));

        Assert.That(result, Is.EqualTo(AddRangeResult.InvalidProof));
    }

    // A made-up account just before leaf D: adding it needs leaf D, which the proof leaves out.
    [Test]
    public void AddAccountRange_EntryReachingALeafTheProofKeepsAsAHash_IsAnInvalidProof()
    {
        Source source = new();
        using FactoryScope scope = new();

        (AddRangeResult result, _, ArrayPoolList<PathWithAccount>? accountsWithStorage,
            ArrayPoolList<ValueHash256>? codeHashes, _) = SnapProviderHelper.AddAccountRange(
            scope.Factory, 0, source.StateRoot, ValueKeccak.Zero, ValueKeccak.MaxValue,
            [MadeUpAccountBeforeD()], Proofs(source.AccountProof(KeyBeforeD)));
        accountsWithStorage?.Dispose();
        codeHashes?.Dispose();

        Assert.That(result, Is.EqualTo(AddRangeResult.InvalidProof));
    }

    // Made-up accounts over every first nibble, enough for the parallel bulk set, the one under f reaching leaf D, which
    // the proof keeps as a hash. No extension lies on this proof, so only the catch around the bulk set rejects the range.
    [Test]
    public void AddAccountRange_ManyEntriesOneReachingALeafTheProofKeepsAsAHash_IsAnInvalidProof()
    {
        Source source = new();
        using FactoryScope scope = new();

        List<PathWithAccount> accounts = [MadeUpAccountBeforeD()];
        for (int nibble = 0; nibble < 0xf; nibble++)
        {
            for (int i = 0; i < 9; i++)
            {
                byte[] key = Keccak.Compute(new byte[] { (byte)nibble, (byte)i }).BytesToArray();
                key[0] = (byte)((nibble << 4) | (key[0] & 0x0f));
                accounts.Add(new PathWithAccount(new ValueHash256(key), Build.An.Account.WithBalance(9).TestObject.ToStruct()));
            }
        }
        accounts.Sort(static (x, y) => x.Path.CompareTo(y.Path));
        Assert.That(accounts, Has.Count.GreaterThanOrEqualTo(PatriciaTree.MinEntriesToParallelizeThreshold), "guards the premise");

        (AddRangeResult result, _, ArrayPoolList<PathWithAccount>? accountsWithStorage,
            ArrayPoolList<ValueHash256>? codeHashes, _) = SnapProviderHelper.AddAccountRange(
            scope.Factory, 0, source.StateRoot, ValueKeccak.Zero, ValueKeccak.MaxValue,
            accounts, Proofs(source.AccountProof(KeyBeforeD)));
        accountsWithStorage?.Dispose();
        codeHashes?.Dispose();

        Assert.That(result, Is.EqualTo(AddRangeResult.InvalidProof));
    }

    // The tree holds only the proof nodes, so a trie failure of the bulk set means the entries or the proof nodes are
    // malformed or do not fit the proof: the peer's doing. Any other failure, such as a local store error, is thrown
    // as it is.
    [TestCaseSource(nameof(OtherBulkSetFailures))]
    public void VerifyAccountRange_BulkSetFailingForAnotherReason_ThrowsThatFailure(Func<Exception> createFailure)
    {
        Exception failure = createFailure();
        ISnapTree<PathWithAccount> tree = Substitute.For<ISnapTree<PathWithAccount>>();
        tree.When(static t => t.BulkSetAndUpdateRootHash(Arg.Any<IReadOnlyList<PathWithAccount>>())).Do(_ => throw failure);
        ISnapTrieFactory factory = Substitute.For<ISnapTrieFactory>();
        factory.CreateStateTree().Returns(tree);

        Assert.That(() => SnapProviderHelper.VerifyAccountRange(
                factory, TestItem.KeccakA, ValueKeccak.Zero, ValueKeccak.MaxValue, [MadeUpAccountBeforeD()], null),
            Throws.Exception.SameAs(failure));
    }

    [Test]
    public void VerifyAccountRange_BulkSetTrieFailure_IsAnInvalidProof()
    {
        ISnapTree<PathWithAccount> tree = Substitute.For<ISnapTree<PathWithAccount>>();
        tree.When(static t => t.BulkSetAndUpdateRootHash(Arg.Any<IReadOnlyList<PathWithAccount>>()))
            .Do(static _ => throw new TrieException("A malformed proof node."));
        ISnapTrieFactory factory = Substitute.For<ISnapTrieFactory>();
        factory.CreateStateTree().Returns(tree);

        Assert.That(SnapProviderHelper.VerifyAccountRange(
                factory, TestItem.KeccakA, ValueKeccak.Zero, ValueKeccak.MaxValue, [MadeUpAccountBeforeD()], null),
            Is.EqualTo(AddRangeResult.InvalidProof));
    }

    private static IEnumerable<TestCaseData> OtherBulkSetFailures()
    {
        yield return new TestCaseData((Func<Exception>)(static () => new InvalidOperationException("A local failure.")))
            .SetName("{m}(InvalidOperationException)");
    }

    // A proof of absence for [0x40.., 0xb1ff..]: the limit runs through the extension, whose keys B and C lie in the
    // range, and the start does not reach it.
    [Test]
    public void AddStorageRange_ProofOfAbsenceWhoseLimitRunsThroughAnExtensionWhoseChildIsNotInTheProof_IsAnInvalidProof()
    {
        using FactoryScope factory = new();
        Source source = new();
        ValueHash256 origin = new("0x4000000000000000000000000000000000000000000000000000000000000000");
        ValueHash256 limit = new("0xb1ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff");
        byte[][] proof = [.. source.StorageProof(KeyD, origin), .. WithoutExtensionChild(source.StorageProof(KeyD, limit))];

        (AddRangeResult result, _, _, _) = SnapProviderHelper.AddStorageRange(
            factory.Factory, source.AccountD, [], origin, origin, limit, Proofs(proof));

        Assert.That(result, Is.EqualTo(AddRangeResult.InvalidProof));
    }

    /// <summary>
    /// A range ending at B persists neither leaf B nor the nodes above it, as their paths reach past B. The range from
    /// the slot after B persists leaf B from its own proof and stitches up to the root when it continues the run of
    /// the first at the same root; when it starts a run of its own they are left to healing, the root with them.
    /// </summary>
    [Test]
    public void AddStorageRange_NodesReachingPastARange_ArePersistedOnlyByTheRangeContinuingItsRun([Values] bool continuesRun)
    {
        Source source = new();
        using FactoryScope scope = new();
        ValueHash256 afterB = KeyB.IncrementPath();

        (AddRangeResult first, bool moreAfterFirst, _, _) = SnapProviderHelper.AddStorageRange(
            scope.Factory, source.AccountD, [source.SlotEntry(KeyA), source.SlotEntry(KeyB)], ValueKeccak.Zero, ValueKeccak.Zero, null,
            Proofs([.. source.StorageProof(KeyD, ValueKeccak.Zero), .. source.StorageProof(KeyD, KeyB)]));
        (AddRangeResult second, _, _, bool isRootPersisted) = SnapProviderHelper.AddStorageRange(
            scope.Factory, source.AccountD, [source.SlotEntry(KeyC), source.SlotEntry(KeyD)], afterB, continuesRun ? ValueKeccak.Zero : afterB, null,
            Proofs([.. source.StorageProof(KeyD, afterB), .. source.StorageProof(KeyD, KeyD)]));

        using ISnapTree<PathWithStorageSlot> tree = scope.Factory.CreateStorageTree(KeyD);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((first, moreAfterFirst, second), Is.EqualTo((AddRangeResult.OK, true, AddRangeResult.OK)));
            Assert.That(tree.IsPersisted(TreePath.FromHexString("b10"), ValueKeccak.Compute(source.StorageProof(KeyD, KeyB)[^1])), Is.EqualTo(continuesRun), "leaf B");
            Assert.That(isRootPersisted, Is.EqualTo(continuesRun), "root");
        }
    }

    // The proof for the slot after B ends at leaf B, alone under its path, so no slot can lie there.
    [Test]
    public void AddStorageRange_SlotUnderTheLeafBeforeTheRange_IsAnInvalidProof()
    {
        Source source = new();
        using FactoryScope scope = new();
        ValueHash256 afterB = KeyB.IncrementPath();

        (AddRangeResult result, _, _, _) = SnapProviderHelper.AddStorageRange(
            scope.Factory, source.AccountD, [source.SlotEntry(afterB)], afterB, afterB, null, Proofs(source.StorageProof(KeyD, afterB)));

        Assert.That(result, Is.EqualTo(AddRangeResult.InvalidProof));
    }

    // A proof of absence for [0x10.., max] made of the root extension alone, which lies inside the range with both slots.
    [Test]
    public void AddStorageRange_ProofOfAbsenceOfARootExtensionInsideTheRange_IsAnInvalidProof()
    {
        using FactoryScope factory = new();
        Source source = new();
        ValueHash256 origin = new("0x1000000000000000000000000000000000000000000000000000000000000000");
        byte[][] proof = source.StorageProof(KeyA, origin);
        Assert.That(proof, Has.Length.EqualTo(1), "guards the premise: the proof of the origin is the root extension alone");

        (AddRangeResult result, _, _, _) = SnapProviderHelper.AddStorageRange(
            factory.Factory, source.AccountA, [], origin, origin, null, Proofs(proof));

        Assert.That(result, Is.EqualTo(AddRangeResult.InvalidProof));
    }

    [Test]
    public void HandleResponse_RangesWhoseEntriesDoNotFitTheProof_GetThePeerReported()
    {
        Source source = new();
        using IContainer container = CreateContainer(source.StateRoot);
        ProgressTracker progressTracker = container.Resolve<ProgressTracker>();
        // Built without the peer pool: the pool would gate every request on an allocatable peer, and none is registered.
        Synchronization.SnapSync.SnapSyncFeed feed = new(container.Resolve<SnapProvider>(), LimboLogs.Instance);
        PeerInfo peer = new(Substitute.For<ISyncPeer>());
        // A success from another peer, so the feed does not take the failures below for a stale pivot of its only peer.
        feed.AnalyzeResponsePerPeer(AddRangeResult.OK, new PeerInfo(Substitute.For<ISyncPeer>()));

        List<SyncResponseHandlingResult> results = [];
        for (int i = 0; i <= Synchronization.SnapSync.SnapSyncFeed.AllowedInvalidResponses; i++)
        {
            progressTracker.IsFinished(out SnapSyncBatch? batch);
            Assert.That(batch?.AccountRangeRequest?.StartingHash, Is.EqualTo(ValueKeccak.Zero), "the range is offered again");
            batch!.AccountRangeResponse = new AccountsAndProofs
            {
                PathAndAccounts = new ArrayPoolList<PathWithAccount>(1) { MadeUpAccountBeforeD() },
                Proofs = Proofs(source.AccountProof(KeyBeforeD))
            };

            // The feed disposes the batch.
            results.Add(feed.HandleResponse(batch, peer));
        }

        // Each invalid range is no progress from the serving peer, and the one past the allowance marks it lesser quality.
        Assert.That(results, Is.EqualTo(Enumerable.Repeat(SyncResponseHandlingResult.NoProgress, Synchronization.SnapSync.SnapSyncFeed.AllowedInvalidResponses)
            .Append(SyncResponseHandlingResult.LesserQuality)));
    }

    [Test]
    public void RefreshAccounts_AccountUnderAnExtensionWhoseChildIsNotInTheProof_IsRetriedRatherThanDropped()
    {
        Source source = new();
        using IContainer container = CreateContainer(source.StateRoot);
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ProgressTracker progressTracker = container.Resolve<ProgressTracker>();
        DrainAccountRangePartition(progressTracker);

        PathWithAccount refreshed = new(KeyB, Build.An.Account.WithStorageRoot(TestItem.KeccakG).TestObject.ToStruct());
        progressTracker.EnqueueAccountRefresh(refreshed, ValueKeccak.Zero, Keccak.MaxValue);
        progressTracker.IsFinished(out SnapSyncBatch? refresh);
        using (refresh)
        {
            Assert.That(refresh?.AccountsToRefreshRequest, Is.Not.Null);
            refresh!.AccountsToRefreshResponse = new AccountsAndProofs
            {
                PathAndAccounts = new ArrayPoolList<PathWithAccount>(1) { source.AccountEntry(KeyD) },
                Proofs = Proofs(WithoutExtensionChild(source.AccountProof(KeyB)))
            };

            Assert.That(snapProvider.RefreshAccounts(refresh.AccountsToRefreshRequest!, refresh.AccountsToRefreshResponse),
                Is.EqualTo(AddRangeResult.DifferentRootHash), "the reply does not prove that the account is gone");
            snapProvider.ReleaseRequest(refresh, responseHandled: true);
        }

        progressTracker.IsFinished(out SnapSyncBatch? retry);
        using (retry)
        {
            Assert.That(retry?.AccountsToRefreshRequest, Is.Not.Null, "the account is refreshed again");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retry!.AccountsToRefreshRequest!.Paths[0].PathAndAccount?.Path, Is.EqualTo(KeyB));
                Assert.That(refreshed.Account.StorageRoot, Is.EqualTo(TestItem.KeccakG), "nothing was adopted");
            }
        }
    }

    [Test]
    public void RefreshAccounts_AccountUnderAnExtension_IsVerifiedFromTheSnapServer()
    {
        Source source = new();
        using IContainer container = CreateContainer(source.StateRoot);
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ProgressTracker progressTracker = container.Resolve<ProgressTracker>();
        DrainAccountRangePartition(progressTracker);

        PathWithAccount refreshed = new(KeyB, Build.An.Account.WithStorageRoot(TestItem.KeccakG).TestObject.ToStruct());
        progressTracker.EnqueueAccountRefresh(refreshed, ValueKeccak.Zero, Keccak.MaxValue);
        progressTracker.IsFinished(out SnapSyncBatch? refresh);
        using (refresh)
        {
            (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
                source.Server.GetAccountRanges(source.StateRoot, KeyB, KeyB.IncrementPath(), 4000, CancellationToken.None);
            refresh!.AccountsToRefreshResponse = new AccountsAndProofs { PathAndAccounts = accounts, Proofs = proofs };

            Assert.That(snapProvider.RefreshAccounts(refresh.AccountsToRefreshRequest!, refresh.AccountsToRefreshResponse), Is.EqualTo(AddRangeResult.OK));
            snapProvider.ReleaseRequest(refresh, responseHandled: true);
        }

        // A verified refresh is recorded as the account's evidence at that root, never written into the shared entry.
        using StorageRange probe = new() { Accounts = new ArrayPoolList<PathWithAccount>(1) { refreshed }, RootHash = source.StateRoot };
        SnapProvider.AccountEvidence? evidence = snapProvider.CaptureStorageEvidence(probe).Accounts[0];
        Assert.That(evidence?.Account?.StorageRoot, Is.EqualTo(source.Accounts[KeyB].StorageRoot), "the proven storage root is adopted");
    }

    private static readonly ValueHash256 DeletedKey = new("0x17aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
    private static readonly ValueHash256 KeptKey = new("0x50aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
    private static readonly ValueHash256[] LaterKeys =
    [
        new("0x90aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
        new("0xd0aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
    ];

    // Range 1 at the first root writes every key. At the second root the key under nibble 1 is gone, and range 2 runs
    // from after the kept key, so the root branch is its left boundary with an empty child where the deleted key was.
    // That branch reaches before the run start, so range 2 neither persists nor cleans it: the slot is left to healing,
    // which replaces the stored root branch.
    [Test]
    public void AddStorageRange_AfterTheRootMoves_LeavesTheSlotBeforeTheRunToHealing()
    {
        using FactoryScope scope = new();
        ValueHash256 origin = KeptKey.IncrementPath();

        Versioned first = Versioned.WithStorage(KeyA, [DeletedKey, KeptKey, .. LaterKeys]);
        AssertOk(first.AddStorageRange(scope.Factory, ValueKeccak.Zero), "range 1");
        Assert.That(scope.HasSlot(KeyA, DeletedKey), Is.True, "guards the premise: range 1 wrote the slot");

        Versioned second = Versioned.WithStorage(KeyA, [KeptKey, .. LaterKeys]);
        AssertOk(second.AddStorageRange(scope.Factory, origin), "range 2");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scope.HasSlot(KeyA, DeletedKey), Is.True, "no node reaching before the run start is cleaned");
            Assert.That(scope.HasSlot(KeyA, KeptKey), Is.True);
            Assert.That(scope.HasSlot(KeyA, LaterKeys[^1]), Is.True);
        }
    }

    [Test]
    public void AddAccountRange_AfterTheRootMoves_DeletesTheAccountTheNewRootNoLongerHas()
    {
        using FactoryScope scope = new();
        ValueHash256 origin = KeptKey.IncrementPath();

        Versioned first = Versioned.WithAccounts([DeletedKey, KeptKey, .. LaterKeys]);
        AssertOk(first.AddAccountRange(scope.Factory, ValueKeccak.Zero), "range 1");
        Assert.That(scope.HasAccount(DeletedKey), Is.True, "guards the premise: range 1 wrote the account");

        Versioned second = Versioned.WithAccounts([KeptKey, .. LaterKeys]);
        AssertOk(second.AddAccountRange(scope.Factory, origin), "range 2");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scope.HasAccount(DeletedKey), Is.False);
            Assert.That(scope.HasAccount(KeptKey), Is.True);
            Assert.That(scope.HasAccount(LaterKeys[^1]), Is.True);
        }
    }

    [Test]
    public void AddAccountRange_WhenAnExtensionFitsTheCommitBound_CleansOnlyItsOwnedPartition()
    {
        using FactoryScope scope = new();
        ValueHash256 inside = TreePath.FromHexString("b0").ToLowerBoundPath();
        ValueHash256 outside = TreePath.FromHexString("b3").ToLowerBoundPath();
        ValueHash256 origin = TreePath.FromHexString("b10").ToLowerBoundPath();
        ValueHash256 limit = TreePath.FromHexString("b2").ToUpperBoundPath();
        AssertOk(Versioned.WithAccounts([inside, outside]).AddAccountRange(scope.Factory, ValueKeccak.Zero), "first root");

        Source source = new();
        (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
            source.Server.GetAccountRanges(source.StateRoot, origin, limit, 1.MB, CancellationToken.None);
        using (accounts)
        using (proofs)
        {
            (AddRangeResult result, _, ArrayPoolList<PathWithAccount>? accountsWithStorage,
                ArrayPoolList<ValueHash256>? codeHashes, _) = SnapProviderHelper.AddAccountRange(
                scope.Factory, 0, source.StateRoot, origin, limit, accounts, proofs, inside);
            accountsWithStorage?.Dispose();
            codeHashes?.Dispose();
            AssertOk(result, "bounded range");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scope.HasAccount(inside), Is.False);
            Assert.That(scope.HasAccount(outside), Is.True);
            Assert.That(scope.HasAccount(KeyB), Is.True);
        }
    }

    [Test]
    public void Complete_storage_root_replacement_removes_old_flat_slots([Values] bool singletonProof)
    {
        using FactoryScope scope = new();
        Versioned first = Versioned.WithStorage(KeyA, [DeletedKey, KeptKey, .. LaterKeys]);
        AssertOk(first.AddStorageRange(scope.Factory, ValueKeccak.Zero), "first root");
        Assert.That(scope.HasSlot(KeyA, DeletedKey), Is.True);

        Versioned second = Versioned.WithStorage(KeyA, [KeptKey]);
        AssertOk(second.AddStorageRange(scope.Factory, ValueKeccak.Zero, singletonProof), "replacement root");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scope.HasSlot(KeyA, DeletedKey), Is.False);
            Assert.That(scope.HasSlot(KeyA, KeptKey), Is.True);
            Assert.That(scope.HasSlot(KeyA, LaterKeys[^1]), Is.False);
        }
    }

    // Cleanup removes stale data the verified root no longer has; an account with nothing stored has none. Walking a
    // complete tree anyway wrote two range deletes per slot, each scanning three columns, and a node tombstone for each
    // nibble of every slot key: about 60 writes per slot, which made flat snap sync several times slower.
    [Test]
    public void AddStorageRange_CompleteTreeOfAnAccountWithNothingStored_DeletesNothing()
    {
        using FactoryScope scope = new();
        ValueHash256[] slots = [.. Enumerable.Range(0, 64).Select(static i => ValueKeccak.Compute(BitConverter.GetBytes(i)))];
        Versioned version = Versioned.WithStorage(KeyA, slots);
        Assert.That(version.StorageRangeHasProof(ValueKeccak.Zero), Is.False, "guards the premise: a complete tree comes without a proof");

        AssertOk(version.AddStorageRange(scope.Factory, ValueKeccak.Zero), "complete tree");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scope.HasSlot(KeyA, slots[^1]), Is.True, "guards the premise: the tree was committed");
            Assert.That(scope.Deletes, Is.Zero);
            Assert.That(scope.Probes, Is.EqualTo(1));
        }
    }

    // The same for a proven range: its boundary nodes are cleaned one by one, and the empty cleanup bounds are found once.
    [Test]
    public void AddStorageRange_ProvenRangeOfAnAccountWithNothingStored_DeletesNothing()
    {
        using FactoryScope scope = new();
        ValueHash256[] slots = [.. Enumerable.Range(0, 64).Select(static i => ValueKeccak.Compute(BitConverter.GetBytes(i)))];
        ValueHash256 origin = new("0x8000000000000000000000000000000000000000000000000000000000000000");
        Versioned version = Versioned.WithStorage(KeyA, slots);
        Assert.That(version.StorageRangeHasProof(origin), Is.True, "guards the premise: a range from an origin comes with a proof");

        AssertOk(version.AddStorageRange(scope.Factory, origin), "proven range");

        ValueHash256 last = slots.Max();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scope.HasSlot(KeyA, last), Is.True, "guards the premise: the range was committed");
            Assert.That(scope.Deletes, Is.Zero);
            Assert.That(scope.Probes, Is.EqualTo(1));
        }
    }

    private static void AssertOk(AddRangeResult result, string range) =>
        Assert.That(result, Is.EqualTo(AddRangeResult.OK), range);

    /// <summary>A state at one root, with an honest snap server over it.</summary>
    private sealed class Versioned
    {
        private readonly TestTrieSnapStateServer _server;
        private readonly Hash256 _stateRoot;
        private readonly PathWithAccount? _account;
        private readonly byte[]? _singletonStorageProof;

        private Versioned(TestRawTrieStore store, Hash256 stateRoot, PathWithAccount? account, byte[]? singletonStorageProof = null)
        {
            _server = new TestTrieSnapStateServer(store, LimboLogs.Instance);
            _stateRoot = stateRoot;
            _account = account;
            _singletonStorageProof = singletonStorageProof;
        }

        public static Versioned WithStorage(in ValueHash256 accountPath, ValueHash256[] slots)
        {
            TestRawTrieStore store = new(new TestMemDb());
            StorageTree storage = new(store.GetTrieStore(accountPath.ToCommitment()), LimboLogs.Instance);
            foreach (ValueHash256 slot in slots) storage.Set(slot, Rlp.Encode(slot.Bytes[..4]), false);
            byte[]? singletonStorageProof = null;
            if (slots.Length == 1)
            {
                storage.UpdateRootHash();
                singletonStorageProof = storage.RootRef!.FullRlp.AsSpan().ToArray();
            }
            storage.Commit();

            Account account = Build.An.Account.WithBalance(1).TestObject.WithChangedStorageRoot(storage.RootHash);
            StateTree state = new(store.GetTrieStore(null), LimboLogs.Instance);
            state.Set(accountPath.ToCommitment(), account);
            state.Commit();
            return new Versioned(store, state.RootHash, new PathWithAccount(accountPath, account.ToStruct()), singletonStorageProof);
        }

        public static Versioned WithAccounts(ValueHash256[] paths)
        {
            TestRawTrieStore store = new(new TestMemDb());
            StateTree state = new(store.GetTrieStore(null), LimboLogs.Instance);
            foreach (ValueHash256 path in paths) state.Set(path.ToCommitment(), Build.An.Account.WithBalance(path.Bytes[0]).TestObject);
            state.Commit();
            return new Versioned(store, state.RootHash, null);
        }

        public AddRangeResult AddStorageRange(ISnapTrieFactory factory, in ValueHash256 origin, bool? singletonProof = null)
        {
            PathWithAccount account = _account!;
            (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList? proofs) = _server.GetStorageRanges(
                _stateRoot, [account], origin, ValueKeccak.MaxValue, 1.MB, CancellationToken.None);
            try
            {
                using IByteArrayList? singleton = singletonProof == true ? Proofs([_singletonStorageProof!]) : null;
                return SnapProviderHelper.AddStorageRange(factory, account, slots[0], origin, origin, null,
                    singletonProof is null ? proofs : singleton).result;
            }
            finally
            {
                slots.DisposeRecursive();
                proofs?.Dispose();
            }
        }

        public bool StorageRangeHasProof(in ValueHash256 origin)
        {
            (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList? proofs) = _server.GetStorageRanges(
                _stateRoot, [_account!], origin, ValueKeccak.MaxValue, 1.MB, CancellationToken.None);
            slots.DisposeRecursive();
            using (proofs) return proofs is { Count: > 0 };
        }

        public AddRangeResult AddAccountRange(ISnapTrieFactory factory, in ValueHash256 origin)
        {
            (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
                _server.GetAccountRanges(_stateRoot, origin, ValueKeccak.MaxValue, 1.MB, CancellationToken.None);
            using (accounts)
            using (proofs)
            {
                (AddRangeResult result, _, ArrayPoolList<PathWithAccount>? accountsWithStorage,
                    ArrayPoolList<ValueHash256>? codeHashes, _) = SnapProviderHelper.AddAccountRange(
                    factory, 0, _stateRoot, origin, ValueKeccak.MaxValue, accounts, proofs);
                accountsWithStorage?.Dispose();
                codeHashes?.Dispose();
                return result;
            }
        }
    }

    /// <summary>
    /// Holds the flat snap trees, which build a range's trie as node records, to the trie nodes that a trie of
    /// <see cref="TrieNode"/>s committed through <see cref="TestSnapUpperBoundAdapter"/> persists from the same ranges.
    /// </summary>
    [Test]
    public void AddRanges_FlatNodeRecords_PersistTheTrieNodesOfATrieNodeCommit([Values] bool storage, [Values] bool shuffled)
    {
        Func<ISnapTrieFactory, (AddRangeResult Result, bool IsRootPersisted)>[] ranges = ParityRanges(storage);
        if (shuffled) new Random(7).Shuffle(ranges);

        using SnapshotableMemColumnsDb<FlatDbColumns> recordDb = new();
        using SnapshotableMemColumnsDb<FlatDbColumns> trieNodeDb = new();
        FlatSnapTrieFactory recordFactory = new(
            new RocksDbPersistence(recordDb, LimboLogs.Instance, NullTrieNodeLog.Instance),
            Substitute.For<IPersistenceManager>(), recordDb, new MemDb(), new TestSyncConfig(), LimboLogs.Instance);
        TrieNodeFactory trieNodeFactory = new(new RocksDbPersistence(trieNodeDb, LimboLogs.Instance, NullTrieNodeLog.Instance));

        foreach (Func<ISnapTrieFactory, (AddRangeResult Result, bool IsRootPersisted)> addRange in ranges)
        {
            (AddRangeResult Result, bool IsRootPersisted) expected = addRange(trieNodeFactory);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(expected.Result, Is.EqualTo(AddRangeResult.OK), "guards the premise");
                Assert.That(addRange(recordFactory), Is.EqualTo(expected));
            }
        }

        Assert.That(TrieNodes(recordDb), Is.EqualTo(TrieNodes(trieNodeDb)).And.Not.Empty);
    }

    /// <summary>The ranges, of a few kilobytes each, that an honest snap server returns over a trie of keys sharing prefixes of every length, ending with a proof of absence.</summary>
    /// <param name="storage">Whether the ranges are of one account's storage rather than of the state.</param>
    private static Func<ISnapTrieFactory, (AddRangeResult Result, bool IsRootPersisted)>[] ParityRanges(bool storage)
    {
        ValueHash256[] keys = RandomKeys();
        TestRawTrieStore store = new(new TestMemDb());
        StateTree state = new(store.GetTrieStore(null), LimboLogs.Instance);
        Account ownerAccount = Build.An.Account.WithBalance(1).TestObject;
        if (storage)
        {
            StorageTree storageTree = new(store.GetTrieStore(keys[0].ToCommitment()), LimboLogs.Instance);
            foreach (ValueHash256 key in keys) storageTree.Set(key, Rlp.Encode(key.Bytes[..4]), false);
            storageTree.Commit();
            ownerAccount = ownerAccount.WithChangedStorageRoot(storageTree.RootHash);
            state.Set(keys[0].ToCommitment(), ownerAccount);
        }
        else
        {
            for (int i = 0; i < keys.Length; i++) state.Set(keys[i].ToCommitment(), Build.An.Account.WithBalance((ulong)i + 1).TestObject);
        }

        state.Commit();
        Hash256 stateRoot = state.RootHash;
        PathWithAccount owner = new(keys[0], ownerAccount.ToStruct());
        TestTrieSnapStateServer server = new(store, LimboLogs.Instance);
        List<Func<ISnapTrieFactory, (AddRangeResult Result, bool IsRootPersisted)>> ranges = [];
        ValueHash256 origin = ValueKeccak.Zero;
        while (true)
        {
            ValueHash256 start = origin;
            byte[][] proof;
            ValueHash256[] paths;
            if (storage)
            {
                (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList? proofs) =
                    server.GetStorageRanges(stateRoot, [owner], start, ValueKeccak.MaxValue, ParityRangeBytes, CancellationToken.None);
                PathWithStorageSlot[] entries = slots.Count == 0 ? [] : [.. slots[0]];
                proof = Copy(proofs);
                paths = [.. entries.Select(static entry => entry.Path)];
                slots.DisposeRecursive();
                proofs?.Dispose();
                ranges.Add(factory =>
                {
                    using IByteArrayList rangeProofs = Proofs(proof);
                    (AddRangeResult result, _, _, bool isRootPersisted) = SnapProviderHelper.AddStorageRange(factory, owner, entries, start, ValueKeccak.Zero, ValueKeccak.MaxValue, rangeProofs);
                    return (result, isRootPersisted);
                });
            }
            else
            {
                (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
                    server.GetAccountRanges(stateRoot, start, ValueKeccak.MaxValue, ParityRangeBytes, CancellationToken.None);
                PathWithAccount[] entries = [.. accounts];
                proof = Copy(proofs);
                paths = [.. entries.Select(static entry => entry.Path)];
                accounts.Dispose();
                proofs.Dispose();
                ranges.Add(factory =>
                {
                    using IByteArrayList rangeProofs = Proofs(proof);
                    (AddRangeResult result, _, ArrayPoolList<PathWithAccount>? accountsWithStorage,
                        ArrayPoolList<ValueHash256>? codeHashes, _) = SnapProviderHelper.AddAccountRange(
                        factory, 0, stateRoot, start, ValueKeccak.MaxValue, entries, rangeProofs);
                    accountsWithStorage?.Dispose();
                    codeHashes?.Dispose();
                    return (result, false);
                });
            }

            if (paths.Length == 0) break;

            origin = paths[^1].IncrementPath();
        }

        Assert.That(ranges, Has.Count.GreaterThan(10), "guards the premise: the keys span many ranges");
        return [.. ranges];
    }

    /// <summary>Random keys, every other one sharing a prefix with an earlier one, so the trie holds extensions and embedded nodes at every depth.</summary>
    private static ValueHash256[] RandomKeys()
    {
        Random random = new(42);
        List<ValueHash256> keys = [];
        byte[] key = new byte[ValueHash256.MemorySize];
        while (keys.Count < ParityKeyCount)
        {
            random.NextBytes(key);
            if (keys.Count % 2 == 1) keys[random.Next(keys.Count)].Bytes[..random.Next(1, ValueHash256.MemorySize)].CopyTo(key);
            ValueHash256 candidate = new(key);
            if (!keys.Contains(candidate)) keys.Add(candidate);
        }

        return [.. keys];
    }

    private static byte[][] Copy(IByteArrayList? proofs) => proofs is null ? [] : [.. Enumerable.Range(0, proofs.Count).Select(i => proofs[i].ToArray())];

    private static Dictionary<string, string?> TrieNodes(SnapshotableMemColumnsDb<FlatDbColumns> db) =>
        TrieNodeColumns
            .SelectMany(column => db.GetColumnDb(column).GetAll().Select(node => ($"{column}:{node.Key.ToHexString()}", node.Value?.ToHexString())))
            .ToDictionary();

    private static PathWithAccount MadeUpAccountBeforeD() => new(KeyBeforeD, Build.An.Account.WithBalance(9).TestObject.ToStruct());

    private static ContainerBuilder CreateContainerBuilder(Hash256 stateRoot) =>
        new ContainerBuilder()
            .AddModule(new TestSynchronizerModule(new TestSyncConfig { SnapSyncAccountRangePartitionCount = 1 }))
            .WithSuggestedHeaderOfStateRoot(stateRoot);

    private static IContainer CreateContainer(Hash256 stateRoot) => CreateContainerBuilder(stateRoot).Build();

    private static IByteArrayList Proofs(byte[][] nodes) => new ByteArrayListAdapter(nodes.ToPooledList());

    private static TrieNode Decode(ReadOnlySpan<byte> rlp)
    {
        TrieNode node = new(NodeType.Unknown, rlp.ToArray());
        node.ResolveNode(NullTrieNodeResolver.Instance, TreePath.Empty);
        return node;
    }

    /// <summary>The nodes of a key's proof down to the first extension node, without the nodes below it.</summary>
    private static byte[][] WithoutExtensionChild(byte[][] proof)
    {
        List<byte[]> nodes = [];
        foreach (byte[] node in proof)
        {
            nodes.Add(node);
            if (Decode(node).IsExtension) break;
        }

        Assert.That(nodes, Has.Count.LessThan(proof.Length), "guards the premise: the proof runs through an extension");
        return [.. nodes];
    }

    private static bool ContainsExtensionChild(IByteArrayList proofs)
    {
        HashSet<ValueHash256> hashes = [];
        List<TrieNode> nodes = [];
        for (int i = 0; i < proofs.Count; i++)
        {
            hashes.Add(ValueKeccak.Compute(proofs[i]));
            nodes.Add(Decode(proofs[i]));
        }

        Assert.That(nodes.Any(static n => n.IsExtension), "guards the premise: the proof holds an extension");
        return nodes.Any(n => n.IsExtension && n.GetChildHashAsValueKeccak(1, out ValueHash256 child) && hashes.Contains(child));
    }

    private static void DrainAccountRangePartition(ProgressTracker progressTracker)
    {
        progressTracker.IsFinished(out SnapSyncBatch? batch);
        ValueHash256 partitionLimit = batch!.AccountRangeRequest!.LimitHash!.Value;
        progressTracker.UpdateAccountRangePartitionProgress(partitionLimit, Keccak.MaxValue, false);
        progressTracker.ReportAccountRangePartitionFinished(partitionLimit);
        batch.Dispose();
    }

    /// <summary>Queues a storage continuation from <paramref name="origin"/> and answers it with no slot list and only <paramref name="proof"/>.</summary>
    private static AddRangeResult AnswerStorageContinuationWithProofOnly(
        SnapProvider snapProvider, ProgressTracker progressTracker, PathWithAccount account, ValueHash256 origin, byte[][] proof)
    {
        progressTracker.EnqueueNextSlot(new StorageRange
        {
            Accounts = new ArrayPoolList<PathWithAccount>(1) { account },
            StartingHash = origin,
            LimitHash = Keccak.MaxValue
        });

        progressTracker.IsFinished(out SnapSyncBatch? batch);
        using (batch)
        {
            Assert.That(batch?.StorageRangeRequest, Is.Not.Null);
            batch!.StorageRangeResponse = new SlotsAndProofs
            {
                PathsAndSlots = new ArrayPoolList<IOwnedReadOnlyList<PathWithStorageSlot>>(0),
                Proofs = Proofs(proof),
            };

            AddRangeResult result = snapProvider.AddStorageRange(batch.StorageRangeRequest!, batch.StorageRangeResponse);
            snapProvider.ReleaseRequest(batch, responseHandled: true);
            return result;
        }
    }

    private sealed class FactoryScope : IDisposable
    {
        private readonly SnapshotableMemColumnsDb<FlatDbColumns>? _flatDb;
        private readonly DeleteCountingPersistence? _persistence;

        public FactoryScope()
        {
            _flatDb = new SnapshotableMemColumnsDb<FlatDbColumns>();
            _persistence = new DeleteCountingPersistence(new RocksDbPersistence(_flatDb, LimboLogs.Instance, NullTrieNodeLog.Instance));
            Factory = new FlatSnapTrieFactory(
                _persistence, Substitute.For<IPersistenceManager>(), _flatDb, new MemDb(), new TestSyncConfig(), LimboLogs.Instance);
        }

        public ISnapTrieFactory Factory { get; }

        /// <summary>How many deletes, of single trie nodes or of ranges, the factory's write batches were given.</summary>
        public int Deletes => _persistence!.Deletes;

        /// <summary>How many times boundary cleanup asked a batch whether a storage range holds anything.</summary>
        public int Probes => _persistence!.Probes;

        /// <summary>Whether flat storage holds <paramref name="slot"/> of the account at <paramref name="account"/>.</summary>
        public bool HasSlot(in ValueHash256 account, in ValueHash256 slot)
        {
            using IPersistence.IPersistenceReader reader = _persistence!.CreateReader();
            UInt256 value = default;
            return reader.TryGetStorageRaw(account, slot, ref value);
        }

        /// <summary>Whether flat state holds the account at <paramref name="path"/>.</summary>
        public bool HasAccount(in ValueHash256 path)
        {
            using IPersistence.IPersistenceReader reader = _persistence!.CreateReader();
            return reader.GetAccountRaw(path) is not null;
        }

        public void Dispose() => _flatDb?.Dispose();
    }

    /// <summary>Counts the deletes, of single trie nodes or of ranges, and the emptiness probes given to the write batches of <paramref name="inner"/>.</summary>
    private sealed class DeleteCountingPersistence(IPersistence inner) : IPersistence
    {
        private int _deletes;
        private int _probes;
        public int Deletes => _deletes;
        public int Probes => _probes;

        public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None) => inner.CreateReader(flags);
        public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None) =>
            new Batch(inner.CreateWriteBatch(from, to, flags), this);
        public IPersistence.IAtomicPersistenceBatch CreateAtomicWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None) =>
            new AtomicBatch(inner.CreateAtomicWriteBatch(from, to, flags), this);
        public void Flush() => inner.Flush();
        public void Clear() => inner.Clear();

        private void Count() => Interlocked.Increment(ref _deletes);
        private void CountProbe() => Interlocked.Increment(ref _probes);

        private sealed class AtomicBatch(IPersistence.IAtomicPersistenceBatch batch, DeleteCountingPersistence counter)
            : Batch(batch, counter), IPersistence.IAtomicPersistenceBatch
        {
            public void Commit() => ((IPersistence.IAtomicPersistenceBatch)Inner).Commit();
        }

        private class Batch(IPersistence.IWriteBatch batch, DeleteCountingPersistence counter) : IPersistence.IWriteBatch
        {
            protected IPersistence.IWriteBatch Inner => batch;

            public void Dispose() => batch.Dispose();
            public void SelfDestruct(Address addr) => batch.SelfDestruct(addr);
            public void SetAccount(Address addr, Account? account) => batch.SetAccount(addr, account);
            public void SetStorage(Address addr, in UInt256 slot, in UInt256? value) => batch.SetStorage(addr, slot, value);
            public void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp) => batch.SetStateTrieNode(path, rlp);
            public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp) => batch.SetStorageTrieNode(address, path, rlp);
            public void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue) => batch.SetStorageRawEncoded(addrHash, slotHash, rlpValue);
            public void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account) => batch.SetAccountRaw(addrHash, account);
            public void SetMigrationCursor(in MigrationCursor? cursor) => batch.SetMigrationCursor(cursor);

            public bool IsStorageRangeEmpty(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to)
            {
                counter.CountProbe();
                return batch.IsStorageRangeEmpty(addressHash, from, to);
            }

            public void DeleteStateTrieNode(in TreePath path)
            {
                counter.Count();
                batch.DeleteStateTrieNode(path);
            }

            public void DeleteStorageTrieNode(in ValueHash256 address, in TreePath path)
            {
                counter.Count();
                batch.DeleteStorageTrieNode(address, path);
            }

            public void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath)
            {
                counter.Count();
                batch.DeleteAccountRange(fromPath, toPath);
            }

            public void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath)
            {
                counter.Count();
                batch.DeleteStorageRange(addressHash, fromPath, toPath);
            }

            public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount)
            {
                counter.Count();
                batch.SelfDestructRange(fromPath, toPath, keptAccount);
            }

            public void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to)
            {
                counter.Count();
                batch.DeleteStateTrieNodeRange(from, to);
            }

            public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to)
            {
                counter.Count();
                batch.DeleteStorageTrieNodeRange(addressHash, from, to);
            }

            public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to, Action? beforeDelete)
            {
                counter.Count();
                batch.DeleteStorageTrieNodeRange(addressHash, from, to, beforeDelete);
            }
        }
    }

    /// <summary>The state described on the class, with an honest snap server over it.</summary>
    private sealed class Source
    {
        private readonly StateTree _state;

        public Source()
        {
            TestRawTrieStore store = new(new TestMemDb());

            StorageTree storageA = new(store.GetTrieStore(KeyA.ToCommitment()), LimboLogs.Instance);
            storageA.Set(RootExtensionSlot1, SlotValue(RootExtensionSlot1), false);
            storageA.Set(RootExtensionSlot2, SlotValue(RootExtensionSlot2), false);
            storageA.Commit();

            StorageTree storageD = new(store.GetTrieStore(KeyD.ToCommitment()), LimboLogs.Instance);
            foreach (ValueHash256 key in Keys) storageD.Set(key, SlotValue(key), false);
            storageD.Commit();

            for (int i = 0; i < Keys.Length; i++)
            {
                Account account = Build.An.Account.WithBalance((ulong)(i + 1)).TestObject;
                if (Keys[i] == KeyA) account = account.WithChangedStorageRoot(storageA.RootHash);
                if (Keys[i] == KeyD) account = account.WithChangedStorageRoot(storageD.RootHash);
                Accounts[Keys[i]] = account;
            }

            _state = new StateTree(store.GetTrieStore(null), LimboLogs.Instance);
            foreach ((ValueHash256 path, Account account) in Accounts) _state.Set(path.ToCommitment(), account);
            _state.Commit();

            Server = new TestTrieSnapStateServer(store, LimboLogs.Instance);
        }

        public Dictionary<ValueHash256, Account> Accounts { get; } = [];

        public Hash256 StateRoot => _state.RootHash;

        public TestTrieSnapStateServer Server { get; }

        public PathWithAccount AccountA => AccountEntry(KeyA);

        public PathWithAccount AccountD => AccountEntry(KeyD);

        public PathWithAccount AccountEntry(in ValueHash256 path) => new(path, Accounts[path].ToStruct());

        public PathWithStorageSlot SlotEntry(in ValueHash256 path) => new(path, SlotValue(path));

        /// <summary>The Merkle proof of <paramref name="path"/> in the state trie, from the root down.</summary>
        public byte[][] AccountProof(in ValueHash256 path)
        {
            AccountProofCollector collector = new(path.Bytes, Array.Empty<ValueHash256>());
            _state.Accept(collector, _state.RootHash);
            return collector.BuildResult().Proof;
        }

        /// <summary>The Merkle proof of <paramref name="slot"/> in the storage trie of <paramref name="account"/>, from its root down.</summary>
        public byte[][] StorageProof(in ValueHash256 account, in ValueHash256 slot)
        {
            AccountProofCollector collector = new(account.Bytes, new[] { slot });
            _state.Accept(collector, _state.RootHash);
            return collector.BuildResult().StorageProofs[0].Proof;
        }

        private static byte[] SlotValue(in ValueHash256 path) => Rlp.Encode(path.Bytes[..4]);
    }

    /// <summary>Builds snap trees of <see cref="TrieNode"/>s, persisting only their trie nodes, as flat snap sync did before node records.</summary>
    private sealed class TrieNodeFactory(IPersistence persistence) : ISnapTrieFactory
    {
        public ISnapTree<PathWithAccount> CreateStateTree() => Create<PathWithAccount>(null);

        public ISnapTree<PathWithStorageSlot> CreateStorageTree(in ValueHash256 accountPath) => Create<PathWithStorageSlot>(accountPath.ToCommitment());

        private TrieNodeTree<TEntry> Create<TEntry>(Hash256? address) where TEntry : ISnapEntry
        {
            IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync);
            IPersistence.IWriteBatch writeBatch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
            TestSnapUpperBoundAdapter adapter = new(address is null
                ? new PersistenceTrieStoreAdapter(reader, writeBatch, enableDoubleWriteCheck: false)
                : new PersistenceStorageTrieStoreAdapter(reader, writeBatch, address, enableDoubleWriteCheck: false), boundWholePath: address is not null);
            PatriciaTree tree = address is null ? new StateTree(adapter, LimboLogs.Instance) : new StorageTree(adapter, LimboLogs.Instance);
            return new TrieNodeTree<TEntry>(tree, adapter, reader, writeBatch, address);
        }
    }

    private sealed class TrieNodeTree<TEntry>(PatriciaTree tree, TestSnapUpperBoundAdapter adapter, IPersistence.IPersistenceReader reader, IPersistence.IWriteBatch writeBatch, Hash256? address)
        : ISnapTree<TEntry> where TEntry : ISnapEntry
    {
        private ArrayPoolList<(TrieNode, TreePath)>? _proofNodes;

        public Hash256 RootHash => tree.RootHash;

        public void SetRootFromProof(IByteArrayList proofs, IReadOnlyList<SnapProofNode> nodes)
        {
            _proofNodes?.Dispose();
            _proofNodes = PatriciaSnapProof.SetRoot(tree, proofs, nodes);
        }

        public bool IsPersisted(in TreePath path, in ValueHash256 keccak)
        {
            ValueHash256 computedHash = default;
            Span<ValueHash256> result = new(ref computedHash);
            bool found = address is null
                ? reader.TryLoadStateRlp(path, ReadFlags.None, static (rlp, hash) => hash[0] = ValueKeccak.Compute(rlp), result)
                : reader.TryLoadStorageRlp(address, path, ReadFlags.None, static (rlp, hash) => hash[0] = ValueKeccak.Compute(rlp), result);
            return found && computedHash == keccak;
        }

        public void BulkSetAndUpdateRootHash(IReadOnlyList<TEntry> entries) => ISnapTree<TEntry>.DoBulkSetAndUpdateRootHash(tree, entries);

        public bool Commit(ValueHash256 lowerBound, ValueHash256 upperBound)
        {
            PatriciaSnapProof.StitchBoundaries(_proofNodes, this);
            adapter.LowerBound = lowerBound;
            adapter.UpperBound = upperBound;
            tree.Commit(skipRoot: address is null, WriteFlags.DisableWAL);
            return _proofNodes is { Count: > 0 } ? _proofNodes[0].Item1.IsPersisted : lowerBound == ValueKeccak.Zero && upperBound == ValueKeccak.MaxValue;
        }

        public void Dispose()
        {
            _proofNodes?.Dispose();
            writeBatch.Dispose();
            reader.Dispose();
        }
    }
}
