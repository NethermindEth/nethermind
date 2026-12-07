// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.Evm.CodeAnalysis.IL;

/// <summary>Switches for the experimental IL JIT, read once from the environment; off unless set.</summary>
internal static class IlJitOptions
{
    /// <summary>Frame entries a code is interpreted for before it is compiled; unset or not a non-negative integer switches the JIT off.</summary>
    internal const string ThresholdVariable = "NETHERMIND_EVM_JIT";

    /// <summary>When <c>1</c>, a code is compiled on the thread that enters it, which then runs it compiled; for tests.</summary>
    internal const string SynchronousVariable = "NETHERMIND_EVM_JIT_SYNC";

    internal static readonly int Threshold =
        int.TryParse(Environment.GetEnvironmentVariable(ThresholdVariable), NumberStyles.None, CultureInfo.InvariantCulture, out int threshold) ? threshold : -1;

    internal static readonly bool Synchronous = Environment.GetEnvironmentVariable(SynchronousVariable) == "1";
    internal static readonly bool SampleLoops = Environment.GetEnvironmentVariable("NETHERMIND_EVM_JIT_SAMPLE_LOOPS") == "1";

    internal static bool IsEnabled => Threshold >= 0;
}

/// <summary>Bounds on what the IL JIT compiles and keeps.</summary>
internal static class IlJitLimits
{
    /// <summary>Longer code is never compiled: the EIP-170 limit on deployed code.</summary>
    internal const int MaxCodeSize = 0x6000;

    /// <summary>
    /// Milliseconds one code may spend at a time on the compiler. IL emitted past it is abandoned and the code never
    /// compiled again; regions the runtime has not compiled by then stay on the interpreter, while those already
    /// compiled run, until the background compiler comes back to them.
    /// </summary>
    internal const int CompileBudgetMilliseconds = 1000;

    /// <summary>
    /// Limit on estimated bytes of kept code, not a process-memory or working-set limit. Admission also counts released
    /// code until collections could free it and reserves the estimated size of the next compile; that offer may reuse
    /// the bytes it evicted, so estimated held bytes can exceed this by one compile.
    /// </summary>
    internal const long MaxLiveBytes = 512 * 1024 * 1024;

    /// <summary>Compiles that may wait for the background compiler; past it a hotter offer displaces the coldest.</summary>
    internal const int MaxQueuedCompiles = 64;

    /// <summary>
    /// Frame entries a code needs before the background compiler takes it, whatever the threshold. Creation code is a
    /// new code at each creation and entered once, so it is never compiled and creations cannot crowd out hot code.
    /// </summary>
    internal const int MinEntries = 2;

    /// <summary>
    /// Bytes compiled code may take (<see cref="IlJitCode.Size"/>) per opcode frames ran in it before the background
    /// compiler takes it: compiling is paid for with work in proportion to the memory it takes, so larger code, and
    /// code that compiled larger than it looks, has to be proportionally hotter to be compiled at all.
    /// </summary>
    internal const int CompiledBytesPerOpcode = 256;

    /// <summary>
    /// Heat halves every 2^this opcodes frames of block processing run, process-wide, so code frames stopped running
    /// loses its rank to code they run now, while codes run at the same rate keep their order.
    /// </summary>
    internal const int HeatHalfLifeLog2 = 26;

    /// <summary>
    /// The most heat a code the cache turned down has to gain before it is offered again; colder code has to double
    /// its heat. Bounded, so code frames keep running is offered again within its next frame or so however often it was
    /// turned down; turning an offer down before a compile costs a turn of the hand at most.
    /// </summary>
    internal const int RetryHeatStep = 1 << 12;

    /// <summary>
    /// Full collections after which code no longer kept is taken as freed: the first finds its methods unreachable and
    /// finalizes their resolvers, which leaves the runtime to free the machine code once the finalizers it queues ran.
    /// </summary>
    internal const int CollectionsToFree = 2;

    /// <summary>
    /// Room making room works towards keeping free below <see cref="MaxLiveBytes"/>: each offer evicts code colder per
    /// byte than it, which it pays for and which fits in the room it takes, even if it fits, so code hotter than kept
    /// code finds room free rather than waits for collections, and the collections that free evicted code make room for
    /// more compiles than one.
    /// </summary>
    internal const long EvictionHeadroom = MaxLiveBytes / 8;

