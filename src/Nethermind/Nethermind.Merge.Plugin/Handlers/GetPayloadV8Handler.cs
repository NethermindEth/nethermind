// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.Data;

namespace Nethermind.Merge.Plugin.Handlers;

/// <summary>Handles <c>engine_getPayloadV8</c>, which returns the EIP-8141 dependency proof with the payload.</summary>
public class GetPayloadV8Handler(
    IPayloadPreparationService payloadPreparationService,
    ISpecProvider specProvider,
    ILogManager logManager,
    IBuilderOverridePolicy builderOverridePolicy)
    : GetPayloadHandlerBase<GetPayloadV8Result>(EngineApiVersions.GetPayload.V8, payloadPreparationService, specProvider, logManager, builderOverridePolicy)
{
    // ExecutionPayloadV5 extends Amsterdam's payload, so a frame fork without Amsterdam has no payload version.
    protected override bool ValidateFork(IReleaseSpec spec) => spec.IsDependencyProofEnabled && spec.IsAmsterdamEnabled;

    protected override GetPayloadV8Result GetPayloadResultFromBlock(IBlockProductionContext context) => new GetPayloadV8DirectResponse(context.CurrentBestBlock!, context.BlockFees, new BlobsBundleV2(context.CurrentBestBlock!), context.CurrentBestBlock!.ExecutionRequests!, ShouldOverrideBuilder(context.CurrentBestBlock!));
}
