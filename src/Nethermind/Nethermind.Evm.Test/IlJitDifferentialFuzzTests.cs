// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Db;
using Nethermind.Db;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.CodeAnalysis.IL;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// Differential fuzzer for the experimental IL JIT: random and mutated contracts run as transactions on two machines,
/// one compiling every code it is offered and one interpreting, which must agree on the result, gas, output, logs,
/// opcode count and state root of every transaction.
/// </summary>
/// <remarks>
/// Not part of the suite. Run it alone, so the JIT's switches are read from what it sets:
/// <c>NEVM_FUZZ_SECONDS=600 dotnet test --project Nethermind.Evm.Test -c release --filter "FullyQualifiedName~IlJitDifferentialFuzz"</c>.
/// <c>NEVM_FUZZ_SEED</c> picks the run, <c>NEVM_FUZZ_THREADS</c> the workers, <c>NEVM_FUZZ_FORK</c> the fork
/// (Cancun, Prague, Osaka or Amsterdam), <c>NEVM_FUZZ_REPLAY</c> one case seed to rerun. A divergence is shrunk and
/// written to <c>NEVM_FUZZ_OUT</c> (the temp directory by default). A run must also run nine in ten opcodes compiled.
/// <c>NEVM_FUZZ_PARTIAL=1</c> leaves random regions of each code not ready, as the background compiler does while it
/// prepares a code, <c>NEVM_FUZZ_CANCEL=1</c> runs every transaction cancelable, and <c>NEVM_FUZZ_EVICT=1</c> keeps
/// compiling large codes through the cache meanwhile, so code is evicted while frames run it and compiled again.
/// <c>NEVM_FUZZ_ATTACHED=1</c> builds the compiling machine as nodes do, given no runner, so the JIT attaches itself
/// and the storage-read shortcut stays on beside it, and compares it with the interpreter, the shortcut on too; codes
/// then call a storage reader the shortcut serves. The tests that compile in the background, as nodes do, run with
/// <c>NETHERMIND_EVM_JIT=0</c> and without <c>NETHERMIND_EVM_JIT_SYNC</c>, in a process of their own.
/// </remarks>
[TestFixture]
[Explicit("Long-running differential fuzzer for the IL JIT")]
public class IlJitDifferentialFuzzTests
{
    private static readonly Address Sender = TestItem.AddressA;
    private static readonly Address Miner = TestItem.AddressD;
    private static readonly Address[] Contracts = [.. Enumerable.Range(1, 4).Select(static i => new Address($"0x00000000000000000000000000000000c0de{i:x4}"))];

    private static readonly bool Attached = Environment.GetEnvironmentVariable("NEVM_FUZZ_ATTACHED") == "1";
    private static readonly Address Reader = new("0x00000000000000000000000000000000c0de0100");
    // PUSH1 4 CALLDATALOAD SLOAD PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN: returns its storage at the word after the
    // selector. Its frame uses 21 gas besides the SLOAD: two pushes and CALLDATALOAD, a push and MSTORE with a
    // one-word expansion, and the two pushes before RETURN.
    private static readonly byte[] ReaderCode = Bytes.FromHexString("6004355460005260206000f3");
    private const uint ReaderSelector = 0x1e2aea06;
    private const ulong ReaderBaseGas = 21;

    private static void DeployReader(IWorldState state, IReleaseSpec spec)
    {
        state.CreateAccount(Reader, 0);
        state.InsertCode(Reader, ReaderCode, spec);
        for (ulong slot = 0; slot < 8; slot++)
            state.Set(new StorageCell(Reader, slot), 7 * slot + 1);
    }

    private static readonly ISpecProvider SpecProvider = MainnetSpecProvider.Instance;

    [Test]
    public void Jit_matches_the_interpreter()
    {
        CompileSynchronously();
        ForkActivation fork = Fork();
        if (Attached)
            Assert.That(ReadOpCodes(attached: true, fork), Is.LessThan(ReadOpCodes(attached: false, fork)), "precondition: on this fork a machine the JIT attached itself to serves storage reads without their frames");
        string outDir = Environment.GetEnvironmentVariable("NEVM_FUZZ_OUT") ?? Path.GetTempPath();

        if (ulong.TryParse(Environment.GetEnvironmentVariable("NEVM_FUZZ_REPLAY"), NumberStyles.None, CultureInfo.InvariantCulture, out ulong replay))
        {
            Fuzzer fuzzer = new(fork);
            string? report = fuzzer.RunSeed(replay, verbose: true);
            TestContext.Out.WriteLine(fuzzer.Log.ToString());
            Assert.That(report, Is.Null, report);
            return;
        }

        int seconds = int.TryParse(Environment.GetEnvironmentVariable("NEVM_FUZZ_SECONDS"), out int s) ? s : 60;
        ulong seed = ulong.TryParse(Environment.GetEnvironmentVariable("NEVM_FUZZ_SEED"), out ulong sd) ? sd : (ulong)Environment.TickCount64;
        int threads = int.TryParse(Environment.GetEnvironmentVariable("NEVM_FUZZ_THREADS"), out int t) ? t : Math.Max(1, Environment.ProcessorCount / 2);
        long deadline = Stopwatch.GetTimestamp() + seconds * Stopwatch.Frequency;

        long cases = 0, transactions = 0, jitRuns = 0, jitDeclines = 0, jitOps = 0, totalOps = 0, evictedRuns = 0, recompiledRuns = 0;
        bool evict = Environment.GetEnvironmentVariable("NEVM_FUZZ_EVICT") == "1";
        bool churnDone = false;
        long churned = 0, collections = 0;
        Thread? churn = evict ? StartEvictionChurn(() => Volatile.Read(ref churnDone), () => Interlocked.Increment(ref churned)) : null;
        Thread collector = StartCollector(() => Volatile.Read(ref churnDone), () => collections++);
        List<string> failures = [];
        Thread[] workers = new Thread[threads];
        for (int w = 0; w < threads; w++)
        {
            int worker = w;
            workers[w] = new Thread(() =>
            {
                Fuzzer fuzzer = new(fork);
                for (ulong i = 0; Stopwatch.GetTimestamp() < deadline; i++)
                {
                    ulong caseSeed = Mix(seed, (ulong)worker, i);
                    string? report;
                    try
                    {
                        report = fuzzer.RunSeed(caseSeed, verbose: false);
                    }
                    catch (Exception e)
                    {
                        report = $"seed {caseSeed}: {e}";
                    }

                    Interlocked.Increment(ref cases);
                    if (report is null)
                        continue;

                    string file = Path.Combine(outDir, $"nevm-jit-fuzz-{caseSeed}.txt");
                    File.WriteAllText(file, report);
                    lock (failures)
                    {
                        failures.Add($"case {caseSeed}: {file}");
                        if (failures.Count >= 8) deadline = 0;
                    }
                }

                Interlocked.Add(ref transactions, fuzzer.Transactions);
                Interlocked.Add(ref jitRuns, fuzzer.JitRuns);
                Interlocked.Add(ref jitDeclines, fuzzer.JitDeclines);
                Interlocked.Add(ref jitOps, fuzzer.JitOps);
                Interlocked.Add(ref totalOps, fuzzer.TotalOps);
                Interlocked.Add(ref evictedRuns, fuzzer.EvictedRuns);
                Interlocked.Add(ref recompiledRuns, fuzzer.RecompiledRuns);
            }, 64 * 1024 * 1024)
            { IsBackground = true };
            workers[w].Start();
        }

        foreach (Thread worker in workers) worker.Join();
        Volatile.Write(ref churnDone, true);
        churn?.Join();
        collector.Join();

        double compiled = (double)jitOps / Math.Max(1, totalOps);
        string summary = string.Create(CultureInfo.InvariantCulture,
            $"seed {seed}: {cases} cases, {transactions} transactions, JIT ran {jitRuns} offers and declined {jitDeclines}, " +
            $"ran {jitOps} of {totalOps} opcodes ({100 * compiled:F1}%) compiled{(CountingJitRunner.Partial ? " with regions left unready at random" : "")}{(Attached ? " on a machine the JIT attached itself to, storage reads served" : "")}, " +
            $"{failures.Count} divergent, {collections} collections for compiled code{(evict ? $"; {churned} large codes compiled meanwhile, {evictedRuns} runs on code evicted by their end, {recompiledRuns} on code compiled again" : "")}");
        TestContext.Out.WriteLine(summary);
        File.AppendAllText(Path.Combine(outDir, "nevm-jit-fuzz-summary.txt"), summary + Environment.NewLine);
        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
        // Every code is compiled on its first entry, so the interpreter only runs what the JIT hands back: blocks that
        // would fault or run out of gas, unsupported opcodes, the rest of a frame after one.
        if (!CountingJitRunner.Partial && !evict)
            Assert.That(compiled, Is.GreaterThanOrEqualTo(MinCompiledFraction), summary);
    }

    /// <summary>
    /// Compiles distinct 24 KB codes through the cache, hotter than any other, until <paramref name="done"/>, so the
    /// cache evicts every code frames did not run as much of; a half-life of work passes between them, so each is
    /// hotter than those before it too.
    /// </summary>
    private static Thread StartEvictionChurn(Func<bool> done, Action counted)
    {
        Thread churn = new(() =>
        {
            OpcodeBodySet bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(SpecProvider.GetSpec(Fork()));
            byte[] body = Shapes().First(static x => x.Name == "arith_dyn").Make(IlJitLimits.MaxCodeSize - 6);
            for (int i = 0; !done(); i++)
            {
                IlJitHeat.Count(new IlJitState(), 1L << IlJitLimits.HeatHalfLifeLog2);
                CodeInfo info = new(Distinct(body, 9_000_000 + i));
                IlJitState state = new();
                IlJitCache.Evicted evicted = default;
                IlJitCode? compiled = IlJitCache.MakeRoom(state.CompiledSize(info.CodeSpan.Length), int.MaxValue, ref evicted)
                    ? IlJitCompiler.Compile(info, bodies, long.MaxValue)
                    : null;
                if (compiled is not null && IlJitCache.TryAdd(state, compiled, int.MaxValue, ref evicted))
                {
                    counted();
                    continue;
                }

                Thread.Yield();
            }
        })
        { IsBackground = true };
        churn.Start();
        return churn;
    }

    /// <summary>
    /// Collects every few milliseconds while code no longer kept holds a sixteenth of the bound, until
    /// <paramref name="done"/>: the cache waits for collections to free it, which a node's own allocations bring and a
    /// fuzzer's run far fewer of.
    /// </summary>
    private static Thread StartCollector(Func<bool> done, Action collected)
    {
        Thread collector = new(() =>
        {
            while (!done())
            {
                if (IlJitCache.ReleasedBytes > IlJitLimits.MaxLiveBytes / 16)
                {
                    GC.Collect();
                    collected();
                }

                Thread.Sleep(10);
            }
        })
        { IsBackground = true };
        collector.Start();
        return collector;
    }

    /// <summary>The share of opcodes a default fuzz run must run compiled.</summary>
    private const double MinCompiledFraction = 0.9;

