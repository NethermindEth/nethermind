// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Reflection;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Ssz.Merkleization;
using Transaction = Nethermind.Merge.Plugin.SszRest.SszTransaction;
using Withdrawal = Nethermind.Merge.Plugin.SszRest.SszWithdrawal;

namespace Nethermind.BeaconChain.StateTransition;

/// <summary>
/// Reports execution payload validity to the state transition — the spec's
/// <c>ExecutionEngine.verify_and_notify_new_payload</c>.
/// </summary>
public interface INewPayloadNotifier
{
    /// <summary>Returns the execution layer's verdict on the body's payload (with its versioned hashes and execution requests).</summary>
    /// <remarks>
    /// <see cref="ExecutionStatus.Optimistic"/> is neither rejected nor validated;
    /// fork choice must retain that distinction.
    /// </remarks>
    ExecutionStatus NotifyNewPayload(BeaconBlockBody body);

    /// <summary>
    /// Gloas <c>ExecutionEngine.verify_and_notify_new_payload</c> for an envelope
    /// (spec <c>verify_execution_payload_envelope</c>, EIP-7732).
    /// </summary>
    /// <remarks>
    /// The throwing default supports pre-Gloas test doubles; <see cref="RequireEnvelopeSupport"/>
    /// rejects it at production startup.
    /// </remarks>
    ExecutionStatus NotifyNewPayload(ExecutionPayloadGloas payload, Hash256?[] versionedHashes, Hash256 parentBeaconBlockRoot, ExecutionRequestsGloas executionRequests) =>
        throw new NotSupportedException($"{GetType().Name} does not implement execution-layer notification for Gloas execution payload envelopes");

    /// <summary>
    /// Rejects a notifier using the throwing envelope default; run at production startup
    /// to detect missing envelope support before Gloas activation.
    /// </summary>
    /// <exception cref="InvalidOperationException">The notifier does not implement the envelope overload.</exception>
    static void RequireEnvelopeSupport(INewPayloadNotifier notifier)
    {
        Type type = notifier.GetType();
        InterfaceMapping map = type.GetInterfaceMap(typeof(INewPayloadNotifier));
        for (int i = 0; i < map.InterfaceMethods.Length; i++)
        {
            MethodInfo declared = map.InterfaceMethods[i];
            if (declared.Name != nameof(NotifyNewPayload) || declared.GetParameters()[0].ParameterType != typeof(ExecutionPayloadGloas))
                continue;
            if (map.TargetMethods[i].DeclaringType == typeof(INewPayloadNotifier))
                throw new InvalidOperationException(
                    $"{type.FullName} does not implement execution-layer notification for Gloas execution payload envelopes; " +
                    "a Gloas node cannot follow the chain without one");
            return;
        }
        throw new InvalidOperationException($"{nameof(INewPayloadNotifier)} envelope overload not found in the interface map of {type.FullName}");
    }
}

/// <summary>
/// The Electra/Fulu <c>process_block</c> sub-transitions over <see cref="BeaconStateFulu"/>.
/// </summary>
/// <remarks>
/// Follows consensus-specs v1.6.1 <c>specs/electra/beacon-chain.md</c> and Fulu's execution
/// payload blob limit. Spec assertions throw <see cref="BeaconStateException"/>.
/// Operations are independently callable; signature checks may be disabled for verified
/// replay or spec tests with <c>bls_setting: 2</c>.
/// </remarks>
public static partial class BlockProcessing
{
    /// <summary>
    /// Spec <c>process_block</c>. The outer block (proposer) signature is not part of
    /// <c>process_block</c>; verify it separately with
    /// <see cref="SignatureSets.VerifyProposerSignature(BeaconStateFulu, SignedBeaconBlock, PubkeyCache)"/>.
    /// </summary>
    /// <param name="maxBlobsPerBlock">The blob limit for the state's epoch; see <see cref="ProcessExecutionPayload"/>.</param>
    /// <remarks>The operation signatures are verified as one <see cref="BlockSignatureBatch"/>, with the serial verdicts and messages.</remarks>
    public static void ProcessBlock(BeaconStateFulu state, BeaconBlock block, EpochCache cache, PubkeyCache pubkeys, INewPayloadNotifier notifier, ulong maxBlobsPerBlock, bool verifySignatures = true)
    {
        if (verifySignatures)
            BlockSignatureBatch.Run(pubkeys.SignatureVerifier, batch => ProcessBlock(state, block, cache, pubkeys, notifier, maxBlobsPerBlock, verifySignatures: true, batch));
        else
            ProcessBlock(state, block, cache, pubkeys, notifier, maxBlobsPerBlock, verifySignatures: false, batch: null);
    }

