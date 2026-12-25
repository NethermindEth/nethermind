// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Nethermind.Blockchain.Contracts;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Consensus.AuRa.Validators
{
    public partial class ReportingContractBasedValidator : ITxSource
    {
        /// <summary>
        /// The maximum number of reports to keep queued
        /// </summary>
        internal const int MaxQueuedReports = 10;

        /// <summary>
        /// The maximum number of malice reports to include when creating a new block.
        /// </summary>
        internal const int MaxReportsPerBlock = 10;

        /// <summary>
        /// Don't re-send malice reports every block. Skip this many before retrying.
        /// </summary>
        private const int ReportsSkipBlocks = 1;

        private readonly LinkedList<PersistentReport> _persistentReports;
        private ulong _sentReportsInBlock = 0;

        public bool SupportsBlobs => false;

        public IEnumerable<MempoolTransaction> GetTransactions(BlockHeader parent, BlockHeader targetBlock, ulong gasLimit, PayloadAttributes? payloadAttributes = null, bool filterSource = false)
        {
            foreach (MempoolTransaction transaction in _contractValidator.GetTransactions(parent, targetBlock, gasLimit, payloadAttributes, filterSource))
            {
                yield return transaction;
            }

            ulong currentBlockNumber = parent.Number + 1;

            if (_contractValidator.ForSealing && IsPosdao(currentBlockNumber))
            {
                FilterReports(parent);

                foreach (Transaction tx in GetPersistentReportsTransactions(currentBlockNumber).Take(MaxReportsPerBlock))
                {
                    yield return tx;
                }
            }
        }

        private IEnumerable<Transaction> GetPersistentReportsTransactions(ulong currentBlockNumber)
        {
            foreach (PersistentReport persistentReport in _persistentReports)
            {
                // we want to wait at least 1 block with persistent reports to avoid duplicates
                if (persistentReport.BlockNumber + ReportsSkipBlocks < currentBlockNumber)
                {
                    yield return ValidatorContract.ReportMalicious(persistentReport.MaliciousValidator, persistentReport.BlockNumber, persistentReport.Proof);
                }
            }
        }

        private void ResendPersistedReports(BlockHeader blockHeader)
        {
            ulong blockNumber = blockHeader.Number;
            if (!IsPosdao(blockNumber))
            {
                if (_logger.IsTrace) _logger.Trace("Skipping resending of queued malicious behavior reports.");
            }
            else
            {
                FilterReports(blockHeader);
                TruncateReports();

                if (blockNumber > _sentReportsInBlock + ReportsSkipBlocks)
                {
                    _sentReportsInBlock = blockNumber;
                    foreach (PersistentReport persistentReport in _persistentReports)
                    {
                        try
                        {
                            SendTransaction(ReportType.Malicious, _posdaoTxSender, CreateReportMaliciousTransactionCore(persistentReport));
                        }
                        catch (ContractException e)
                        {
                            if (_logger.IsWarn) _logger.Warn($"Cannot report validator {persistentReport.MaliciousValidator} for misbehavior on block {persistentReport.BlockNumber}: {e.Message}.");
                        }
                    }
                }
            }
        }

        private void FilterReports(BlockHeader parent)
        {
            LinkedListNode<PersistentReport>? node = _persistentReports.First;
            while (node is not null)
            {
                LinkedListNode<PersistentReport>? next = node.Next;
                PersistentReport persistentReport = node.Value;

                if (_logger.IsTrace) _logger.Trace($"Checking if report of malicious validator {persistentReport.MaliciousValidator} at block {persistentReport.BlockNumber} should be removed from cache.");

                try
                {
                    if (!_contractValidator.ValidatorContract.ShouldValidatorReport(parent, ValidatorContract.NodeAddress, persistentReport.MaliciousValidator, persistentReport.BlockNumber))
                    {
                        _persistentReports.Remove(node);
                        if (_logger.IsTrace) _logger.Trace($"Successfully removed report of malicious validator {persistentReport.MaliciousValidator} at block {persistentReport.BlockNumber} from report cache.");
                    }
                }
                catch (ContractException e)
                {
                    if (_logger.IsError) _logger.Error($"Failed to query report status, dropping pending report of malicious validator {persistentReport.MaliciousValidator} at block {persistentReport.BlockNumber}. {new StackTrace()}", e);
                    _persistentReports.Remove(node);
                }

                node = next;
            }
        }

        private void TruncateReports()
        {
            int toRemove = _persistentReports.Count - MaxQueuedReports;
            if (toRemove > 0)
            {
                if (_logger.IsWarn) _logger.Warn($"Removing {toRemove} reports from report cache, even though it has not been finalized.");

                for (int i = 0; i < toRemove; i++)
                {
                    _persistentReports.RemoveFirst();
                }
            }
        }
        public override string ToString() => $"{nameof(ReportingContractBasedValidator)} [ {_contractValidator} ]";

        internal class PersistentReport(Address maliciousValidator, in UInt256 blockNumber, byte[] proof) : IEquatable<PersistentReport>
        {
            public Address MaliciousValidator { get; } = maliciousValidator;
            public UInt256 BlockNumber { get; } = blockNumber;
            public byte[] Proof { get; } = proof;

            public bool Equals(PersistentReport? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(this, other)) return true;
                return Equals(MaliciousValidator, other.MaliciousValidator) && BlockNumber == other.BlockNumber;
            }

            public override bool Equals(object? obj)
            {
                if (obj is null) return false;
                if (ReferenceEquals(this, obj)) return true;
                if (obj.GetType() != this.GetType()) return false;
                return Equals((PersistentReport)obj);
            }

            public override int GetHashCode() => HashCode.Combine(MaliciousValidator, BlockNumber);
        }
    }
}