    /// <summary>Shapes the fuzzer caught, each run as the only contract once at each gas limit in a range.</summary>
    /// <remarks>Each would diverge with the fault it is named for.</remarks>
    [TestCase("602a6000525b602b595261000e565b00", 21_000, 21_100,
        TestName = "MSTORE expanding memory by the gas a JUMP keeps for its JUMPDEST")]
    [TestCase("602a6000525b602b59526001610010575b00", 21_000, 21_100,
        TestName = "MSTORE expanding memory by the gas a JUMPI keeps for its JUMPDEST")]
    [TestCase("60aa60bb5b905060a0519060005500", 100_000, 100_000,
        TestName = "Word read from the slot an MLOAD body overwrote")]
    [TestCase("60aa60bb5b9060a051509060005500", 100_000, 100_000,
        TestName = "Word read from a slot the slow path wrote another word to")]
    public void Jit_matches_the_interpreter_on(string code, int firstGas, int lastGas)
    {
        CompileSynchronously();
        string? report = new Fuzzer(Fork()).RunGasRange(Bytes.FromHexString(code), (ulong)firstGas, (ulong)lastGas);
        Assert.That(report, Is.Null, report);
    }

    /// <summary>
    /// SHL, SHR and SAR by amounts pushed before a JUMPDEST, which the block after it cannot know, and SIGNEXTEND of a
    /// word pushed before one from a byte index pushed after it: each byte and limb boundary, either side of it, and
    /// past the word.
    /// </summary>
    /// <remarks>
    /// The word is negative with every byte distinct and signs of both kinds among them, and each result is stored, so a
    /// limb taken from the wrong place, a carry lost or kept at a whole-limb shift, or a sign taken from the wrong byte
    /// or left unfilled changes the state root.
    /// </remarks>
    [TestCase((byte)0x1b, false, TestName = "SHL by run-time amounts")]
    [TestCase((byte)0x1c, false, TestName = "SHR by run-time amounts")]
    [TestCase((byte)0x1d, false, TestName = "SAR by run-time amounts")]
    [TestCase((byte)0x0b, true, TestName = "SIGNEXTEND of a run-time word from constant bytes")]
    public void Jit_matches_the_interpreter_on_operand_sweep(byte opcode, bool constantOperand)
    {
        CompileSynchronously();
        string[] operands = ["00", "01", "06", "07", "08", "0f", "10", "17", "18", "1e", "1f", "20", "3f", "40", "41", "7f", "80", "81", "bf", "c0", "c1", "ff", "0100", "0101", "010000000000000001"];
        List<byte> code = [];
        for (int i = 0; i < operands.Length; i++)
        {
            code.Add(0x7f);
            code.AddRange(Bytes.FromHexString("f0e1d2c3b4a5968778695a4b3c2d1e0f00112233445566778899aabbccddeeff"));
            if (constantOperand)
                code.Add(0x5b);
            byte[] operand = Bytes.FromHexString(operands[i]);
            code.Add((byte)(0x5f + operand.Length));
            code.AddRange(operand);
            if (!constantOperand)
                code.Add(0x5b);
            code.Add(opcode);
            code.Add(0x60);
            code.Add((byte)i);
            code.Add(0x55);
        }

        code.Add(0x00);
        string? report = new Fuzzer(Fork()).RunGasRange([.. code], 1_000_000, 1_000_000);
        Assert.That(report, Is.Null, report);
    }

    /// <summary>Has the JIT compile on the thread that offers a code, so it runs compiled from its first frame.</summary>
    private static void CompileSynchronously()
    {
        // Read once by the JIT; the fixture must be the first in the process to touch it.
        Environment.SetEnvironmentVariable(IlJitOptions.SynchronousVariable, "1");
        Assume.That(IlJitOptions.Synchronous, Is.True, "run the fuzzer alone, so it can switch the JIT to compile synchronously");
    }

    /// <summary>
    /// The opcodes a transaction that reads the storage reader's storage runs, on a machine the JIT attached itself to
    /// or on one given a runner, which runs the reader's frame: fewer where the read is served without its frame.
    /// </summary>
    private static int ReadOpCodes(bool attached, ForkActivation fork)
    {
        IReleaseSpec spec = SpecProvider.GetSpec(fork);
        StorageReadCallRegistry reads = new();
        reads.Register(new StorageReadCall(ValueKeccak.Compute(ReaderCode), ReaderSelector, ReaderBaseGas, spec));
        using World world = attached ? World.Attached(new CountingJitRunner(), reads) : new(new DecliningRunner());
        // MSTORE(0, selector << 224); MSTORE(4, 3); STATICCALL(GAS, reader, 0, 36, 64, 32); STOP.
        byte[] caller = Bytes.FromHexString($"63{ReaderSelector:x8}60e01b5f52" + "6003600452" + "6020604060245f73" + Reader.Bytes.ToHexString() + "5afa00");
        Deploy(world, spec, (Contracts[0], caller));
        DeployReader(world.State, spec);
        world.State.Commit(spec);
        Call(world, new BlockExecutionContext(Header(fork), spec), spec, Contracts[0]);
        return world.Machine.OpCodeCount;
    }

    private static ForkActivation Fork() => Environment.GetEnvironmentVariable("NEVM_FUZZ_FORK") switch
    {
        "Cancun" => MainnetSpecProvider.CancunActivation,
        "Prague" => MainnetSpecProvider.PragueActivation,
        "Amsterdam" => MainnetSpecProvider.AmsterdamActivation,
        _ => MainnetSpecProvider.OsakaActivation,
    };

    /// <summary>
    /// Reports what compiling each large code in the benchmark workloads under <c>NEVM_JIT_WORKLOADS</c> costs: IL bytes,
    /// regions, the memory it is counted for, milliseconds emitting IL and milliseconds the runtime takes to compile it.
    /// </summary>
    [Test]
    public void Compile_cost()
    {
        string? directory = Environment.GetEnvironmentVariable("NEVM_JIT_WORKLOADS");
        Assume.That(directory, Is.Not.Null, "set NEVM_JIT_WORKLOADS to a directory of workload JSON files");
        OpcodeBodySet bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Osaka.Instance);
        List<(string Name, byte[] Code)> codes = [];
        foreach (string file in Directory.GetFiles(directory!, "*.json").Order())
        {
            using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            if (!document.RootElement.TryGetProperty("pre", out System.Text.Json.JsonElement pre))
                continue;
            foreach (System.Text.Json.JsonProperty account in pre.EnumerateObject())
            {
                if (account.Value.TryGetProperty("code", out System.Text.Json.JsonElement code) && Bytes.FromHexString(code.GetString()!) is { Length: >= 2000 } bytes)
                    codes.Add(($"{Path.GetFileNameWithoutExtension(file)} {account.Name[..10]}", bytes));
            }
        }

        // The first compile also compiles the compiler.
        foreach ((string _, byte[] code) in codes.Take(1))
            IlJitCompiler.Compile(new CodeInfo(code), bodies, long.MaxValue)?.Prepare(long.MaxValue, yields: false);

        StringBuilder report = new();
        foreach ((string name, byte[] code) in codes)
        {
            long start = Stopwatch.GetTimestamp();
            IlJitCode? compiled = IlJitCompiler.Compile(new CodeInfo(code), bodies, long.MaxValue);
            long emitted = Stopwatch.GetTimestamp();
            compiled?.Prepare(long.MaxValue, yields: false);
            long prepared = Stopwatch.GetTimestamp();
            report.AppendLine(CultureInfo.InvariantCulture,
                $"{name,-48} {code.Length,6} B {compiled?.Regions.Length ?? 0,4} regions {compiled?.IlBytes ?? 0,9} IL B {(compiled?.Size ?? 0) >> 10,7} KiB  emit {Stopwatch.GetElapsedTime(start, emitted).TotalMilliseconds,7:F1} ms  runtime {Stopwatch.GetElapsedTime(emitted, prepared).TotalMilliseconds,7:F1} ms");
        }

