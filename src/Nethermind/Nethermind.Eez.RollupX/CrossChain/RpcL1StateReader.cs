// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.JsonRpc.Client;

namespace Nethermind.Eez.CrossChain;

/// <summary>Counts the L1 reads of each simulated transaction apart.</summary>
internal interface IL1ReadBudget
{
    /// <summary>The next reads belong to a new transaction.</summary>
    void BeginTransaction();
}

/// <summary>
/// Reads the L1 state of one block over JSON-RPC by its hash (EIP-1898): accounts through <c>eth_getProof</c>, slots through
/// <c>eth_getStorageAt</c> and code through <c>eth_getCode</c>. Every answer is cached, and the reads per simulation are capped.
/// A transaction that alone reaches <paramref name="maxReadsPerTransaction"/> is poison: it would hold every slot it is in.
/// Each read waits at most <paramref name="readTimeout"/> and stops when <paramref name="token"/> is cancelled.
/// </summary>
/// <remarks>
/// The reads block the EVM thread, so the simulation runs off the node's request threads. The node must serve state by block hash;
/// the proofs are not checked, as the sequencer trusts its own L1 node, and the settlement self-check guards the L2 side.
/// </remarks>
internal sealed class RpcL1StateReader(IJsonRpcClient rpc, Hash256 blockHash, Hash256 stateRoot, int maxReads, int maxReadsPerTransaction,
    TimeSpan readTimeout, CancellationToken token) : IL1StateReader, IL1ReadBudget
{
    private readonly Dictionary<Address, Account?> _accounts = [];
    private readonly Dictionary<(Address, UInt256), UInt256> _slots = [];
    private readonly Dictionary<Address, byte[]> _codes = [];
    private readonly object _block = new { blockHash };
    private int _transactionReads;

    public Hash256 StateRoot => stateRoot;

    /// <summary>The JSON-RPC reads made so far.</summary>
    public int Reads { get; private set; }

    public void BeginTransaction() => _transactionReads = 0;

    public Account? Account(Address address)
    {
        if (_accounts.TryGetValue(address, out Account? cached)) return cached;
        AccountProof proof = Read<AccountProof?>("eth_getProof", address, Array.Empty<string>(), _block)
            ?? throw new L1SimulationException($"L1 returned no account for {address}.");
        Account? account = proof.Nonce == 0 && proof.Balance.IsZero && proof.CodeHash == Keccak.OfAnEmptyString && proof.StorageHash == Keccak.EmptyTreeHash
            ? null
            : new Account(proof.Nonce, proof.Balance, proof.StorageHash, proof.CodeHash);
        _accounts[address] = account;
        return account;
    }

    public UInt256 Storage(Address address, in UInt256 index)
    {
        if (_slots.TryGetValue((address, index), out UInt256 cached)) return cached;
        byte[] word = Read<byte[]?>("eth_getStorageAt", address, index, _block) ?? throw new L1SimulationException($"L1 returned no slot {index} of {address}.");
        if (word.Length > 32) throw new L1SimulationException($"L1 returned a slot of {word.Length} bytes for {address}.");
        UInt256 value = new(word, isBigEndian: true);
        _slots[(address, index)] = value;
        return value;
    }

    public byte[] Code(Address address)
    {
        if (_codes.TryGetValue(address, out byte[]? cached)) return cached;
        byte[] code = Read<byte[]?>("eth_getCode", address, _block) ?? throw new L1SimulationException($"L1 returned no code for {address}.");
        _codes[address] = code;
        return code;
    }

    private T? Read<T>(string method, params object?[] parameters)
    {
        if (_transactionReads >= maxReadsPerTransaction)
            throw new CrossChainPoisonException($"the transaction needs more than {maxReadsPerTransaction} L1 state reads");
        if (Reads >= maxReads) throw new L1SimulationException($"The simulation reached its limit of {maxReads} L1 state reads.");
        Reads++;
        _transactionReads++;
        Task<T?> read;
        try
        {
            read = rpc.Post<T>(method, parameters);
            if (!read.Wait(readTimeout, token)) throw new L1SimulationException($"{method} on L1 took longer than {readTimeout}.");
        }
        catch (Exception e) when (e is not (L1SimulationException or OperationCanceledException))
        {
            throw new L1SimulationException($"{method} on L1 failed: {(e as AggregateException)?.InnerException?.Message ?? e.Message}", e);
        }
        return read.Result;
    }

    private readonly struct AccountProof
    {
        public UInt256 Balance { get; init; }
        public ulong Nonce { get; init; }
        public Hash256 CodeHash { get; init; }
        public Hash256 StorageHash { get; init; }
    }
}
