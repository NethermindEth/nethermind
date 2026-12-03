// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using Autofac;
using Nethermind.Api.Steps;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Init.Steps;
using Nethermind.Network.P2P.Subprotocols.Eth.V75;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Module;

public class Eip8288RegistrationTests
{
    /// <summary>Only a chain scheduling EIP-8288 loads its module and the step that starts leanVM's backend; any other
    /// chain is wired as before.</summary>
    [Test]
    public void Eip8288_is_wired_only_on_a_chain_scheduling_it([Values] bool scheduled)
    {
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { Eip8288TransitionTimestamp = scheduled ? 0UL : null },
            Allocations = [],
            Genesis = Build.A.Block.WithBlobGasUsed(0).TestObject
        };
        using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule(chainSpec)).Build();

        IEnumerable<StepInfo> steps = container.Resolve<IEnumerable<StepInfo>>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.IsRegistered<ILeanProofVerifier>(), Is.EqualTo(scheduled));
            Assert.That(container.IsRegistered<DependencyProofCache>(), Is.EqualTo(scheduled));
            Assert.That(container.IsRegistered<IAggregatedProofCoverage>(), Is.EqualTo(scheduled));
            Assert.That(container.IsRegistered<ProofWrapperRelay>(), Is.EqualTo(scheduled));
            Assert.That(container.ResolveOptional<IDependencyProofHandler>(), scheduled ? Is.TypeOf<AggregatedDependencyProofHandler>() : Is.Null);
            Assert.That(steps.Any(static step => step.StepType == typeof(InitializeLeanBackend)), Is.EqualTo(scheduled));
        }
    }
}
