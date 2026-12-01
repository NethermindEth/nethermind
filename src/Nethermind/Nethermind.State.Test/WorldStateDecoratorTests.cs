// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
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
    public void Decorator_forwards_hint_bal_writes_only([Values] bool writesOnly)
    {
        IWorldState inner = Substitute.For<IWorldState>();
        Task expected = new(() => { });
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList.TestObject;
        inner.HintBal(bal, writesOnly).Returns(expected);

        Task actual = new Forwarding(inner).HintBal(bal, writesOnly);

        Assert.That(actual, Is.SameAs(expected));
        inner.Received(1).HintBal(bal, writesOnly);
    }

    private sealed class Forwarding(IWorldState state) : WorldStateDecorator(state);
}