        TestContext.Out.WriteLine(report.ToString());
        File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("NEVM_FUZZ_OUT") ?? Path.GetTempPath(), "nevm-jit-compile-cost.txt"), report.ToString());
    }

    /// <summary>Exactness at the 1024-word stack bound, at every gas limit around a block that reaches it.</summary>
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(16)]
    public void Jit_matches_the_interpreter_at_the_stack_bound(int headroom)
    {
        CompileSynchronously();
        List<byte> code = [];
        // 1024 - headroom words, through a JUMPDEST so the block at the bound starts at a label.
        for (int i = 0; i < 1024 - headroom; i++) code.Add(0x5f);
        code.Add(0x5b);
        // A block that grows the stack by headroom + 1 with DUPs and an inline ADD in between, then stores.
        for (int i = 0; i <= headroom; i++)
        {
            code.Add(0x80);
            if (i % 3 == 2)
            {
                code.Add(0x80);
                code.Add(0x01);
            }
        }

        code.AddRange((byte[])[0x60, 0x07, 0x55, 0x00]);
        ulong gas = 21_000 + 2 * (ulong)(1024 - headroom);
        string? report = new Fuzzer(Fork()).RunGasRange([.. code], gas, gas + 400);
        Assert.That(report, Is.Null, report);
        // And the exact bound: 1024 words then one more push.
        string? edge = new Fuzzer(Fork()).RunGasRange([.. Enumerable.Repeat((byte)0x5f, 1024), 0x5b, 0x5f, 0x5f, 0x00], 23_000, 23_200);
        Assert.That(edge, Is.Null, edge);
    }

    /// <summary>
    /// A loop whose halves are in different regions, so each iteration crosses regions twice, run compiled for 16M gas on
    /// a 256 KiB thread stack: regions continue into each other without growing the native stack.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void Jit_runs_a_loop_across_regions_on_a_small_stack(bool dynamicJumps)
    {
        CompileSynchronously();
        byte[] code = CrossRegionLoop(dynamicJumps);
        IlJitCode compiled = IlJitCompiler.Compile(new CodeInfo(code), VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(SpecProvider.GetSpec(Fork())), long.MaxValue)!;
        int first = Array.IndexOf(code, (byte)0x5b);
        int second = Array.IndexOf(code, (byte)0x5b, first + 1);
        Assert.That(compiled.JumpTargets[first] >> 16, Is.Not.EqualTo(compiled.JumpTargets[second] >> 16), "the loop must span regions");

        string? report = null;
        Exception? error = null;
        long jitOps = 0;
        Thread thread = new(() =>
        {
            try
            {
                Fuzzer fuzzer = new(Fork());
                report = fuzzer.RunGasRange(code, 16_000_000, 16_000_000);
                jitOps = fuzzer.JitOps;
            }
            catch (Exception e)
            {
                error = e;
            }
        }, 256 * 1024);
        thread.Start();
        thread.Join();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error, Is.Null);
            Assert.That(report, Is.Null, report);
            Assert.That(jitOps, Is.GreaterThan(1_000_000), "the loop must run compiled");
        }
    }

    /// <summary>A loop whose two halves sit in different regions: 125 bytes of pushes and pops come before it.</summary>
    private static byte[] CrossRegionLoop(bool dynamicJumps)
    {
        List<byte> c = [0x5f];
        for (int i = 0; i < (dynamicJumps ? 61 : 62); i++)
            c.AddRange((byte[])[0x5f, 0x50]);
        int head = c.Count;
        c.Add(0x5b);
        int patch = c.Count + (dynamicJumps ? 2 : 1);
        c.AddRange(dynamicJumps ? [0x34, 0x61, 0, 0, 0x01, 0x56] : [0x61, 0, 0, 0x56]);
        int tail = c.Count;
        c.Add(0x5b);
        // CALLVALUE (zero) added to the target keeps the jump dynamic.
        c.AddRange(dynamicJumps ? [0x34, 0x61, (byte)(head >> 8), (byte)head, 0x01, 0x56] : [0x61, (byte)(head >> 8), (byte)head, 0x56]);
        c[patch] = (byte)(tail >> 8);
        c[patch + 1] = (byte)tail;
        return [.. c];
    }

    /// <summary>
    /// Reports what compiling the costliest shapes of code costs, at sizes up to the deployed-code limit: regions, IL,
    /// the memory counted for it, milliseconds emitting, preparing, and the slowest region, and the working set it adds.
    /// <c>NEVM_JIT_SHAPES</c> picks shapes, by comma-separated name.
    /// </summary>
    [Test]
    public void Compile_cost_of_adversarial_shapes()
    {
        OpcodeBodySet bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(SpecProvider.GetSpec(Fork()));
        // The first compile also compiles the compiler.
        IlJitCompiler.Compile(new CodeInfo(CrossRegionLoop(false)), bodies, long.MaxValue)?.Prepare(long.MaxValue, yields: false);
        string[]? only = Environment.GetEnvironmentVariable("NEVM_JIT_SHAPES")?.Split(',');
        StringBuilder report = new();
        report.AppendLine("shape size regions ilBytes sizeKiB emitMs prepareMs slowestRegionMs wsDeltaMiB");
        foreach ((string name, Func<int, byte[]> make) in Shapes())
        {
            if (only is not null && !only.Contains(name))
                continue;
            foreach (int size in (int[])[0x1800, 0x3000, IlJitLimits.MaxCodeSize])
            {
                byte[] code = make(size);
                FullGc();
                long ws0 = Environment.WorkingSet;
                long start = Stopwatch.GetTimestamp();
                IlJitCode? compiled = IlJitCompiler.Compile(new CodeInfo(code), bodies, long.MaxValue);
                long emitted = Stopwatch.GetTimestamp();
                double slowest = 0;
                for (int r = 0; r < (compiled?.Regions.Length ?? 0); r++)
                {
                    long regionStart = Stopwatch.GetTimestamp();
                    IlJitFrame probe = new() { Entry = IlJitCode.NoLabel };
                    compiled!.Regions[r](ref probe);
                    slowest = Math.Max(slowest, Stopwatch.GetElapsedTime(regionStart).TotalMilliseconds);
                }

                long prepared = Stopwatch.GetTimestamp();
                string line = string.Create(CultureInfo.InvariantCulture,
                    $"{name} {size} {compiled?.Regions.Length ?? 0} {compiled?.IlBytes ?? 0} {(compiled?.Size ?? 0) >> 10} {Stopwatch.GetElapsedTime(start, emitted).TotalMilliseconds:F1} {Stopwatch.GetElapsedTime(emitted, prepared).TotalMilliseconds:F1} {slowest:F1} {(Environment.WorkingSet - ws0) / 1048576.0:F1}");
                report.AppendLine(line);
                TestContext.Out.WriteLine(line);
                GC.KeepAlive(compiled);
            }
        }

        File.WriteAllText(Path.Combine(OutDir, "nevm-jit-adversarial-compile-cost.txt"), report.ToString());
    }

    /// <summary>
    /// Compiles <c>NEVM_JIT_MEMCOUNT</c> distinct codes of shape <c>NEVM_JIT_MEMSHAPE</c> and <c>NEVM_JIT_MEMSIZE</c>
    /// bytes, every region, and keeps them: the working set they add must not exceed what they are counted for by more
    /// than half, or the bound on compiled code would not bound memory.
    /// </summary>
    [Test]
    public void Compiled_code_memory()
    {
        int count = int.TryParse(Environment.GetEnvironmentVariable("NEVM_JIT_MEMCOUNT"), out int n) ? n : 2000;
        string shape = Environment.GetEnvironmentVariable("NEVM_JIT_MEMSHAPE") ?? "generator";
        int size = int.TryParse(Environment.GetEnvironmentVariable("NEVM_JIT_MEMSIZE"), out int s) ? s : 400;
        OpcodeBodySet bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(SpecProvider.GetSpec(Fork()));
        Func<int, byte[]> make = Shapes().First(x => x.Name == shape).Make;
        IlJitCompiler.Compile(new CodeInfo(CrossRegionLoop(false)), bodies, long.MaxValue)?.Prepare(long.MaxValue, yields: false);
        FullGc();
        long ws0 = Environment.WorkingSet;
        List<IlJitCode> kept = [with(capacity: count)];
        long counted = 0, regions = 0, il = 0;
        for (int i = 0; i < count; i++)
        {
            byte[] code = shape == "generator" ? new ProgramGenerator(new Random(i), 0).Generate(size) : Distinct(make(size), i);
            IlJitCode? compiled = IlJitCompiler.Compile(new CodeInfo(code), bodies, long.MaxValue);
            if (compiled is null)
                continue;
            compiled.Prepare(long.MaxValue, yields: false);
            kept.Add(compiled);
            counted += compiled.Size;
            regions += compiled.Regions.Length;
            il += compiled.IlBytes;
        }

        FullGc();
        long added = Environment.WorkingSet - ws0;
        string line = string.Create(CultureInfo.InvariantCulture,
            $"{shape} {size} B: {kept.Count} codes, {regions} regions, {il} IL bytes, counted {counted >> 20} MiB, working set +{added >> 20} MiB ({(double)added / Math.Max(1, counted):F2}x)");
        Report("nevm-jit-memory.txt", line);
        GC.KeepAlive(kept);
        Assert.That(added, Is.LessThanOrEqualTo(1.5 * counted), line);
    }

    /// <summary>
    /// Compiles distinct codes through <see cref="IlJitCache"/> past three times its estimated-byte bound, while frames
    /// keep running one hot code. Kept and released estimates obey the cache limits; working-set growth is measured
    /// separately because runtime metadata, allocator retention and collection timing are not exact byte accounting.
    /// <c>NEVM_JIT_MEMSHAPE</c> (one of <see cref="Shapes"/>, the program generator by default) and
    /// <c>NEVM_JIT_MEMSIZE</c> pick the codes.
    /// </summary>
    [Test]
    public void Compile_churn_keeps_hot_code_within_the_bound()
    {
        int size = int.TryParse(Environment.GetEnvironmentVariable("NEVM_JIT_MEMSIZE"), out int s) ? s : 400;
        string shape = Environment.GetEnvironmentVariable("NEVM_JIT_MEMSHAPE") ?? "generator";
        Func<int, byte[]> make = Shapes().First(x => x.Name == shape).Make;
        byte[] template = shape == "generator" ? [] : make(size);
        long target = 3L * IlJitLimits.MaxLiveBytes;
        OpcodeBodySet bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(SpecProvider.GetSpec(Fork()));
        FullGc();
        long ws0 = Environment.WorkingSet;
        IlJitState hotState = new();
        IlJitCode hot = Keep(hotState, new CodeInfo(CrossRegionLoop(true)), bodies, IlJitLimits.MinEntries)!;
        long compiledBytes = 0, maxKept = 0, maxHeld = 0, maxWs = 0, largest = 0;
        int codes = 0, noRoom = 0, collections = 0;
        Stopwatch watch = Stopwatch.StartNew();
        for (int i = 0; compiledBytes < target && noRoom < 100_000; i++)
        {
            // What frames running the hot code do: an epoch of work passes every sixteen codes.
            IlJitHeat.Count(hot, 1 << (IlJitLimits.HeatHalfLifeLog2 - 4));
            byte[] code = shape == "generator" ? new ProgramGenerator(new Random(i), 0).Generate(size) : Distinct(template, i);
            IlJitCode? compiled = Keep(new IlJitState(), new CodeInfo(code), bodies, 1 << 16);
            maxKept = Math.Max(maxKept, IlJitCache.LiveBytes);
            maxHeld = Math.Max(maxHeld, IlJitCache.LiveBytes + IlJitCache.ReleasedBytes);
            maxWs = Math.Max(maxWs, Environment.WorkingSet - ws0);
            if (compiled is null)
            {
                noRoom++;
                if (IlJitCache.ReleasedBytes > 0)
                {
                    GC.Collect();
                    collections++;
                }

                continue;
            }

            codes++;
            compiledBytes += compiled.Size;
            largest = Math.Max(largest, compiled.Size);
        }

        for (int i = 0; i < 20; i++)
        {
            Thread.Sleep(250);
            maxWs = Math.Max(maxWs, Environment.WorkingSet - ws0);
        }

        string line = string.Create(CultureInfo.InvariantCulture,
            $"churn of {shape} {size} B codes: {codes} compiled ({compiledBytes >> 20} MiB counted) in {watch.Elapsed.TotalSeconds:F1} s, {noRoom} found no room, {collections} collections; " +
            $"kept at most {maxKept >> 20} MiB, held at most {maxHeld >> 20} MiB, working set at most +{maxWs >> 20} MiB ({(double)maxWs / IlJitLimits.MaxLiveBytes:F2}x) against a bound of {IlJitLimits.MaxLiveBytes >> 20} MiB, settled +{(Environment.WorkingSet - ws0) >> 20} MiB");
        Report("nevm-jit-memory.txt", line);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(compiledBytes, Is.GreaterThanOrEqualTo(target), line);
            Assert.That(hot.IsEvicted, Is.False, line);
            Assert.That(hotState.Code, Is.SameAs(hot), line);
            Assert.That(maxKept, Is.LessThanOrEqualTo(IlJitLimits.MaxLiveBytes), line);
            Assert.That(maxHeld, Is.LessThanOrEqualTo(IlJitLimits.MaxLiveBytes + largest), line);
            Assert.That(maxWs, Is.LessThanOrEqualTo(1.5 * IlJitLimits.MaxLiveBytes), line);
        }
    }

    /// <summary>Compiles <paramref name="codeInfo"/> for <paramref name="state"/> at <paramref name="heat"/> as the JIT does; null when the cache made no room for it.</summary>
    private static IlJitCode? Keep(IlJitState state, CodeInfo codeInfo, OpcodeBodySet bodies, int heat)
    {
        IlJitCache.Evicted evicted = default;
        if (!IlJitCache.MakeRoom(state.CompiledSize(codeInfo.CodeSpan.Length), heat, ref evicted))
            return null;
        IlJitCode? compiled = IlJitCompiler.Compile(codeInfo, bodies, long.MaxValue);
        if (compiled is null || !IlJitCache.TryAdd(state, compiled, heat, ref evicted))
            return null;
        compiled.Prepare(long.MaxValue, yields: false);
        return compiled;
    }

    /// <summary>Has all the cache keeps age cold and evicts it, so a test starts with the whole bound.</summary>
    private static void EmptyJitCache()
    {
        IlJitHeat.Count(new IlJitState(), 31L << IlJitLimits.HeatHalfLifeLog2);
        // Each offer passes a bounded number of codes; tests run before may have left many.
        for (int i = 0; i < 1 << 12 && IlJitCache.LiveBytes > 0; i++)
            IlJitCache.MakeRoom(IlJitLimits.MaxLiveBytes, 1);
        FullGc();
        IlJitCache.MakeRoom(0, 0);
    }

    /// <summary>
    /// The JIT as nodes run it: one code run on Osaka and, every <paramref name="praguePeriod"/> frames, on Prague, where
    /// CLZ is invalid, as block processing and calls on an older block do. Code for both is compiled once and kept: after
    /// it is ready every frame on either fork runs compiled, and each matches the interpreter.
    /// </summary>
    [TestCase(0)]
    [TestCase(10)]
    [TestCase(2)]
    public void Code_compiled_for_two_forks_is_kept_for_both(int praguePeriod)
    {
        CompileInBackground();
        // A counted loop, then CLZ of 0x80 stored, then a large unreachable tail that makes compiling slow.
        byte[] code = [.. Bytes.FromHexString("6100c85b60019003806100035750" + "60801e5f5500"), .. new ProgramGenerator(new Random(5 + praguePeriod), 0).Generate(20_000)];
        code = code[..Math.Min(code.Length, IlJitLimits.MaxCodeSize)];
        TrackingRunner runner = new(code);
        using World jit = new(runner);
        using World interpreter = new(new DecliningRunner());
        IReleaseSpec osaka = SpecProvider.GetSpec(MainnetSpecProvider.OsakaActivation);
        IReleaseSpec prague = SpecProvider.GetSpec(MainnetSpecProvider.PragueActivation);
        Deploy(jit, osaka, (Contracts[0], code));
        Deploy(interpreter, osaka, (Contracts[0], code));
        BlockExecutionContext osakaContext = new(Header(MainnetSpecProvider.OsakaActivation), osaka);
        BlockExecutionContext pragueContext = new(Header(MainnetSpecProvider.PragueActivation), prague);
        OpcodeBodySet osakaBodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(osaka);
        OpcodeBodySet pragueBodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(prague);

        double cpu0 = CompilerCpuSeconds();
        long deadline = Stopwatch.GetTimestamp() + 60 * Stopwatch.Frequency;
        string? divergence = null;
        long measured = 0, compiled = 0;
        for (long i = 0, readyAt = -1; divergence is null && (readyAt < 0 ? Stopwatch.GetTimestamp() < deadline : i <= readyAt + 200); i++)
        {
            bool isPrague = praguePeriod > 0 && i % praguePeriod == 0;
            BlockExecutionContext context = isPrague ? pragueContext : osakaContext;
            IReleaseSpec spec = isPrague ? prague : osaka;
            long before = runner.CompiledFrames;
            string a = Execute(jit, context, spec);
            string b = Execute(interpreter, context, spec);
            if (a != b)
                divergence = $"frame {i} on {(isPrague ? "Prague" : "Osaka")}: JIT {a} / interpreter {b}";
            if (readyAt >= 0)
            {
                measured++;
                if (runner.CompiledFrames > before) compiled++;
            }
            else if (runner.TrackedInfo?.FrameCodeRunnerState is IlJitState state && IsReady(state, osakaBodies) && (praguePeriod == 0 || IsReady(state, pragueBodies)))
            {
                readyAt = i;
            }

            Thread.Sleep(1);
        }

        int compiles = (runner.TrackedInfo?.FrameCodeRunnerState as IlJitState)?.Compiles ?? 0;
        string line = string.Create(CultureInfo.InvariantCulture,
            $"Prague every {praguePeriod} frames: {compiles} compiles; once ready {compiled} of {measured} frames ran compiled; compiler CPU {CompilerCpuSeconds() - cpu0:F1} s; divergence: {divergence ?? "none"}");
        Report("nevm-jit-async.txt", line);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(divergence, Is.Null, line);
            Assert.That(measured, Is.EqualTo(200), line);
            Assert.That(compiled, Is.EqualTo(measured), line);
            Assert.That(compiles, Is.EqualTo(praguePeriod == 0 ? 1 : 2), line);
        }

        static bool IsReady(IlJitState state, OpcodeBodySet bodies) => state.Find(bodies) is { IsPartial: false };

        static string Execute(World world, in BlockExecutionContext context, IReleaseSpec spec)
        {
            OutcomeTracer tracer = new();
            TransactionResult result = Call(world, context, spec, Contracts[0], tracer);
            world.State.RecalculateStateRoot();
            return $"{result.Error}/{result.EvmExceptionType} ops={world.Machine.OpCodeCount} {tracer.Result} root={world.State.StateRoot}";
        }
    }

    /// <summary>
    /// The JIT as nodes run it, under concurrency: pairs of threads run the same fuzz cases, one a case behind, so a code
    /// is compiled in the background, published and prepared region by region while frames on other threads run it;
    /// each transaction against the interpreter. <c>NEVM_FUZZ_SECONDS</c>, <c>NEVM_FUZZ_THREADS</c> and
    /// <c>NEVM_FUZZ_SEED</c> as for <see cref="Jit_matches_the_interpreter"/>.
    /// </summary>
    [Test]
    public void Jit_matches_the_interpreter_compiling_in_the_background()
    {
        CompileInBackground();
        int seconds = int.TryParse(Environment.GetEnvironmentVariable("NEVM_FUZZ_SECONDS"), out int s) ? s : 120;
        int threads = int.TryParse(Environment.GetEnvironmentVariable("NEVM_FUZZ_THREADS"), out int t) ? t : 8;
        ulong seed = ulong.TryParse(Environment.GetEnvironmentVariable("NEVM_FUZZ_SEED"), out ulong sd) ? sd : 7;
        long deadline = Stopwatch.GetTimestamp() + seconds * Stopwatch.Frequency;
        long cases = 0, transactions = 0, jitOps = 0, totalOps = 0;
        List<string> failures = [];
        Thread[] workers = new Thread[threads];
        for (int w = 0; w < threads; w++)
        {
            int worker = w;
            workers[w] = new Thread(() =>
            {
                Fuzzer fuzzer = new(Fork());
                for (ulong i = (ulong)(worker % 2); Stopwatch.GetTimestamp() < deadline; i++)
                {
                    ulong caseSeed = Mix(seed, (ulong)(worker / 2), i / 3);
                    string? report;
                    try
                    {
                        report = fuzzer.RunSeed(caseSeed, verbose: false);
                    }
                    catch (Exception e)
                    {
                        report = $"seed {caseSeed}: {e}";
                    }

                    Interlocked.Increment(ref cases);
                    if (report is null)
                        continue;
                    string file = Path.Combine(OutDir, $"nevm-jit-background-{caseSeed}-{worker}.txt");
                    File.WriteAllText(file, report);
                    lock (failures)
                    {
                        failures.Add($"case {caseSeed}: {file}");
                        if (failures.Count >= 8) deadline = 0;
                    }
                }

                Interlocked.Add(ref transactions, fuzzer.Transactions);
                Interlocked.Add(ref jitOps, fuzzer.JitOps);
                Interlocked.Add(ref totalOps, fuzzer.TotalOps);
            }, 16 * 1024 * 1024)
            { IsBackground = true };
            workers[w].Start();
        }

        foreach (Thread worker in workers) worker.Join();
        Report("nevm-jit-background-summary.txt", string.Create(CultureInfo.InvariantCulture,
            $"background seed {seed}: {cases} cases, {transactions} transactions, ran {jitOps} of {totalOps} opcodes ({100.0 * jitOps / Math.Max(1, totalOps):F1}%) compiled, {failures.Count} divergent"));
        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
    }

    /// <summary>Has the JIT compile as nodes run it, in the background once a code is hot.</summary>
    private static void CompileInBackground() =>
        Assume.That(IlJitOptions.IsEnabled && !IlJitOptions.Synchronous, "run alone with NETHERMIND_EVM_JIT=0 and without NETHERMIND_EVM_JIT_SYNC");

    private static string OutDir => Environment.GetEnvironmentVariable("NEVM_FUZZ_OUT") ?? Path.GetTempPath();

    private static void Report(string file, string line)
    {
        TestContext.Out.WriteLine(line);
        File.AppendAllText(Path.Combine(OutDir, file), line + Environment.NewLine);
    }

    private static void FullGc()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    /// <summary>CPU seconds the background compiler thread used.</summary>
    private static double CompilerCpuSeconds()
    {
        double total = 0;
        foreach (string task in Directory.GetDirectories("/proc/self/task"))
        {
            try
            {
                if (!File.ReadAllText(Path.Combine(task, "comm")).StartsWith("Nethermind EVM", StringComparison.Ordinal))
                    continue;
                string stat = File.ReadAllText(Path.Combine(task, "stat"));
                string[] fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                total += (long.Parse(fields[11], CultureInfo.InvariantCulture) + long.Parse(fields[12], CultureInfo.InvariantCulture)) / 100.0;
            }
            catch (IOException)
            {
                // The thread exited.
            }
        }

        return total;
    }

    private static BlockHeader Header(ForkActivation fork) =>
        Build.A.BlockHeader.WithNumber(fork.BlockNumber).WithTimestamp(fork.Timestamp ?? 0).WithGasLimit(60_000_000)
            .WithBeneficiary(Miner).WithBaseFee(1).WithBlobGasUsed(0).WithExcessBlobGas(0).WithParentBeaconBlockRoot(TestItem.KeccakG).TestObject;

    private static void Deploy(World world, IReleaseSpec spec, (Address Address, byte[] Code) contract)
    {
        if (!world.State.AccountExists(Sender))
            world.State.CreateAccount(Sender, 1_000_000_000.Ether);
        world.State.CreateAccount(contract.Address, 0);
        world.State.InsertCode(contract.Address, contract.Code, spec);
        world.State.Commit(spec);
    }

    private static TransactionResult Call(World world, in BlockExecutionContext context, IReleaseSpec spec, Address to, OutcomeTracer? tracer = null, long gas = 1_000_000, byte[]? data = null)
    {
        Transaction call = Build.A.Transaction.WithGasLimit((ulong)gas).WithGasPrice(2).To(to).WithData(data ?? [])
            .WithNonce(world.State.GetNonce(Sender)).WithSenderAddress(Sender).TestObject;
        context.Header.GasUsed = 0;
        TransactionResult result = world.Processor.Execute(call, context, tracer ?? new OutcomeTracer());
        world.State.Commit(spec);
        return result;
    }

    /// <summary>Forwards to the JIT and records compiled frames of one code for fork-parity checks.</summary>
    private sealed class TrackingRunner(byte[] tracked) : FrameCodeRunner<EthereumGasPolicy>
    {
        public CodeInfo? TrackedInfo;
        public long CompiledFrames;

        protected internal override EvmExceptionType Run(VirtualMachine<EthereumGasPolicy> vm, CodeInfo codeInfo, OpcodeBodySet bodies,
            scoped ref EvmStack stack, scoped ref EthereumGasPolicy gas, ref nint programCounter, ref int opCodesSincePoll, FrameRunFlags flags)
        {
            bool isTracked = ReferenceEquals(codeInfo, TrackedInfo) || (TrackedInfo is null && codeInfo.CodeSpan.SequenceEqual(tracked));
            if (isTracked)
                TrackedInfo = codeInfo;

            int before = vm.OpCodeCount;
            EvmExceptionType result = IlJitFrameCodeRunner.Instance.Run(vm, codeInfo, bodies, ref stack, ref gas, ref programCounter, ref opCodesSincePoll, flags);
            if (isTracked && vm.OpCodeCount > before)
                CompiledFrames++;
            return result;
        }

        protected internal override void OnInterpreted(CodeInfo codeInfo, int opCodes) => IlJitFrameCodeRunner.Instance.OnInterpreted(codeInfo, opCodes);
    }

    /// <summary><paramref name="code"/> behind a push of <paramref name="index"/>, so each index gives a distinct code.</summary>
    private static byte[] Distinct(byte[] code, int index)
    {
        byte[] distinct = [0x63, (byte)(index >> 24), (byte)(index >> 16), (byte)(index >> 8), (byte)index, 0x50, .. code];
        return distinct[..Math.Min(distinct.Length, IlJitLimits.MaxCodeSize)];
    }

    private static byte[] Repeat(int size, byte[] prefix, Func<int, byte[]> unit)
    {
        List<byte> c = [.. prefix];
        for (int i = 0; c.Count < size; i++)
            c.AddRange(unit(i));
        return [.. c.Take(size)];
    }

    private static readonly byte[] Binaries = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x0a, 0x0b, 0x10, 0x11, 0x12, 0x13, 0x14, 0x16, 0x17, 0x18, 0x1a, 0x1b, 0x1c, 0x1d];

    /// <summary>Codes of one costly shape each, of a given size: run-time operands defeat constant folding, CALLVALUE supplying them.</summary>
    private static IEnumerable<(string Name, Func<int, byte[]> Make)> Shapes()
    {
        byte[] push32 = [0x7f, .. Enumerable.Repeat((byte)0xa5, 32)];
        yield return ("shl_dyn", n => Repeat(n, push32, i => [0x34, (byte)(0x1b + i % 3)]));
        yield return ("arith_dyn", n => Repeat(n, [0x34], i => [0x34, Binaries[i % Binaries.Length]]));
        yield return ("mstore_dyn", n => Repeat(n, [], static _ => [0x34, 0x34, 0x52]));
        yield return ("mstore_const", n => Repeat(n, [], i => [0x60, (byte)i, 0x61, (byte)((32 * i) >> 8 & 0x7f), (byte)(32 * i), 0x52]));
        yield return ("mload_dyn", n => Repeat(n, [], static _ => [0x34, 0x51, 0x50]));
        yield return ("mulmod_dyn", n => Repeat(n, [], i => [0x34, 0x34, 0x34, (byte)(i % 2 == 0 ? 0x09 : 0x08), 0x50]));
        yield return ("div_dyn", n => Repeat(n, [0x34], i => [0x34, (byte)(0x04 + i % 4)]));
        yield return ("byte_signext_dyn", n => Repeat(n, [0x34], i => [0x34, (byte)(i % 2 == 0 ? 0x1a : 0x0b)]));
        yield return ("signext_const", n => Repeat(n, [0x34], i => [0x60, (byte)(i % 32), 0x0b]));
        yield return ("calldataload", n => Repeat(n, [], static _ => [0x34, 0x35, 0x50]));
        yield return ("env_inline", n => Repeat(n, [], static _ => [0x30, 0x33, 0x34, 0x01, 0x01, 0x50]));
        yield return ("jumpdest", n => Repeat(n, [], static _ => [0x5b]));
        yield return ("jumpi_far", n => Repeat(n, [], i =>
        {
            int target = (int)((i * 7919L + 13) % (n / 6)) * 6 + 5;
            return [0x34, 0x61, (byte)(target >> 8), (byte)target, 0x57, 0x5b];
        }));
        yield return ("jump_dyn", n => Repeat(n, [], i =>
        {
            int target = (int)((i * 7919L + 13) % (n / 7)) * 7 + 6;
            return [0x34, 0x61, (byte)(target >> 8), (byte)target, 0x01, 0x56, 0x5b];
        }));
        yield return ("dup_swap", n => Repeat(n, [.. Enumerable.Repeat((byte)0x5f, 17)], static _ => [0x8f, 0x9f, 0x50]));
        yield return ("dup16_only", n => Repeat(n, [.. Enumerable.Repeat((byte)0x5f, 16)], static _ => [0x8f]));
        yield return ("sload_calls", n => Repeat(n, [], static _ => [0x5f, 0x54, 0x50]));
        yield return ("gas", n => Repeat(n, [], static _ => [0x5a, 0x50]));
        yield return ("push32_pop", n => Repeat(n, [], i => [0x7f, .. Enumerable.Range(0, 32).Select(k => (byte)(i * 31 + k)), 0x50]));
        yield return ("random", RandomCode);
        yield return ("generator", n => new ProgramGenerator(new Random(n), 0).Generate(n)[..n]);
    }

    private static byte[] RandomCode(int length)
    {
        byte[] code = new byte[length];
        new Random(length).NextBytes(code);
        return code;
    }

    private static UInt256 U(long value) => new((ulong)value);

    private static ulong Mix(ulong a, ulong b, ulong c)
    {
        ulong x = a * 0x9E3779B97F4A7C15UL ^ (b + 0x632BE59BD9B4E019UL) * 0xBF58476D1CE4E5B9UL ^ c * 0x94D049BB133111EBUL;
        x ^= x >> 31;
        x *= 0xD6E8FEB86659FD93UL;
        return x ^ (x >> 32);
    }

    /// <summary>Offers frames to the IL JIT, counting the frames it ran and declined and the opcodes it ran.</summary>
    /// <remarks>
    /// With <c>NEVM_FUZZ_PARTIAL=1</c> it compiles every code on first offer itself but has the runtime compile only a
    /// random subset of its regions, and makes one more ready now and then, as the background compiler leaves a code
    /// part prepared; frames then cross into regions that are not ready and hand back there.
    /// </remarks>
    private sealed class CountingJitRunner : FrameCodeRunner<EthereumGasPolicy>
    {
        public static readonly bool Partial = Environment.GetEnvironmentVariable("NEVM_FUZZ_PARTIAL") == "1";

        public long Runs;
        public long Declines;
        public long Ops;
        /// <summary>Runs on compiled code evicted by the end of the run, and on code compiled more than once.</summary>
        public long EvictedRuns;
        public long RecompiledRuns;
        public ulong CaseSeed;
        private ConditionalWeakTable<CodeInfo, PartialCode> _partial = [];

        private sealed class PartialCode
        {
            public IlJitCode? Code;
            public Random Rng = null!;
        }

        public void Reset() => _partial = [];

        protected internal override EvmExceptionType Run(VirtualMachine<EthereumGasPolicy> vm, CodeInfo codeInfo, OpcodeBodySet bodies,
            scoped ref EvmStack stack, scoped ref EthereumGasPolicy gas, ref nint programCounter, ref int opCodesSincePoll, FrameRunFlags flags)
        {
            int before = vm.OpCodeCount;
            EvmExceptionType result = Partial
                ? RunPartial(vm, codeInfo, bodies, ref stack, ref gas, ref programCounter, ref opCodesSincePoll, flags)
                : IlJitFrameCodeRunner.Instance.Run(vm, codeInfo, bodies, ref stack, ref gas, ref programCounter, ref opCodesSincePoll, flags);
            Ops += vm.OpCodeCount - before;
            if (result is Declined or DeclinedReportingOpcodes) Declines++;
            else
            {
                Runs++;
                if (codeInfo.FrameCodeRunnerState is IlJitState state)
                {
                    if (state.Find(bodies) is null) EvictedRuns++;
                    if (state.Compiles > 1) RecompiledRuns++;
                }
            }

            return result;
        }

        protected internal override void OnInterpreted(CodeInfo codeInfo, int opCodes) => IlJitFrameCodeRunner.Instance.OnInterpreted(codeInfo, opCodes);

        private EvmExceptionType RunPartial(VirtualMachine<EthereumGasPolicy> vm, CodeInfo codeInfo, OpcodeBodySet bodies,
            scoped ref EvmStack stack, scoped ref EthereumGasPolicy gas, ref nint programCounter, ref int opCodesSincePoll, FrameRunFlags flags)
        {
            if (bodies.UsesCallDestinations || vm.IsTracingActions)
                return Declined;
            ulong caseSeed = CaseSeed;
            PartialCode partial = _partial.GetValue(codeInfo, ci =>
            {
                PartialCode created = new();
                ulong hash = caseSeed;
                foreach (byte b in ci.CodeSpan) hash = Mix(hash, b, 0x51);
                created.Rng = new Random((int)(hash ^ (hash >> 32)));
                created.Code = IlJitCompiler.Compile(ci, bodies, long.MaxValue);
                if (created.Code is { } compiled)
                {
                    int percent = created.Rng.Next(5) switch { 0 => 0, 1 => 25, 2 => 50, 3 => 75, _ => 90 };
                    for (int r = 0; r < compiled.Regions.Length; r++)
                    {
                        if (created.Rng.Next(100) < percent)
                            MakeReady(compiled, r);
                    }
                }

                return created;
            });
            IlJitCode? code = partial.Code;
            if (code is null)
                return Declined;
            if (partial.Rng.Next(6) == 0)
                MakeReady(code, partial.Rng.Next(code.Regions.Length));
            return code.Run(vm, ref stack, ref gas, ref programCounter, ref opCodesSincePoll, (flags & FrameRunFlags.Cancelable) != 0, heats: false);
        }

        private static void MakeReady(IlJitCode code, int region)
        {
            if (Volatile.Read(ref code.Ready[region]) != 0)
                return;
            IlJitFrame probe = new() { Entry = IlJitCode.NoLabel };
            code.Regions[region](ref probe);
            Volatile.Write(ref code.Ready[region], 1);
        }
    }

    /// <summary>Receipts only, so the JIT is offered every frame.</summary>
    /// <remarks>With <c>NEVM_FUZZ_CANCEL=1</c> the run is cancelable and the result records how often it polled.</remarks>
    private sealed class OutcomeTracer : TxTracer, ITxTracer
    {
        public static readonly bool Cancelable = Environment.GetEnvironmentVariable("NEVM_FUZZ_CANCEL") == "1";

        public OutcomeTracer() => IsTracingReceipt = true;

        public long Polls { get; private set; }
        public string Result { get; private set; } = "none";
        public ulong Used { get; private set; }

        bool ITxTracer.IsCancelable => Cancelable;

        bool ITxTracer.IsCancelled
        {
            get
            {
                Polls++;
                return false;
            }
        }

        public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
        {
            Used = Math.Max(gasSpent.SpentGas, gasSpent.MaxUsedGas);
            StringBuilder text = new($"ok {gasSpent} out={output.ToHexString()}");
            foreach (LogEntry log in logs)
                text.Append($" log({log.Address} [{string.Join(",", log.Topics.Select(static t => t.ToString()))}] {log.Data.ToHexString()})");
            Result = text.ToString();
        }

        public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
        {
            Used = Math.Max(gasSpent.SpentGas, gasSpent.MaxUsedGas);
            Result = $"fail {gasSpent} {error} out={output.ToHexString()}";
        }
    }

    private sealed class World : IDisposable
    {
        private static readonly FieldInfo RunnerField = typeof(VirtualMachine<EthereumGasPolicy>).GetField("_frameCodeRunner", BindingFlags.NonPublic | BindingFlags.Instance)!;

        private readonly IDbProvider _db;
        private readonly IDisposable _scope;
        public readonly IWorldState State;
        public readonly EthereumVirtualMachine Machine;
        public readonly EthereumTransactionProcessor Processor;

        public World(FrameCodeRunner<EthereumGasPolicy> runner, bool processesBlocks = true) : this(runner, null, processesBlocks)
        {
        }

        private World(FrameCodeRunner<EthereumGasPolicy>? runner, StorageReadCallRegistry? storageReadCalls, bool processesBlocks)
        {
            _db = TestMemDbProvider.Init();
            State = TestWorldStateFactory.CreateForTest(_db, LimboLogs.Instance);
            _scope = State.BeginScope(IWorldState.PreGenesis);
            Machine = new EthereumVirtualMachine(new TestBlockhashProvider(SpecProvider), SpecProvider, LimboLogs.Instance, runner, storageReadCalls) { ProcessesBlocks = processesBlocks };
            Processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, SpecProvider, State, Machine, new EthereumCodeInfoRepository(State), LimboLogs.Instance);
        }

        /// <summary>
        /// A block-processing machine built as nodes build it, given no runner and <paramref name="storageReadCalls"/>:
        /// the JIT attaches itself and the storage-read shortcut stays on. Its frames go to <paramref name="counting"/>,
        /// which counts them and runs the attached JIT.
        /// </summary>
        public static World Attached(FrameCodeRunner<EthereumGasPolicy> counting, StorageReadCallRegistry storageReadCalls)
        {
            World world = new(null, storageReadCalls, processesBlocks: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(RunnerField.GetValue(world.Machine), Is.SameAs(IlJitFrameCodeRunner.Instance), "the JIT attaches itself to a machine given no runner");
                Assert.That(world.Machine.HasFrameCodeRunner, Is.False, "a machine the JIT attached itself to keeps the storage-read shortcut");
            }

            RunnerField.SetValue(world.Machine, counting);
            return world;
        }

        /// <summary>The interpreter with the storage-read shortcut on: a machine given no runner, the JIT taken off it.</summary>
        public static World Interpreting(StorageReadCallRegistry storageReadCalls)
        {
            World world = new(null, storageReadCalls, processesBlocks: true);
            RunnerField.SetValue(world.Machine, null);
            return world;
        }

        public void Dispose()
        {
            _scope.Dispose();
            _db.Dispose();
            Machine.Dispose();
        }
    }

    private readonly record struct TxSpec(int To, ulong Gas, byte[] Data, UInt256 Value, bool Base);

    private sealed record Case(byte[][] Codes, (ulong Slot, ulong Value)[][] Storage, UInt256[] Balances, List<TxSpec> Txs);

    private sealed class Fuzzer(ForkActivation fork)
    {
        private readonly CountingJitRunner _jit = new();
        private readonly DecliningRunner _interpreter = new();
        public readonly StringBuilder Log = new();
        public long Transactions;
        public long JitRuns => _jit.Runs;
        public long JitDeclines => _jit.Declines;
        public long JitOps => _jit.Ops;
        public long EvictedRuns => _jit.EvictedRuns;
        public long RecompiledRuns => _jit.RecompiledRuns;
        public long TotalOps;

        public string? RunSeed(ulong seed, bool verbose)
        {
            _jit.CaseSeed = seed;
            Random rng = new((int)(seed ^ (seed >> 32)));
            Case c = GenerateCase(rng);
            (int failed, string? diff) = Run(c, rng, verbose);
            if (failed < 0)
                return null;

            // Freeze the transactions that ran, keep the diverging one alone if it diverges alone, then shrink the code.
            List<TxSpec> ran = c.Txs.Take(failed + 1).ToList();
            Case frozen = c with { Txs = ran };
            Case alone = c with { Txs = [ran[^1] with { Base = false }] };
            frozen = Run(alone, null, false).Failed >= 0 ? alone : frozen with { Txs = [.. ran.Select(static t => t with { Base = false })] };
            frozen = Shrink(frozen);
            Log.Clear();
            (_, string? shrunkDiff) = Run(frozen, null, verbose: true);

            StringBuilder report = new();
            report.AppendLine($"seed {seed} fork {fork}");
            report.AppendLine($"original divergence at tx {failed}: {diff}");
            report.AppendLine($"shrunk divergence: {shrunkDiff}");
            for (int i = 0; i < frozen.Codes.Length; i++)
                report.AppendLine($"code {Contracts[i]}: {frozen.Codes[i].ToHexString()}");
            for (int i = 0; i < frozen.Storage.Length; i++)
                report.AppendLine($"storage {Contracts[i]}: {string.Join(" ", frozen.Storage[i].Select(static e => $"{e.Slot}={e.Value}"))} balance {frozen.Balances[i]}");
            foreach (TxSpec tx in frozen.Txs)
                report.AppendLine($"tx to {Contracts[tx.To]} gas {tx.Gas} value {tx.Value} data {tx.Data.ToHexString()}");
            report.Append(Log);
            return report.ToString();
        }

        /// <summary>Runs <paramref name="code"/> as the only contract, once for each gas limit from <paramref name="first"/> to <paramref name="last"/>.</summary>
        public string? RunGasRange(byte[] code, ulong first, ulong last)
        {
            List<TxSpec> txs = [];
            for (ulong gas = first; gas <= last; gas++)
                txs.Add(new TxSpec(0, gas, [], UInt256.Zero, false));
            Case c = new([code, [], [], []], [[], [], [], []], [UInt256.Zero, UInt256.Zero, UInt256.Zero, UInt256.Zero], txs);
            (int failed, string? diff) = Run(c, null, verbose: false);
            return failed < 0 ? null : $"gas {txs[failed].Gas}: {diff}";
        }

        private Case Shrink(Case c)
        {
            byte[][] codes = [.. c.Codes];
            int attempts = 0;
            for (int i = 0; i < codes.Length; i++)
            {
                int smallest = codes[i].Length > 512 ? codes[i].Length / 64 : 1;
                for (int chunk = Math.Max(1, codes[i].Length / 2); chunk >= smallest && chunk >= 1; chunk /= 2)
                {
                    for (int start = 0; start < codes[i].Length && attempts < 400; attempts++)
                    {
                        byte[] candidate = [.. codes[i].AsSpan(0, start), .. codes[i].AsSpan(Math.Min(codes[i].Length, start + chunk))];
                        byte[][] trial = [.. codes];
                        trial[i] = candidate;
                        if (Run(c with { Codes = trial }, null, false).Failed >= 0)
                            codes[i] = candidate;
                        else
                            start += chunk;
                    }
                }
            }

            return c with { Codes = codes };
        }

        /// <summary>Runs the case on both machines; with <paramref name="sweep"/>, each base transaction is followed by its gas sweep.</summary>
        private (int Failed, string? Diff) Run(Case c, Random? sweep, bool verbose)
        {
            _jit.Reset();
            IReleaseSpec spec = SpecProvider.GetSpec(fork);
            StorageReadCallRegistry? reads = Attached ? new() : null;
            reads?.Register(new StorageReadCall(ValueKeccak.Compute(ReaderCode), ReaderSelector, ReaderBaseGas, spec));
            using World jit = reads is null ? new(_jit) : World.Attached(_jit, reads);
            using World interpreter = reads is null ? new(_interpreter) : World.Interpreting(reads);
            BlockHeader header = Build.A.BlockHeader.WithNumber(fork.BlockNumber).WithTimestamp(fork.Timestamp ?? 0).WithGasLimit(60_000_000)
                .WithBeneficiary(Miner).WithBaseFee(1).WithBlobGasUsed(0).WithExcessBlobGas(0).WithParentBeaconBlockRoot(TestItem.KeccakG).TestObject;
            BlockExecutionContext context = new(header, spec);
            foreach (World world in (World[])[jit, interpreter])
            {
                world.State.CreateAccount(Sender, 1_000_000.Ether);
                for (int i = 0; i < c.Codes.Length; i++)
                {
                    world.State.CreateAccount(Contracts[i], c.Balances[i]);
                    world.State.InsertCode(Contracts[i], c.Codes[i], spec);
                    foreach ((ulong slot, ulong value) in c.Storage[i])
                        world.State.Set(new StorageCell(Contracts[i], slot), value);
                }

                if (reads is not null)
                    DeployReader(world.State, spec);
                world.State.Commit(spec);
                world.State.CommitTree(0);
            }

            List<TxSpec> txs = c.Txs;
            for (int i = 0; i < txs.Count; i++)
            {
                TxSpec spec1 = txs[i];
                (string a, ulong used, int ops) = Execute(jit, spec1, context, spec);
                (string b, _, _) = Execute(interpreter, spec1, context, spec);
                TotalOps += ops;
                Transactions++;
                if (verbose)
                    Log.AppendLine($"tx {i} gas {spec1.Gas}: {a}");
                if (a != b)
                    return (i, $"jit: {a}{Environment.NewLine}  interpreter: {b}");

                if (sweep is not null && spec1.Base)
                {
                    ulong floor = 21_000 + 16UL * (ulong)spec1.Data.Length;
                    for (ulong j = 1; j <= 40 && used > floor + j; j++)
                        txs.Insert(i + (int)j, spec1 with { Gas = used - j, Base = false });
                    for (int k = 0; k < 12 && used > floor; k++)
                        txs.Add(spec1 with { Gas = floor + (ulong)sweep.NextInt64((long)(used - floor)), Base = false });
                }
            }

            return (-1, null);
        }

        private static (string Result, ulong Used, int Ops) Execute(World world, TxSpec tx, in BlockExecutionContext context, IReleaseSpec spec)
        {
            Transaction transaction = Build.A.Transaction.WithGasLimit(tx.Gas).WithGasPrice(2).WithValue(tx.Value).WithData(tx.Data)
                .WithNonce(world.State.GetNonce(Sender)).To(Contracts[tx.To]).WithSenderAddress(Sender).TestObject;
            OutcomeTracer tracer = new();
            TransactionResult result;
            try
            {
                // Both machines run each transaction as the block's first, on the one header.
                context.Header.GasUsed = 0;
                result = world.Processor.Execute(transaction, context, tracer);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return ($"exception {e.GetType().Name}: {e.Message}", 0, 0);
            }

            int opCodes = world.Machine.OpCodeCount;
            world.State.Commit(spec);
            world.State.RecalculateStateRoot();
            return ($"{result.Error}/{result.EvmExceptionType} ops={opCodes} polls={tracer.Polls} {tracer.Result} root={world.State.StateRoot}", tracer.Used, opCodes);
        }

        private static Case GenerateCase(Random rng)
        {
            byte[][] codes = new byte[Contracts.Length][];
            for (int i = 0; i < codes.Length; i++)
            {
                int length = rng.Next(10) switch { 0 => rng.Next(1, 24), < 7 => rng.Next(24, 400), < 9 => rng.Next(400, 1500), _ => rng.Next(1500, 6000) };
                codes[i] = rng.Next(20) == 0 ? RandomBytes(rng, length) : new ProgramGenerator(rng, 0).Generate(length);
                if (rng.Next(4) == 0) codes[i] = Mutate(rng, codes[i]);
            }

            (ulong, ulong)[][] storage = new (ulong, ulong)[Contracts.Length][];
            UInt256[] balances = new UInt256[Contracts.Length];
            for (int i = 0; i < codes.Length; i++)
            {
                storage[i] = [.. Enumerable.Range(0, rng.Next(4)).Select(_ => ((ulong)rng.Next(8), (ulong)rng.Next(1, 4)))];
                balances[i] = rng.Next(3) == 0 ? UInt256.Zero : U(rng.Next(1, 1_000_000));
            }

            List<TxSpec> txs = [];
            int count = rng.Next(1, 4);
            for (int i = 0; i < count; i++)
            {
                ulong gas = rng.Next(4) switch { 0 => 60_000, 1 => 200_000, 2 => 1_000_000, _ => (ulong)rng.Next(30_000, 3_000_000) };
                txs.Add(new TxSpec(rng.Next(5) == 0 ? rng.Next(Contracts.Length) : 0, gas, RandomBytes(rng, rng.Next(4) == 0 ? 0 : rng.Next(1, 100)),
                    rng.Next(4) == 0 ? U(rng.Next(1, 1000)) : UInt256.Zero, true));
            }

            return new Case(codes, storage, balances, txs);
        }

        private static byte[] RandomBytes(Random rng, int length)
        {
            byte[] bytes = new byte[length];
            rng.NextBytes(bytes);
            return bytes;
        }

        private static byte[] Mutate(Random rng, byte[] code)
        {
            List<byte> bytes = [.. code];
            int mutations = rng.Next(1, 5);
            for (int m = 0; m < mutations && bytes.Count > 0; m++)
            {
                int at = rng.Next(bytes.Count);
                switch (rng.Next(5))
                {
                    case 0: bytes[at] = (byte)rng.Next(256); break;
                    case 1: bytes.Insert(at, (byte)rng.Next(256)); break;
                    case 2: bytes.RemoveAt(at); break;
                    case 3: bytes[at] ^= (byte)(1 << rng.Next(8)); break;
                    default:
                        int length = Math.Min(rng.Next(1, 16), bytes.Count - at);
                        bytes.InsertRange(rng.Next(bytes.Count), bytes.GetRange(at, length));
                        break;
                }
            }

            return [.. bytes];
        }
    }

    /// <summary>Stack-aware random programs, biased to the shapes the JIT treats specially.</summary>
    private sealed class ProgramGenerator(Random rng, int nesting)
    {
        private readonly List<byte> _code = [];
        private readonly List<int> _jumpDests = [];
        private readonly List<int> _pushData = [];
        private readonly List<int> _targets = [];
        private int _depth;
        private int _loops;

        private static readonly byte[] Binary = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x0a, 0x0b, 0x10, 0x11, 0x12, 0x13, 0x14, 0x16, 0x17, 0x18, 0x1a, 0x1b, 0x1c, 0x1d];
        private static readonly byte[] Unary = [0x15, 0x19, 0x1e];
        private static readonly byte[] Nullary = [0x30, 0x32, 0x33, 0x34, 0x36, 0x38, 0x3a, 0x3d, 0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x4a, 0x59, 0x5a, 0x58];
        private static readonly byte[] Lookups = [0x31, 0x3b, 0x3f, 0x40, 0x49, 0x35];

        public byte[] Generate(int length)
        {
            while (_code.Count < length)
                Step();

            // Last, so the gas sweep's limits just short of what a transaction used run out within it.
            if (rng.Next(3) == 0)
                ExpandThenJump();

            switch (rng.Next(7))
            {
                case 0 or 1 or 2: Op(0x00); break;
                case 3 or 4: Terminate(0xf3); break;
                case 5: Terminate(0xfd); break;
            }

            byte[] code = [.. _code];
            foreach (int at in _targets)
            {
                int target = rng.Next(20) switch
                {
                    < 15 when _jumpDests.Count > 0 => _jumpDests[rng.Next(_jumpDests.Count)],
                    < 17 when _pushData.Count > 0 => _pushData[rng.Next(_pushData.Count)],
                    < 19 => rng.Next(code.Length + 2),
                    _ => 0xffff,
                };
                code[at] = (byte)(target >> 8);
                code[at + 1] = (byte)target;
            }

            return code;
        }

        private void Step()
        {
            int pick = rng.Next(120);
            switch (pick)
            {
                case < 18: PushValue(); break;
                case < 36: StackShuffle(); break;
                case < 52: Arithmetic(); break;
                case < 64: Memory(); break;
                case < 70: Context(); break;
                case < 75: Storage(); break;
                case < 77: Args(Offset(), Size()); Op(0x20); break;
                case < 79: Log(); break;
                case < 86: Jump(); break;
                case < 90: Call(); break;
                case < 91: if (nesting < 1) Create(); break;
                case < 97: Copy(); break;
                case < 98: if (rng.Next(3) == 0) Terminate(rng.Next(4) switch { 0 => 0xf3, 1 => 0xfd, 2 => 0xfe, _ => 0xff }); break;
                case < 101: Op(0x5a); break;
                case < 102: Op((byte)rng.Next(256)); break;
                case < 104: if (_loops < 2 && nesting == 0) CountedLoop(); break;
                case < 109: AliasedMemory(); break;
                case < 112: ExpandThenJump(); break;
                default: Neutral(); break;
            }
        }

        private void Op(byte op)
        {
            _code.Add(op);
            (int inputs, int outputs) = Io(op);
            _depth = Math.Max(0, _depth - inputs) + outputs;
            if (op == 0x5b) _jumpDests.Add(_code.Count - 1);
        }

        private static (int Inputs, int Outputs) Io(byte op) => op switch
        {
            0x00 or 0x5b or 0xfe => (0, 0),
            >= 0x01 and <= 0x07 or 0x0a or 0x0b or >= 0x10 and <= 0x14 or >= 0x16 and <= 0x18 or 0x1a or 0x1b or 0x1c or 0x1d or 0x20 => (2, 1),
            0x08 or 0x09 => (3, 1),
            0x15 or 0x19 or 0x1e or 0x31 or 0x35 or 0x3b or 0x3f or 0x40 or 0x49 or 0x51 or 0x54 or 0x5c => (1, 1),
            0x37 or 0x39 or 0x3e or 0x5e => (3, 0),
            0x3c => (4, 0),
            >= 0x30 and <= 0x4a => (0, 1),
            0x50 or 0x56 or 0xff => (1, 0),
            0x52 or 0x53 or 0x55 or 0x57 or 0x5d or 0xf3 or 0xfd => (2, 0),
            0x58 or 0x59 or 0x5a or 0x5f => (0, 1),
            >= 0x60 and <= 0x7f => (0, 1),
            >= 0x80 and <= 0x8f => (op - 0x7f, op - 0x7f + 1),
            >= 0x90 and <= 0x9f => (op - 0x8f + 1, op - 0x8f + 1),
            >= 0xa0 and <= 0xa4 => (op - 0xa0 + 2, 0),
            0xf0 => (3, 1),
            0xf5 => (4, 1),
            0xf1 or 0xf2 => (7, 1),
            0xf4 or 0xfa => (6, 1),
            _ => (0, 0),
        };

        private void Push(UInt256 value, int width = -1)
        {
            if (width < 0)
                width = value.IsZero && rng.Next(3) != 0 ? 0 : Math.Max(1, (value.BitLen + 7) / 8 + (rng.Next(8) == 0 ? rng.Next(0, 4) : 0));
            width = Math.Min(width, 32);
            Op((byte)(0x5f + width));
            Span<byte> bytes = stackalloc byte[32];
            value.ToBigEndian(bytes);
            for (int i = 32 - width; i < 32; i++)
            {
                _pushData.Add(_code.Count);
                _code.Add(bytes[i]);
            }
        }

        private void PushValue() => Push(rng.Next(6) switch
        {
            0 => Offset(),
            1 => Size(),
            2 => U(rng.Next(64)),
            _ => Interesting(),
        });

        private UInt256 Interesting()
        {
            switch (rng.Next(24))
            {
                case 0: return UInt256.Zero;
                case 1: return UInt256.One;
                case 2: return UInt256.MaxValue;
                case 3: return UInt256.MaxValue - UInt256.One;
                case 4: return UInt256.One << 255;
                case 5: return (UInt256.One << 255) - UInt256.One;
                case 6: return UInt256.One << rng.Next(256);
                case 7: return (UInt256.One << rng.Next(1, 256)) - UInt256.One;
                case 8: return U(uint.MaxValue);
                case 9: return new UInt256(ulong.MaxValue);
                case 10: return new UInt256(ulong.MaxValue) + UInt256.One;
                case 11: return U(32);
                case 12: return U(31);
                case 13: return U(255);
                case 14: return U(256);
                case 15: return U(rng.Next(1, 40));
                case 16: return Address(rng.Next(Contracts.Length + 3));
                case 17: return U(rng.NextInt64(long.MaxValue));
                default:
                    Span<byte> bytes = stackalloc byte[32];
                    rng.NextBytes(bytes);
                    return new UInt256(bytes, isBigEndian: true);
            }
        }

        private UInt256 Offset() => rng.Next(40) switch
        {
            < 16 => U(rng.Next(0, 72)),
            < 26 => U(rng.Next(0, 0x400)),
            < 30 => U(0x400 * rng.Next(1, 5) + rng.Next(-33, 34)),
            < 33 => U(rng.Next(0, 0x20000)),
            34 => U(uint.MaxValue) - (ulong)rng.Next(64),
            35 => UInt256.One << 32,
            36 => UInt256.One << 64,
            37 => UInt256.MaxValue,
            _ => U(32 * rng.Next(0, 40)),
        };

        private UInt256 Size() => rng.Next(20) switch
        {
            < 5 => UInt256.Zero,
            < 12 => U(rng.Next(1, 66)),
            < 17 => U(rng.Next(0, 0x300)),
            17 => U(rng.Next(0, 0x10000)),
            18 => U(uint.MaxValue),
            _ => UInt256.One << 64,
        };

        private UInt256 Address(int which)
        {
            ReadOnlySpan<byte> bytes = which switch
            {
                < 4 => Contracts[which].Bytes,
                4 => Sender.Bytes,
                5 => new Address($"0x{rng.Next(1, 0x12):x40}").Bytes,
                _ => TestItem.AddressF.Bytes,
            };
            return new UInt256(bytes, isBigEndian: true);
        }

        /// <summary>Pushes the arguments, deepest first, unless they are taken from what the stack already holds.</summary>
        private void Args(params UInt256[] values)
        {
            if (_depth >= values.Length && rng.Next(10) == 0)
                return;
            for (int i = values.Length - 1; i >= 0; i--)
                Push(values[i]);
        }

        private void Need(int count)
        {
            while (_depth < count)
                PushValue();
        }

        private void StackShuffle()
        {
            switch (rng.Next(5))
            {
                case 0: Need(1); Op(0x50); break;
                case 1 or 2:
                    {
                        int n = rng.Next(4) == 0 ? rng.Next(1, 17) : rng.Next(1, 4);
                        if (rng.Next(8) != 0) Need(n);
                        Op((byte)(0x7f + n));
                        break;
                    }
                default:
                    {
                        int n = rng.Next(4) == 0 ? rng.Next(1, 17) : rng.Next(1, 4);
                        if (rng.Next(8) != 0) Need(n + 1);
                        Op((byte)(0x8f + n));
                        break;
                    }
            }
        }

        private void Arithmetic()
        {
            switch (rng.Next(11))
            {
                case < 7: Need(2); Op(Binary[rng.Next(Binary.Length)]); break;
                case 7: Need(1); Op(Unary[rng.Next(Unary.Length)]); break;
                case 8: Need(3); Op(rng.Next(2) == 0 ? (byte)0x08 : (byte)0x09); break;
                case 9: RuntimeShift(); break;
                default: Push(Interesting()); Push(Interesting()); Op(rng.Next(2) == 0 ? (byte)0x01 : (byte)0x03); break;
            }
        }

        /// <summary>
        /// A SHL, SHR or SAR by an amount pushed before a JUMPDEST, which the block after it cannot know, mostly near a
        /// limb boundary or the 256-bit end.
        /// </summary>
        private void RuntimeShift()
        {
            Need(1);
            Push(rng.Next(4) switch
            {
                0 => U(Math.Max(0, 64 * rng.Next(0, 5) + rng.Next(-1, 2))),
                1 => U(rng.Next(0, 300)),
                2 => Interesting(),
                _ => U(rng.Next(0, 256)),
            });
            Op(0x5b);
            Op((byte)(0x1b + rng.Next(3)));
        }

        private void Memory()
        {
            switch (rng.Next(8))
            {
                case 0 or 1: Args(Offset()); Op(0x51); break;
                case 2 or 3: Need(1); Push(Offset()); Op(0x52); break;
                case 4: Need(1); Push(Offset()); Op(0x53); break;
                case 5: Args(Offset(), Offset(), Size()); Op(0x5e); break;
                case 6: Op(0x59); break;
                default: Push(Interesting()); Push(Offset()); Op(rng.Next(2) == 0 ? (byte)0x52 : (byte)0x53); break;
            }
        }

        private void Context()
        {
            if (rng.Next(3) == 0)
            {
                byte op = Lookups[rng.Next(Lookups.Length)];
                Args(op is 0x35 ? Offset() : op is 0x40 ? U(rng.Next(300)) : Address(rng.Next(7)));
                Op(op);
            }
            else
            {
                Op(Nullary[rng.Next(Nullary.Length)]);
            }
        }

        private void Storage()
        {
            UInt256 key = U(rng.Next(8));
            switch (rng.Next(4))
            {
                case 0: Args(key); Op(0x54); break;
                case 1: Args(key); Op(0x5c); break;
                case 2: if (rng.Next(3) != 0) Push(U(rng.Next(4))); else Need(1); Push(key); Op(0x55); break;
                default: Need(1); Push(key); Op(0x5d); break;
            }
        }

        private void Log()
        {
            int topics = rng.Next(5);
            Need(topics);
            Push(Size());
            Push(Offset());
            Op((byte)(0xa0 + topics));
        }

        private void Jump()
        {
            switch (rng.Next(6))
            {
                case 0 or 1: Op(0x5b); break;
                case 2: Target(); Op(0x56); break;
                case 3: Need(1); Target(); Op(0x57); break;
                case 4: Push(U(rng.Next(2))); Target(); Op(0x57); break;
                default:
                    // A target computed at run time from the program counter.
                    Op(0x58);
                    Push(U(rng.Next(1, 24)));
                    Op(0x01);
                    if (rng.Next(2) == 0) { Op(0x56); }
                    else { Push(U(rng.Next(2))); Op(0x90); Op(0x57); }
                    break;
            }
        }

        private void Target()
        {
            Op(0x61);
            _targets.Add(_code.Count);
            _pushData.Add(_code.Count);
            _pushData.Add(_code.Count + 1);
            _code.Add(0);
            _code.Add(0);
        }

        private void Call()
        {
            if (Attached && rng.Next(3) == 0)
            {
                ReadStorage();
                return;
            }

            byte op = rng.Next(4) switch { 0 => 0xf1, 1 => 0xf2, 2 => 0xf4, _ => 0xfa };
            Push(Size());
            Push(Offset());
            Push(Size());
            Push(Offset());
            if (op is 0xf1 or 0xf2) Push(rng.Next(4) == 0 ? U(rng.Next(1, 100)) : UInt256.Zero);
            if (rng.Next(8) == 0) Op(0x30);
            else Push(Address(rng.Next(7)));
            if (rng.Next(3) == 0) Op(0x5a);
            else Push(rng.Next(4) switch { 0 => U(rng.Next(0, 3000)), 1 => U(rng.Next(0, 200_000)), 2 => UInt256.MaxValue, _ => U(rng.Next(0, 40_000)) });
            Op(op);
            if (rng.Next(2) == 0) Op(0x50);
            if (rng.Next(2) == 0) { Op(0x3d); if (rng.Next(2) == 0) { Push(Size()); Push(Offset()); Push(Offset()); Op(0x3e); } }
        }

        /// <summary>
        /// A STATICCALL of the storage reader with its selector and a slot word, as the storage-read shortcut serves it,
        /// or now and then with another selector, input length or too little gas, as it does not.
        /// </summary>
        private void ReadStorage()
        {
            int at = 32 * rng.Next(4);
            Push(new UInt256(rng.Next(8) == 0 ? (uint)rng.Next() : ReaderSelector) << 224);
            Push(U(at));
            Op(0x52);
            Push(U(rng.Next(10)));
            Push(U(at + 4));
            Op(0x52);
            Push(rng.Next(4) == 0 ? Size() : U(32));
            Push(rng.Next(4) == 0 ? Offset() : U(32 * rng.Next(4, 8)));
            Push(rng.Next(6) == 0 ? Size() : U(36));
            Push(U(at));
            Push(new UInt256(Reader.Bytes, isBigEndian: true));
            if (rng.Next(3) == 0) Op(0x5a);
            else Push(U(rng.Next(4) switch
            {
                0 => rng.Next(0, 3000),
                1 => (long)(ReaderBaseGas + GasCostOf.ColdSLoad) + rng.Next(-3, 4),
                2 => (long)(ReaderBaseGas + GasCostOf.WarmStateRead) + rng.Next(-3, 4),
                _ => rng.Next(0, 40_000),
            }));
            Op(0xfa);
            if (rng.Next(2) == 0) Op(0x50);
            if (rng.Next(2) == 0) { Op(0x3d); if (rng.Next(2) == 0) { Push(Size()); Push(Offset()); Push(Offset()); Op(0x3e); } }
        }

        private void Create()
        {
            byte[] init = new ProgramGenerator(rng, nesting + 1).Generate(rng.Next(1, 64));
            for (int i = 0; i < init.Length; i += 32)
            {
                byte[] word = new byte[32];
                init.AsSpan(i, Math.Min(32, init.Length - i)).CopyTo(word);
                Push(new UInt256(word, isBigEndian: true), 32);
                Push(U(i));
                Op(0x52);
            }

            bool create2 = rng.Next(2) == 0;
            if (create2) Push(U(rng.Next(4)));
            Push(rng.Next(6) == 0 ? Size() : U(init.Length));
            Push(UInt256.Zero);
            Push(rng.Next(4) == 0 ? U(rng.Next(1, 100)) : UInt256.Zero);
            Op(create2 ? (byte)0xf5 : (byte)0xf0);
            if (rng.Next(2) == 0) Op(0x50);
        }

        private void Copy()
        {
            switch (rng.Next(5))
            {
                case 0: Args(Offset(), Offset(), Size()); Op(0x37); break;
                case 1: Args(Offset(), Offset(), Size()); Op(0x39); break;
                case 2: Args(Address(rng.Next(7)), Offset(), Offset(), Size()); Op(0x3c); break;
                default: Args(Offset(), U(rng.Next(0, 40)), U(rng.Next(0, 40))); Op(0x3e); break;
            }
        }

        private void Terminate(byte op)
        {
            if (op is 0xf3 or 0xfd)
            {
                Push(rng.Next(3) == 0 ? Size() : U(rng.Next(0, 64)));
                Push(Offset());
            }
            else if (op == 0xff)
            {
                Push(Address(rng.Next(7)));
            }

            Op(op);
        }

        /// <summary>Work that leaves the stack as it found it.</summary>
        private void Neutral()
        {
            switch (rng.Next(8))
            {
                case 0: Push(Interesting()); Push(Offset()); Op(0x52); break;
                case 1: Push(Offset()); Op(0x51); Op(0x50); break;
                case 2: Push(U(rng.Next(4))); Push(U(rng.Next(8))); Op(0x55); break;
                case 3: Push(Interesting()); Push(Interesting()); Op(Binary[rng.Next(Binary.Length)]); Op(0x50); break;
                case 4 when _depth > 0: Op(0x80); Push(Offset()); Op(0x52); break;
                case 5: Push(U(rng.Next(8))); Op(0x54); Push(U(rng.Next(8))); Op(0x5d); break;
                case 6: Push(Size()); Push(Offset()); Op(0x20); Op(0x50); break;
                default: Push(U(rng.Next(64))); Push(Offset()); Op(0x53); break;
            }
        }

        /// <summary>
        /// A DUP or SWAP the block only records, then a memory opcode likely to expand memory and so take its slow
        /// path, then words from under it stored, which reads them through what the block recorded.
        /// </summary>
        private void AliasedMemory()
        {
            int n = rng.Next(1, 5);
            Need(Math.Max(n + 1, 3));
            Op(rng.Next(2) == 0 ? (byte)(0x8f + n) : (byte)(0x7f + n));
            if (rng.Next(3) == 0)
            {
                Push(U(rng.Next(0x100, 0x8000)));
                Op(0x51);
                Op(0x50);
            }
            else
            {
                Push(Interesting());
                Push(U(rng.Next(0x100, 0x8000)));
                Op(rng.Next(4) == 0 ? (byte)0x53 : (byte)0x52);
            }

            if (rng.Next(2) == 0)
                Op((byte)(0x8f + rng.Next(1, 3)));
            Push(U(rng.Next(8)));
            Op(0x55);
            if (rng.Next(2) == 0)
            {
                Push(U(rng.Next(8)));
                Op(0x55);
            }
        }

        /// <summary>
        /// An MSTORE likely to expand memory, then a jump over a few bytes to a JUMPDEST: the jump's block charges for
        /// both, and must keep the JUMPDEST's gas in hand past an expansion that may take the rest.
        /// </summary>
        private void ExpandThenJump()
        {
            Push(Interesting());
            if (rng.Next(2) == 0)
                Op(0x59);
            else
                Push(U(32 * rng.Next(0, 40)));
            Op(rng.Next(5) == 0 ? (byte)0x53 : (byte)0x52);
            bool conditional = rng.Next(3) == 0;
            if (conditional)
                Push(UInt256.One);
            Op(0x61);
            int at = _code.Count;
            _pushData.Add(at);
            _pushData.Add(at + 1);
            _code.Add(0);
            _code.Add(0);
            Op(conditional ? (byte)0x57 : (byte)0x56);
            for (int skipped = rng.Next(3); skipped > 0; skipped--)
                Op(0xfe);
            _code[at] = (byte)(_code.Count >> 8);
            _code[at + 1] = (byte)_code.Count;
            Op(0x5b);
        }

        private void CountedLoop()
        {
            _loops++;
            Push(U(rng.Next(1, 40)));
            int depth = _depth;
            Op(0x5b);
            int start = _code.Count - 1;
            int body = rng.Next(1, 12);
            for (int i = 0; i < body; i++)
                Neutral();
            // Counter - 1, kept for the jump back while non-zero.
            Push(UInt256.One);
            Op(0x90);
            Op(0x03);
            Op(0x80);
            Op(0x61);
            _pushData.Add(_code.Count);
            _code.Add((byte)(start >> 8));
            _pushData.Add(_code.Count);
            _code.Add((byte)start);
            Op(0x57);
            Op(0x50);
            _depth = depth - 1;
        }
    }
}