    /// <summary>Spec <c>process_block</c>, deferring the signatures to <paramref name="batch"/> or, when it is <c>null</c>, verifying each at its own step.</summary>
    internal static void ProcessBlock(BeaconStateFulu state, BeaconBlock block, EpochCache cache, PubkeyCache pubkeys, INewPayloadNotifier notifier, ulong maxBlobsPerBlock, bool verifySignatures, BlockSignatureBatch? batch)
    {
        BeaconBlockBody body = block.Body!;
        ProcessBlockHeader(state, block);
        ProcessWithdrawals(state, body.ExecutionPayload!);
        ProcessExecutionPayload(state, body, notifier, maxBlobsPerBlock);
        PredecodeBlockSignatures(body, batch);
        ProcessRandao(state, body, pubkeys, verifySignatures, batch);
        ProcessEth1Data(state, body);
        ProcessOperations(state, body, cache, pubkeys, verifySignatures, batch);
        ProcessSyncAggregate(state, body.SyncAggregate!, cache, pubkeys, verifySignatures, batch);
    }

    /// <summary>Spec <c>process_block_header</c>: validates the block against the chain tip and caches it as the latest header.</summary>
    public static partial void ProcessBlockHeader(BeaconStateFulu state, BeaconBlock block);

    /// <summary>
    /// Spec <c>process_withdrawals</c> (Electra): asserts the payload withdrawals equal
    /// <c>get_expected_withdrawals</c> (pending partial sweep plus the bounded full/partial
    /// validator sweep), deducts the withdrawn balances, and advances the sweep cursors.
    /// </summary>
    public static void ProcessWithdrawals(BeaconStateFulu state, ExecutionPayload payload)
    {
        RefList16<Withdrawal> expected = new();
        int processedPartialWithdrawalsCount = GetExpectedWithdrawals(state, ref expected);

        Withdrawal[] actual = payload.Withdrawals ?? [];
        if (actual.Length != expected.Count)
            throw new BeaconStateException($"Payload has {actual.Length} withdrawals, expected {expected.Count}");
        for (int i = 0; i < actual.Length; i++)
        {
            if (!WithdrawalEquals(actual[i], expected[i]))
                throw new BeaconStateException($"Payload withdrawal {i} does not match the expected withdrawal");
        }

        foreach (Withdrawal withdrawal in expected.AsSpan())
        {
            state.DecreaseBalance((int)withdrawal.ValidatorIndex, withdrawal.Amount);
        }

        if (processedPartialWithdrawalsCount != 0)
            state.PendingPartialWithdrawals = state.PendingPartialWithdrawals![processedPartialWithdrawalsCount..];

        if (expected.Count != 0)
            state.NextWithdrawalIndex = expected[^1].Index + 1;

        ulong validatorCount = (ulong)state.ReadOnlyValidators.Length;
        state.NextWithdrawalValidatorIndex = expected.Count == Presets.MaxWithdrawalsPerPayload
            ? (expected[^1].ValidatorIndex + 1) % validatorCount
            : (state.NextWithdrawalValidatorIndex + (ulong)Presets.MaxValidatorsPerWithdrawalsSweep) % validatorCount;
    }

    /// <summary>Spec <c>get_expected_withdrawals</c> (Electra): adds to <paramref name="withdrawals"/> the withdrawals the payload of a block on <paramref name="state"/>, processed to the block's slot, must carry.</summary>
    public static void GetExpectedWithdrawals(BeaconStateFulu state, ArrayPoolList<Withdrawal> withdrawals)
    {
        RefList16<Withdrawal> expected = new();
        GetExpectedWithdrawals(state, ref expected);
        withdrawals.AddRange(expected.AsSpan());
    }

