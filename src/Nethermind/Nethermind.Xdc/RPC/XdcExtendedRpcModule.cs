// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm.Precompiles;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.Network;
using Nethermind.Serialization.Json;
using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc.RPC;

internal sealed class XdcExtendedRpcModule(
    IBlockTree blockTree,
    ISpecProvider specProvider,
    IForkInfo forkInfo,
    XdcChainSpecEngineParameters engineParameters,
    IEpochSwitchManager epochSwitchManager,
    ISigningTxCache signingTxCache,
    IEthereumEcdsa ecdsa) : IXdcExtendedRpcModule
{
    /// <remarks>Precompile and system contract names are keys of their own, so no naming policy may rewrite them.</remarks>
    private static readonly JsonSerializerOptions VerbatimKeyOptions =
        new(EthereumJsonSerializer.JsonOptions) { DictionaryKeyPolicy = null };

    public ResultWrapper<JsonNode> XDPoS_getConfig()
    {
        ForkActivationsSummary forks = forkInfo.GetForkActivationsSummary(blockTree.Head?.Header);
        XdcConfigResponse response = new()
        {
            Current = CreateConfigEntry(forks.Current),
            Next = forks.Next is { } next ? CreateConfigEntry(next) : null,
            Last = forks.Last is { } last ? CreateConfigEntry(last) : null,
        };

        return ResultWrapper<JsonNode>.Success(
            JsonSerializer.SerializeToNode(response, TypeInfoJsonSerializer.GetTypeInfo<XdcConfigResponse>(VerbatimKeyOptions))!);
    }

    public ResultWrapper<Dictionary<Address, ulong>> XDPoS_getSigningTxCountByEpoch(BlockParameter epochBlock)
    {
        SearchResult<BlockHeader> searchResult = blockTree.SearchForHeader(epochBlock);
        if (searchResult.IsError)
        {
            return ResultWrapper<Dictionary<Address, ulong>>.Fail(searchResult);
        }

        if (searchResult.Object is not XdcBlockHeader header || !epochSwitchManager.IsEpochSwitchAtBlock(header))
        {
            return ResultWrapper<Dictionary<Address, ulong>>.Fail($"block {searchResult.Object!.Number} is not an epoch switch block");
        }

        Dictionary<Address, ulong> signingTxCount = [];
        // The genesis block opens the first epoch: no block precedes it, so nothing was signed.
        if (header.Number == 0)
        {
            return ResultWrapper<Dictionary<Address, ulong>>.Success(signingTxCount);
        }

        IXdcReleaseSpec spec = specProvider.GetXdcSpec(header);
        // A spec without sign slots has nothing to count, as in the masternode RPC.
        if (spec.MergeSignRange == 0)
        {
            return ResultWrapper<Dictionary<Address, ulong>>.Success(signingTxCount);
        }

        List<ValueHash256> signSlotHashes = [];
        Dictionary<ValueHash256, HashSet<Address>> signersBySignedHash = [];
        XdcBlockHeader current = header;
        do
        {
            ulong number = current.Number - 1;
            Hash256 parentHash = current.ParentHash!;
            if (blockTree.FindHeader(parentHash, number) is not XdcBlockHeader parent)
            {
                return ResultWrapper<Dictionary<Address, ulong>>.Fail($"failed to get header at number {number} hash {parentHash}");
            }

            current = parent;
            if (number % spec.MergeSignRange == 0)
            {
                signSlotHashes.Add(current.Hash!.ValueHash256);
            }

            // Bodies below the body barrier or pruned history are absent.
            if (!signingTxCache.TryGetSigningTransactions(current.Hash!, number, spec, out Transaction[]? signingTxs))
            {
                return ResultWrapper<Dictionary<Address, ulong>>.Fail(ErrorMessages.PrunedHistoryUnavailable, ErrorCodes.PrunedHistoryUnavailable);
            }

            foreach (Transaction tx in signingTxs)
            {
                tx.SenderAddress ??= ecdsa.RecoverAddress(tx);
                if (tx.SenderAddress is null) continue;
                ref HashSet<Address>? signers = ref CollectionsMarshal.GetValueRefOrAddDefault(signersBySignedHash, tx.GetSignedBlockHash(), out _);
                (signers ??= []).Add(tx.SenderAddress);
            }
        } while (current.Number != 0 && !epochSwitchManager.IsEpochSwitchAtBlock(current));

        foreach (ValueHash256 signSlotHash in signSlotHashes)
        {
            if (!signersBySignedHash.TryGetValue(signSlotHash, out HashSet<Address>? signers)) continue;
            foreach (Address signer in signers)
            {
                CollectionsMarshal.GetValueRefOrAddDefault(signingTxCount, signer, out _)++;
            }
        }

        return ResultWrapper<Dictionary<Address, ulong>>.Success(signingTxCount);
    }

    private XdcConfigEntry CreateConfigEntry(Fork fork)
    {
        ulong block = fork.Activation.BlockNumber;
        IXdcReleaseSpec spec = specProvider.GetXdcSpec(block);
        return new XdcConfigEntry
        {
            ActivationBlock = block,
            ChainId = specProvider.ChainId,
            ForkId = fork.Id.HashBytes,
            ActiveForks = GetActiveForks(block, spec),
            Precompiles = GetPrecompiles(spec),
            SystemContracts = GetSystemContracts(block, spec),
        };
    }

    /// <summary>The precompiles active under <paramref name="spec"/>, by the names XDPoSChain gives them.</summary>
    /// <remarks>XDPoSChain names the alt_bn128 precompiles BN256, as go-ethereum did before EIP-7910 settled on BN254.</remarks>
    private static OrderedDictionary<string, Address> GetPrecompiles(IReleaseSpec spec)
    {
        const string eip7910Prefix = "BN254_";
        OrderedDictionary<string, Address> precompiles = [];
        foreach ((string name, Address address) in spec.ListPrecompiles())
        {
            precompiles[name.StartsWith(eip7910Prefix, StringComparison.Ordinal) ? $"BN256_{name[eip7910Prefix.Length..]}" : name] = address;
        }

        return precompiles;
    }

    /// <summary>The names XDPoSChain's <c>ChainConfig.ActiveForks</c> gives the forks active at <paramref name="block"/>, in its order.</summary>
    /// <remarks>
    /// The chainspec states Ethereum forks as EIP transitions, so each is read from an EIP that XDPoSChain activates at
    /// its fork block: Constantinople and Petersburg come with Istanbul, and Berlin and the Merge with London, while the
    /// EIPs of Berlin and London that touch fees only come with EIP-1559. <c>TIPEpochHalving</c> is never reported, as no XDC
    /// network schedules it.
    /// </remarks>
    private List<string> GetActiveForks(ulong block, IXdcReleaseSpec spec)
    {
        XdcChainSpecEngineParameters parameters = engineParameters;
        List<string> forks = [];
        Add("Amsterdam", spec.IsEip7928Enabled);
        Add("Berlin", spec.IsEip3198Enabled);
        Add("Byzantium", spec.IsEip140Enabled);
        Add("Cancun", spec.IsEip1153Enabled);
        Add("Constantinople", spec.IsEip1344Enabled);
        Add("DAO", At(specProvider.DaoBlockNumber));
        Add("Denylist", At(parameters.BlackListHFNumber));
        Add("DynamicGasLimit", At(parameters.DynamicGasLimitBlock));
        Add("EIP1559", spec.IsEip1559Enabled);
        Add("EIP158", spec.IsEip158Enabled);
        Add("Gas2500x", At(parameters.Gas2500xBlock));
        Add("Gas50x", At(parameters.Gas50xBlock));
        Add("Homestead", spec.IsEip7Enabled);
        Add("Istanbul", spec.IsEip1344Enabled);
        Add("London", spec.IsEip3198Enabled);
        Add("Merge", spec.IsEip3198Enabled);
        Add("Osaka", spec.IsEip7951Enabled);
        Add("Petersburg", spec.IsEip1344Enabled);
        Add("Prague", spec.IsEip2537Enabled);
        Add("Shanghai", spec.IsEip3855Enabled);
        Add("SpuriousDragon", spec.IsEip155Enabled);
        Add("TIP2019", At(parameters.TIP2019Block));
        Add("TIPBaseFeeBurn", At(parameters.TipBaseFeeBurn));
        Add("TIPFixedReward", At(parameters.TipUpgradeReward));
        Add("TIPFoundationWallet", At(parameters.TipFoundationWallet));
        Add("TIPIncreaseMasternodes", At(parameters.TipIncreaseMasternodesBlock));
        Add("TIPNoHalvingMNReward", At(parameters.TipNoHalvingMNRewardBlock));
        Add("TIPProportionalReward", At(parameters.TipProportionalReward));
        Add("TIPRandomize", At(parameters.TipRandomizeBlock));
        Add("TIPSigning", At(parameters.TipSigningBlock));
        Add("TIPTRC21Fee", At(parameters.TipTrc21Fee));
        Add("TIPUpgradePenalty", At(parameters.TipUpgradePenalty));
        Add("TIPValidatorOrder", At(parameters.TipValidatorOrder));
        Add("TIPXDCX", At(parameters.TipXDCX));
        Add("TIPXDCXCancellationFee", At(parameters.TipXDCXCancellationFeeBlock));
        Add("TIPXDCXLending", At(parameters.TipXDCXLendingBlock));
        Add("TIPXDCXMiner", IsXdcxMinerActive(block));
        Add("TIPXDCXReceiver", IsXdcxReceiverActive(block));
        Add("TangerineWhistle", spec.IsEip150Enabled);
        Add("XDCxDisable", At(parameters.TIPXDCXMinerDisable));
        Add("XDPoSV2", At(parameters.SwitchBlock));
        return forks;

        void Add(string name, bool active)
        {
            if (active) forks.Add(name);
        }

        bool At(ulong? forkBlock) => forkBlock <= block;
    }

    /// <summary>The system contracts XDPoSChain's <c>ChainConfig.ActiveSystemContracts</c> reports at <paramref name="block"/>.</summary>
    /// <remarks>
    /// The XDCX listing, relayer registration, lending registration and TRC21 issuer contracts are left out: the
    /// chainspec does not state their addresses.
    /// </remarks>
    private OrderedDictionary<string, Address> GetSystemContracts(ulong block, IXdcReleaseSpec spec)
    {
        OrderedDictionary<string, Address> contracts = [];
        Add("MASTERNODE_VOTING_SMC", spec.MasternodeVotingContract);
        if (!(engineParameters.TipSigningBlock <= block)) Add("BLOCK_SIGNERS", spec.BlockSignerContract);
        if (engineParameters.TipRandomizeBlock <= block) Add("RANDOMIZE_SMC", spec.RandomizeSMCBinary);
        if (IsXdcxReceiverActive(block))
        {
            Add("XDCX_ADDRESS", spec.XDCXAddressBinary);
            Add("TRADING_STATE_ADDRESS", spec.TradingStateAddressBinary);
            Add("XDCX_LENDING_ADDRESS", spec.XDCXLendingAddressBinary);
            Add("XDCX_LENDING_FINALIZED_TRADE_ADDRESS", spec.XDCXLendingFinalizedTradeAddressBinary);
        }

        foreach ((string name, Address address) in spec.ListSystemContracts())
        {
            contracts[name] = address;
        }

        return contracts;

        void Add(string name, Address? address)
        {
            if (address is not null && address != Address.Zero) contracts[name] = address;
        }
    }

    private bool IsXdcxMinerActive(ulong block) =>
        engineParameters.TipXDCX <= block && !(engineParameters.TIPXDCXMinerDisable <= block);

    private bool IsXdcxReceiverActive(ulong block) =>
        engineParameters.TipXDCX <= block && !(engineParameters.TIPXDCXReceiverDisable <= block);
}
