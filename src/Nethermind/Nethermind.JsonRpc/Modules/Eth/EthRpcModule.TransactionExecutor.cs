// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Facade;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Modules.Eth.GasPrice;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.Eip2930;

namespace Nethermind.JsonRpc.Modules.Eth
{
    //General executor
    public partial class EthRpcModule
    {
        private static IReleaseSpec GetCallSpec(ISpecProvider provider, BlockHeader header, BlockOverride? overrides)
        {
            // Preserve ApplyTo's overflow check even with an uncapped RPC gas limit.
            if (overrides?.GasLimit > long.MaxValue) return provider.GetSpec(overrides.ApplyTo(header));
            return provider.GetSpec(overrides?.Number ?? header.Number, overrides?.Time ?? header.Timestamp);
        }

        // Single call executor
        private abstract class TxExecutor<TResult>(IBlockchainBridge blockchainBridge, IBlockFinder blockFinder, IJsonRpcConfig rpcConfig, ISpecProvider specProvider)
        {
            protected readonly IBlockchainBridge _blockchainBridge = blockchainBridge;
            protected readonly IBlockFinder _blockFinder = blockFinder;
            protected readonly IJsonRpcConfig _rpcConfig = rpcConfig;
            protected bool NoBaseFee { get; private set; }
            private BlockOverride? _blockOverride;
            private CancellationToken _cancellationToken;
            public void ClearRequest()
            {
                _blockOverride = null;
                _cancellationToken = default;
                NoBaseFee = false;
            }

            protected BlockOverride? BlockOverride => _blockOverride;
            protected UInt256? BlobBaseFeeOverride => _blockOverride?.BlobBaseFee;

            protected BlockOverride? BlockOverrideForExecution =>
                !NoBaseFee || _blockOverride?.BaseFeePerGas is null
                    ? _blockOverride
                    : _blockOverride.WithBaseFee(UInt256.Zero);

            /// <summary>Whether a fee cap below the priority fee is rejected as input rather than left to execution.</summary>
            protected virtual bool ValidatesFeeCapOrder => true;

            /// <summary>
            /// Whether a zero blob fee cap is taken as an omitted one, as a call takes it, rather than rejected, as for a
            /// transaction to send.
            /// </summary>
            protected virtual bool AcceptsZeroBlobFeeCap => true;

            /// <summary>
            /// Whether the call is rejected for a field the fork it runs in lacks; a transaction to build is estimated
            /// as a call without this check.
            /// </summary>
            public bool ChecksFork { private get; init; } = true;

            protected virtual Result<Transaction> Prepare(TransactionForRpc call, IReleaseSpec spec)
            {
                if (AcceptsZeroBlobFeeCap)
                    call = BlobTransactionForRpc.WithZeroBlobFeeCapOmitted(call);

                ulong? suppliedNonce = null;
                FrameTransactionForRpc? restore = null;
                if (call is FrameTransactionForRpc { MaxFee: null, NonceKeys: null or { Length: 0 }, Nonce: not null } stateNonceCall && spec.IsEip8250Enabled)
                {
                    suppliedNonce = stateNonceCall.Nonce;
                    restore = stateNonceCall;
                    stateNonceCall.Nonce = null;
                }

                Result<Transaction> result;
                try
                {
                    result = call.ToCallTransaction(spec, _rpcConfig.GasCap, validateFeeCapOrder: ValidatesFeeCapOrder, checksFork: ChecksFork);
                }
                finally
                {
                    if (restore is not null) restore.Nonce = suppliedNonce;
                }

                if (result.IsError) return result;

                Transaction tx = result.Data;
                if ((tx.AccessList is not null && !spec.UseTxAccessLists) || (tx.AuthorizationList is not null && !spec.IsAuthorizationListEnabled))
                    return TxErrorMessages.InvalidTxType(spec.Name);

                tx.ChainId = _blockchainBridge.GetChainId();
                return tx;
            }

            private ResultWrapper<TResult> Execute(BlockHeader header, Transaction tx, FrameTransactionForRpc? frameRequest, Dictionary<Address, AccountOverride>? stateOverride, CancellationToken token) =>
                // The block override is applied later, inside the bridge, after the read-only state scope is opened
                // on this (base) header — so the overridden block number does not leak into state selection.
                ExecuteTx(header, tx, frameRequest, stateOverride, token);

