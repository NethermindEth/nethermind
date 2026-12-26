// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using BenchmarkDotNet.Attributes;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Benchmark;

/// <summary>The hash engines, for one message and for as many as they hash at once.</summary>
public class PqHashBenchmarks
{
    private const int KeccakLanes = 8;
    private const int Sha256Lanes = 16;
    private const int Sha512Lanes = 8;
    private const int MessageLength = 55;

    private readonly byte[] _input = new byte[Sha256Lanes * MessageLength];
    private readonly byte[] _output = new byte[Sha256Lanes * 64];
    private readonly ulong[] _states = new ulong[KeccakLanes * 25];

    [GlobalSetup]
    public void Setup() => new Random(1).NextBytes(_input);

    [Benchmark]
    public void KeccakPermutation() => KeccakF1600.Permute(ref _states[0]);

    [Benchmark(OperationsPerInvoke = KeccakLanes)]
    public void KeccakPermutationX8() => KeccakF1600.PermuteX8(ref _states[0]);

    [Benchmark]
    public void Keccak256() => Keccak.Keccak256(_input.AsSpan(0, MessageLength), _output);

    [Benchmark(OperationsPerInvoke = KeccakLanes)]
    public void Keccak256X8() => Keccak.Keccak256X8(_input.AsSpan(0, KeccakLanes * MessageLength), MessageLength, _output);

    [Benchmark]
    public void Sha256Single() => Sha256.Hash(_input.AsSpan(0, MessageLength), _output);

    [Benchmark(OperationsPerInvoke = Sha256Lanes)]
    public void Sha256X16() => Sha256.HashX16(Sha256.InitialState, 0, _input, MessageLength, _output, 32);

    [Benchmark]
    public void Sha512Single() => Sha512.Hash(_input.AsSpan(0, MessageLength), _output);

    [Benchmark(OperationsPerInvoke = Sha512Lanes)]
    public void Sha512X8() => Sha512.HashX8(Sha512.InitialState, 0, _input.AsSpan(0, Sha512Lanes * MessageLength), MessageLength, _output, 64);
}