    /// <summary>
    /// Codes the hand passes for one offer at most, each time it makes room. The hand keeps its place, so a turn spans
    /// offers and code just kept is spared until the hand comes round to it rather than to the next offer's sweep, and
    /// the cache lock is held for a bounded walk however many codes are kept.
    /// </summary>
    internal const int MaxEvictionSteps = 64;

    /// <summary>
    /// Maximum aged heat the cache evicts to make room for one offer, as a multiple of its own heat, shared by
    /// admission and publication.
    /// The allowance lets new code compete with code whose heat includes earlier epochs; density must still improve.
    /// </summary>
    internal const int EvictedHeatPerHeat = 8;
}

/// <summary>
/// What the IL JIT keeps for one code: how hot it is and the code compiled for the body sets its frames run on, at most
/// two. Only frames of block processing heat code or have it compiled (<see cref="IlJitFrameCodeRunner"/>).
/// </summary>
internal sealed class IlJitState
{
    internal static readonly IlJitState Rejected = new() { IsRejected = true };

    /// <summary>The code compiled last.</summary>
    /// <remarks>Written under the <see cref="IlJitCache"/> lock, as is <see cref="Previous"/>.</remarks>
    internal volatile IlJitCode? Code;

    /// <summary>The code compiled before <see cref="Code"/>, for another body set.</summary>
    internal volatile IlJitCode? Previous;

    internal volatile bool IsRejected;

    /// <summary>
    /// Opcodes frames of block processing ran in this code with no code compiled for their body set, and the heat of
    /// code compiled for it that was evicted, aged to <see cref="HeatEpoch"/> (<see cref="IlJitHeat"/>): what ranks this
    /// code's compiles. Code compiled for it takes it over (<see cref="IlJitCode.Heat"/>).
    /// </summary>
    /// <remarks>Counted without synchronization; a lost update only delays a compile.</remarks>
    internal int Heat;
    internal int HeatEpoch;

    /// <summary>Frame entries of block processing that found no code compiled for their body set.</summary>
    internal int Entries;

    /// <summary>The heat frames have to bring the code to after the cache turned it down before it is offered again; aged with <see cref="Heat"/>.</summary>
    internal int RetryHeat;

    /// <summary>While code compiled for another body set is kept, the body set frames last entered without code for, and how many did in a row.</summary>
    internal OpcodeBodySet? Wanted;
    internal int WantedEntries;

    /// <summary>1 while the code is queued for or on the compiler.</summary>
    internal int Compiling;

    /// <summary>Times IL was emitted for this code.</summary>
    internal int Compiles;

    /// <summary>What the code compiled last for this code holds (<see cref="IlJitCode.Size"/>).</summary>
    internal long Size;

    /// <summary>
    /// What this code of <paramref name="codeLength"/> bytes takes compiled: as it compiled before, if it did, so code
    /// that compiles larger than is typical is not compiled again only to find no room, and else as estimated.
    /// </summary>
    internal long CompiledSize(int codeLength) => Size > 0 ? Size : IlJitCode.EstimateSize(codeLength);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal IlJitCode? Find(OpcodeBodySet bodies)
    {
        IlJitCode? code = Code;
        if (code is not null && ReferenceEquals(code.Bodies, bodies))
            return code;
        code = Previous;
        return code is not null && ReferenceEquals(code.Bodies, bodies) ? code : null;
    }

    /// <summary>The heat as of <paramref name="epoch"/>.</summary>
    internal int HeatAt(int epoch) => IlJitHeat.Age(Heat, epoch - HeatEpoch);

    /// <summary>Ages <see cref="Heat"/> and <see cref="RetryHeat"/> to <paramref name="epoch"/>.</summary>
    internal void Age(int epoch)
    {
        int halvings = epoch - HeatEpoch;
        if (halvings <= 0)
            return;

        Heat = IlJitHeat.Age(Heat, halvings);
        RetryHeat = IlJitHeat.Age(RetryHeat, halvings);
        HeatEpoch = epoch;
    }

