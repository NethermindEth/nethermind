// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Toolchains.CsProj;
using BenchmarkDotNet.Toolchains.DotNetCli;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;

namespace Nethermind.Evm.Benchmark;

/// <summary>Untraced transactions that recurse through nested CALLs, with operand stacks on the stack slab or on <c>StackPool</c> arrays.</summary>
/// <remarks>
/// Both arms run the same build: the managed arm holds the thread's slab lease, so the machine falls back to
/// <c>StackPool</c> exactly as it does when a slab is unavailable. Each frame keeps 13 live words across its CALL.
/// </remarks>
[MemoryDiagnoser]
[Config(typeof(NodeGcConfig))]
public class StackSlabCallDepthBenchmarks
{
    /// <summary>Runs with the node's GC settings: Server GC without dynamic adaptation.</summary>
    private sealed class NodeGcConfig : ManualConfig
    {
        public NodeGcConfig() => AddJob(Job.Default
            // BenchmarkDotNet 0.15.8 doesn't recognize .NET 11, so the job claims .NET 10 and the toolchain builds for net11.0.
            .WithRuntime(CoreRuntime.Core10_0)
            .WithToolchain(CsProjCoreToolchain.From(new NetCoreAppSettings("net11.0", null, ".NET 11.0")))
            .WithGcServer(true)
            .WithEnvironmentVariable("DOTNET_GCDynamicAdaptationMode", "0")
            .WithLaunchCount(2));
    }

    private const int LiveWordsPerFrame = 12;
    private const ulong GasLimit = 30_000_000UL;
    private static readonly Address Contract = TestItem.AddressC;
    private static readonly IReleaseSpec Spec = Cancun.Instance;

    private IWorldState _state = null!;
    private IDisposable _stateScope = null!;
    private EthereumCodeInfoRepository _codeInfoRepository = null!;
    private EthereumVirtualMachine _vm = null!;
    private CodeInfo _codeInfo = null!;
    private byte[] _input = null!;
    private StackSlab _heldSlab = null!;

    // Frames deeper than the VM caches per depth come from the frame and environment pools: 32 takes one
    // more of them than a thread keeps to itself, 64 and 256 leave most of them to the tier threads share.
    [Params(1, 4, 16, 32, 64, 256)]
    public int Depth { get; set; }

    [Params(true, false)]
    public bool Slab { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        if (!GCSettings.IsServerGC)
        {
            throw new InvalidOperationException("The benchmark must run under Server GC, as the node does.");
        }

        _state = TestWorldStateFactory.CreateForTest(logManager: NullLogManager.Instance);
        _stateScope = _state.BeginScope(IWorldState.PreGenesis);
        _state.CreateAccount(TestItem.AddressA, 1000.Ether);
        _state.CreateAccount(Contract, 0);
        byte[] code = BuildRecursiveContract();
        _state.InsertCode(Contract, code, Spec);
        _state.Commit(Spec);
        _state.CommitTree(0);

        _codeInfoRepository = new EthereumCodeInfoRepository(_state);
        _codeInfo = _codeInfoRepository.GetCachedCodeInfo(Contract, false, Spec, out _);
        _input = Input(Depth);
        _vm = new EthereumVirtualMachine(new TestBlockhashProvider(), MainnetSpecProvider.Instance, NullLogManager.Instance);
        BlockHeader header = Build.A.BlockHeader.WithNumber(MainnetSpecProvider.ParisBlockNumber).WithTimestamp(MainnetSpecProvider.CancunBlockTimestamp).TestObject;
        _vm.SetBlockExecutionContext(new BlockExecutionContext(header, Spec));
        _vm.SetTxExecutionContext(new TxExecutionContext(TestItem.AddressA, _codeInfoRepository, null, 0));

        if (!Slab)
        {
            _heldSlab = StackSlab.TryAcquire() ?? throw new InvalidOperationException("No stack slab to hold on this platform.");
        }

        // A returned frame stays in the frame cache, so the shallow probes run first. Depth 1 skips the
        // depth-2 probe, whose cached frame would keep a pooled stack through the memory sample.
        ulong oneLevel = ExecuteToExactDepth(1);
        if (Depth > 1)
        {
            ulong twoLevels = ExecuteToExactDepth(2);
            // Every frame below the first repeats the same warm self-call, so gas grows by one step per extra level.
            if (Execute(_input) - oneLevel != (ulong)(Depth - 1) * (twoLevels - oneLevel))
            {
                throw new InvalidOperationException($"The recursion did not run to depth {Depth}.");
            }
        }

        VmState<EthereumGasPolicy>? child = _vm.FrameCache[1];
        bool childOnManagedArray = child?.DataStack is not null;
        if (child is null || childOnManagedArray == Slab)
        {
            throw new InvalidOperationException($"Expected the {(Slab ? "slab" : "StackPool")} arm, but the depth-1 frame {(childOnManagedArray ? "kept" : "had no")} a StackPool array.");
        }
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.Any);
        long pinnedHeap = info.GenerationInfo.Length > 4 ? info.GenerationInfo[4].SizeAfterBytes : -1;
        using Process process = Process.GetCurrentProcess();
        Console.WriteLine($"// StackSlabMemory Depth={Depth} Slab={Slab} PinnedObjectHeapBytes={pinnedHeap} " +
            $"SlabCommittedBytes={StackSlab.CurrentThreadSlab?.CommittedBytes ?? 0} WorkingSetBytes={process.WorkingSet64} PrivateBytes={process.PrivateMemorySize64}");

