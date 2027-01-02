// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;

namespace Nethermind.GuestProfile;

/// <summary>Counts how many times each instruction of each code runs in a block.</summary>
internal sealed class PcCensus : TxTracer, IBlockTracer
{
    /// <remarks>By instance: the default comparer hashes the code on every lookup, and <see cref="AddTo"/> merges the
    /// instances of one code anyway.</remarks>
    private readonly Dictionary<CodeInfo, long[]> _counts = [with(ReferenceEqualityComparer.Instance)];

    private CodeInfo? _lastCode;
    private long[] _lastCounts = [];

    public PcCensus() => IsTracingInstructions = true;

    public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
    {
        CodeInfo code = env.CodeInfo;
        long[] counts = _lastCounts;
        if (!ReferenceEquals(code, _lastCode))
        {
            if (!_counts.TryGetValue(code, out long[]? found))
                _counts[code] = found = new long[code.CodeSpan.Length];
            counts = found;
            _lastCode = code;
            _lastCounts = counts;
        }

        if ((uint)pc < (uint)counts.Length) counts[pc]++;
    }

    /// <summary>Adds the block's counts to <paramref name="stats"/>, by code hash.</summary>
    /// <remarks>Several instances of one code count as that code. Init code carries no hash, and the guest finds compiled
    /// traces by it, so what init code runs counts only towards the whole, even where the same bytes also run as a
    /// contract's code.</remarks>
    public void AddTo(ProfileStats stats)
    {
        HashSet<ValueHash256> seen = [];
        foreach ((CodeInfo info, long[] counts) in _counts)
        {
            ValueHash256 hash = info.CodeHash;
            if (hash == default)
            {
                stats.InitCodeRuns += ProfileStats.Total(counts);
                continue;
            }

            CodeStats code = stats.GetOrAdd(in hash, info.CodeSpan);
            if (seen.Add(hash)) code.ExecutedBlocks++;
            code.Counts ??= new long[counts.Length];
            for (int i = 0; i < counts.Length; i++) code.Counts[i] += counts[i];
        }
    }

    public bool IsTracingRewards => false;
    public void ReportReward(Address author, string rewardType, UInt256 rewardValue) { }
    public void StartNewBlockTrace(Block block) { }
    public ITxTracer StartNewTxTrace(Transaction? tx) => this;
    public void EndTxTrace() { }
    public void EndBlockTrace() { }
}
