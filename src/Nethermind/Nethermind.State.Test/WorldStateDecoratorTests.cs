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
using Nethermind.Specs.Forks;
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

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void Commit_starts_write_batch_only_when_accounts_or_storage_changed(int mutationKind)
    {
        IWorldStateScopeProvider.IScope scope = Substitute.For<IWorldStateScopeProvider.IScope>();
        IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch = Substitute.For<IWorldStateScopeProvider.IWorldStateWriteBatch>();
        scope.StartWriteBatch(Arg.Any<int>()).Returns(writeBatch);
        writeBatch.CreateStorageWriteBatch(Arg.Any<Address>(), Arg.Any<int>())
            .Returns(Substitute.For<IWorldStateScopeProvider.IStorageWriteBatch>());
        scope.Get(TestItem.AddressA).Returns(new Account(nonce: 1, balance: 10));
        scope.CreateStorageTree(TestItem.AddressA).Returns(Substitute.For<IWorldStateScopeProvider.IStorageTree>());

        WorldState state = CreateScopedWorldState(scope, out IDisposable closer);
        using (closer)
        {
            if (mutationKind == 1)
            {
                state.AddToBalance(TestItem.AddressA, 5, Amsterdam.Instance);
            }
            else if (mutationKind == 2)
            {
                state.Set(new StorageCell(TestItem.AddressA, 1), 7);
            }

            state.Commit(Amsterdam.Instance);

            scope.Received(mutationKind == 0 ? 0 : 1).StartWriteBatch(Arg.Any<int>());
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
