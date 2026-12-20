// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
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
    Assert = 4,

    /// <summary>A leading frame, called by <c>ENTRY_POINT</c>, that proves a claim <c>(verifier, key, msg)</c> by
    /// calling its target, the verifier, in the pure context.</summary>
    /// <remarks>Its data is <c>k || m || key || msg || proof</c>. A claim that does not hold invalidates the transaction.</remarks>
    Proof = 3,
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

    /// <summary>EIP-8141 <c>ELIDED_FLAG</c>: marks a proof frame whose proof is elided in the signature hash preimage.
    /// Valid with no mode, so a transaction that sets it is invalid.</summary>
    ElidedProof = 0x40,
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

    /// <summary>The fewest bytes a proof frame's <c>key</c> or <c>msg</c> may have.</summary>
    public const int MinClaimFieldLength = 32;

    /// <summary>The most bytes a proof frame's <c>key</c> or <c>msg</c> may have.</summary>
    public const int MaxClaimFieldLength = 64;

    /// <summary>The bytes ahead of a claim's <c>key</c>: its length <c>k</c>, then the length <c>m</c> of its <c>msg</c>.</summary>
    public const int ClaimHeaderLength = 2;

    /// <summary>The shortest encoded claim, <c>k || m || key || msg</c>.</summary>
    public const int MinClaimLength = ClaimHeaderLength + 2 * MinClaimFieldLength;

    /// <summary>The longest encoded claim, <c>k || m || key || msg</c>.</summary>
    public const int MaxClaimLength = ClaimHeaderLength + 2 * MaxClaimFieldLength;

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

    /// <summary>Whether the frame runs in a read-only context.</summary>
    public bool IsStatic => Mode is FrameMode.Verify or FrameMode.Assert or FrameMode.Proof;

    /// <summary><c>len(rlp(frame))</c>: the length of the frame as encoded in the transaction payload.</summary>
    public int EncodedLength => RlpSequenceLength(
        RlpIntegerLength((ulong)Mode)
        + RlpIntegerLength((ulong)Flags)
        + (Target is null ? 1 : 1 + Address.Size)
        + RlpSequenceLength(RlpIntegerLength(ExecutionGasLimit) + RlpIntegerLength(StateGasLimit))
        + RlpIntegerLength(Value)
        + RlpByteStringLength(Data.Span));

    private static int RlpIntegerLength(ulong value) => value < 0x80 ? 1 : 1 + sizeof(ulong) - Bytes.LeadingZeroBytes(value);

    private static int RlpIntegerLength(in UInt256 value) => value.IsUint64 ? RlpIntegerLength(value.u0) : 1 + (value.BitLen + 7) / 8;

    private static int RlpByteStringLength(ReadOnlySpan<byte> data) =>
        data.Length == 1 && data[0] < 0x80 ? 1 : RlpPrefixLength(data.Length) + data.Length;

    private static int RlpSequenceLength(int contentLength) => RlpPrefixLength(contentLength) + contentLength;

    private static int RlpPrefixLength(int contentLength) =>
        contentLength < 56 ? 1 : 1 + sizeof(ulong) - Bytes.LeadingZeroBytes((ulong)contentLength);

    /// <summary>EIP-8141 <c>claim_length</c>: the length of the claim at the head of <paramref name="data"/>, if its <c>k</c>
    /// and <c>m</c> lie in 32 to 64 and <paramref name="data"/> holds both fields.</summary>
    /// <remarks>Leaves the zero-key rule to <see cref="FrameTxValidation.IsWellFormed"/>, which names it apart.</remarks>
    public static bool TryGetClaimLength(ReadOnlySpan<byte> data, out int length)
    {
        length = 0;
        if (data.Length < ClaimHeaderLength) return false;

        int keyLength = data[0];
        int msgLength = data[1];
        if (keyLength is < MinClaimFieldLength or > MaxClaimFieldLength || msgLength is < MinClaimFieldLength or > MaxClaimFieldLength)
        {
            return false;
        }

        length = ClaimHeaderLength + keyLength + msgLength;
        return data.Length >= length;
    }

    /// <summary>Whether a proof frame's data starts with a claim whose lengths are in range.</summary>
    public bool HasClaim => TryGetClaimLength(Data.Span, out _);

    /// <summary>The length of a proof frame's claim, <c>k || m || key || msg</c>; all of <see cref="Data"/> in a malformed frame.</summary>
    public int ClaimLength => TryGetClaimLength(Data.Span, out int length) ? length : Data.Length;

    /// <summary>A proof frame's encoded claim, <c>k || m || key || msg</c>, as the canonical signature hash commits to it.</summary>
    public ReadOnlySpan<byte> GetClaim() => Data.Span[..ClaimLength];

    /// <summary>A proof frame's <c>key</c>; empty in a malformed frame.</summary>
    public ReadOnlySpan<byte> GetProofKey() =>
        TryGetClaimLength(Data.Span, out _) ? Data.Span.Slice(ClaimHeaderLength, Data.Span[0]) : default;

    /// <summary>A proof frame's encoded <c>msg</c>; empty in a malformed frame. A <c>msg</c> of exactly 32 or 40 zero bytes
    /// stands for the signature hash of that length.</summary>
    public ReadOnlySpan<byte> GetProofMsg() =>
        TryGetClaimLength(Data.Span, out int length) ? Data.Span[(ClaimHeaderLength + Data.Span[0])..length] : default;

    /// <summary>A proof frame's <c>proof</c>: <see cref="Data"/> past the claim.</summary>
    public ReadOnlyMemory<byte> Proof => Data[ClaimLength..];

    private Hash256? _proofDigest;

    /// <summary>The Keccak-256 hash of <see cref="Proof"/>, which the transaction hash commits to and verdict caches key on.</summary>
    /// <remarks>Computed on first read and kept, which is sound as <see cref="Data"/> is immutable. Held by reference, so a
    /// racing first read only stores the same value again and no reader sees a torn one.</remarks>
    public Hash256 ProofDigest => _proofDigest ??= Keccak.Compute(Proof.Span);

    /// <summary>Whether a proof frame's <c>msg</c> is exactly 32 or 40 zero bytes, so its claim is over the signature hash of
    /// that length.</summary>
    public bool ProvesSigHash => IsSigHashMsg(GetProofMsg());

    /// <summary>Whether <paramref name="msg"/> is exactly 32 or 40 zero bytes, which stand for the signature hash of that length.</summary>
    public static bool IsSigHashMsg(ReadOnlySpan<byte> msg) => msg.Length is 32 or 40 && msg.IndexOfAnyExcept((byte)0) < 0;

    /// <summary>EIP-8141 <c>resolve_claim</c>: writes the well-formed <paramref name="claim"/> to <paramref name="destination"/>,
    /// the signature hash in place of a <c>msg</c> that stands for it.</summary>
    /// <param name="claim">Exactly one well-formed claim, <c>k || m || key || msg</c>.</param>
    /// <param name="sigHash">The signature hash of the <c>msg</c>'s length; read only when <see cref="IsSigHashMsg"/>.</param>
    /// <param name="destination">At least <c>claim.Length</c> bytes.</param>
    public static void ResolveClaim(ReadOnlySpan<byte> claim, ReadOnlySpan<byte> sigHash, Span<byte> destination)
    {
        int msgStart = claim.Length - claim[1];
        ReadOnlySpan<byte> msg = claim[msgStart..];
        claim[..msgStart].CopyTo(destination);
        (IsSigHashMsg(msg) ? sigHash[..msg.Length] : msg).CopyTo(destination[msgStart..]);
    }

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
