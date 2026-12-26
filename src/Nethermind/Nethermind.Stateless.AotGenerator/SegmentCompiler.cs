// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace Nethermind.Stateless.AotGenerator;

/// <summary>Compiles one segment into the body of a guest dispatch handler.</summary>
/// <remarks>
/// The handler keeps the EVM stack in locals, as 64-bit limbs, and writes back only the words that changed when it
/// leaves. It runs only with gas for the whole segment and room on the stack for all of it; otherwise it hands the
/// first instruction to the interpreter. An instruction it cannot run in line (memory outside the active words,
/// calldata past its end, a destination not yet analyzed) writes back the stack, charges the gas of the instructions
/// before it and hands that instruction to the interpreter, which carries on from there.
/// </remarks>
internal sealed partial class SegmentCompiler
{
    private static readonly BigInteger Word = BigInteger.One << 256;
    private static readonly BigInteger WordMask = Word - 1;

    private readonly Segment _segment;
    private readonly CodeMap _map;
    private HashSet<int> _destinations => _map.Destinations;
    private readonly List<string> _lines = [];
    private readonly List<Value> _model = [];
    private readonly HashSet<int> _loaded = [];
    private int _base;
    private int _minBase;
    private int _maxUp;
    private int _temp;
    private int _gas;
    private int _scratch;
    private bool _wroteMemory;
    private string? _dynamicTarget;

    private SegmentCompiler(Segment segment, CodeMap map)
    {
        _segment = segment;
        _map = map;
    }

    /// <summary>Whether the segment holds an opcode a fork introduced after Frontier: PUSH0 or a shift.</summary>
    public static (bool Push0, bool Shifts) Forks(Segment segment)
    {
        bool push0 = false, shifts = false;
        foreach (Op op in segment.Ops)
        {
            push0 |= op.Opcode == Opcodes.Push0;
            shifts |= op.Opcode is Opcodes.Shl or Opcodes.Shr;
        }

        return (push0, shifts);
    }

    public static string Compile(Segment segment, CodeMap map) => new SegmentCompiler(segment, map).Render();

    /// <summary>Where to go on at <paramref name="pc"/>: past it, charging its gas, if it is a JUMPDEST, as the
    /// interpreter's jumps do, which saves dispatching it.</summary>
    private (int Pc, int Gas) Landing(int pc) =>
        _destinations.Contains(pc) && _map.IndexOf.ContainsKey(pc + 1) ? (pc + 1, Opcodes.StaticGas(Opcodes.JumpDest)) : (pc, 0);

    private abstract record Value;
    private sealed record Const(BigInteger V) : Value;
    /// <summary>The word <paramref name="Depth"/> slots below the stack head at entry, 1 for the top.</summary>
    private sealed record Slot(int Depth) : Value;
    private sealed record Limbs(string[] L) : Value;

    private static string Lit(ulong v) => $"0x{v:X}UL";
    private static string Lit(BigInteger v) => Lit((ulong)(v & ulong.MaxValue));
    private static readonly string Zero = Lit(0UL);
    private static readonly string Ones = Lit(ulong.MaxValue);

    [GeneratedRegex(@"^(s\d+_\d|t\d+|0x[0-9A-F]+UL)$")]
    private static partial Regex PlainName();

    private string Temp() => $"t{++_temp}";
    private void Emit(string line) => _lines.Add("            " + line);

    private void Extend(int n)
    {
        while (_model.Count < n)
        {
            _base--;
            _model.Insert(0, new Slot(-_base));
        }

        _minBase = Math.Min(_minBase, _base);
    }

    private void Push(Value v)
    {
        _model.Add(v);
        _maxUp = Math.Max(_maxUp, _base + _model.Count);
    }

    private Value Pop()
    {
        Extend(1);
        Value v = _model[^1];
        _model.RemoveAt(_model.Count - 1);
        return v;
    }

    private string[] LimbsOf(Value v)
    {
        switch (v)
        {
            case Const c:
                return [Lit(c.V), Lit(c.V >> 64), Lit(c.V >> 128), Lit(c.V >> 192)];
            case Slot s:
                if (_loaded.Add(s.Depth))
                {
                    for (int k = 0; k < 4; k++) Emit($"ulong s{s.Depth}_{k} = Unsafe.Subtract(ref w, {4 * s.Depth - k});");
                }

                return [$"s{s.Depth}_0", $"s{s.Depth}_1", $"s{s.Depth}_2", $"s{s.Depth}_3"];
            case Limbs l:
                return l.L;
            default:
                throw new InvalidOperationException();
        }
    }

