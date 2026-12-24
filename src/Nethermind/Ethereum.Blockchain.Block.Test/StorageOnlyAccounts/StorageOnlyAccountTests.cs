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
/// account with init code that touches no slot, overwrites a stored slot, or reads one,
/// <c>create_onto_storage_only_account_writes_slot_twice</c> writes a stored slot twice, ending at zero or at its
/// pre-block value, so the second write prices against an original value of zero and the list nets it against the
/// value before the creation, <c>create_onto_storage_only_account_then_read_written_back_slot</c> reads the slot written
/// back to its pre-block value and a wiped slot in a later transaction of the block,
/// <c>create2_onto_storage_only_account_reverted_write</c> runs init code that DELEGATECALLs a write and a revert, so the slot
/// stays wiped, <c>create2_selfdestruct_then_create2_writes_back_slot</c> creates over the account and destroys it in one
/// transaction, which nets its nonce change away, then creates over it again and writes a slot to its pre-block value,
/// <c>create2_selfdestruct_onto_storage_only_account</c> creates over the account with 1 wei, empty or funded, and
/// destroys it in one transaction after a slot write, so the account keeps its balance and no storage,
/// <c>zero_fee_touch_then_create2_writes_back_slot</c> and <c>zero_fee_touch_then_delegated_txs_read_storage</c> remove
/// the account by a zero fee, then create over it or delegate it in a later transaction, which reads the removed slots,
/// <c>zero_withdrawal_then_fund_next_block</c> credits it with a zero withdrawal, then sends it 1 wei in the next
/// block, so the post state expects an account with 1 wei and no storage, and <c>zero_fee_to_storage_only_fee_recipient</c>
/// credits it with a zero fee, which removes it. Two fixtures change the nonce of an account that holds storage with a
/// zero nonce without a creation, so its storage stays: <c>zero_nonce_contract_creates_then_later_tx_updates_its_storage</c>
/// (a contract with code) and <c>storage_account_with_key_sends_then_delegated_tx_updates_storage</c> (an account with a
/// key). The parallel layouts must keep every block parallel, with no sequential retry.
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_executions.RanInParallel, Has.Count.EqualTo(test.Blocks!.Length).And.All.EqualTo(parallel));
            Assert.That(_executions.Retries, Is.Empty);
        }
    }

    private sealed class ExecutionRecorder : IBlockAccessListExecutionReport
    {
        private readonly ConcurrentQueue<bool> _ranInParallel = new();
        private readonly ConcurrentQueue<CoreBlock> _retries = new();

        /// <summary>Whether each processed block took the parallel path.</summary>
        public IReadOnlyCollection<bool> RanInParallel => _ranInParallel;

        public IReadOnlyCollection<CoreBlock> Retries => _retries;

        public void Clear()
        {
            _ranInParallel.Clear();
            _retries.Clear();
        }

        public void OnExecutionPathChosen(CoreBlock block, string? sequentialReason) => _ranInParallel.Enqueue(sequentialReason is null);

        public void OnSequentialRetry(CoreBlock block, Exception parallelError, Exception? sequentialError) => _retries.Enqueue(block);
    }

    private static IEnumerable<TestCaseData> Tests() =>
        Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "StorageOnlyAccounts"), "*.json")
            .Order(StringComparer.Ordinal)
            .SelectMany(file => JsonToEthereumTest.ConvertToBlockchainTests(File.ReadAllText(file)))
            .Select(test => new TestCaseData(test).SetName(test.Name));
}
