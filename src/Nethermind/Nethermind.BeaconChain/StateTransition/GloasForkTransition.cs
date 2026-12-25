// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Collections;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Collections;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Ssz.Merkleization;

namespace Nethermind.BeaconChain.StateTransition;

/// <summary>
/// Upgrades Fulu state to Gloas, initializes the PTC window and onboards pending builders
/// (<c>specs/gloas/fork.md</c>, consensus-specs v1.7.0-beta.5, or v1.7.0-beta.4 for a network with
/// <see cref="BeaconChainSpec.PreBeta5GloasUpgrade"/>).
/// </summary>
/// <remarks>
/// Committee sampling uses Fulu accessors: the upgrade preserves validators, balances,
/// RANDAO mixes and the slot, so their inputs equal those of the Gloas state.
/// </remarks>
public static class GloasForkTransition
{
    /// <summary>
    /// Applies <c>upgrade_to_gloas</c>; the caller must advance <paramref name="pre"/> to the
    /// first slot of <c>GLOAS_FORK_EPOCH</c> before calling.
    /// </summary>
    public static BeaconStateGloas UpgradeToGloas(BeaconStateFulu pre, BeaconChainSpec spec)
    {
        ulong epoch = pre.GetCurrentEpoch();
        ExecutionPayloadHeader preHeader = pre.LatestExecutionPayloadHeader!;
        BeaconBlockHeader preLatestBlockHeader = pre.LatestBlockHeader!;

        BeaconStateGloas post = new()
        {
            GenesisTime = pre.GenesisTime,
            GenesisValidatorsRoot = pre.GenesisValidatorsRoot,
            Slot = pre.Slot,
            Fork = new Fork
            {
                PreviousVersion = pre.Fork!.CurrentVersion,
                // [Modified in Gloas]
                CurrentVersion = spec.GloasForkVersion,
                Epoch = epoch,
            },
            LatestBlockHeader = preLatestBlockHeader,
            BlockRoots = pre.BlockRoots,
            StateRoots = pre.StateRoots,
            HistoricalRoots = pre.HistoricalRoots,
            Eth1Data = pre.Eth1Data,
            VoteList = pre.VoteList.Clone(),
            Eth1DepositIndex = pre.Eth1DepositIndex,
            // [Modified in Gloas:EIP7688] (Validators/Balances/... retype to ProgressiveList; the
            // underlying CLR array is unaffected, so this is a plain copy either way)
            Validators = pre.Validators,
            Balances = pre.Balances,
            RandaoMixes = pre.RandaoMixes,
            Slashings = pre.Slashings,
            PreviousEpochParticipation = pre.PreviousEpochParticipation,
            CurrentEpochParticipation = pre.CurrentEpochParticipation,
            JustificationBits = pre.JustificationBits,
            PreviousJustifiedCheckpoint = pre.PreviousJustifiedCheckpoint,
            CurrentJustifiedCheckpoint = pre.CurrentJustifiedCheckpoint,
            FinalizedCheckpoint = pre.FinalizedCheckpoint,
            InactivityScores = pre.InactivityScores,
            CurrentSyncCommittee = pre.CurrentSyncCommittee,
            NextSyncCommittee = pre.NextSyncCommittee,
            // [Modified in Gloas:EIP7732] Removed `latest_execution_payload_header`.
            // [New in Gloas:EIP7732]
            LatestBlockHash = preHeader.BlockHash,
            NextWithdrawalIndex = pre.NextWithdrawalIndex,
            NextWithdrawalValidatorIndex = pre.NextWithdrawalValidatorIndex,
            HistoricalSummaries = pre.HistoricalSummaries,
            DepositRequestsStartIndex = pre.DepositRequestsStartIndex,
            DepositBalanceToConsume = pre.DepositBalanceToConsume,
            ExitBalanceToConsume = pre.ExitBalanceToConsume,
            EarliestExitEpoch = pre.EarliestExitEpoch,
            ConsolidationBalanceToConsume = pre.ConsolidationBalanceToConsume,
            EarliestConsolidationEpoch = pre.EarliestConsolidationEpoch,
            PendingDeposits = pre.PendingDeposits,
            PendingPartialWithdrawals = pre.PendingPartialWithdrawals,
            PendingConsolidations = pre.PendingConsolidations,
            ProposerLookahead = pre.ProposerLookahead,
            // [New in Gloas:EIP7732] Builders() - empty registry; builders only ever enter through
            // onboarding below or, from here on, BuilderDepositRequest.
            Builders = [],
            NextWithdrawalBuilderIndex = 0,
            // [New in Gloas:EIP7732] every historical slot starts marked "payload delivered" so
            // pre-fork history is never treated as having missed its payload.
            ExecutionPayloadAvailability = new BitArray((int)Presets.SlotsPerHistoricalRoot, true),
            BuilderPendingPayments = EmptyBuilderPendingPayments(),
            BuilderPendingWithdrawals = [],
            // [New in Gloas:EIP7732] a self-build placeholder bid standing in for the payload the
            // pre-fork header already committed to, so the first post-fork slot has a bid to extend.
            LatestExecutionPayloadBid = new ExecutionPayloadBid
            {
                ParentBlockHash = preHeader.ParentHash,
                ParentBlockRoot = preLatestBlockHeader.ParentRoot,
                BlockHash = preHeader.BlockHash,
                PrevRandao = preHeader.PrevRandao,
                FeeRecipient = Address.Zero,
                GasLimit = preHeader.GasLimit,
                BuilderIndex = Presets.BuilderIndexSelfBuild,
                Slot = preLatestBlockHeader.Slot,
                Value = 0,
                ExecutionPayment = 0,
                BlobKzgCommitments = [],
                // hash_tree_root(ExecutionRequests.empty()): the gloas module's ExecutionRequests, the
                // 5-field ProgressiveContainer (specs/gloas/beacon-chain.md, Modified containers), at consensus-specs a8475719.
                ExecutionRequestsRoot = SszRoots.HashTreeRoot(new ExecutionRequestsGloas()),
            },
            PayloadExpectedWithdrawals = [],
            // Placeholder until InitializePtcWindow runs below. The spec fills it with initialize_ptc_window(post)
            // before onboarding; the order is immaterial, as onboarding changes nothing compute_ptc reads.
            PtcWindow = EmptyPtcWindow((int)Presets.PtcWindowLength),
        };

        // [New in Gloas:EIP7732] process_slot would have cleared this bit at the previous slot under Gloas rules.
        // v1.7.0-beta.5 added this, so a network that activated Gloas before it keeps the bit set.
        if (!spec.PreBeta5GloasUpgrade)
            post.ExecutionPayloadAvailability[(int)(post.Slot % Presets.SlotsPerHistoricalRoot)] = false;

        // [New in Gloas:EIP7732]
        OnboardBuildersFromPendingDeposits(post, epoch, spec);

        // [New in Gloas:EIP7732]
        post.PtcWindow = InitializePtcWindow(pre, epoch);

        return post;
    }