        _heldSlab?.ReleaseTransaction();
        _vm.Dispose();
        _stateScope.Dispose();
    }

    [Benchmark]
    public void ExecuteTransaction() => Execute(_input);

    private static byte[] Input(int depth) => ((UInt256)(ulong)depth).ToBigEndian();

    private ulong ExecuteToExactDepth(int depth)
    {
        ulong gasUsed = Execute(Input(depth));
        if (_vm.FrameCache[depth] is null || _vm.FrameCache[depth + 1] is not null)
        {
            throw new InvalidOperationException($"The recursion did not run to exactly depth {depth}.");
        }

        return gasUsed;
    }

    /// <summary>Runs one transaction and returns the gas it used.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong Execute(byte[] input)
    {
        StackAccessTracker accessTracker = new();
        ExecutionEnvironment env = ExecutionEnvironment.Rent(_codeInfo, Contract, TestItem.AddressA, Contract, 0, 0, input);
        VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(GasLimit), ExecutionType.TRANSACTION, env, in accessTracker, _state.TakeSnapshot());
        try
        {
            top.MarkTopLevelStackEphemeral(_vm);
            TransactionSubstate substate = _vm.ExecuteTransaction<OffFlag>(top, _state, NullTxTracer.Instance);
            if (substate.IsError || substate.ShouldRevert)
            {
                throw new InvalidOperationException("Recursive call failed.");
            }

            return GasLimit - EthereumGasPolicy.GetRemainingGas(top.Gas);
        }
        finally
        {
            top.Dispose();
            env.Dispose();
            accessTracker.Dispose();
            _state.Reset();
        }
    }

    /// <summary>Builds a contract that pushes live words, calls itself with <c>d - 1</c> until <c>d == 0</c>, then pops them.</summary>
    private static byte[] BuildRecursiveContract()
    {
        List<byte> code = [];
        Push(code, 0);
        code.Add((byte)Instruction.CALLDATALOAD);
        code.Add((byte)Instruction.DUP1);
        code.Add((byte)Instruction.ISZERO);
        code.Add((byte)Instruction.PUSH2);
        int exitPatch = code.Count;
        code.Add(0);
        code.Add(0);
        code.Add((byte)Instruction.JUMPI);

        for (uint i = 1; i <= LiveWordsPerFrame; i++)
        {
            code.Add((byte)Instruction.DUP1);
            Push(code, i);
            code.Add((byte)Instruction.ADD);
        }

        Push(code, 1);
        code.Add((byte)Instruction.DUP14);
        code.Add((byte)Instruction.SUB);
        Push(code, 0);
        code.Add((byte)Instruction.MSTORE);
        Push(code, 0);
        Push(code, 0);
        Push(code, 32);
        Push(code, 0);
        Push(code, 0);
        code.Add((byte)Instruction.ADDRESS);
        code.Add((byte)Instruction.GAS);
        code.Add((byte)Instruction.CALL);
        code.Add((byte)Instruction.ISZERO);
        code.Add((byte)Instruction.PUSH2);
        int failPatch = code.Count;
        code.Add(0);
        code.Add(0);
        code.Add((byte)Instruction.JUMPI);
        code.Add((byte)Instruction.STOP);

        int exit = code.Count;
        code.Add((byte)Instruction.JUMPDEST);
        code.Add((byte)Instruction.STOP);
        int fail = code.Count;
        code.Add((byte)Instruction.JUMPDEST);
        Push(code, 0);
        code.Add((byte)Instruction.DUP1);
        code.Add((byte)Instruction.REVERT);

        code[exitPatch] = (byte)(exit >> 8);
        code[exitPatch + 1] = (byte)exit;
        code[failPatch] = (byte)(fail >> 8);
        code[failPatch + 1] = (byte)fail;
        return code.ToArray();
    }

    private static void Push(List<byte> code, uint value)
    {
        code.Add((byte)Instruction.PUSH4);
        code.Add((byte)(value >> 24));
        code.Add((byte)(value >> 16));
        code.Add((byte)(value >> 8));
        code.Add((byte)value);
    }
}
