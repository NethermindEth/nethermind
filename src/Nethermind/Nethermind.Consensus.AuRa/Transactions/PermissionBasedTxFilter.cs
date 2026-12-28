// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.Contracts;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.TxPool;

namespace Nethermind.Consensus.AuRa.Transactions
{
    public class PermissionBasedTxFilter(
        VersionedContract<ITransactionPermissionContract> contract,
PermissionBasedTxFilter.Cache cache,
        ILogManager logManager) : ITxFilter
    {
        private readonly VersionedContract<ITransactionPermissionContract> _contract = contract ?? throw new ArgumentNullException(nameof(contract));
        private readonly Cache _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        private readonly ILogger _logger = logManager?.GetClassLogger<PermissionBasedTxFilter>() ?? throw new ArgumentNullException(nameof(logManager));

        public AcceptTxResult IsAllowed(Transaction tx, in TxFilterContext context)
        {
            BlockHeader parentHeader = context.Parent;
            if (parentHeader.Number + 1 < _contract.Activation)
            {
                return AcceptTxResult.Accepted;
            }

            (ITransactionPermissionContract.TxPermissions Permissions, bool ContractExists) txPermissions = GetPermissions(tx, parentHeader);
            ITransactionPermissionContract.TxPermissions txType = GetTxType(tx, txPermissions.ContractExists);
            if (_logger.IsTrace) _logger.Trace($"Given transaction: {tx.Hash} sender: {tx.SenderAddress} to: {tx.To} value: {tx.Value}, gas_price: {tx.GasPrice}. " +
                                               $"Permissions required: {txType}, got: {txPermissions}.");
            return (txPermissions.Permissions & txType) == txType ? AcceptTxResult.Accepted : AcceptTxResultAuRa.PermissionDenied.WithMessage($"permission denied for tx type: {txType}, actual permissions: {txPermissions.Permissions}");
        }

        private (ITransactionPermissionContract.TxPermissions Permissions, bool ContractExists) GetPermissions(Transaction tx, BlockHeader parentHeader)
        {
            (Hash256 Hash, Address SenderAddress, Address? Recipient) key = (parentHeader.Hash!, tx.SenderAddress!, tx.To);
            return _cache.Permissions.TryGet(key, out (ITransactionPermissionContract.TxPermissions Permissions, bool ContractExists) txCachedPermissions)
                ? txCachedPermissions
                : GetPermissionsFromContract(tx, parentHeader, key);
        }

        private (ITransactionPermissionContract.TxPermissions Permissions, bool ContractExists) GetPermissionsFromContract(
            Transaction tx,
            BlockHeader parentHeader,
            in (Hash256 Hash, Address SenderAddress, Address? Recipient) key)
        {
            ITransactionPermissionContract.TxPermissions txPermissions = ITransactionPermissionContract.TxPermissions.None;
            bool shouldCache = true;
            bool contractExists = false;

            ITransactionPermissionContract? versionedContract = GetVersionedContract(parentHeader);
            if (versionedContract is null)
            {
                if (_logger.IsError) _logger.Error("Unknown version of tx permissions contract is used.");
            }
            else
            {
                if (_logger.IsTrace) _logger.Trace($"Version of tx permission contract: {versionedContract.Version}.");

                try
                {
                    (txPermissions, shouldCache, contractExists) = versionedContract.AllowedTxTypes(parentHeader, tx);
                }
                catch (ContractException e)
                {
                    if (_logger.IsError) _logger.Error($"Error calling tx permissions contract on {parentHeader.ToString(BlockHeader.Format.FullHashAndNumber)} for tx {tx.ToShortString()}.", e);
                }
            }

            (ITransactionPermissionContract.TxPermissions txPermissions, bool contractExists) result = (txPermissions, contractExists);

            if (shouldCache)
            {
                _cache.Permissions.Set(key, result);
            }

            return result;
        }

        private ITransactionPermissionContract? GetVersionedContract(BlockHeader blockHeader)
            => _contract.ResolveVersion(blockHeader);

        private static ITransactionPermissionContract.TxPermissions GetTxType(Transaction tx, bool contractExists) =>
            tx.IsContractCreation
                ? ITransactionPermissionContract.TxPermissions.Create
                : contractExists
                    ? ITransactionPermissionContract.TxPermissions.Call
                    : ITransactionPermissionContract.TxPermissions.Basic;

        public class Cache
        {
            public const int MaxCacheSize = 4096;

            internal LruCache<(Hash256 ParentHash, Address Sender, Address? Recipient), (ITransactionPermissionContract.TxPermissions Permissions, bool ContractExists)> Permissions { get; } =
                new LruCache<(Hash256 ParentHash, Address Sender, Address? Recipient), (ITransactionPermissionContract.TxPermissions Permissions, bool ContractExists)>(MaxCacheSize, "TxPermissions");
        }
    }
}