    /// <summary>Spec <c>get_expected_withdrawals</c> (Electra), returning the number of consumed pending partial withdrawals.</summary>
    private static int GetExpectedWithdrawals(BeaconStateFulu state, ref RefList16<Withdrawal> withdrawals)
    {
        ulong epoch = state.GetCurrentEpoch();
        ulong withdrawalIndex = state.NextWithdrawalIndex;
        ulong validatorIndex = state.NextWithdrawalValidatorIndex;
        int processedPartialWithdrawalsCount = 0;

        // [New in Electra:EIP7251] Consume pending partial withdrawals.
        foreach (PendingPartialWithdrawal pending in state.PendingPartialWithdrawals!)
        {
            if (pending.WithdrawableEpoch > epoch || withdrawals.Count == Presets.MaxPendingPartialsPerWithdrawalsSweep)
                break;

            Validator validator = state.ReadOnlyValidators[(int)pending.ValidatorIndex];
            bool hasSufficientEffectiveBalance = validator.EffectiveBalance >= Presets.MinActivationBalance;
            ulong balance = state.Balances![(int)pending.ValidatorIndex] - TotalWithdrawn(withdrawals.AsSpan(), pending.ValidatorIndex);
            if (validator.ExitEpoch == Presets.FarFutureEpoch && hasSufficientEffectiveBalance && balance > Presets.MinActivationBalance)
            {
                withdrawals.Add(new Withdrawal
                {
                    Index = withdrawalIndex++,
                    ValidatorIndex = pending.ValidatorIndex,
                    Address = new Address(validator.WithdrawalCredentials!),
                    Amount = Math.Min(balance - Presets.MinActivationBalance, pending.Amount),
                });
            }
            processedPartialWithdrawalsCount++;
        }

        int bound = Math.Min(state.ReadOnlyValidators.Length, Presets.MaxValidatorsPerWithdrawalsSweep);
        for (int i = 0; i < bound; i++)
        {
            Validator validator = state.ReadOnlyValidators[(int)validatorIndex];
            ulong balance = state.Balances![(int)validatorIndex] - TotalWithdrawn(withdrawals.AsSpan(), validatorIndex);
            if (validator.IsFullyWithdrawableValidator(balance, epoch))
            {
                withdrawals.Add(new Withdrawal
                {
                    Index = withdrawalIndex++,
                    ValidatorIndex = validatorIndex,
                    Address = new Address(validator.WithdrawalCredentials!),
                    Amount = balance,
                });
            }
            else if (validator.IsPartiallyWithdrawableValidator(balance))
            {
                withdrawals.Add(new Withdrawal
                {
                    Index = withdrawalIndex++,
                    ValidatorIndex = validatorIndex,
                    Address = new Address(validator.WithdrawalCredentials!),
                    Amount = balance - validator.GetMaxEffectiveBalance(),
                });
            }
            if (withdrawals.Count == Presets.MaxWithdrawalsPerPayload)
                break;
            validatorIndex = (validatorIndex + 1) % (ulong)state.ReadOnlyValidators.Length;
        }

        return processedPartialWithdrawalsCount;
    }

    private static partial ulong TotalWithdrawn(ReadOnlySpan<Withdrawal> withdrawals, ulong validatorIndex);

    private static bool WithdrawalEquals(Withdrawal a, Withdrawal b) =>
        a.Index == b.Index && a.ValidatorIndex == b.ValidatorIndex && a.Address == b.Address && a.Amount == b.Amount;

    /// <summary>
    /// Spec <c>process_execution_payload</c> (Fulu): validates the payload against the state,
    /// queries the execution layer, and caches the payload header.
    /// </summary>
    /// <param name="maxBlobsPerBlock">
    /// Fulu <c>get_blob_parameters(get_current_epoch(state)).max_blobs_per_block</c>, resolved
    /// by the caller through <see cref="BeaconChainSpec.GetBlobParameters"/>.
    /// </param>
    public static void ProcessExecutionPayload(BeaconStateFulu state, BeaconBlockBody body, INewPayloadNotifier notifier, ulong maxBlobsPerBlock)
    {
        ExecutionPayload payload = body.ExecutionPayload!;
        if (payload.ParentHash != state.LatestExecutionPayloadHeader!.BlockHash)
            throw new BeaconStateException($"Payload parent hash {payload.ParentHash} does not match latest payload header block hash");
        if (payload.PrevRandao != state.GetRandaoMix(state.GetCurrentEpoch()))
            throw new BeaconStateException("Payload prev_randao does not match the current randao mix");
        if (payload.Timestamp != ComputeTimeAtSlot(state, state.Slot))
            throw new BeaconStateException($"Payload timestamp {payload.Timestamp} does not match slot {state.Slot}");
        if ((ulong)(body.BlobKzgCommitments?.Length ?? 0) > maxBlobsPerBlock)
            throw new BeaconStateException($"Blob commitment count {body.BlobKzgCommitments!.Length} exceeds limit {maxBlobsPerBlock}");

        // Irrelevant is default(ExecutionStatus): a notifier that returns no verdict must not admit the block.
        ExecutionStatus executionStatus = notifier.NotifyNewPayload(body);
        if (executionStatus is ExecutionStatus.Invalid or ExecutionStatus.Irrelevant)
            throw new BeaconStateException($"Execution payload was rejected by the execution layer ({executionStatus})");

        Transaction.MerkleizeList(payload.Transactions ?? [], Presets.MaxTransactionsPerPayload, out UInt256 transactionsRoot);
        Withdrawal.MerkleizeList(payload.Withdrawals ?? [], (ulong)Presets.MaxWithdrawalsPerPayload, out UInt256 withdrawalsRoot);
        state.LatestExecutionPayloadHeader = new ExecutionPayloadHeader
        {
            ParentHash = payload.ParentHash,
            FeeRecipient = payload.FeeRecipient,
            StateRoot = payload.StateRoot,
            ReceiptsRoot = payload.ReceiptsRoot,
            LogsBloom = payload.LogsBloom,
            PrevRandao = payload.PrevRandao,
            BlockNumber = payload.BlockNumber,
            GasLimit = payload.GasLimit,
            GasUsed = payload.GasUsed,
            Timestamp = payload.Timestamp,
            ExtraData = payload.ExtraData,
            BaseFeePerGas = payload.BaseFeePerGas,
            BlockHash = payload.BlockHash,
            TransactionsRoot = new Hash256(transactionsRoot.ToLittleEndian()),
            WithdrawalsRoot = new Hash256(withdrawalsRoot.ToLittleEndian()),
            BlobGasUsed = payload.BlobGasUsed,
            ExcessBlobGas = payload.ExcessBlobGas,
        };
    }

