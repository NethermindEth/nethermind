// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Api.Steps;
using Nethermind.Blockchain.Historical;
using Nethermind.Db;
using Nethermind.Init.Steps.Migrations;

namespace Nethermind.Init.Steps;

/// <summary>Starts moving history to flat files after the database migrations, which rewrite the values that it moves.</summary>
[RunnerStepDependencies(dependencies: [typeof(DatabaseMigrations), typeof(ReviewBlockTree)])]
public class StartMovingHistory(
    [KeyFilter(DbNames.Blocks)] TieredBlockDataStore blocks,
    [KeyFilter(DbNames.Receipts)] TieredBlockDataStore receipts,
    [KeyFilter(DbNames.BlockAccessLists)] TieredBlockDataStore blockAccessLists,
    IEnumerable<IDatabaseMigration> migrations) : IStep
{
    public Task Execute(CancellationToken cancellationToken)
    {
        Task migrated = Task.WhenAll(migrations.OfType<IBackgroundDatabaseMigration>().Select(static migration => migration.Completion));
        blocks.StartMoving(migrated);
        receipts.StartMoving(migrated);
        blockAccessLists.StartMoving(migrated);
        return Task.CompletedTask;
    }
}