    /// <summary>
    /// The cache turned down code compiled at <paramref name="heat"/>: frames have to make it twice as hot, or
    /// <see cref="IlJitLimits.RetryHeatStep"/> hotter if that is less, before it is offered again.
    /// </summary>
    internal void TurnDown(int heat)
    {
        Age(IlJitHeat.Epoch);
        RetryHeat = heat > int.MaxValue - IlJitLimits.RetryHeatStep ? int.MaxValue : heat + Math.Clamp(heat, 1, IlJitLimits.RetryHeatStep);
    }
}

/// <summary>
/// Heat is work: the opcodes frames of block processing ran, which their transactions paid gas for, so code is as hot
/// as the work it runs rather than as often as it is entered. Every <c>2^</c><see cref="IlJitLimits.HeatHalfLifeLog2"/>
/// opcodes counted, process-wide, make an epoch, and heat halves with each epoch since it was last counted. Counting
/// work rather than time keeps it deterministic.
/// </summary>
internal static class IlJitHeat
{
    private static long _work;

    internal static int Epoch => (int)(Volatile.Read(ref _work) >> IlJitLimits.HeatHalfLifeLog2);

    /// <summary><paramref name="heat"/> halved <paramref name="halvings"/> times.</summary>
    internal static int Age(int heat, int halvings) => halvings <= 0 ? heat : halvings >= 31 ? 0 : heat >> halvings;

    /// <summary>Counts <paramref name="opCodes"/> frames ran in <paramref name="state"/>'s code with none compiled for them.</summary>
    internal static void Count(IlJitState state, long opCodes)
    {
        state.Age(Advance(opCodes));
        state.Heat = Add(state.Heat, opCodes);
    }

    /// <summary>Counts <paramref name="opCodes"/> frames ran in <paramref name="code"/>.</summary>
    internal static void Count(IlJitCode code, long opCodes)
    {
        int epoch = Advance(opCodes);
        int heat = code.Heat;
        int halvings = epoch - code.HeatEpoch;
        if (halvings > 0)
        {
            heat = Age(heat, halvings);
            code.HeatEpoch = epoch;
        }

        code.Heat = Add(heat, opCodes);
    }

    private static int Advance(long opCodes) => (int)(Interlocked.Add(ref _work, opCodes) >> IlJitLimits.HeatHalfLifeLog2);

    private static int Add(int heat, long opCodes) => (int)Math.Min(int.MaxValue, heat + opCodes);
}

/// <summary>
/// The compiled code the IL JIT keeps, within <see cref="IlJitLimits.MaxLiveBytes"/>. Making room for an offer, code of
/// some size and heat, evicts with a clock hand that keeps its place between offers and passes kept code in the order it
/// was kept: new code is kept just behind the hand, so the hand comes to it last. The hand evicts a code it passes only
/// if the code is colder per byte than the offer, so code stays for the work it runs per byte of the bound it takes;
/// only while the heat evicted to make room stays within <see cref="IlJitLimits.EvictedHeatPerHeat"/> times the
/// offer's own; and only if the code fits in the room the offer still lacks, unless the offer would not fit without
/// it, so an offer never evicts much more to make room than it takes.
/// Code the hand passes without evicting stays as it is. Code evicted keeps its heat, so code frames still run comes
/// back as soon as it is again the hotter. Room is made ahead, towards keeping <see cref="IlJitLimits.EvictionHeadroom"/>
/// free, out of code that fits in the room the offer takes.
/// Publishing a third body set for one owner retires that owner's oldest code separately from this pressure walk.
/// </summary>
/// <remarks>
/// Code no longer kept holds its memory until collected, most of it native, which the collector does not count. It
/// stays counted until <see cref="IlJitLimits.CollectionsToFree"/> full collections ran since, and a compile starts only
/// once there is room beside it, bar what making room for it evicted; nothing here induces a collection, so between the
/// node's own collections churn waits rather than grows. The room code colder per byte than an offer leaves goes to that
/// offer, not to whichever offer comes first once collections free it. Code compiled holds its memory whether kept or
/// not, so it is dropped only if keeping it would take code kept past the bound.
/// </remarks>
internal static class IlJitCache
{
    private static readonly Lock _lock = new();
    private static readonly List<IlJitCode> _codes = [];
    private static readonly Queue<(long Bytes, int Collections)> _released = new();
    private static int _hand;
    private static long _bytes;
    private static long _releasedBytes;