    private Limbs Var(string[] expressions)
    {
        string[] names = new string[expressions.Length];
        for (int i = 0; i < expressions.Length; i++)
        {
            if (PlainName().IsMatch(expressions[i]))
            {
                names[i] = expressions[i];
            }
            else
            {
                names[i] = Temp();
                Emit($"ulong {names[i]} = {expressions[i]};");
            }
        }

        return new Limbs(names);
    }

    private Limbs Bool(string expression)
    {
        string name = Temp();
        Emit($"ulong {name} = ({expression}) ? 1UL : 0UL;");
        return new Limbs([name, Zero, Zero, Zero]);
    }

    private static string Store(int position, int limb, string expression)
    {
        int offset = 4 * position + limb;
        string destination = offset >= 0 ? $"Unsafe.Add(ref w, {offset})" : $"Unsafe.Subtract(ref w, {-offset})";
        return $"{destination} = {expression};";
    }

    /// <summary>Leaves the handler before the instruction at <paramref name="pc"/>, charging <paramref name="gasBefore"/>.</summary>
    /// <param name="resolve">Whether the interpreter runs that instruction (an instruction the handler could not), or
    /// dispatch goes on there as at any other position (the way a conditional jump left the path).</param>
    private List<string> Deoptimize(int pc, int gasBefore, bool resolve = true)
    {
        // Until the path writes memory it has changed nothing the interpreter would see differently: the stack and the
        // gas are written only where it leaves, and memory it grew is charged, so running it again charges nothing.
        // The interpreter then runs it all from the start, with no stack to write back.
        if (resolve && !_wroteMemory)
            return ["return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, Entry(&AotFallback));"];

        List<string> reads = [];
        List<string> stores = [];
        for (int j = 0; j < _model.Count; j++)
        {
            Value v = _model[j];
            int position = _base + j;
            if (v is Slot unmoved && -unmoved.Depth == position) continue;

            string[] limbs;
            if (v is Slot s && !_loaded.Contains(s.Depth))
            {
                // Read here, not where the main path would, so the read lands inside this branch.
                limbs = new string[4];
                for (int k = 0; k < 4; k++)
                {
                    limbs[k] = Temp();
                    reads.Add($"ulong {limbs[k]} = Unsafe.Subtract(ref w, {4 * s.Depth - k});");
                }
            }
            else
            {
                limbs = LimbsOf(v);
            }

            for (int k = 0; k < 4; k++) stores.Add(Store(position, k, limbs[k]));
        }

        int net = _base + _model.Count;
        List<string> body = [.. reads, .. stores, $"gas -= {gasBefore};"];
        if (net != 0)
        {
            body.Add($"head += {net};");
            body.Add($"sp = ref Moved(ref sp, {net});");
        }

        body.Add($"ip = ref Unsafe.Add(ref ip, {pc - _segment.Start});");
        body.Add(resolve
            ? "return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, Entry(&AotFallback));"
            : "return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, NextHandler(handlers, ref ip));");
        return body;
    }

    private void Guard(string condition, int pc, int gasBefore, bool resolve = true)
    {
        List<string> body = Deoptimize(pc, gasBefore, resolve);
        Emit($"if ({condition})");
        Emit("{");
        foreach (string line in body) Emit("    " + line);
        Emit("}");
    }

    private static string NotUInt32(string[] o) => $"({o[1]} | {o[2]} | {o[3]} | ({o[0]} >> 32)) != 0";

    private static string Scratch(int limb) => $"Unsafe.Add(ref w, @SCR@ + {limb})";

