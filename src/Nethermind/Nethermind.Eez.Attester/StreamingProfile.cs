// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Prove.V2;
using Nethermind.Logging;

namespace Nethermind.Eez.Attester;

internal abstract class StreamingProfile
{
    internal static StreamingProfile Select(EezChainRules rules) =>
        rules.IsRollupX ? RollupXProvingProfile.Instance : Rollup0ProvingProfile.Instance;

    internal abstract StreamingProtocolRules Protocol { get; }

    internal abstract int MaxSessions { get; }

    internal abstract int MaxStreams { get; }

    internal virtual bool RequiresTlsOffLoopback => true;

    internal virtual Task InitializeAsync() => Task.CompletedTask;

    internal abstract Binding Bind(in Inputs inputs);

    internal readonly record struct Inputs(AttesterOptions Options, ISpecProvider Specs, AttestationPipeline Pipeline,
        EezAttestationSigner Signer, ILogManager Logs, EezChainRules Rules, NativeGenesisSnapshot? Genesis = null);

    internal readonly record struct Binding(StreamingBlockExecutor Executor, Func<SessionOperation, CancellationToken, Task<Proof>> Finalize,
        StreamingCapabilities Capabilities, NativeStreamingProfile? Native = null);
}

internal sealed record StreamingProtocolRules(
    bool HasNativeHistory,
    bool RetainsProvedWindow,
    bool ChargesWireFrames,
    bool ReturnsBoundControlErrors,
    bool AllowsEarlyData,
    StatusCode ZeroRollup,
    StatusCode UnboundControl,
    StatusCode InvalidRange,
    StatusCode InvalidAncestor,
    StatusCode RetiredAttachment,
    StatusCode MessageSize,
    Action<SettlementInput?> ValidateSettlement);
