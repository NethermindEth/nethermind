// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Core;

/// <summary>The kind of an EIP-8141 frame: it fixes both the caller the frame runs as and where the frame may
/// appear in the transaction.</summary>
/// <remarks>Not closed at the wire boundary: a decoded frame can carry any byte, so
/// <see cref="FrameTxValidation.IsWellFormed"/> still range-checks the value.</remarks>
public enum FrameMode : byte
{
    /// <summary>An ordinary frame, called by <c>ENTRY_POINT</c>.</summary>
    Default = 0,

    /// <summary>A read-only frame, called by <c>ENTRY_POINT</c>, whose failure invalidates the whole transaction
    /// instead of merely reverting.</summary>
    /// <remarks>
    /// Ordinarily the transaction's validation prefix, where <see cref="TxFrame.Flags"/> lets it approve execution or
    /// payment; the approval scope comes from the flags, not from this mode. Consensus does not confine a VERIFY
    /// frame to that prefix — one may sit behind a body frame — though it may neither follow an ASSERT frame nor
    /// directly follow an atomic-batch one. The public mempool additionally refuses a VERIFY frame behind the
    /// first frame flagged to approve payment (<see cref="FrameTxValidation.HasVerifyFrameAfterPrefix"/>): its
    /// revert would invalidate an already-announced transaction on state the pool never simulated.
    /// </remarks>
    Verify = 1,

    /// <summary>The one mode called by the transaction sender rather than <c>ENTRY_POINT</c>, and so the only one
    /// that may carry <see cref="TxFrame.Value"/>.</summary>
    /// <remarks>Rejected at execution unless an earlier frame has already approved execution for the sender.</remarks>
    Sender = 2,

    /// <summary>EIP-7906: a read-only trailing frame, called by <c>ENTRY_POINT</c>, that asserts the
    /// transaction's outcome.</summary>
    Assert = 3,

    /// <summary>A leading frame, called by <c>ENTRY_POINT</c>, that proves a claim <c>(verifier, key, msg)</c> by
    /// calling its target, the verifier, in the pure context.</summary>
    /// <remarks>Its data is <c>key || msg || proof</c>. A claim that does not hold invalidates the transaction.</remarks>
    Proof = 4,
}

/// <summary>The approval scope an EIP-8141 frame may grant, plus its atomic-batch membership.</summary>
/// <remarks>Not closed at the wire boundary: a decoded frame can carry any bit pattern, so
/// <see cref="FrameTxValidation.IsWellFormed"/> still rejects the reserved bits.</remarks>
[Flags]
public enum FrameFlags : byte
{
    /// <summary>The frame may approve nothing; an <c>APPROVE</c> from it always reverts.</summary>
    None = 0x0,

    /// <summary>The frame may nominate its target as the transaction's payer.</summary>
    ApprovePayment = 0x1,

    /// <summary>The frame may authorize the transaction on the sender's behalf.</summary>
    ApproveExecution = 0x2,

    /// <summary>The frame may grant both scopes, together or one at a time.</summary>
    ApproveExecutionAndPayment = 0x3,

    /// <summary>Ties the frame to the batch it opens or continues: any member failing unrolls them all.</summary>
    AtomicBatch = 0x4,

    /// <summary><c>PROOF_COMMIT_FLAG</c>: the canonical signature hash commits to a proof frame's proof through its
    /// keccak256 digest.</summary>
    ProofCommit = 0x8,

    /// <summary><c>PROOF_READ_FLAG</c>: a <c>VERIFY</c> frame may read a proof frame's data through
    /// <c>FRAMEDATALOAD</c> and <c>FRAMEDATACOPY</c>.</summary>
    ProofRead = 0x10,
}

/// <summary>
/// A single frame of an EIP-8141 frame transaction: <c>[mode, flags, target, limits, value, data]</c>,
/// where <c>limits = [execution, state]</c>.
/// https://eips.ethereum.org/EIPS/eip-8141
/// </summary>
/// <param name="mode">The frame's kind; it fixes both the caller the frame runs as and where
/// the frame may appear in the transaction.</param>
/// <param name="flags">The approval scope the frame may grant, plus <see cref="FrameFlags.AtomicBatch"/>.</param>
/// <param name="target">The frame's target, or <see langword="null"/> for the transaction sender.</param>
/// <param name="executionGasLimit">EIP-8141 <c>limits.execution</c>.</param>
/// <param name="stateGasLimit">EIP-8141 <c>limits.state</c>.</param>
/// <param name="value">Wei moved from the frame's caller to its target.</param>
/// <param name="data">The frame's calldata.</param>
public class TxFrame(FrameMode mode, FrameFlags flags, Address? target, ulong executionGasLimit, ulong stateGasLimit, UInt256 value, ReadOnlyMemory<byte> data)
{
    /// <summary>The bits of <see cref="Flags"/> that carry the approval scope.</summary>
    public const FrameFlags ApproveScopeMask = FrameFlags.ApproveExecutionAndPayment;