    /// <summary>What one offer evicted so far, across the room it makes before it compiles and as it is kept.</summary>
    internal struct Evicted
    {
        internal long Bytes;
        internal long Heat;
    }

    /// <summary>What the kept code holds, as <see cref="IlJitCode.Size"/> estimates it.</summary>
    internal static long LiveBytes => Volatile.Read(ref _bytes);

    /// <summary>What code no longer kept holds until the collector could have freed it, as <see cref="IlJitCode.Size"/> estimates it.</summary>
    internal static long ReleasedBytes => Volatile.Read(ref _releasedBytes);

    /// <summary>Whether <paramref name="bytes"/> more fit, for an offer that evicted nothing yet.</summary>
    internal static bool MakeRoom(long bytes, int heat)
    {
        Evicted evicted = default;
        return MakeRoom(bytes, heat, ref evicted);
    }

    /// <summary>
    /// Whether <paramref name="bytes"/> more fit, for an offer at <paramref name="heat"/> that evicted
    /// <paramref name="evicted"/> so far. The hand evicts a code it passes only if the code is colder per byte than the
    /// offer, the heat evicted to make room stays within <see cref="IlJitLimits.EvictedHeatPerHeat"/> times
    /// <paramref name="heat"/>, and the code fits in what is left of <paramref name="bytes"/> unless the offer would not
    /// fit without it; and it evicts, even if the offer fits, until code kept and not yet collected with the offer
    /// would leave <see cref="IlJitLimits.EvictionHeadroom"/> to spare, the offer evicted as much as
    /// <paramref name="bytes"/>, or the hand has passed <see cref="IlJitLimits.MaxEvictionSteps"/> codes. So room is
    /// ready before hotter code needs it. The pressure walk cannot evict code holding more than
    /// <see cref="IlJitLimits.EvictedHeatPerHeat"/> times the offer's heat or overshoot by more than one code. Code
    /// evicted stays counted until collected, so the room it leaves comes only once collections free it, except that
    /// what the offer evicted counts as free for <paramref name="bytes"/>.
    /// </summary>
    internal static bool MakeRoom(long bytes, int heat, ref Evicted evicted)
    {
        lock (_lock)
            return MakeRoom(bytes, heat, ref evicted, IlJitHeat.Epoch);
    }

    /// <summary>
    /// Keeps <paramref name="code"/>, just compiled for <paramref name="state"/> at <paramref name="heat"/> by an offer
    /// that evicted <paramref name="evicted"/> as it made room to compile, and publishes it to frames, if code kept
    /// leaves room for it once code the offer pays for is evicted; otherwise it is dropped. Kept, the code takes over
    /// the state's heat, and frames running it heat it on.
    /// </summary>
    /// <remarks>The code compiled last for another body set stays as the previous one; the one before it is evicted.</remarks>
    internal static bool TryAdd(IlJitState state, IlJitCode code, int heat, ref Evicted evicted)
    {
        lock (_lock)
        {
            int epoch = IlJitHeat.Epoch;
            MakeRoom(code.Size, heat, ref evicted, epoch);
            if (_bytes + code.Size > IlJitLimits.MaxLiveBytes)
            {
                // Its IL holds memory until collected, as evicted code does.
                Release(code.Size);
                return false;
            }

            code.Owner = state;
            code.Heat = Math.Max(heat, state.HeatAt(epoch));
            code.HeatEpoch = epoch;
            if (_hand > _codes.Count)
                _hand = _codes.Count;
            _codes.Insert(_hand++, code);
            Volatile.Write(ref _bytes, _bytes + code.Size);
            if (state.Code is { } current)
            {
                if (state.Previous is { } dropped)
                    Evict(_codes.IndexOf(dropped), epoch);
                state.Previous = current;
            }

            state.Heat = 0;
            state.HeatEpoch = epoch;
            state.RetryHeat = 0;
            state.Wanted = null;
            state.Code = code;
            return true;
        }
    }

