// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.TxPool;

namespace Nethermind.Consensus.Validators;

public static class InclusionListValidator
{
    public static bool IsSatisfied(Block block, IReadOnlyStateProvider state, IReleaseSpec spec, ITxValidator txValidator)
        => IsSatisfied(block, block.InclusionListTransactions, state, spec, txValidator);

    /// <summary>Checks appendability against state after transactions, before withdrawals and request system calls.</summary>
    public static bool IsSatisfied(Block block, Transaction[]? il, IReadOnlyStateProvider state, IReleaseSpec spec, ITxValidator txValidator)
        => Evaluate(block, il, state, spec, txValidator, unknownDimensions: false)!.Value;

    /// <summary>Returns null if the EIP-8037 gas dimensions lost after execution could change the verdict.</summary>
    public static bool? EvaluateFromState(Block block, IReadOnlyStateProvider state, IReleaseSpec spec, ITxValidator txValidator) =>
        Evaluate(block, block.InclusionListTransactions, state, spec, txValidator, spec.IsEip8037Enabled && block.Header.GasUsedPerDimension is null);

    private static bool? Evaluate(Block block, Transaction[]? il, IReadOnlyStateProvider state, IReleaseSpec spec, ITxValidator txValidator, bool unknownDimensions)
    {
        if (!HasRoom(block, il, spec)) return true;
        using ArrayPoolList<int> indices = SelectCandidates(block, il, spec);
        if (indices.Count == 0) return true;
        using ArrayPoolListRef<Candidate> definite = new(0);
        using ArrayPoolListRef<Candidate> possible = new(0);
        Dictionary<AddressAsKey, AccountStruct>? accounts = null;
        foreach (int i in indices.AsSpan())
        {
            Transaction tx = il[i];
            if (tx.SenderAddress is not { } sender) continue;
            bool? fits = FitsRemainingBlockGas(tx, block, spec, unknownDimensions);
            if (fits == false || !txValidator.IsWellFormed(tx, spec, block.GasLimit)) continue;
            if (UInt256.MultiplyOverflow((UInt256)tx.GasLimit, tx.MaxFeePerGas, out UInt256 cost)
                || UInt256.AddOverflow(cost, tx.Value, out cost)) continue;

            Candidate candidate = new(sender, tx.Nonce, cost);
            if (fits is null)
                possible.Add(candidate);
            else
            {
                definite.Add(candidate);
                if (definite.Count == BatchSize || accounts is null)
                {
                    if (AnyAppendable(definite.AsSpan(), state, ref accounts)) return false;
                    definite.Clear();
                }
            }
        }

        if (AnyAppendable(definite.AsSpan(), state, ref accounts)) return false;
        // Read uncertain candidates last: unavailable state for one must not obscure a definite verdict.
        return AnyAppendable(possible.AsSpan(), state, ref accounts) ? null : true;
    }

    internal static bool HasRoom(Block block, [NotNullWhen(true)] Transaction[]? il, IReleaseSpec spec)
    {
        if (il is not { Length: > 0 } || !spec.InclusionListsEnabled || block.GasUsed > block.GasLimit) return false;
        ulong minimum = spec.IsEip2780Enabled ? GasCostOf.TransactionEip2780 : GasCostOf.Transaction;
        return minimum <= block.GasLimit - block.GasUsed;
    }

    internal static ArrayPoolList<int> SelectCandidates(Block block, Transaction[] il, IReleaseSpec spec)
    {
        // The producer tries inclusion-list entries first. Consume a matching prefix without building a hash set.
        int start = block.MatchingInclusionListPrefix(il);
        Transaction[] transactions = block.Transactions;

        HashSet<Hash256>? omitted = null;
        if (start < il.Length && transactions.Length != 0)
        {
            omitted = [with(il.Length - start)];
            foreach (Transaction tx in il.AsSpan(start))
                if (tx.Hash is { } hash) omitted.Add(hash);
            foreach (Transaction tx in transactions)
            {
                if (omitted.Count == 0) break;
                if (tx.Hash is { } hash) omitted.Remove(hash);
            }
        }

        ArrayPoolList<int> candidates = new(0);
        for (int i = start; i < il.Length; i++)
        {
            Transaction tx = il[i];
            if (IsCandidate(tx, block, spec)
                && (omitted is null || tx.Hash is not { } hash || omitted.Contains(hash)))
                candidates.Add(i);
        }
        return candidates;
    }

    internal static bool IsCandidate(Transaction tx, Block block, IReleaseSpec spec) =>
        !tx.SupportsBlobs && !tx.SupportsFrames && tx.MaxFeePerGas >= block.BaseFeePerGas
        && tx.GasLimit <= (spec.IsEip8037Enabled ? block.GasLimit : block.GasLimit - block.GasUsed);

    private const int BatchSize = 64;
    private readonly record struct Candidate(Address Sender, ulong Nonce, UInt256 Cost);

    private static bool AnyAppendable(ReadOnlySpan<Candidate> candidates, IReadOnlyStateProvider state, ref Dictionary<AddressAsKey, AccountStruct>? accounts)
    {
        while (!candidates.IsEmpty)
        {
            int count = Math.Min(candidates.Length, BatchSize);
            ReadOnlySpan<Candidate> batch = candidates[..count];
            candidates = candidates[count..];
            if (count >= 4)
            {
                using ArrayPoolListRef<Address> senders = new(count);
                foreach (ref readonly Candidate candidate in batch)
                    if (accounts?.ContainsKey(candidate.Sender) != true) senders.Add(candidate.Sender);
                Span<Address> unique = BlockCachePreWarmer.SortUnique(senders.AsSpan(), default(AddressComparer));
                if (unique.Length >= 4) state.PrefetchAccounts(unique);
            }

            accounts ??= [];
            foreach (ref readonly Candidate candidate in batch)
            {
                ref AccountStruct account = ref CollectionsMarshal.GetValueRefOrAddDefault(accounts, candidate.Sender, out bool cached);
                if (!cached) state.TryGetAccount(candidate.Sender, out account);
                if (account.Nonce == candidate.Nonce && account.Balance >= candidate.Cost
                    && (!account.HasCode || state.IsDelegatedCode(account.CodeHash))) return true;
            }
        }
        return false;
    }

    private static bool? FitsRemainingBlockGas(Transaction tx, Block block, IReleaseSpec spec, bool unknownDimensions)
    {
        if (!spec.IsEip8037Enabled) return true;
        if (!Eip8037BlockGasInclusionCheck.TryGetBlockGasReservations(tx, spec, out ulong executionReservation, out ulong stateReservation))
            return false;
        (ulong execution, ulong state) = block.Header.GasUsedPerDimension ?? (block.GasUsed, block.GasUsed);
        if (Fits(execution, state)) return true;
        // EIP-8037 records max(execution, state). The most permissive bounds each put one dimension at zero.
        return unknownDimensions && (Fits(block.GasUsed, 0) || Fits(0, block.GasUsed)) ? null : false;

        bool Fits(ulong usedExecution, ulong usedState) => Eip8037BlockGasInclusionCheck.Validate(
            block.GasLimit, usedExecution, usedState, executionReservation, stateReservation) == Eip8037BlockGasInclusionCheck.Outcome.Ok;
    }
}