    private void MemoryOp(byte opcode, int pc, int gasBefore)
    {
        _scratch = Math.Max(_scratch, opcode == Opcodes.MStore ? 2 : 1);
        Extend(opcode == Opcodes.MStore ? 2 : 1);
        string[] offset = LimbsOf(_model[^1]);
        string memory = Temp();
        if (opcode == Opcodes.CallDataLoad)
        {
            Guard($"{NotUInt32(offset)} || {offset[0]} + 32 > (ulong)AlignedStack(ref stack).InputDataLength", pc, gasBefore);
            Emit($"GuestWord.LoadMemoryWord(ref {Scratch(0)}, ref Unsafe.Add(ref Unsafe.AsRef(in AlignedStack(ref stack).InputData), (nint){offset[0]}));");
        }
        else if (opcode == Opcodes.MStore)
        {
            // Grows the memory here, charging the expansion to the gas left after the instructions so far, which the
            // check at entry covers. Leaves when it cannot, or when what is left no longer covers the rest of the path:
            // the interpreter then runs the store on the grown memory, which charges nothing more.
            string left = Temp();
            Emit($"ref byte {memory} = ref Unsafe.NullRef<byte>();");
            Emit($"if (!({NotUInt32(offset)}))");
            Emit("{");
            Emit($"    {memory} = ref AlignedMemory(ref state).GetActiveInitializedRange({offset[0]}, EvmPooledMemory.WordSize);");
            Emit($"    if (Unsafe.IsNullRef(ref {memory}))");
            Emit("    {");
            Emit($"        nuint {left} = gas - {_gas};");
            Emit($"        {memory} = ref AotPrepareWord(ref state, {offset[0]}, ref {left});");
            Emit($"        gas = {left} + {_gas};");
            Emit("    }");
            Emit("}");
            Guard($"Unsafe.IsNullRef(ref {memory}) || !Covers(gas, @GAS@)", pc, gasBefore);
            string[] value = LimbsOf(_model[^2]);
            for (int k = 0; k < 4; k++) Emit($"{Scratch(k)} = {value[k]};");
            Emit($"GuestWord.StoreMemoryWord(ref {memory}, ref {Scratch(4)});");
            _wroteMemory = true;
        }
        else
        {
            Emit($"ref byte {memory} = ref Unsafe.NullRef<byte>();");
            Emit($"if (!({NotUInt32(offset)})) {memory} = ref AlignedMemory(ref state).GetActiveInitializedRange({offset[0]}, EvmPooledMemory.WordSize);");
            Guard($"Unsafe.IsNullRef(ref {memory})", pc, gasBefore);
            Emit($"GuestWord.LoadMemoryWord(ref {Scratch(0)}, ref {memory});");
        }

        if (opcode == Opcodes.MStore)
        {
            Pop();
            Pop();
            return;
        }

        Pop();
        string[] names = new string[4];
        for (int k = 0; k < 4; k++)
        {
            names[k] = Temp();
            Emit($"ulong {names[k]} = {Scratch(k)};");
        }

        Push(new Limbs(names));
    }

    private void Arithmetic(Op op)
    {
        byte o = op.Opcode;
        if (o == Opcodes.Push0)
        {
            Push(new Const(BigInteger.Zero));
        }
        else if (op.IsPush)
        {
            Push(new Const(op.Immediate));
        }
        else if (o is >= Opcodes.Dup1 and <= Opcodes.Dup16)
        {
            int n = o - Opcodes.Dup1 + 1;
            Extend(n);
            Push(_model[^n]);
        }
        else if (o is >= Opcodes.Swap1 and <= Opcodes.Swap16)
        {
            int n = o - Opcodes.Swap1 + 1;
            Extend(n + 1);
            (_model[^1], _model[^(1 + n)]) = (_model[^(1 + n)], _model[^1]);
        }
        else if (o == Opcodes.Pop)
        {
            Pop();
        }
        else if (o == Opcodes.JumpDest)
        {
        }
        else if (o is Opcodes.Add or Opcodes.Sub or Opcodes.And or Opcodes.Or or Opcodes.Xor or Opcodes.Lt or Opcodes.Gt or Opcodes.Slt or Opcodes.Sgt or Opcodes.Eq)
        {
            Binary(o);
        }
        else if (o == Opcodes.IsZero)
        {
            Value a = Pop();
            if (a is Const c)
            {
                Push(new Const(c.V.IsZero ? BigInteger.One : BigInteger.Zero));
                return;
            }

            string[] l = LimbsOf(a);
            Push(Bool($"({l[0]} | {l[1]} | {l[2]} | {l[3]}) == 0"));
        }
        else if (o == Opcodes.Not)
        {
            Value a = Pop();
            if (a is Const c)
            {
                Push(new Const(c.V ^ WordMask));
                return;
            }

            // A new array: a duplicated word shares the limbs of its source.
            string[] limbs = LimbsOf(a);
            string[] inverted = new string[limbs.Length];
            for (int i = 0; i < limbs.Length; i++) inverted[i] = $"~{limbs[i]}";
            Push(Var(inverted));
        }
        else if (o is Opcodes.Shl or Opcodes.Shr)
        {
            Shift(o);
        }
        else
        {
            throw new InvalidOperationException($"Opcode 0x{o:x2} at {op.Pc} cannot be compiled.");
        }
    }