    private static BuilderPendingPayment[] EmptyBuilderPendingPayments() =>
        [.. Enumerable.Range(0, (int)Presets.BuilderPendingPaymentsLength)
            .Select(static _ => new BuilderPendingPayment { Withdrawal = new BuilderPendingWithdrawal() })];

    private static PayloadTimelinessCommittee[] EmptyPtcWindow(int length) =>
        [.. Enumerable.Range(0, length).Select(static _ => new PayloadTimelinessCommittee())];

    /// <summary>Spec <c>is_builder_withdrawal_credential</c>.</summary>
    public static bool IsBuilderWithdrawalCredential(Hash256 withdrawalCredentials) =>
        withdrawalCredentials.Bytes[0] == Presets.BuilderWithdrawalPrefix;

    /// <summary>Spec <c>get_index_for_new_builder</c>: reuse an exited, drained builder slot before appending.</summary>
    public static ulong GetIndexForNewBuilder(IReadOnlyList<Builder> builders, ulong currentEpoch)
    {
        for (int i = 0; i < builders.Count; i++)
        {
            if (builders[i].WithdrawableEpoch <= currentEpoch && builders[i].Balance == 0)
                return (ulong)i;
        }
        return (ulong)builders.Count;
    }

    /// <summary>Spec <c>add_builder_to_registry</c>.</summary>
    public static void AddBuilderToRegistry(BeaconStateGloas state, BlsPublicKey pubkey, byte version, Address executionAddress, ulong amount, ulong slot)
    {
        List<Builder> builders = [.. state.Builders!];
        ulong index = GetIndexForNewBuilder(builders, BeaconStateAccessors.ComputeEpochAtSlot(state.Slot));
        Builder builder = CreateBuilder(pubkey, version, executionAddress, amount, slot);
        if (index < (ulong)builders.Count)
            builders[(int)index] = builder;
        else
            builders.Add(builder);
        state.Builders = [.. builders];
    }

