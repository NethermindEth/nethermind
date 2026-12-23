// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Evm;
using Nethermind.State.OverridableEnv;

namespace Nethermind.JsonRpc.Modules;

internal static class BalWorkerPrecompileOverrides
{
    /// <summary>Makes the block access list workers of this scope apply the precompile overrides of its overridable env.</summary>
    /// <remarks>
    /// A worker is built once and serves the later block access list executions of its scope, while each request sets
    /// its own overrides, so the worker's direct code and precompile dispatch consult the env's current
    /// <see cref="CodeOverrideStore"/> at lookup time. Each resolution of the decorated factory captures one delegate,
    /// and each worker gets one wrapper. The wrapper reports <see cref="ICodeInfoRepository.IsCodeOverridable"/>, so it
    /// belongs only where a request can carry state overrides.
    /// </remarks>
    public static ContainerBuilder AddBalWorkerPrecompileOverrides(this ContainerBuilder builder) =>
        builder.AddDecorator<CodeInfoRepositoryFactory>(static (ctx, inner) =>
        {
            CodeOverrideStore overrides = ctx.Resolve<CodeOverrideStore>();
            return worldState => new MovedPrecompileCodeInfoRepository(inner(worldState), worldState, overrides);
        });
}
