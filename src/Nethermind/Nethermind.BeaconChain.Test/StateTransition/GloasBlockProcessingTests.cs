// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Reflection;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.Crypto;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Merge.Plugin.SszRest;
using static Nethermind.BeaconChain.Test.StateTransition.GloasTestFixtures;
using Withdrawal = Nethermind.Merge.Plugin.SszRest.SszWithdrawal;

namespace Nethermind.BeaconChain.Test.StateTransition;

[HardTimeout(60_000)]
public class GloasBlockProcessingTests
{
    [Test]
    public void Builder_exit_batch_matches_sequential_wrapping_pending_totals([Values(1ul, 2ul)] ulong payment)
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        Builder original = state.Builders![0];
        state.Builders = [.. Enumerable.Range(0, 3).Select(i => new Builder
        {
            Pubkey = state.Validators![i].Pubkey, ExecutionAddress = original.ExecutionAddress,
            Balance = original.Balance, DepositEpoch = 0, WithdrawableEpoch = Presets.FarFutureEpoch,
        })];
        state.BuilderPendingWithdrawals =
        [
            new() { BuilderIndex = 0, Amount = ulong.MaxValue, FeeRecipient = original.ExecutionAddress },
            new() { BuilderIndex = 1, Amount = ulong.MaxValue, FeeRecipient = original.ExecutionAddress },
            new() { BuilderIndex = 99, Amount = 123, FeeRecipient = original.ExecutionAddress },
        ];
        for (int i = 0; i < 2; i++)
            state.BuilderPendingPayments![i].Withdrawal = new() { BuilderIndex = (ulong)i, Amount = payment, FeeRecipient = original.ExecutionAddress };
        BuilderExitRequest[] exits = [.. new[] { 0, 0, 1, 2 }.Select(i => new BuilderExitRequest
        {
            Pubkey = state.Builders[i].Pubkey, SourceAddress = original.ExecutionAddress,
        })];
        BeaconStateGloas expected = state.Clone();
        foreach (BuilderExitRequest exit in exits) GloasBlockProcessing.ProcessBuilderExitRequest(expected, exit);