    internal static Builder CreateBuilder(BlsPublicKey pubkey, byte version, Address executionAddress, ulong amount, ulong slot) => new()
    {
        Pubkey = pubkey,
        Version = version,
        ExecutionAddress = executionAddress,
        Balance = amount,
        DepositEpoch = BeaconStateAccessors.ComputeEpochAtSlot(slot),
        WithdrawableEpoch = Presets.FarFutureEpoch,
    };

    /// <summary>
    /// Spec <c>onboard_builders_from_pending_deposits</c>: the only path, from the fork onward, that
    /// creates a builder from a deposit rather than a <c>BuilderDepositRequest</c>.
    /// </summary>
    /// <remarks>
    /// Only builder-credential deposits fund builders; every other deposit stays queued, even when a builder
    /// has its public key. A builder-credential deposit with a valid signature registers a builder even under
    /// a validator's public key. One with an invalid signature stays queued only as a top-up of a validator or
    /// of a pending validator, which <c>is_pending_validator</c> checks against the deposits kept so far.
    /// Under <see cref="BeaconChainSpec.PreBeta5GloasUpgrade"/> (v1.7.0-beta.4) the registries come first instead:
    /// every deposit for an existing validator stays queued, any deposit for a builder tops it up, and a
    /// builder-credential deposit for a pending validator stays queued whatever its signature.
    /// </remarks>
    public static void OnboardBuildersFromPendingDeposits(BeaconStateGloas state, ulong currentEpoch, BeaconChainSpec? spec = null)
    {
        HashSet<BlsPublicKey> validatorPubkeys = [];
        foreach (Validator validator in state.Validators!) validatorPubkeys.Add(validator.Pubkey);
        BuilderRegistryBatch builders = new(state.Builders!, BeaconStateAccessors.ComputeEpochAtSlot(state.Slot));
        // Kept deposits whose signature is not checked yet, and the pubkeys known to have a kept deposit with a
        // valid signature, so each kept signature is verified at most once.
        Dictionary<BlsPublicKey, List<PendingDeposit>> uncheckedKept = [];
        HashSet<BlsPublicKey> pendingValidators = [];
        BeaconChainSpec signingSpec = spec ?? BeaconChainSpec.ForGenesisValidatorsRoot(state.GenesisValidatorsRoot!);
        bool preBeta5 = signingSpec.PreBeta5GloasUpgrade;
        List<PendingDeposit> kept = [];

        foreach (PendingDeposit deposit in state.PendingDeposits ?? [])
        {
            bool builderCredentials = IsBuilderWithdrawalCredential(deposit.WithdrawalCredentials!);
            // beta.5 routes by credentials first; beta.4 first keeps every deposit for an existing validator, whose
            // pubkey it never asks is_pending_validator about.
            if (preBeta5 ? validatorPubkeys.Contains(deposit.Pubkey) : !builderCredentials)
            {
                KeepUnchecked(deposit);
                continue;
            }

            int builderIndex = builders.Find(deposit.Pubkey);
            if (builderIndex >= 0)
            {
                Builder builder = builders[builderIndex];
                builders[builderIndex] = new Builder
                {
                    Pubkey = builder.Pubkey,
                    Version = builder.Version,
                    ExecutionAddress = builder.ExecutionAddress,
                    Balance = builder.Balance + deposit.Amount,
                    DepositEpoch = builder.DepositEpoch,
                    WithdrawableEpoch = builder.WithdrawableEpoch,
                };
                continue;
            }

            // Reached only under preBeta5, which looks up the builder before the credentials.
            if (!builderCredentials)
            {
                KeepUnchecked(deposit);
                continue;
            }

            if (preBeta5 && IsPendingValidator(deposit.Pubkey))
            {
                kept.Add(deposit);
                continue;
            }

            if (!IsValidSignature(deposit))
            {
                // A deposit known to be invalid never makes its pubkey a pending validator, so it is not added to uncheckedKept.
                if (!preBeta5 && (validatorPubkeys.Contains(deposit.Pubkey) || IsPendingValidator(deposit.Pubkey)))
                    kept.Add(deposit);
                continue;
            }

            builders.Add(CreateBuilder(
                deposit.Pubkey,
                Presets.PayloadBuilderVersion,
                new Address(deposit.WithdrawalCredentials!.Bytes[12..]),
                deposit.Amount,
                deposit.Slot));
        }

        state.Builders = builders.ToArray();
        state.PendingDeposits = [.. kept];

        void KeepUnchecked(PendingDeposit deposit)
        {
            kept.Add(deposit);
            if (!uncheckedKept.TryGetValue(deposit.Pubkey, out List<PendingDeposit>? pending))
                uncheckedKept[deposit.Pubkey] = pending = [];
            pending.Add(deposit);
        }

        bool IsValidSignature(PendingDeposit deposit) =>
            DepositSignatureVerifier.IsValid(signingSpec, deposit.Pubkey, deposit.WithdrawalCredentials!, deposit.Amount, deposit.Signature);

        bool IsPendingValidator(BlsPublicKey pubkey)
        {
            if (pendingValidators.Contains(pubkey)) return true;
            if (!uncheckedKept.Remove(pubkey, out List<PendingDeposit>? candidates)) return false;
            foreach (PendingDeposit candidate in candidates)
            {
                if (IsValidSignature(candidate))
                {
                    pendingValidators.Add(pubkey);
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Spec <c>initialize_ptc_window</c>: 32 empty (zero-index) committees standing in for "previous
    /// epoch" history that never had a PTC, followed by the real committees for the current epoch and
    /// the one epoch of lookahead the shuffling already determines.
    /// </summary>
    public static PayloadTimelinessCommittee[] InitializePtcWindow(BeaconStateFulu pre, ulong currentEpoch)
    {
        PayloadTimelinessCommittee[] emptyPreviousEpoch = EmptyPtcWindow((int)Presets.SlotsPerEpoch);

        List<PayloadTimelinessCommittee> ptcs = [];
        for (ulong e = 0; e < 1 + Presets.MinSeedLookahead; e++)
        {
            ulong epoch = currentEpoch + e;
            ulong startSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch);
            CommitteeCache committees = CommitteeCache.Build(pre, epoch);
            for (ulong i = 0; i < Presets.SlotsPerEpoch; i++)
                ptcs.Add(ComputePtc(pre, committees, startSlot + i));
        }

        return [.. emptyPreviousEpoch, .. ptcs];
    }

    /// <summary>Spec <c>compute_ptc</c>: the (possibly-duplicate) payload timeliness committee for one slot.</summary>
    private static PayloadTimelinessCommittee ComputePtc(BeaconStateFulu pre, CommitteeCache committees, ulong slot) =>
        ComputePtcFromSeed(pre.GetSeed(BeaconStateAccessors.ComputeEpochAtSlot(slot), DomainType.PtcAttester), pre.Validators!, committees, slot);

    /// <summary>Computes the slot's PTC from its domain seed and validator balances.</summary>
    internal static PayloadTimelinessCommittee ComputePtcFromSeed(Hash256 domainSeed, Validator[] validators, CommitteeCache committees, ulong slot)
    {
        Span<byte> preimage = stackalloc byte[32 + 8];
        domainSeed.Bytes.CopyTo(preimage);
        BinaryPrimitives.WriteUInt64LittleEndian(preimage[32..], slot);
        byte[] seed = ThreadSha256.HashData(preimage);

        using ArrayPoolList<int> indices = new(0);
        for (int i = 0; i < committees.CommitteesPerSlot; i++)
            indices.AddRange(committees.GetBeaconCommittee(slot, i));

        int[] selected = ComputeBalanceWeightedSelection(validators, indices, seed, (int)Presets.PtcSize, shuffleIndices: false);
        ulong[] ptcIndices = new ulong[selected.Length];
        for (int i = 0; i < selected.Length; i++)
            ptcIndices[i] = (ulong)selected[i];

        return new PayloadTimelinessCommittee
        {
            Indices = ptcIndices,
        };
    }

    /// <summary>
    /// Spec <c>compute_balance_weighted_selection</c>: samples <paramref name="size"/> indices from
    /// <paramref name="indices"/> by effective balance, with replacement. Mirrors the existing
    /// <see cref="BeaconStateAccessors.ComputeProposerIndex"/> rejection-sampling loop, generalized to
    /// keep sampling until <paramref name="size"/> selections are made instead of stopping at the first.
    /// Takes the registry rather than a state so the Fulu-typed upgrade and the Gloas-typed epoch
    /// processing (<see cref="GloasEpochProcessing"/>) share the one implementation.
    /// </summary>
    internal static int[] ComputeBalanceWeightedSelection(Validator[] validators, IReadOnlyList<int> indices, ReadOnlySpan<byte> seed, int size, bool shuffleIndices)
    {
        if (indices.Count == 0)
            throw new BeaconStateException("Cannot select a balance-weighted committee from an empty candidate list");

        Span<byte> preimage = stackalloc byte[32 + 8];
        seed[..32].CopyTo(preimage);

        int[] selected = new int[size];
        int selectedCount = 0;
        // Re-hashed only every 16th draw and reused for the 16 draws in between, matching the spec's
        // own random-byte batching (each sha256 output yields eight 2-byte random values).
        Span<byte> randomBytes = stackalloc byte[32];
        ulong i = 0;
        while (selectedCount < size)
        {
            ulong offset = i % 16 * 2;
            if (offset == 0)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(preimage[32..], i / 16);
                ThreadSha256.HashData(preimage, randomBytes);
            }

            int nextIndex = (int)(i % (ulong)indices.Count);
            if (shuffleIndices)
                nextIndex = SwapOrNotShuffle.ComputeShuffledIndex(nextIndex, indices.Count, seed);

            ulong effectiveBalance = validators[indices[nextIndex]].EffectiveBalance;
            ulong randomValue = BinaryPrimitives.ReadUInt16LittleEndian(randomBytes[(int)offset..]);
            ulong weight = effectiveBalance * BeaconStateAccessors.MaxRandomValue;
            ulong threshold = Presets.MaxEffectiveBalanceElectra * randomValue;
            if (weight >= threshold)
                selected[selectedCount++] = indices[nextIndex];
            i++;
        }

        return selected;
    }
}
