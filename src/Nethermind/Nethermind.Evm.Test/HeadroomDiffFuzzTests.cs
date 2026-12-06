// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// Differential fuzz for headroom dispatch: run it on two builds (before and after a dispatch change) with the same
// FUZZ_SEED and FUZZ_N, then compare the FUZZ_OUT files. Each program runs as a child frame under a sweep of gas limits;
// every frame's status/gas/unspent/output plus logs, state root and opcode count are printed, and a traced run is
// printed every FUZZ_TRACE_EVERY programs. Two builds print identical files iff they agree. FUZZ_TIER picks the tables a
// build that chooses them by how much of the code has run starts frames on: 2 (the default) the unchecked-stack ones
// from the first frame, 1 the headroom ones alone, mix switches as each program's sweep runs, and a number N switches
// after N opcodes per byte of code.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Autofac;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

[Explicit]
[TestFixture]
public sealed class HeadroomDiffFuzzTests
{
    private IContainer _container = null!;
    private ILifetimeScope _scope = null!;
    private IDisposable _stateScope = null!;
    private IWorldState _worldState = null!;
    private ISpecProvider _specProvider = null!;
    private ulong _nonce;
    private int _addr = 0x1000;
    private readonly List<Address> _helpers = [];
    private const ulong ProbeGas = 300_000;

    internal static FrameCodeRunner<EthereumGasPolicy>? Runner;