    private static ulong ComputeTimeAtSlot(BeaconStateFulu state, ulong slot) =>
        state.GenesisTime + (slot - Presets.GenesisSlot) * Presets.SecondsPerSlot;

    public static partial void ProcessRandao(BeaconStateFulu state, BeaconBlockBody body, PubkeyCache pubkeys, bool verifySignature = true, BlockSignatureBatch? batch = null);

    /// <summary>Spec <c>process_eth1_data</c>: records the vote and adopts it once it has a majority of the voting period.</summary>
    public static partial void ProcessEth1Data(BeaconStateFulu state, BeaconBlockBody body);

    /// <summary>
    /// Spec <c>process_operations</c> (Electra): checks the expected Eth1 deposit count, then
    /// dispatches every operation list in spec order.
    /// </summary>
    public static void ProcessOperations(BeaconStateFulu state, BeaconBlockBody body, EpochCache cache, PubkeyCache pubkeys, bool verifySignatures = true, BlockSignatureBatch? batch = null)
    {
        PendingDeposit[] pendingDeposits = state.PendingDeposits!;
        state.PendingDeposits = [];
        // [Modified in Electra:EIP6110] The former deposit mechanism is disabled once all
        // pre-request deposits are processed.
        ulong eth1DepositIndexLimit = Math.Min(state.Eth1Data!.DepositCount, state.DepositRequestsStartIndex);
        bool fulu = state.GetCurrentEpoch() >= cache.ResolveSigningSpec(state.GenesisValidatorsRoot!).FuluForkEpoch;
        ulong expectedDeposits = !fulu && state.Eth1DepositIndex < eth1DepositIndexLimit
            ? Math.Min(Presets.MaxDeposits, eth1DepositIndexLimit - state.Eth1DepositIndex)
            : 0;
        if ((ulong)(body.Deposits?.Length ?? 0) != expectedDeposits)
            throw new BeaconStateException($"Block has {body.Deposits?.Length ?? 0} deposits, expected {expectedDeposits}");

        foreach (ProposerSlashing slashing in body.ProposerSlashings ?? [])
        {
            ProcessProposerSlashing(state, slashing, cache, pubkeys, verifySignatures, batch);
        }
        foreach (AttesterSlashing slashing in body.AttesterSlashings ?? [])
        {
            ProcessAttesterSlashing(state, slashing, cache, pubkeys, verifySignatures, batch);
        }
        foreach (Attestation attestation in body.Attestations ?? [])
        {
            ProcessAttestation(state, attestation, cache, pubkeys, verifySignatures, batch);
        }
        cache.IndexDepositPubkeys(state.ValidatorBuffer!.Items, body.Deposits ?? []);
        foreach (Deposit deposit in body.Deposits ?? [])
        {
            ProcessDeposit(state, deposit, cache.SigningSpec, cache);
        }
        PendingWithdrawalBatch withdrawals = new(state.PendingPartialWithdrawals!);
        foreach (SignedVoluntaryExit exit in body.VoluntaryExits ?? [])
        {
            ProcessVoluntaryExitCore(state, exit, cache, pubkeys, verifySignatures, batch, withdrawals);
        }
        foreach (SignedBlsToExecutionChange change in body.BlsToExecutionChanges ?? [])
        {
            ProcessBlsToExecutionChange(state, change, verifySignatures, batch, cache.SigningSpec);
        }
        ExecutionRequests requests = body.ExecutionRequests!;
        ProcessDepositRequests(state, requests.Deposits ?? [], cache.SigningSpec);
        ProcessWithdrawalAndConsolidationRequests(state, requests.Withdrawals, requests.Consolidations, cache, withdrawals);
        state.PendingDeposits = state.PendingDeposits.Length == 0 ? pendingDeposits : [.. pendingDeposits, .. state.PendingDeposits];
    }

