// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Specs.Forks;

namespace Nethermind.Specs.ChainSpecStyle.Json;

/// <summary>
/// Represents the config object in a Geth-style genesis.json file as defined in EIP-7949.
/// </summary>
/// <remarks>
/// The <c>&lt;Fork&gt;Block</c> and <c>&lt;Fork&gt;Time</c> properties below are facades over two
/// internal dictionaries keyed by canonical fork-class name (PascalCase, case-insensitive). The
/// same dictionaries are exposed via <see cref="IHasNamedForks"/> so
/// <see cref="HardforkLabels.ExpandAll"/> can fan timestamps and blocks into the per-EIP
/// transition fields on <c>ChainParameters</c>. By convention the property is named
/// <c>&lt;ForkClass&gt;Block</c> or <c>&lt;ForkClass&gt;Time</c> and the helper strips that suffix
/// from <see cref="CallerMemberNameAttribute"/> to derive the dict key — properties whose
/// Geth-wire name doesn't match the Nethermind fork-class name (Petersburg / Constantinople-fix,
/// merge-netsplit / Paris, Dao-fork / Dao, Bpo / BPO casing) pass an explicit override.
/// Per-EIP overrides (<c>Eip150Block</c>, <c>Eip155Block</c>, <c>Eip158Block</c>) are NOT routed —
/// they're EIP-level fallbacks consumed inline by <c>GethGenesisLoader</c>.
/// </remarks>
public class GethGenesisConfigJson : IHasNamedForks
{
    private readonly Dictionary<string, ulong> _blocks = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Dictionary<string, ulong> _timestamps = [with(StringComparer.OrdinalIgnoreCase)];
    private ulong? _bogotaTime;

    public ulong ChainId { get; set; }

    public ulong? HomesteadBlock { get => GetBlock(); set => SetBlock(value); }
    public ulong? DaoForkBlock { get => GetBlock(nameof(Dao)); set => SetBlock(value, nameof(Dao)); }

    // EIP-level overrides — not fork labels, kept as plain typed properties.
    public ulong? Eip150Block { get; set; }
    public ulong? Eip155Block { get; set; }
    public ulong? Eip158Block { get; set; }

    public ulong? TangerineWhistleBlock { get => GetBlock(); set => SetBlock(value); }
    public ulong? SpuriousDragonBlock { get => GetBlock(); set => SetBlock(value); }
    public ulong? ByzantiumBlock { get => GetBlock(); set => SetBlock(value); }
    public ulong? ConstantinopleBlock { get => GetBlock(); set => SetBlock(value); }
    public ulong? PetersburgBlock { get => GetBlock(nameof(ConstantinopleFix)); set => SetBlock(value, nameof(ConstantinopleFix)); }
    public ulong? IstanbulBlock { get => GetBlock(); set => SetBlock(value); }
    public ulong? MuirGlacierBlock { get => GetBlock(); set => SetBlock(value); }
    public ulong? BerlinBlock { get => GetBlock(); set => SetBlock(value); }
    public ulong? LondonBlock { get => GetBlock(); set => SetBlock(value); }
    public ulong? ArrowGlacierBlock { get => GetBlock(); set => SetBlock(value); }
    public ulong? GrayGlacierBlock { get => GetBlock(); set => SetBlock(value); }
    public ulong? MergeNetsplitBlock { get => GetBlock(nameof(Paris)); set => SetBlock(value, nameof(Paris)); }

