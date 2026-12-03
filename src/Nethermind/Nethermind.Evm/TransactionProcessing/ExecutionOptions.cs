// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Evm.TransactionProcessing;

[Flags]
public enum ExecutionOptions
{
    /// <summary>
    /// Just accumulate the state
    /// </summary>
    None = 0,

    /// <summary>
    /// Commit the state after execution
    /// </summary>
    Commit = 1,

    /// <summary>
    /// Restore state after execution
    /// </summary>
    Restore = 2,

    /// <summary>
    /// Skip potential fail checks
    /// </summary>
    SkipValidation = 4,

    /// <summary>
    /// Marker option used by state pre-warmer
    /// </summary>
    Warmup = 8,

    /// <summary>
    /// Accumulate state without committing or restoring (block-building mode)
    /// </summary>
    BuildUp = 16,

    /// <summary>
    /// EIP-8141 mempool admission: run only the validation prefix, halting once the payer is set.
    /// </summary>
    FrameValidationPrefixOnly = 32,

    /// <summary>
    /// Asserts the caller has already verified this transaction's frame signatures against the same spec.
    /// Read only under <see cref="FrameValidationPrefixOnly"/>. Execution with <see cref="SkipValidation"/> independently allows empty signature placeholders.
    /// Some paths compare these options by exact equality, so do not OR it into another mode.
    /// </summary>
    FrameSignaturesPreValidated = 64,

    /// <summary>Frame-gas search: retain fee introspection but defer gas escrow until the final probe.
    /// Only effective together with <see cref="Restore"/>.</summary>
    FrameGasEstimation = 128,

    /// <summary>With <see cref="Warmup"/>: charge gas and value in full, so a sender that cannot pay fails the run.</summary>
    StrictWarmup = 256,

    /// <summary>With <see cref="FrameValidationPrefixOnly"/>: bound the payer by the <c>max_cost</c> execution escrows at the
    /// block's base fees, and reject a <c>max_fee</c> below <c>required_max_fee</c>, instead of the base-fee-free <c>max_fee</c>.</summary>
    FramePrefixAtBlockBaseFee = 2048,

    /// <summary>
    /// Skip the transaction gas caps, as <c>eth_call</c> and <c>debug_traceCall</c> do: all gas after the intrinsic cost
    /// is execution gas.
    /// </summary>
    /// <remarks>
    /// Neither EIP-8037's <c>TX_MAX_TOTAL_GAS_LIMIT</c> rejects the gas limit, nor EIP-7825's cap moves gas into the
    /// EIP-8037 state-gas reservoir or limits the intrinsic and floor costs.
    /// </remarks>
    SkipTxGasCaps = 512,

    /// <summary>
    /// Charge no rollup fees: on OP Stack chains neither the L1 data fee nor the operator fee is bought, refunded or paid out.
    /// Set only by RPC routes that run a call built from call arguments; op-geth likewise reserves neither fee when it
    /// buys gas for such a message.
    /// Block processing, block production, prewarming and replays of mined transactions must never set it.
    /// A processor without rollup fees ignores it. Runs with <see cref="CommitAndRestore"/> are exempt without it.
    /// </summary>
    SkipRollupFees = 1024,

    /// <summary>
    /// Skip potential fail checks and commit state after execution
    /// </summary>
    SkipValidationAndCommit = Commit | SkipValidation,

    /// <summary>
    /// Commit and later restore state also skip validation, use for CallAndRestore
    /// </summary>
    CommitAndRestore = Commit | Restore | SkipValidation
}
