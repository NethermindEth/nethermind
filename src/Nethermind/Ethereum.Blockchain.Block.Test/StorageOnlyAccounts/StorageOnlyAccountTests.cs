// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Ethereum.Test.Base;
using Nethermind.Config;
using Nethermind.State;
using CoreBlock = Nethermind.Core.Block;
using NUnit.Framework;

namespace Ethereum.Blockchain.Block.Test.StorageOnlyAccounts;

/// <summary>
/// Runs blocks that remove the storage of an account holding storage without a nonce or code, by deploying onto it
/// and by touching it while empty, through every executor layout.
/// </summary>
/// <remarks>
/// The fixtures were filled with <c>fill --fork Amsterdam</c> on ethereum/execution-specs at d62ed50 from blockchain
/// tests written for this case, which are not upstream: <c>create_onto_storage_only_account</c> deploys onto the
/// account with init code that touches no slot, overwrites a stored slot, or reads one, and
/// <c>zero_withdrawal_then_fund_next_block</c> credits it with a zero withdrawal, then sends it 1 wei in the next block, so the
/// post state expects an account with 1 wei and no storage.
/// </remarks>
[TestFixture(false, null)]
[TestFixture(false, PreWarmMode.Block)]
[TestFixture(true, null)]
[TestFixture(true, PreWarmMode.Block)]
[Parallelizable(ParallelScope.Self)]
public class StorageOnlyAccountTests(bool parallel, PreWarmMode? preWarming) : BlockchainTestBase
{
    private readonly ExecutionRecorder _executions = new();

    protected override bool? ParallelExecutionOverride => parallel;

    protected override PreWarmMode? PreWarmingOverride => preWarming;

    protected override IBlockAccessListExecutionReport BlockAccessListExecutionObserver => _executions;

    [TestCaseSource(nameof(Tests))]
    public async Task Post_state_matches_the_fixture(BlockchainTest test)
    {
        _executions.Clear();
        Assert.That((await RunTest(test)).Pass, Is.True);

        Retry[] retries = [.. _executions.Retries];
        using (Assert.EnterMultipleScope())
        {
            if (parallel)
            {
                Assert.That(retries, Is.Not.Empty);
                Assert.That(retries.Select(retry => _executions.RanInParallel(retry.Block)), Is.All.True);
                Assert.That(retries.Select(retry => ReadsStorageOnlyAccount(retry.ParallelError)), Is.All.True);
                Assert.That(retries.Select(retry => retry.SequentialError), Is.All.Null);
            }
            else
            {
                Assert.That(_executions.AnyRanInParallel, Is.False);
                Assert.That(retries, Is.Empty);
            }
        }
    }

    private static bool ReadsStorageOnlyAccount(Exception error)
    {
        for (; error is not null; error = error.InnerException)
        {
            if (error is BlockAccessListBasedWorldState.StorageOnlyAccountException) return true;
        }

        return false;
    }

    private sealed record Retry(CoreBlock Block, Exception ParallelError, Exception SequentialError);

    private sealed class ExecutionRecorder : IBlockAccessListExecutionReport
    {
        private readonly ConcurrentDictionary<CoreBlock, byte> _parallelBlocks = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentQueue<Retry> _retries = new();

        public bool AnyRanInParallel => !_parallelBlocks.IsEmpty;

        public bool RanInParallel(CoreBlock block) => _parallelBlocks.ContainsKey(block);

        public IReadOnlyCollection<Retry> Retries => _retries;

        public void Clear()
        {
            _parallelBlocks.Clear();
            _retries.Clear();
        }

        public void OnExecutionPathChosen(CoreBlock block, string sequentialReason)
        {
            if (sequentialReason is null) _parallelBlocks.TryAdd(block, 0);
        }

        public void OnSequentialRetry(CoreBlock block, Exception parallelError, Exception sequentialError) =>
            _retries.Enqueue(new Retry(block, parallelError, sequentialError));
    }

    private static IEnumerable<TestCaseData> Tests() =>
        Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "StorageOnlyAccounts"), "*.json")
            .Order(StringComparer.Ordinal)
            .SelectMany(file => JsonToEthereumTest.ConvertToBlockchainTests(File.ReadAllText(file)))
            .Select(test => new TestCaseData(test).SetName(test.Name));
}