            public virtual ResultWrapper<TResult> Execute(
                TransactionForRpc transactionCall,
                BlockParameter? blockParameter,
                Dictionary<Address, AccountOverride>? stateOverride = null,
                SearchResult<BlockHeader>? searchResult = null)
            {
                NoBaseFee = !transactionCall.ShouldSetBaseFee();

                searchResult ??= _blockFinder.SearchForHeader(blockParameter);
                if (searchResult.Value.IsError) return ResultWrapper<TResult>.Fail(searchResult.Value);

                BlockHeader header = searchResult.Value.Object!;
                if (!_blockchainBridge.HasStateForBlock(header))
                {
                    return ResultWrapper<TResult>.Fail($"No state available for block {header.ToString(BlockHeader.Format.FullHashAndNumber)}", ErrorCodes.ResourceUnavailable);
                }

                // As in Geth, overrides are validated before the call's fee fields.
                if (BlockchainBridge.GetUnsupportedBlockOverrideError(_blockOverride) is { } blockOverrideError)
                    return ResultWrapper<TResult>.Fail(blockOverrideError, ErrorCodes.InvalidParams);
                IReleaseSpec spec = GetCallSpec(specProvider, header, _blockOverride);
                if (StateOverrideValidation.GetError(stateOverride, spec) is { } overrideError)
                    return ResultWrapper<TResult>.Fail(overrideError.Message, overrideError.Code);

                Result<Transaction> prepareResult = Prepare(transactionCall, spec);
                return !prepareResult.Success(out Transaction? data, out string? error)
                    ? ResultWrapper<TResult>.Fail(error, ErrorCodes.InvalidInput)
                    : Execute(header, data, transactionCall as FrameTransactionForRpc, stateOverride, _cancellationToken);
            }

            public ResultWrapper<TResult> ExecuteTx(TransactionForRpc transactionCall, BlockParameter? blockParameter, Dictionary<Address, AccountOverride>? stateOverride = null,
                BlockOverride? blockOverride = null, CancellationToken cancellationToken = default, SearchResult<BlockHeader>? searchResult = null)
            {
                ulong gasCap = _rpcConfig.GasCap.EffectiveGasCap();
                if (blockOverride?.GasLimit > gasCap)
                    return ResultWrapper<TResult>.Fail($"GasLimit value is too large, max value {gasCap}", ErrorCodes.InvalidInput);
                _blockOverride = blockOverride;
                _cancellationToken = cancellationToken;
                return Execute(transactionCall, blockParameter, stateOverride, searchResult);
            }

            protected abstract ResultWrapper<TResult> ExecuteTx(BlockHeader header, Transaction tx, FrameTransactionForRpc? frameRequest, Dictionary<Address, AccountOverride>? stateOverride, CancellationToken token);

            protected ResultWrapper<TResult> CreateResultWrapper(bool inputError, string? errorMessage, TResult? bodyData, bool executionReverted, byte[]? executionRevertedReason)
            {
                if (inputError || errorMessage is not null)
                {
                    if (executionReverted)
                    {
                        string revertMessage = TransactionSubstate.BuildRevertMessage(executionRevertedReason, errorMessage);

                        return ResultWrapper<TResult, string>.Fail(revertMessage, ErrorCodes.ExecutionReverted, (executionRevertedReason ?? []).ToHexString(true));
                    }

                    return bodyData is null
                        ? ResultWrapper<TResult>.Fail(errorMessage ?? "", ErrorCodes.InvalidInput)
                        : ResultWrapper<TResult>.Fail(errorMessage ?? "", ErrorCodes.InvalidInput, bodyData);
                }

                return ResultWrapper<TResult>.Success(bodyData!);
            }
        }

        private class CallTxExecutor(IBlockchainBridge blockchainBridge, IBlockFinder blockFinder, IJsonRpcConfig rpcConfig, ISpecProvider specProvider)
            : TxExecutor<HexBytes>(blockchainBridge, blockFinder, rpcConfig, specProvider)
        {
            protected override bool ValidatesFeeCapOrder => false;

            protected override ResultWrapper<HexBytes> ExecuteTx(BlockHeader header, Transaction tx, FrameTransactionForRpc? frameRequest, Dictionary<Address, AccountOverride>? stateOverride, CancellationToken token)
            {
                CallOutput result = _blockchainBridge.Call(header, tx, stateOverride, BlobBaseFeeOverride, BlockOverrideForExecution, NoBaseFee, token, frameRequest);

                if (!result.ExecutionReverted && result.Error is not null)
                {
                    string message = result.InputError
                        ? ErrorWrapper.EthCall(result.Error, tx.GasLimit)
                        : result.Error;
                    return ResultWrapper<HexBytes>.Fail(message, ErrorCodes.ExecutionError);
                }

                HexBytes outputData = result.OutputData is null ? default : new HexBytes(result.OutputData);
                return CreateResultWrapper(result.InputError, result.Error, outputData, result.ExecutionReverted, result.OutputData);
            }
        }