    private static BigInteger Signed(BigInteger v) => v >= (BigInteger.One << 255) ? v - Word : v;

    private void Binary(byte o)
    {
        Value a = Pop(), b = Pop();
        if (a is Const ca && b is Const cb)
        {
            BigInteger x = ca.V, y = cb.V;
            BigInteger r = o switch
            {
                Opcodes.Add => (x + y) & WordMask,
                Opcodes.Sub => (x - y) & WordMask,
                Opcodes.And => x & y,
                Opcodes.Or => x | y,
                Opcodes.Xor => x ^ y,
                Opcodes.Lt => x < y ? 1 : 0,
                Opcodes.Gt => x > y ? 1 : 0,
                Opcodes.Eq => x == y ? 1 : 0,
                Opcodes.Slt => Signed(x) < Signed(y) ? 1 : 0,
                _ => Signed(x) > Signed(y) ? 1 : 0,
            };
            Push(new Const(r));
            return;
        }

        string[] A = LimbsOf(a), B = LimbsOf(b);
        switch (o)
        {
            case Opcodes.Add:
                {
                    string r0 = Temp(), c0 = Temp();
                    Emit($"ulong {r0} = {A[0]} + {B[0]}; ulong {c0} = {r0} < {B[0]} ? 1UL : 0UL;");
                    List<string> output = [r0];
                    string carry = c0;
                    for (int k = 1; k <= 2; k++)
                    {
                        string s = Temp(), r = Temp(), cn = Temp();
                        Emit($"ulong {s} = {A[k]} + {B[k]}; ulong {r} = {s} + {carry}; ulong {cn} = ({s} < {B[k]} ? 1UL : 0UL) | ({r} < {s} ? 1UL : 0UL);");
                        output.Add(r);
                        carry = cn;
                    }

                    string r3 = Temp();
                    Emit($"ulong {r3} = {A[3]} + {B[3]} + {carry};");
                    output.Add(r3);
                    Push(new Limbs(output.ToArray()));
                    break;
                }
            case Opcodes.Sub:
                {
                    string r0 = Temp(), b0 = Temp();
                    Emit($"ulong {r0} = {A[0]} - {B[0]}; ulong {b0} = {A[0]} < {B[0]} ? 1UL : 0UL;");
                    List<string> output = [r0];
                    string borrow = b0;
                    for (int k = 1; k <= 2; k++)
                    {
                        string s = Temp(), r = Temp(), bn = Temp();
                        Emit($"ulong {s} = {A[k]} - {B[k]}; ulong {r} = {s} - {borrow}; ulong {bn} = ({A[k]} < {B[k]} ? 1UL : 0UL) | ({s} < {borrow} ? 1UL : 0UL);");
                        output.Add(r);
                        borrow = bn;
                    }

                    string r3 = Temp();
                    Emit($"ulong {r3} = {A[3]} - {B[3]} - {borrow};");
                    output.Add(r3);
                    Push(new Limbs(output.ToArray()));
                    break;
                }
            case Opcodes.And or Opcodes.Or or Opcodes.Xor:
                {
                    string symbol = o == Opcodes.And ? "&" : o == Opcodes.Or ? "|" : "^";
                    string[] output = new string[4];
                    for (int k = 0; k < 4; k++)
                    {
                        string x = A[k], y = B[k];
                        output[k] = o == Opcodes.And
                            ? x == Zero || y == Zero ? Zero : x == Ones ? y : y == Ones ? x : $"{x} & {y}"
                            : x == Zero ? y : y == Zero ? x : $"{x} {symbol} {y}";
                    }

                    Push(Var(output));
                    break;
                }
            case Opcodes.Eq:
                Push(Bool($"(({A[0]} ^ {B[0]}) | ({A[1]} ^ {B[1]}) | ({A[2]} ^ {B[2]}) | ({A[3]} ^ {B[3]})) == 0"));
                break;
            default:
                {
                    // LT and SLT compare a < b, GT and SGT b < a; a is the top.
                    (string[] L, string[] R) = o is Opcodes.Lt or Opcodes.Slt ? (A, B) : (B, A);
                    string top = o is Opcodes.Slt or Opcodes.Sgt
                        ? $"unchecked((long){L[3]}) < unchecked((long){R[3]})"
                        : $"{L[3]} < {R[3]}";
                    Push(Bool($"{L[3]} != {R[3]} ? {top} : {L[2]} != {R[2]} ? {L[2]} < {R[2]} : {L[1]} != {R[1]} ? {L[1]} < {R[1]} : {L[0]} < {R[0]}"));
                    break;
                }
        }
    }

