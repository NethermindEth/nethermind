// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System.Linq;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Store.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class WorldStateTests
{
    [Test]
    public void Commit_starts_write_batch_only_when_accounts_or_storage_changed(
        [Values] bool changeAccount,
        [Values] bool changeStorage)
    {
        IWorldStateScopeProvider.IScope scope = Substitute.For<IWorldStateScopeProvider.IScope>();
        IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch = Substitute.For<IWorldStateScopeProvider.IWorldStateWriteBatch>();
        scope.StartWriteBatch(Arg.Any<int>()).Returns(writeBatch);
        writeBatch.CreateStorageWriteBatch(Arg.Any<Address>(), Arg.Any<int>())
            .Returns(Substitute.For<IWorldStateScopeProvider.IStorageWriteBatch>());
        scope.Get(TestItem.AddressA).Returns(new Account(nonce: 1, balance: 10));
        scope.CreateStorageTree(TestItem.AddressA).Returns(Substitute.For<IWorldStateScopeProvider.IStorageTree>());

        IWorldStateScopeProvider provider = Substitute.For<IWorldStateScopeProvider>();
        provider.TryBeginScope(Arg.Any<BlockHeader?>(), Arg.Any<LocalMetrics>(), out Arg.Any<IWorldStateScopeProvider.IScope?>())
            .Returns(call =>
            {
                call[2] = scope;
                return true;
            });

        WorldState state = new(provider, LimboLogs.Instance);
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            if (changeAccount) state.AddToBalance(TestItem.AddressA, 5, Amsterdam.Instance);
            if (changeStorage) state.Set(new StorageCell(TestItem.AddressA, 1), 7);

            state.Commit(Amsterdam.Instance);

            scope.Received(changeAccount || changeStorage ? 1 : 0).StartWriteBatch(Arg.Any<int>());
        }
    }

    [Test]
    public void CopyAccounts_right_sizes_pooled_buffer_for_writes_only([Values(0, 3, 256)] int changedCount, [Values] bool writesOnly)
    {
        const int totalCount = 256;
        ReadOnlyAccountChanges[] source = new ReadOnlyAccountChanges[totalCount];
        for (int i = 0; i < totalCount; i++)
        {
            AccountChangesBuilder builder = Build.An.AccountChanges.WithAddress(Address.FromNumber((UInt256)(i + 1)));
            if (i < changedCount) builder.WithNonceChanges(new NonceChange(0, 1));
            else builder.WithStorageReads(1);
            source[i] = builder.TestObject;
        }

        using ArrayPoolList<ReadOnlyAccountChanges> copied = IBalHintOptions.CopyAccounts(source, writesOnly);

        ReadOnlyAccountChanges[] expected = writesOnly ? source.Where(static a => a.HasStateChanges).ToArray() : source;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(copied.AsSpan().ToArray(), Is.EqualTo(expected));
            if (writesOnly && changedCount == 0)
            {
                Assert.That(copied.UnsafeGetInternalArray(), Is.Empty);
            }
            else if (writesOnly && changedCount < totalCount)
            {
                Assert.That(copied.UnsafeGetInternalArray().Length, Is.LessThan(totalCount));
            }
        }
    }
}
