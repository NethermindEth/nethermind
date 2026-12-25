// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;

namespace Nethermind.Xdc.RPC;

[RpcModule(ModuleType.Eth)]
public interface IXdcExtendedEthRpcModule : IRpcModule
{
    [JsonRpcMethod(
        Description = "Returns the masternode owner for a coinbase address at the given block.",
        IsSharable = true,
        IsImplemented = true)]
    Task<ResultWrapper<Address>> eth_getOwnerByCoinbase(Address coinbase, BlockParameter? blockParameter = null);

    [JsonRpcMethod(
        Description = "Returns epoch reward distribution for the block identified by hash.",
        IsSharable = true,
        IsImplemented = true)]
    Task<ResultWrapper<XdcEpochRewards>> eth_getRewardByHash(
        Hash256 blockHash);

    /// <summary>Returns Merkle proofs for a transaction and its receipt.</summary>
    /// <remarks>
    /// The returned <c>receiptRoot</c> is the root of the trie the receipt proof is built from, as in the reference
    /// client, and not the header's <c>receiptsRoot</c>. That trie holds each receipt with its transaction's type,
    /// while the header holds a sign transaction's receipt as legacy, so in a block with a typed sign transaction the
    /// two roots differ for every transaction in the block.
    /// </remarks>
    [JsonRpcMethod(
        Description = "Returns Merkle proofs for a transaction and its receipt. receiptRoot is the root of the proof trie, which differs from the header's receiptsRoot in a block with a typed sign transaction.",
        IsSharable = true,
        IsImplemented = true)]
    Task<ResultWrapper<XdcTransactionAndReceiptProof?>> eth_getTransactionAndReceiptProof(Hash256 transactionHash);

    /// <summary>Returns balance, nonce, code hash and size, and storage root for an account.</summary>
    /// <param name="accountAddress">Account to report on.</param>
    /// <param name="blockParameter">Block to read state at; defaults to the head.</param>
    /// <remarks>
    /// Overrides the client's own <c>eth_getAccountInfo</c>, which reports the code itself in place of the
    /// hash, size and storage root XDC callers expect. Registered after the core module so this definition
    /// wins; <c>XdcTestBlockchainTests.XdcOverridesTheCoreEthEndpoint</c> guards that ordering.
    /// </remarks>
    [JsonRpcMethod(
        Description = "Returns balance, nonce, code hash and size, and storage root for an account.",
        IsSharable = true,
        IsImplemented = true)]
    Task<ResultWrapper<XdcAccountInfo>> eth_getAccountInfo(Address accountAddress, BlockParameter? blockParameter = null);

    /// <summary>Returns the blob base fee of the next block, which is always zero on XDC.</summary>
    /// <remarks>
    /// Overrides the client's own <c>eth_blobBaseFee</c>, which returns null for a head without blob gas fields; XDC
    /// headers never carry them, while XDPoSChain answers zero, as its BLOBBASEFEE opcode pushes.
    /// </remarks>
    [JsonRpcMethod(
        Description = "Returns the blob base fee of the next block, which is always zero on XDC.",
        IsSharable = true,
        IsImplemented = true)]
    ResultWrapper<UInt256?> eth_blobBaseFee();
}
