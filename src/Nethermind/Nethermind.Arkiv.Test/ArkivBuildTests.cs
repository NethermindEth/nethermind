// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Native;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// A build as the producer opens it, over a locked session of the store (<see cref="ArkivChain.OpenBuildSession"/>), on
/// Rabdi's blocks: one overtaken by an adoption is over, and reports so locally; one kept without being imported reports
/// the accounts its block wrote.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivBuildTests
{
    private string _directory = null!;
    private Dictionary<Hash256, Block> _tree = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-build-tests-" + Guid.NewGuid().ToString("N"));
        _tree = [];
        foreach (Block block in RabdiFixture.Blocks) _tree[block.Hash!] = block;
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private ArkivChain Open() => RabdiFixture.OpenChain(_directory, new MemDb(), RabdiFixture.BlockTreeOver(_tree));

    private static Block B(int number) => RabdiFixture.Blocks[number - 1];

    /// <summary>
    /// Once a block is adopted over the build's parent, the build fails on its next apply and on finishing as a build
    /// that is over (<see cref="ArkivStatus.Internal"/>, not a refused candidate), answered by the plugin without reaching
    /// the store; disposing it, twice, is safe, and a build over the new head seals the next block's root.
    /// </summary>
    [Test]
    public void A_build_overtaken_by_an_adoption_is_over_and_the_next_build_runs()
    {
        using ArkivChain chain = Open();
        for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        ArkivBuild build = new(chain.OpenBuildSession(B(21).Header));
        Assert.That(build.Apply(B(21).Transactions[0]).Refused, Is.Null, "the build takes the purge");

        chain.Execute(B(21), commit: true);

        ArkivNativeException stale = Assert.Throws<ArkivNativeException>(() => build.Apply(B(21).Transactions[0]))!;
        ArkivNativeException finished = Assert.Throws<ArkivNativeException>(() => build.Finish())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stale.Status, Is.EqualTo(ArkivStatus.Internal));
            Assert.That(stale.NativeMessage, Does.Contain("is over: its parent is no longer the store head"));
            Assert.That(finished.Status, Is.EqualTo(ArkivStatus.Internal));
            Assert.That(build.Dispose, Throws.Nothing);
            Assert.That(build.Dispose, Throws.Nothing);
        }

        using ArkivBuild next = new(chain.OpenBuildSession(B(22).Header));
        foreach (Transaction tx in B(22).Transactions) Assert.That(next.Apply(tx).Refused, Is.Null);
        Assert.That(next.Finish().StateRoot, Is.EqualTo(B(22).StateRoot));
    }

    /// <summary>
    /// A build overtaken by an adoption refuses a request for its accounts as it refuses an apply: as a build that is
    /// over (<see cref="ArkivStatus.Internal"/>), answered by the plugin without reaching the store.
    /// </summary>
    [Test]
    public void A_build_overtaken_by_an_adoption_refuses_to_report_its_accounts()
    {
        using ArkivChain chain = Open();
        using ArkivBuild build = new(chain.OpenBuildSession(B(1).Header));

        chain.Execute(B(1), commit: true);

        ArkivNativeException over = Assert.Throws<ArkivNativeException>(build.ReportAccounts)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(over.Status, Is.EqualTo(ArkivStatus.Internal));
            Assert.That(over.NativeMessage, Does.Contain("is over: its parent is no longer the store head"));
        }
    }

    /// <summary>
    /// A build asked for its accounts (a block kept without being imported) reports exactly the accounts, balances and
    /// nonces the block's import reports; a build not asked, the producer's ordinary one, reports none.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void A_build_reports_the_accounts_its_block_wrote_only_when_asked(bool asked)
    {
        using ArkivChain chain = Open();
        int target = Enumerable.Range(1, RabdiFixture.Blocks.Count).First(static n => B(n).Transactions.Length > 1);
        for (int n = 1; n < target; n++) chain.Execute(B(n), commit: true);

        ArkivBlockResult built;
        using (ArkivBuild build = new(chain.OpenBuildSession(B(target).Header)))
        {
            if (asked) build.ReportAccounts();
            foreach (Transaction tx in B(target).Transactions) Assert.That(build.Apply(tx).Refused, Is.Null);
            built = build.Finish();
        }
        ArkivBlockResult imported = chain.Execute(B(target), commit: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(built.StateRoot, Is.EqualTo(B(target).StateRoot));
            Assert.That(imported.Accounts, Is.Not.Empty);
            Assert.That(built.Accounts, asked ? Is.EqualTo(imported.Accounts) : Is.Empty);
        }
    }
}