    /// <summary><see cref="TryAdd(IlJitState, IlJitCode, int, ref Evicted)"/> for an offer that evicted nothing yet.</summary>
    internal static bool TryAdd(IlJitState state, IlJitCode code, int heat)
    {
        Evicted evicted = default;
        return TryAdd(state, code, heat, ref evicted);
    }

    private static bool MakeRoom(long bytes, int heat, ref Evicted evicted, int epoch)
    {
        int collections = GC.CollectionCount(GC.MaxGeneration);
        while (_released.TryPeek(out (long Bytes, int Collections) released) && collections - released.Collections >= IlJitLimits.CollectionsToFree)
        {
            _released.Dequeue();
            Volatile.Write(ref _releasedBytes, _releasedBytes - released.Bytes);
        }

        // Code no longer kept but not yet collected takes room as kept code does, else an offer would find none and
        // evict none while it waits on the collector.
        long keep = IlJitLimits.MaxLiveBytes - IlJitLimits.EvictionHeadroom - bytes - _releasedBytes;
        long budget = (long)heat * IlJitLimits.EvictedHeatPerHeat;
        for (int steps = Math.Min(_codes.Count, IlJitLimits.MaxEvictionSteps); _bytes > keep && evicted.Bytes < bytes && steps > 0; steps--)
        {
            if (_hand >= _codes.Count)
                _hand = 0;
            IlJitCode code = _codes[_hand];
            long codeHeat = code.HeatAt(epoch);
            // Heat is below 2^31 and sizes about MaxLiveBytes (2^29) at most, so the products fit in a long.
            if (codeHeat * bytes < heat * code.Size && evicted.Heat + codeHeat <= budget &&
                (evicted.Bytes + code.Size <= bytes || !Fits(bytes, evicted.Bytes)))
            {
                evicted.Bytes += code.Size;
                evicted.Heat += codeHeat;
                Evict(_hand, epoch);
                continue;
            }

            _hand++;
        }

        return Fits(bytes, evicted.Bytes);
    }

    /// <summary>
    /// Whether <paramref name="bytes"/> fit beside code kept and not yet collected, bar the <paramref name="evicted"/>
    /// the offer evicted: that is the offer's at once, so other offers cannot take it first once collections free it,
    /// and compiled code holds at most the bound and the offer.
    /// </summary>
    private static bool Fits(long bytes, long evicted) =>
        _bytes + _releasedBytes + bytes - Math.Min(evicted, bytes) <= IlJitLimits.MaxLiveBytes;

    private static void Release(long bytes)
    {
        _released.Enqueue((bytes, GC.CollectionCount(GC.MaxGeneration)));
        Volatile.Write(ref _releasedBytes, _releasedBytes + bytes);
    }

    private static void Evict(int index, int epoch)
    {
        IlJitCode code = _codes[index];
        _codes.RemoveAt(index);
        if (index < _hand)
            _hand--;
        Volatile.Write(ref _bytes, _bytes - code.Size);
        Release(code.Size);
        code.IsEvicted = true;
        IlJitState state = code.Owner!;
        if (ReferenceEquals(state.Code, code))
            state.Code = null;
        if (ReferenceEquals(state.Previous, code))
            state.Previous = null;
        // The code keeps its heat, so frames that still run it offer it again at once, and it is kept again as soon as
        // it is hotter per byte than what the cache keeps.
        state.Age(epoch);
        state.Heat = (int)Math.Min(int.MaxValue, (long)state.Heat + code.HeatAt(epoch));
    }
}

