// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net.Http;
using Google.Protobuf;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;

namespace Nethermind.Eez.Attester;

internal sealed class RollupXProvingProfile : StreamingProfile
{
    internal static readonly RollupXProvingProfile Instance = new();

    private RollupXProvingProfile() { }

    internal override NativeStreamingProfile? ReadOfflineConfig(in Inputs inputs)
    {
        NativeSystemTxFormat format = inputs.ChainRules!.NativeFormat;
        if (format is not (NativeSystemTxFormat.ContractV4 or NativeSystemTxFormat.ContractV6 or NativeSystemTxFormat.ContractV7))
            return null;

        NativeGenesisSnapshot genesis = NativeGenesisSnapshot.Load(
            StreamingOptions.ReadFile(inputs.Options.ChainConfigPath, 8 * 1024 * 1024), format);
        NativeL1Rules l1Rules = NativeL1Rules.Load(inputs.Settings.L1ChainConfigPath!);
        NativeStreamingProfile offline = new(genesis, l1Rules);
        if (genesis.Specs.ChainId != inputs.Specs.ChainId || l1Rules.Specs.ChainId != inputs.Settings.L1ChainId ||
            inputs.Settings.L2GenesisHash?.ValueHash256 != genesis.GenesisHash)
            throw StreamingOptions.Invalid();

        return offline;
    }

    internal override bool NeedsSettlementRpc(StreamingOptions options, NativeStreamingProfile? offline) => offline is null;

    internal override Binding Bind(in Inputs inputs, NativeStreamingProfile? offline, HttpClient? l1, HttpClient? l2)
    {
        EezChainRules rules = inputs.ChainRules!;
        StreamingOptions settings = inputs.Settings;
        if (offline is not null)
        {
            NativeOfflineFinalizer finalizer = new(offline, inputs.Pipeline.Context, settings.Registry!, settings.Manager!, inputs.Signer, inputs.Logs);
            NativeOfflineProfile.Inputs network = offline.Offline;
            RollupXValidationIdentity.Inputs identity = new(inputs.Pipeline.Context.RollupId, inputs.Specs.ChainId,
                rules.SystemAddress, rules.Eezl2Address, new Hash256(offline.Genesis.SourceDigest),
                new Hash256(NativeOfflineProfile.Compute(in network, offline.L1.RuleTimes)), settings.Registry!, settings.Manager!,
                network.ValidationVersion == 7 ? RollupXValidationIdentity.CurrentRuntimeVersion : network.ValidationVersion);
            NativeProver prover = new(ByteString.CopyFrom(RollupXValidationIdentity.Compute(in identity).Bytes));
            return new(new StreamingBlockExecutor(offline, inputs.Logs), finalizer.Finalize, prover,
                new StreamingCapabilities(prover.Identity, inputs.Options, rules.NativeFormat == NativeSystemTxFormat.ContractV7));
        }

        ISpecProvider l1Specs = ChainConfigLoader.LoadL1(settings.L1ChainConfigPath!);
        if (l1Specs.ChainId != settings.L1ChainId || rules.Schedule!.L1Reference.ChainId != settings.L1ChainId)
            throw StreamingOptions.Invalid();

        RollupXParentAuthorizer authorizer = new(new SettlementRpcReader(l1!, TimeSpan.FromSeconds(5)),
            new SettlementRpcReader(l2!, TimeSpan.FromSeconds(5)), settings.Registry!, settings.Manager!,
            inputs.Pipeline.Context, inputs.Signer.Address, rules.Schedule, settings.L2GenesisHash!);
        RollupXStreamingFinalizer online = new(l1Specs, inputs.Specs, rules, inputs.Pipeline.Context, inputs.Signer, authorizer, inputs.Logs);
        NativeProver native = new(online, NativeProver.ValidationIdentity(inputs.Options, settings, inputs.Pipeline.Context), inputs.Options);
        return new(new StreamingBlockExecutor(inputs.Specs, rules, inputs.Logs), online.Finalize, native,
            new StreamingCapabilities(null, inputs.Options, false));
    }
}
