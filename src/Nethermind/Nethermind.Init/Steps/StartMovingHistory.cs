// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Api.Steps;
using Nethermind.Blockchain.Historical;
using Nethermind.Db;

namespace Nethermind.Init.Steps;

/// <summary>Starts moving history to flat files after the database migrations, which rewrite the values that it moves.</summary>
[RunnerStepDependencies(dependencies: [typeof(DatabaseMigrations), typeof(ReviewBlockTree)])]
public class StartMovingHistory(
    [KeyFilter(DbNames.Blocks)] TieredBlockDataStore blocks,
    [KeyFilter(DbNames.Receipts)] TieredBlockDataStore receipts,
    [KeyFilter(DbNames.BlockAccessLists)] TieredBlockDataStore blockAccessLists) : IStep
{
    public Task Execute(CancellationToken cancellationToken)
    {
        blocks.StartMoving();
        receipts.StartMoving();
        blockAccessLists.StartMoving();
        return Task.CompletedTask;
    }
}