    private void Shift(byte o)
    {
        Value s = Pop(), v = Pop();
        if (s is not Const shiftConst) throw new InvalidOperationException("A compiled shift takes its amount from a push.");
        BigInteger amount = shiftConst.V;
        if (v is Const cv)
        {
            Push(new Const(amount >= 256 ? BigInteger.Zero : o == Opcodes.Shl ? (cv.V << (int)amount) & WordMask : cv.V >> (int)amount));
            return;
        }

        if (amount >= 256)
        {
            Push(new Const(BigInteger.Zero));
            return;
        }

        string[] V = LimbsOf(v);
        int q = (int)amount / 64, r = (int)amount % 64;
        string[] output = new string[4];
        for (int k = 0; k < 4; k++)
        {
            List<string> parts = [];
            if (o == Opcodes.Shl)
            {
                int hi = k - q, lo = k - q - 1;
                if (hi >= 0) parts.Add(r != 0 ? $"({V[hi]} << {r})" : V[hi]);
                if (r != 0 && lo >= 0) parts.Add($"({V[lo]} >> {64 - r})");
            }
            else
            {
                int lo = k + q, hi = k + q + 1;
                if (lo <= 3) parts.Add(r != 0 ? $"({V[lo]} >> {r})" : V[lo]);
                if (r != 0 && hi <= 3) parts.Add($"({V[hi]} << {64 - r})");
            }

            output[k] = parts.Count > 0 ? string.Join(" | ", parts) : Zero;
        }

        Push(Var(output));
    }

