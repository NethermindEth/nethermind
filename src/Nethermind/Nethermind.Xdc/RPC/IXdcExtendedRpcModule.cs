// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Text.Json.Nodes;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;

namespace Nethermind.Xdc.RPC;

[RpcModule(ModuleTypeExt.Xdc)]
public interface IXdcExtendedRpcModule : IRpcModule
{
    /// <summary>Returns the chain configuration active at the head and, if any fork is scheduled after it, the next and last ones.</summary>
    /// <remarks>
    /// The result is an object with <c>current</c>, <c>next</c> and <c>last</c> entries, as XDPoSChain builds it in
    /// <c>chainconfigview.Build</c>; each entry holds its activation block, chain id, fork id, active fork names,
    /// precompiles and system contracts.
    /// </remarks>
    [JsonRpcMethod(
        Description = "Returns the chain configuration active at the head and the next and last scheduled ones.",
        IsSharable = true,
        IsImplemented = true)]
    ResultWrapper<JsonNode> XDPoS_getConfig();

    /// <summary>Returns how many sign slots each signer signed in the epoch that ends just before <paramref name="epochBlock"/>.</summary>
    /// <param name="epochBlock">The epoch switch block that opens the epoch after the one counted.</param>
    /// <remarks>
    /// Walks from the block before <paramref name="epochBlock"/> back to the previous epoch switch block, inclusive, and
    /// counts every signer, masternode or not, once for each block at a multiple of the merge sign range it signed.
    /// The genesis block opens the first epoch, so it has an empty count.
    /// </remarks>
    [JsonRpcMethod(
        Description = "Returns the signing transaction count of every signer in the epoch before the given epoch switch block.",
        IsSharable = true,
        IsImplemented = true)]
    ResultWrapper<Dictionary<Address, ulong>> XDPoS_getSigningTxCountByEpoch(BlockParameter epochBlock);
}
