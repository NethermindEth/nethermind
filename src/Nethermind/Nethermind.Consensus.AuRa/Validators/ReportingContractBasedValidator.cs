// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.AuRa.Transactions;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.Eth.GasPrice;
using Nethermind.TxPool;
using Nethermind.Config;
using Nethermind.Evm.State;

namespace Nethermind.Consensus.AuRa.Validators
{
#pragma warning disable IDE0290 // Constructor has unused DI parameters (txPool, blocksConfig)
    public partial class ReportingContractBasedValidator : IAuRaValidator, IReportingValidator
    {
        private delegate Transaction? CreateReportTransactionDelegate(Address validator, ulong block, byte[] proof);

        private readonly ContractBasedValidator _contractValidator;
        private readonly ulong _posdaoTransition;
        private readonly ITxSender _posdaoTxSender;
        private readonly Cache _cache;
        private readonly ITxSender _nonPosdaoTxSender;
        private readonly ILogger _logger;

        /// <summary>Creates the validator; <paramref name="stateProvider"/> is not used.</summary>
        public ReportingContractBasedValidator(
            ContractBasedValidator contractValidator,
            IReportingValidatorContract reportingValidatorContract,
            ulong posdaoTransition,
            ITxSender txSender,
            ITxPool txPool,
            IBlocksConfig blocksConfig,
            IReadOnlyStateProvider stateProvider,
            Cache cache,
            IGasPriceOracle gasPriceOracle,
            ILogManager logManager)
            : this(contractValidator, reportingValidatorContract, posdaoTransition, txSender, txPool, blocksConfig, cache,
                gasPriceOracle, logManager)
        {
        }

        public ReportingContractBasedValidator(
            ContractBasedValidator contractValidator,
            IReportingValidatorContract reportingValidatorContract,
            ulong posdaoTransition,
            ITxSender txSender,
            ITxPool txPool,
            IBlocksConfig blocksConfig,
            Cache cache,
            IGasPriceOracle gasPriceOracle,
            ILogManager logManager)
        {
            _contractValidator = contractValidator ?? throw new ArgumentNullException(nameof(contractValidator));
            ValidatorContract = reportingValidatorContract ?? throw new ArgumentNullException(nameof(reportingValidatorContract));
            _posdaoTransition = posdaoTransition;
            _posdaoTxSender = txSender ?? throw new ArgumentNullException(nameof(txSender));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _nonPosdaoTxSender = new TxGasPriceSender(txSender, gasPriceOracle);
            _persistentReports = cache.PersistentReports;
            _logger = logManager?.GetClassLogger<ReportingContractBasedValidator>() ?? throw new ArgumentNullException(nameof(logManager));
        }

        private IReportingValidatorContract ValidatorContract { get; }

        public void ReportMalicious(Address validator, ulong blockNumber, byte[] proof, IReportingValidator.MaliciousCause cause) => Report(ReportType.Malicious, validator, blockNumber, proof, cause, CreateReportMaliciousTransaction);

        private Transaction? CreateReportMaliciousTransaction(Address validator, ulong blockNumber, byte[] proof)
        {
            if (Validators?.Contains(validator) != true)
            {
                if (_logger.IsWarn) _logger.Warn($"Not reporting {validator} on block {blockNumber}: Not a validator");
                return null;
            }

            PersistentReport persistentReport = new(validator, (UInt256)blockNumber, proof);

            if (IsPosdao(blockNumber))
            {
                _persistentReports.AddLast(persistentReport);
                _sentReportsInBlock = blockNumber;
            }

            return CreateReportMaliciousTransactionCore(persistentReport);
        }

        private Transaction CreateReportMaliciousTransactionCore(PersistentReport persistentReport) =>
            ValidatorContract.ReportMalicious(persistentReport.MaliciousValidator, persistentReport.BlockNumber, persistentReport.Proof);

        public void ReportBenign(Address validator, ulong blockNumber, IReportingValidator.BenignCause cause) => Report(ReportType.Benign, validator, blockNumber, [], cause.ToString(), CreateReportBenignTransaction);

        private Transaction CreateReportBenignTransaction(Address validator, ulong blockNumber, byte[] proof) => ValidatorContract.ReportBenign(validator, (UInt256)blockNumber);