/// <summary>
/// Experimental frame code runner that compiles hot code to IL with <see cref="System.Reflection.Emit.DynamicMethod"/>.
/// Off by default; see <see cref="IlJitOptions"/>. Frames run on the interpreter until their code was entered
/// <see cref="IlJitOptions.Threshold"/> times (and at least <see cref="IlJitLimits.MinEntries"/>) and ran an opcode
/// per <see cref="IlJitLimits.CompiledBytesPerOpcode"/> bytes it takes compiled, then it compiles in
/// the background, hottest code first, and later offers run compiled. Heat is the work frames run in a code
/// (<see cref="IlJitHeat"/>), interpreted or compiled.
/// </summary>
/// <remarks>
/// <para>Only frames of machines that process blocks (<see cref="VirtualMachine{TGasPolicy}.ProcessesBlocks"/>), whose
/// transactions pay for their gas, heat code or have it compiled. Calls, simulations and traces only
/// run what those compiled, so requests that cost nothing cannot spend the compiler or the cache, and code a state
/// override supplies is never compiled. <see cref="IlJitOptions.Synchronous"/>, for tests, compiles in every machine.</para>
/// <para>Compiled code hands a frame back to the interpreter, exactly as the interpreter would hold it, before anything
/// it does not reimplement and before any check that would fail, so every fault, gas charge and opcode count is the
/// interpreter's own.</para>
/// </remarks>
internal sealed class IlJitFrameCodeRunner : FrameCodeRunner<EthereumGasPolicy>
{
    internal static readonly IlJitFrameCodeRunner Instance = new();

    /// <summary>Codes waiting for the background compiler; it takes the hottest first. Locked, and waited on, by itself.</summary>
    private static readonly List<Job> _jobs = [];
    private static int _compilerStarted;
    private static long _compiles;

    internal static int PollInterval => CancellationPollInterval;

    /// <summary>Codes IL was emitted for, in this process.</summary>
    internal static long Compiles => Interlocked.Read(ref _compiles);

    private IlJitFrameCodeRunner() { }

    protected internal override EvmExceptionType Run(
        VirtualMachine<EthereumGasPolicy> vm,
        CodeInfo codeInfo,
        OpcodeBodySet bodies,
        scoped ref EvmStack stack,
        scoped ref EthereumGasPolicy gas,
        ref nint programCounter,
        ref int opCodesSincePoll,
        FrameRunFlags flags)
    {
        // Action tracers read stack-underflow details the dispatch loop writes, so traced frames stay on it.
        if (ContractVersion != 2 || bodies.UsesCallDestinations || vm.IsTracingActions)
            return Declined;

        bool processesBlocks = IlJitOptions.Synchronous || vm.ProcessesBlocks;
        if (GetState(codeInfo, processesBlocks) is not { } state)
            return Declined;

        // A frame is offered at its entry and again where it resumes after each call; only entries count.
        bool sample = (flags & AtLoopSample) != 0;
        IlJitCode? code = GetCode(state, codeInfo, bodies, entering: programCounter == 0 || sample, processesBlocks);
        if (code is not null)
        {
            EvmExceptionType result = code.Run(vm, ref stack, ref gas, ref programCounter, ref opCodesSincePoll, (flags & FrameRunFlags.Cancelable) != 0, heats: processesBlocks);
            if (result != Declined || !processesBlocks || !IlJitOptions.SampleLoops)
                return result;
        }

        // What the interpreter runs of the frame heats the code (OnInterpreted).
        if (!processesBlocks || state.IsRejected)
            return Declined;
        return IlJitOptions.SampleLoops && !vm.VmState.ExecutionType.IsAnyCreate() && EthereumGasPolicy.GetRemainingGas(in gas) >= LoopSampleInterval
            ? SampleInterpretedLoop : DeclinedReportingOpcodes;
    }

    protected internal override void OnInterpreted(CodeInfo codeInfo, int opCodes)
    {
        if (Volatile.Read(ref CodeState(codeInfo)) is IlJitState state)
            IlJitHeat.Count(state, opCodes);
    }

    /// <summary>Polls for cancellation, as the dispatch loop does after a taken jump once the interval is spent.</summary>
    internal static void Poll(VirtualMachine<EthereumGasPolicy> vm) => PollCancellation(vm);