    /// <summary>Compiles the instructions and returns the line that moves the instruction pointer past them.</summary>
    private string Generate()
    {
        string? condition = null;
        BigInteger? target = null;
        for (int i = 0; i < _segment.Ops.Length; i++)
        {
            Op op = _segment.Ops[i];
            bool inside = i < _segment.Ops.Length - 1 || _segment.End is SegmentEnd.Fall;
            int gasBefore = _gas;
            _gas += Opcodes.StaticGas(op.Opcode);
            byte o = op.Opcode;
            if (o is Opcodes.MLoad or Opcodes.MStore or Opcodes.CallDataLoad)
            {
                MemoryOp(o, op.Pc, gasBefore);
                continue;
            }

            if (o == Opcodes.CallDataSize)
            {
                string n = Temp();
                Emit($"ulong {n} = (ulong)AlignedStack(ref stack).InputDataLength;");
                Push(new Limbs([n, Zero, Zero, Zero]));
                continue;
            }

            if (o == Opcodes.Jump && _segment.End == SegmentEnd.DynamicJump)
            {
                Extend(1);
                Value destination = _model[^1];
                if (destination is Const constant && !(constant.V <= int.MaxValue && _destinations.Contains((int)constant.V)))
                {
                    // A constant that is no destination: the interpreter raises the bad jump.
                    Guard("true", op.Pc, gasBefore);
                    Pop();
                    _dynamicTarget = Zero;
                    continue;
                }

                if (destination is not Const)
                {
                    string[] d = LimbsOf(destination);
                    Guard($"({d[1]} | {d[2]} | {d[3]}) != 0 || {d[0]} >= (ulong)AlignedStack(ref stack).CodeLength || !AlignedStack(ref stack).IsAnalyzedJumpDestination((nuint){d[0]})", op.Pc, gasBefore);
                    Pop();
                    _dynamicTarget = d[0];
                    continue;
                }
            }

            if (o is Opcodes.Jump or Opcodes.JumpI && inside)
            {
                // A jump the path goes on across: to its destination, or for a conditional one the way the path follows.
                if (Pop() is not Const followed) throw new InvalidOperationException("A compiled jump takes its destination from a push.");
                if (o == Opcodes.JumpI)
                {
                    bool takes = _segment.Follow[i];
                    int other = takes ? op.Pc + 1 : (int)followed.V;
                    Value c = Pop();
                    // Where the path goes on, the instruction after costs at least the JUMPDEST's gas, which the check at entry
                    // then covers; at its last instruction it does not.
                    (int exit, int landing) = i < _segment.Ops.Length - 1 ? Landing(other) : (other, 0);
                    if (c is Const cc)
                    {
                        // Leaves always when the constant goes the other way.
                        if (cc.V.IsZero == takes) Guard("true", exit, _gas + landing, resolve: false);
                    }
                    else
                    {
                        string[] l = LimbsOf(c);
                        Guard($"({l[0]} | {l[1]} | {l[2]} | {l[3]}) {(takes ? "==" : "!=")} 0", exit, _gas + landing, resolve: false);
                    }
                }

                continue;
            }

            if (o is Opcodes.Jump or Opcodes.JumpI)
            {
                if (Pop() is not Const destination) throw new InvalidOperationException("A compiled jump takes its destination from a push.");
                target = destination.V;
                if (o == Opcodes.JumpI)
                {
                    Value c = Pop();
                    if (c is Const cc)
                    {
                        if (cc.V.IsZero) target = null;
                    }
                    else
                    {
                        string[] l = LimbsOf(c);
                        condition = Temp();
                        Emit($"bool {condition} = ({l[0]} | {l[1]} | {l[2]} | {l[3]}) != 0;");
                    }
                }

                continue;
            }

            Arithmetic(op);
        }

        // Every read before any write: a write may land on a slot a later read takes.
        foreach (Value v in _model)
        {
            if (v is Slot) LimbsOf(v);
        }

        List<string> stores = [];
        for (int j = 0; j < _model.Count; j++)
        {
            Value v = _model[j];
            int position = _base + j;
            if (v is Slot unmoved && -unmoved.Depth == position) continue;
            string[] l = LimbsOf(v);
            for (int k = 0; k < 4; k++) stores.Add(Store(position, k, l[k]));
        }

        foreach (string store in stores) Emit(store);

        int start = _segment.Start;
        if (_dynamicTarget is not null)
        {
            // A destination that passed the check is a JUMPDEST: go on past it, as the interpreter's jumps do.
            _gas += Opcodes.StaticGas(Opcodes.JumpDest);
            return $"ip = ref Unsafe.Add(ref code, (nint){_dynamicTarget} + 1);";
        }

        if (condition is not null) return $"ip = ref Unsafe.Add(ref ip, {condition} ? {(int)target!.Value - start} : {_segment.Next - start});";
        if (target is not null) return $"ip = ref Unsafe.Add(ref ip, {(int)target.Value - start});";
        (int next, int gas) = Landing(_segment.Next);
        _gas += gas;
        return $"ip = ref Unsafe.Add(ref ip, {next - start});";
    }

    private string Render()
    {
        string ipLine = Generate();
        int net = _base + _model.Count;
        int need = -_minBase;
        _maxUp = Math.Max(_maxUp, Math.Max(net, 0));

        List<string> checks = [];
        if (need != 0) checks.Add($"head < {need}");
        int top = _maxUp + _scratch;
        if (top != 0) checks.Add($"head > {1024 - top}");
        checks.Add($"!Covers(gas, {_gas})");

        StringBuilder sb = new();
        sb.AppendLine("        {");
        sb.AppendLine($"            if ({string.Join(" || ", checks)})");
        sb.AppendLine("                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, Entry(&AotFallback));");
        sb.AppendLine("            ref ulong w = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0));");
        foreach (string line in _lines) sb.AppendLine(line);
        sb.AppendLine($"            gas -= {_gas};");
        if (net != 0)
        {
            sb.AppendLine($"            head += {net};");
            sb.AppendLine($"            sp = ref Moved(ref sp, {net});");
        }

        sb.AppendLine("            " + ipLine);
        sb.AppendLine("            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, NextHandler(handlers, ref ip));");
        sb.Append("        }");
        return sb.ToString().Replace("@SCR@", (4 * _maxUp).ToString()).Replace("@GAS@", _gas.ToString());
    }
}
