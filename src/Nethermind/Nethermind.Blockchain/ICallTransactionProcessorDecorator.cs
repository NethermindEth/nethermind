// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Evm.TransactionProcessing;

namespace Nethermind.Blockchain;

/// <summary>The kinds of RPC call, built from call arguments, that an <see cref="ICallTransactionProcessorDecorator"/> can wrap.</summary>
[Flags]
public enum RpcCallKind
{
    None = 0,
    /// <summary><c>eth_call</c>.</summary>
    Call = 1,
    /// <summary><c>eth_createAccessList</c>.</summary>
    CreateAccessList = 2,
    /// <summary>
    /// <c>eth_estimateGas</c>, and the gas that <c>eth_fillTransaction</c> and <c>eth_sendTransaction</c> fill in when a
    /// request leaves it out.
    /// </summary>
    /// <remarks>
    /// A priced estimate caps the gas it searches at what the sender's balance pays for. As in geth, a plain transfer first
    /// runs once at 21,000 gas outside that cap and relies on that run's own balance check, so a wrapped run that charges
    /// no fee returns 21,000 for it even when the sender cannot pay for that much gas.
    /// </remarks>
    EstimateGas = 4,
    /// <summary>
    /// <c>debug_traceCall</c>, <c>debug_traceCallMany</c> when none of its bundles carries its own override, <c>trace_call</c>
    /// and <c>trace_callMany</c>.
    /// </summary>
    TraceCall = 8,
}

/// <summary>Wraps the transaction processor that the RPC calls of the kinds in <see cref="AppliesTo"/> run on.</summary>
/// <remarks>
/// A chain registers one to give those calls rules of its own, such as running them without charging fees, by composing
/// them around its transaction processor. The default <see cref="NullCallTransactionProcessorDecorator"/> wraps no call.
/// <para>
/// Only the calls of those kinds run on the wrapper, with every run they make: the rerun that names an exceptional halt
/// and each run of a gas estimate or access-list search. The wrapper receives the block execution context before it runs
/// a call. The mined transactions replayed ahead of a <c>debug_traceCall</c> at a <c>txIndex</c> and the frame gas
/// filled in for an EIP-8141 transaction run unwrapped.
/// </para>
/// </remarks>
public interface ICallTransactionProcessorDecorator
{
    /// <summary>The kinds of call the decorator wraps.</summary>
    RpcCallKind AppliesTo { get; }

    /// <summary>Returns the processor that runs a call in place of <paramref name="processor"/>.</summary>
    /// <param name="processor">
    /// The processor of the call's processing scope. The scope may have wrapped the chain's processor in decorators of its
    /// own, so it need not be the chain's processor type.
    /// </param>
    /// <remarks>The returned processor runs one call at a time and may be kept for later calls of the same kind.</remarks>
    ITransactionProcessor Decorate(ITransactionProcessor processor);
}

/// <summary>Wraps no call, so every call runs on the processor of its scope.</summary>
public sealed class NullCallTransactionProcessorDecorator : ICallTransactionProcessorDecorator
{
    public static NullCallTransactionProcessorDecorator Instance { get; } = new();

    private NullCallTransactionProcessorDecorator() { }

    public RpcCallKind AppliesTo => RpcCallKind.None;

    public ITransactionProcessor Decorate(ITransactionProcessor processor) => processor;
}

public static class CallTransactionProcessorDecoratorExtensions
{
    /// <summary>Whether <paramref name="decorator"/> wraps the calls of <paramref name="kind"/>.</summary>
    public static bool Wraps(this ICallTransactionProcessorDecorator decorator, RpcCallKind kind) => (decorator.AppliesTo & kind) != 0;

    /// <summary>
    /// Returns the processor a call of <paramref name="kind"/> runs on: <paramref name="processor"/> wrapped by
    /// <paramref name="decorator"/> when it wraps that kind, otherwise <paramref name="processor"/> itself.
    /// </summary>
    public static ITransactionProcessor DecorateFor(this ICallTransactionProcessorDecorator decorator, ITransactionProcessor processor, RpcCallKind kind) =>
        decorator.Wraps(kind) ? decorator.Decorate(processor) : processor;
}