    public ulong? ShanghaiTime { get => GetTime(); set => SetTime(value); }
    public ulong? CancunTime { get => GetTime(); set => SetTime(value); }
    public ulong? PragueTime { get => GetTime(); set => SetTime(value); }
    public ulong? OsakaTime { get => GetTime(); set => SetTime(value); }
    // OIC dict matches "Bpo1" (from CallerMemberName-strip) against the BPO1 fork class.
    public ulong? Bpo1Time { get => GetTime(); set => SetTime(value); }
    public ulong? Bpo2Time { get => GetTime(); set => SetTime(value); }
    public ulong? AmsterdamTime { get => GetTime(); set => SetTime(value); }
    /// <summary>Activation time for the Bogota devnet fork, in Unix timestamp seconds; <c>null</c> leaves it unscheduled.</summary>
    /// <remarks>
    /// The bogota-devnet-2 and bogota-devnet-3 genesis files label their fork Bogota, meaning
    /// <see cref="BogotaDevnet2"/>, so the label routes there rather than to the <see cref="Bogota"/>
    /// fork class. A fork label schedules only the EIPs its own class adds, so the label also schedules
    /// <see cref="Eip8141Prototype"/> and <see cref="FramesDevnet1"/>, the ancestors of
    /// <see cref="BogotaDevnet2"/> above Amsterdam. A genesis wanting EIP-7805 inclusion lists
    /// schedules them through the chainspec's <c>eip7805TransitionTimestamp</c>.
    /// A genesis that also sets <c>eip8141PrototypeTime</c> or <c>bogotaDevnet2Time</c> must give it the same
    /// value, or the result would depend on the order of the JSON properties.
    /// </remarks>
    public ulong? BogotaTime
    {
        get => _bogotaTime;
        set
        {
            // A target timestamp that differs from the previous bogotaTime was set by its own label.
            if (value is not null)
            {
                foreach ((string forkName, string label) in BogotaTimeTargetLabels)
                {
                    if (_timestamps.TryGetValue(forkName, out ulong time) && time != value && time != _bogotaTime)
                    {
                        ThrowConflictingBogotaTime(value.Value, label, time);
                    }
                }
            }

            _bogotaTime = value;
            SetTime(value, nameof(Eip8141Prototype));
            SetTime(value, nameof(FramesDevnet1));
            SetTime(value, nameof(BogotaDevnet2));
        }
    }
    public ulong? Bpo3Time { get => GetTime(); set => SetTime(value); }
    public ulong? Bpo4Time { get => GetTime(); set => SetTime(value); }
    public ulong? Bpo5Time { get => GetTime(); set => SetTime(value); }
    /// <summary>Activation time for EIP-8141 frame transactions, in Unix timestamp seconds; <c>null</c> leaves them unscheduled.</summary>
    public ulong? Eip8141PrototypeTime
    {
        get => GetTime();
        set
        {
            RejectConflictWithBogotaTime(value, "eip8141PrototypeTime");
            SetTime(value);
        }
    }
    /// <summary>Activation time for EIP-8250 keyed nonces, in Unix timestamp seconds; <c>null</c> leaves them unscheduled.</summary>
    public ulong? Eip8250PrototypeTime { get => GetTime(); set => SetTime(value); }
    /// <summary>Activation time for EIP-8272 recent roots, in Unix timestamp seconds; <c>null</c> leaves them unscheduled.</summary>
    public ulong? Eip8272PrototypeTime { get => GetTime(); set => SetTime(value); }
    /// <summary>Activation time for EIP-7906 transaction outcome assertions, in Unix timestamp seconds; <c>null</c> leaves them unscheduled.</summary>
    public ulong? Eip7906PrototypeTime { get => GetTime(); set => SetTime(value); }
    /// <summary>Activation time for EIP-4758 SENDALL, in Unix timestamp seconds; <c>null</c> leaves it unscheduled.</summary>
    public ulong? Eip4758PrototypeTime { get => GetTime(); set => SetTime(value); }
    /// <summary>Activation time for the bogota-devnet-2 EIP set, in Unix timestamp seconds; <c>null</c> leaves it unscheduled.</summary>
    public ulong? BogotaDevnet2Time
    {
        get => GetTime();
        set
        {
            RejectConflictWithBogotaTime(value, "bogotaDevnet2Time");
            SetTime(value);
        }
    }

    public UInt256? TerminalTotalDifficulty { get; set; }
    public bool? TerminalTotalDifficultyPassed { get; set; }
    public Address? DepositContractAddress { get; set; }

    /// <summary>The accounts the EIP-8253 transition sets to nonce 1; <c>null</c> when the chain lists none.</summary>
    public Address[]? ZeroNonceStorageAccounts { get; set; }

    /// <summary>
    /// Unix timestamp, in seconds, of the beacon chain genesis; <c>null</c> when the chain has no beacon chain.
    /// </summary>
    /// <remarks>
    /// Not part of EIP-7949; mirrors <c>params.beaconChainGenesisTimestamp</c> of Parity-style chainspecs.
    /// </remarks>
    public ulong? BeaconChainGenesisTimestamp { get; set; }

    /// <summary>
    /// Nethermind's minimum history retention, in epochs; <c>null</c> uses <see cref="HistoryRetentionConstants.MinEpochsForBlockRequests"/>.
    /// </summary>
    public ulong? MinHistoryRetentionEpochs { get; set; }

    public Dictionary<string, GethBlobScheduleEntry>? BlobSchedule { get; set; }

    IReadOnlyDictionary<string, ulong>? IHasNamedForks.NamedForkBlocks => _blocks;
    IReadOnlyDictionary<string, ulong>? IHasNamedForks.NamedForkTimestamps => _timestamps;

    private ulong? GetBlock([CallerMemberName] string propertyOrForkName = "")
        => _blocks.TryGetValue(StripSuffix(propertyOrForkName, "Block"), out ulong v) ? v : null;

    private void SetBlock(ulong? value, [CallerMemberName] string propertyOrForkName = "")
    {
        string forkName = StripSuffix(propertyOrForkName, "Block");
        if (value is null) _blocks.Remove(forkName);
        else _blocks[forkName] = value.Value;
    }

    private ulong? GetTime([CallerMemberName] string propertyOrForkName = "")
        => _timestamps.TryGetValue(StripSuffix(propertyOrForkName, "Time"), out ulong v) ? v : null;

    private void SetTime(ulong? value, [CallerMemberName] string propertyOrForkName = "")
    {
        string forkName = StripSuffix(propertyOrForkName, "Time");
        if (value is null) _timestamps.Remove(forkName);
        else _timestamps[forkName] = value.Value;
    }

    /// <summary>The forks <see cref="BogotaTime"/> schedules that a genesis can also set by their own label.</summary>
    private static readonly (string ForkName, string Label)[] BogotaTimeTargetLabels =
    [
        (nameof(Eip8141Prototype), "eip8141PrototypeTime"),
        (nameof(BogotaDevnet2), "bogotaDevnet2Time"),
    ];

    private void RejectConflictWithBogotaTime(ulong? value, string label)
    {
        if (value is not null && _bogotaTime is not null && value != _bogotaTime)
        {
            ThrowConflictingBogotaTime(_bogotaTime.Value, label, value.Value);
        }
    }

    private static void ThrowConflictingBogotaTime(ulong bogotaTime, string label, ulong time) =>
        throw new InvalidDataException($"Conflicting fork timestamps: bogotaTime is {bogotaTime}, but {label} is {time}");

    private static string StripSuffix(string s, string suffix) =>
        s.EndsWith(suffix, StringComparison.Ordinal) ? s[..^suffix.Length] : s;
}
