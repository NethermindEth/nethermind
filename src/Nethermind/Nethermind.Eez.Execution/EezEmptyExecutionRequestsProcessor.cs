// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Core;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;

namespace Nethermind.Eez.Execution;

/// <summary>
/// EEZ blocks carry no execution requests: the deposit logs and request contracts are never read, and the header
/// commits to the hash of no requests.
/// </summary>
public sealed class EezEmptyExecutionRequestsProcessor : IExecutionRequestsProcessor
{
    public static EezEmptyExecutionRequestsProcessor Instance { get; } = new();

    public void ProcessExecutionRequests(Block block, IWorldState state, TxReceipt[] receipts, IReleaseSpec spec)
    {
        if (!spec.RequestsEnabled || block.IsGenesis) return;
        block.ExecutionRequests = ExecutionRequestExtensions.EmptyRequests;
        block.Header.RequestsHash = ExecutionRequestExtensions.EmptyRequestsHash;
    }
}
