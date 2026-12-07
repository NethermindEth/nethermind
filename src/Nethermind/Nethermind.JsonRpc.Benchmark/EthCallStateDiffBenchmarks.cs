// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Autofac;
using BenchmarkDotNet.Attributes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Facade;
using Nethermind.Int256;

namespace Nethermind.JsonRpc.Benchmark;

[MemoryDiagnoser]
public class EthCallStateDiffBenchmarks
{
    private static readonly Address Contract = new("0xc200000000000000000000000000000000000000");
    private BasicTestBlockchain _chain;
    private IBlockchainBridge _bridge;
    private BlockHeader _header;
    private Dictionary<Address, AccountOverride> _overrides;

    [Params(1, 8, 64, 512)]
    public int Slots { get; set; }

    [GlobalSetup]
    public async Task SetUp()
    {
        _chain = await BasicTestBlockchain.Create(builder => builder.WithGenesisPostProcessor((_, state, specProvider) =>
        {
            state.CreateAccount(Contract, UInt256.Zero);
            List<byte> code = [];
            for (int i = 1; i < Slots; i++)
                code.AddRange([0x61, (byte)(i >> 8), (byte)(i & 255), 0x54, 0x50]);
            code.AddRange(Bytes.FromHexString("60005460005260206000f3"));
            state.InsertCode(Contract, code.ToArray(), specProvider.GenesisSpec);
            state.Set(new StorageCell(Contract, UInt256.Zero), 5);
        }));
        _bridge = _chain.Container.Resolve<IBlockchainBridgeFactory>().CreateBlockchainBridge();
        _header = _chain.BlockTree.Head!.Header;
        Dictionary<UInt256, Hash256> diff = [];
        for (int i = 0; i < Slots; i++)
            diff.Add((UInt256)(uint)i, TestItem.KeccakA);
        _overrides = new() { [Contract] = new AccountOverride { StateDiff = diff } };

        CallOutput output = Call();
        if (output.Error is not null || !output.OutputData.AsSpan().SequenceEqual(TestItem.KeccakA.Bytes))
            throw new InvalidOperationException($"Unexpected eth_call result: {output.Error}");
    }

    [Benchmark]
    public CallOutput Call() => _bridge.Call(_header,
        new Transaction { SenderAddress = TestItem.AddressA, To = Contract, GasLimit = 2_000_000 }, _overrides, noBaseFee: true);

    [GlobalCleanup]
    public void CleanUp() => _chain.Dispose();
}
