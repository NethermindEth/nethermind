// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Messages;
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
using Nethermind.TxPool;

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
    private readonly IEnumerable<NativeLibraryProbe> _probes;
    private readonly TxValidator? _txValidator;
    private readonly ulong _chainId;
    private NevmBlock _block = null!;
    private BlockHeader _header = null!;
    private BlockExecutionContext _context;

    /// <summary>A placeholder of valid form for an unsigned transaction, which is checked by every rule but the signature.</summary>
    private static readonly Signature UnsignedPlaceholder = new(UInt256.One, UInt256.One, 27);

    private NevmEngine(NevmOptions options, IWorldStateScopeProvider db, IEnumerable<NativeLibraryProbe> probes)
    {
        IPrecompileProvider precompiles;
        if (options.ExtraPrecompiles is { Count: > 0 } extra)
        {
            precompiles = new ExtraPrecompileProvider(extra);
            _spec = new ExtraPrecompilesSpec(options.Spec, extra.Keys);
            probes = WithoutReplaced(probes, extra);
        }
        else
        {
            precompiles = new EthereumPrecompileProvider();
            _spec = options.Spec;
        }

        _probes = probes;
        if (FindMissingLibraries(probes, _spec) is { } missing)
        {
            throw new NativeLibraryUnavailableException(
                $"Native libraries that the precompiles of {_spec.Name} need cannot be loaded on {RuntimeInformation.RuntimeIdentifier}: " +
                $"{string.Join("; ", missing.ConvertAll(static failure => $"{failure.Probe.Library}, for {failure.Probe.UsedBy}: {failure.Error.Message}"))}",
                missing.ConvertAll(static failure => failure.Probe.Library),
                missing.Count == 1 ? missing[0].Error : new AggregateException(missing.ConvertAll(static failure => failure.Error)));
        }

        _chainId = options.ChainId;
        _txValidator = options.ValidateTransactions ? new TxValidator(options.ChainId) : null;

        ISpecProvider specProvider = new SingleReleaseSpecProvider(_spec, networkId: options.ChainId, chainId: options.ChainId);
        _state = new WorldState(db, NullLogManager.Instance);
        CacheCodeInfoRepository codeInfoRepository = new(_state, precompiles, new StaticCodeCache(options.CodeCacheSize));
        EthereumVirtualMachine vm = new(new BlockhashCallbackProvider(options.BlockhashCallback), specProvider, NullLogManager.Instance)
        {
            MissingDependencyHandler = OnMissingLibrary,
        };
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
    /// <exception cref="NativeLibraryUnavailableException">A native library that the fork's precompiles need cannot be loaded.</exception>
    public static NevmEngine Create(NevmOptions options, IWorldStateScopeProvider db) => Create(options, db, NativeLibraryProbe.DefaultProbes);

    /// <summary>Creates an engine that checks the native libraries with <paramref name="probes"/>.</summary>
    internal static NevmEngine Create(NevmOptions options, IWorldStateScopeProvider db, IEnumerable<NativeLibraryProbe> probes)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(db);
        if (options.Spec.IsEip4844Enabled || HasPointEvaluation(options.ExtraPrecompiles))
            _ = KzgPolynomialCommitments.InitializeAsync();
        return new NevmEngine(options, db, probes);
    }

    /// <summary>Runs each probe that <paramref name="spec"/> needs; returns the failed ones, or <c>null</c> when every library loads.</summary>
    private static List<(NativeLibraryProbe Probe, Exception Error)>? FindMissingLibraries(IEnumerable<NativeLibraryProbe> probes, IReleaseSpec spec)
    {
        List<(NativeLibraryProbe Probe, Exception Error)> missing = [];
        return NativeLibraryProbe.TryLoadAll(probes, spec, (probe, failure) => missing.Add((probe, failure))) ? null : missing;
    }

    /// <summary>Drops from each probe the addresses that <paramref name="extra"/> replaces, and the probes left with none.</summary>
    /// <remarks>A probe's addresses stand for its library's precompiles: replacing only those leaves a failure to load the library for
    /// the others to the call that needs it.</remarks>
    private static List<NativeLibraryProbe> WithoutReplaced(IEnumerable<NativeLibraryProbe> probes, IReadOnlyDictionary<Address, IPrecompile> extra)
    {
        List<NativeLibraryProbe> kept = [];
        foreach (NativeLibraryProbe probe in probes)
        {
            ImmutableArray<Address> addresses = probe.Addresses.RemoveAll(extra.ContainsKey);
            if (!addresses.IsEmpty)
                kept.Add(addresses.Length == probe.Addresses.Length ? probe : probe with { Addresses = addresses });
        }

        return kept;
    }

    /// <summary>Throws instead of ending the process when a precompile's native library cannot be loaded during a call.</summary>
    /// <remarks>The probes run again to name the library; none fails when it is outside their table, such as c-kzg.</remarks>
    [DoesNotReturn]
    private void OnMissingLibrary(IPrecompile precompile, Exception loadFailure)
    {
        List<(NativeLibraryProbe Probe, Exception Error)>? missing = FindMissingLibraries(_probes, _spec);
        throw new NativeLibraryUnavailableException(
            $"The {precompile.Name} precompile cannot run: a native library it needs cannot be loaded on {RuntimeInformation.RuntimeIdentifier}. " +
            $"Details: {loadFailure.Message}",
            missing?.ConvertAll(static failure => failure.Probe.Library) ?? [], loadFailure);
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
    /// <exception cref="NativeLibraryUnavailableException">A precompile's native library cannot be loaded; the state source is unchanged.</exception>
    public ExecutionResult Call(Transaction tx, ITxTracer? tracer = null) => Execute(tx, tracer, commit: false);

    /// <summary>Runs <paramref name="tx"/> and writes its state changes, including fees, to the state source.</summary>
    /// <remarks>
    /// <para>
    /// Unless <see cref="NevmOptions.ValidateTransactions"/> is off, the transaction first meets the stateless rules a node
    /// applies before execution: chain id, signature form, a priority fee above the fee cap, blob fields, contract
    /// creation by a blob or set-code transaction, the EIP-7825 gas limit cap, intrinsic gas and the like. A transaction
    /// that breaks one is returned as <see cref="ExecutionStatus.Invalid"/> with the node's error, and nothing runs.
    /// </para>
    /// <para>
    /// The engine never recovers the sender. A signed transaction is checked exactly as a node checks it. An unsigned one,
    /// with no <see cref="Transaction.Signature"/>, is checked by the same rules except the signature: the caller vouches
    /// for its <see cref="Transaction.SenderAddress"/>. Its chain id, when not set, is taken to be
    /// <see cref="NevmOptions.ChainId"/>; one that is set must match.
    /// </para>
    /// <para>
    /// Then the transaction is validated as the client's transaction processor does in a block: nonce, balance, fee caps
    /// against the base fees and gas limit against the block's.
    /// </para>
    /// </remarks>
    /// <param name="tx">The transaction; its <see cref="Transaction.SenderAddress"/> must be set, and the sender is not recovered from its signature.</param>
    /// <param name="tracer">An optional tracer that observes the execution.</param>
    /// <exception cref="NativeLibraryUnavailableException">A precompile's native library cannot be loaded; the state source is unchanged.</exception>
    public ExecutionResult Transact(Transaction tx, ITxTracer? tracer = null)
    {
        ArgumentNullException.ThrowIfNull(tx);
        return _txValidator is not null && Validate(_txValidator, tx) is { } error
            ? new ExecutionResult(ExecutionStatus.Invalid, 0, 0, [], [], null, error)
            : Execute(tx, tracer, commit: true);
    }

    /// <summary>The node's stateless rules for <paramref name="tx"/>; returns the first broken one, or <c>null</c>.</summary>
    private string? Validate(TxValidator validator, Transaction tx)
    {
        if (tx.Signature is not null)
            return validator.IsWellFormed(tx, _spec, _block.GasLimit).Error;

        // The placeholder's V carries no chain id, so a chain id that is set is checked here, for every transaction type.
        if (tx.ChainId is { } chainId && chainId != _chainId)
            return TxErrorMessages.InvalidTxChainId(_chainId, chainId);

        // A copy with a placeholder signature of valid form, so that every other rule runs as for a signed transaction.
        // The intrinsic gas is not memoized on the copy, which the processor never sees.
        Transaction view = new();
        tx.CopyTo(view);
        view.Signature = UnsignedPlaceholder;
        view.ChainId ??= _chainId;
        return validator.IsWellFormed(view, _spec, _block.GasLimit, TxValidationOptions.SkipIntrinsicGasMemo).Error;
    }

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
