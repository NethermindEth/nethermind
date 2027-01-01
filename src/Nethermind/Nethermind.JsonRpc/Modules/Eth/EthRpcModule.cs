// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Facade.Filters;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Find;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Facade.Simulate;
using Nethermind.Int256;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules.Eth.FeeHistory;
using Nethermind.JsonRpc.Modules.Eth.GasPrice;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.Contract.P2P;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.State.Proofs;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Trie;
using Nethermind.TxPool;
using Nethermind.Wallet;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Crypto;
using Block = Nethermind.Core.Block;
using BlockHeader = Nethermind.Core.BlockHeader;
using ResultType = Nethermind.Core.ResultType;
using Signature = Nethermind.Core.Crypto.Signature;
using Transaction = Nethermind.Core.Transaction;

namespace Nethermind.JsonRpc.Modules.Eth;

public partial class EthRpcModule(
    IJsonRpcConfig rpcConfig,
    IBlockchainBridge blockchainBridge,
    FilterStore filterStore,
    FilterManager filterManager,
    IBlockFinder blockFinder,
    IReceiptFinder receiptFinder,
    IStateReader stateReader,
    ITxPool txPool,
    ITxSender txSender,
    IWallet wallet,
    ILogManager logManager,
    ISpecProvider specProvider,
    IGasPriceOracle gasPriceOracle,
    IEthSyncingInfo ethSyncingInfo,
    IFeeHistoryOracle feeHistoryOracle,
    IProtocolsManager protocolsManager,
    IForkInfo forkInfo,
    ulong? secondsPerSlot,
    HeadBlockSignal headBlockSignal,
    IEthCapabilitiesProvider capabilitiesProvider,
    IBlockForRpcFactory blockForRpcFactory,
    IBlockTimestampMsProvider blockTimestampMsProvider,
    HashesOnlyBlockReader? hashesOnlyBlockReader = null,
    IReceiptFinder? storedReceiptFinder = null) : IEthRpcModule
{
    public const int GetProofStorageKeyLimit = 1024;
    public const int MaxGetStorageSlots = StorageValuesRequest.MaxSlots;
    private const string UnknownAccount = "unknown account";
    private const string FromIsNotSigner = "from does not match the signer";
    protected readonly Encoding _messageEncoding = Encoding.UTF8;
    protected readonly IJsonRpcConfig _rpcConfig = rpcConfig ?? throw new ArgumentNullException(nameof(rpcConfig));
    protected readonly IBlockchainBridge _blockchainBridge = blockchainBridge ?? throw new ArgumentNullException(nameof(blockchainBridge));
    protected readonly IBlockFinder _blockFinder = blockFinder ?? throw new ArgumentNullException(nameof(blockFinder));
    protected readonly IReceiptFinder _receiptFinder = receiptFinder ?? throw new ArgumentNullException(nameof(receiptFinder));
    protected readonly IStateReader _stateReader = stateReader ?? throw new ArgumentNullException(nameof(stateReader));
    protected readonly ITxPool _txPool = txPool ?? throw new ArgumentNullException(nameof(txPool));
    protected readonly ITxSender _txSender = txSender ?? throw new ArgumentNullException(nameof(txSender));
    protected readonly IWallet _wallet = wallet ?? throw new ArgumentNullException(nameof(wallet));
    protected readonly ISpecProvider _specProvider = specProvider ?? throw new ArgumentNullException(nameof(specProvider));
    protected readonly IBlockForRpcFactory _blockForRpcFactory = blockForRpcFactory ?? throw new ArgumentNullException(nameof(blockForRpcFactory));
    protected readonly IBlockTimestampMsProvider _blockTimestampMsProvider = blockTimestampMsProvider;
    private readonly HashesOnlyBlockReader? _hashesOnlyBlockReader = hashesOnlyBlockReader;
    // Stored receipts only: a sender lookup must not drive receipt regeneration, which costs a block execution.
    private readonly IReceiptFinder? _storedReceiptFinder = storedReceiptFinder;
    protected readonly ILogger _logger = logManager.GetClassLogger<EthRpcModule>();
    private static readonly TxDecoder TxRlpDecoder = TxDecoder.Instance;
    private static readonly MempoolTxDecoder MempoolTxRlpDecoder = MempoolTxDecoder.Instance;
    protected readonly IGasPriceOracle _gasPriceOracle = gasPriceOracle ?? throw new ArgumentNullException(nameof(gasPriceOracle));
    private readonly IEthCapabilitiesProvider _capabilitiesProvider = capabilitiesProvider ?? throw new ArgumentNullException(nameof(capabilitiesProvider));
    protected readonly IEthSyncingInfo _ethSyncingInfo = ethSyncingInfo ?? throw new ArgumentNullException(nameof(ethSyncingInfo));
    protected readonly IFeeHistoryOracle _feeHistoryOracle = feeHistoryOracle ?? throw new ArgumentNullException(nameof(feeHistoryOracle));
    protected readonly IProtocolsManager _protocolsManager = protocolsManager ?? throw new ArgumentNullException(nameof(protocolsManager));
    protected readonly ulong _secondsPerSlot = secondsPerSlot ?? throw new ArgumentNullException(nameof(secondsPerSlot));
    private readonly HeadBlockSignal _headBlockSignal = headBlockSignal ?? throw new ArgumentNullException(nameof(headBlockSignal));

    /// <summary>In-flight <c>eth_sendRawTransactionSync</c> calls on this instance.</summary>
    /// <remarks>
    /// Counts node-wide only because the method is sharable: the module pool runs every such call on its single
    /// shared instance.
    /// </remarks>
    private int _syncRequests;

    private ResultWrapper<ulong>? _chainIdResponse;

    public ResultWrapper<string> eth_protocolVersion()
    {
        int highestVersion = _protocolsManager.GetHighestProtocolVersion(Protocol.Eth);
        return ResultWrapper<string>.Success(highestVersion.ToHexString());
    }

    public ResultWrapper<SyncingResult> eth_syncing() => ResultWrapper<SyncingResult>.Success(_ethSyncingInfo.GetFullInfo());

    public ResultWrapper<byte[]> eth_snapshot() => ResultWrapper<byte[]>.Fail("eth_snapshot not supported");

    public ResultWrapper<Address> eth_coinbase() => ResultWrapper<Address>.Success(Address.Zero);

    public async Task<ResultWrapper<UInt256?>> eth_gasPrice() => ResultWrapper<UInt256?>.Success(await _gasPriceOracle.GetGasPriceEstimate());

    public ResultWrapper<UInt256?> eth_blobBaseFee()
    {
        BlockHeader? head = _blockFinder.Head?.Header;
        if (head?.ExcessBlobGas is null)
        {
            return ResultWrapper<UInt256?>.Success(null);
        }

        // The next block's blob fee, from the head's blob parameters as in eth_feeHistory, also across a BPO fork (ethereum/execution-apis#1004)
        IReleaseSpec spec = _specProvider.GetSpec(head);
        ulong nextExcessBlobGas = GetNextExcessBlobGas(head, spec) ?? 0;
        if (!BlobGasCalculator.TryCalculateFeePerBlobGas(nextExcessBlobGas,
                spec.BlobBaseFeeUpdateFraction, out UInt256 feePerBlobGas))
        {
            return ResultWrapper<UInt256?>.Fail("Unable to calculate the next blob base fee");
        }
        return ResultWrapper<UInt256?>.Success(feePerBlobGas);
    }

    /// <summary>The excess blob gas of the block after <paramref name="head"/>.</summary>
    protected virtual ulong? GetNextExcessBlobGas(BlockHeader head, IReleaseSpec spec) =>
        BlobGasCalculator.CalculateExcessBlobGas(head, spec);

    public ResultWrapper<UInt256?> eth_baseFee()
    {
        BlockHeader? head = _blockFinder.Head?.Header;
        if (head is null)
        {
            return ResultWrapper<UInt256?>.Success(null);
        }

        IEip1559Spec specFor1559 = _specProvider.GetSpecFor1559(head.Number + 1);
        if (!specFor1559.IsEip1559Enabled)
        {
            return ResultWrapper<UInt256?>.Success(null);
        }

        return ResultWrapper<UInt256?>.Success(BaseFeeCalculator.Calculate(head, specFor1559));
    }

    public ResultWrapper<UInt256?> eth_maxPriorityFeePerGas()
    {
        UInt256 maxPriorityFeePerGas = _gasPriceOracle.GetMaxPriorityGasFeeEstimate();
        return ResultWrapper<UInt256?>.Success(maxPriorityFeePerGas);
    }

    public ResultWrapper<FeeHistoryResults> eth_feeHistory(ulong blockCount, BlockParameter newestBlock, double[] rewardPercentiles) => _feeHistoryOracle.GetFeeHistory(blockCount, newestBlock, rewardPercentiles);

    public ResultWrapper<IEnumerable<Address>> eth_accounts()
    {
        try
        {
            return ResultWrapper<IEnumerable<Address>>.Success(_wallet.GetAccounts());
        }
        catch (Exception)
        {
            return ResultWrapper<IEnumerable<Address>>.Fail("Error while getting key addresses from wallet.");
        }
    }

    public ResultWrapper<ulong?> eth_blockNumber()
    {
        ulong number = _blockchainBridge.HeadBlock?.Number ?? 0;
        return ResultWrapper<ulong?>.Success(number);
    }

    public ResultWrapper<UInt256?> eth_getBalance(Address address, BlockParameter? blockParameter = null)
    {
        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(blockParameter);
        if (searchResult.IsError)
        {
            return GetFailureResult<UInt256?, BlockHeader>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());
        }

        BlockHeader header = searchResult.Object!;
        if (!_blockchainBridge.HasStateForBlock(header!))
        {
            return GetStateFailureResult<UInt256?>(header);
        }

        _stateReader.TryGetAccount(header!, address, out AccountStruct account);
        return ResultWrapper<UInt256?>.Success(account.Balance);
    }

    public ResultWrapper<byte[]> eth_getStorageAt(Address address, StorageIndex positionIndex,
        BlockParameter? blockParameter = null)
    {
        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(blockParameter);
        if (searchResult.IsError)
        {
            return GetFailureResult<byte[], BlockHeader>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());
        }

        BlockHeader? header = searchResult.Object;
        if (!_blockchainBridge.HasStateForBlock(header!))
        {
            return GetStateFailureResult<byte[]>(header!);
        }

        try
        {
            _stateReader.GetStorage(header!, address, positionIndex, out UInt256 storage);
            return ResultWrapper<byte[]>.Success(storage.IsZero ? Bytes32.Zero.Unwrap() : storage.ToBigEndian());
        }
        catch (MissingTrieNodeException e) when (e.InnerException is not StateNotRetainedException)
        {
            Hash256 hash = e.Hash;
            return ResultWrapper<byte[]>.Fail($"missing trie node {hash} (path ) state {hash} is not available", ErrorCodes.ResourceNotFound);
        }
    }

    public ResultWrapper<StorageValuesResult> eth_getStorageValues(
        StorageValuesRequest requests,
        BlockParameter? blockParameter = null)
    {
        if (requests.TooManySlots)
            return TooManySlotsError();

        if (requests.Entries.Count == 0 || requests.TotalSlots == 0)
            return ResultWrapper<StorageValuesResult>.Fail("empty request", ErrorCodes.InvalidParams);

        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(blockParameter);
        if (searchResult.IsError)
            return GetFailureResult<StorageValuesResult, BlockHeader>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());

        BlockHeader header = searchResult.Object!;
        if (!_blockchainBridge.HasStateForBlock(header))
            return GetStateFailureResult<StorageValuesResult>(header);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(requests.TotalSlots * 32);
        int bufferOffset = 0;
        using ArrayPoolSpan<UInt256> storageValues = new(requests.TotalSlots);

        Dictionary<Address, Memory<byte>[]> slots = [with(requests.Entries.Count)];
        foreach (KeyValuePair<Address, UInt256[]> entry in requests.Entries)
        {
            UInt256[] slotKeys = entry.Value;
            Span<UInt256> storage = storageValues.Slice(0, slotKeys.Length);
            _stateReader.GetStorage(header, entry.Key, slotKeys, storage);
            Memory<byte>[] values = new Memory<byte>[slotKeys.Length];
            for (int i = 0; i < slotKeys.Length; i++)
            {
                Memory<byte> slot = buffer.AsMemory(bufferOffset, 32);
                storage[i].ToBigEndian(slot.Span);
                values[i] = slot;
                bufferOffset += 32;
            }
            slots[entry.Key] = values;
        }

        return ResultWrapper<StorageValuesResult>.Success(new StorageValuesResult(buffer, slots));
    }

    private static ResultWrapper<StorageValuesResult> TooManySlotsError() =>
        ResultWrapper<StorageValuesResult>.Fail($"too many slots (max {MaxGetStorageSlots})", ErrorCodes.InvalidParams);

    public virtual ResultWrapper<UInt256> eth_getTransactionCount(Address address, BlockParameter? blockParameter)
    {
        if (blockParameter == BlockParameter.Pending)
        {
            UInt256 pendingNonce = _txPool.GetLatestPendingNonce(address);
            return ResultWrapper<UInt256>.Success(pendingNonce);
        }

        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(blockParameter);
        if (searchResult.IsError)
        {
            return GetFailureResult<UInt256, BlockHeader>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());
        }

        BlockHeader header = searchResult.Object!;
        if (!_blockchainBridge.HasStateForBlock(header!))
        {
            return GetStateFailureResult<UInt256>(header);
        }

        _stateReader.TryGetAccount(header!, address, out AccountStruct account);
        return ResultWrapper<UInt256>.Success(account.Nonce);
    }

    public ResultWrapper<UInt256?> eth_getBlockTransactionCountByHash(Hash256 blockHash) =>
        eth_getBlockTransactionCountByNumber(new BlockParameter(blockHash));

    public ResultWrapper<UInt256?> eth_getBlockTransactionCountByNumber(BlockParameter blockParameter)
    {
        if (FindHashesOnlyBlock(blockParameter) is { } hashesOnly)
        {
            return ResultWrapper<UInt256?>.Success((UInt256)hashesOnly.TransactionHashes.Length);
        }

        SearchResult<Block> searchResult = _blockFinder.SearchForBlock(blockParameter);
        return searchResult.IsError
            ? GetBlockSearchErrorResult<UInt256?>(searchResult)
            : ResultWrapper<UInt256?>.Success((UInt256)searchResult.Object!.Transactions.Length);
    }

    public ResultWrapper<UInt256?> eth_getUncleCountByBlockHash(Hash256 blockHash) =>
        eth_getUncleCountByBlockNumber(new BlockParameter(blockHash));

    public ResultWrapper<UInt256?> eth_getUncleCountByBlockNumber(BlockParameter? blockParameter)
    {
        if (FindHashesOnlyBlock(blockParameter) is { } hashesOnly)
        {
            return ResultWrapper<UInt256?>.Success((UInt256)hashesOnly.Block.Uncles.Length);
        }

        SearchResult<Block> searchResult = _blockFinder.SearchForBlock(blockParameter);
        return searchResult.IsError
            ? GetBlockSearchErrorResult<UInt256?>(searchResult)
            : ResultWrapper<UInt256?>.Success((UInt256)searchResult.Object!.Uncles.Length);
    }

    private HashesOnlyBlock? FindHashesOnlyBlock(BlockParameter? blockParameter) =>
        blockParameter is null ? null : _hashesOnlyBlockReader?.Find(_blockFinder, blockParameter);

    public ResultWrapper<byte[]> eth_getCode(Address address, BlockParameter? blockParameter = null)
    {
        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(blockParameter);
        if (searchResult.IsError)
        {
            return GetFailureResult<byte[], BlockHeader>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());
        }

        BlockHeader header = searchResult.Object!;
        return !_blockchainBridge.HasStateForBlock(header!)
            ? GetStateFailureResult<byte[]>(header)
            : ResultWrapper<byte[]>.Success(
                _stateReader.TryGetAccount(header!, address, out AccountStruct account)
                    ? _stateReader.GetCode(account.CodeHash)!
                    : []);
    }

    public ResultWrapper<Signature> eth_sign(Address addressData, byte[] message)
    {
        if (!_wallet.TrySignMessage(message, addressData, out Signature? sig))
            return ResultWrapper<Signature>.Fail("authentication needed: password or unlock", ErrorCodes.AccountLocked);

        if (_logger.IsTrace) _logger.Trace($"eth_sign request {addressData}, {message}, result: {sig}");
        return ResultWrapper<Signature>.Success(sig);
    }

    public virtual async Task<ResultWrapper<Hash256>> eth_sendTransaction(SignableTransactionForRpc rpcTx)
    {
        (ResultWrapper<Hash256> result, bool signatureKept) = await SignAndSendTransaction(rpcTx);
        // The wallet plays no part in a transaction sent under the signature its request brought.
        return signatureKept ? result : ReportUnknownAccountFirst(rpcTx, result);
    }

    /// <summary>
    /// A request from an account this node holds no key for fails as an unknown account whatever else is wrong
    /// with it, so the wallet is asked only once <paramref name="result"/> has failed.
    /// </summary>
    protected ResultWrapper<Hash256> ReportUnknownAccountFirst(SignableTransactionForRpc rpcTx, ResultWrapper<Hash256> result) =>
        result.Result.ResultType == ResultType.Failure && !HoldsAccount((rpcTx as LegacyTransactionForRpc)?.From ?? Address.Zero)
            ? ResultWrapper<Hash256>.Fail(UnknownAccount, ErrorCodes.InvalidInput)
            : result;

    /// <summary>
    /// Checks the fees of <paramref name="rpcTx"/> as a transaction to send and fills the fees and gas it leaves out.
    /// </summary>
    /// <returns>The error that stops the send, or null when the check and the fill pass.</returns>
    /// <remarks>
    /// A blob transaction is not filled because it is sent without a sidecar and rejected anyway.
    /// Without a supplied sidecar, fee checks still precede conversion errors.
    /// </remarks>
    protected async Task<ResultWrapper<Hash256>?> CheckAndFillSendTransaction(SignableTransactionForRpc rpcTx)
    {
        if (rpcTx.HasConflictingCalldata)
            return ResultWrapper<Hash256>.Fail(RpcTransactionErrors.DataAndInputDiffer, ErrorCodes.InvalidInput);

        if (!rpcTx.ShouldCheckFeesBeforeConversion() || _blockFinder.Head?.Header is not { } head)
            return null;

        IReleaseSpec spec = _specProvider.GetSpec(head);
        if (FeeDefaultRules.Error(rpcTx, spec.IsEip1559Enabled) is { } feeError)
            return ResultWrapper<Hash256>.Fail(feeError, ErrorCodes.InvalidInput);
        if (!rpcTx.ShouldFillDefaultsOnSend()) return null;

        return await FillFeesAndGas(rpcTx, head, spec) is { } fillError
            ? ResultWrapper<Hash256>.Fail(fillError.Error, fillError.ErrorCode)
            : null;
    }

    /// <returns>The result, and whether the request keeps the signature it brought.</returns>
    private async Task<(ResultWrapper<Hash256> Result, bool SignatureKept)> SignAndSendTransaction(SignableTransactionForRpc rpcTx)
    {
        if (await CheckAndFillSendTransaction(rpcTx) is { } sendError)
            return (sendError, false);

        // A frame transaction priced per gas buys max_gas at those prices, which only a fork can price.
        IReleaseSpec? frameSpec = rpcTx is FrameTransactionForRpc && _blockFinder.Head?.Header is { } head ? _specProvider.GetSpec(head) : null;
        Result<Transaction> txResult = rpcTx.ToValidatedTransaction(spec: frameSpec);
        if (!txResult.Success(out Transaction? tx, out string? error))
        {
            return (ResultWrapper<Hash256>.Fail(error, ErrorCodes.InvalidInput), false);
        }

        UInt256? nonce = rpcTx is LegacyTransactionForRpc legacy ? legacy.Nonce : null;

        // A frame transaction has no r/s signature: its sender is part of its payload, and r/s it carries are not used.
        bool signed = tx.Signature is not null && !tx.SupportsFrames;
        // Without a nonce the node picks one and the wallet signs for from, so the request's signature is not kept.
        if (signed && nonce is null)
            tx.Signature = null;

        bool signatureKept = signed && nonce is not null;
        // A typed transaction signs the chain id it carries, so one that keeps its signature keeps the chain id its request
        // gives: its signer is recovered over the payload it signed, and the pool answers a chain id that is not this node's.
        // A legacy transaction's recovery and validation take the chain id from its v, not from this field.
        if (!signatureKept || tx.Type == TxType.Legacy || tx.ChainId is null)
            tx.ChainId = _blockchainBridge.GetChainId();

        if (signatureKept && SendAsSigner(tx, (rpcTx as LegacyTransactionForRpc)?.From) is { } signerError)
            return (signerError, true);

        TxHandlingOptions options = nonce is null ? TxHandlingOptions.ManagedNonce : TxHandlingOptions.None;
        return (await SendTx(tx, options), signatureKept);
    }

    /// <summary>
    /// Makes the account that signed <paramref name="tx"/> its sender: every node that executes the transaction
    /// recovers its sender from the signature.
    /// </summary>
    /// <param name="from">The request's <c>from</c>, or null when it leaves it out.</param>
    /// <returns>The error that stops the send, or null when the signer is recovered and <paramref name="from"/>, if given, names it.</returns>
    /// <remarks>
    /// Where the spec does not validate chain ids, a legacy signature for another chain is accepted, and block processing
    /// recovers it over the chain id it carries; so does this. Where the spec validates them, the pool refuses such a
    /// signature, and block processing would recover another account from it. The transaction is still sent as that
    /// account, and <paramref name="from"/> may name either it or the account that made the signature over its own chain
    /// id, so the request gets the pool's answer, as the same transaction sent raw does.
    /// </remarks>
    private ResultWrapper<Hash256>? SendAsSigner(Transaction tx, Address? from)
    {
        IReleaseSpec spec = _blockFinder.Head?.Header is { } head ? _specProvider.GetSpec(head) : _specProvider.GenesisSpec;
        if (_blockchainBridge.RecoverTxSender(tx, useSignatureChainId: !spec.ValidateChainId) is not { } signer)
            return ResultWrapper<Hash256>.Fail(TxPoolErrorMessages.FailedToRecoverSender, ErrorCodes.TransactionRejected);

        if (from is not null && from != signer && from != _blockchainBridge.RecoverTxSender(tx, useSignatureChainId: true))
            return ResultWrapper<Hash256>.Fail(FromIsNotSigner, ErrorCodes.InvalidInput);

        tx.SenderAddress = signer;
        return null;
    }

    public virtual async Task<ResultWrapper<Hash256>> eth_sendRawTransaction(byte[] transaction) =>
        DecodeRawTransaction(transaction) is { } tx ? await SendTx(tx) : InvalidRawTransaction();

    /// <summary>Decodes the payload of <c>eth_sendRawTransaction</c>, or returns <c>null</c> when it is not valid transaction RLP.</summary>
    protected static MempoolTransaction? DecodeRawTransaction(byte[] transaction)
    {
        try
        {
            return MempoolTxRlpDecoder.DecodeCompleteNotNull(transaction,
                RlpBehaviors.AllowUnsigned | RlpBehaviors.SkipTypedWrapping);
        }
        catch (RlpReaderException)
        {
            return null;
        }
    }

    protected static ResultWrapper<Hash256> InvalidRawTransaction() =>
        ResultWrapper<Hash256>.Fail("Invalid RLP.", ErrorCodes.TransactionRejected, isRequestError: true);

    public virtual ResultWrapper<SignTransactionResult> eth_signTransaction(SignableTransactionForRpc rpcTx)
    {
        if (!_rpcConfig.EnableEthSignTransaction)
            return ResultWrapper<SignTransactionResult>.Fail("eth_signTransaction is disabled", ErrorCodes.MethodNotFound);

        if (rpcTx.HasConflictingCalldata)
            return ResultWrapper<SignTransactionResult>.Fail(RpcTransactionErrors.DataAndInputDiffer, ErrorCodes.InvalidInput);

        // With the signing fields present, fees are checked before the rest of the request; a request carrying
        // blobs has its sidecar checked first.
        if (rpcTx.MissingSigningField() is null
            && rpcTx.ShouldCheckFeesBeforeConversion()
            && _blockFinder.Head?.Header is { } signingHead
            && FeeDefaultRules.Error(rpcTx, _specProvider.GetSpec(signingHead).IsEip1559Enabled) is { } feeError)
        {
            return ResultWrapper<SignTransactionResult>.Fail(feeError, ErrorCodes.InvalidInput);
        }

        IReleaseSpec? frameSpec = rpcTx is FrameTransactionForRpc && _blockFinder.Head?.Header is { } frameHead ? _specProvider.GetSpec(frameHead) : null;
        Result<Transaction> txResult = rpcTx.ToSignableTransaction(frameSpec);
        if (!txResult.Success(out Transaction? tx, out string? error))
            return ResultWrapper<SignTransactionResult>.Fail(error, ErrorCodes.InvalidInput);

        ulong chainId = _blockchainBridge.GetChainId();
        tx.ChainId = chainId;

        ResultWrapper<SignTransactionResult>? feeCapError = CheckTxFeeCap(tx);
        if (feeCapError is not null)
            return feeCapError;

        ShardBlobNetworkWrapper? sidecar = null;
        if (rpcTx is BlobTransactionForRpc blobTx)
        {
            ProofVersion version = _blockFinder.Head?.Header is { } head
                ? _specProvider.GetSpec(head).BlobProofVersion
                : ProofVersion.V0;
            if (blobTx.TryAttachSidecar(tx, version, out sidecar) is { } attachError)
                return ResultWrapper<SignTransactionResult>.Fail(attachError, ErrorCodes.InvalidInput);
        }

        // The account is looked up only once the request itself is valid.
        if (!_wallet.TrySignTransaction(tx, chainId))
        {
            string signingError = HoldsAccount(tx.SenderAddress)
                ? "authentication needed: password or unlock"
                : UnknownAccount;
            return ResultWrapper<SignTransactionResult>.Fail(signingError, ErrorCodes.InvalidInput);
        }

        tx.Hash = tx.CalculateHash();

        if (_logger.IsInfo) _logger.Info($"eth_signTransaction signed tx {tx.Hash} from {tx.SenderAddress}");

        return BuildSignedResult(new MempoolTransaction(tx, sidecar));
    }

    private bool HoldsAccount(Address? address) => address is not null && _wallet.HasKey(address);

    private static TransactionForRpc ToRpcModel(Transaction tx, ShardBlobNetworkWrapper? sidecar, in TransactionForRpcContext? extraData)
    {
        TransactionForRpc model = TransactionForRpc.FromTransaction(tx, extraData);
        if (model is BlobTransactionForRpc blobModel)
        {
            blobModel.PopulateSidecar(sidecar);
        }

        return model;
    }

    private static ResultWrapper<SignTransactionResult> BuildSignedResult(MempoolTransaction tx)
    {
        ArrayPoolList<byte> buffer = tx.NetworkWrapper is null
            ? TxRlpDecoder.EncodeToArrayPoolList(tx.Transaction, RlpBehaviors.SkipTypedWrapping)
            : MempoolTxRlpDecoder.EncodeToArrayPoolList(tx, RlpBehaviors.SkipTypedWrapping);
        try
        {
            return ResultWrapper<SignTransactionResult>.Success(new SignTransactionResult
            {
                Raw = buffer,
                Tx = ToRpcModel(tx.Transaction, tx.NetworkWrapper, null)
            });
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private ResultWrapper<SignTransactionResult>? CheckTxFeeCap(Transaction tx)
    {
        ulong cap = _rpcConfig.RpcTxFeeCap;
        if (cap == 0) return null;

        // Cap covers execution gas only (maxFeePerGas * gasLimit). Blob gas (4844) is intentionally
        // excluded — keeps parity with the reference implementation.
        UInt256 perGas = tx.Type >= TxType.EIP1559 ? tx.MaxFeePerGas : tx.GasPrice;
        UInt256 capWei = cap;

        // Reject overflow as cap-exceeded: a wraparound multiplication would otherwise let huge
        // fee values silently slip through.
        bool overflow = UInt256.MultiplyOverflow(perGas, (UInt256)tx.GasLimit, out UInt256 totalFee);
        if (!overflow && totalFee <= capWei) return null;

        decimal capEth = capWei.ToDecimal(null) / (decimal)Unit.Ether;
        string message = overflow
            ? string.Create(CultureInfo.InvariantCulture, $"tx fee (overflow ether) exceeds the configured cap ({capEth:F2} ether)")
            : string.Create(CultureInfo.InvariantCulture, $"tx fee ({totalFee.ToDecimal(null) / (decimal)Unit.Ether:F2} ether) exceeds the configured cap ({capEth:F2} ether)");
        return ResultWrapper<SignTransactionResult>.Fail(message, ErrorCodes.InvalidInput);
    }

    public virtual async Task<ResultWrapper<FillTransactionResult>> eth_fillTransaction(SignableTransactionForRpc rpcTx)
    {
        BlockHeader? head = _blockFinder.Head?.Header;
        if (head is null)
            return ResultWrapper<FillTransactionResult>.Fail("No head block available", ErrorCodes.ResourceUnavailable);

        if (rpcTx.HasConflictingCalldata)
            return ResultWrapper<FillTransactionResult>.Fail(RpcTransactionErrors.DataAndInputDiffer, ErrorCodes.InvalidInput);

        IReleaseSpec spec = _specProvider.GetSpec(head);
        ulong chainId = _blockchainBridge.GetChainId();

        LegacyTransactionForRpc legacyTx = (LegacyTransactionForRpc)rpcTx;
        // A missing sender is the zero address, as in geth and as the spec leaves from optional.
        Address from = legacyTx.From ?? Address.Zero;

        // Fees are checked before the chain id, as they are when a transaction to send is filled; a request carrying
        // blobs has its sidecar checked first.
        if (rpcTx.ShouldCheckFeesBeforeConversion() && FeeDefaultRules.Error(rpcTx, spec.IsEip1559Enabled) is { } feeError)
            return ResultWrapper<FillTransactionResult>.Fail(feeError, ErrorCodes.InvalidInput);

        if (legacyTx.ChainId is { } requestedChainId && requestedChainId != chainId)
            return ResultWrapper<FillTransactionResult>.Fail(RpcTransactionErrors.InvalidChainId(chainId, requestedChainId), ErrorCodes.InvalidInput);

        legacyTx.Nonce ??= _txPool.GetLatestPendingNonce(from);

        if (await FillFeesAndGas(rpcTx, head, spec) is { } fillError)
            return ResultWrapper<FillTransactionResult>.Fail(fillError.Error, fillError.ErrorCode);

        legacyTx.ChainId ??= chainId;

        Result<Transaction> txResult = rpcTx.ToValidatedTransaction(gasCap: _rpcConfig.GasCap, spec: spec);
        if (!txResult.Success(out Transaction? tx, out string? error))
            return ResultWrapper<FillTransactionResult>.Fail(error, ErrorCodes.InvalidInput);

        tx.ChainId = chainId;

        ShardBlobNetworkWrapper? sidecar = null;
        if (rpcTx is BlobTransactionForRpc { Blobs: not null } withSidecar
            && withSidecar.TryAttachSidecar(tx, spec.BlobProofVersion, out sidecar) is { } attachError)
        {
            return ResultWrapper<FillTransactionResult>.Fail(attachError, ErrorCodes.InvalidInput);
        }

        return ResultWrapper<FillTransactionResult>.Success(new FillTransactionResult
        {
            Tx = ToRpcModel(tx, sidecar, null)
        });
    }

    /// <summary>Fills the fees and gas <paramref name="rpcTx"/> leaves out, as geth does for a transaction to build.</summary>
    /// <returns>The error that stops the fill, or null when the fill succeeds.</returns>
    private async Task<(string Error, int ErrorCode)?> FillFeesAndGas(SignableTransactionForRpc rpcTx, BlockHeader head, IReleaseSpec spec)
    {
        long externalRequest = ExternalRequest.Current;
        LegacyTransactionForRpc legacyTx = (LegacyTransactionForRpc)rpcTx;

        UInt256? blobBaseFee = head.ExcessBlobGas is { } excessBlobGas
            && BlobGasCalculator.TryCalculateFeePerBlobGas(excessBlobGas, spec.BlobBaseFeeUpdateFraction, out UInt256 feePerBlobGas)
            ? feePerBlobGas
            : null;

        // Only the defaults FillDefaults will read are estimated: an estimate can scan recent blocks or call L1.
        TxFillContext fillContext = new()
        {
            GasPrice = rpcTx is not EIP1559TransactionForRpc && legacyTx.GasPrice is null
                ? await _gasPriceOracle.GetGasPriceEstimate()
                : default,
            MaxPriorityFeePerGas = rpcTx is EIP1559TransactionForRpc { GasPrice: null, MaxPriorityFeePerGas: null }
                ? _gasPriceOracle.GetMaxPriorityGasFeeEstimate()
                : default,
            BaseFee = BaseFeeCalculator.Calculate(head, _specProvider.GetSpecFor1559(head.Number + 1)),
            BlobBaseFee = blobBaseFee,
            Spec = spec,
        };

        Result fillResult = rpcTx.FillDefaults(fillContext);
        if (!fillResult)
            return (fillResult.Error!, ErrorCodes.InvalidInput);

        // A fee cap left in place next to a filled priority fee must still cover it.
        if (rpcTx is EIP1559TransactionForRpc { MaxFeePerGas: { } filledFeeCap, MaxPriorityFeePerGas: { } filledPriorityFee }
            && FeeDefaultRules.OrderError(filledFeeCap, filledPriorityFee) is { } orderError)
        {
            return (orderError, ErrorCodes.InvalidInput);
        }

        if (rpcTx.GetSubmissionDataError() is { } dataError)
            return (dataError, ErrorCodes.InvalidInput);

        if (rpcTx is FrameTransactionForRpc frameTx && frameTx.NeedsFrameGas())
        {
            using ExternalRequest.Scope request = ExternalRequest.Enter(externalRequest);
            using RentedTimeout timeout = _rpcConfig.RentTimeout();
            Result<FrameForRpc[]> frameGasResult = FillFrameGas(frameTx, head, timeout.Token, out int errorCode, checksFork: false);
            if (!frameGasResult)
                return (frameGasResult.Error!, errorCode);
            frameTx.Frames = frameGasResult.Data;
        }

        if (rpcTx.Gas is null)
        {
            using ExternalRequest.Scope request = ExternalRequest.Enter(externalRequest);
            using RentedTimeout timeout = _rpcConfig.RentTimeout();
            // The transaction is built for a later block, so its estimate is outside the fork rule as well.
            ResultWrapper<UInt256?> gasEstimate = ExecuteWithFrameGas(
                new EstimateGasTxExecutor(_blockchainBridge, _blockFinder, _rpcConfig, _specProvider) { ChecksFork = false },
                rpcTx, BlockParameter.Latest, stateOverride: null, timeout.Token);
            if (gasEstimate.Result.ResultType != ResultType.Success)
                return (gasEstimate.Result.Error ?? "gas estimation failed", gasEstimate.ErrorCode);

            rpcTx.Gas = (ulong)gasEstimate.Data!.Value;
        }

        return null;
    }

    public async Task<ResultWrapper<ReceiptForRpc?>> eth_sendRawTransactionSync(byte[] transaction, ulong? timeoutMs = null)
    {
        int maxConcurrent = _rpcConfig.RpcTxSyncMaxConcurrentRequests;
        if (Interlocked.Increment(ref _syncRequests) > maxConcurrent && maxConcurrent > 0)
        {
            Interlocked.Decrement(ref _syncRequests);
            throw new LimitExceededException("Too many concurrent eth_sendRawTransactionSync requests.");
        }

        try
        {
            return await SendRawTransactionAndWaitForReceipt(transaction, timeoutMs);
        }
        finally
        {
            Interlocked.Decrement(ref _syncRequests);
        }
    }

    private async Task<ResultWrapper<ReceiptForRpc?>> SendRawTransactionAndWaitForReceipt(byte[] transaction, ulong? timeoutMs)
    {
        int waitMs = ResolveSyncTimeoutMs(timeoutMs);
        using CancellationTokenSource cts = new(waitMs);

        // Submit via the virtual eth_sendRawTransaction so subclass overrides
        // propagate without needing a separate sync override.
        ResultWrapper<Hash256> sendResult = await eth_sendRawTransaction(transaction);
        if (sendResult.Result.ResultType != ResultType.Success)
        {
            return ResultWrapper<ReceiptForRpc?>.Fail(sendResult.Result.Error ?? "Send failed", sendResult.ErrorCode, sendResult.IsTemporary, sendResult.IsRequestError);
        }
        Hash256 hash = sendResult.Data;

        while (true)
        {
            // Snapshot the next-head Task BEFORE the receipt check: if a head arrives between
            // the check and the await, the snapshot is already completed and the loop re-checks
            // immediately. Snapshotting after the check would miss that signal.
            Task nextHead = _headBlockSignal.NextHeadTask;

            ResultWrapper<ReceiptForRpc?> receiptResult = eth_getTransactionReceipt(hash);
            if (receiptResult.Data is not null)
            {
                return receiptResult;
            }

            try
            {
                await nextHead.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                return ResultWrapper<ReceiptForRpc?, Hash256>.Fail(
                    $"Transaction {hash} was added to the pool but not included within {waitMs}ms.",
                    ErrorCodes.TxSyncTimeout,
                    hash);
            }
        }
    }

    private int ResolveSyncTimeoutMs(ulong? requestedMs)
    {
        // Clamp >0 so a negative max can't wrap to a huge ulong and overflow back to a negative delay.
        int max = Math.Max(1, _rpcConfig.RpcTxSyncMaxTimeoutMs);
        if (requestedMs is { } req && req > 0)
        {
            return (int)Math.Min(req, (ulong)max);
        }
        int @default = _rpcConfig.RpcTxSyncDefaultTimeoutMs;
        return @default > 0 ? Math.Min(@default, max) : max;
    }

    private async Task<ResultWrapper<Hash256>> SendTx(MempoolTransaction tx,
        TxHandlingOptions txHandlingOptions = TxHandlingOptions.None)
    {
        try
        {
            (Hash256 txHash, AcceptTxResult? acceptTxResult) =
                await _txSender.SendTransaction(tx, txHandlingOptions | TxHandlingOptions.PersistentBroadcast);

            if (acceptTxResult.Equals(AcceptTxResult.Accepted))
                return ResultWrapper<Hash256>.Success(txHash);

            // A rejected transaction is the caller's error, so it is logged like a request error rather than a warning
            // per request. A result that reports the node's state rather than the transaction keeps its warning.
            return acceptTxResult.Equals(AcceptTxResult.SignFailed)
                ? ResultWrapper<Hash256>.Fail("authentication needed: password or unlock", ErrorCodes.AccountLocked)
                : ResultWrapper<Hash256>.Fail(acceptTxResult?.ToString() ?? string.Empty, ErrorCodes.TransactionRejected,
                    isRequestError: acceptTxResult is { } rejection && !IsNodeState(rejection));
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error("Failed to send transaction.", e);
            return ResultWrapper<Hash256>.Fail(e.Message, ErrorCodes.TransactionRejected);
        }
    }

    /// <summary>Whether a rejection reports this node's state, so it is not the caller's fault.</summary>
    private static bool IsNodeState(AcceptTxResult rejection) =>
        rejection.Equals(AcceptTxResult.Syncing) || rejection.Equals(AcceptTxResult.FrameSimulationDeferred);

    private CallTxExecutor? _idleCallExecutor;

    public virtual ResultWrapper<HexBytes> eth_call(SignableTransactionForRpc transactionCall, BlockParameter? blockParameter = null, Dictionary<Address, AccountOverride>? stateOverride = null, BlockOverride? blockOverride = null, CancellationToken cancellationToken = default)
    {
        CallTxExecutor executor = Interlocked.Exchange(ref _idleCallExecutor, null)
            ?? new CallTxExecutor(_blockchainBridge, _blockFinder, _rpcConfig, _specProvider);
        try
        {
            return ExecuteWithFrameGas(executor, transactionCall, blockParameter, stateOverride, cancellationToken, blockOverride);
        }
        finally
        {
            executor.ClearRequest();
            Volatile.Write(ref _idleCallExecutor, executor);
        }
    }

    public ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> eth_simulateV1(SimulatePayload<TransactionForRpc> payload, BlockParameter? blockParameter = null, CancellationToken cancellationToken = default) =>
        new SimulateTxExecutor<SimulateCallResult>(_blockchainBridge, _blockFinder, _rpcConfig, _specProvider, new SimulateBlockMutatorTracerFactory(), secondsPerSlot: _secondsPerSlot)
            .Execute(payload, blockParameter, cancellationToken: cancellationToken);

    public virtual ResultWrapper<UInt256?> eth_estimateGas(SignableTransactionForRpc transactionCall, BlockParameter? blockParameter, Dictionary<Address, AccountOverride>? stateOverride = null, BlockOverride? blockOverride = null, CancellationToken cancellationToken = default) =>
        ExecuteWithFrameGas(new EstimateGasTxExecutor(_blockchainBridge, _blockFinder, _rpcConfig, _specProvider),
            transactionCall, blockParameter, stateOverride, cancellationToken, blockOverride);

    public virtual ResultWrapper<AccessListResultForRpc?> eth_createAccessList(SignableTransactionForRpc transactionCall, BlockParameter? blockParameter = null, Dictionary<Address, AccountOverride>? stateOverride = null, bool optimize = true, CancellationToken cancellationToken = default)
    {
        // The fees are filled once, against the header the call then runs on, before anything prices the request.
        SearchResult<BlockHeader> search = _blockFinder.SearchForHeader(blockParameter);
        CreateAccessListTxExecutor.FeeDefaults feeDefaults = search.IsError
            ? default
            : CreateAccessListTxExecutor.FillFeeDefaults(transactionCall, search.Object!, _specProvider.GetSpec(search.Object!).IsEip1559Enabled, _gasPriceOracle);
        CreateAccessListTxExecutor executor = new(_blockchainBridge, _blockFinder, _rpcConfig, _specProvider, feeDefaults, optimize);

        // A request whose fees are rejected gets that error as it would with explicit frame limits.
        return feeDefaults.Error is null
            ? ExecuteWithFrameGas(executor, transactionCall, blockParameter, stateOverride, cancellationToken, searchResult: search)
            : executor.ExecuteTx(transactionCall, blockParameter, stateOverride, cancellationToken: cancellationToken, searchResult: search);
    }

    public ResultWrapper<BlockForRpc?> eth_getBlockByHash(Hash256 blockHash, bool returnFullTransactionObjects) => GetBlock(new BlockParameter(blockHash), returnFullTransactionObjects);

    public ResultWrapper<BlockForRpc?> eth_getBlockByNumber(BlockParameter blockParameter,
        bool returnFullTransactionObjects) => GetBlock(blockParameter, returnFullTransactionObjects);

    protected virtual ResultWrapper<BlockForRpc?> GetBlock(BlockParameter blockParameter, bool returnFullTransactionObjects)
    {
        // The default models are written straight from the block; a pending block's are changed after they are built.
        BlockForRpcFactory? directFactory = _blockForRpcFactory is BlockForRpcFactory { BuildsDefaultModels: true } factory && blockParameter.Type != BlockParameterType.Pending
            ? factory
            : null;

        if (!returnFullTransactionObjects && _hashesOnlyBlockReader?.Find(_blockFinder, blockParameter) is { } hashesOnly)
        {
            if (directFactory is not null)
            {
                return DirectBlockResult.Create(hashesOnly.Block, fullTransactions: false, _specProvider, directFactory, hashesOnly.TransactionHashes);
            }

            BlockForRpc? hashesOnlyForRpc = _blockForRpcFactory.Create(hashesOnly.Block, includeFullTransactionData: false, _specProvider, skipTxs: true);
            hashesOnlyForRpc?.Transactions = BlockTransactions.FromHashes(hashesOnly.TransactionHashes);
            return ResultWrapper<BlockForRpc?>.Success(hashesOnlyForRpc);
        }

        SearchResult<Block> searchResult = _blockFinder.SearchForBlock(blockParameter, true);
        if (searchResult.IsError)
        {
            return GetBlockSearchErrorResult<BlockForRpc?>(searchResult);
        }

        Block block = searchResult.Object!;
        if (returnFullTransactionObjects && block is not null)
        {
            _blockchainBridge.RecoverTxSenders(block);
        }

        if (block is null)
        {
            return ResultWrapper<BlockForRpc?>.Success(null);
        }

        if (directFactory is not null)
        {
            return DirectBlockResult.Create(block, returnFullTransactionObjects, _specProvider, directFactory);
        }

        BlockForRpc? blockForRpc = _blockForRpcFactory.Create(block, returnFullTransactionObjects, _specProvider);
        if (blockForRpc is null)
        {
            return ResultWrapper<BlockForRpc?>.Success(null);
        }

        if (blockParameter.Type == BlockParameterType.Pending)
        {
            blockForRpc.Hash = null;
            blockForRpc.Nonce = null;
            blockForRpc.Miner = null;
        }

        return ResultWrapper<BlockForRpc?>.Success(blockForRpc);
    }

    public ResultWrapper<BlockHeaderForRpc?> eth_getHeaderByHash(Hash256 blockHash)
        => GetHeader(new BlockParameter(blockHash));

    public ResultWrapper<BlockHeaderForRpc?> eth_getHeaderByNumber(BlockParameter blockParameter)
        => GetHeader(blockParameter);

    private ResultWrapper<BlockHeaderForRpc?> GetHeader(BlockParameter blockParameter)
    {
        // The pending tag returns null as proposed in ethereum/execution-apis#877; the block methods
        // keep their partially-nulled pending object, which that spec does not cover.
        if (blockParameter.Type == BlockParameterType.Pending)
        {
            return ResultWrapper<BlockHeaderForRpc?>.Success(null);
        }

        // SearchForHeader avoids loading the block body — header endpoints don't need transactions/uncles.
        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(blockParameter);
        if (searchResult.IsError)
        {
            return ResultWrapper<BlockHeaderForRpc?>.Success(null);
        }

        return ResultWrapper<BlockHeaderForRpc?>.Success(_blockForRpcFactory.CreateHeader(searchResult.Object!, _specProvider));
    }

    public virtual ResultWrapper<TransactionForRpc?> eth_getTransactionByHash(Hash256 transactionHash)
    {
        if (!_blockchainBridge.TryGetTransaction(transactionHash, out TransactionLookupResult? transactionResult, checkTxnPool: true))
        {
            return ResultWrapper<TransactionForRpc?>.Success(null);
        }

        Transaction transaction = transactionResult.Value.Transaction!;
        RecoverTxSenderIfNeeded(transaction);
        if (_logger.IsTrace) _logger.Trace($"eth_getTransactionByHash request {transactionHash}, result: {transaction.Hash}");
        return BuildTransactionResult(transaction, transactionResult.Value.NetworkWrapper, transactionResult.Value.ExtraData);
    }

    // The execution-apis spec does not define sidecar fields for a transaction lookup; they are filled only for a pending blob transaction.
    private static ResultWrapper<TransactionForRpc?> BuildTransactionResult(Transaction transaction, ShardBlobNetworkWrapper? sidecar, in TransactionForRpcContext extraData) =>
        sidecar is null && BlockJsonWriter.IsWrittenDirectly(transaction.Type)
            ? new DirectTransactionResult(transaction, extraData)
            : ResultWrapper<TransactionForRpc?>.Success(ToRpcModel(transaction, sidecar, extraData));

    public ResultWrapper<ArrayPoolList<byte>?> eth_getRawTransactionByHash(Hash256 transactionHash)
    {
        if (!_blockchainBridge.TryGetTransaction(transactionHash, out TransactionLookupResult? transactionResult, checkTxnPool: true))
        {
            return ResultWrapper<ArrayPoolList<byte>?>.Success(null);
        }

        Transaction transaction = transactionResult.Value.Transaction!;
        ShardBlobNetworkWrapper? networkWrapper = transactionResult.Value.NetworkWrapper;
        // A mined transaction is served in its canonical form, a pending one that carries a sidecar in its mempool form.
        return ResultWrapper<ArrayPoolList<byte>?>.Success(networkWrapper is null
            ? TxRlpDecoder.EncodeToArrayPoolList(transaction, RlpBehaviors.SkipTypedWrapping)
            : MempoolTxRlpDecoder.EncodeToArrayPoolList(new MempoolTransaction(transaction, networkWrapper), RlpBehaviors.SkipTypedWrapping));
    }

    public virtual ResultWrapper<TransactionForRpc[]> eth_pendingTransactions()
    {
        MempoolTransaction[] transactions = _txPool.GetPendingTransactions();
        TransactionForRpc[] transactionsModels = new TransactionForRpc[transactions.Length];
        TransactionForRpcContext extraData = TransactionForRpcContext.ForPending(_specProvider, _blockFinder.Head?.Header, _secondsPerSlot);
        for (int i = 0; i < transactions.Length; i++)
        {
            Transaction transaction = transactions[i].Transaction;
            RecoverTxSenderIfNeeded(transaction);
            transactionsModels[i] = TransactionForRpc.FromTransaction(transaction, extraData);
            transactionsModels[i].BlockHash = Keccak.Zero;
        }

        if (_logger.IsTrace) _logger.Trace($"eth_pendingTransactions request, result: {transactionsModels.Length}");
        return ResultWrapper<TransactionForRpc[]>.Success(transactionsModels);
    }

    public ResultWrapper<TransactionForRpc?> eth_getTransactionByBlockHashAndIndex(Hash256 blockHash, UInt256 positionIndex)
    {
        ResultWrapper<TransactionForRpc?> result = GetTransactionByBlockAndIndex(new BlockParameter(blockHash), positionIndex);
        if (_logger.IsTrace && result.Result.ResultType == ResultType.Success) _logger.Trace($"eth_getTransactionByBlockHashAndIndex request {blockHash}, index: {positionIndex}, result: {result.Data?.Hash}");
        return result;
    }

    public ResultWrapper<TransactionForRpc?> eth_getTransactionByBlockNumberAndIndex(BlockParameter blockParameter, UInt256 positionIndex)
    {
        ResultWrapper<TransactionForRpc?> result = GetTransactionByBlockAndIndex(blockParameter, positionIndex);
        if (_logger.IsTrace && result.Result.ResultType == ResultType.Success) _logger.Trace($"eth_getTransactionByBlockNumberAndIndex request {blockParameter}, index: {positionIndex}, result: {result.Data?.Hash}");
        return result;
    }

    public ResultWrapper<TransactionForRpc?> eth_getTransactionBySenderAndNonce(Address sender, ulong nonce)
    {
        // Read before the head: a block becomes the head before its transactions leave the pool, so a transaction this
        // read misses because it was just included has its nonce used at the head read next.
        _txPool.TryGetPendingTransaction(sender, nonce, out MempoolTransaction? pending);

        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(BlockParameter.Latest);
        if (searchResult.IsError)
        {
            return GetFailureResult<TransactionForRpc?, BlockHeader>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());
        }

        BlockHeader head = searchResult.Object!;
        return IsNonceUsed(head, sender, nonce) switch
        {
            null => GetStateFailureResult<TransactionForRpc?>(head),
            true => GetMinedTransaction(sender, nonce, head),
            false when pending is null => ResultWrapper<TransactionForRpc?>.Success(null),
            false => BuildTransactionResult(pending.Transaction, pending.NetworkWrapper, TransactionForRpcContext.ForPending(_specProvider, head, _secondsPerSlot))
        };
    }

    /// <summary>Whether the account nonce of <paramref name="sender"/> passed <paramref name="nonce"/> by the end of the block, or null when this node cannot read the account there.</summary>
    private bool? IsNonceUsed(BlockHeader header, Address sender, ulong nonce)
    {
        if (!_blockchainBridge.HasStateForBlock(header)) return null;

        try
        {
            return _stateReader.TryGetAccount(header, sender, out AccountStruct account) && account.Nonce > nonce;
        }
        catch (StateNotRetainedException)
        {
            return null;
        }
        catch (MissingTrieNodeException e)
        {
            // History kept only for some accounts has state for the block but not for this account. Any other cause can be
            // a corrupt database, which the caller's result would hide.
            if (e.InnerException is not StateNotRetainedException && _logger.IsWarn)
                _logger.Warn($"Missing trie node during {nameof(eth_getTransactionBySenderAndNonce)} at block {header.ToString(BlockHeader.Format.FullHashAndNumber)}: hash {e.Hash:hide}, path {e.Path:hide}");
            return null;
        }
    }

    /// <summary>Finds the block in which the account nonce of <paramref name="sender"/> passed <paramref name="nonce"/> and takes the transaction from it.</summary>
    /// <remarks>
    /// A block where the account cannot be read is taken as older than the one searched for, so a node that keeps only
    /// recent state still finds a recent transaction. The search can then stop above the block that used the nonce, which
    /// is why a transaction missing from the found block is absent only when the state of the parent confirms it.
    /// </remarks>
    private ResultWrapper<TransactionForRpc?> GetMinedTransaction(Address sender, ulong nonce, BlockHeader head)
    {
        BlockHeader found = head;
        BlockHeader? lastUnused = null;
        BlockHeader? missingState = null;
        ulong low = 0;
        while (low < found.Number)
        {
            ulong middle = low + (found.Number - low) / 2;
            BlockHeader? header = _blockFinder.FindHeader(middle);
            bool? isUsed = header is null ? null : IsNonceUsed(header, sender, nonce);
            if (header is not null && isUsed is true)
            {
                found = header;
                continue;
            }

            lastUnused = isUsed is null ? null : header;
            missingState = isUsed is null ? header ?? found : null;
            low = middle + 1;
        }

        // A reorg during the search mixes two branches. The parent is compared too, because a reorg updates the canonical
        // levels from the lowest up, so for a moment both the new parent and the old block are canonical.
        if (!_blockFinder.IsMainChain(found) || (lastUnused is not null && lastUnused.Hash != found.ParentHash))
        {
            return ResultWrapper<TransactionForRpc?>.Fail("Chain reorganized during the lookup", ErrorCodes.ResourceUnavailable, isTemporary: true);
        }

        SearchResult<Block> searchResult = _blockFinder.SearchForBlock(new BlockParameter(found.Hash!));
        if (searchResult.IsError)
        {
            return GetBlockSearchErrorResult<TransactionForRpc?>(searchResult);
        }

        Block block = searchResult.Object!;
        bool useSignatureChainId = !_specProvider.GetSpec(block.Header).ValidateChainId;
        for (int i = 0; i < block.Transactions.Length; i++)
        {
            Transaction transaction = block.Transactions[i];
            // The nonce of a keyed EIP-8250 transaction is a sequence of its keys, not the account nonce.
            if (transaction.Nonce != nonce || KeyedNonceManager.UsesKeyedNonce(transaction)) continue;

            // Not RecoverTxSenders: it can regenerate the receipts, which needs the state of the parent.
            transaction.SenderAddress ??= _blockchainBridge.RecoverTxSender(transaction, useSignatureChainId);
            if (transaction.SenderAddress == sender) return BuildMinedTransactionResult(block.Header, transaction, i);
        }

        // A contract creation or an EIP-7702 authorization can use the nonce without a transaction from the sender.
        return missingState is null
            ? ResultWrapper<TransactionForRpc?>.Success(null)
            : GetStateFailureResult<TransactionForRpc?>(missingState);
    }

    public ResultWrapper<ArrayPoolList<byte>?> eth_getRawTransactionByBlockHashAndIndex(Hash256 blockHash, UInt256 positionIndex)
    {
        ResultWrapper<ArrayPoolList<byte>?> result = GetRawTransactionByBlockAndIndex(new BlockParameter(blockHash), positionIndex);
        if (_logger.IsTrace && result.Result.ResultType == ResultType.Success) _logger.Trace($"eth_getRawTransactionByBlockHashAndIndex request {blockHash}, index: {positionIndex}, result length: {result.Data?.Count ?? 0}");
        return result;
    }

    public ResultWrapper<ArrayPoolList<byte>?> eth_getRawTransactionByBlockNumberAndIndex(BlockParameter blockParameter, UInt256 positionIndex)
    {
        ResultWrapper<ArrayPoolList<byte>?> result = GetRawTransactionByBlockAndIndex(blockParameter, positionIndex);
        if (_logger.IsTrace && result.Result.ResultType == ResultType.Success) _logger.Trace($"eth_getRawTransactionByBlockNumberAndIndex request {blockParameter}, index: {positionIndex}, result length: {result.Data?.Count ?? 0}");
        return result;
    }

    private ResultWrapper<ArrayPoolList<byte>?> GetRawTransactionByBlockAndIndex(BlockParameter blockParameter, UInt256 positionIndex)
    {
        if (TryGetStoredTransaction(blockParameter, positionIndex, out _, out Transaction? stored, out _))
        {
            return ResultWrapper<ArrayPoolList<byte>?>.Success(stored is null ? null : TxRlpDecoder.EncodeToArrayPoolList(stored, RlpBehaviors.SkipTypedWrapping));
        }

        SearchResult<Block> searchResult = _blockFinder.SearchForBlock(blockParameter);
        if (searchResult.IsError)
        {
            return GetBlockSearchErrorResult<ArrayPoolList<byte>?>(searchResult);
        }

        Block block = searchResult.Object!;
        if (positionIndex >= block.Transactions.Length)
        {
            return ResultWrapper<ArrayPoolList<byte>?>.Success(null);
        }

        Transaction transaction = block.Transactions[(int)positionIndex];
        // Block-stored txs never carry a sidecar (blob commitments live separately), so consensus form only.
        return ResultWrapper<ArrayPoolList<byte>?>.Success(TxRlpDecoder.EncodeToArrayPoolList(transaction, RlpBehaviors.SkipTypedWrapping));
    }

    protected virtual ResultWrapper<TransactionForRpc?> GetTransactionByBlockAndIndex(BlockParameter blockParameter, UInt256 positionIndex)
    {
        BlockHeader header;
        Transaction transaction;
        if (TryGetStoredTransaction(blockParameter, positionIndex, out BlockHeader? storedHeader, out Transaction? stored, out int transactionCount))
        {
            if (stored is null) return ResultWrapper<TransactionForRpc?>.Success(null);
            header = storedHeader!;
            transaction = stored;
        }
        else
        {
            SearchResult<Block> searchResult = _blockFinder.SearchForBlock(blockParameter);
            if (searchResult.IsError)
            {
                return GetBlockSearchErrorResult<TransactionForRpc?>(searchResult);
            }

            Block block = searchResult.Object!;
            if (positionIndex >= block.Transactions.Length)
            {
                return ResultWrapper<TransactionForRpc?>.Success(null);
            }

            header = block.Header;
            transaction = block.Transactions[(int)positionIndex];
            transactionCount = block.Transactions.Length;
        }

        transaction.SenderAddress ??= FindStoredTxSender(header, transactionCount, (int)positionIndex);
        RecoverTxSenderIfNeeded(transaction);
        return BuildMinedTransactionResult(header, transaction, (int)positionIndex);
    }

    private ResultWrapper<TransactionForRpc?> BuildMinedTransactionResult(BlockHeader header, Transaction transaction, int index)
    {
        TransactionForRpcContext extraData = new(
            chainId: _specProvider.ChainId,
            blockHash: header.Hash!,
            blockNumber: header.Number,
            txIndex: index,
            blockTimestamp: header.Timestamp,
            baseFee: header.BaseFeePerGas,
            receipt: null,
            spec: _specProvider.GetSpec(header),
            excessBlobGas: header.ExcessBlobGas,
            blockTimestampMs: _blockTimestampMsProvider.GetTimestampMs(header));
        TransactionForRpc transactionModel = TransactionForRpc.FromTransaction(transaction, extraData);
        return ResultWrapper<TransactionForRpc?>.Success(transactionModel);
    }

    public ResultWrapper<BlockForRpc?> eth_getUncleByBlockHashAndIndex(Hash256 blockHash, UInt256 positionIndex) => GetUncle(new BlockParameter(blockHash), positionIndex);

    public ResultWrapper<BlockForRpc?> eth_getUncleByBlockNumberAndIndex(BlockParameter blockParameter,
        UInt256 positionIndex) => GetUncle(blockParameter, positionIndex);

    private ResultWrapper<BlockForRpc?> GetUncle(BlockParameter blockParameter, UInt256 positionIndex)
    {
        SearchResult<Block> searchResult = _blockFinder.SearchForBlock(blockParameter);
        if (searchResult.IsError)
        {
            return GetBlockSearchErrorResult<BlockForRpc?>(searchResult);
        }

        Block block = searchResult.Object!;
        if (positionIndex >= block.Uncles.Length)
        {
            return ResultWrapper<BlockForRpc?>.Success(null);
        }

        BlockHeader uncleHeader = block.Uncles[(int)positionIndex];
        return ResultWrapper<BlockForRpc?>.Success(_blockForRpcFactory.Create(new Block(uncleHeader), false, _specProvider));
    }

    public ResultWrapper<UInt256?> eth_newFilter(Filter filter)
    {
        BlockParameter fromBlock = filter.FromBlock;
        BlockParameter toBlock = filter.ToBlock;
        return InstallFilter(() => filterStore.CreateLogFilter(fromBlock, toBlock, filter.Address, filter.Topics));
    }

    public ResultWrapper<UInt256?> eth_newBlockFilter() => InstallFilter(() => filterStore.CreateBlockFilter());

    public ResultWrapper<UInt256?> eth_newPendingTransactionFilter() => InstallFilter(() => filterStore.CreatePendingTransactionFilter());

    private ResultWrapper<UInt256?> InstallFilter(Func<FilterBase> create)
    {
        try
        {
            FilterBase filter = create();
            return filterStore.TrySaveFilter(filter, JsonRpcContext.Current?.ClientKey)
                ? ResultWrapper<UInt256?>.Success(filter.Id)
                : ResultWrapper<UInt256?>.Fail($"Filter limit of {rpcConfig.MaxFiltersPerClient} per client exceeded", ErrorCodes.LimitExceeded);
        }
        catch (FilterLimitExceededException e)
        {
            // Same code as eth_getLogs answers with when MaxLogsPerResponse is hit; the store is shared by
            // all callers, so the limit is not a rate limit on this caller.
            return ResultWrapper<UInt256?>.Fail(e.Message, ErrorCodes.LimitExceeded);
        }
    }

    public ResultWrapper<bool?> eth_uninstallFilter(UInt256 filterId) =>
        ResultWrapper<bool?>.Success(filterStore.RemoveFilter(filterId));

    public ResultWrapper<IEnumerable<object>> eth_getFilterChanges(UInt256 filterId) =>
        filterStore.GetFilter<FilterBase>(filterId) switch
        {
            null => ResultWrapper<IEnumerable<object>>.Fail(ErrorMessages.FilterNotFound, ErrorCodes.InvalidInput),
            LogFilter => ResultWrapper<IEnumerable<object>>.Success(filterManager.PollLogs(filterId)),
            PendingTransactionFilter => ResultWrapper<IEnumerable<object>>.Success(filterManager.PollPendingTransactionHashes(filterId)),
            _ => ResultWrapper<IEnumerable<object>>.Success(filterManager.PollBlockHashes(filterId))
        };

    public ResultWrapper<IEnumerable<FilterLog>> eth_getFilterLogs(UInt256 filterId)
    {
        LogFilter? logFilter = filterStore.GetFilter<LogFilter>(filterId);
        return logFilter is null
            ? ResultWrapper<IEnumerable<FilterLog>>.Fail(ErrorMessages.FilterNotFound, ErrorCodes.InvalidInput)
            : GetLogs(logFilter, logFilter.FromBlock, logFilter.ToBlock);
    }

    public ResultWrapper<IEnumerable<FilterLog>> eth_getLogs(Filter filter)
    {
        BlockParameter fromBlock = filter.FromBlock!;
        BlockParameter toBlock = filter.ToBlock!;

        LogFilter logFilter = _blockchainBridge.GetFilter(fromBlock, toBlock, filter.Address, filter.Topics);

        // ReSharper disable once ConditionIsAlwaysTrueOrFalse - can be null in tests
        if (logFilter is not null && filter is not null)
            logFilter.UseIndex = filter.UseIndex;

        return GetLogs(logFilter!, fromBlock, toBlock);
    }

    private ResultWrapper<IEnumerable<FilterLog>> GetLogs(LogFilter logFilter, BlockParameter fromBlock, BlockParameter toBlock)
    {
        ResultWrapper<IEnumerable<FilterLog>> FailWithNoHeadersSyncedYet(SearchResult<BlockHeader> blockResult)
            => GetFailureResult<IEnumerable<FilterLog>, BlockHeader>(blockResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());

        // because of lazy evaluation of enumerable, we need to do the validation here first
        CancellationTokenSource timeout = BuildTimeoutCancellationTokenSource();
        bool timeoutTransferred = false;
        try
        {
            CancellationToken cancellationToken = timeout.Token;

            if (_blockFinder.IsRangeInFuture(fromBlock, toBlock))
            {
                return ResultWrapper<IEnumerable<FilterLog>>.Fail(BlockFinderExtensions.BlockRangeInFuture, ErrorCodes.InvalidParams);
            }
            if (fromBlock.BlockNumber > toBlock.BlockNumber)
            {
                return ResultWrapper<IEnumerable<FilterLog>>.Fail("invalid block range params", ErrorCodes.InvalidParams);
            }

            SearchResult<BlockHeader> fromResult = blockFinder.SearchForHeader(fromBlock);
            if (fromResult.IsError)
            {
                return FailWithNoHeadersSyncedYet(fromResult);
            }

            cancellationToken.ThrowIfCancellationRequested();

            SearchResult<BlockHeader> toResult;
            if (fromBlock == toBlock)
            {
                toResult = fromResult;
            }
            else
            {
                toResult = blockFinder.SearchForHeader(toBlock);
                if (toResult.IsError)
                {
                    return FailWithNoHeadersSyncedYet(toResult);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            BlockHeader fromBlockHeader = fromResult.Object!;
            BlockHeader toBlockHeader = toResult.Object!;

            IEnumerable<FilterLog> filterLogs = _blockchainBridge.GetLogs(logFilter, fromBlockHeader, toBlockHeader, cancellationToken);

            return GetLogsResponse(filterLogs, timeout, out timeoutTransferred);
        }
        catch (ResourceNotFoundException e)
        {
            return GetLogsFailure(e);
        }
        finally
        {
            if (!timeoutTransferred)
            {
                JsonRpcConfigExtension.ReturnTimeoutCancellationToken(timeout);
            }
        }
    }

    // While receipts sync, the processed head can trail the synced headers, so a missing block is reported as not synced yet.
    private ResultWrapper<IEnumerable<FilterLog>> GetLogsFailure(ResourceNotFoundException e) => e is BlockNotProcessedException && !_ethSyncingInfo.SyncMode.HaveNotSyncedReceiptsYet()
        ? ResultWrapper<IEnumerable<FilterLog>>.Fail(e.Message, ErrorCodes.ResourceNotFound)
        : ResultWrapper<IEnumerable<FilterLog>>.Fail(ErrorMessages.PrunedHistoryUnavailable, ErrorCodes.PrunedHistoryUnavailable, _ethSyncingInfo.SyncMode.HaveNotSyncedReceiptsYet());

    // https://github.com/ethereum/EIPs/issues/1186
    public ResultWrapper<AccountProof> eth_getProof(Address accountAddress, StorageKeys storageKeys, BlockParameter? blockParameter, CancellationToken cancellationToken = default)
    {
        if (storageKeys.Count > GetProofStorageKeyLimit)
        {
            return ResultWrapper<AccountProof>.Fail(
                $"storageKeys: {storageKeys.Count} is over the query limit {GetProofStorageKeyLimit}.",
                ErrorCodes.InvalidParams);
        }

        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(blockParameter);
        if (searchResult.IsError)
        {
            return GetFailureResult<AccountProof, BlockHeader>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());
        }

        BlockHeader header = searchResult.Object!;

        if (!_blockchainBridge.HasStateForBlock(header!))
        {
            return _ethSyncingInfo.SyncMode.HaveNotSyncedStateYet() || !WasStatePruned(header)
                ? GetStateFailureResult<AccountProof>(header)
                : ResultWrapper<AccountProof>.Fail(ErrorMessages.PrunedHistoryUnavailable, ErrorCodes.PrunedHistoryUnavailable);
        }

        AccountProofCollector accountProofCollector = new(accountAddress, storageKeys, cancellationToken);
        _blockchainBridge.RunTreeVisitor(accountProofCollector, header!);
        return ResultWrapper<AccountProof>.Success(EchoStorageKeys(accountProofCollector.BuildResult(), storageKeys));
    }

    public ResultWrapper<ulong> eth_chainId()
    {
        ResultWrapper<ulong>? cachedResponse = Volatile.Read(ref _chainIdResponse);
        if (cachedResponse is not null)
        {
            return cachedResponse;
        }

        try
        {
            ulong chainId = _blockchainBridge.GetChainId();
            CachedChainIdResponse response = new(chainId);
            return Interlocked.CompareExchange(ref _chainIdResponse, response, null) ?? response;
        }
        catch (Exception ex)
        {
            return ResultWrapper<ulong>.Fail(ex.Message, ErrorCodes.InternalError);
        }
    }

    private sealed class CachedChainIdResponse : ResultWrapper<ulong>, IJsonRpcRawResponse
    {
        private readonly byte[] _rawResult;

        public CachedChainIdResponse(ulong chainId)
        {
            Data = chainId;
            string hexChainId = chainId.ToHexString(skipLeadingZeros: true);
            byte[] rawResult = GC.AllocateUninitializedArray<byte>(hexChainId.Length + 2);
            rawResult[0] = (byte)'"';
            Encoding.ASCII.GetBytes(hexChainId, rawResult.AsSpan(1));
            rawResult[^1] = (byte)'"';
            _rawResult = rawResult;
        }

        void IJsonRpcRawResponse.WriteRaw(IBufferWriter<byte> writer) =>
            JsonRpcResponseWriter.WriteRawSuccess(writer, _rawResult, in IdRef);
    }

    protected void RecoverTxSenderIfNeeded(Transaction transaction) => transaction.SenderAddress ??= _blockchainBridge.RecoverTxSender(transaction);

    /// <summary>Gets the transaction at <paramref name="positionIndex"/> from the stored block, decoding no other
    /// transaction. False for a pending or earliest block, or a block whose body is not stored, which the caller then
    /// searches as before, so the results and errors stay the same.</summary>
    private bool TryGetStoredTransaction(BlockParameter blockParameter, UInt256 positionIndex, out BlockHeader? header, out Transaction? transaction, out int transactionCount)
    {
        // Pending has no stored block, and the earliest header lookup throws where the block search returns null.
        header = blockParameter.Type is BlockParameterType.Pending or BlockParameterType.Earliest ? null : _blockFinder.FindHeader(blockParameter);
        if (header is null || positionIndex > int.MaxValue
            || !_blockchainBridge.TryGetStoredTransaction(header, (int)positionIndex, out transaction, out transactionCount))
        {
            transaction = null;
            transactionCount = 0;
            return false;
        }

        return true;
    }

    /// <summary>Returns the sender stored with the receipt of the block's transaction at <paramref name="index"/>, if any.</summary>
    private Address? FindStoredTxSender(BlockHeader header, int transactionCount, int index)
    {
        if (_storedReceiptFinder?.TryGetReceiptsIterator(header.Number, header.Hash!, out ReceiptsIterator iterator) is not true) return null;

        using ReceiptsIterator receipts = iterator;
        if (receipts.CountRemaining() != transactionCount) return null;

        receipts.Skip(index);
        // An absent sender decodes to the shared zero address, which a stored one never aliases.
        return receipts.TryGetNext(out TxReceiptStructRef receipt) && receipt.Sender.Bytes != Address.Zero.Bytes
            ? receipt.Sender.ToAddress()
            : null;
    }

    private ResultWrapper<IEnumerable<FilterLog>> GetLogsResponse(
        IEnumerable<FilterLog> filterLogs,
        CancellationTokenSource timeout,
        out bool timeoutTransferred)
    {
        timeoutTransferred = false;
        bool enforceLogsLimits = JsonRpcContext.Current?.IsAuthenticated != true;
        bool enforceMaxLogs = enforceLogsLimits && _rpcConfig.MaxLogsPerResponse != 0;

        if (_rpcConfig.EnableLogsStreamMode)
        {
            long? maxLogsResponseBodySize = enforceLogsLimits ? _rpcConfig.MaxLogsResponseBodySize : null;
            long? maxBatchResponseBodySize = enforceLogsLimits ? _rpcConfig.MaxBatchResponseBodySize : null;
            ResultWrapper<IEnumerable<FilterLog>> response = ResultWrapper<IEnumerable<FilterLog>>.Success(
                new LogsStreamableResult(filterLogs, _rpcConfig.MaxLogsPerResponse, enforceMaxLogs, maxLogsResponseBodySize, maxBatchResponseBodySize, timeout, _logger));
            timeoutTransferred = true;
            return response;
        }

        SerializedLogsResult logs = new(filterLogs);

        try
        {
            foreach (SerializedLogs blockLogs in FoundLogs.Serialize(filterLogs))
            {
                logs.Add(blockLogs);
                if (enforceMaxLogs && logs.Count > _rpcConfig.MaxLogsPerResponse)
                {
                    logs.Dispose();
                    return ResultWrapper<IEnumerable<FilterLog>>.Fail($"Too many logs requested. Max logs per response is {_rpcConfig.MaxLogsPerResponse}.", ErrorCodes.LimitExceeded);
                }
            }
        }
        catch
        {
            logs.Dispose();
            throw;
        }

        return ResultWrapper<IEnumerable<FilterLog>>.Success(logs);
    }

    public ResultWrapper<AccountForRpc?> eth_getAccount(Address accountAddress, BlockParameter? blockParameter)
    {
        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(blockParameter);
        if (searchResult.IsError)
        {
            return GetFailureResult<AccountForRpc?, BlockHeader>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());
        }

        BlockHeader header = searchResult.Object!;
        if (!_blockchainBridge.HasStateForBlock(header))
            return GetStateFailureResult<AccountForRpc?>(header);
        return ResultWrapper<AccountForRpc?>.Success(
            _stateReader.TryGetAccount(header, accountAddress, out AccountStruct account)
                ? new AccountForRpc(account)
                : null);
    }

    public ResultWrapper<AccountInfoForRpc?> eth_getAccountInfo(Address accountAddress, BlockParameter? blockParameter)
    {
        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(blockParameter);
        if (searchResult.IsError)
        {
            return GetFailureResult<AccountInfoForRpc?, BlockHeader>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());
        }

        BlockHeader header = searchResult.Object!;
        if (!_blockchainBridge.HasStateForBlock(header))
            return GetStateFailureResult<AccountInfoForRpc?>(header);
        return ResultWrapper<AccountInfoForRpc?>.Success(
            _stateReader.TryGetAccount(header, accountAddress, out AccountStruct account)
                ? new AccountInfoForRpc
                {
                    Balance = account.Balance,
                    Nonce = account.Nonce,
                    Code = _stateReader.GetCode(account.CodeHash) ?? []
                }
                : AccountInfoForRpc.Empty);
    }

    protected static ResultWrapper<TResult> GetFailureResult<TResult, TSearch>(SearchResult<TSearch> searchResult, bool isTemporary) where TSearch : class =>
        ResultWrapper<TResult>.Fail(searchResult, isTemporary && searchResult.ErrorCode == ErrorCodes.ResourceNotFound);

    /// <summary>
    /// Maps a failed block search for a method that answers an unknown block with <c>null</c>: history below the served
    /// floor keeps its <see cref="ErrorCodes.PrunedHistoryUnavailable"/> error, so it is not mistaken for an unknown block,
    /// and every other error is a <c>null</c> result.
    /// </summary>
    protected static ResultWrapper<TResult> GetBlockSearchErrorResult<TResult>(SearchResult<Block> searchResult) =>
        searchResult.ErrorCode == ErrorCodes.PrunedHistoryUnavailable
            ? ResultWrapper<TResult>.Fail(searchResult)
            : ResultWrapper<TResult>.Success(default!);

    /// <summary>Trims each proof key that was not sent full width, so it is echoed as a quantity.</summary>
    internal static AccountProof EchoStorageKeys(AccountProof proof, StorageKeys storageKeys)
    {
        StorageProof[] storageProofs = proof.StorageProofs;
        for (int i = 0; i < storageProofs.Length; i++)
        {
            if (!storageKeys.IsFullWidth(i))
            {
                storageProofs[i].Key = storageProofs[i].Key!.WithoutLeadingZeros().ToArray();
            }
        }

        return proof;
    }

    /// <remarks>
    /// Blocks ahead of the processed head and side-chain blocks may simply never have been processed.
    /// </remarks>
    private bool WasStatePruned(BlockHeader header) =>
        _blockFinder.Head?.Number >= header.Number && _blockFinder.IsMainChain(header);

    private ResultWrapper<TResult> GetStateFailureResult<TResult>(BlockHeader header) =>
        ResultWrapper<TResult>.Fail($"No state available for block {header.ToString(BlockHeader.Format.FullHashAndNumber)}", ErrorCodes.ResourceUnavailable, _ethSyncingInfo.SyncMode.HaveNotSyncedStateYet());

    public virtual ResultWrapper<ReceiptForRpc?> eth_getTransactionReceipt(Hash256 txHash)
    {
        (TxReceipt? receipt, ulong blockTimestamp, TxGasInfo? gasInfo, int logIndexStart, ulong? blockTimestampMs) = _blockchainBridge.GetTxReceiptInfo(txHash);
        if (receipt is null || gasInfo is null)
        {
            return GetMissingTransactionReceiptResult(txHash);
        }

        if (_logger.IsTrace) _logger.Trace($"eth_getTransactionReceipt request {txHash}, result: {txHash}");
        return new DirectReceiptResult(txHash, receipt, blockTimestamp, gasInfo.Value, logIndexStart, blockTimestampMs);
    }

    /// <summary>
    /// Answers a receipt lookup by transaction hash that has no receipt to return: the
    /// <see cref="ErrorCodes.PrunedHistoryUnavailable"/> error when the miss is pruned history as
    /// <see cref="BlockFinderExtensions.IsTransactionPruned(IBlockFinder, IReceiptFinder, Hash256)"/> decides it, otherwise a <c>null</c> result.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The error code is the one a block search returns when it misses below the floor, and the one
    /// <c>eth_getBlockReceipts</c> returns for a settled block whose receipts are missing.
    /// </para>
    /// <para>
    /// History pruning deletes bodies and receipts but leaves the transaction index to a background sweep, so an entry
    /// can outlive its block's history; with <see cref="IReceiptConfig.TxLookupLimit"/> 0 nothing removes it.
    /// </para>
    /// </remarks>
    protected ResultWrapper<ReceiptForRpc?> GetMissingTransactionReceiptResult(Hash256 txHash) =>
        _blockFinder.IsTransactionPruned(_receiptFinder, txHash)
            ? ResultWrapper<ReceiptForRpc?>.Fail(ErrorMessages.PrunedHistoryUnavailable, ErrorCodes.PrunedHistoryUnavailable)
            : ResultWrapper<ReceiptForRpc?>.Success(null);

    public virtual ResultWrapper<IEnumerable<ReceiptForRpc>?> eth_getBlockReceipts(BlockParameter blockParameter)
    {
        SearchResult<Block> searchResult = blockFinder.SearchForBlock(blockParameter);
        return searchResult switch
        {
            { IsError: true } => GetBlockSearchErrorResult<IEnumerable<ReceiptForRpc>?>(searchResult),
            _ => _receiptFinder.GetBlockReceipts(searchResult.Object!, blockFinder, _specProvider, _blockTimestampMsProvider.GetTimestampMs(searchResult.Object!.Header))
        };
    }

    /// <summary>Fails a read of the receipts of <paramref name="block"/> that are not stored, with the error <c>eth_getLogs</c> returns for the same block.</summary>
    protected internal static ResultWrapper<IEnumerable<ReceiptForRpc>?> GetMissingReceiptsResult(IBlockFinder blockFinder, Block block) =>
        LogFinder.WasPruned(blockFinder, block.Header)
            ? ResultWrapper<IEnumerable<ReceiptForRpc>?>.Fail(ErrorMessages.PrunedHistoryUnavailable, ErrorCodes.PrunedHistoryUnavailable)
            : ResultWrapper<IEnumerable<ReceiptForRpc>?>.Fail($"failed to get receipts for block #{block.Number}", ErrorCodes.ResourceNotFound);

    public ResultWrapper<JsonNode> eth_config() =>
        ResultWrapper<JsonNode>.Success(ForkConfigFactory.CreateSummary(forkInfo.GetForkActivationsSummary(_blockFinder.Head?.Header), _specProvider));

    public ResultWrapper<AccountAccessForRpc[]?> eth_getBlockAccessList(BlockParameter blockParameter)
    {
        // A pending block has no committed access list yet.
        if (blockParameter.Type == BlockParameterType.Pending)
        {
            return ResultWrapper<AccountAccessForRpc[]?>.Success(null);
        }

        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeaderWithBody(blockParameter);
        if (searchResult.IsError)
        {
            // Unknown blocks yield null per execution-apis; pruned/non-canonical failures keep their error.
            return searchResult.Error == BlockFinderExtensions.HeaderNotFound
                ? ResultWrapper<AccountAccessForRpc[]?>.Success(null)
                : ResultWrapper<AccountAccessForRpc[]?>.Fail(searchResult);
        }

        BlockHeader header = searchResult.Object!;
        if (header.BlockAccessListHash is null)
        {
            // Pre-EIP-7928 block: the resource does not exist.
            return ResultWrapper<AccountAccessForRpc[]?>.Fail("Resource not found", ErrorCodes.BlockAccessListResourceNotFound);
        }

        ReadOnlyBlockAccessList? bal = blockchainBridge.GetBlockAccessList(header.Number, header.Hash!);

        return bal is null ?
            ResultWrapper<AccountAccessForRpc[]?>.Fail(ErrorMessages.PrunedHistoryUnavailable, ErrorCodes.PrunedHistoryUnavailable)
            : ResultWrapper<AccountAccessForRpc[]?>.Success(AccountAccessForRpc.FromBlockAccessList(bal));
    }

    public ResultWrapper<EthCapabilities> eth_capabilities() =>
        ResultWrapper<EthCapabilities>.Success(_capabilitiesProvider.GetCapabilities());

    private CancellationTokenSource BuildTimeoutCancellationTokenSource() =>
        _rpcConfig.BuildTimeoutCancellationToken();
}
