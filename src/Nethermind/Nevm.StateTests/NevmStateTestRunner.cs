// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO;
using Ethereum.Test.Base;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.Trie.Pruning;

namespace Nevm.StateTests;

/// <summary>Executes a <see cref="GeneralStateTest"/> through <see cref="NevmEngine"/> over an <see cref="InMemoryDb"/>.</summary>
/// <remarks>
/// Mirrors the node's <see cref="GeneralStateTestBase"/> for the transaction's environment, then builds the post-state
/// trie from the database's accounts and storage, which the engine does not compute.
/// The node's harness also touches the coinbase with a zero-wei reward after a successful transaction; from Spurious
/// Dragon on, EIP-158 drops that empty account again, so it has no effect on the forks run here.
/// </remarks>
internal static class NevmStateTestRunner
{
    /// <summary>The base fee the node's harness uses when an EIP-1559 fixture sets none.</summary>
    private static readonly UInt256 DefaultBaseFee = 0xA;

    private static readonly TestBlockhashProvider Blockhashes = new();

    /// <summary>Runs <paramref name="test"/> and returns its differences from the fixture's post-state root and logs hash.</summary>
    public static List<string> Run(GeneralStateTest test)
    {
        IReleaseSpec spec = ChainUtils.ResolveSpec(test.Fork, test.ChainId)!;
        Transaction tx = test.Transaction!;
        tx.ChainId ??= test.ChainId;

        InMemoryDb db = new();
        foreach (KeyValuePair<Address, AccountState> entry in test.Pre)
        {
            AccountState account = entry.Value;
            db.WithAccount(entry.Key, account.Balance, account.Nonce);
            if (account.Code.Length > 0)
                db.WithCode(entry.Key, account.Code);
            foreach (KeyValuePair<UInt256, byte[]> slot in account.Storage)
                db.WithStorage(entry.Key, slot.Key, new UInt256(slot.Value, isBigEndian: true));
        }

        BlockHeader blockhashHeader = Build.A.BlockHeader.WithNumber(test.CurrentNumber).TestObject;
        NevmEngine engine = NevmEngine.Create(new NevmOptions
        {
            ChainId = test.ChainId,
            Spec = spec,
            BlockhashCallback = number => Blockhashes.GetBlockhash(blockhashHeader, number, spec),
        }, db);
        engine.Block = new NevmBlock
        {
            Number = test.CurrentNumber,
            Timestamp = test.CurrentTimestamp,
            GasLimit = test.CurrentGasLimit,
            BaseFee = spec.IsEip1559Enabled ? test.CurrentBaseFee ?? DefaultBaseFee : UInt256.Zero,
            PrevRandao = test.CurrentRandom ?? Keccak.Zero,
            Coinbase = test.CurrentCoinbase!,
            BlobBaseFee = BlobBaseFee(spec, test.CurrentExcessBlobGas),
            SlotNumber = test.CurrentSlotNumber ?? 0,
        };

        // The node's harness rejects a malformed transaction in block validation, before the processor sees it:
        // signature and chain id, fee fields, blob fields and the EIP-7825 gas limit cap. The engine runs only the
        // processor's checks, so the same stateless validation runs here first.
        LogEntry[] logs = [];
        if (new TxValidator(test.ChainId).IsWellFormed(tx, spec, test.CurrentGasLimit))
        {
            try
            {
                logs = engine.Transact(tx).Logs;
            }
            catch (InvalidDataException)
            {
                // As in the node's harness: a transaction the processor cannot decode is invalid and leaves the state unchanged.
            }
        }

        List<string> differences = [];
        Hash256 stateRoot = StateRoot(db);
        if (stateRoot != test.PostHash)
            differences.Add($"STATE ROOT exp: {test.PostHash}, actual: {stateRoot}");

        // Zero is a placeholder rather than a keccak256 output: generated tests that pin no logs put it there.
        if (test.PostReceiptsRoot is not null && test.PostReceiptsRoot != Keccak.Zero)
        {
            Hash256 logsHash = LogsHash(logs);
            if (logsHash != test.PostReceiptsRoot)
                differences.Add($"LOGS HASH exp: {test.PostReceiptsRoot}, actual: {logsHash}");
        }

        return differences;
    }

    private static UInt256 BlobBaseFee(IReleaseSpec spec, ulong? excessBlobGas) =>
        spec.IsEip4844Enabled && BlobGasCalculator.TryCalculateFeePerBlobGas(excessBlobGas ?? 0, spec.BlobBaseFeeUpdateFraction, out UInt256 feePerBlobGas)
            ? feePerBlobGas
            : UInt256.Zero;

    /// <summary>The root of the state trie built from every account and storage slot in <paramref name="db"/>.</summary>
    private static Hash256 StateRoot(InMemoryDb db)
    {
        StateTree state = new(NullTrieStore.Instance, LimboLogs.Instance);
        foreach (KeyValuePair<Address, Account> entry in db.Accounts)
        {
            StorageTree storage = new(NullTrieStore.Instance, LimboLogs.Instance);
            foreach (KeyValuePair<UInt256, UInt256> slot in db.EnumerateStorage(entry.Key))
                storage.Set(slot.Key, slot.Value.ToBigEndian().WithoutLeadingZeros());
            storage.UpdateRootHash();
            state.Set(entry.Key, entry.Value.WithChangedStorageRoot(storage.RootHash));
        }

        state.UpdateRootHash();
        return state.RootHash;
    }

    /// <summary>keccak256 of the RLP list of <paramref name="logs"/>, the value a state test's <c>logs</c> holds.</summary>
    private static Hash256 LogsHash(LogEntry[] logs)
    {
        using ArrayPoolSpan<byte> buffer = new(LogEntryDecoder.Instance.GetLength(logs));
        RlpWriter writer = RlpWriter.ContentWriter(buffer);
        LogEntryDecoder.Instance.Encode(ref writer, logs);
        return Keccak.Compute(buffer);
    }
}
