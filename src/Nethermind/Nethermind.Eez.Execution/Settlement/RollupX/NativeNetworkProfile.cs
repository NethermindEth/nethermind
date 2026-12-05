// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

internal static class NativeNetworkProfile
{
    internal const ulong ValidationVersion = 7;
    private const int Words = 15;
    private static readonly ValueHash256 Domain = ValueKeccak.Compute("EEZ_ROLLUPX_NETWORK_PROFILE_V1"u8);
    private static readonly ValueHash256 KeyDomain = ValueKeccak.Compute("EEZ_ROLLUPX_VERIFICATION_KEY_V1"u8);

    internal static void Validate(in Inputs input, in UInt256 l1ChainId)
    {
        if (input.L1ChainId.IsZero || input.L1ChainId != l1ChainId || input.L2ChainId.IsZero || input.GenesisHash == default ||
            input.L1ConfigHash == default ||
            input.FeeCollector == Address.Zero || input.FeeCollector == Address.SystemUser || input.FeeCollector == EezConstants.RollupXEezl2Address)
            throw new ArgumentException("Invalid native offline network profile.");
        _ = new NativeHistorySchedule(input.GenesisTimestamp, input.BlockInterval, input.SyncInterval, input.UpdateOffset);
    }

    internal static ValueHash256 Compute(in Inputs input)
    {
        Span<byte> encoded = stackalloc byte[Words * AbiWord.Size];
        Write(encoded, in input);
        return ValueKeccak.Compute(encoded);
    }

    internal static byte[] Encode(in Inputs input)
    {
        byte[] encoded = new byte[Words * AbiWord.Size];
        Write(encoded, in input);
        return encoded;
    }

    internal static ValueHash256 VerificationKey(in ValueHash256 networkHash, Address registry, Address proofSystem, Address attester)
    {
        Span<byte> encoded = stackalloc byte[5 * AbiWord.Size];
        AbiWriter writer = new(encoded);
        writer.Write(KeyDomain);
        writer.Write(networkHash);
        writer.Write(registry);
        writer.Write(proofSystem);
        writer.Write(attester);
        return ValueKeccak.Compute(encoded);
    }

    private static void Write(Span<byte> encoded, in Inputs input)
    {
        AbiWriter writer = new(encoded);
        writer.Write(Domain);
        writer.Write(ValidationVersion);
        writer.Write(EezConstants.L1HistoryAddress);
        writer.Write((ulong)NativeHistoryCall.MaxHashes);
        writer.Write(EezConstants.L1HistoryTxGasCap);
        writer.Write(NativeProxyHistory.RuntimeHash);
        writer.Write(input.L1ChainId);
        writer.Write(input.L2ChainId);
        writer.Write(input.GenesisHash);
        writer.Write(input.GenesisTimestamp);
        writer.Write(input.BlockInterval);
        writer.Write((ulong)input.SyncInterval);
        writer.Write((ulong)input.UpdateOffset);
        writer.Write(input.L1ConfigHash);
        writer.Write(input.FeeCollector);
    }

    internal readonly record struct Inputs(UInt256 L1ChainId, UInt256 L2ChainId, ValueHash256 GenesisHash, ulong GenesisTimestamp,
        ulong BlockInterval, uint SyncInterval, uint UpdateOffset, ValueHash256 L1ConfigHash, Address FeeCollector);
}

internal sealed class NativeOfflineContext
{
    private readonly NativeNetworkProfile.Inputs _profile;
    private readonly byte[] _customData;

    internal NativeEvidenceAnchor Anchor { get; }
    internal ulong Selector => Anchor.Selector;
    internal ulong RollupId { get; }
    internal ReadOnlySpan<byte> CustomData => _customData;

    internal NativeOfflineContext(in NativeNetworkProfile.Inputs profile,
        Address registry, Address manager, ulong rollupId,
        in NativeEvidenceAnchor anchor, NativeL1Header endpoint)
    {
        _profile = profile;
        NativeNetworkProfile.Validate(in _profile, _profile.L1ChainId);
        if (registry == Address.Zero || manager == Address.Zero || rollupId == 0 ||
            anchor.Hash == default || anchor.Number == ulong.MaxValue || endpoint.Number != anchor.Number || endpoint.Hash != anchor.Hash ||
            (anchor.TargetTimestamp is { } target ? target <= endpoint.Timestamp : anchor.Number == 0))
            throw NativeL1Header.Invalid("invalid offline deployment or anchor");
        Anchor = anchor;
        RollupId = rollupId;
        _customData = new L1PostingTarget(anchor.TargetTimestamp ?? 0, new Hash256(anchor.Hash)).CustomData();
    }

    internal NativeLiveSource LiveSource()
    {
        if (Anchor.TargetTimestamp is null || _profile.L2ChainId > ulong.MaxValue)
            throw NativeL1Header.Invalid("historical context or unsupported chain ID cannot authorize native cross-chain actions");
        return new NativeLiveSource((ulong)_profile.L2ChainId, Anchor.Hash);
    }

    internal void ValidateInclusion(NativeL1Header inclusion)
    {
        if (Anchor.TargetTimestamp is { } timestamp)
        {
            if (inclusion.Number != Anchor.Number + 1 || inclusion.ParentHash != Anchor.Hash || inclusion.Timestamp != timestamp)
                throw NativeL1Header.Invalid("actual-parent inclusion mismatch");
        }
        else if (inclusion.Number <= Anchor.Number || inclusion.Number - Anchor.Number > 256)
            throw NativeL1Header.Invalid("historical inclusion anchor unavailable");
    }
}

internal static class RollupXValidationIdentity
{
    private static ReadOnlySpan<byte> Domain => "eez.validation-identity"u8;
    internal const ulong Version = 9;

    internal static Hash256 Compute(in Inputs input) => Keccak.Compute(Encode(in input));

    internal static byte[] Encode(in Inputs input)
    {
        int length = Rlp.LengthOf(Domain) + Rlp.LengthOf(Version) + Rlp.LengthOf(input.RollupId) + Rlp.LengthOf(input.ChainId)
            + Rlp.LengthOf(input.SystemAddress) + Rlp.LengthOf(input.Eezl2Address) + Rlp.LengthOf(input.ChainDocumentDigest)
            + Rlp.LengthOf(input.OfflineProfileHash) + Rlp.LengthOf(input.Registry) + Rlp.LengthOf(input.Manager);
        byte[] encoded = new byte[Rlp.LengthOfSequence(length)];
        RlpWriter writer = RlpWriter.ContentWriter(encoded);
        RlpSequence sequence = writer.StartSequence(length);
        writer.Encode(Domain);
        writer.Encode(Version);
        writer.Encode(input.RollupId);
        writer.Encode(input.ChainId);
        writer.Encode(input.SystemAddress);
        writer.Encode(input.Eezl2Address);
        writer.Encode(input.ChainDocumentDigest);
        writer.Encode(input.OfflineProfileHash);
        writer.Encode(input.Registry);
        writer.Encode(input.Manager);
        writer.EndSequence(sequence);
        return encoded;
    }

    internal readonly record struct Inputs(ulong RollupId, ulong ChainId, Address SystemAddress, Address Eezl2Address,
        Hash256 ChainDocumentDigest, Hash256 OfflineProfileHash, Address Registry, Address Manager);
}