        private class EstimateGasTxExecutor(IBlockchainBridge blockchainBridge, IBlockFinder blockFinder, IJsonRpcConfig rpcConfig, ISpecProvider specProvider)
            : TxExecutor<UInt256?>(blockchainBridge, blockFinder, rpcConfig, specProvider)
        {
            private readonly int _errorMargin = rpcConfig.EstimateErrorMargin;

            protected override bool ValidatesFeeCapOrder => false;

            public override ResultWrapper<UInt256?> Execute(
                TransactionForRpc transactionCall,
                BlockParameter? blockParameter,
                Dictionary<Address, AccountOverride>? stateOverride = null,
                SearchResult<BlockHeader>? searchResult = null)
            {
                // Match Geth: eth_estimateGas treats gas: 0x0 the same as an omitted gas field and
                // bounds the binary search by blockGasLimit (then caps at gasCap inside ToTransaction).
                if (!transactionCall.Gas.IsGasCapped())
                {
                    if (BlockOverride?.GasLimit is not null)
                    {
                        transactionCall.Gas = BlockOverride.GasLimit.Value;
                    }
                    else
                    {
                        searchResult ??= _blockFinder.SearchForHeader(blockParameter);
                        if (!searchResult.Value.IsError)
                            transactionCall.Gas = searchResult.Value.Object!.GasLimit;
                    }
                }
                return base.Execute(transactionCall, blockParameter, stateOverride, searchResult);
            }

            protected override ResultWrapper<UInt256?> ExecuteTx(BlockHeader header, Transaction tx, FrameTransactionForRpc? frameRequest, Dictionary<Address, AccountOverride>? stateOverride, CancellationToken token)
            {
                CallOutput result = _blockchainBridge.EstimateGas(header, tx, _errorMargin, stateOverride, BlobBaseFeeOverride, BlockOverrideForExecution, _rpcConfig.GasCap ?? 0, NoBaseFee, token);

                // A transaction rejected before execution reports, as GasSpent, the gas limit it was rejected at.
                string? errorMessage = result.InputError
                    ? ErrorWrapper.EstimateGasBinarySearch(result.Error!, result.GasSpent)
                    : result.Error;

                return CreateResultWrapper(result.InputError, errorMessage, errorMessage is null ? (UInt256)result.GasSpent : null, result.ExecutionReverted, result.OutputData);
            }
        }

