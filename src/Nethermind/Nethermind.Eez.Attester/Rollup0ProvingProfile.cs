// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Grpc.Core;
using Nethermind.Eez.Execution;

namespace Nethermind.Eez.Attester;

internal sealed class Rollup0ProvingProfile : StreamingProfile
{
    internal static readonly Rollup0ProvingProfile Instance = new();

    private Rollup0ProvingProfile() { }

    internal override StreamingProtocolRules Protocol { get; } = new(HasNativeHistory: false, RetainsProvedWindow: true,
        ChargesWireFrames: false, ReturnsBoundControlErrors: false, AllowsEarlyData: true, ZeroRollup: StatusCode.Unimplemented,
        UnboundControl: StatusCode.InvalidArgument, InvalidRange: StatusCode.InvalidArgument, InvalidAncestor: StatusCode.InvalidArgument,
        RetiredAttachment: StatusCode.Aborted, MessageSize: StatusCode.ResourceExhausted,
        ValidateSettlement: Rollup0ConditionalFinalizer.ValidateSupportedSettlement);

    internal override int MaxSessions => 64;

    internal override int MaxStreams => 128;

    internal override bool RequiresTlsOffLoopback => false;

    internal override Binding Bind(in Inputs inputs)
    {
        EezChainRules rules = inputs.Pipeline.Rules;
        if (rules.Fork is null && inputs.Options.SkipConsensusLayerCalls != !rules.CallsBeaconRootsContract)
            throw new FormatException("consensus layer call mode differs from the chain rules");
        return new(new StreamingBlockExecutor(inputs.Specs, rules, inputs.Logs),
            new Rollup0ConditionalFinalizer(inputs.Pipeline, inputs.Signer).Finalize, new StreamingCapabilities(null, inputs.Options));
    }
}
