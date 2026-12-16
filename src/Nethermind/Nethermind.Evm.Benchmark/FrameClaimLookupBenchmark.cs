// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using BenchmarkDotNet.Attributes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;

namespace Nethermind.Evm.Benchmark;

[MemoryDiagnoser]
public class FrameClaimLookupBenchmark
{
    [Params(0, 1, 2, 8)] public int ProofCount { get; set; }
    [Params(1, 16, 128)] public int Lookups { get; set; }
    [Params(false, true)] public bool Hit { get; set; }

    private TxFrame[] _frames = null!;
    private Transaction _transaction = null!;
    private ValueHash256 _message;
    private Address _key = null!;

    [GlobalSetup]
    public void Setup()
    {
        _frames = new TxFrame[ProofCount + 1];
        _key = TestItem.AddressB;
        for (int i = 0; i < ProofCount; i++)
        {
            byte[] key = new byte[Address.Size];
            key[^1] = (byte)(i + 1);
            _key = new Address(key);
            _frames[i] = FrameTxTestFrames.Secp256k1Proof(_key);
        }
        _frames[ProofCount] = new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 5_000, UInt256.Zero, default);
        _transaction = new Transaction { Frames = _frames, SenderAddress = TestItem.AddressA };
        _message = Hit ? TestItem.KeccakA.ValueHash256 : default;
    }

    [Benchmark]
    public int LookupClaims()
    {
        FrameTxContext context = new(TestItem.AddressA, 0, _frames, _transaction, TestItem.KeccakA.ValueHash256,
            UInt256.Zero, UInt256.Zero, UInt256.Zero);
        int hits = 0;
        for (int i = 0; i < Lookups; i++)
            if (context.HasClaim(Eip8141Constants.Secp256k1VerifierAddress, _key, _message)) hits++;
        return hits;
    }
}
