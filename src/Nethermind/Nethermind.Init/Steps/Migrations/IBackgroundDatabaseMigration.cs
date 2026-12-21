// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;

namespace Nethermind.Init.Steps.Migrations;

/// <summary>A migration that continues after <see cref="IDatabaseMigration.Run"/> returns.</summary>
public interface IBackgroundDatabaseMigration : IDatabaseMigration
{
    /// <summary>Completes when the migration that <see cref="IDatabaseMigration.Run"/> started ends, whether or not it succeeded.</summary>
    Task Completion { get; }
}