        ApplyBuilderRequests(state, new() { BuilderExits = exits });

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(state.Builders.Select(b => b.WithdrawableEpoch), Is.EqualTo(expected.Builders!.Select(b => b.WithdrawableEpoch)));
        Assert.That(state.Builders[0].WithdrawableEpoch, Is.EqualTo(payment == 1 ? state.GetCurrentEpoch() + Presets.MinBuilderWithdrawabilityDelay : Presets.FarFutureEpoch));
        Assert.That(state.Builders[2].WithdrawableEpoch, Is.Not.EqualTo(Presets.FarFutureEpoch));
    }

    [Test]
    public void Builder_request_batch_matches_sequential_helpers_with_reused_slots_and_exits([Values] bool customNetwork, [Values(0, 1)] int unrelatedBuilders)
    {
        BeaconChainSpec spec = customNetwork ? NetworkSigningDomainTests.CustomSigningSpec : SyntheticSpec();
        BeaconStateGloas state = CreateGloasState(out _, out _);
        BuilderDepositRequest[] signed = [.. Enumerable.Range(2000, 7 + unrelatedBuilders).Select(i => SignedBuilderDeposit(i, 10 * Gwei, spec))];
        state.Builders = [.. signed.Take(5).Concat(signed.Skip(7)).Select(r => new Builder
        {
            Pubkey = r.Pubkey, ExecutionAddress = new Address(r.WithdrawalCredentials!.Bytes[12..]),
            Balance = 100 * Gwei, DepositEpoch = 0, WithdrawableEpoch = Presets.FarFutureEpoch,
        })];
        state.Builders[1].Balance = state.Builders[2].Balance = 0;
        state.Builders[1].WithdrawableEpoch = state.Builders[2].WithdrawableEpoch = 0;
        state.BuilderPendingWithdrawals = [new() { BuilderIndex = 3, Amount = 1 }];
        BuilderDepositRequest[] deposits =
        [
            new() { Pubkey = signed[1].Pubkey, WithdrawalCredentials = signed[1].WithdrawalCredentials, Amount = 5 * Gwei },
            signed[5], signed[2],
            new() { Pubkey = signed[5].Pubkey, WithdrawalCredentials = signed[5].WithdrawalCredentials, Amount = 7 * Gwei },
            new() { Pubkey = signed[6].Pubkey, WithdrawalCredentials = signed[6].WithdrawalCredentials, Amount = 99 },
            new() { Pubkey = signed[0].Pubkey, WithdrawalCredentials = Hash256.Zero, Amount = 99 },
            signed[6],
        ];
        BuilderExitRequest Exit(int index) => new() { Pubkey = signed[index].Pubkey, SourceAddress = new Address(signed[index].WithdrawalCredentials!.Bytes[12..]) };
        BuilderExitRequest[] exits = [Exit(0), Exit(0), Exit(1), Exit(2), Exit(3), Exit(5), new() { Pubkey = signed[4].Pubkey, SourceAddress = Address.Zero }];
        BeaconStateGloas expected = state.Clone();
        foreach (BuilderDepositRequest request in deposits) GloasBlockProcessing.ProcessBuilderDepositRequest(expected, request, spec);
        foreach (BuilderExitRequest request in exits) GloasBlockProcessing.ProcessBuilderExitRequest(expected, request);

        ApplyBuilderRequests(state, new() { BuilderDeposits = deposits, BuilderExits = exits }, spec);

        using IDisposable assertions = Assert.EnterMultipleScope();
        Assert.That(state.Builders!.Select(b => (b.Pubkey, b.Version, b.ExecutionAddress, b.Balance, b.DepositEpoch, b.WithdrawableEpoch)),
            Is.EqualTo(expected.Builders!.Select(b => (b.Pubkey, b.Version, b.ExecutionAddress, b.Balance, b.DepositEpoch, b.WithdrawableEpoch))));
        Assert.That(state.Builders, Has.Length.EqualTo(7 + unrelatedBuilders));
        Assert.That(state.Builders[2].Pubkey, Is.EqualTo(signed[5].Pubkey));
        Assert.That(state.Builders[5 + unrelatedBuilders].Pubkey, Is.EqualTo(signed[2].Pubkey));
        Assert.That(state.Builders[2].Balance, Is.EqualTo(17 * Gwei));
        Assert.That(state.Builders[0].WithdrawableEpoch, Is.Not.EqualTo(Presets.FarFutureEpoch));
        Assert.That(state.Builders[3].WithdrawableEpoch, Is.EqualTo(Presets.FarFutureEpoch));
    }

    private static BuilderDepositRequest SignedBuilderDeposit(int keyIndex, ulong amount, BeaconChainSpec spec)
    {
        Bls.SecretKey key = DeriveKey(keyIndex);
        BlsPublicKey pubkey = new(new Bls.P1(key).Compress());
        Hash256 credentials = BuilderWithdrawalCredentials(0xC1);
        Hash256 domain = Domains.ComputeDomain(DomainType.BuilderDeposit, spec.GenesisForkVersion, Hash256.Zero);
        Hash256 root = Domains.ComputeSigningRoot(SszRoots.HashTreeRoot(new DepositMessage { Pubkey = pubkey, WithdrawalCredentials = credentials, Amount = amount }), domain);
        return new BuilderDepositRequest { Pubkey = pubkey, WithdrawalCredentials = credentials, Amount = amount, Signature = Sign(key, root) };
    }

    private static void ApplyBuilderRequests(BeaconStateGloas state, ExecutionRequestsGloas requests, BeaconChainSpec? spec = null)
    {
        state.LatestBlockHeader!.Slot = state.Slot - 1;
        state.LatestExecutionPayloadBid!.ExecutionRequestsRoot = SszRoots.HashTreeRoot(requests);
        BeaconBlockGloas block = MinimalBlock(state, SelfBuildBid(state, state.LatestExecutionPayloadBid.BlockHash!, Hash(0xA1))).Message!;
        block.Body!.ParentExecutionRequests = requests;
        GloasBlockProcessing.ProcessParentExecutionPayload(state, block, new EpochCache { SigningSpec = spec ?? SyntheticSpec() });
    }

    [Test]
    public void ProcessExecutionPayloadBid_rejects_a_bid_whose_signature_does_not_match_the_registered_builder()
    {
        BeaconStateGloas state = CreateGloasState(out Bls.SecretKey builderSk, out _);
        SignedExecutionPayloadBid bid = ValidBuilderBid(state, builderSk, builderIndex: 0, value: 5 * Gwei);
        // Flip a byte of the otherwise-valid signature: still 96 well-formed bytes, just the wrong one.
        byte[] corrupted = (byte[])bid.Signature.Bytes.ToArray().Clone();
        corrupted[10] ^= 0xFF;
        bid.Signature = new BlsSignature(corrupted);

        BeaconStateException ex = Assert.Throws<BeaconStateException>(() =>
            GloasBlockProcessing.ProcessExecutionPayloadBid(state, bid, SyntheticSpec(), new PubkeyCache(), verifySignature: true))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex.Message, Does.Contain("Invalid execution payload bid signature"));
            Assert.That(state.LatestExecutionPayloadBid!.BuilderIndex, Is.EqualTo(Presets.BuilderIndexSelfBuild),
                "a rejected bid must never be committed to state");
        }
    }

    [Test]
    public void ProcessExecutionPayloadBid_rejects_an_out_of_range_builder_index(
        [Values(1ul, 1ul << 31, 1ul << 32, ulong.MaxValue - 1)] ulong builderIndex,
        [Values] bool verifySignature)
    {
        BeaconStateGloas state = CreateGloasState(out Bls.SecretKey builderSk, out _);
        SignedExecutionPayloadBid bid = ValidBuilderBid(state, builderSk, builderIndex, value: 5 * Gwei);
        Hash256 rootBefore = SszRoots.HashTreeRoot(state);

        BeaconStateException ex = Assert.Throws<BeaconStateException>(() =>
            GloasBlockProcessing.ProcessExecutionPayloadBid(state, bid, SyntheticSpec(), new PubkeyCache(), verifySignature))!;

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(ex.Message, Does.Contain("Builder index").And.Contain("out of range"));
        Assert.That(SszRoots.HashTreeRoot(state), Is.EqualTo(rootBefore));
    }

    [Test]
    public void ProcessBuilderDepositRequest_enforces_the_uint64_balance_limit([Values(1ul, 2ul, ulong.MaxValue)] ulong amount, [Values] bool batched)
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        Builder builder = state.Builders![0];
        builder.Balance = ulong.MaxValue - 1;
        BuilderDepositRequest request = new()
        {
            Pubkey = builder.Pubkey,
            WithdrawalCredentials = BuilderWithdrawalCredentials(0xC0),
            Amount = amount,
        };

        Action process = batched
            ? () => ApplyBuilderRequests(state, new() { BuilderDeposits = [new() { Pubkey = builder.Pubkey, WithdrawalCredentials = request.WithdrawalCredentials, Amount = 0 }, request] })
            : () => GloasBlockProcessing.ProcessBuilderDepositRequest(state, request);

        if (amount == 1)
        {
            Assert.DoesNotThrow(() => process());
            Assert.That(state.Builders[0].Balance, Is.EqualTo(ulong.MaxValue));
        }
        else
        {
            BeaconStateException ex = Assert.Throws<BeaconStateException>(() => process())!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ex.Message, Does.Contain("overflow the balance"));
                Assert.That(state.Builders[0], Is.SameAs(builder));
                Assert.That(builder.Balance, Is.EqualTo(ulong.MaxValue - 1));
            }
        }
    }

    [Test]
    public void ProcessExecutionPayloadBid_accepts_a_correctly_signed_builder_bid_and_records_its_pending_payment()
    {
        BeaconStateGloas state = CreateGloasState(out Bls.SecretKey builderSk, out _);
        const ulong value = 7 * Gwei;
        SignedExecutionPayloadBid bid = ValidBuilderBid(state, builderSk, builderIndex: 0, value: value);

        GloasBlockProcessing.ProcessExecutionPayloadBid(state, bid, SyntheticSpec(), new PubkeyCache(), verifySignature: true);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.LatestExecutionPayloadBid, Is.SameAs(bid.Message));
        BuilderPendingPayment payment = state.BuilderPendingPayments![(int)(Presets.SlotsPerEpoch + bid.Message!.Slot % Presets.SlotsPerEpoch)];
        Assert.That(payment.Withdrawal!.Amount, Is.EqualTo(value));
        Assert.That(payment.Withdrawal.BuilderIndex, Is.EqualTo(0ul));
        Assert.That(payment.Withdrawal.FeeRecipient, Is.EqualTo(bid.Message.FeeRecipient));
    }

    // get_blob_parameters falls back to MAX_BLOBS_PER_BLOCK_ELECTRA without an applicable BLOB_SCHEDULE entry.
    [TestCase(0, true)]
    [TestCase(1, false)]
    public void ProcessExecutionPayloadBid_caps_blob_commitments_at_the_electra_limit_before_any_blob_schedule_entry(int overLimit, bool accepted)
    {
        BeaconChainSpec spec = BeaconChainSpec.Mainnet;
        BeaconStateGloas state = CreateGloasState(out _, out _);
        Assert.That(state.GetCurrentEpoch(), Is.LessThan(spec.FuluForkEpoch), "fixture bug: the state must predate the spec's Fulu epoch");
        SignedExecutionPayloadBid bid = SelfBuildBid(state, state.LatestBlockHash!, Hash(0x99));
        bid.Message!.BlobKzgCommitments = new SszKzgCommitment[(int)spec.MaxBlobsPerBlockElectra + overLimit];

        Action process = () => GloasBlockProcessing.ProcessExecutionPayloadBid(state, bid, spec, new PubkeyCache(), verifySignature: true);

        if (accepted)
            Assert.That(process, Throws.Nothing);
        else
            Assert.That(process, Throws.TypeOf<BeaconStateException>().With.Message.Contains("blob commitments"));
    }

    [Test]
    public void VerifyExecutionPayloadEnvelope_checks_the_committed_bid_without_applying_the_payload([Values] bool matching)
    {
        BeaconStateGloas state = CreateGloasState(out Bls.SecretKey builderSk, out _);
        SignedExecutionPayloadBid bid = ValidBuilderBid(state, builderSk, builderIndex: 0, value: 3 * Gwei);
        GloasBlockProcessing.ProcessExecutionPayloadBid(state, bid, SyntheticSpec(), new PubkeyCache(), verifySignature: true);
        // The mismatched envelope has a valid signature over its own content, so rejection
        // exercises the committed-bid cross-check rather than signature verification.
        ExecutionPayloadBid envelopeBid = matching ? bid.Message! : WithGasLimit(bid.Message!, bid.Message!.GasLimit + 1);
        SignedExecutionPayloadEnvelope envelope = ValidEnvelope(state, envelopeBid, builderSk, builderIndex: 0);
        Hash256 latestBlockHashBefore = state.LatestBlockHash!;
        Hash256 rootBefore = SszRoots.HashTreeRoot(state);
        Action verify = () => GloasBlockProcessing.VerifyExecutionPayloadEnvelope(new BlockStates().Add(state), envelope, new AcceptingNotifier(), new PubkeyCache());

        if (matching)
        {
            Assert.DoesNotThrow(() => verify());
            using IDisposable assertionScope = Assert.EnterMultipleScope();
            Assert.That(state.LatestBlockHash, Is.EqualTo(latestBlockHashBefore), "verification must not apply the payload - that happens one block later");
            Assert.That(SszRoots.HashTreeRoot(state), Is.EqualTo(rootBefore));
        }
        else
        {
            BeaconStateException ex = Assert.Throws<BeaconStateException>(() => verify())!;
            Assert.That(ex.Message, Does.Contain("does not match the committed bid"));
        }
    }

    // A self-consistent envelope for a nonexistent post-state passes field checks; binding to its block root must refuse it.
    [Test]
    public void VerifyExecutionPayloadEnvelope_rejects_an_envelope_for_a_block_whose_post_state_is_not_known_even_though_the_envelope_is_self_consistent()
    {
        BeaconStateGloas real = CreateGloasState(out Bls.SecretKey builderSk, out _);
        BeaconStateGloas fabricated = CreateGloasState(out _, out _);
        GloasBlockProcessing.ProcessExecutionPayloadBid(real, ValidBuilderBid(real, builderSk, builderIndex: 0, value: 3 * Gwei), SyntheticSpec(), new PubkeyCache(), verifySignature: true);
        SignedExecutionPayloadBid otherBid = ValidBuilderBid(fabricated, builderSk, builderIndex: 0, value: 5 * Gwei, blockHashFill: 0x89);
        GloasBlockProcessing.ProcessExecutionPayloadBid(fabricated, otherBid, SyntheticSpec(), new PubkeyCache(), verifySignature: true);
        Assert.That(BlockRootOf(fabricated), Is.Not.EqualTo(BlockRootOf(real)), "fixture bug: the two states must be the post-states of different blocks");

        SignedExecutionPayloadEnvelope envelope = ValidEnvelope(fabricated, otherBid.Message!, builderSk, builderIndex: 0);

        // The spec's verify_execution_payload_envelope(state, ...) body, handed the caller's state
        // directly: every field agrees with the state it is compared against, so it passes.
        MethodInfo unbound = typeof(GloasBlockProcessing).GetMethod("VerifyExecutionPayloadEnvelopeAgainst", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("the per-field verification body was renamed; update this test");
        Assert.That(() => unbound.Invoke(null, [fabricated, envelope, new AcceptingNotifier(), new PubkeyCache(), true, null]), Throws.Nothing,
            "the per-field checks alone cannot tell a fabricated post-state from a real one; if this starts failing the binding below may have become redundant");

        // The bound entry point knows which blocks exist and refuses the one that does not.
        BeaconStateException ex = Assert.Throws<BeaconStateException>(() =>
            GloasBlockProcessing.VerifyExecutionPayloadEnvelope(new BlockStates().Add(real), envelope, new AcceptingNotifier(), new PubkeyCache()))!;
        Assert.That(ex.Message, Does.Contain("post-state is not known").And.Contain(BlockRootOf(fabricated).ToString()));
    }

    [Test]
    public void VerifyExecutionPayloadEnvelope_uses_the_frozen_post_state_of_the_named_block_not_the_lineage_that_has_since_moved_on()
    {
        // Two equal copies of the same lineage: one is frozen as block 1's post-state, the other
        // keeps advancing. Building the copy twice stands in for the clone the importer retains.
        BeaconStateGloas frozen = CreateGloasState(out Bls.SecretKey builderSk, out _);
        BeaconStateGloas live = CreateGloasState(out _, out _);
        EpochCache cache = new();
        SignedExecutionPayloadBid bid1 = ValidBuilderBid(frozen, builderSk, builderIndex: 0, value: 4 * Gwei);
        ApplyBlock(frozen, MinimalBlock(frozen, bid1), cache);
        ApplyBlock(live, MinimalBlock(live, ValidBuilderBid(live, builderSk, builderIndex: 0, value: 4 * Gwei)), new EpochCache());
        Hash256 block1Root = BlockRootOf(frozen);
        Assert.That(BlockRootOf(live), Is.EqualTo(block1Root), "fixture bug: the two copies must agree on block 1's root before the lineage moves on");
        SignedExecutionPayloadEnvelope envelope1 = ValidEnvelope(frozen, bid1.Message!, builderSk, builderIndex: 0);

        // The lineage moves on: block 2 commits a different bid and the state now describes a
        // different latest block, so it is no longer a state envelope1 can be verified against.
        live.Slot++;
        ApplyBlock(live, MinimalBlock(live, SelfBuildBid(live, parentBlockHash: bid1.Message!.BlockHash!, blockHash: Hash(0x99))), new EpochCache());
        Assert.That(BlockRootOf(live), Is.Not.EqualTo(block1Root));

        BlockStates states = new BlockStates().Add(frozen).Add(live);
        Assert.DoesNotThrow(() => GloasBlockProcessing.VerifyExecutionPayloadEnvelope(states, envelope1, new AcceptingNotifier(), new PubkeyCache()),
            "block 1's envelope must verify against block 1's frozen post-state however far the lineage has advanced");

        // Had the provider handed back the advanced state under block 1's root, the spec's own
        // block-root consistency check is what catches the mismatch - the second line of defense.
        BeaconStateException ex = Assert.Throws<BeaconStateException>(() =>
            GloasBlockProcessing.VerifyExecutionPayloadEnvelope(new MisboundStates(block1Root, live), envelope1, new AcceptingNotifier(), new PubkeyCache()))!;
        // The parent-root check one line later fails too and its message also says "beacon block
        // root does not match"; only the block-root check names the state's own latest block.
        Assert.That(ex.Message, Does.Contain("does not match the state's own latest block"));
    }

    [Test]
    public void PostStateCache_serves_retained_gloas_states_by_block_root_and_refuses_unknown_roots()
    {
        BeaconStateGloas state = CreateGloasState(out Bls.SecretKey builderSk, out _);
        SignedExecutionPayloadBid bid = ValidBuilderBid(state, builderSk, builderIndex: 0, value: 3 * Gwei);
        GloasBlockProcessing.ProcessExecutionPayloadBid(state, bid, SyntheticSpec(), new PubkeyCache(), verifySignature: true);
        SignedExecutionPayloadEnvelope envelope = ValidEnvelope(state, bid.Message!, builderSk, builderIndex: 0);

        PostStateCache cache = new(BeaconTestServices.CreateBeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>()), SyntheticSpec(), Hash(0x01), new BeaconStateFulu());
        Assert.That(cache.GetGloasBlockState(BlockRootOf(state)), Is.Null, "nothing retained yet");
        Assert.That(() => GloasBlockProcessing.VerifyExecutionPayloadEnvelope(cache, envelope, new AcceptingNotifier(), new PubkeyCache()),
            Throws.TypeOf<BeaconStateException>().With.Message.Contains("post-state is not known"));

        cache.RetainGloas(BlockRootOf(state), state);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.GetGloasBlockState(BlockRootOf(state)), Is.SameAs(state));
            Assert.That(cache.GetGloasBlockState(Hash(0x77)), Is.Null, "a root that was never retained must not resolve to any state");
        }
        Assert.DoesNotThrow(() => GloasBlockProcessing.VerifyExecutionPayloadEnvelope(cache, envelope, new AcceptingNotifier(), new PubkeyCache()));
    }

    [Test]
    public void The_two_step_apply_settles_and_pays_the_builder_exactly_one_block_after_the_bid_was_committed()
    {
        BeaconStateGloas state = CreateGloasState(out Bls.SecretKey builderSk, out ulong builderStartingBalance);
        const ulong bidValue = 9 * Gwei;
        EpochCache cache = new();

        Hash256 rootBeforeBlock1 = SszRoots.HashTreeRoot(state);

        // Block 1: the builder's bid is committed (a pending payment is recorded, nothing paid yet).
        SignedExecutionPayloadBid bid1 = ValidBuilderBid(state, builderSk, builderIndex: 0, value: bidValue);
        SignedBeaconBlockGloas block1 = MinimalBlock(state, bid1);
        ApplyBlock(state, block1, cache);

        Assert.That(state.Builders![0].Balance, Is.EqualTo(builderStartingBalance), "committing a bid must not yet move any balance");
        ulong paymentIndex = Presets.SlotsPerEpoch + block1.Message!.Slot % Presets.SlotsPerEpoch;
        Assert.That(state.BuilderPendingPayments![(int)paymentIndex].Withdrawal!.Amount, Is.EqualTo(bidValue));

        // The hash tree root is not just a stand-in for "some field changed": it must actually be a
        // pure, deterministic function of the mutated state (two independent recomputations agree),
        // and it must differ once real mutations (the committed bid, the new header, RANDAO, the
        // sync aggregate's balance changes) have actually landed.
        Hash256 rootAfterBlock1First = SszRoots.HashTreeRoot(state);
        Hash256 rootAfterBlock1Second = SszRoots.HashTreeRoot(state);
        Assert.That(rootAfterBlock1First, Is.EqualTo(rootAfterBlock1Second), "hash_tree_root must be a pure function of the state, not vary call to call");
        Assert.That(rootAfterBlock1First, Is.Not.EqualTo(rootBeforeBlock1), "processing block 1 must actually have mutated the state");

        // The envelope for block 1 is independently verified against block 1's frozen post-state - a
        // pure check, exercised for its own sake (see the tests above); the payload is applied one block later.
        SignedExecutionPayloadEnvelope envelope1 = ValidEnvelope(state, bid1.Message!, builderSk, builderIndex: 0);
        Assert.DoesNotThrow(() => GloasBlockProcessing.VerifyExecutionPayloadEnvelope(new BlockStates().Add(state), envelope1, new AcceptingNotifier(), new PubkeyCache()));

        // Block 2: its own bid declares bid1's payload delivered (parent_block_hash == bid1.block_hash)
        // with empty parent execution requests, matching the empty root bid1 committed to.
        state.Slot++; // advance one slot inside the same epoch (GloasSlotProcessing would also do this; skipped here to keep the fixture to the two blocks under test)
        SignedExecutionPayloadBid bid2 = SelfBuildBid(state, parentBlockHash: bid1.Message!.BlockHash!, blockHash: Hash(0x99));
        SignedBeaconBlockGloas block2 = MinimalBlock(state, bid2);
        ApplyBlock(state, block2, cache);

        Hash256 rootAfterBlock2 = SszRoots.HashTreeRoot(state);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.LatestBlockHash, Is.EqualTo(bid1.Message.BlockHash), "the parent payload must be applied exactly one block later");
        Assert.That(state.BuilderPendingPayments[(int)paymentIndex].Withdrawal!.Amount, Is.EqualTo(0ul), "the settled payment slot must be cleared");
        Assert.That(state.BuilderPendingWithdrawals, Is.Empty, "the settled withdrawal must have been paid out by this same block's own withdrawals step");
        Assert.That(state.Builders![0].Balance, Is.EqualTo(builderStartingBalance - bidValue), "the builder must actually have been paid the bid value");
        Assert.That(rootAfterBlock2, Is.EqualTo(SszRoots.HashTreeRoot(state)), "hash_tree_root must still be stable after the second block");
        Assert.That(rootAfterBlock2, Is.Not.EqualTo(rootAfterBlock1First), "settling and paying out the builder must actually change the state root");
    }

    [Test]
    public void Parent_requests_append_deposits_and_consolidation_excess_after_the_existing_queue()
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        state.Slot = Presets.SlotsPerEpoch + 1;
        state.LatestBlockHeader!.Slot = Presets.SlotsPerEpoch;
        PendingDeposit first = new() { Amount = 1 };
        PendingDeposit second = new() { Amount = 2 };
        state.PendingDeposits = [first, second];
        Validator validator = state.Validators![0];
        byte[] credentials = new byte[32];
        credentials[0] = Presets.EthWithdrawalPrefix;
        validator.WithdrawalCredentials = new Hash256(credentials);
        state.Balances![0] = Presets.MinActivationBalance + 4;
        ExecutionRequestsGloas requests = new()
        {
            Deposits = [new DepositRequest { Amount = 3, WithdrawalCredentials = Hash256.Zero }],
            Consolidations = [new ConsolidationRequest { SourcePubkey = validator.Pubkey, TargetPubkey = validator.Pubkey, SourceAddress = Address.Zero }],
        };
        ExecutionPayloadBid parent = state.LatestExecutionPayloadBid!;
        parent.BlockHash = Hash(0x88);
        parent.ExecutionRequestsRoot = SszRoots.HashTreeRoot(requests);
        BeaconBlockGloas block = MinimalBlock(state, SelfBuildBid(state, parent.BlockHash, Hash(0x99))).Message!;
        block.Body!.ParentExecutionRequests = requests;

        GloasBlockProcessing.ProcessParentExecutionPayload(state, block, new EpochCache());

        Assert.That(state.PendingDeposits!.Select(deposit => deposit.Amount), Is.EqualTo(new ulong[] { 1, 2, 3, 4 }));
    }

    [Test]
    public void Parent_request_root_is_checked_before_any_state_mutation()
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        state.Slot = Presets.SlotsPerEpoch + 1;
        state.LatestBlockHeader!.Slot = Presets.SlotsPerEpoch;
        ExecutionPayloadBid parent = state.LatestExecutionPayloadBid!;
        parent.BlockHash = Hash(0x88);
        parent.ExecutionRequestsRoot = Hash(0x77);
        BeaconBlockGloas block = MinimalBlock(state, SelfBuildBid(state, parent.BlockHash, Hash(0x99))).Message!;
        block.Body!.ParentExecutionRequests = new ExecutionRequestsGloas();
        Hash256 before = SszRoots.HashTreeRoot(state);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(() => GloasBlockProcessing.ProcessParentExecutionPayload(state, block, new EpochCache()), Throws.TypeOf<BeaconStateException>());
        Assert.That(SszRoots.HashTreeRoot(state), Is.EqualTo(before));
    }

    [Test]
    public void Parent_payment_prevents_a_builder_exit([Values(1ul, 2ul, 3ul)] ulong epoch, [Values(0ul, 1ul)] ulong payment, [Values(1, 2)] int requestCount)
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        Builder builder = state.Builders![0];
        ulong parentSlot = Presets.SlotsPerEpoch;
        state.Slot = epoch * Presets.SlotsPerEpoch + 1;
        state.LatestBlockHeader!.Slot = parentSlot;
        ExecutionRequestsGloas requests = new()
        {
            BuilderExits = [.. Enumerable.Repeat(new BuilderExitRequest { Pubkey = builder.Pubkey, SourceAddress = builder.ExecutionAddress }, requestCount)],
        };
        ExecutionPayloadBid parent = state.LatestExecutionPayloadBid!;
        parent.BlockHash = Hash(0x88);
        parent.BuilderIndex = 0;
        parent.Value = payment;
        parent.FeeRecipient = builder.ExecutionAddress;
        parent.ExecutionRequestsRoot = SszRoots.HashTreeRoot(requests);
        if (epoch <= 2)
            state.BuilderPendingPayments![(int)(epoch == 1 ? Presets.SlotsPerEpoch : 0)].Withdrawal = new BuilderPendingWithdrawal
            {
                BuilderIndex = 0,
                Amount = payment,
                FeeRecipient = builder.ExecutionAddress,
            };
        BeaconBlockGloas block = MinimalBlock(state, SelfBuildBid(state, parent.BlockHash, Hash(0x99))).Message!;
        block.Body!.ParentExecutionRequests = requests;

        GloasBlockProcessing.ProcessParentExecutionPayload(state, block, new EpochCache());

        Assert.That(state.Builders[0].WithdrawableEpoch,
            Is.EqualTo(payment == 0 ? epoch + Presets.MinBuilderWithdrawabilityDelay : Presets.FarFutureEpoch));
    }

    [Test]
    public void Builder_sweep_deducts_payments_already_in_the_payload([Values(0ul, 1ul, 40ul)] ulong paymentGwei)
    {
        BeaconStateGloas state = CreateGloasState(out _, out ulong balance);
        Builder builder = state.Builders![0];
        builder.WithdrawableEpoch = state.GetCurrentEpoch();
        state.LatestBlockHash = state.LatestExecutionPayloadBid!.BlockHash;
        state.BuilderPendingWithdrawals = paymentGwei == 0 ? [] :
            [new BuilderPendingWithdrawal { BuilderIndex = 0, Amount = paymentGwei * Gwei, FeeRecipient = builder.ExecutionAddress }];

        GloasBlockProcessing.ProcessWithdrawals(state);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(state.PayloadExpectedWithdrawals!.Where(w => w.ValidatorIndex == Presets.BuilderIndexFlag)
            .Aggregate(0ul, (total, withdrawal) => total + withdrawal.Amount), Is.EqualTo(balance));
        Assert.That(state.Builders[0].Balance, Is.Zero);
        Assert.That(state.BuilderPendingWithdrawals, Is.Empty);
    }

    [Test]
    public void ProcessWithdrawals_pays_a_fully_withdrawable_validator_computed_entirely_from_state()
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        // Make the parent payload "delivered" so process_withdrawals does not take its early-return path.
        state.LatestBlockHash = state.LatestExecutionPayloadBid!.BlockHash;

        int validatorIndex = 2;
        const ulong startingBalance = 40 * Gwei;
        Validator validator = state.Validators![validatorIndex];
        validator.WithdrawalCredentials = EthWithdrawalCredentials(0xAB);
        validator.WithdrawableEpoch = 0;
        state.Balances![validatorIndex] = startingBalance;

        GloasBlockProcessing.ProcessWithdrawals(state);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(state.Balances[validatorIndex], Is.EqualTo(0ul), "a fully withdrawable validator's whole balance must be swept");
        Assert.That(state.PayloadExpectedWithdrawals, Has.Length.EqualTo(1));
        Withdrawal withdrawal = state.PayloadExpectedWithdrawals![0];
        Assert.That(withdrawal.ValidatorIndex, Is.EqualTo((ulong)validatorIndex));
        Assert.That(withdrawal.Amount, Is.EqualTo(startingBalance));
        Assert.That(withdrawal.Address, Is.EqualTo(new Address(validator.WithdrawalCredentials.Bytes[12..])));
    }

    [Test]
    public void ProcessOperations_rejects_an_operation_list_over_its_spec_bound_before_processing_any_of_it()
    {
        BeaconStateGloas state = CreateGloasState(out _, out _);
        AttestationGloas[] attestations = Enumerable.Repeat(new AttestationGloas(), Presets.MaxAttestationsElectra + 1).ToArray();
        BeaconBlockBodyGloas body = new() { Deposits = [], Attestations = attestations };

        BeaconStateException ex = Assert.Throws<BeaconStateException>(() =>
            GloasBlockProcessing.ProcessOperations(state, body, parentSlot: 0, UpgradeEpochSpec(), new EpochCache(), new PubkeyCache(), verifySignatures: false))!;
        Assert.That(ex.Message, Does.Contain("exceeding the limit"));
    }

    private static ExecutionPayloadBid WithGasLimit(ExecutionPayloadBid bid, ulong gasLimit) => new()
    {
        ParentBlockHash = bid.ParentBlockHash,
        ParentBlockRoot = bid.ParentBlockRoot,
        BlockHash = bid.BlockHash,
        PrevRandao = bid.PrevRandao,
        FeeRecipient = bid.FeeRecipient,
        GasLimit = gasLimit,
        BuilderIndex = bid.BuilderIndex,
        Slot = bid.Slot,
        Value = bid.Value,
        BlobKzgCommitments = bid.BlobKzgCommitments,
        ExecutionRequestsRoot = bid.ExecutionRequestsRoot,
    };

    private sealed class MisboundStates(Hash256 root, BeaconStateGloas state) : IGloasBlockStateProvider
    {
        public BeaconStateGloas? GetGloasBlockState(Hash256 blockRoot) => blockRoot == root ? state : null;
    }
}
