// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Logging;
using Nethermind.State;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Store.Test;

public class WorldStateDecoratorTests
{
    /// <summary>
    /// A prefetch member the decorator leaves to its interface default answers for the decorator instead of the
    /// decorated state, which silently turns prefetch off for every decorated world state.
    /// </summary>
    [TestCase(nameof(IWorldState.Prefetch))]
    [TestCase("get_" + nameof(IWorldState.SupportsPrefetch))]
    [TestCase(nameof(IWorldState.HintBal))]
    public void Decorator_forwards_prefetch_members(string member)
    {
        InterfaceMapping map = typeof(WorldStateDecorator).GetInterfaceMap(typeof(IWorldState));
        MethodInfo[] targets = map.TargetMethods.Where(method => method.Name == member).ToArray();

        Assert.That(targets, Is.Not.Empty);
        Assert.That(targets.Select(method => method.DeclaringType), Is.All.EqualTo(typeof(WorldStateDecorator)));
    }

    [Test]
    public void Decorator_reports_the_prefetch_support_of_the_decorated_state([Values] bool supported)
    {
        IWorldState inner = Substitute.For<IWorldState>();
        inner.SupportsPrefetch.Returns(supported);

        Assert.That(new Forwarding(inner).SupportsPrefetch, Is.EqualTo(supported));
    }

    [Test]
    public void Pending_storage_follows_the_decorated_state_unless_the_BAL_supplies_storage()
    {
        IWorldState inner = Substitute.For<IWorldState>();
        inner.MayHavePendingStorage(TestItem.AddressA).Returns(true);
        inner.MayHavePendingStorage(TestItem.AddressB).Returns(false);
        IWorldState forwarding = new Forwarding(inner);
        IWorldState bal = new BlockAccessListBasedWorldState(inner, LimboLogs.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(forwarding.MayHavePendingStorage(TestItem.AddressA), Is.True);
            Assert.That(forwarding.MayHavePendingStorage(TestItem.AddressB), Is.False);
            Assert.That(bal.MayHavePendingStorage(TestItem.AddressB), Is.True);
        }
    }

    [Test]
    public void HintBalWrites_unwraps_decorators_and_skips_other_implementations([Values] bool backedByWorldState)
    {
        Task expected = new(() => { });
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList.TestObject;
        IWorldStateScopeProvider.IScope scope = Substitute.For<IWorldStateScopeProvider.IScope>();
        scope.HintBal(bal, WritesOnlyBalReaderSink.Instance).Returns(expected);

        IDisposable? closer = null;
        IWorldState leaf = backedByWorldState ? CreateScopedWorldState(scope, out closer) : Substitute.For<IWorldState>();
        using (closer)
        {
            IWorldState decorated = new Forwarding(new Forwarding(leaf));
            Task? actual = WorldState.HintBalWrites(decorated, bal);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual, Is.SameAs(backedByWorldState ? expected : null));
                if (!backedByWorldState) leaf.DidNotReceive().HintBal(Arg.Any<ReadOnlyBlockAccessList>());
            }
        }
    }

    private static WorldState CreateScopedWorldState(IWorldStateScopeProvider.IScope scope, out IDisposable closer)
    {
        IWorldStateScopeProvider provider = Substitute.For<IWorldStateScopeProvider>();
        provider.TryBeginScope(Arg.Any<BlockHeader?>(), Arg.Any<LocalMetrics>(), out Arg.Any<IWorldStateScopeProvider.IScope?>())
            .Returns(call =>
            {
                call[2] = scope;
                return true;
            });
        WorldState state = new(provider, LimboLogs.Instance);
        closer = state.BeginScope(IWorldState.PreGenesis);
        return state;
    }

    private sealed class Forwarding(IWorldState state) : WorldStateDecorator(state);
}
