// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Prove.V2;
using Nethermind.Logging;

namespace Nethermind.Eez.Attester;

internal abstract class StreamingProfile
{
    internal static StreamingProfile Select(StreamingSettlementProfile profile, EezChainRules? chainRules) =>
        (profile, chainRules?.IsRollupX == true) switch
        {
            (StreamingSettlementProfile.RollupXNative, true) => RollupXProvingProfile.Instance,
            (StreamingSettlementProfile.Rollup0Calldata or StreamingSettlementProfile.Rollup0Conditional, false) => Rollup0ProvingProfile.Instance,
            _ => throw StreamingOptions.Invalid(),
        };

    internal virtual NativeStreamingProfile? ReadOfflineConfig(in Inputs inputs) => null;

    internal abstract bool NeedsSettlementRpc(StreamingOptions options, NativeStreamingProfile? offline);

    internal abstract Binding Bind(in Inputs inputs, NativeStreamingProfile? offline, HttpClient? l1, HttpClient? l2);

    internal readonly record struct Inputs(AttesterOptions Options, StreamingOptions Settings, ISpecProvider Specs,
        AttestationPipeline Pipeline, EezAttestationSigner Signer, ILogManager Logs, EezChainRules? ChainRules);

    internal readonly record struct Binding(StreamingBlockExecutor Executor, Func<SessionOperation, CancellationToken, Task<Proof>> Finalize,
        NativeProver? Prover, StreamingCapabilities Capabilities);
}