        private void Report(ReportType reportType, Address validator, ulong blockNumber, byte[] proof, object cause, CreateReportTransactionDelegate createReportTransactionDelegate)
        {
            try
            {
                if (_cache.AlreadyReported(reportType, validator, blockNumber))
                {
                    if (_logger.IsDebug) _logger.Debug($"Skipping report of {validator} at {blockNumber} with {cause} as its already reported.");
                }
                else
                {
                    if (Validators?.Contains(ValidatorContract.NodeAddress) != true)
                    {
                        if (_logger.IsTrace) _logger.Trace($"Skipping reporting {reportType} misbehaviour (cause: {cause}) at block #{blockNumber} from {validator} as we are not validator");
                    }
                    else
                    {
                        if (_logger.IsTrace) _logger.Trace($"Reporting {reportType} misbehaviour (cause: {cause}) at block #{blockNumber} from {validator}");

                        Transaction? transaction = createReportTransactionDelegate(validator, blockNumber, proof);
                        if (transaction is not null)
                        {
                            ITxSender txSender = SetSender(blockNumber);
                            SendTransaction(reportType, txSender, transaction);
                            if (_logger.IsWarn) _logger.Warn($"Reported {reportType} validator {validator} misbehaviour (cause: {cause}) at block {blockNumber} with transaction {transaction.Hash}.");
                            if (reportType == ReportType.Malicious)
                            {
                                Metrics.ReportedMaliciousMisbehaviour++;
                            }
                            else
                            {
                                Metrics.ReportedBenignMisbehaviour++;
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error($"Validator {validator} could not be reported on block {blockNumber} with cause {cause}", e);
            }

        }

        private static void SendTransaction(ReportType reportType, ITxSender txSender, Transaction transaction)
        {
            TxHandlingOptions handlingOptions = reportType switch
            {
                ReportType.Benign => TxHandlingOptions.ManagedNonce,
                ReportType.Malicious => TxHandlingOptions.ManagedNonce | TxHandlingOptions.PersistentBroadcast,
                _ => TxHandlingOptions.ManagedNonce
            };

            txSender.SendTransaction(transaction, handlingOptions).Forget();
        }

        private ITxSender SetSender(ulong blockNumber)
        {
            bool posdao = IsPosdao(blockNumber);
            return posdao ? _posdaoTxSender : _nonPosdaoTxSender;
        }

        private bool IsPosdao(ulong blockNumber) => _posdaoTransition <= blockNumber;

        public void TryReportSkipped(BlockHeader header, BlockHeader parent)
        {
            if (Validators is null)
            {
                return;
            }

            ulong? headerStep = header.GetAuRaStep();
            ulong? parentStep = parent.GetAuRaStep();
            if (headerStep is null || parentStep is null)
            {
                return;
            }
            bool areThereSkipped = headerStep > parentStep + 1;
            bool firstBlock = header.Number == 1;
            if (areThereSkipped && !firstBlock)
            {
                Address[] validators = Validators;

                if (_logger.IsDebug) _logger.Debug($"Author {header.Beneficiary} built block with step gap indicating skipped steps. " +
                                                   $"Current step: {headerStep} at block {header.Number}, parent step: {parentStep} at block {parent.Number}. " +
                                                   $"CurrentValidators [{(string.Join(", ", validators.AsEnumerable()))}");

                ISet<Address> reported = new HashSet<Address>();
                for (ulong step = parentStep.Value + 1; step < headerStep.Value; step++)
                {
                    Address? skippedValidator = validators.GetItemRoundRobin(step);
                    if (skippedValidator is not null)
                    {
                        if (skippedValidator != ValidatorContract.NodeAddress)
                        {
                            if (!reported.Add(skippedValidator))
                            {
                                break;
                            }

                            ReportBenign(skippedValidator, header.Number, IReportingValidator.BenignCause.SkippedStep);
                            if (_logger.IsDebug) _logger.Debug($"Found skipped step {step} by author {skippedValidator}, actual author {header.Beneficiary} at block {header.Number}.");
                        }
                        else
                        {
                            if (_logger.IsDebug) _logger.Debug($"Found skipped step {step} by self {skippedValidator}, actual author {header.Beneficiary} at block {header.Number}. Not self-reporting.");
                        }
                    }
                }
            }
        }

        public Address[]? Validators => _contractValidator.Validators;

        public void OnBlockProcessingStart(Block block, ProcessingOptions options = ProcessingOptions.None) => _contractValidator.OnBlockProcessingStart(block, options);

        public void OnBlockProcessingEnd(Block block, TxReceipt[] receipts, ProcessingOptions options = ProcessingOptions.None)
        {
            _contractValidator.OnBlockProcessingEnd(block, receipts, options);
            if (!_contractValidator.ForSealing)
            {
                BlockHeader? parentHeader = _contractValidator.BlockTree.FindParentHeader(block.Header, BlockTreeLookupOptions.None);
                if (parentHeader is not null)
                {
                    ResendPersistedReports(parentHeader);
                }
            }
        }
    }
}
