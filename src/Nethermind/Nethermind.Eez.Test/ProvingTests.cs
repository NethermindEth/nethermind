// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Google.Protobuf;
using Nethermind.Blockchain;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Test.Container;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class ProvingTests
{
    private const string Window = "captured-devnet-anchor-402";
    private static readonly RollupTiming Timing = new(12_000, 2_000, 5_000, 100);

    /// <summary>For attesters that fail until the budget ends, so the retries end quickly.</summary>
    private static readonly RollupTiming ShortProofTime = new(12_000, 2_000, 300, 100);

    [Test]
    public void LocalCheck_UsesSelectedConsensusRules([Values] bool skipConsensusLayerCalls)
    {
        JsonElement oracle = StatelessFixtures.ReadJson(Window, "oracle.json");
        EezSettlementContext context = SettlementFixtures.Context(Window);
        ISpecProvider provider = new OverridableSpecProvider(StatelessFixtures.ReadSpecProvider(Window, "chain-config.json"), static spec => new ConsensusReadTrapSpec(spec));
        EezChainRules rules = skipConsensusLayerCalls ? EezChainRules.Rollup0.WithoutConsensusLayerCalls() : EezChainRules.Rollup0;
        LocalSettlementCheck check = new(provider, context, LimboLogs.Instance, rules);
        IAttester attester = Substitute.For<IAttester>();
        attester.ProofSystem.Returns(context.ProofSystem);
        ProvedBlock[] blocks = RecordedBlocks();
        ProveRequest request = RecordedRequest(blocks);
        Assert.That(() => check.Check(request, blocks, Registration(oracle), [attester]), skipConsensusLayerCalls
            ? Throws.Nothing
            : Throws.TypeOf<InvalidOperationException>().With.Message.EqualTo("consensus transition consulted"));
    }

    [Test]
    public async Task Attest_OneStreamingAttesterOnARecordedWindow_ReturnsItsValidProofOverProveV1()
    {
        await using AttesterServer server = await AttesterServer.Start(Window);
        JsonElement oracle = StatelessFixtures.ReadJson(Window, "oracle.json");
        Address proofSystem = new(oracle.GetProperty("proof_system").GetString()!);
        using StreamingAttester attester = new(server.Channel, ProveService.V1, proofSystem, AttesterServer.AttesterKey.Address);
        AttestationQuorum quorum = Quorum(attester);
        ProveRequest request = RecordedRequest();
        Attestation[] attestations = await quorum.Attest(request, Registration(oracle), BundleTarget.NextBlock, CancellationToken.None);
        ClientFrame[] frames = [.. server.Prover.Frames];
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(attestations.Select(static a => a.ProofSystem), Is.EqualTo(new[] { proofSystem }), "the one attester's proof system proves the window");
        Assert.That(quorum.Validity(attestations[0].Proof, new ValueHash256(oracle.GetProperty("public_inputs_hash").GetString()!), AttesterServer.AttesterKey.Address),
            Is.Null, "the proof is the attester's signature over the hash the reference signer signed for this window");
        Assert.That((server.Prover.Methods.Single(), server.Prover.IdentityHeaders.Single()), Is.EqualTo(("/prove.v1.Prover/ProveStream", false)),
            "Rollup0 streams on prove.v1, which binds no validation identity");
        Assert.That(frames[0].Begin, Is.EqualTo(request.Anchor), "the window begins on its anchor");
        Assert.That(frames[1..^1].Select(static f => f.Block.Data), Is.EqualTo(request.Evidence), "one Block frame per block, in order, as the spec built it");
        Assert.That(frames[^1].Finalize.Settlement.AbiCalldata.ToByteArray(), Is.EqualTo(EezCalldata.EncodePostAndVerifyBatch(request.For(proofSystem).Batch)),
            "Finalize carries the proofless batch the attester signs");
        Assert.That((frames[^1].Finalize.Settlement.Blobs.Count, frames[^1].Finalize.Settlement.PostingContext), Is.EqualTo((0, (L1PostingContext?)null)),
            "an anchor-only Rollup0 batch is timeless calldata: no blobs and no posting context");
    }

    [Test]
    public async Task Attest_RegisteredWithAnotherKey_RejectsTheProof()
    {
        await using AttesterServer server = await AttesterServer.Start(Window);
        JsonElement oracle = StatelessFixtures.ReadJson(Window, "oracle.json");
        using StreamingAttester attester = new(server.Channel, ProveService.V1, new Address(oracle.GetProperty("proof_system").GetString()!), AttesterServer.AttesterKey.Address);
        ProveException e = (await Assert.ThrowsAsync<ProveException>(() => Quorum(attester).Attest(RecordedRequest(),
            new QuorumRegistration(1, [Keccak.Compute("another key").ValueHash256]), BundleTarget.NextBlock, CancellationToken.None)))!;
        Assert.That(e.Kind, Is.EqualTo(ProveFailureKind.Backend), "a proof over another key's public inputs would revert the batch on L1, so it never counts");
    }

    [Test]
    public async Task Attest_TwoOfThreeValid_ReachesTheThresholdWithoutTheInvalidOne()
    {
        ProveRequest request = SyntheticRequest();
        PrivateKey rogue = TestItem.PrivateKeyC;
        IAttester[] attesters = [Signing(1, TestItem.PrivateKeyA), Signing(2, TestItem.PrivateKeyB), Signing(3, TestItem.PrivateKeyD, signWith: rogue)];
        Attestation[] attestations = await Quorum(attesters).Attest(request, Keys(3, threshold: 2), BundleTarget.NextBlock, CancellationToken.None);
        Assert.That(attestations.Select(static a => a.ProofSystem), Is.EqualTo(new[] { ProofSystem(1), ProofSystem(2) }),
            "the two valid proofs, ascending; the one signed with another key is left out");
    }

    [TestCase(true, TestName = "Attest_BlockingSetRefusesOneEffect_ReportsItAsActionable")]
    [TestCase(false, TestName = "Attest_OneRefusalBelowTheBlockingSet_IsNotActionable")]
    public async Task Attest_Refusals_AreActionableOnlyFromABlockingSet(bool blocking)
    {
        RefusedEffect effect = new(true, 3, Keccak.Compute("outbound").ValueHash256);
        IAttester[] attesters = [Refusing(1, effect), blocking ? Refusing(2, effect) : Failing(2, ProveFailureKind.Retryable), Signing(3, TestItem.PrivateKeyA)];
        ProveException e = (await Assert.ThrowsAsync<ProveException>(() => Quorum(blocking ? Timing : ShortProofTime, attesters).Attest(SyntheticRequest(),
            Keys(3, threshold: 2), BundleTarget.NextBlock, CancellationToken.None)))!;
        if (blocking)
            Assert.That((e.Kind, e.Refused), Is.EqualTo((ProveFailureKind.Actionable, (RefusedEffect?)effect)),
                "two refusals of three with a threshold of two block the quorum, so the effect is dropped");
        else
            Assert.That(e.Kind, Is.EqualTo(ProveFailureKind.Backend), "one attester alone cannot evict an effect the others did not refuse");
    }

    [Test]
    public async Task Attest_ThresholdAboveTheRegisteredAttesters_IsRefusedBeforeAsking()
    {
        IAttester attester = Signing(1, TestItem.PrivateKeyA);
        await Assert.ThrowsAsync<ProveException>(() => Quorum(attester).Attest(SyntheticRequest(), Keys(1, threshold: 2), BundleTarget.NextBlock, CancellationToken.None),
            "a threshold the registered attesters cannot meet fails fast");
        await attester.DidNotReceiveWithAnyArgs().Prove(default!, default);
    }

    [Test]
    public void Budget_PinnedBatchPastItsCutoff_IsRetryable()
    {
        ProveRetry retry = new(Timing, Substitute.For<ITimestamper>());
        DateTimeOffset slot = DateTimeOffset.FromUnixTimeSeconds(1_000);
        Assert.That(retry.Budget(new BundleTarget(10, 1_000), slot - TimeSpan.FromMilliseconds(5_200)), Is.EqualTo(TimeSpan.FromMilliseconds(100)),
            "the proof must start proof time plus slack before the pinned L1 block");
        Assert.That(() => retry.Budget(new BundleTarget(10, 1_000), slot - TimeSpan.FromMilliseconds(5_000)),
            Throws.TypeOf<ProveException>().With.Property(nameof(ProveException.Kind)).EqualTo(ProveFailureKind.Retryable),
            "a proof that can no longer land in its slot is not attempted");
    }

    [TestCase(0, 0, false, TestName = "RetriesAndSigns")]
    [TestCase(0, 5_000, true, TestName = "NoTimeLeftForTheBackoff")]
    [TestCase(5_000, 0, true, TestName = "DeadlinePassedDuringTheBackoff")]
    public async Task Prove_RetryableFailure_RetriesOnlyWhileTheBudgetLasts(int msAfterBackoff, int msAfterFailure, bool fails)
    {
        DateTime start = DateTimeOffset.FromUnixTimeSeconds(1_000).UtcDateTime;
        SteppedClock clock = new(start, start, start.AddMilliseconds(msAfterFailure), start.AddMilliseconds(msAfterBackoff));
        IAttester attester = Substitute.For<IAttester>();
        byte[] signature = [1, 2, 3];
        attester.Prove(Arg.Any<ProveRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<byte[]>(new ProveException(ProveFailureKind.Retryable, "first")), Task.FromResult(signature));
        Task<byte[]> proof = new ProveRetry(Timing, clock).Prove(attester, SyntheticRequest(), BundleTarget.NextBlock, CancellationToken.None);
        if (fails)
        {
            ProveException failure = (await Assert.ThrowsAsync<ProveException>(() => proof))!;
            Assert.That(failure.Message, Is.EqualTo("first"), "the last attester failure is reported once the budget is spent");
            await attester.Received(1).Prove(Arg.Any<ProveRequest>(), Arg.Any<CancellationToken>());
        }
        else
        {
            Assert.That(await proof, Is.SameAs(signature), "a retryable failure inside the budget is retried");
            await attester.Received(2).Prove(Arg.Any<ProveRequest>(), Arg.Any<CancellationToken>());
        }
    }

    [TestCase(1, 80, 120, TestName = "FirstRetry")]
    [TestCase(2, 160, 240, TestName = "SecondRetry")]
    [TestCase(5, 800, 1_200, TestName = "Capped")]
    [TestCase(40, 800, 1_200, TestName = "StaysCapped")]
    public void Backoff_FailedAttempt_DoublesWithJitterUpToOneSecond(int attempt, int lowMs, int highMs)
    {
        foreach (int seed in (int[])[0, 1, 7, int.MaxValue, -1])
            Assert.That(ProveRetry.Backoff(attempt, seed).TotalMilliseconds, Is.InRange(lowMs, highMs), $"backoff after attempt {attempt} with seed {seed}");
    }

    [Test]
    public void WitnessStore_PutThenFind_ReadsBackEveryList()
    {
        using MemDb db = new();
        WitnessStore store = new(db);
        BlockHeader header = Build.A.BlockHeader.WithNumber(5).TestObject;
        using Witness stored = Witness([0x01, 0x02], [0x03], [0x04], [0x05, 0x06]);
        store.Put(header, stored);
        Assert.That(db[db.GetAllKeys().Single()], Is.EqualTo(Convert.FromHexString("ccc3820102c103c104c3820506")),
            "the persisted witness retains the existing four-list encoding");
        using Witness found = store.Find(5, header.Hash!)!;
        Assert.That((found.State.ToArray(), found.Codes.ToArray(), found.Keys.ToArray(), found.Headers.ToArray()),
            Is.EqualTo((new byte[][] { [0x01, 0x02] }, new byte[][] { [0x03] }, new byte[][] { [0x04] }, new byte[][] { [0x05, 0x06] })),
            "state, codes, keys and headers read back each as its own list");
    }

    [TestCase("extra-list", "c5c0c0c0c0c0")]
    [TestCase("trailing", "c4c0c0c0c000")]
    [TestCase("truncated", "c5c0c0c0c0")]
    [TestCase("nested-state", "c5c1c0c0c0c0")]
    [TestCase("nested-codes", "c5c0c1c0c0c0")]
    [TestCase("nested-keys", "c5c0c0c1c0c0")]
    [TestCase("nested-headers", "c5c0c0c0c1c0")]
    public void WitnessStore_MalformedStoredLists_Rejects(string corruption, string invalid)
    {
        using MemDb db = new();
        EezConfig config = new() { FollowerEnabled = true, SequencerEnabled = true };
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IEezConfig>(config)
            .AddModule(EezTestProfiles.CreateModule(config, EezChainRules.Rollup0));
        builder.RegisterInstance(db).Keyed<IDb>(WitnessStore.DbName).ExternallyOwned();
        using IContainer container = builder.Build();
        IWitnessStore store = container.Resolve<IWitnessStore>();
        BlockHeader header = Build.A.BlockHeader.WithNumber(5).TestObject;
        using Witness witness = Witness([0x01], [0x02], [0x03], [0x04]);
        store.Put(header, witness);
        db[db.GetAllKeys().Single()] = Convert.FromHexString(invalid);
        Assert.That(() =>
        {
            using Witness? decoded = store.Find(header.Number, header.Hash!);
        }, Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void WitnessStore_PruneBelow_DropsEveryLowerBlockAndKeepsTheRest()
    {
        WitnessStore store = new(new MemDb());
        BlockHeader[] headers = [.. Enumerable.Range(4, 3).Select(static n => Build.A.BlockHeader.WithNumber(n).TestObject)];
        foreach (BlockHeader header in headers)
        {
            using Witness witness = Witness([0x01], [0x02], [], []);
            store.Put(header, witness);
        }

        store.PruneBelow(6);
        store.PruneBelow(5);
        Assert.That(headers.Select(h => store.Find((ulong)h.Number, h.Hash!) is { } w && Dispose(w)), Is.EqualTo(new[] { false, false, true }),
            "blocks below the pruning height are gone, a lower height later prunes nothing back, and the height itself is kept");
    }

    [Test]
    public void ForgetThrough_Finalized_PrunesEverythingUpToIt()
    {
        IWitnessStore store = Substitute.For<IWitnessStore>();
        new WitnessRecorder(Substitute.For<IWitnessGeneratingBlockProcessingEnvFactory>(), store, Substitute.For<IWorldStateManager>()).ForgetThrough(9);
        store.Received(1).PruneBelow(10);
    }

    [TestCase(new[] { "123", "125", "3" }, "17", TestName = "ExtensionChildren_KeyLeavingAnExtension_AddsTheBranchBelowIt")]
    [TestCase(new[] { "12340", "12342", "125", "3" }, "1236", TestName = "ExtensionChildren_KeyLeavingAnExtensionBelowAnother_AddsTheBranchBelowIt")]
    public void ExtensionChildren_KeyLeavingAnExtension_AddsTheBranchBelowIt(string[] keys, string touched)
    {
        IScopedTrieStore trie = new RawScopedTrieStore(new TestMemDb());
        PatriciaTree tree = new(trie, LimboLogs.Instance) { RootHash = Keccak.EmptyTreeHash };
        foreach (string key in keys) tree.Set(new Hash256($"0x{key.PadRight(64, '0')}").Bytes, [0xaa]);
        tree.Commit();
        WitnessNodes witness = new();
        PatriciaTrieWitnessGenerator.Generate(trie, tree.RootHash,
            [new(new Hash256($"0x{touched.PadRight(64, '0')}").ValueHash256, PatriciaTrieWitnessGenerator.AccessType.Upsert)], witness);

        // The same trie twice, as reached by two accounts sharing a storage root.
        List<byte[]> missing = WitnessRecorder.ExtensionChildren(witness.Rlp, [(trie, tree.RootHash), (trie, tree.RootHash)]);

        byte[] branch = missing.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Decode(branch).IsBranch, "the branch below the extension is added once");
            Assert.That(witness.Rlp.Select(Decode).Where(static n => n.IsExtension).Select(static n => n.GetChildHash(0)),
                Does.Contain(Keccak.Compute(branch)), "it is the child of the extension the key leaves");
            Assert.That(WitnessRecorder.ExtensionChildren([.. witness.Rlp, .. missing], [(trie, tree.RootHash)]), Is.Empty);
        }

        static TrieNode Decode(byte[] rlp)
        {
            TrieNode node = new(NodeType.Unknown, rlp);
            node.ResolveNode(NullTrieNodeResolver.Instance, TreePath.Empty);
            return node;
        }
    }

    [Test]
    public async Task Get_StorageKeyLeavingAnExtension_AddsTheBranchBelowItOnce()
    {
        // keccak(26) and keccak(237) start 05, keccak(1) b1 and keccak(5) 03; the code is PUSH1 0 CALLDATALOAD SLOAD STOP.
        byte[] readSlot = Bytes.FromHexString("6000355400");
        Address[] contracts = [TestItem.AddressC, TestItem.AddressD];
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Osaka.Instance))
            .WithGenesisPostProcessor((_, state, specProvider) =>
            {
                foreach (Address contract in contracts)
                {
                    state.CreateAccount(contract, UInt256.One);
                    state.InsertCode(contract, readSlot, specProvider.GenesisSpec);
                    foreach (int slot in new[] { 1, 26, 237 }) state.Set(new StorageCell(contract, (UInt256)slot), (UInt256)0xaa);
                }
            }));
        Core.Block block = await chain.AddBlock([.. contracts.Select(static (contract, i) => Build.A.Transaction.WithNonce((ulong)i).WithTo(contract)
            .WithData(((UInt256)5).ToBigEndian()).WithGasLimit(100_000).WithGasPrice(1.GWei).SignedAndResolved(TestItem.PrivateKeyB).TestObject)]);
        BlockHeader parent = chain.BlockTree.FindHeader(block.ParentHash!, BlockTreeLookupOptions.None)!;
        IWitnessGeneratingBlockProcessingEnvFactory envFactory = chain.Container.Resolve<IWitnessGeneratingBlockProcessingEnvFactory>();
        using IWitnessGeneratingBlockProcessingEnvScope scope = envFactory.CreateScope();
        using Witness minimal = scope.Env.CreateExistingBlockWitnessCollector().GetWitnessForExistingBlock(parent, block);

        using Witness witness = new WitnessRecorder(envFactory, new WitnessStore(new MemDb()), chain.WorldStateManager).Get(parent, block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ExtensionsWithoutChild(minimal.State), Is.Positive, "precondition: the minimal witness stops at the extension");
            Assert.That(ExtensionsWithoutChild(witness.State), Is.Zero, "every extension comes with the branch below it");
            Assert.That(witness.State, Has.Count.EqualTo(minimal.State.Count + ExtensionsWithoutChild(minimal.State)),
                "the branch both contracts reach is added once");
            Assert.That(witness.State, Is.Ordered.Using<byte[]>(Bytes.Comparer));
        }

        static int ExtensionsWithoutChild(IReadOnlyList<byte[]> state)
        {
            HashSet<ValueHash256> hashes = [.. state.Select(static n => ValueKeccak.Compute(n))];
            return state.Count(n =>
            {
                TrieNode node = new(NodeType.Unknown, n);
                node.ResolveNode(NullTrieNodeResolver.Instance, TreePath.Empty);
                return node.IsExtension && node.GetChildHashAsValueKeccak(0, out ValueHash256 child) && !hashes.Contains(child);
            });
        }
    }

    private sealed class WitnessNodes : PatriciaTrieWitnessGenerator.ISink
    {
        public List<byte[]> Rlp { get; } = [];

        public void Add(in TreePath path, TrieNode node) => Rlp.Add(node.FullRlp.ToArray()!);
    }

    [TestCase(Mutation.None, null, TestName = "Valid")]
    [TestCase(Mutation.Truncated, "bytes", TestName = "NotSixtyFiveBytes")]
    [TestCase(Mutation.RecoveryByte, "recovery byte", TestName = "RecoveryByteNot27Or28")]
    [TestCase(Mutation.HighS, "high s", TestName = "HighS")]
    [TestCase(Mutation.OtherDigest, "recovers to", TestName = "SignedOverAnotherHash")]
    public void Validity_Proof_IsRefusedWhenL1WouldRejectIt(Mutation mutation, string? reason)
    {
        ValueHash256 digest = Keccak.Compute("public inputs").ValueHash256;
        byte[] proof = new EezAttestationSigner(TestItem.PrivateKeyA).Sign(mutation == Mutation.OtherDigest ? Keccak.Compute("other").ValueHash256 : digest);
        proof = mutation switch
        {
            Mutation.Truncated => proof[..64],
            Mutation.RecoveryByte => [.. proof[..64], 29],
            Mutation.HighS => Malleated(proof),
            _ => proof,
        };
        string? invalid = Quorum().Validity(proof, digest, TestItem.PrivateKeyA.Address);
        Assert.That(invalid, reason is null ? Is.Null : Does.Contain(reason), "only a proof the EEZ contract accepts counts toward the quorum");
    }

    [TestCase(true, 800, 250, 250, TestName = "PinnedWithTimeToSpare")]
    [TestCase(true, 250, 250, 150, TestName = "PinnedCutToTheSubmission")]
    [TestCase(true, 50, 250, 0, TestName = "PinnedPastTheSubmission")]
    [TestCase(false, 50, 250, 250, TestName = "Unpinned")]
    public void Grace_PinnedBatch_EndsBeforeItMustBeSubmitted(bool pinned, int msBeforeTheSlot, int graceMs, int expectedMs)
    {
        DateTimeOffset slot = DateTimeOffset.FromUnixTimeSeconds(1_000);
        ManualTimestamper clock = new((slot - TimeSpan.FromMilliseconds(msBeforeTheSlot)).UtcDateTime);
        BundleTarget target = pinned ? new BundleTarget(10, 1_000) : BundleTarget.NextBlock;
        TimeSpan grace = new ProveRetry(Timing, clock).Grace(target, TimeSpan.FromMilliseconds(graceMs));
        Assert.That(grace, Is.EqualTo(TimeSpan.FromMilliseconds(expectedMs)), "collecting more proofs never costs a pinned batch its block");
    }

    public enum Mutation { None, Truncated, RecoveryByte, HighS, OtherDigest }

    /// <summary>The same signature with s replaced by n - s and the recovery byte flipped: it recovers to the same signer.</summary>
    private static byte[] Malleated(byte[] proof)
    {
        UInt256 order = new(Convert.FromHexString("fffffffffffffffffffffffffffffffebaaedce6af48a03bbfd25e8cd0364141"), isBigEndian: true);
        UInt256 s = new(proof.AsSpan(32, 32), isBigEndian: true);
        byte[] malleated = [.. proof];
        (order - s).ToBigEndian().CopyTo(malleated.AsSpan(32, 32));
        malleated[64] = (byte)(proof[64] == 27 ? 28 : 27);
        return malleated;
    }

    private static bool Dispose(Witness witness)
    {
        witness.Dispose();
        return true;
    }

    private static AttestationQuorum Quorum(params IAttester[] attesters) => Quorum(Timing, attesters);

    private static AttestationQuorum Quorum(RollupTiming timing, params IAttester[] attesters) =>
        new(attesters, new ProveRetry(timing, Timestamper.Default), TimeSpan.Zero, LimboLogs.Instance);

    private static ProvedBlock[] RecordedBlocks() => StatelessFixtures.ReadJson(Window, "blocks.json").EnumerateArray().Select(static e =>
    {
        ulong number = e.GetProperty("number").GetUInt64();
        return new ProvedBlock(number, new Hash256(e.GetProperty("hash").GetString()!), new Hash256(e.GetProperty("parent_hash").GetString()!),
            StatelessFixtures.ReadBlock(Window, $"block-{number}.rlp.hex"), StatelessFixtures.ReadWitness(Window, $"witness-{number}.json"));
    }).ToArray();

    private static ProveRequest RecordedRequest() => RecordedRequest(RecordedBlocks());

    private static ProveRequest RecordedRequest(ProvedBlock[] blocks)
    {
        JsonElement oracle = StatelessFixtures.ReadJson(Window, "oracle.json");
        PostBatch mined = EezCalldata.DecodePostAndVerifyBatch(StatelessFixtures.ReadPostBatch(Window));
        ulong rollupId = oracle.GetProperty("rollup_id").GetUInt64();
        Begin anchor = new() { RollupId = rollupId, AnchorNumber = blocks[0].Number - 1, AnchorHash = ByteString.CopyFrom(blocks[0].ParentHash.Bytes) };
        return new ProveRequest(rollupId, blocks[0].Number, blocks[^1].Number, mined with { Proofs = [] }, anchor, Array.ConvertAll(blocks, StreamingEvidence.Block),
            Rollup0PublicInputs.Instance);
    }

    private static QuorumRegistration Registration(JsonElement oracle) => new(1, [new ValueHash256(oracle.GetProperty("proof_system_vkey").GetString()!)]);

    private static ProveRequest SyntheticRequest() =>
        new(1, 1, 1, AnchorBatch.Build(1, Keccak.Compute("settled").ValueHash256, Keccak.Compute("last").ValueHash256, [new DaBlock(Address.Zero, [], [])], []), new Begin(), [],
            Rollup0PublicInputs.Instance);

    private static QuorumRegistration Keys(int attesters, int threshold) =>
        new(threshold, [.. Enumerable.Range(1, attesters).Select(static i => Keccak.Compute($"key {i}").ValueHash256)]);

    private static Address ProofSystem(int index) => new($"0x{index:x40}");

    /// <summary>An attester that signs the public inputs hash its own batch has under key <c>key {index}</c>.</summary>
    private static IAttester Signing(int index, PrivateKey key, PrivateKey? signWith = null)
    {
        IAttester attester = Attester(index, key.Address);
        attester.Prove(Arg.Any<ProveRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            ProveRequest own = call.ArgAt<ProveRequest>(0);
            ValueHash256 digest = PostBatchProfile.PublicInputsHash(own.Batch, own.RollupId, Keccak.Compute($"key {index}").ValueHash256);
            return Task.FromResult(new EezAttestationSigner(signWith ?? key).Sign(digest));
        });
        return attester;
    }

    private static IAttester Refusing(int index, RefusedEffect effect) => Failing(index, ProveFailureKind.Actionable, effect);

    private static IAttester Failing(int index, ProveFailureKind kind, RefusedEffect? effect = null)
    {
        IAttester attester = Attester(index, TestItem.AddressA);
        attester.Prove(Arg.Any<ProveRequest>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<byte[]>(new ProveException(kind, "refused", effect)));
        return attester;
    }

    private static IAttester Attester(int index, Address signer)
    {
        IAttester attester = Substitute.For<IAttester>();
        attester.ProofSystem.Returns(ProofSystem(index));
        attester.Signer.Returns(signer);
        return attester;
    }

    private static Witness Witness(byte[] state, byte[] code, byte[] key, byte[] header) => new()
    {
        State = new ArrayPoolList<byte[]>(1) { state },
        Codes = new ArrayPoolList<byte[]>(1) { code },
        Keys = key.Length == 0 ? new ArrayPoolList<byte[]>(0) : new ArrayPoolList<byte[]>(1) { key },
        Headers = header.Length == 0 ? new ArrayPoolList<byte[]>(0) : new ArrayPoolList<byte[]>(1) { header },
    };

    /// <summary>Returns the given times one read at a time, then stays at the last one.</summary>
    private sealed class SteppedClock(params DateTime[] times) : ITimestamper
    {
        private int _read;

        public DateTime UtcNow => times[Math.Min(_read++, times.Length - 1)];
    }

    private sealed class ConsensusReadTrapSpec(IReleaseSpec spec) : ReleaseSpecDecorator(spec)
    {
        public override Address? Eip4788ContractAddress => throw new InvalidOperationException("consensus transition consulted");
    }
}
