// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using BenchmarkDotNet.Attributes;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Threading;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using ValidationResult = Nethermind.Merge.Plugin.Data.ValidationResult;

namespace Nethermind.Merge.Plugin.Benchmark;

[MemoryDiagnoser]
public class BalPayloadPreparationBenchmarks
{
    [Params(64, 512)]
    public int Transactions { get; set; }

    private readonly BlockValidator _validator = new(Always.Valid, Always.Valid, Always.Valid, MainnetSpecProvider.Instance, LimboLogs.Instance);
    private readonly RecoverSignatures _recovery = new(new EthereumEcdsa(BlockchainIds.Mainnet), MainnetSpecProvider.Instance, LimboLogs.Instance);
    private byte[][] _transactions = null!;
    private byte[] _encoded = null!;
    private Block _block = null!;

    [GlobalSetup]
    public void Setup()
    {
        ReadOnlyAccountChanges[] accounts = Enumerable.Range(1, 128).Select(i => new ReadOnlyAccountChanges(
            new Address(i.ToString("x40")), [], [], Enumerable.Range(1, Transactions)
                .Select(j => new BalanceChange((uint)j, (uint)j)).ToArray(), [], [])).ToArray();
        _encoded = BlockAccessListDecoder.EncodeToBytes(new ReadOnlyBlockAccessList(accounts, accounts.Length));
        ReadOnlyBlockAccessList bal = BlockAccessListDecoder.Instance.DecodeCompleteNotNull(_encoded);
        _block = new Block(Build.A.BlockHeader.WithGasLimit(100_000_000).WithBlockAccessListHash(bal.WireHash!).TestObject,
            new BlockBody(NewPayloadPrefixBenchmarks.BuildTransactions(Transactions), [], []), bal);
        ExecutionPayloadV4 payload = new();
        payload.SetTransactions(_block.Transactions);
        _transactions = payload.Transactions;
        if (!ValidateDecoded()) throw new InvalidOperationException();
    }

    [Benchmark]
    public bool ValidateDecoded()
    {
        string? error = null;
        return _validator.ValidateBlockLevelAccessList(_block, Amsterdam.Instance, ref error);
    }

    [Benchmark]
    public ReadOnlyBlockAccessList Decode()
    {
        if (!ExecutionPayloadV4.TryDecodeBlockAccessList(_encoded, out ReadOnlyBlockAccessList? list, out string? error))
            throw new InvalidOperationException(error);
        return list;
    }

    [Benchmark]
    public Block PrepareAfterValidation() => Prepare(together: false);

    [Benchmark]
    public Block PrepareDuringValidation() => Prepare(together: true);

    private Block Prepare(bool together)
    {
        ExecutionPayloadV4 payload = new()
        {
            Transactions = _transactions,
            BlockAccessList = _encoded,
            SlotNumber = 1,
            GasLimit = 100_000_000,
            BlobGasUsed = 0,
            ExcessBlobGas = 0,
            Withdrawals = [],
            BlockHash = TestItem.KeccakA,
        };
        IExecutionPayloadParams parameters = new ExecutionPayloadParams<ExecutionPayloadV4>(payload, [], TestItem.KeccakB, []);
        if (!together && parameters.ValidateParams(Amsterdam.Instance, EngineApiVersions.NewPayload.V5, out string? error) != ValidationResult.Success)
            throw new InvalidOperationException(error);

        using ExecutionPayloadPreparation preparation = new(payload, deferRoot: together);
        using (preparation.Enter())
        {
            if (together)
            {
                if (preparation.ValidateParams(parameters, Amsterdam.Instance, EngineApiVersions.NewPayload.V5, null, StartRecovery, out error, out _) != ValidationResult.Success)
                    throw new InvalidOperationException(error);
            }
            else StartRecovery();
            Block block = preparation.TryGetBlock().Data!;
            _recovery.GetInFlight(block.Transactions)?.WaitForCompletion(-1);
            return block;
        }

        void StartRecovery() => _recovery.StartRecovery(payload.BlockHash, payload.TryGetTransactions().Data!, Amsterdam.Instance, _transactions);
    }
}

[MemoryDiagnoser]
public class BalAccountDecodeBenchmarks
{
    [Params(false, true)]
    public bool MixedAccountSizes { get; set; }

    private byte[] _encoded = null!;
    private ExecutionPayloadPreparation _preparation = null!;

    [GlobalSetup]
    public void Setup()
    {
        ReadOnlyAccountChanges[] accounts = Enumerable.Range(1, 4096).Select(i => new ReadOnlyAccountChanges(
            new Address(i.ToString("x40")), [], [], [new BalanceChange(1, (uint)i)], [],
            MixedAccountSizes && i % 64 == 0 ? [new CodeChange(1, new byte[8192])] : [])).ToArray();
        _encoded = BlockAccessListDecoder.EncodeToBytes(new ReadOnlyBlockAccessList(accounts, accounts.Length));
        _preparation = new(new ExecutionPayloadV4(), deferRoot: true);
    }

    [Benchmark(Baseline = true)]
    public ReadOnlyBlockAccessList StandaloneDecode()
    {
        if (!ExecutionPayloadV4.TryDecodeBlockAccessList(_encoded, out ReadOnlyBlockAccessList? list, out string? error))
            throw new InvalidOperationException(error);
        return list;
    }

    [Benchmark]
    public ReadOnlyBlockAccessList GroupedDecode()
    {
        using ParallelUnbalancedWork.WorkerScope workers = _preparation.Enter();
        return StandaloneDecode();
    }

    [GlobalCleanup]
    public void Cleanup() => _preparation.Dispose();
}