        private class CreateAccessListTxExecutor(IBlockchainBridge blockchainBridge, IBlockFinder blockFinder, IJsonRpcConfig rpcConfig, ISpecProvider specProvider, CreateAccessListTxExecutor.FeeDefaults feeDefaults, bool optimize)
            : TxExecutor<AccessListResultForRpc?>(blockchainBridge, blockFinder, rpcConfig, specProvider)
        {
            protected override bool ValidatesFeeCapOrder => false;

            // The fee fields follow the defaults of a transaction about to be sent, as in Geth.
            protected override bool AcceptsZeroBlobFeeCap => false;

            protected override Result<Transaction> Prepare(TransactionForRpc call, IReleaseSpec spec) =>
                feeDefaults.Error is { } feeDefaultsError ? feeDefaultsError
                : !spec.IsEip2930Enabled ? TxErrorMessages.InvalidTxType(spec.Name)
                : base.Prepare(call, spec);

            /// <summary>What filling a request's fee defaults found: the rule it broke, and a filled fee cap wider than 256 bits.</summary>
            public readonly record struct FeeDefaults(string? Error, BigInteger? FeeCapBeyond256Bits);

            /// <summary>Fills the missing half of <paramref name="call"/>'s fee pair against <paramref name="header"/>.</summary>
            /// <remarks>
            /// The fee fields follow the defaults a transaction about to be sent gets, so a malformed pair is reported
            /// with its values in hexadecimal, as the request carried them, rather than failing where the fees are
            /// applied. A request that sets one of the fee cap and priority fee after London gets the other before it
            /// is priced: a missing priority fee is the node's suggested one, and a missing fee cap is the priority fee
            /// plus twice the block's base fee. A request with no fee field at all stays unpriced, so a sender that
            /// cannot afford fees the node would pick can still get its access list. A frame request naming
            /// <c>maxFee</c> has its fee cap and gets only a missing priority fee.
            /// </remarks>
            public static FeeDefaults FillFeeDefaults(TransactionForRpc call, BlockHeader header, bool isLondon, IGasPriceOracle gasPriceOracle)
            {
                if (FeeDefaultRules.Error(call, isLondon) is { } feeDefaultsError)
                    return new FeeDefaults(feeDefaultsError, null);

                if (isLondon && call is FrameTransactionForRpc { MaxFee: not null } budgeted)
                {
                    budgeted.MaxPriorityFeePerGas ??= gasPriceOracle.GetMaxPriorityGasFeeEstimate();
                    return default;
                }

                // Before London the rules above leave no fee field to fill.
                if (!isLondon
                    || call is not EIP1559TransactionForRpc { GasPrice: null } request
                    || request.MaxFeePerGas is null == request.MaxPriorityFeePerGas is null)
                {
                    return default;
                }

                UInt256 priorityFee = request.MaxPriorityFeePerGas ??= gasPriceOracle.GetMaxPriorityGasFeeEstimate();
                if (request.MaxFeePerGas is { } feeCap)
                {
                    return new FeeDefaults(FeeDefaultRules.OrderError(feeCap, priorityFee), null);
                }

                // The fee cap is filled without a bound and applied as its low 256 bits, which then sit below the
                // priority fee; the error names the transaction with the fee cap it was filled with.
                BigInteger filledFeeCap = (BigInteger)priorityFee + (BigInteger)header.BaseFeePerGas * 2;
                request.MaxFeePerGas = (UInt256)(filledFeeCap & (BigInteger)UInt256.MaxValue);
                return filledFeeCap > (BigInteger)UInt256.MaxValue && call.GetType() == typeof(EIP1559TransactionForRpc)
                    ? new FeeDefaults(null, filledFeeCap)
                    : default;
            }

            /// <summary>The hash of an unsigned dynamic-fee <paramref name="tx"/> carrying <paramref name="feeCap"/>.</summary>
            private static Hash256 HashWithFeeCap(Transaction tx, BigInteger feeCap)
            {
                byte[] payload = RlpCodec.Write((tx, feeCap), static (ref RlpWriter writer, (Transaction Tx, BigInteger FeeCap) unsigned) =>
                    writer.WriteSequence(unsigned, static (ref RlpWriter writer, (Transaction Tx, BigInteger FeeCap) unsigned) =>
                    {
                        Transaction tx = unsigned.Tx;
                        writer.Encode(tx.ChainId ?? 0UL);
                        writer.Encode(tx.Nonce);
                        writer.Encode(tx.MaxPriorityFeePerGas);
                        writer.WriteEncoded(Rlp.Encode(unsigned.FeeCap));
                        writer.Encode(tx.GasLimit);
                        writer.Encode(tx.To);
                        writer.Encode(tx.Value);
                        writer.Encode(tx.Data.Span);
                        AccessListDecoder.Instance.Encode(ref writer, tx.AccessList ?? AccessList.Empty);
                        writer.EncodeEmptyByteArray();
                        writer.EncodeEmptyByteArray();
                        writer.EncodeEmptyByteArray();
                    }));
                return Keccak.Compute([(byte)TxType.EIP1559, .. payload]);
            }

            protected override ResultWrapper<AccessListResultForRpc?> ExecuteTx(BlockHeader header, Transaction tx, FrameTransactionForRpc? frameRequest, Dictionary<Address, AccountOverride>? stateOverride, CancellationToken token)
            {
                CallOutput result = _blockchainBridge.CreateAccessList(header, tx, stateOverride, optimize, BlobBaseFeeOverride, NoBaseFee, token, frameRequest);

                AccessListResultForRpc rpcAccessListResult = new(
                    accessList: AccessListForRpc.FromAccessList(result.AccessList ?? tx.AccessList),
                    gasUsed: (UInt256)result.GasSpent,
                    result.Error);

                if (result.InputError && tx.SupportsFrames && !FrameTxValidation.AreFeesBelow2To128(tx))
                    return ResultWrapper<AccessListResultForRpc?>.Fail(result.Error!, ErrorCodes.InvalidInput);

                if (result.InputError)
                {
                    Hash256 txHash = feeDefaults.FeeCapBeyond256Bits is { } feeCap ? HashWithFeeCap(tx, feeCap) : tx.Hash ?? tx.CalculateHash();
                    string wrapped = ErrorWrapper.CreateAccessList(result.Error!, txHash);
                    return ResultWrapper<AccessListResultForRpc?>.Fail(wrapped, ErrorCodes.InvalidInput);
                }
                return ResultWrapper<AccessListResultForRpc?>.Success(rpcAccessListResult);
            }
        }
    }
}
