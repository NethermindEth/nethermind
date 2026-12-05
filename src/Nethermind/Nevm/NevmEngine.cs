// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.State;

namespace Nevm;

/// <summary>Runs Ethereum transactions with the Nethermind EVM over a state source.</summary>
/// <remarks>
/// <para>
/// Executes single transactions with the client's transaction processor: validation, intrinsic and floor gas,
/// fee payment to <see cref="NevmBlock.Coinbase"/>, access lists, refunds and the selected fork's opcodes and
/// precompiles. It does no block-level processing: no system contracts (beacon roots, block-hash history,
/// withdrawal and consolidation requests), no withdrawals or block rewards, no receipts or blooms, and no state,
/// storage, transaction or receipt roots.
/// </para>
/// <para>
/// Not thread-safe: use one instance per thread. Instances over separate state sources are independent, so each
/// thread may run its own instance, and results returned by one instance are not changed by another; a state source
/// must not be shared between instances that run concurrently.
/// </para>
/// </remarks>
public sealed class NevmEngine
{
    private readonly WorldState _state;
    private readonly EthereumTransactionProcessor _processor;
    private readonly IReleaseSpec _spec;
    private readonly BlockBlobBaseFeeCalculator _blobBaseFee = new();
    private readonly ResultTracer _resultTracer = new();
    private NevmBlock _block = null!;
    private BlockHeader _header = null!;
    private BlockExecutionContext _context;

    private NevmEngine(NevmOptions options, IWorldStateScopeProvider db)
    {
        IPrecompileProvider precompiles;
        if (options.ExtraPrecompiles is { Count: > 0 } extra)
        {
            precompiles = new ExtraPrecompileProvider(extra);
            _spec = new ExtraPrecompilesSpec(options.Spec, extra.Keys);
        }
        else
        {
            precompiles = new EthereumPrecompileProvider();
            _spec = options.Spec;
        }

        ISpecProvider specProvider = new SingleReleaseSpecProvider(_spec, networkId: options.ChainId, chainId: options.ChainId);
        _state = new WorldState(db, NullLogManager.Instance);
        CacheCodeInfoRepository codeInfoRepository = new(_state, precompiles, new StaticCodeCache(options.CodeCacheSize));
        EthereumVirtualMachine vm = new(new BlockhashCallbackProvider(options.BlockhashCallback), specProvider, NullLogManager.Instance);
        _processor = new EthereumTransactionProcessor(_blobBaseFee, specProvider, _state, vm, codeInfoRepository, NullLogManager.Instance);
        Block = new NevmBlock();
    }

    /// <summary>Creates an engine with the chain configuration in <paramref name="options"/> over the state in <paramref name="db"/>.</summary>
    /// <param name="options">The chain id, fork and precompiles; fixed for the life of the engine.</param>
    /// <param name="db">The state source, such as an <see cref="InMemoryDb"/>; <see cref="Transact"/> writes to it.</param>
    /// <remarks>
    /// When the fork has EIP-4844, or <see cref="NevmOptions.ExtraPrecompiles"/> includes the point evaluation
    /// precompile, this starts loading the KZG trusted setup in the background, once per process; the first point
    /// evaluation waits for it.
    /// </remarks>
    /// <exception cref="ArgumentException">An address in <see cref="NevmOptions.ExtraPrecompiles"/> cannot be a precompile.</exception>
    public static NevmEngine Create(NevmOptions options, IWorldStateScopeProvider db)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(db);
        if (options.Spec.IsEip4844Enabled || HasPointEvaluation(options.ExtraPrecompiles))
            _ = KzgPolynomialCommitments.InitializeAsync();
        return new NevmEngine(options, db);
    }

    private static bool HasPointEvaluation(IReadOnlyDictionary<Address, IPrecompile>? precompiles)
    {
        if (precompiles is null) return false;
        foreach (IPrecompile precompile in precompiles.Values)
        {
            if (precompile is KzgPointEvaluationPrecompile) return true;
        }

        return false;
    }

    /// <summary>The block environment of the next transactions; defaults to a <see cref="NevmBlock"/> with its defaults.</summary>
    public NevmBlock Block
    {
        get => _block;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _block = value;
            _header = new BlockHeader(Keccak.Zero, Keccak.OfAnEmptySequenceRlp, value.Coinbase, UInt256.Zero, value.Number, value.GasLimit, value.Timestamp, [],
                blobGasUsed: 0, excessBlobGas: 0, parentBeaconBlockRoot: Keccak.Zero)
            {
                BaseFeePerGas = value.BaseFee,
                MixHash = value.PrevRandao,
                IsPostMerge = true,
                StateRoot = Keccak.EmptyTreeHash,
                SlotNumber = value.SlotNumber,
            };
            _context = BlockExecutionContext.WithPrevRandaoAndBlobBaseFee(_header, _spec, value.PrevRandao.ValueHash256, value.BlobBaseFee);
            _blobBaseFee.BlobBaseFee = value.BlobBaseFee;
        }
    }

    /// <summary>Runs <paramref name="tx"/> and discards its state changes, as <c>eth_call</c> does.</summary>
    /// <remarks>
    /// The nonce is not checked, and a transaction whose fee caps are both zero pays no gas, so the sender needs no
    /// balance for it; a priced one is charged as usual. The state source is left unchanged.
    /// </remarks>
    /// <param name="tx">The transaction; its <see cref="Transaction.SenderAddress"/> must be set, and its signature is not checked.</param>
    /// <param name="tracer">An optional tracer that observes the execution.</param>
    public ExecutionResult Call(Transaction tx, ITxTracer? tracer = null) => Execute(tx, tracer, commit: false);

    /// <summary>Runs <paramref name="tx"/> and writes its state changes, including fees, to the state source.</summary>
    /// <remarks>
    /// The transaction is validated as the client's transaction processor does in a block: nonce, balance, fee caps
    /// against the base fees and gas limit against the block's. The stateless checks a node runs before execution
    /// are not repeated: signature and chain id, a priority fee above the fee cap, blob versioned hashes and count,
    /// and the EIP-7825 transaction gas limit cap.
    /// </remarks>
    /// <param name="tx">The transaction; its <see cref="Transaction.SenderAddress"/> must be set, and its signature is not checked.</param>
    /// <param name="tracer">An optional tracer that observes the execution.</param>
    public ExecutionResult Transact(Transaction tx, ITxTracer? tracer = null) => Execute(tx, tracer, commit: true);

    private ExecutionResult Execute(Transaction tx, ITxTracer? tracer, bool commit)
    {
        ArgumentNullException.ThrowIfNull(tx);
        if (!_state.TryBeginScope(null, out IDisposable? scope))
            throw new InvalidOperationException("The state source has no state to open.");

        using (scope)
        {
            // Each transaction runs alone in its block: nothing accumulates block gas between them.
            _header.GasUsed = 0;
            _processor.SetBlockExecutionContext(in _context);
            _resultTracer.Reset();
            ITxTracer txTracer = tracer is null ? _resultTracer : new CompositeTxTracer(_resultTracer, tracer);
            TransactionResult result = commit ? _processor.Execute(tx, txTracer) : _processor.CallAndRestore(tx, txTracer);
            if (commit && result.TransactionExecuted)
            {
                // The processor commits each transaction to the journal only; flushing to the source is a block-end step.
                _state.Commit(_spec);
                _state.CommitTree(_header.Number);
            }
            return _resultTracer.ToResult(tx, result);
        }
    }
}
