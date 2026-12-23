// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Evm;

/// <summary>Transaction-scoped context for an in-flight EIP-8141 frame transaction: the read-only envelope
/// plus the approval state the outer loop advances and the <c>APPROVE</c> opcode writes.</summary>
/// <remarks>One instance per transaction, not thread-safe: it is mutated by the single frame loop executing it.</remarks>
/// <param name="sender">The transaction sender, and the default target of frames that name none.</param>
/// <param name="nonce">The nonce the envelope was signed at: the account nonce, or the shared <c>nonce_seq</c> when
/// <paramref name="nonceKeys"/> is set.</param>
/// <param name="frames">The envelope's frames, in execution order.</param>
/// <param name="transaction">The envelope <see cref="SigHash"/> is computed from on first read.</param>
/// <param name="sigHash">The canonical signature hash when validation already computed it.</param>
/// <param name="maxCost">The <c>max_cost</c> the payer's approval collects up front.</param>
/// <param name="maxPriorityFeePerGas">EIP-1559 <c>max_priority_fee_per_gas</c> of the envelope.</param>
/// <param name="legacyNonce">The sender's account nonce before any frame executed.</param>
/// <param name="nonceKeys">EIP-8250 nonce keys, or <see langword="null"/> for a plain account nonce.</param>
public sealed class FrameTxContext(
    Address sender,
    ulong nonce,
    TxFrame[] frames,
    Transaction transaction,
    ValueHash256? sigHash,
    in UInt256 maxCost,
    in UInt256 maxPriorityFeePerGas,
    in UInt256 legacyNonce,
    UInt256[]? nonceKeys = null)
{
    /// <summary>The transaction sender: the default target of a frame that names none.</summary>
    public Address Sender { get; } = sender;

    /// <summary>The nonce the envelope was signed at; with <see cref="NonceKeys"/> set, the shared <c>nonce_seq</c>.</summary>
    public ulong Nonce { get; } = nonce;

    /// <summary>The EIP-8250 nonce keys this transaction consumes, or <see langword="null"/> for a plain account nonce.</summary>
    /// <remarks>When non-empty, <see cref="Nonce"/> is the shared <c>nonce_seq</c>: every key sits at it, or for a single-use set every key reads 0. The empty set selects the account nonce.</remarks>
    public UInt256[]? NonceKeys { get; } = nonceKeys;

    /// <summary>The sender's account nonce before any frame executed.</summary>
    /// <remarks>Fixed for the whole transaction: approval, deployment and <c>CREATE</c> all move the live nonce.</remarks>
    public UInt256 LegacyNonce { get; } = legacyNonce;

    /// <summary><c>keccak256(bytes32(len(nonce_keys)) || concat(bytes32(k) for k in nonce_keys))</c>.</summary>
    /// <remarks>The EIP-8141 envelope hashes as the empty key set, the domain its account nonce occupies.</remarks>
    public ValueHash256 NonceKeysHash =>
        NonceKeys is { } keys ? _nonceKeysHash ??= ComputeNonceKeysHash(keys) : AccountNonceKeySetHash;

    private ValueHash256? _nonceKeysHash;

    private static readonly ValueHash256 AccountNonceKeySetHash = ComputeNonceKeysHash([]);

    /// <summary>The envelope's frames, in execution order.</summary>
    public TxFrame[] Frames { get; } = frames;

    /// <summary>The canonical signature hash, which a proof frame with a zero <c>msg</c> proves.</summary>
    /// <remarks>Computed on first read unless validation supplied it: only the default code reads it, for the VERIFY
    /// approval and the set-delegate operation.</remarks>
    public ValueHash256 SigHash => _sigHash ??= transaction.FrameSigHash is { } memo
        ? memo.ValueHash256
        : new ValueHash256(SigHashOfLength(FrameTxSigHash.WideLength)[..ValueHash256.MemorySize]);

    private ValueHash256? _sigHash = sigHash;

    /// <summary>The signature hash of <paramref name="length"/> bytes, which a proof frame with a zero <c>msg</c> of that
    /// length proves.</summary>
    /// <remarks>The 32-byte hash is <see cref="SigHash"/>, so only a 40-byte read encodes and hashes the transaction again.</remarks>
    /// <param name="length">32 or 40.</param>
    public ReadOnlySpan<byte> SigHashOfLength(int length)
    {
        byte[] prefix = _sigHashPrefix ??= new byte[FrameTxSigHash.WideLength];
        if (_sigHashPrefixLength < length)
        {
            if (length == ValueHash256.MemorySize)
            {
                ValueHash256 hash = SigHash;
                hash.Bytes.CopyTo(prefix);
            }
            else
            {
                FrameTxSigHash.Compute(transaction, prefix);
            }

            _sigHashPrefixLength = Math.Max(_sigHashPrefixLength, length);
        }

        return prefix.AsSpan(0, length);
    }

    private byte[]? _sigHashPrefix;
    private int _sigHashPrefixLength;

    /// <summary>The <c>max_cost</c> an approving payer is charged up front: <c>required_max_fee</c> at the block's
    /// base fees plus the largest tip the <c>max_fee</c> budget allows.</summary>
    public UInt256 MaxCost { get; } = maxCost;

    /// <summary>Whether a restored gas-search probe defers escrow without changing fee introspection.</summary>
    internal bool SkipFeeReservation { get; init; }

    /// <summary>EIP-1559 <c>max_priority_fee_per_gas</c> of the envelope.</summary>
    public UInt256 MaxPriorityFeePerGas { get; } = maxPriorityFeePerGas;

    /// <summary>EIP-8141 <c>max_fee</c> of the envelope.</summary>
    public UInt256 MaxFee => transaction.MaxFee;

    /// <summary>Index of the frame currently executing; set by the outer loop before each frame.</summary>
    public int CurrentFrameIndex { get; set; }

    // MAX_FRAMES is 64, so one word holds every frame's bit.
    private ulong _frameSucceededBits;
    private ulong _frameSkippedBits;

    /// <summary>EVM code only runs while some frame executes, so completed means strictly earlier.</summary>
    public bool IsFrameCompleted(int frameIndex) => frameIndex < CurrentFrameIndex;

    /// <summary>Whether a completed frame ran to success; meaningless for a frame that has not completed.</summary>
    public bool HasFrameSucceeded(int frameIndex) => (_frameSucceededBits & (1UL << frameIndex)) != 0;

    /// <summary>Records that <paramref name="frameIndex"/> completed successfully.</summary>
    public void MarkFrameSucceeded(int frameIndex) => _frameSucceededBits |= 1UL << frameIndex;

    /// <summary>Whether a frame was skipped rather than run, as a failed atomic batch's remaining members are.</summary>
    public bool WasFrameSkipped(int frameIndex) => (_frameSkippedBits & (1UL << frameIndex)) != 0;

    /// <summary>Records that <paramref name="frameIndex"/> was skipped rather than run.</summary>
    public void MarkFrameSkipped(int frameIndex) => _frameSkippedBits |= 1UL << frameIndex;


    /// <summary>Whether some frame has authorized the transaction on the sender's behalf.</summary>
    /// <remarks>Set through <see cref="ApplyApproval"/>, which journals it; assigning it directly skips the undo record.</remarks>
    public bool SenderApproved { get; set; }

    /// <summary>The account whose balance covers the transaction, once a frame has approved payment.</summary>
    /// <remarks>Write-once for the life of the transaction, apart from a journal restore.</remarks>
    public Address? Payer { get; set; }

    /// <summary>The frame the outer loop is currently executing.</summary>
    public TxFrame CurrentFrame => Frames[CurrentFrameIndex];

    /// <summary>EIP-7906: lazily-built, sorted view of this transaction's state diff and logs, shared by its ASSERT frames.</summary>
    internal TransactionDiffView? AssertFrameDiffView { get; set; }

    /// <summary>A frame's target with the omitted-target encoding resolved to the sender.</summary>
    public Address ResolvedTarget(int frameIndex) => Frames[frameIndex].Target ?? Sender;

    private HashSet<FrameClaim>? _claims;

    /// <summary><c>HASCLAIM</c>: whether some proof frame's resolved target, left-padded, equals <paramref name="verifier"/>
    /// and <c>resolve_claim</c> of its data equals <paramref name="claim"/> byte for byte, both length bytes included.</summary>
    /// <remarks>The claims are fixed once the proof frames have run, so the set is built on first use and each test is a lookup.
    /// A literal claim is a slice of the immutable frame data; only a claim over the signature hash gets its own buffer.
    /// Validation admits only well-formed proof frames, all leading, so a transaction without a leading proof frame or a
    /// <paramref name="claim"/> that is not exactly one well-formed claim misses without building the set.
    /// As in a proof frame, a <c>msg</c> of exactly 32 or 40 zero bytes in <paramref name="claim"/> stands for the signature
    /// hash of that length.</remarks>
    [SkipLocalsInit]
    public bool HasClaim(in ValueHash256 verifier, ReadOnlySpan<byte> claim)
    {
        if (Frames is not [{ IsProof: true }, ..] || !TxFrame.TryGetClaimLength(claim, out int length) || length != claim.Length)
        {
            return false;
        }

        HashSet<FrameClaim> claims = _claims ??= ResolveClaims();
        if (!TxFrame.IsSigHashMsg(claim[(length - claim[1])..]))
        {
            return claims.GetAlternateLookup<FrameClaimProbe>().Contains(new FrameClaimProbe(verifier, claim));
        }

        Span<byte> resolved = stackalloc byte[TxFrame.MaxClaimLength];
        resolved = resolved[..length];
        ResolveClaim(claim, resolved);
        return claims.GetAlternateLookup<FrameClaimProbe>().Contains(new FrameClaimProbe(verifier, resolved));
    }

    /// <summary>Whether some proof frame at <paramref name="verifier"/> proves the 66-byte claim <c>0x2020 || leftpad32(key) || msg</c>.</summary>
    [SkipLocalsInit]
    public bool HasClaim(Address verifier, Address key, in ValueHash256 msg)
    {
        Span<byte> claim = stackalloc byte[TxFrame.MinClaimLength];
        claim[0] = TxFrame.MinClaimFieldLength;
        claim[1] = TxFrame.MinClaimFieldLength;
        AddressWord(key).Bytes.CopyTo(claim[TxFrame.ClaimHeaderLength..]);
        msg.Bytes.CopyTo(claim[(TxFrame.ClaimHeaderLength + ValueHash256.MemorySize)..]);
        return HasClaim(AddressWord(verifier), claim);
    }

    /// <summary>EIP-8141 <c>resolve_claim</c> of <paramref name="claim"/> over this transaction's signature hash.</summary>
    /// <param name="claim">Exactly one well-formed claim, <c>k || m || key || msg</c>.</param>
    /// <param name="destination">At least <c>claim.Length</c> bytes.</param>
    public void ResolveClaim(ReadOnlySpan<byte> claim, Span<byte> destination)
    {
        int msgLength = claim[1];
        TxFrame.ResolveClaim(claim, TxFrame.IsSigHashMsg(claim[^msgLength..]) ? SigHashOfLength(msgLength) : default, destination);
    }

    /// <summary><c>proves_key</c>: whether some proof frame at <paramref name="verifier"/> proves <paramref name="key"/> over the
    /// signature hash of 32 or of 40 bytes.</summary>
    public bool ProvesKey(Address verifier, ReadOnlySpan<byte> key) => Proves(verifier, key, SigHashOfLength(FrameTxSigHash.WideLength));

    /// <summary><c>proves</c>: whether some proof frame at <paramref name="verifier"/> proves <paramref name="key"/> over
    /// <paramref name="msg40"/> or its first 32 bytes, the claim <c>len(key) || m || key || msg40[:m]</c> for either <c>m</c>.</summary>
    [SkipLocalsInit]
    public bool Proves(Address verifier, ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg40)
    {
        ValueHash256 verifierWord = AddressWord(verifier);
        Span<byte> claim = stackalloc byte[TxFrame.ClaimHeaderLength + key.Length + FrameTxSigHash.WideLength];
        claim[0] = (byte)key.Length;
        key.CopyTo(claim[TxFrame.ClaimHeaderLength..]);
        int msgOffset = TxFrame.ClaimHeaderLength + key.Length;
        foreach (int msgLength in (ReadOnlySpan<int>)[ValueHash256.MemorySize, FrameTxSigHash.WideLength])
        {
            claim[1] = (byte)msgLength;
            msg40[..msgLength].CopyTo(claim[msgOffset..]);
            if (HasClaim(in verifierWord, claim[..(msgOffset + msgLength)])) return true;
        }

        return false;
    }

    private HashSet<FrameClaim> ResolveClaims()
    {
        HashSet<FrameClaim> claims = [with(FrameClaimComparer.Instance)];
        for (int i = 0; i < Frames.Length && Frames[i].IsProof; i++)
        {
            TxFrame frame = Frames[i];
            ReadOnlyMemory<byte> claim = frame.Data[..frame.ClaimLength];
            if (frame.ProvesSigHash)
            {
                byte[] resolved = new byte[claim.Length];
                ResolveClaim(frame.GetClaim(), resolved);
                claim = resolved;
            }

            claims.Add(new FrameClaim(AddressWord(ResolvedTarget(i)), claim));
        }

        return claims;
    }

    private static ValueHash256 AddressWord(Address address)
    {
        ValueHash256 word = default;
        address.Bytes.CopyTo(word.BytesAsSpan[(ValueHash256.MemorySize - Address.Size)..]);
        return word;
    }

    private readonly record struct FrameClaim(ValueHash256 Verifier, ReadOnlyMemory<byte> Claim);

    private readonly ref struct FrameClaimProbe(in ValueHash256 verifier, ReadOnlySpan<byte> claim)
    {
        public readonly ValueHash256 Verifier = verifier;
        public readonly ReadOnlySpan<byte> Claim = claim;
    }

    private sealed class FrameClaimComparer : IEqualityComparer<FrameClaim>, IAlternateEqualityComparer<FrameClaimProbe, FrameClaim>
    {
        public static readonly FrameClaimComparer Instance = new();

        public bool Equals(FrameClaim x, FrameClaim y) => x.Verifier == y.Verifier && x.Claim.Span.SequenceEqual(y.Claim.Span);

        public int GetHashCode(FrameClaim obj) => GetHashCode(obj.Verifier, obj.Claim.Span);

        public bool Equals(FrameClaimProbe alternate, FrameClaim other) => alternate.Verifier == other.Verifier && alternate.Claim.SequenceEqual(other.Claim.Span);

        public int GetHashCode(FrameClaimProbe alternate) => GetHashCode(alternate.Verifier, alternate.Claim);

        public FrameClaim Create(FrameClaimProbe alternate) => new(alternate.Verifier, alternate.Claim.ToArray());

        private static int GetHashCode(in ValueHash256 verifier, ReadOnlySpan<byte> claim)
        {
            HashCode hash = new();
            hash.Add(verifier);
            hash.AddBytes(claim);
            return hash.ToHashCode();
        }
    }

    private const int NoOwner = -1;

    private readonly Dictionary<StorageCell, int> _stateChargeOwner = [];
    private readonly long[] _frameStateGasCorrection = new long[frames.Length];
    private readonly ulong[] _frameExecutionGasUsed = new ulong[frames.Length];
    private readonly ulong[] _frameStateGasUsed = new ulong[frames.Length];
    private readonly List<FrameJournalEntry> _frameJournal = [];

    /// <summary>
    /// Records a completed frame's attributed <c>gas_used</c> so a later frame can read it through
    /// <c>FRAMEPARAM</c> (spec: <c>frame_receipts[frame_index].gas_used</c>). The state component is
    /// the charge before any later refill; <see cref="StateGasUsedFor"/> nets off refill corrections.
    /// </summary>
    public void RecordFrameReceipt(int frame, ulong executionGasUsed, ulong stateGasUsed)
    {
        _frameExecutionGasUsed[frame] = executionGasUsed;
        _frameStateGasUsed[frame] = stateGasUsed;
    }

    /// <summary>Drops a completed frame's attributed state gas when an atomic-batch unroll clears its receipt.</summary>
    public void ClearFrameStateGasUsed(int frame) => _frameStateGasUsed[frame] = 0;

    /// <summary>A completed frame's attributed <c>gas_used.execution</c> (execution gas is never refilled).</summary>
    public ulong ExecutionGasUsedFor(int frame) => _frameExecutionGasUsed[frame];

    /// <summary>A completed frame's attributed <c>gas_used.state</c>, net of refills a later frame applied to it.</summary>
    public ulong StateGasUsedFor(int frame)
    {
        long net = (long)_frameStateGasUsed[frame] - _frameStateGasCorrection[frame];
        return net > 0 ? (ulong)net : 0;
    }

    /// <summary>Journal position captured when an EVM call frame begins, so the rollback boundary that restores world state also restores the approval context, the SSTORE-charge ownership map and per-frame <c>gas_used.state</c> corrections (EIP-8141 Gas Accounting).</summary>
    public int FrameJournalCheckpoint => _frameJournal.Count;

    // Approval only advances, none -> sender approved -> paid, and Payer is write-once, so the stage
    // number the journal keeps is a complete undo record.
    private const int NoApproval = 0;
    private const int SenderApprovedStage = 1;
    private const int PaidStage = 2;

    private int ApprovalStage => Payer is not null ? PaidStage : SenderApproved ? SenderApprovedStage : NoApproval;

    /// <summary>
    /// Evaluates an <c>APPROVE</c> of <paramref name="scope"/> by <paramref name="resolvedTarget"/> against
    /// the transaction's approval context, changing nothing.
    /// </summary>
    /// <remarks>Split from <see cref="ApplyApproval"/> so a caller can charge the approval's gas in between:
    /// a charge that cannot be met must not leave a half-applied approval behind.</remarks>
    /// <param name="plan">The effects an admitted approval will apply; meaningless unless the outcome is
    /// <see cref="FrameApprovalOutcome.Approved"/>.</param>
    internal FrameApprovalOutcome PlanApproval(FrameFlags scope, Address resolvedTarget, IWorldState worldState, out FrameApprovalPlan plan)
    {
        plan = default;
        if (scope == 0 || (scope & ~CurrentFrame.AllowedApproveScope) != 0) return FrameApprovalOutcome.Rejected;

        bool approvesExecution = (scope & FrameFlags.ApproveExecution) != 0;
        bool approvesPayment = (scope & FrameFlags.ApprovePayment) != 0;

        if (approvesExecution && (SenderApproved || resolvedTarget != Sender)) return FrameApprovalOutcome.Rejected;

        bool createsSender = false;
        if (approvesPayment)
        {
            if (Payer is not null) return FrameApprovalOutcome.Rejected;
            // EIP-8141 ordering: payment may not be approved before execution, unless this same APPROVE grants both.
            if (!approvesExecution && !SenderApproved) return FrameApprovalOutcome.Rejected;
            if (!SkipFeeReservation && worldState.GetBalance(resolvedTarget) < MaxCost) return FrameApprovalOutcome.Rejected;

            if (NonceKeys is not { } keys || !KeyedNonceManager.UsesKeyedDomain(keys))
            {
                if (worldState.GetNonce(Sender) >= Eip8250Constants.MaxNonceSeq) return FrameApprovalOutcome.NonceExhausted;
                createsSender = worldState.IsDeadAccount(Sender);
            }
        }

        plan = new FrameApprovalPlan(approvesExecution, approvesPayment, createsSender);
        return FrameApprovalOutcome.Approved;
    }

    /// <summary>EIP-8250 <c>nonce_state_gas</c>: the state gas the approval's nonce consumption owes.</summary>
    /// <remarks>The branches are exclusive: a keyed set writes <c>NONCE_MANAGER</c> slots and never the sender's
    /// account, so <see cref="FrameApprovalPlan.CreatesSender"/> is set only for the account-nonce set.</remarks>
    internal long NonceStateGas<TGasPolicy>(in FrameApprovalPlan plan, IReadOnlyStateProvider state)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        Debug.Assert(!plan.CreatesSender || NonceKeys is not { } keys || !KeyedNonceManager.UsesKeyedDomain(keys),
            "a keyed set never creates the sender, so the two branches must stay exclusive");

        return plan.CreatesSender ? TGasPolicy.GetNewAccountStateCost()
            : plan.ApprovesPayment
                ? KeyedNonceManager.FirstUseCount(state, Sender, NonceKeys) * TGasPolicy.GetStorageSetStateCost()
                : 0;
    }

    /// <summary>
    /// Applies an approval admitted by <see cref="PlanApproval"/>, journaled so the boundary that restores
    /// world state on a nested revert or halt restores the approval context with it.
    /// </summary>
    /// <remarks>The sender's account creation, when the plan calls for one, must already have been charged.</remarks>
    internal void ApplyApproval(in FrameApprovalPlan plan, Address resolvedTarget, IWorldState worldState, IReleaseSpec spec, in StackAccessTracker accessTracker)
    {
        _frameJournal.Add(new FrameJournalEntry(FrameJournalKind.ApprovalAdvanced, default, ApprovalStage, 0));

        if (plan.ApprovesExecution) SenderApproved = true;
        if (!plan.ApprovesPayment) return;

        if (plan.CreatesSender) worldState.CreateAccountIfNotExists(Sender, UInt256.Zero);
        if (!SkipFeeReservation) worldState.SubtractFromBalance(resolvedTarget, MaxCost, spec);
        if (NonceKeys is { } nonceKeys)
        {
            KeyedNonceManager.ConsumeNonceSet(worldState, Sender, nonceKeys, Nonce);
        }
        else
        {
            worldState.IncrementNonce(Sender);
        }

        Payer = resolvedTarget;
        if (spec.UseHotAndColdStorage) accessTracker.WarmUp(resolvedTarget);
    }

    /// <summary>
    /// Records the frame that paid an <c>SSTORE</c> state charge as the outstanding-charge owner
    /// of <paramref name="slot"/>, so a later refill reduces that frame's receipt (spec: journal
    /// the charging frame's index as the outstanding charge owner).
    /// </summary>
    public void RecordStateChargeOwner(in StorageCell slot, int frame)
    {
        ref int owner = ref CollectionsMarshal.GetValueRefOrAddDefault(_stateChargeOwner, slot, out bool existed);
        int previousOwner = existed ? owner : NoOwner;
        owner = frame;
        _frameJournal.Add(new FrameJournalEntry(FrameJournalKind.OwnerSet, slot, previousOwner, 0));
    }

    /// <summary>
    /// Resolves and clears the outstanding-charge owner of <paramref name="slot"/> when a refill
    /// fires, journaling the cleared owner so a revert restores it (spec: clear the slot's ownership
    /// entry). Returns <c>false</c> when no frame owns an outstanding charge there.
    /// </summary>
    public bool TryResolveStateChargeOwner(in StorageCell slot, out int owner)
    {
        if (!_stateChargeOwner.Remove(slot, out owner))
        {
            return false;
        }

        _frameJournal.Add(new FrameJournalEntry(FrameJournalKind.OwnerCleared, slot, owner, 0));
        return true;
    }

    /// <summary>
    /// Subtracts a refilled state-gas charge from the receipt of the frame that paid it
    /// (spec: <c>frame_receipts[owner].gas_used.state -= amount</c>), journaled so a revert undoes it.
    /// </summary>
    public void ReduceFrameStateGas(int owner, long amount)
    {
        _frameStateGasCorrection[owner] += amount;
        _frameJournal.Add(new FrameJournalEntry(FrameJournalKind.ReceiptReduced, default, owner, amount));
    }

    /// <summary>
    /// Undoes approval, ownership and receipt-correction journal entries recorded after
    /// <paramref name="checkpoint"/>, at the same boundary that restores world state.
    /// </summary>
    public void RestoreFrameJournal(int checkpoint)
    {
        int count = _frameJournal.Count;
        if (count == checkpoint) return;

        Span<FrameJournalEntry> entries = CollectionsMarshal.AsSpan(_frameJournal);
        for (int k = count - 1; k >= checkpoint; k--)
        {
            ref FrameJournalEntry entry = ref entries[k];
            switch (entry.Kind)
            {
                case FrameJournalKind.OwnerSet:
                    if (entry.Value == NoOwner)
                    {
                        _stateChargeOwner.Remove(entry.Slot);
                    }
                    else
                    {
                        _stateChargeOwner[entry.Slot] = entry.Value;
                    }
                    break;
                case FrameJournalKind.OwnerCleared:
                    _stateChargeOwner[entry.Slot] = entry.Value;
                    break;
                case FrameJournalKind.ReceiptReduced:
                    _frameStateGasCorrection[entry.Value] -= entry.Amount;
                    break;
                case FrameJournalKind.ApprovalAdvanced:
                    SenderApproved = entry.Value >= SenderApprovedStage;
                    if (entry.Value < PaidStage) Payer = null;
                    break;
            }
        }

        _frameJournal.RemoveRange(checkpoint, count - checkpoint);
    }

    /// <summary>The refill-driven reduction of <paramref name="frame"/>'s <c>gas_used.state</c>.</summary>
    public long StateGasCorrectionFor(int frame) => _frameStateGasCorrection[frame];

    private enum FrameJournalKind : byte
    {
        OwnerSet,
        OwnerCleared,
        ReceiptReduced,
        ApprovalAdvanced,
    }

    /// <summary><see cref="Value"/> carries the entry's undo target: a frame index for the ownership and
    /// receipt kinds, the previous approval stage for <see cref="FrameJournalKind.ApprovalAdvanced"/>.</summary>
    private readonly record struct FrameJournalEntry(FrameJournalKind Kind, StorageCell Slot, int Value, long Amount);

    /// <exception cref="ArgumentOutOfRangeException">The set is longer than a well-formed one, which the
    /// fixed-size preimage buffer cannot hold.</exception>
    [SkipLocalsInit]
    private static ValueHash256 ComputeNonceKeysHash(UInt256[] nonceKeys)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(nonceKeys.Length, Eip8250Constants.MaxNonceKeys);

        Span<byte> input = stackalloc byte[(1 + Eip8250Constants.MaxNonceKeys) * 32];
        new UInt256((ulong)nonceKeys.Length).ToBigEndian(input[..32]);
        for (int i = 0; i < nonceKeys.Length; i++)
        {
            nonceKeys[i].ToBigEndian(input.Slice((i + 1) * 32, 32));
        }

        return ValueKeccak.Compute(input[..((nonceKeys.Length + 1) * 32)]);
    }
}

/// <summary>Outcome of evaluating an EIP-8141 <c>APPROVE</c> against a transaction's approval context.</summary>
internal enum FrameApprovalOutcome : byte
{
    /// <summary>The approval is admissible.</summary>
    Approved,

    /// <summary>A guard refused the approval; the requesting call frame reverts.</summary>
    Rejected,

    /// <summary>The sender's nonce sequence is exhausted; the requesting call frame halts exceptionally.</summary>
    NonceExhausted,
}

/// <summary>The effects an admitted <c>APPROVE</c> will apply, so its caller can charge for them beforehand.</summary>
internal readonly record struct FrameApprovalPlan(bool ApprovesExecution, bool ApprovesPayment, bool CreatesSender);
