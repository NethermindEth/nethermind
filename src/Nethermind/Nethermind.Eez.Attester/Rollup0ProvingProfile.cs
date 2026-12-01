// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net.Http;
using Nethermind.Eez.Execution;

namespace Nethermind.Eez.Attester;

internal sealed class Rollup0ProvingProfile : StreamingProfile
{
    internal static readonly Rollup0ProvingProfile Instance = new();

    private Rollup0ProvingProfile() { }

    internal override bool NeedsSettlementRpc(StreamingOptions options, NativeStreamingProfile? offline) =>
        options.Profile != StreamingSettlementProfile.Rollup0Conditional;

    internal override Binding Bind(in Inputs inputs, NativeStreamingProfile? offline, HttpClient? l1, HttpClient? l2)
    {
        EezChainRules rules = inputs.Pipeline.Rules;
        if (inputs.Options.SkipConsensusLayerCalls != !rules.CallsBeaconRootsContract) throw StreamingOptions.Invalid();

        StreamingBlockExecutor executor = new(inputs.Specs, rules, inputs.Logs);
        StreamingCapabilities capabilities = new(null, inputs.Options, false);
        StreamingOptions settings = inputs.Settings;
        if (settings.Profile == StreamingSettlementProfile.Rollup0Conditional)
            return new(executor, new Rollup0ConditionalFinalizer(inputs.Pipeline, inputs.Signer).Finalize, null, capabilities);

        Rollup0ParentAuthorizer authorizer = new(new SettlementRpcReader(l1!, TimeSpan.FromSeconds(5)),
            new SettlementRpcReader(l2!, TimeSpan.FromSeconds(5)), settings.L1ChainId, settings.Registry!, settings.Manager!,
            inputs.Pipeline.Context, inputs.Signer.Address);
        return new(executor, new StreamingFinalizer(inputs.Pipeline, inputs.Signer, authorizer).Finalize, null, capabilities);
    }
}