    public static partial void ProcessProposerSlashing(BeaconStateFulu state, ProposerSlashing slashing, EpochCache cache, PubkeyCache pubkeys, bool verifySignatures = true, BlockSignatureBatch? batch = null);
    private static partial bool HeaderEquals(BeaconBlockHeader a, BeaconBlockHeader b);
    public static partial void ProcessAttesterSlashing(BeaconStateFulu state, AttesterSlashing slashing, EpochCache cache, PubkeyCache pubkeys, bool verifySignatures = true, BlockSignatureBatch? batch = null);
    public static partial bool IsValidIndexedAttestation(BeaconStateFulu state, IndexedAttestation attestation, PubkeyCache pubkeys, bool verifySignature, BlockSignatureBatch.Deferral? deferral = null);

    /// <summary>
    /// Spec <c>process_attestation</c> (Electra): validates the EIP-7549 aggregate, sets
    /// participation flags, and credits the proposer reward.
    /// </summary>
    public static partial void ProcessAttestation(BeaconStateFulu state, Attestation attestation, EpochCache cache, PubkeyCache pubkeys, bool verifySignature = true, BlockSignatureBatch? batch = null);

    /// <summary>
    /// Spec <c>get_attestation_participation_flag_indices</c> (Deneb/EIP-7045 timeliness rules),
    /// returned as a bitmask over the participation flag indices.
    /// </summary>
    /// <exception cref="BeaconStateException">The attestation source does not match the justified checkpoint.</exception>
    private static partial byte GetAttestationParticipationFlagIndices(BeaconStateFulu state, AttestationData data, ulong inclusionDelay);

    /// <summary>Spec <c>process_deposit</c>: verifies the Eth1 deposit tree Merkle branch, then applies the deposit.</summary>
    public static void ProcessDeposit(BeaconStateFulu state, Deposit deposit, BeaconChainSpec? spec = null, EpochCache? cache = null)
    {
        DepositData data = deposit.Data!;
        // The +1 accounts for the SSZ list-length mix-in of the deposit tree.
        if (!IsValidMerkleBranch(SszRoots.HashTreeRoot(data), deposit.Proof!, Presets.DepositContractTreeDepth + 1, state.Eth1DepositIndex, state.Eth1Data!.DepositRoot!))
            throw new BeaconStateException($"Invalid Merkle proof for deposit {state.Eth1DepositIndex}");

        // Deposits must be processed in order.
        state.Eth1DepositIndex++;

        ApplyDeposit(state, data.Pubkey, data.WithdrawalCredentials!, data.Amount, data.Signature, spec, cache);
    }

    /// <summary>Spec <c>is_valid_merkle_branch</c>.</summary>
    private static bool IsValidMerkleBranch(Hash256 leaf, Hash256[] branch, int depth, ulong index, Hash256 root)
    {
        Span<byte> preimage = stackalloc byte[64];
        Span<byte> value = stackalloc byte[32];
        leaf.Bytes.CopyTo(value);
        for (int i = 0; i < depth; i++)
        {
            if ((index >> i & 1) == 1)
            {
                branch[i].Bytes.CopyTo(preimage);
                value.CopyTo(preimage[32..]);
            }
            else
            {
                value.CopyTo(preimage);
                branch[i].Bytes.CopyTo(preimage[32..]);
            }
            ThreadSha256.HashData(preimage, value);
        }
        return value.SequenceEqual(root.Bytes);
    }