    /// <summary>The state of <paramref name="codeInfo"/>; only frames of block processing create one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IlJitState? GetState(CodeInfo codeInfo, bool processesBlocks)
    {
        object? state = Volatile.Read(ref CodeState(codeInfo));
        return state is IlJitState jit ? jit : processesBlocks && state is null ? CreateState(codeInfo) : null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IlJitState? CreateState(CodeInfo codeInfo)
    {
        IlJitState created = codeInfo.CodeSpan.Length > IlJitLimits.MaxCodeSize ? IlJitState.Rejected : new IlJitState();
        object? other = Interlocked.CompareExchange(ref CodeState(codeInfo), created, null);
        return other is null ? created : other as IlJitState;
    }

    private static IlJitCode? GetCode(IlJitState state, CodeInfo codeInfo, OpcodeBodySet bodies, bool entering, bool processesBlocks)
    {
        IlJitCode? code = state.Find(bodies);
        if (!processesBlocks)
            return code;
        if (code is null)
            return entering ? Offer(state, codeInfo, bodies) : null;

        if (code.IsPartial && entering)
            Continue(state, codeInfo, code);
        return code;
    }

    /// <summary>A frame entered <paramref name="state"/>'s code and found none for <paramref name="bodies"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IlJitCode? Offer(IlJitState state, CodeInfo codeInfo, OpcodeBodySet bodies)
    {
        if (state.IsRejected)
            return null;

        int entries = state.Entries < int.MaxValue ? ++state.Entries : int.MaxValue;
        if (state.Code is not null || state.Previous is not null)
        {
            // Compiled for another body set: compile for this one too only once frames keep entering for it, so the
            // odd frame on another fork does not displace code the head runs.
            if (!ReferenceEquals(state.Wanted, bodies))
            {
                state.Wanted = bodies;
                state.WantedEntries = 0;
            }

            entries = ++state.WantedEntries;
        }

        state.Age(IlJitHeat.Epoch);
        if (entries <= IlJitOptions.Threshold || state.Heat < state.RetryHeat
            || (!IlJitOptions.Synchronous && (entries < IlJitLimits.MinEntries || state.Heat < state.CompiledSize(codeInfo.CodeSpan.Length) / IlJitLimits.CompiledBytesPerOpcode)))
            return null;
        if (Volatile.Read(ref state.Compiling) != 0 || Interlocked.CompareExchange(ref state.Compiling, 1, 0) != 0)
            return null;

        if (IlJitOptions.Synchronous)
        {
            Compile(state, codeInfo, bodies, synchronous: true);
            return state.Find(bodies);
        }

        if (!Enqueue(new Job(state, codeInfo, bodies)))
            Volatile.Write(ref state.Compiling, 0);
        return null;
    }

    /// <summary>
    /// A frame entered code with regions left to compile: queues the rest when nothing has it queued (a hotter code may
    /// have displaced it) and preparing it never failed.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Continue(IlJitState state, CodeInfo codeInfo, IlJitCode code)
    {
        if (state.IsRejected)
            return;

        if (Volatile.Read(ref state.Compiling) == 0 && Interlocked.CompareExchange(ref state.Compiling, 1, 0) == 0 && !Enqueue(new Job(state, codeInfo, code.Bodies)))
            Volatile.Write(ref state.Compiling, 0);
    }

    /// <summary>Emits <paramref name="state"/>'s code for <paramref name="bodies"/>, publishes it and has its regions compiled, the wanted first.</summary>
    private static void Compile(IlJitState state, CodeInfo codeInfo, OpcodeBodySet bodies, bool synchronous)
    {
        bool queued = false;
        try
        {
            int heat = state.HeatAt(IlJitHeat.Epoch);
            IlJitCache.Evicted evicted = default;
            if (!IlJitCache.MakeRoom(state.CompiledSize(codeInfo.CodeSpan.Length), heat, ref evicted))
            {
                state.TurnDown(heat);
                return;
            }

            long deadline = Deadline();
            Interlocked.Increment(ref _compiles);
            state.Compiles++;
            // Only attached where dynamic code is supported.
            IlJitCode? code = RuntimeFeature.IsDynamicCodeSupported ? IlJitCompiler.Compile(codeInfo, bodies, deadline) : null;
            if (code is null)
            {
                state.IsRejected = true;
                return;
            }

            state.Size = code.Size;

            // Frames enter each region once it is ready, those they wanted first, while the rest compile.
            if (!IlJitCache.TryAdd(state, code, heat, ref evicted))
            {
                state.TurnDown(heat);
                return;
            }

            queued = !code.Prepare(deadline, yields: !synchronous) && Enqueue(new Job(state, codeInfo, bodies));
        }
        catch when (!synchronous)
        {
            // A failed compile leaves the code on the interpreter, which is always correct.
            state.IsRejected = true;
        }
        finally
        {
            if (!queued)
                Volatile.Write(ref state.Compiling, 0);
        }
    }

    /// <summary>Has the runtime compile more regions of <paramref name="code"/>, on the background compiler.</summary>
    private static void Prepare(IlJitState state, CodeInfo codeInfo, IlJitCode code)
    {
        bool queued = false;
        try
        {
            queued = !code.Prepare(Deadline(), yields: true) && Enqueue(new Job(state, codeInfo, code.Bodies));
        }
        catch
        {
            // The regions left stay on the interpreter, which is always correct, and the code is not compiled again.
            state.IsRejected = true;
        }
        finally
        {
            if (!queued)
                Volatile.Write(ref state.Compiling, 0);
        }
    }

    private static long Deadline() => Stopwatch.GetTimestamp() + IlJitLimits.CompileBudgetMilliseconds * Stopwatch.Frequency / 1000;

    private readonly record struct Job(IlJitState State, CodeInfo CodeInfo, OpcodeBodySet Bodies)
    {
        /// <summary>How hot what the job compiles is: the code it prepares, or else what frames heated the state to.</summary>
        public int HeatAt(int epoch) => State.Find(Bodies) is { } code ? code.HeatAt(epoch) : State.HeatAt(epoch);
    }

    /// <summary>Queues <paramref name="job"/>; when the queue is full it displaces the coldest job if hotter than it, or is dropped.</summary>
    /// <returns>Whether <paramref name="job"/> was queued; a displaced job's code is free to be offered again.</returns>
    private static bool Enqueue(Job job)
    {
        EnsureCompilerStarted();
        Job displaced;
        lock (_jobs)
        {
            if (_jobs.Count < IlJitLimits.MaxQueuedCompiles)
            {
                _jobs.Add(job);
                Monitor.Pulse(_jobs);
                return true;
            }

            int epoch = IlJitHeat.Epoch;
            int coldest = 0;
            for (int i = 1; i < _jobs.Count; i++)
            {
                if (_jobs[i].HeatAt(epoch) < _jobs[coldest].HeatAt(epoch))
                    coldest = i;
            }

            displaced = _jobs[coldest];
            if (displaced.HeatAt(epoch) >= job.HeatAt(epoch))
                return false;
            _jobs[coldest] = job;
        }

        Volatile.Write(ref displaced.State.Compiling, 0);
        return true;
    }

    private static Job Dequeue()
    {
        lock (_jobs)
        {
            while (_jobs.Count == 0)
                Monitor.Wait(_jobs);

            int epoch = IlJitHeat.Epoch;
            int hottest = 0;
            for (int i = 1; i < _jobs.Count; i++)
            {
                if (_jobs[i].HeatAt(epoch) > _jobs[hottest].HeatAt(epoch))
                    hottest = i;
            }

            Job job = _jobs[hottest];
            _jobs[hottest] = _jobs[^1];
            _jobs.RemoveAt(_jobs.Count - 1);
            return job;
        }
    }

    /// <summary>Whether a code hotter than <paramref name="code"/> waits for the background compiler, which then turns to it.</summary>
    internal static bool HasHotterJob(IlJitCode code)
    {
        lock (_jobs)
        {
            int epoch = IlJitHeat.Epoch;
            int heat = code.HeatAt(epoch);
            foreach (Job job in _jobs)
            {
                if (job.HeatAt(epoch) > heat)
                    return true;
            }

            return false;
        }
    }

    private static void EnsureCompilerStarted()
    {
        if (Volatile.Read(ref _compilerStarted) != 0 || Interlocked.Exchange(ref _compilerStarted, 1) != 0)
            return;

        new Thread(static () =>
        {
            while (true)
            {
                Job job = Dequeue();
                // A code is queued again while regions of it are left to prepare, and only ever once at a time.
                if (job.State.Find(job.Bodies) is { } code)
                    Prepare(job.State, job.CodeInfo, code);
                else
                    Compile(job.State, job.CodeInfo, job.Bodies, synchronous: false);
            }
        })
        {
            IsBackground = true,
            Name = "Nethermind EVM JIT",
            Priority = ThreadPriority.BelowNormal,
        }.Start();
    }
}