    /// <summary>The flags a <see cref="FrameMode.Proof"/> frame may carry.</summary>
    public const FrameFlags ProofFlagsMask = FrameFlags.ProofCommit | FrameFlags.ProofRead;

    /// <summary>The length of a proof frame's claim, <c>key || msg</c>, at the head of its data.</summary>
    public const int ClaimLength = 64;

    /// <summary>Constructs a frame whose entire budget is execution gas, with <c>limits.state == 0</c>.</summary>
    public TxFrame(FrameMode mode, FrameFlags flags, Address? target, ulong gasLimit, UInt256 value, ReadOnlyMemory<byte> data)
        : this(mode, flags, target, gasLimit, 0, value, data)
    {
    }

    /// <summary>The frame's kind.</summary>
    public FrameMode Mode { get; } = mode;

    /// <summary>The frame's approval scope and batch membership; read through <see cref="AllowedApproveScope"/>
    /// and <see cref="IsAtomicBatch"/> rather than directly.</summary>
    public FrameFlags Flags { get; } = flags;

    /// <summary>Null resolves to the transaction sender during execution.</summary>
    public Address? Target { get; } = target;

    /// <summary>EIP-8141 <c>limits.execution</c>: the frame's execution-gas budget.</summary>
    public ulong ExecutionGasLimit { get; } = executionGasLimit;

    /// <summary>EIP-8141 <c>limits.state</c>: the frame's state-gas budget (EIP-8037).</summary>
    public ulong StateGasLimit { get; } = stateGasLimit;

    /// <summary>The combined gas the frame reserves against the payer, <c>limits.execution + limits.state</c>.</summary>
    public ulong GasLimit => ExecutionGasLimit + StateGasLimit;

    /// <summary>Wei the frame moves from its caller to <see cref="Target"/>.</summary>
    public UInt256 Value { get; } = value;

    /// <summary>The frame's calldata.</summary>
    public ReadOnlyMemory<byte> Data { get; } = data;

    /// <summary>The widest scope an <c>APPROVE</c> from this frame may request.</summary>
    public FrameFlags AllowedApproveScope => Flags & ApproveScopeMask;

    /// <summary>Whether the frame belongs to an atomic batch, whose members stand or fall together.</summary>
    public bool IsAtomicBatch => (Flags & FrameFlags.AtomicBatch) != 0;

    /// <summary>Whether the frame is a <see cref="FrameMode.Proof"/> frame.</summary>
    public bool IsProof => Mode == FrameMode.Proof;

    /// <summary>A proof frame's <c>key</c>, the first 32 bytes of <see cref="Data"/>, or fewer in a malformed frame.</summary>
    public ReadOnlySpan<byte> GetProofKey() => Data.Span[..Math.Min(Data.Length, 32)];

    /// <summary>A proof frame's encoded <c>msg</c>, bytes 32 to 64 of <see cref="Data"/> (fewer in a malformed frame); zero
    /// stands for the canonical signature hash.</summary>
    public ReadOnlySpan<byte> GetProofMsg() => Data.Span[Math.Min(Data.Length, 32)..Math.Min(Data.Length, ClaimLength)];

    /// <summary>A proof frame's <c>proof</c>: <see cref="Data"/> past the claim; empty while <see cref="IsProofStripped"/>.</summary>
    public ReadOnlyMemory<byte> Proof => Data[Math.Min(Data.Length, ClaimLength)..];

    private int _strippedProofLength = -1;
    private ValueHash256? _strippedProofDigest;

    /// <summary>Whether the frame carries only its claim, its proof stripped to travel in the block's <c>dependency_proof</c>.</summary>
    /// <remarks><see cref="Data"/> then holds the claim alone; whatever reads the length reads <see cref="ProofLength"/> or
    /// <see cref="DataLength"/>.</remarks>
    public bool IsProofStripped => _strippedProofLength >= 0;

    /// <summary>The length of <see cref="Proof"/>, also once it is stripped.</summary>
    public int ProofLength => IsProofStripped ? _strippedProofLength : Proof.Length;

    /// <summary>The length of the frame's <c>data</c>, also once its proof is stripped.</summary>
    public int DataLength => IsProofStripped ? Data.Length + _strippedProofLength : Data.Length;

