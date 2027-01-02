// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Facade.Proxy.Models.Simulate;

namespace Nethermind.Facade.Simulate;

/// <param name="maxReturnDataSize">The most bytes of return and revert data that the calls of one simulation may keep.</param>
public class SimulateBlockMutatorTracerFactory(long maxReturnDataSize) : ISimulateBlockTracerFactory<SimulateCallResult>
{
    public SimulateBlockMutatorTracerFactory() : this(long.MaxValue) { }

    public IBlockTracer<SimulateCallResult> CreateSimulateBlockTracer(bool isTracingLogs, IWorldState worldState, ISpecProvider spec, BlockHeader block) =>
        new SimulateBlockTracer(isTracingLogs, spec, maxReturnDataSize);
}