    /// <summary>
    /// Spec <c>apply_deposit</c> (Electra): registers a new validator when the proof of possession
    /// is valid (an invalid signature silently skips the deposit), and queues the amount as a
    /// pending deposit.
    /// </summary>
    private static void ApplyDeposit(BeaconStateFulu state, BlsPublicKey pubkey, Hash256 withdrawalCredentials, ulong amount, BlsSignature signature, BeaconChainSpec? spec, EpochCache? cache)
    {
        if ((cache is null ? FindValidatorIndex(state, pubkey) : cache.FindRequestValidator(state.ValidatorBuffer!.Items, pubkey)) is null)
        {
            if (!DepositSignatureVerifier.IsValid(spec ?? BeaconChainSpec.ForGenesisValidatorsRoot(state.GenesisValidatorsRoot!), pubkey, withdrawalCredentials, amount, signature))
                return;
            state.AddValidatorToRegistry(pubkey, withdrawalCredentials, 0);
            cache?.RegisterDepositedValidator(state.ValidatorBuffer!.Items);
        }

        state.PendingDeposits = [.. state.PendingDeposits!, new PendingDeposit
        {
            Pubkey = pubkey,
            WithdrawalCredentials = withdrawalCredentials,
            Amount = amount,
            Signature = signature,
            // GENESIS_SLOT distinguishes Eth1-path deposits from pending deposit requests.
            Slot = Presets.GenesisSlot,
        }];
    }

    public static partial void ProcessVoluntaryExit(BeaconStateFulu state, SignedVoluntaryExit signedExit, EpochCache cache, PubkeyCache pubkeys, bool verifySignature = true, BlockSignatureBatch? batch = null);
    public static partial void ProcessBlsToExecutionChange(BeaconStateFulu state, SignedBlsToExecutionChange signedChange, bool verifySignature = true, BlockSignatureBatch? batch = null, BeaconChainSpec? spec = null);
    public static partial void ProcessDepositRequest(BeaconStateFulu state, DepositRequest request, BeaconChainSpec? spec = null);
    public static partial void ProcessWithdrawalRequest(BeaconStateFulu state, WithdrawalRequest request, EpochCache cache);
    public static partial void ProcessConsolidationRequest(BeaconStateFulu state, ConsolidationRequest request, EpochCache cache);
    private static partial void ProcessDepositRequests(BeaconStateFulu state, DepositRequest[] requests, BeaconChainSpec? spec = null);
    private static partial bool IsValidSwitchToCompoundingRequest(BeaconStateFulu state, ConsolidationRequest request, int? sourceIndex);

    /// <summary>Spec <c>switch_to_compounding_validator</c>.</summary>
    private static partial void SwitchToCompoundingValidator(BeaconStateFulu state, int index);

    /// <summary>Spec <c>queue_excess_active_balance</c>.</summary>
    private static void QueueExcessActiveBalance(BeaconStateFulu state, int index)
    {
        ulong balance = state.Balances![index];
        if (balance <= Presets.MinActivationBalance)
            return;

        state.Balances[index] = Presets.MinActivationBalance;
        state.BlockChanges?.Balances.Add(index >> 2);
        Validator validator = state.ReadOnlyValidators[index];
        state.PendingDeposits = [.. state.PendingDeposits!, new PendingDeposit
        {
            Pubkey = validator.Pubkey,
            WithdrawalCredentials = validator.WithdrawalCredentials,
            Amount = balance - Presets.MinActivationBalance,
            // The G2 point at infinity is the signature placeholder, and GENESIS_SLOT
            // distinguishes this from a pending deposit request.
            Signature = new BlsSignature(SignatureSets.G2PointAtInfinity),
            Slot = Presets.GenesisSlot,
        }];
    }

    public static partial void ProcessSyncAggregate(BeaconStateFulu state, SyncAggregate syncAggregate, EpochCache cache, PubkeyCache pubkeys, bool verifySignature = true, BlockSignatureBatch? batch = null);

    /// <summary>Refuses sync committee bits that are not one bit per member, which the SSZ <c>Bitvector[SYNC_COMMITTEE_SIZE]</c> type guarantees on the wire.</summary>
    /// <exception cref="BeaconStateException">The bit count is not <c>SYNC_COMMITTEE_SIZE</c>.</exception>
    internal static void EnsureSyncCommitteeWidth(SyncAggregate syncAggregate)
    {
        int width = syncAggregate.SyncCommitteeBits!.Length;
        if (width != Presets.SyncCommitteeSize)
            throw new BeaconStateException($"Sync committee bits have {width} entries, expected {Presets.SyncCommitteeSize}");
    }

    private static partial int? FindValidatorIndex(BeaconStateFulu state, BlsPublicKey pubkey);
}