    /// <summary>The keccak256 digest a stripped committed proof must hash to; <see langword="null"/> otherwise.</summary>
    public ValueHash256? StrippedProofDigest => _strippedProofDigest;

    /// <summary>A frame that carries only <paramref name="claim"/>, its proof of <paramref name="proofLength"/> bytes stripped.</summary>
    /// <param name="proofDigest">The digest of the stripped proof, for a frame with <see cref="FrameFlags.ProofCommit"/>.</param>
    public static TxFrame CreateStripped(FrameMode mode, FrameFlags flags, Address? target, ulong executionGasLimit, ulong stateGasLimit,
        UInt256 value, ReadOnlyMemory<byte> claim, int proofLength, ValueHash256? proofDigest = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(proofLength);
        return new(mode, flags, target, executionGasLimit, stateGasLimit, value, claim)
        {
            _strippedProofLength = proofLength,
            _strippedProofDigest = proofDigest,
        };
    }

    /// <summary>Whether a block carries this frame's proof apart from the transaction: a proof frame without
    /// <see cref="FrameFlags.ProofRead"/>, whose proof no frame of the transaction can read.</summary>
    public bool IsProofSegregated => IsProof && (Flags & FrameFlags.ProofRead) == 0;

    /// <summary>This proof frame with its proof stripped, keeping what the stripped form commits to.</summary>
    public TxFrame Strip()
    {
        if (!IsProof) throw new InvalidOperationException("Only a proof frame has a proof to strip.");
        if (IsProofStripped) return this;

        ReadOnlyMemory<byte> proof = Proof;
        return CreateStripped(Mode, Flags, Target, ExecutionGasLimit, StateGasLimit, Value, Data[..(Data.Length - proof.Length)], proof.Length,
            (Flags & FrameFlags.ProofCommit) != 0 ? ValueKeccak.Compute(proof.Span) : (ValueHash256?)null);
    }

    /// <summary>This stripped frame with <paramref name="proof"/> re-joined to its claim.</summary>
    /// <returns><see langword="null"/> when <paramref name="proof"/> does not have the stripped length or, for a committed
    /// proof, does not hash to the stripped digest.</returns>
    public TxFrame? WithProof(ReadOnlySpan<byte> proof)
    {
        if (!IsProofStripped) throw new InvalidOperationException("The frame's proof is not stripped.");
        if (proof.Length != _strippedProofLength) return null;
        if (_strippedProofDigest is { } digest && ValueKeccak.Compute(proof) != digest) return null;

        byte[] data = GC.AllocateUninitializedArray<byte>(Data.Length + proof.Length);
        Data.Span.CopyTo(data);
        proof.CopyTo(data.AsSpan(Data.Length));
        return new TxFrame(Mode, Flags, Target, ExecutionGasLimit, StateGasLimit, Value, data);
    }

    /// <summary>A copy of this frame with the given gas limits, its proof stripped as this one's is.</summary>
    public TxFrame WithGasLimits(ulong executionGasLimit, ulong stateGasLimit) =>
        new(Mode, Flags, Target, executionGasLimit, stateGasLimit, Value, Data)
        {
            _strippedProofLength = _strippedProofLength,
            _strippedProofDigest = _strippedProofDigest,
        };

    /// <summary>Whether a proof frame's <c>msg</c> is zero, so its claim is over the canonical signature hash.</summary>
    public bool ProvesSigHash => GetProofMsg().IndexOfAnyExcept((byte)0) < 0;

    private Secp256k1Recovery? _secp256k1Recovery;

    /// <summary>Records the signer a <c>SECP256K1_VERIFIER</c> proof recovers to over <paramref name="message"/>, so block
    /// processing can recover signers off the execution thread.</summary>
    /// <remarks>For a proof already checked to be a canonical 65-byte signature. Keying on the message alone is sound
    /// because <see cref="Data"/> is immutable.</remarks>
    public void SetSecp256k1Recovery(in ValueHash256 message, Address signer) => _secp256k1Recovery = new(message, signer);

    /// <summary>The signer recorded by <see cref="SetSecp256k1Recovery"/>, if it was recovered over <paramref name="message"/>.</summary>
    public bool TryGetSecp256k1Recovery(in ValueHash256 message, [NotNullWhen(true)] out Address? signer)
    {
        Secp256k1Recovery? recovery = _secp256k1Recovery;
        signer = recovery is not null && recovery.Message == message ? recovery.Signer : null;
        return signer is not null;
    }

    /// <summary>Whether a signer was recorded for this frame over any message.</summary>
    public bool HasSecp256k1Recovery() => _secp256k1Recovery is not null;

    private sealed record Secp256k1Recovery(ValueHash256 Message, Address Signer);
}
