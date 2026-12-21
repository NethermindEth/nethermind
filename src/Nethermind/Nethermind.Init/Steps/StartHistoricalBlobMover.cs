// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api.Steps;
using Nethermind.History;
using Nethermind.Init.Steps.Migrations;

namespace Nethermind.Init.Steps;

/// <summary>Starts moving history to flat files after the database migrations, which rewrite the entries that it moves.</summary>
[RunnerStepDependencies(dependencies: [typeof(DatabaseMigrations), typeof(ReviewBlockTree)])]
public class StartHistoricalBlobMover(HistoricalBlobMover mover, IEnumerable<IDatabaseMigration> migrations) : IStep
{
    public Task Execute(CancellationToken cancellationToken)
    {
        mover.Start(Task.WhenAll(migrations.OfType<IBackgroundDatabaseMigration>().Select(static migration => migration.Completion)));
        return Task.CompletedTask;
    }
}