    private void Init(IReleaseSpec spec)
    {
        _container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(spec))
            .AddScoped<IVirtualMachine, RecordingVm>()
            .Build();
        _scope = _container.BeginLifetimeScope(builder =>
            builder.AddSingleton<IWorldStateScopeProvider>(_container.Resolve<IWorldStateManager>().GlobalWorldState));
        _worldState = _scope.Resolve<IWorldState>();
        _stateScope = _worldState.BeginScope(IWorldState.PreGenesis);
        _specProvider = _scope.Resolve<ISpecProvider>();
        _worldState.CreateAccount(TestItem.AddressA, 1_000_000.Ether);
        _worldState.Commit(_specProvider.GenesisSpec);
        _worldState.CommitTree(0);
    }

    [TearDown]
    public void TearDown()
    {
        _stateScope?.Dispose();
        _scope?.Dispose();
        _container?.Dispose();
        foreach ((FieldInfo knob, object? value) in _tierKnobs) knob.SetValue(null, value);
        _tierKnobs.Clear();
    }

    private readonly List<(FieldInfo, object?)> _tierKnobs = [];

    // Through reflection, as the old tree has no such knob: it starts every frame on the tables it has.
    private void SetTier(string tier)
    {
        long stackMapAfter = tier switch
        {
            "2" => 0,
            "1" => 1L << 32,
            "mix" => 8,
            _ => long.Parse(tier),
        };
        FieldInfo? knob = typeof(Nethermind.Evm.CodeAnalysis.CodeInfo).GetField("StackMapOpcodesPerByte", BindingFlags.Static | BindingFlags.NonPublic);
        if (knob is null) return;
        _tierKnobs.Add((knob, knob.GetValue(null)));
        knob.SetValue(null, stackMapAfter);
    }

    private static byte[] Hex(string s) => Bytes.FromHexString(s);

    private void MakeHelpers(Random rnd)
    {
        byte[] w1 = new byte[32], w2 = new byte[32];
        rnd.NextBytes(w1); rnd.NextBytes(w2);
        List<byte> ret = [0x7f, .. w1, 0x5f, 0x52, 0x7f, .. w2, 0x60, 0x20, 0x52, 0x60, 0x40, 0x5f, 0xf3];
        List<byte> rev = [0x7f, .. w2, 0x5f, 0x52, 0x60, 0x28, 0x60, 0x03, 0xfd];
        List<byte> deep = [];
        for (int i = 0; i < 1000; i++) deep.Add(i % 3 == 0 ? (byte)0x5f : (byte)0x80);
        deep.AddRange([0x58, 0x5f, 0x52, 0x60, 0x20, 0x5f, 0xf3]);
        List<byte> log = [0x7f, .. w1, 0x60, 0x07, 0x60, 0x20, 0x5f, 0xa2, 0x60, 0x2c, 0x5f, 0xf3];
        List<byte> big = [0x7f, .. w1, 0x61, 0x01, 0x00, 0x52, 0x61, 0x01, 0x2c, 0x5f, 0xf3];
        // Spends its gas in a long straight run, then SSTOREs (stipend check) and returns GAS.
        List<byte> spin = [];
        for (int i = 0; i < 120; i++)
        {
            if (i % 2 == 0) { spin.Add(0x60); spin.Add((byte)i); }
            else spin.Add(0x50);
        }
        spin.AddRange([0x5a, 0x60, 0x01, 0x55, 0x5a, 0x5f, 0x52, 0x60, 0x20, 0x5f, 0xf3]);
        _helpers.Add(NewAccount(ret.ToArray(), 1));
        _helpers.Add(NewAccount(rev.ToArray(), 1));
        _helpers.Add(NewAccount([0xfe], 0));
        _helpers.Add(NewAccount(deep.ToArray(), 0));
        _helpers.Add(NewAccount(log.ToArray(), 0));
        _helpers.Add(NewAccount(big.ToArray(), 0));
        _helpers.Add(NewAccount(spin.ToArray(), 0));
        List<byte> fwd = [0x60, 0x40, 0x5f, 0x5f, 0x5f, 0x5f, 0x73, .. _helpers[0].Bytes, 0x5a, 0xf1, 0x3d, 0x5f, 0x5f, 0x3e, 0x3d, 0x5f, 0xf3];
        _helpers.Add(NewAccount(fwd.ToArray(), 0));
    }

    [Test]
    public void Fuzz()
    {
        string outPath = Environment.GetEnvironmentVariable("FUZZ_OUT") ?? "/tmp/fuzz.txt";
        int seed = int.Parse(Environment.GetEnvironmentVariable("FUZZ_SEED") ?? "1");
        int n = int.Parse(Environment.GetEnvironmentVariable("FUZZ_N") ?? "500");
        bool eip7979 = Environment.GetEnvironmentVariable("FUZZ_7979") == "1";
        bool eip8024 = Environment.GetEnvironmentVariable("FUZZ_8024") == "1";
        bool cancel = Environment.GetEnvironmentVariable("FUZZ_CANCEL") == "1";
        int runnerSteps = int.Parse(Environment.GetEnvironmentVariable("FUZZ_RUNNER") ?? "0");
        int traceEvery = int.Parse(Environment.GetEnvironmentVariable("FUZZ_TRACE_EVERY") ?? "6");
        SetTier(Environment.GetEnvironmentVariable("FUZZ_TIER") ?? "2");
        Runner = runnerSteps > 0 ? new CheckedSteppingRunner(runnerSteps) : null;
        Init(new Osaka { IsEip7979Enabled = eip7979, IsEip8024Enabled = eip8024 });
        MakeHelpers(new Random(seed));
        using StreamWriter w = new(outPath);
        w.WriteLine($"v256={System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated} cancel={cancel} runner={runnerSteps} 7979={eip7979} 8024={eip8024}");
        EthereumJsonSerializer ser = new();
        long frames = 0;
        for (int i = 0; i < n; i++)
        {
            Random rnd = new(seed * 1_000_003 + i);
            int gen = rnd.Next(12);
            byte[] child = gen switch
            {
                < 2 => GenCalls(rnd, eip7979),
                < 4 => GenJumps(rnd, eip7979),
                8 => GenTight(rnd),
                >= 9 => rnd.Next(3) == 0 ? GenStaticEdge(rnd) : GenDeep(rnd, eip7979),
                _ => GenHeadroom(rnd, eip7979, eip8024),
            };
            Address childAddr = NewAccount(child, 0);
            (string probeLine, RecordingVm vm) = RunParent(childAddr, [ProbeGas], false, cancel, ser, null);
            ulong used = vm.Records.Count > 0 ? vm.Records[^1].Used : 0;
            ulong cap = Headroom(child);
            List<ulong> sweep = [];
            if (used <= 400) for (ulong g = 0; g <= used + 1; g++) sweep.Add(g);
            else
            {
                for (ulong g = 0; g <= 30; g++) sweep.Add(g);
                for (ulong g = used - 80; g <= used + 1; g++) sweep.Add(g);
                for (int k = 0; k < 100; k++) sweep.Add((ulong)rnd.NextInt64(0, (long)Math.Min(used + 2, ProbeGas)));
            }
            // The table-selection boundary at entry, and limits that finish with the headroom spent near the end.
            if (cap > 0) { sweep.Add(cap - 1); sweep.Add(cap); sweep.Add(cap + 1); }
            for (int k = 0; k < 8; k++) sweep.Add(Math.Min(ProbeGas, used + 2 + (ulong)rnd.NextInt64(0, (long)cap + 24)));
            frames += sweep.Count + 1;
            w.WriteLine($"#{i} gen={gen} code={child.ToHexString()} used={used} cap={cap}");
            w.WriteLine(probeLine);
            for (int c = 0; c < sweep.Count; c += 40)
            {
                List<ulong> chunk = sweep.GetRange(c, Math.Min(40, sweep.Count - c));
                (string line, RecordingVm cv) = RunParent(childAddr, chunk, false, cancel, ser, null);
                int chunkOps = cv.OpCodeCount;
                w.WriteLine(line);
                if (i % traceEvery == 0 && c == 0 && chunkOps < 20_000)
                {
                    GethLikeTxMemoryTracer t = new(Build.A.Transaction.TestObject, GethTraceOptions.Default);
                    (string tline, _) = RunParent(childAddr, chunk, true, false, ser, t);
                    w.WriteLine("T " + tline);
                }
            }
            w.Flush();
        }
        w.WriteLine($"# frames={frames}");
    }

    // A harness-local copy of the headroom analysis, used only to pick gas limits (the old tree has none).
    private static ulong Headroom(byte[] code)
    {
        ulong headroom = 0, run = 0;
        bool reachable = true;
        for (int pc = 0; pc < code.Length; pc++)
        {
            int op = code[pc];
            if (op is >= 0x60 and <= 0x7f) { if (reachable) run += 8; pc += op - 0x5f; }
            else if (!reachable) { if (op is 0x5b or 0xbb) { reachable = true; run = 8; } }
            else if (op is 0x56 or 0x57) { headroom = Math.Max(headroom, run + 11); run = 0; reachable = op == 0x57; }
            else if (op is 0x00 or 0xf3 or 0xfd or 0xfe or 0xff) { headroom = Math.Max(headroom, run); run = 0; reachable = false; }
            else
            {
                run += 8;
                if (pc + 1 < code.Length && op is >= 0xe6 and <= 0xe8)
                {
                    byte next = code[pc + 1];
                    bool valid = op == 0xe8 ? (uint)(next - 0x52) > 0x2D : (uint)(next - 0x5B) > 0x24;
                    if (valid) pc++;
                }
            }
        }
        return Math.Max(headroom, run);
    }

    private Address NewAccount(byte[] code, UInt256 balance)
    {
        Address a = new(Bytes.FromHexString((_addr++).ToString("x40")));
        IReleaseSpec spec = _specProvider.GenesisSpec;
        _worldState.CreateAccount(a, balance);
        _worldState.InsertCode(a, code, spec);
        _worldState.Commit(spec);
        return a;
    }

    private sealed class LogTracer : TxTracer
    {
        public LogTracer() => IsTracingReceipt = true;
        public string Summary = "";

        public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
        {
            StringBuilder sb = new();
            foreach (LogEntry l in logs)
            {
                sb.Append(l.Address).Append(':').Append(l.Data.ToHexString()).Append(':');
                foreach (Hash256 t in l.Topics) sb.Append(t).Append(',');
                sb.Append(';');
            }
            Summary = $"S{gasSpent.SpentGas}/{output.ToHexString()}/n{logs.Length}/{Keccak.Compute(sb.ToString())}";
        }

        public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null) =>
            Summary = $"F{gasSpent.SpentGas}/{output.ToHexString()}/{error}";
    }

    private (string, RecordingVm) RunParent(Address child, List<ulong> gases, bool traced, bool cancel, EthereumJsonSerializer ser, GethLikeTxMemoryTracer? geth)
    {
        Prepare p = Prepare.EvmCode;
        foreach (ulong g in gases)
            p = p.CALL(g, child, 0, 0, 0, 0, 0).Op(Instruction.POP);
        Address parent = NewAccount(p.Done, 0);
        Transaction tx = Build.A.Transaction
            .WithGasLimit(15_000_000)
            .WithGasPrice(1UL)
            .WithNonce(_nonce++)
            .To(parent)
            .SignedAndResolved(new EthereumEcdsa(_specProvider.ChainId), TestItem.PrivateKeyA)
            .TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTimestamp(0).WithTransactions([tx]).WithGasLimit(30_000_000)
            .WithBeneficiary(TestItem.AddressD).WithBlobGasUsed(0).WithExcessBlobGas(0)
            .WithParentBeaconBlockRoot(TestItem.KeccakG).WithSlotNumber(0).TestObject;
        RecordingVm vm = (RecordingVm)_scope.Resolve<IVirtualMachine>();
        vm.Records.Clear();
        LogTracer logs = new();
        IReleaseSpec spec = _specProvider.GetSpec(block.Header);
        ITxTracer tracer = traced ? geth! : cancel ? new CancellationTxTracer(logs) : logs;
        TransactionResult result = _scope.Resolve<ITransactionProcessor>()
            .Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);
        _worldState.Commit(spec);
        _worldState.RecalculateStateRoot();
        StringBuilder sb = new();
        sb.Append($"res={result} spent={tx.SpentGas} bal={_worldState.GetBalance(TestItem.AddressA)} ops={vm.OpCodeCount} root={_worldState.StateRoot} logs={logs.Summary} ");
        foreach (Rec r in vm.Records) sb.Append($"[{r.Ex},{r.Rev},{r.Left},{r.Unspent},{r.Out}]");
        if (geth is not null)
        {
            GethLikeTxTrace trace = geth.BuildResult();
            string json = ser.Serialize(trace);
            sb.Append(" trace=").Append(Keccak.Compute(json).ToString()).Append(" n=").Append(trace.Entries.Count);
            if (Environment.GetEnvironmentVariable("FUZZ_DUMP") == "1") sb.Append('\n').Append(json);
        }
        return (sb.ToString(), vm);
    }

    private static readonly byte[] Simple =
    [
        0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b,
        0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e,
        0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x38, 0x3a, 0x3b, 0x3d, 0x3f,
        0x40, 0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a,
        0x50, 0x51, 0x54, 0x58, 0x59, 0x5a, 0x5b, 0x5c, 0x5f,
    ];

    // Opcodes whose only charge is a fixed one of at most 8 (the headroom table runs them untested).
    private static readonly byte[] Covered =
    [
        0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0b,
        0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e,
        0x30, 0x32, 0x33, 0x34, 0x35, 0x36, 0x38, 0x3a, 0x3d,
        0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x4a,
        0x50, 0x58, 0x59, 0x5a, 0x5b, 0x5f,
    ];

    private static void PushSmall(List<byte> c, Random rnd, int max)
    {
        int v = rnd.Next(max + 1);
        if (v == 0 && rnd.Next(2) == 0) { c.Add(0x5f); return; }
        if (v < 256) { c.Add(0x60); c.Add((byte)v); return; }
        c.Add(0x61); c.Add((byte)(v >> 8)); c.Add((byte)v);
    }

    private static void PushOffset(List<byte> c, Random rnd)
    {
        int r = rnd.Next(40);
        if (r < 30) PushSmall(c, rnd, 128);
        else if (r < 36) PushSmall(c, rnd, 0x3000);
        else if (r < 38) { c.Add(0x63); c.AddRange([0xff, 0xff, 0xff, 0xff]); }
        else if (r < 39) { c.Add(0x68); c.Add(0x01); for (int k = 0; k < 8; k++) c.Add(0); }
        else { c.Add(0x7f); for (int k = 0; k < 32; k++) c.Add(0xff); }
    }

    private static void PushAny(List<byte> c, Random rnd)
    {
        int width = rnd.Next(3) == 0 ? rnd.Next(1, 33) : rnd.Next(1, 4);
        c.Add((byte)(0x5f + width));
        for (int k = 0; k < width; k++) c.Add(rnd.Next(4) == 0 ? (byte)0 : rnd.Next(8) == 0 ? (byte)0x5b : (byte)rnd.Next(256));
    }

    private void EmitCall(List<byte> code, Random rnd)
    {
        byte op = rnd.Next(4) switch { 0 => 0xf1, 1 => 0xf2, 2 => 0xf4, _ => 0xfa };
        PushSmall(code, rnd, 96);
        PushSmall(code, rnd, 96);
        PushSmall(code, rnd, 96);
        PushSmall(code, rnd, 64);
        if (op is 0xf1 or 0xf2) PushSmall(code, rnd, rnd.Next(4) == 0 ? 1 : 0);
        int t = rnd.Next(20);
        if (t < 11) { code.Add(0x73); code.AddRange(_helpers[rnd.Next(_helpers.Count)].Bytes); }
        else if (t < 14) { code.Add(0x60); code.Add((byte)rnd.Next(1, 12)); }
        else if (t < 17) code.Add(0x30);
        else if (t < 18) code.Add(0x33);
        else { code.Add(0x61); code.Add((byte)rnd.Next(256)); code.Add((byte)rnd.Next(256)); }
        if (rnd.Next(2) == 0) code.Add(0x5a); else PushSmall(code, rnd, rnd.Next(3) == 0 ? 2400 : 30000);
        code.Add(op);
    }

    // Untested opcodes that keep the stack from draining: pushes, duplicates and binary operations.
    private static void Straight(List<byte> code, Random rnd, int n)
    {
        for (int q = 0; q < n; q++)
        {
            int r = rnd.Next(10);
            if (r < 4) PushAny(code, rnd);
            else if (r < 6) code.Add((byte)(0x80 + rnd.Next(4)));
            else if (r < 7) code.Add((byte)(0x90 + rnd.Next(4)));
            else if (r < 9) code.Add(Covered[rnd.Next(10)]);
            else code.Add(0x50);
        }
    }

    // A run that charges exactly what the analysis counts: a loop stacks (p, 0xFFFF) pairs, then k ADDMODs (8 gas each,
    // as counted) start right after the loop's untaken JUMPI and end in a JUMPI to the JUMPDEST at k * p, so the gas
    // limit one below the frame's full use leaves the run one gas short of its own charges.
    private static byte[] GenTight(Random rnd)
    {
        int k = rnd.Next(11, 41);
        int m = k + 1 + rnd.Next(3);
        bool jumpi = rnd.Next(4) != 0;
        List<byte> code = [0x60, (byte)m, 0x5b];
        // The ADDMODs start at 17 and their jump sits at 17 + k, so the JUMPDEST at k * p lies past it.
        int p = (17 + k + 1 + k - 1) / k;
        code.AddRange([0x60, (byte)p, 0x61, 0xff, 0xff, 0x91, 0x60, 0x01, 0x90, 0x03, 0x80, 0x60, 0x02, 0x57]);
        for (int i = 0; i < k; i++) code.Add(0x08);
        code.Add(jumpi ? (byte)0x57 : (byte)0x56);
        while (code.Count < k * p) code.Add(0x00);
        code.AddRange([0x5b, 0x00]);
        return code.ToArray();
    }

    // Stack heights at the bounds where stretches start: the stack is filled, by a loop or a straight run, to a height
    // near 0 or 1024, then blocks of small stack effects jump between each other (fused, spelled-out and dynamic jumps,
    // JUMPIs both ways), so each block is entered with a height just inside or just outside what it needs.
    private byte[] GenDeep(Random rnd, bool eip7979)
    {
        List<byte> code = [];
        List<(int pos, int width, int target)> patches = [];
        int depth = rnd.Next(5) switch { 0 => rnd.Next(0, 4), 1 => rnd.Next(1010, 1025), 2 => rnd.Next(0, 1025), 3 => rnd.Next(1022, 1027), _ => 1024 - rnd.Next(0, 3) };
        int straight = depth;
        if (depth > 8 && rnd.Next(3) != 0)
        {
            // A countdown loop that leaves a word under the counter on each pass; its last pass peaks at n + 2 words.
            int n = Math.Min(depth, 1000 - rnd.Next(0, 40));
            straight = depth - n;
            code.AddRange([0x61, (byte)(n >> 8), (byte)n]);
            int loop = code.Count;
            code.AddRange([0x5b, 0x5f, 0x90, 0x60, 0x01, 0x90, 0x03, 0x80, 0x61, (byte)(loop >> 8), (byte)loop, 0x57, 0x50]);
        }

        for (int i = 0; i < straight; i++) code.Add(rnd.Next(6) == 0 ? (byte)0x30 : (byte)0x5f);
        int blocks = rnd.Next(2, 10);
        int[] starts = new int[blocks];
        for (int b = 0; b < blocks; b++)
        {
            starts[b] = code.Count;
            code.Add(0x5b);
            int len = rnd.Next(3) == 0 ? rnd.Next(0, 3) : rnd.Next(0, 14);
            for (int k = 0; k < len; k++)
            {
                int r = rnd.Next(100);
                if (r < 14) { if (rnd.Next(3) == 0) PushAny(code, rnd); else code.Add(rnd.Next(4) switch { 0 => (byte)0x30, 1 => (byte)0x58, 2 => (byte)0x5a, _ => (byte)0x5f }); }
                else if (r < 26) code.Add(0x50);
                else if (r < 38) code.Add((byte)(0x80 + (rnd.Next(4) == 0 ? rnd.Next(16) : rnd.Next(3))));
                else if (r < 46) code.Add((byte)(0x90 + (rnd.Next(4) == 0 ? rnd.Next(16) : rnd.Next(3))));
                else if (r < 58) code.Add(Covered[rnd.Next(25)]);
                else if (r < 61) code.Add(rnd.Next(2) == 0 ? (byte)0x08 : (byte)0x09);
                else if (r < 64) code.Add(rnd.Next(3) switch { 0 => (byte)0x15, 1 => (byte)0x19, _ => (byte)0x1e });
                else if (r < 70) { if (rnd.Next(2) == 0) PushSmall(code, rnd, 96); code.Add(0x51); }
                else if (r < 76) { if (rnd.Next(2) == 0) { PushAny(code, rnd); PushSmall(code, rnd, 96); } code.Add(rnd.Next(2) == 0 ? (byte)0x52 : (byte)0x53); }
                else if (r < 78) { if (rnd.Next(2) == 0) { PushSmall(code, rnd, 64); PushSmall(code, rnd, 64); } code.Add(0x20); }
                else if (r < 80) { if (rnd.Next(2) == 0) { PushSmall(code, rnd, 32); PushSmall(code, rnd, 32); PushSmall(code, rnd, 64); } code.Add(rnd.Next(3) switch { 0 => (byte)0x37, 1 => (byte)0x39, _ => (byte)0x5e }); }
                else if (r < 82) { PushSmall(code, rnd, 4); code.Add(rnd.Next(4) switch { 0 => (byte)0x54, 1 => (byte)0x55, 2 => (byte)0x5c, _ => (byte)0x5d }); }
                else if (r < 84) { if (rnd.Next(2) == 0) { PushSmall(code, rnd, 32); PushSmall(code, rnd, 64); } code.Add((byte)(0xa0 + rnd.Next(5))); }
                else if (r < 86) code.Add(rnd.Next(3) switch { 0 => (byte)0x31, 1 => (byte)0x3b, _ => (byte)0x3f });
                else if (r < 87) EmitCall(code, rnd);
                else if (r < 88) code.Add(rnd.Next(4) switch { 0 => (byte)0xf0, 1 => (byte)0xf5, 2 => (byte)0x3c, _ => (byte)0x3e });
                else if (r < 90)
                {
                    // Opcodes the stack analysis does not count, and bytes no fork defines.
                    byte op = rnd.Next(4) switch { 0 => (byte)(0xe6 + rnd.Next(3)), 1 => (byte)0x0c, 2 => eip7979 ? (byte)0xbc : (byte)0x4b, _ => (byte)0xef };
                    code.Add(op);
                    if (op is >= 0xe6 and <= 0xe8) code.Add(rnd.Next(2) == 0 ? (byte)0x00 : (byte)rnd.Next(256));
                }
                else if (r < 93) code.Add(0x5b);
                else if (r < 96) { patches.Add((code.Count + 1, 2, rnd.Next(blocks))); code.AddRange([0x61, 0, 0]); code.Add(rnd.Next(3) == 0 ? (byte)0x56 : (byte)0x57); if (rnd.Next(2) == 0) code.Add(0x5b); }
                else code.Add((byte)(0x60 + rnd.Next(2)));
            }

            int target = rnd.Next(8) == 0 ? rnd.Next(blocks) : Math.Min(blocks - 1, b + 1 + rnd.Next(Math.Max(1, blocks - b - 1)));
            int e = rnd.Next(14);
            if (b == blocks - 1 && e < 9 && rnd.Next(2) == 0) e = 13;
            if (e < 4) { patches.Add((code.Count + 1, 2, target)); code.AddRange([0x61, 0, 0, 0x56]); }
            else if (e < 7)
            {
                if (rnd.Next(3) != 0) { code.Add(0x60); code.Add((byte)rnd.Next(2)); } else if (rnd.Next(2) == 0) code.Add((byte)(0x80 + rnd.Next(3)));
                patches.Add((code.Count + 1, 2, target)); code.AddRange([0x61, 0, 0, 0x57]);
            }
            else if (e < 8) { patches.Add((code.Count + 1, 2, target)); code.AddRange([0x61, 0, 0]); code.Add((byte)(0x80 + rnd.Next(2))); code.Add(rnd.Next(2) == 0 ? (byte)0x56 : (byte)0x57); }
            else if (e < 9) { patches.Add((code.Count + 1, 1, target)); code.AddRange([0x60, 0]); code.Add(rnd.Next(2) == 0 ? (byte)0x56 : (byte)0x57); }
            else if (e < 10) code.Add(rnd.Next(2) == 0 ? (byte)0x56 : (byte)0x57);
            else if (e < 12) code.Add(rnd.Next(5) switch { 0 => (byte)0x00, 1 => (byte)0xf3, 2 => (byte)0xfd, 3 => (byte)0xfe, _ => (byte)0xff });
        }

        byte[] c = code.ToArray();
        foreach ((int pos, int width, int target) in patches)
        {
            // Mostly a block's JUMPDEST; now and then the byte after it, which is no destination.
            int dest = starts[target] + (rnd.Next(16) == 0 ? 1 : 0);
            if (width == 1) { c[pos] = (byte)dest; continue; }
            c[pos] = (byte)(dest >> 8); c[pos + 1] = (byte)dest;
        }

        return c;
    }

    // A JUMP or JUMPI, static (right after a PUSH1 or PUSH2 destination) or dynamic, from a block entered with 0 to 3
    // words (or close to the limit) to a block that needs one word more than it lands with, exactly those, or one fewer
    // (or that pushes up to one word past the limit, to it, or to one short of it); a JUMPI not taken falls into the same
    // need. A stack analysis whose jump term is off by a word, or a jump that keeps a table it should not, then runs the
    // destination unchecked while it is a word short or over. The source is the start of the code or a JUMPDEST reached
    // by a static or a dynamic jump, and now and then a destination is the byte after the JUMPDEST. A stack-neutral
    // countdown loop on a static jump may come first, which runs out of gas inside the loop under most limits.
    private static byte[] GenStaticEdge(Random rnd)
    {
        List<byte> code = [];
        List<(int pos, int width, int target)> patches = [];
        bool high = rnd.Next(4) == 0;
        // The words under the jump's operands, of which the first come before the source's JUMPDEST.
        int words = high ? rnd.Next(1018, 1024) : rnd.Next(4);
        int prefix = rnd.Next(Math.Min(words, 3) + 1);
        int entry = rnd.Next(3);
        bool jumpIf = rnd.Next(4) != 0;
        // 0: a PUSH1, 1: a PUSH2, 2: a dynamic destination. Past 255 a PUSH1 destination is mostly no jump destination.
        int kind = rnd.Next(3);
        if (high && entry == 0 && kind == 0) kind = 1;
        int off = rnd.Next(6) switch { 0 => -1, 1 => 0, _ => 1 };
        // How a dynamic destination reaches the jump; the last, a DUP1 after a PUSH1 destination, leaves a PUSH1 opcode
        // three bytes before the jump, which a jump handler testing the wrong byte takes as static, and lands a word higher.
        int form = kind == 2 ? rnd.Next(high ? 3 : 4) : 0;
        int landed = words + (form == 3 ? 1 : 0);
        // The targets: the loop, the destination and the source.
        int[] targets = new int[3];

        void Words(int count)
        {
            for (int i = 0; i < count; i++) code.Add(rnd.Next(4) == 0 ? (byte)0x30 : (byte)0x5f);
        }

        void Push(int width, int target)
        {
            code.Add(width == 1 ? (byte)0x60 : (byte)0x61);
            patches.Add((code.Count, width, target));
            for (int i = 0; i < width; i++) code.Add(0);
        }

        void Need()
        {
            if (high)
            {
                for (int i = 1024 - landed + off; i > 0; i--) code.Add(rnd.Next(3) == 0 ? (byte)0x80 : (byte)0x5f);
            }
            else
            {
                int need = Math.Max(0, landed + off);
                switch (rnd.Next(4))
                {
                    case 1 when need >= 1: code.Add((byte)(0x7f + need)); break;
                    case 2 when need >= 2: code.Add((byte)(0x8e + need)); break;
                    case 3 when need >= 2: for (int i = 1; i < need; i++) code.Add(0x01); break;
                    default: for (int i = 0; i < need; i++) code.Add(0x50); break;
                }
            }

            code.Add(0x00);
        }

        void Destination()
        {
            targets[1] = code.Count;
            code.Add(0x5b);
            Need();
        }

        if (rnd.Next(3) == 0)
        {
            code.AddRange([0x61, (byte)rnd.Next(2), (byte)rnd.Next(1, 256)]);
            targets[0] = code.Count;
            code.AddRange([0x5b, 0x60, 0x01, 0x90, 0x03, 0x80]);
            Push(rnd.Next(2) == 0 ? 1 : 2, 0);
            code.AddRange([0x57, 0x50]);
        }

        Words(prefix);
        if (entry != 0)
        {
            if (entry == 1) { Push(2, 2); code.AddRange([0x5f, 0x01]); } else Push(rnd.Next(2) == 0 ? 1 : 2, 2);
            code.Add(0x56);
            Destination();
            targets[2] = code.Count;
            code.Add(0x5b);
        }

        Words(words - prefix);
        if (rnd.Next(3) == 0) code.AddRange([0x5f, 0x50]);
        if (jumpIf)
        {
            switch (rnd.Next(5))
            {
                case 0: code.Add(0x5f); break;
                case 1: code.Add(0x30); break;
                default: code.AddRange([0x60, (byte)rnd.Next(1, 256)]); break;
            }
        }

        if (form == 3)
        {
            Push(1, 1);
            code.Add(0x80);
        }
        else if (kind == 2)
        {
            Push(rnd.Next(2) == 0 ? 1 : 2, 1);
            // The last leaves a PUSH1 byte of PUSH data two bytes before the jump, which the unchecked jump handlers see.
            switch (form)
            {
                case 0: code.AddRange([0x5f, 0x01]); break;
                case 1: code.AddRange([0x80, 0x90, 0x50]); break;
                default: code.AddRange([0x60, 0x60, 0x50]); break;
            }
        }
        else
        {
            Push(kind + 1, 1);
        }

        code.Add(jumpIf ? (byte)0x57 : (byte)0x56);
        if (jumpIf && rnd.Next(2) == 0) Need(); else code.Add(0x00);
        if (entry == 0) Destination();

        byte[] c = code.ToArray();
        foreach ((int pos, int width, int target) in patches)
        {
            int dest = targets[target] + (rnd.Next(12) == 0 ? 1 : 0);
            if (width == 1) { c[pos] = (byte)dest; continue; }
            c[pos] = (byte)(dest >> 8); c[pos + 1] = (byte)dest;
        }

        return c;
    }

    // Long straight runs of untested opcodes between jumps and halts, dead code with JUMPDESTs, loops, EIP-8024
    // immediates, the EXTCODESIZE peephole, CALLs forwarding GAS and SSTOREs near the stipend.
    private byte[] GenHeadroom(Random rnd, bool eip7979, bool eip8024)
    {
        List<byte> code = [];
        List<(int pos, int width, int kind)> patches = [];
        int pre = rnd.Next(0, 24);
        for (int q = 0; q < pre; q++) PushAny(code, rnd);
        int blocks = rnd.Next(1, 14);
        for (int b = 0; b < blocks; b++)
        {
            int s = rnd.Next(8);
            if (s < 5) code.Add(0x5b);
            else if (s == 5 && eip7979) code.Add(0xbb);
            int len = rnd.Next(4) switch { 0 => rnd.Next(0, 4), 1 => rnd.Next(4, 24), 2 => rnd.Next(24, 90), _ => rnd.Next(90, 400) };
            for (int k = 0; k < len; k++)
            {
                int r = rnd.Next(100);
                if (r < 28) PushAny(code, rnd);
                else if (r < 42) code.Add((byte)(0x80 + rnd.Next(rnd.Next(4) == 0 ? 16 : 4)));
                else if (r < 52) code.Add((byte)(0x90 + rnd.Next(rnd.Next(4) == 0 ? 16 : 4)));
                else if (r < 72) code.Add(Covered[rnd.Next(Covered.Length)]);
                else if (r < 76) code.Add(rnd.Next(2) == 0 ? (byte)0x08 : (byte)0x09);
                else if (r < 79) { PushOffset(code, rnd); code.Add(rnd.Next(3) switch { 0 => (byte)0x51, 1 => (byte)0x52, _ => (byte)0x53 }); }
                else if (r < 81) { PushSmall(code, rnd, 4); code.Add(rnd.Next(4) switch { 0 => (byte)0x54, 1 => (byte)0x55, 2 => (byte)0x5c, _ => (byte)0x5d }); }
                else if (r < 83) { PushSmall(code, rnd, 64); PushSmall(code, rnd, 64); code.Add(rnd.Next(2) == 0 ? (byte)0x0a : (byte)0x20); }
                else if (r < 86)
                {
                    code.Add((byte)(0xe6 + rnd.Next(3)));
                    int imm = rnd.Next(6);
                    code.Add(imm switch { 0 => (byte)0x5b, 1 => (byte)(0x60 + rnd.Next(32)), 2 => (byte)rnd.Next(0x52, 0x80), 3 => (byte)0x56, _ => (byte)rnd.Next(256) });
                    if (!eip8024 && rnd.Next(2) == 0) code.Add(0x5b);
                }
                else if (r < 88)
                {
                    if (rnd.Next(2) == 0) code.Add(0x30); else { code.Add(0x73); code.AddRange(_helpers[rnd.Next(_helpers.Count)].Bytes); }
                    code.Add(0x3b);
                    if (rnd.Next(3) != 0) { if (rnd.Next(2) == 0) code.Add(0x15); else { code.Add(0x5f); code.Add(rnd.Next(2) == 0 ? (byte)0x11 : (byte)0x14); } }
                }
                else if (r < 89) EmitCall(code, rnd);
                else if (r < 90)
                {
                    // A call that forwards nearly all the gas between straight runs: the frame drops below its headroom
                    // while the callee runs and resumes with what the callee hands back.
                    Straight(code, rnd, rnd.Next(10, 120));
                    PushSmall(code, rnd, 64); PushSmall(code, rnd, 64); code.AddRange([0x5f, 0x5f, 0x5f]);
                    code.Add(0x73); code.AddRange(_helpers[rnd.Next(_helpers.Count)].Bytes);
                    code.Add(0x5a);
                    if (rnd.Next(2) == 0) { PushSmall(code, rnd, 3000); code.AddRange([0x90, 0x03]); }
                    code.AddRange([0xf1, 0x50]);
                    Straight(code, rnd, rnd.Next(10, 120));
                }
                else if (r < 91)
                {
                    // Set a slot, then clear it: a refund, with a straight run between.
                    byte slot = (byte)rnd.Next(8);
                    code.AddRange([0x60, 0x01, 0x60, slot, 0x55]);
                    Straight(code, rnd, rnd.Next(0, 60));
                    code.AddRange([0x5f, 0x60, slot, 0x55]);
                }
                else if (r < 92) code.Add((byte)rnd.Next(256));
                else if (r < 94)
                {
                    // Bounded countdown loop with a straight body.
                    code.Add(0x60); code.Add((byte)rnd.Next(1, 40));
                    int loop = code.Count;
                    code.Add(0x5b);
                    int body = rnd.Next(0, 30);
                    for (int q = 0; q < body; q++)
                    {
                        if (rnd.Next(2) == 0) { PushAny(code, rnd); code.Add(0x50); }
                        else code.AddRange([0x80, 0x80, Covered[rnd.Next(Covered.Length)], 0x50]);
                    }
                    code.AddRange([0x60, 0x01, 0x90, 0x03, 0x80]);
                    if (rnd.Next(3) == 0) { code.AddRange([0x60, (byte)loop, 0x57]); } // non-fused PUSH1 JUMPI
                    else code.AddRange([0x61, (byte)(loop >> 8), (byte)loop, 0x57]);
                    code.Add(0x50);
                }
                else code.Add(0x5b);
            }

            int e = rnd.Next(12);
            if (e < 3)
            {
                if (rnd.Next(2) == 0) { code.Add(0x60); code.Add((byte)rnd.Next(2)); } else code.Add((byte)(0x80 + rnd.Next(3)));
                patches.Add((code.Count + 1, 2, rnd.Next(16))); code.AddRange([0x61, 0, 0, 0x57]);
            }
            else if (e < 5) { patches.Add((code.Count + 1, 2, rnd.Next(16))); code.AddRange([0x61, 0, 0, 0x56]); }
            else if (e < 6) { patches.Add((code.Count + 1, 1, rnd.Next(16))); code.AddRange([0x60, 0]); code.Add(rnd.Next(2) == 0 ? (byte)0x56 : (byte)0x57); }
            else if (e < 7) { patches.Add((code.Count + 1, 2, rnd.Next(16))); code.AddRange([0x61, 0, 0]); code.Add((byte)(0x80 + rnd.Next(2))); code.Add(rnd.Next(2) == 0 ? (byte)0x56 : (byte)0x57); }
            else if (e < 8) code.Add(rnd.Next(5) switch { 0 => (byte)0x00, 1 => (byte)0xf3, 2 => (byte)0xfd, 3 => (byte)0xfe, _ => (byte)0xff });
            else if (e < 9)
            {
                // A halt or jump followed by dead bytes that would weigh a lot, with JUMPDESTs in and out of PUSH data.
                code.Add(rnd.Next(2) == 0 ? (byte)0x00 : (byte)0x56);
                int dead = rnd.Next(1, 120);
                for (int q = 0; q < dead; q++)
                {
                    int d = rnd.Next(10);
                    if (d < 3) PushAny(code, rnd);
                    else if (d < 4) code.Add(0x5b);
                    else if (d < 5 && eip7979) code.Add(0xbb);
                    else code.Add((byte)rnd.Next(256));
                }
            }
            else if (e < 10 && eip7979) { patches.Add((code.Count + 1, 2, 8)); code.AddRange([0x61, 0, 0, 0xba]); }
            else if (e < 11 && eip7979) code.Add(0xbc);
        }

        int t = rnd.Next(6);
        if (t == 0) code.AddRange([0x59, 0x5f, 0xf3]);
        else if (t == 1) code.Add(0x61);
        else if (t == 2) code.Add(0xe6);

        byte[] c = code.ToArray();
        List<int> dests = [], dataDests = [], calldests = [];
        for (int pc = 0; pc < c.Length; pc++)
        {
            if (c[pc] == 0x5b) dests.Add(pc);
            if (c[pc] == 0xbb) calldests.Add(pc);
            if (c[pc] >= 0x60 && c[pc] <= 0x7f) { for (int k = 1; k <= c[pc] - 0x5f && pc + k < c.Length; k++) if (c[pc + k] == 0x5b) dataDests.Add(pc + k); pc += c[pc] - 0x5f; }
        }
        foreach ((int pos, int width, int kind) in patches)
        {
            if (pos + width > c.Length) continue;
            int target = kind switch
            {
                < 9 => dests.Count > 0 ? dests[rnd.Next(dests.Count)] : 0,
                9 => dataDests.Count > 0 ? dataDests[rnd.Next(dataDests.Count)] : c.Length,
                10 => calldests.Count > 0 ? calldests[rnd.Next(calldests.Count)] : rnd.Next(c.Length + 1),
                11 => c.Length,
                12 => c.Length + rnd.Next(-2, 40),
                _ => rnd.Next(c.Length + 1),
            };
            if (kind == 8 && calldests.Count > 0) target = calldests[rnd.Next(calldests.Count)];
            if (width == 1) { c[pos] = (byte)target; continue; }
            c[pos] = (byte)(target >> 8); c[pos + 1] = (byte)target;
        }
        return c;
    }

    // StackHeadDiffFuzzTests.Gen: memory, CALL/CREATE, logs, storage, halts and deep stacks.
    private byte[] GenCalls(Random rnd, bool eip7979)
    {
        List<byte> code = [];
        List<(int pos, int kind)> patches = [];
        bool deep = rnd.Next(6) == 0;
        if (deep)
        {
            int fill = rnd.Next(4) switch { 0 => 1024, 1 => 1023, 2 => rnd.Next(1010, 1025), _ => rnd.Next(990, 1022) };
            for (int i = 0; i < fill; i++)
            {
                int r = rnd.Next(5);
                if (r == 0) code.Add(0x5f);
                else if (r == 1 && i > 0) code.Add(0x80);
                else if (r == 2 && i >= 16) code.Add((byte)(0x80 + rnd.Next(16)));
                else if (r == 3) code.Add(0x58);
                else { code.Add(0x60); code.Add((byte)rnd.Next(256)); }
            }
        }
        else
        {
            int pre = rnd.Next(0, 20);
            for (int q = 0; q < pre; q++) PushAny(code, rnd);
        }

        int ops = rnd.Next(4) switch { 0 => rnd.Next(1, 10), 1 => rnd.Next(10, 40), 2 => rnd.Next(40, 100), _ => rnd.Next(100, 200) };
        for (int o = 0; o < ops; o++)
        {
            int r = rnd.Next(1000);
            if (r < 200) code.Add(Simple[rnd.Next(Simple.Length)]);
            else if (r < 320) PushAny(code, rnd);
            else if (r < 420) code.Add((byte)(0x80 + rnd.Next(16)));
            else if (r < 520) code.Add((byte)(0x90 + rnd.Next(16)));
            else if (r < 600)
            {
                int m = rnd.Next(10);
                bool bare = rnd.Next(6) == 0;
                switch (m)
                {
                    case < 3: if (!bare) { PushAny(code, rnd); PushOffset(code, rnd); } code.Add(0x52); break;
                    case < 5: if (!bare) PushOffset(code, rnd); code.Add(0x51); break;
                    case < 7: if (!bare) { PushAny(code, rnd); PushOffset(code, rnd); } code.Add(0x53); break;
                    case < 9: if (!bare) { PushSmall(code, rnd, rnd.Next(3) == 0 ? 0x2000 : 96); PushOffset(code, rnd); PushOffset(code, rnd); } code.Add(0x5e); break;
                    default: if (!bare) { PushSmall(code, rnd, 200); PushOffset(code, rnd); } code.Add(0x20); break;
                }
            }
            else if (r < 670) EmitCall(code, rnd);
            else if (r < 690)
            {
                byte[] init = rnd.Next(5) switch
                {
                    0 => Hex("0x600160005360016000f3"),
                    1 => Hex("0xfe"),
                    2 => Hex("0x60006000fd"),
                    3 => Hex("0x5f5f5f5f5f305af15f5260205ff3"),
                    _ => Hex("0x6001600155600060005560206000f3"),
                };
                code.Add(0x7f);
                for (int k = 0; k < 32; k++) code.Add(k < init.Length ? init[k] : (byte)0);
                code.AddRange([0x5f, 0x52]);
                bool two = rnd.Next(2) == 0;
                if (two) PushSmall(code, rnd, 3);
                code.Add(0x60); code.Add((byte)(rnd.Next(4) == 0 ? rnd.Next(64) : init.Length));
                code.Add(0x5f);
                PushSmall(code, rnd, rnd.Next(5) == 0 ? 1 : 0);
                code.Add(two ? (byte)0xf5 : (byte)0xf0);
            }
            else if (r < 730)
            {
                int topics = rnd.Next(5);
                for (int k = 0; k < topics; k++) PushAny(code, rnd);
                PushSmall(code, rnd, 80);
                PushOffset(code, rnd);
                code.Add((byte)(0xa0 + topics));
            }
            else if (r < 770)
            {
                if (rnd.Next(3) == 0) code.Add(0x3d);
                else
                {
                    PushSmall(code, rnd, rnd.Next(3) == 0 ? 400 : 64);
                    PushSmall(code, rnd, 70);
                    PushOffset(code, rnd);
                    code.Add(0x3e);
                }
            }
            else if (r < 830)
            {
                int j = rnd.Next(6);
                if (j == 0)
                {
                    code.Add(0x60); code.Add((byte)rnd.Next(1, 255));
                    int loop = code.Count;
                    code.Add(0x5b);
                    if (rnd.Next(2) == 0) { PushAny(code, rnd); code.Add(0x50); }
                    if (rnd.Next(3) == 0) { PushSmall(code, rnd, 64); code.Add(0x51); code.Add(0x50); }
                    code.AddRange([0x60, 0x01, 0x90, 0x03, 0x80, 0x61, (byte)(loop >> 8), (byte)loop, 0x57, 0x50]);
                }
                else if (j < 3) { patches.Add((code.Count + 1, 0)); code.AddRange([0x61, 0, 0]); code.Add(rnd.Next(2) == 0 ? (byte)0x56 : (byte)0x57); }
                else if (j < 4) { code.Add(0x60); code.Add((byte)rnd.Next(2)); patches.Add((code.Count + 1, 0)); code.AddRange([0x61, 0, 0, 0x57]); }
                else if (j < 5) { patches.Add((code.Count + 1, 0)); code.AddRange([0x61, 0, 0]); code.Add((byte)(0x80 + rnd.Next(3))); code.Add(rnd.Next(2) == 0 ? (byte)0x56 : (byte)0x57); }
                else code.Add(0x5b);
            }
            else if (r < 870)
            {
                int s = rnd.Next(5);
                if (s == 0) { PushAny(code, rnd); PushSmall(code, rnd, 4); code.Add(0x55); }
                else if (s == 1) { PushSmall(code, rnd, 4); code.Add(0x54); }
                else if (s == 2) { PushAny(code, rnd); PushSmall(code, rnd, 4); code.Add(0x5d); }
                else if (s == 3) { PushSmall(code, rnd, 4); code.Add(0x5c); }
                else { PushSmall(code, rnd, 64); PushSmall(code, rnd, 64); PushSmall(code, rnd, 64); code.Add(rnd.Next(3) switch { 0 => (byte)0x37, 1 => (byte)0x39, _ => (byte)0x0a }); }
            }
            else if (r < 885)
            {
                int h = rnd.Next(8);
                if (h == 0) code.Add(0x00);
                else if (h == 1) code.Add(0xfe);
                else if (h < 4) { PushSmall(code, rnd, 64); PushOffset(code, rnd); code.Add(0xf3); }
                else if (h < 6) { PushSmall(code, rnd, 64); PushOffset(code, rnd); code.Add(0xfd); }
                else if (h == 6) { code.Add(0x30); code.Add(0xff); }
                else { code.Add(0x73); code.AddRange(_helpers[0].Bytes); code.Add(0xff); }
            }
            else if (eip7979 && r < 910)
            {
                int op = rnd.Next(4);
                if (op == 0) code.Add(0xbb);
                else if (op == 1) code.Add(0xbc);
                else { patches.Add((code.Count + 1, 1)); code.AddRange([0x61, 0, 0, 0xba]); }
            }
            else if (r < 940) code.Add((byte)rnd.Next(256));
            else if (r < 970) code.Add(0x50);
            else code.Add(0x5b);
        }

        int e = rnd.Next(10);
        if (e < 7)
        {
            int k = rnd.Next(0, 10);
            for (int j = 0; j < k; j++)
            {
                if (rnd.Next(3) == 0) code.Add((byte)(0x80 + rnd.Next(16)));
                code.Add(0x61); code.Add((byte)((j * 32) >> 8)); code.Add((byte)(j * 32));
                code.Add(0x52);
            }
            code.AddRange([0x59, 0x5f, e < 6 ? (byte)0xf3 : (byte)0xfd]);
        }
        else if (e < 8) code.Add(0x00);
        else if (e < 9)
        {
            for (int j = 0; j < 4; j++) { code.Add(0x9f); code.Add(0x61); code.Add(0); code.Add((byte)(j * 32)); code.Add(0x52); }
            code.AddRange([0x59, 0x5f, 0xf3]);
        }

        byte[] c = code.ToArray();
        List<int> dests = [], calldests = [];
        for (int pc = 0; pc < c.Length; pc++)
        {
            if (c[pc] == 0x5b) dests.Add(pc);
            if (c[pc] == 0xbb) calldests.Add(pc);
            if (c[pc] >= 0x60 && c[pc] <= 0x7f) pc += c[pc] - 0x5f;
        }
        foreach ((int pos, int kind) in patches)
        {
            if (pos + 2 > c.Length) continue;
            int target = kind == 1 && calldests.Count > 0
                ? calldests[rnd.Next(calldests.Count)]
                : rnd.Next(10) switch
                {
                    < 7 => dests.Count > 0 ? dests[rnd.Next(dests.Count)] : 0,
                    7 => c.Length,
                    8 => rnd.Next(c.Length + 1),
                    _ => rnd.Next(0x10000),
                };
            c[pos] = (byte)(target >> 8); c[pos + 1] = (byte)target;
        }
        return c;
    }

    private static readonly UInt256[] HighBits =
    [
        UInt256.One << 32, UInt256.One << 63, UInt256.One << 64, UInt256.One << 96, UInt256.One << 127, UInt256.One << 128,
        UInt256.One << 160, UInt256.One << 191, UInt256.One << 192, UInt256.One << 224, UInt256.One << 255,
        new UInt256(0x8000_0000), new UInt256(0xFFFF_FFFF), new UInt256(0x1_0000_0000), new UInt256(0x7FFF_FFFF),
        new UInt256(0xFFFF_FFFF_0000_0000), UInt256.MaxValue - new UInt256(0xFFFF_FFFF),
    ];

    // JumpDiffFuzzTests.Gen: jumps into and out of blocks, into PUSH data and past the end, high-bit destinations.
    private static byte[] GenJumps(Random rnd, bool eip7979)
    {
        int len = rnd.Next(4) switch { 0 => rnd.Next(1, 32), 1 => rnd.Next(30, 70), 2 => rnd.Next(60, 140), _ => rnd.Next(120, 300) };
        List<byte> code = [];
        List<(int pos, int width, int kind)> patches = [];
        int pre = rnd.Next(0, 9);
        for (int q = 0; q < pre; q++)
        {
            if (rnd.Next(2) == 0) { code.Add(0x60); code.Add((byte)rnd.Next(2)); }
            else { patches.Add((code.Count + 1, 2, rnd.Next(16))); code.AddRange([0x61, 0, 0]); }
        }
        while (code.Count < len)
        {
            int r = rnd.Next(100);
            if (r < 12) code.Add(0x5b);
            else if (r < 22) { patches.Add((code.Count + 1, 2, rnd.Next(16))); code.AddRange([0x61, 0, 0]); code.Add(rnd.Next(3) == 0 ? (byte)0x56 : (byte)0x57); }
            else if (r < 28) { patches.Add((code.Count + 1, 1, rnd.Next(16))); code.AddRange([0x60, 0]); code.Add(rnd.Next(2) == 0 ? (byte)0x56 : (byte)0x57); }
            else if (r < 32) { patches.Add((code.Count + 1, 2, rnd.Next(16))); code.AddRange([0x61, 0, 0]); }
            else if (r < 37)
            {
                patches.Add((code.Count + 1, 32, 100 + rnd.Next(HighBits.Length + 3)));
                code.Add(0x7f); for (int k = 0; k < 32; k++) code.Add(0);
                code.Add(rnd.Next(2) == 0 ? (byte)0x56 : (byte)0x57);
            }
            else if (r < 41) { code.Add(0x60); code.Add((byte)rnd.Next(3)); }
            else if (r < 44) code.Add(0x56);
            else if (r < 48) code.Add(0x57);
            else if (r < 52) code.Add((byte)(0x80 + rnd.Next(4)));
            else if (r < 55) code.Add((byte)(0x90 + rnd.Next(3)));
            else if (r < 57) code.Add(0x50);
            else if (r < 59) code.Add(0x15);
            else if (r < 61) code.Add(0x58);
            else if (r < 63) code.Add(0x19);
            else if (r < 65) code.Add(0x01);
            else if (r < 67) code.Add(0x5a);
            else if (r < 69) code.AddRange([0x60, 0x00, 0x52, 0x60, 0x20, 0x60, 0x00, 0xf3]);
            else if (r < 70) code.AddRange([0x60, 0x00, 0x52, 0x60, 0x20, 0x60, 0x00, 0xfd]);
            else if (r < 72) { code.Add(0x5b); code.AddRange([0x61, 0x12, 0x34]); patches.Add((code.Count + 1, 2, 50)); code.AddRange([0x61, 0, 0, 0x56]); }
            else if (r < 74) code.Add(0x00);
            else if (r < 75) code.Add(0xfe);
            else if (r < 77) code.Add(0x5f);
            else if (r < 80) { int w = rnd.Next(1, 33); code.Add((byte)(0x5f + w)); for (int k = 0; k < w; k++) code.Add(rnd.Next(3) == 0 ? (byte)0x5b : (byte)rnd.Next(256)); }
            else if (eip7979 && r < 86)
            {
                int op = rnd.Next(4);
                if (op == 0) code.Add(0xbb);
                else if (op == 1) code.Add(0xbc);
                else { patches.Add((code.Count + 1, 2, rnd.Next(16))); code.AddRange([0x61, 0, 0, 0xba]); }
            }
            else if (r < 90) code.Add((byte)rnd.Next(256));
            else if (r < 95) code.Add(0x5b);
            else { code.Add(0x60); code.Add(0x5b); }
        }

        int t = rnd.Next(8);
        if (t == 0) code.Add(0x61);
        else if (t == 1) { code.Add(0x61); code.Add(0x5b); }
        else if (t == 2) { code.Add(0x61); code.Add(0x00); code.Add((byte)rnd.Next(4)); }
        else if (t == 3) { code.Add(0x61); code.Add(0x00); code.Add((byte)rnd.Next(code.Count + 1)); code.Add(0x56); }

        byte[] c = code.ToArray();
        List<int> dests = [], dataDests = [], calldests = [];
        for (int pc = 0; pc < c.Length; pc++)
        {
            if (c[pc] == 0x5b) dests.Add(pc);
            if (c[pc] == 0xbb) calldests.Add(pc);
            if (c[pc] >= 0x60 && c[pc] <= 0x7f) { for (int k = 1; k <= c[pc] - 0x5f && pc + k < c.Length; k++) if (c[pc + k] == 0x5b) dataDests.Add(pc + k); pc += c[pc] - 0x5f; }
        }
        foreach ((int pos, int width, int kind) in patches)
        {
            if (pos + width > c.Length) continue;
            int k2 = kind >= 100 ? rnd.Next(16) : kind; if (k2 is >= 10 and < 16) k2 = k2 < 15 ? 0 : 9;
            int target = k2 switch
            {
                < 5 => dests.Count > 0 ? dests[rnd.Next(dests.Count)] : 0,
                5 => dataDests.Count > 0 ? dataDests[rnd.Next(dataDests.Count)] : c.Length,
                6 => c.Length,
                7 => c.Length + rnd.Next(-2, 70),
                8 => calldests.Count > 0 ? calldests[rnd.Next(calldests.Count)] : rnd.Next(c.Length + 1),
                50 => pos - 4,
                _ => rnd.Next(0x10000),
            };
            if (kind == 50) target = pos - 5;
            if (width == 1) { c[pos] = (byte)target; continue; }
            if (width == 2) { c[pos] = (byte)(target >> 8); c[pos + 1] = (byte)target; continue; }
            UInt256 v = (UInt256)(uint)Math.Max(target, 0);
            if (kind >= 100)
            {
                int h = kind - 100;
                if (h < HighBits.Length) v = (HighBits[h] < (UInt256)(1UL << 32) ? HighBits[h] : HighBits[h] | v);
                else if (h == HighBits.Length) v = (UInt256)(uint)target;
                else if (h == HighBits.Length + 1) v = UInt256.MaxValue;
                else v = ((UInt256)(uint)target) | (UInt256.One << rnd.Next(32, 256));
            }
            byte[] be = v.ToBigEndian();
            Array.Copy(be, 0, c, pos, 32);
        }
        return c;
    }

    private record struct Rec(EvmExceptionType Ex, bool Rev, ulong Left, ulong Unspent, string Out, ulong Used);

    private sealed class RecordingVm(
        IBlockhashProvider blockHashProvider,
        ISpecProvider specProvider,
        ILogManager logManager)
        : VirtualMachine<EthereumGasPolicy>(blockHashProvider, specProvider, logManager, Runner), IVirtualMachine
    {
        public List<Rec> Records { get; } = [];

        protected override void OnChildFrameCompleted(VmState<EthereumGasPolicy> childState, EvmExceptionType exceptionType,
            bool shouldRevert, ReadOnlyMemory<byte> output)
        {
            ulong left = childState.Gas.Value;
            string o = output.Length <= 64 ? output.Span.ToHexString() : $"{output.Length}:{Keccak.Compute(output.Span)}";
            Records.Add(new Rec(exceptionType, shouldRevert, left, childState.Gas.UnspentGasBeforeHalt, o,
                ProbeGas - left - childState.Gas.UnspentGasBeforeHalt));
        }
    }
}
