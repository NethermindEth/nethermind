// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Facade.Eth;
using Nethermind.JsonRpc.Data;
using Nethermind.KeyStore;
using Nethermind.Serialization.Rlp;
using Nethermind.TxPool;
using Nethermind.Network;
using Autofac.Features.AttributeFilters;

namespace Nethermind.JsonRpc.Modules.Parity
{
    public class ParityRpcModule(
        IEcdsa ecdsa,
        ITxPool txPool,
        IBlockFinder blockFinder,
        [KeyFilter(IReceiptFinder.RegenerableKey)] IReceiptFinder receiptFinder,
        IEnode enode,
        ISignerStore signerStore,
        IKeyStore keyStore,
        ISpecProvider specProvider,
        IPeerManager peerManager,
        IBlocksConfig blocksConfig) : IParityRpcModule
    {

        public ResultWrapper<ParityTransaction[]> parity_pendingTransactions(Address? address = null)
        {
            MempoolTransaction[] pending = address is null
                 ? txPool.GetPendingTransactions()
                 : txPool.GetPendingTransactionsBySender(address);
            Transaction[] transactions = Array.ConvertAll(pending, static mempoolTx => mempoolTx.Transaction);
            IReleaseSpec? pendingSpec = TransactionForRpcContext.ForPending(specProvider, blockFinder.Head?.Header, blocksConfig.SecondsPerSlot).Spec;
            return ResultWrapper<ParityTransaction[]>.Success(Array.ConvertAll(transactions, t => new ParityTransaction(t, Rlp.Encode(t),
                t.Signature is { } signature ? ecdsa.RecoverPublicKey(signature, t.Hash ?? t.CalculateHash()) : null, pendingSpec: pendingSpec)));
        }

        public ResultWrapper<IEnumerable<ReceiptForRpc>?> parity_getBlockReceipts(BlockParameter blockParameter) => receiptFinder.GetBlockReceipts(blockParameter, blockFinder, specProvider);

        public ResultWrapper<bool> parity_setEngineSigner(Address address, string password)
        {
            (ProtectedPrivateKey? privateKey, Result result) = keyStore.GetProtectedKey(address, password.Secure());
            if (result == Result.Success && privateKey is not null)
            {
                signerStore.SetSigner(privateKey);
                return ResultWrapper<bool>.Success(true);
            }
            else
            {
                return ResultWrapper<bool>.Success(false);
            }
        }

        public ResultWrapper<bool> parity_setEngineSignerSecret(string privateKey)
        {
            PrivateKey key = new(privateKey);
            signerStore.SetSigner(key);
            return ResultWrapper<bool>.Success(true);
        }

        public ResultWrapper<bool> parity_clearEngineSigner()
        {
            signerStore.SetSigner((IProtectedPrivateKey?)null);
            return ResultWrapper<bool>.Success(true);
        }

        public ResultWrapper<string> parity_enode() => ResultWrapper<string>.Success(enode.Info);

        public ResultWrapper<ParityNetPeers> parity_netPeers()
        {
            ParityNetPeers parityNetPeers = new();
            parityNetPeers.Active = peerManager.ActivePeersCount;
            parityNetPeers.Connected = peerManager.ConnectedPeersCount;
            parityNetPeers.Max = peerManager.MaxActivePeers;
            parityNetPeers.Peers = peerManager.ActivePeers.Select(static p => new PeerInfo(p)).ToArray();
            return ResultWrapper<ParityNetPeers>.Success(parityNetPeers);
        }
    }
}
