// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>A polynomial of degree at most 2 in a table's columns (<c>layout.rs</c>'s <c>Form</c>).</summary>
/// <remarks>A monomial is a pair of column indices, -1 marking an absent factor: (-1, -1) is 1, (-1, i) is
/// <c>x_i</c> and (i, j), <c>i &lt;= j</c>, is <c>x_i x_j</c>.</remarks>
internal sealed class Form
{
    private readonly Dictionary<(int, int), E> _terms = [];

    public static Form Constant(E value) => Term(-1, -1, value);

    /// <summary><c>g^exponent x_index</c>.</summary>
    public static Form Column(int index, ulong exponent) => Term(-1, index, Layout.GPow(exponent));

    /// <summary><c>g^exponent x_a x_b</c>.</summary>
    public static Form Product(int a, int b, ulong exponent) => Term(Math.Min(a, b), Math.Max(a, b), Layout.GPow(exponent));

    private static Form Term(int a, int b, E coefficient)
    {
        Form form = new();
        form._terms[(a, b)] = coefficient;
        return form;
    }

    public void AddScaled(Form other, E weight)
    {
        foreach (KeyValuePair<(int, int), E> term in other._terms)
            _terms[term.Key] = _terms.GetValueOrDefault(term.Key) + weight * term.Value;
    }

    public static Form operator +(Form a, Form b)
    {
        Form sum = new();
        sum.AddScaled(a, E.One);
        sum.AddScaled(b, E.One);
        return sum;
    }

    public static Form Sum(IEnumerable<Form> forms)
    {
        Form sum = new();
        foreach (Form form in forms) sum.AddScaled(form, E.One);
        return sum;
    }

    public E Evaluate(ReadOnlySpan<E> columns)
    {
        E result = E.Zero;
        foreach (KeyValuePair<(int, int), E> term in _terms)
        {
            E value = term.Value;
            if (term.Key.Item1 >= 0) value *= columns[term.Key.Item1];
            if (term.Key.Item2 >= 0) value *= columns[term.Key.Item2];
            result += value;
        }
        return result;
    }
}

/// <summary>One block of a bus side, always owned by a table: it spans <c>2^LogRows</c> rows, of which the first
/// <see cref="Rows"/> flush, the rest being padding rows whose leaves are 1.</summary>
internal sealed record BusBlock(int LogRows, ulong Rows, Form[] Coordinates, int Owner);

/// <summary>A table's bus flushes, one tuple a pair, pushed and pulled.</summary>
internal sealed class Flushes
{
    public readonly List<Form[]> Push = [];
    public readonly List<Form[]> Pull = [];

    private void Pair(Form[] push, Form[] pull)
    {
        Push.Add(push);
        Pull.Add(pull);
    }

    public void StateDerived(int pc, int fp, Form nextPc, Form nextFp) =>
        Pair([Form.Constant(Layout.SepState), nextPc, nextFp], [Form.Constant(Layout.SepState), Form.Column(pc, 0), Form.Column(fp, 0)]);

    public void StateStep(int pc, int fp) => StateDerived(pc, fp, Form.Column(pc, 1), Form.Column(fp, 0));

    /// <summary>A pull at <paramref name="count"/> and a push at <paramref name="counter"/>, the same otherwise.</summary>
    private void Counted(Form[] prefix, Form counter, int count, Form[] suffix) =>
        Pair([.. prefix, counter, .. suffix], [.. prefix, Form.Column(count, 0), .. suffix]);

    public void Bytecode(int pc, int count, int opcode, Form[] operands) =>
        Counted([Form.Constant(Layout.SepBytecode), Form.Column(pc, 0)], Form.Column(count, 1), count, [Form.Constant(Layout.GPow((ulong)opcode)), .. operands]);

    public void Memory(Form address, int count, Form[] values) =>
        Counted([Form.Constant(Layout.SepMem), address], Form.Column(count, 1), count, values);

    /// <summary><see cref="Memory"/> when the column <paramref name="flag"/> is 1: the push's counter is
    /// <c>count (1 + flag (g + 1))</c>, so at 0 the pair cancels and touches no cell.</summary>
    public void MemoryIf(ReadOnlySpan<int> flags, Form address, int count, Form[] values)
    {
        Form counter = Form.Column(count, 0);
        foreach (int flag in flags) counter += Form.Product(flag, count, 1) + Form.Product(flag, count, 0);
        Counted([Form.Constant(Layout.SepMem), address], counter, count, values);
    }

    /// <summary>The cell's limbs are the named columns, a missing high one zero.</summary>
    public void MemoryColumns(Form address, int count, params int[] columns)
    {
        Form Limb(int i) => i < columns.Length ? Form.Column(columns[i], 0) : Form.Constant(E.Zero);
        Memory(address, count, [Limb(0), Limb(1), Limb(2)]);
    }
}

/// <summary>One instruction's table: its columns, its bus flushes, its constraints.</summary>
internal sealed class Table(int opcode, string[] columns, Flushes flushes, Func<E[], E[]> constraints)
{
    public readonly int Opcode = opcode;
    public readonly string[] Columns = columns;
    public readonly E[] Padding = new E[columns.Length];
    public readonly Flushes Flushes = flushes;
    public readonly Func<E[], E[]> Constraints = constraints;

    public int Width => Columns.Length;

    public int ConstraintCount => Constraints(new E[Width]).Length;
}

/// <summary>
/// The instruction tables, their bus flushes, and where every committed column sits in the stack (<c>layout.rs</c>;
/// <c>formal/Spec/Verifier/Layout.lean</c>).
/// </summary>
internal sealed class Layout
{
    /// <summary>The bus communicates tuples of 2^BusBits field elements.</summary>
    public const int BusBits = 4;

    /// <summary>The proof system's version, leading the Fiat-Shamir IV's preimage.</summary>
    public static ReadOnlySpan<byte> Tag => "leanvm-v1"u8;

    public const int NumGlobalColumns = 6;
    public const int Memory0 = 0;
    public const int Memory1 = 1;
    public const int Memory2 = 2;
    public const int MemoryFinalCounters = 3;
    public const int BytecodeFinalCounters = 4;
    public const int QKeccak = 5;

    public const int KBits = 64;
    public const int KeccakDepth = 12;
    public const int KeccakMinStepsLog = 9;

    public const int MaxTableLog = 30;
    public const int MinLogMemory = 1;
    public const int MaxLogMemory = 30;
    public const int MaxLogBytecode = 30;
    public const int MinStackedLog = 16;
    public const int MaxStackedLog = 30;

    public const int OpXor = 0;
    public const int OpMul = 1;
    public const int OpSet = 2;
    public const int OpDeref = 3;
    public const int OpJump = 4;
    public const int OpKeccak = 5;
    public const int TableCount = 6;

    public static readonly E SepState = E.One;
    public static readonly E SepMem = E.Gen;
    public static readonly E SepBytecode = new(4, 0);

    private static readonly string[] ArithColumns = ["pc", "fp", "o_a", "o_b", "o_c", "va_0", "va_1", "va_2", "vb_0", "vb_1", "vb_2", "cnt_a", "cnt_b", "cnt_c", "cnt_bc"];
    private static readonly string[] SetColumns = ["pc", "fp", "o", "k_0", "k_1", "k_2", "cnt", "cnt_bc"];
    private static readonly string[] DerefColumns = ["pc", "fp", "o1", "o2", "o3", "f_pc", "f_fp", "ptr", "v3_0", "v3_1", "v3_2", "cnt_ptr", "cnt_target", "cnt_local", "cnt_bc"];
    private static readonly string[] JumpColumns = ["pc", "fp", "o_c", "o_d", "o_f", "v_cond", "v_pc", "v_fp", "cnt_c", "cnt_d", "cnt_f", "cnt_bc", "w", "b"];
    // KECCAK's columns: these, then the input lanes, the output lanes, a read count for each cell read then each
    // written, and cnt_bc. The value lanes are not committed in the table: an input lane is one of q_keccak's slots,
    // and the output lanes' claims are the Keccak reduction's claim on the output.
    private static readonly string[] KeccakHead =
    [
        "pc", "fp", "F", "part_b", "part_a", "o_m0", "o_m1", "o_m2", "o_m3", "o_tail", "o_b8", "o_cap", "o_out",
        "o_x0", "o_x1", "fill", "fill_b", "fill_a"
    ];
    private const int KeccakCells = 13;
    private const int KeccakSlotCells = 4;
    private const int KeccakReadCells = KeccakCells + KeccakSlotCells;
    public const int KeccakFlags = 13;
    public static readonly int KeccakFlagCol = Col(KeccakHead, "F");
    public static readonly int KeccakPartBCol = Col(KeccakHead, "part_b");
    public static readonly int KeccakPartACol = Col(KeccakHead, "part_a");
    public static readonly int KeccakIn = KeccakHead.Length;
    public static readonly int KeccakOut = KeccakIn + LeanVmHash.StateLanes;
    public static readonly int KeccakInw = KeccakOut + KeccakGkr.OutputWords;
    public static readonly int KeccakCnt = KeccakInw + KeccakGkr.InputWords;
    private static readonly int KeccakCntBc = KeccakCnt + KeccakReadCells + KeccakCells;
    public static readonly int QKeccakSlots = LeanVmHash.StateLanes * (LeanVmHash.Rounds / KeccakDepth);
    public static readonly int QKeccakSpare = (1 << Multilinear.Log2Ceil((ulong)QKeccakSlots)) - QKeccakSlots;

    public static readonly int[] TableWidths = [ArithColumns.Length, ArithColumns.Length, SetColumns.Length, DerefColumns.Length, JumpColumns.Length, KeccakCntBc + 1];
    public static readonly int[] GlobalColumnBases = BuildGlobalColumnBases();

    /// <summary>Each table's least log height: 0, but the Keccak reduction's block of steps for KECCAK.</summary>
    private static readonly int[] TableLogFloors = [0, 0, 0, 0, 0, KeccakMinStepsLog];

    private static readonly E[] GenPowers64 = BuildGenPowers();

    public required int LogMemory { get; init; }
    public required int LogBytecode { get; init; }
    public required LeanVmBytecode Bytecode { get; init; }
    public required Table[] Tables { get; init; }
    public required BusBlock[] Push { get; init; }
    public required BusBlock[] Pull { get; init; }
    public required BusBlock[] Count { get; init; }
    /// <summary>Where each column sits, null for a column nothing commits: the KECCAK output lanes.</summary>
    public required Placement?[] Placements { get; init; }
    public required int StackLanes { get; init; }
    public required int StackLog { get; init; }
    public required int[] TableLogHeights { get; init; }
    public required KeccakShape Keccak { get; init; }

    private static int[] BuildGlobalColumnBases()
    {
        int[] bases = new int[TableCount];
        bases[0] = NumGlobalColumns;
        for (int table = 1; table < TableCount; table++) bases[table] = bases[table - 1] + TableWidths[table - 1];
        return bases;
    }

    private static E[] BuildGenPowers()
    {
        E[] powers = new E[64];
        for (int i = 0; i < 64; i++) powers[i] = new E(1UL << i, 0);
        return powers;
    }

    /// <summary><c>g^index</c>, g = x.</summary>
    public static E GPow(ulong index) => index < 64 ? GenPowers64[index] : E.Gen.Pow(index);

    private static int Col(string[] columns, string name)
    {
        int index = Array.IndexOf(columns, name);
        return index >= 0 ? index : throw new InvalidOperationException($"unknown column {name}");
    }

    private static Flushes FlushesArith(int opcode, bool multiply)
    {
        string[] c = ArithColumns;
        int pc = Col(c, "pc"), fp = Col(c, "fp"), oA = Col(c, "o_a"), oB = Col(c, "o_b"), oC = Col(c, "o_c");
        int cntA = Col(c, "cnt_a"), cntB = Col(c, "cnt_b"), cntC = Col(c, "cnt_c"), cntBc = Col(c, "cnt_bc");
        int[] va = [Col(c, "va_0"), Col(c, "va_1"), Col(c, "va_2")];
        int[] vb = [Col(c, "vb_0"), Col(c, "vb_1"), Col(c, "vb_2")];
        Flushes flushes = new();
        flushes.StateStep(pc, fp);
        flushes.Bytecode(pc, cntBc, opcode, [Form.Column(oA, 0), Form.Column(oB, 0), Form.Column(oC, 0), Form.Constant(E.Zero), Form.Constant(E.Zero)]);
        flushes.MemoryColumns(Form.Product(fp, oA, 0), cntA, va);
        flushes.MemoryColumns(Form.Product(fp, oB, 0), cntB, vb);
        Form Product(int a, int b) => Form.Product(va[a], vb[b], 0);
        Form Xor(int i) => Form.Column(va[i], 0) + Form.Column(vb[i], 0);
        Form[] result = multiply
            ? [
                Product(0, 0) + Product(1, 2) + Product(2, 1),
                Product(0, 1) + Product(1, 0) + Product(1, 2) + Product(2, 1) + Product(2, 2),
                Product(0, 2) + Product(1, 1) + Product(2, 0) + Product(2, 2),
            ]
            : [Xor(0), Xor(1), Xor(2)];
        flushes.Memory(Form.Product(fp, oC, 0), cntC, result);
        return flushes;
    }

    private static Flushes FlushesSet()
    {
        string[] c = SetColumns;
        int pc = Col(c, "pc"), fp = Col(c, "fp"), o = Col(c, "o"), cnt = Col(c, "cnt"), cntBc = Col(c, "cnt_bc");
        int[] k = [Col(c, "k_0"), Col(c, "k_1"), Col(c, "k_2")];
        Flushes flushes = new();
        flushes.StateStep(pc, fp);
        flushes.Bytecode(pc, cntBc, OpSet, [Form.Column(o, 0), Form.Column(k[0], 0), Form.Column(k[1], 0), Form.Column(k[2], 0), Form.Constant(E.Zero)]);
        flushes.MemoryColumns(Form.Product(fp, o, 0), cnt, k);
        return flushes;
    }

    private static Flushes FlushesDeref()
    {
        string[] c = DerefColumns;
        int pc = Col(c, "pc"), fp = Col(c, "fp"), o1 = Col(c, "o1"), o2 = Col(c, "o2"), o3 = Col(c, "o3");
        int fPc = Col(c, "f_pc"), fFp = Col(c, "f_fp"), ptr = Col(c, "ptr");
        int cntPtr = Col(c, "cnt_ptr"), cntTarget = Col(c, "cnt_target"), cntLocal = Col(c, "cnt_local"), cntBc = Col(c, "cnt_bc");
        int[] v3 = [Col(c, "v3_0"), Col(c, "v3_1"), Col(c, "v3_2")];
        Form[] Gated(int lane) => [Form.Column(lane, 0), Form.Product(fPc, lane, 0), Form.Product(fFp, lane, 0)];
        // v2 = (1 + f_pc + f_fp) v3 + f_pc (g^2 pc) + f_fp fp, lane-wise: only the low lane takes the K-valued sources.
        Form[] store = [Form.Sum([.. Gated(v3[0]), Form.Product(fPc, pc, 2), Form.Product(fFp, fp, 0)]), Form.Sum(Gated(v3[1])), Form.Sum(Gated(v3[2]))];
        Flushes flushes = new();
        flushes.StateStep(pc, fp);
        flushes.Bytecode(pc, cntBc, OpDeref, [Form.Column(o1, 0), Form.Column(o2, 0), Form.Column(o3, 0), Form.Column(fPc, 0), Form.Column(fFp, 0)]);
        flushes.MemoryColumns(Form.Product(fp, o1, 0), cntPtr, ptr);
        flushes.Memory(Form.Product(ptr, o2, 0), cntTarget, store);
        flushes.MemoryColumns(Form.Product(fp, o3, 0), cntLocal, v3);
        return flushes;
    }

    private static Flushes FlushesJump()
    {
        string[] c = JumpColumns;
        int pc = Col(c, "pc"), fp = Col(c, "fp"), oC = Col(c, "o_c"), oD = Col(c, "o_d"), oF = Col(c, "o_f");
        int cond = Col(c, "v_cond"), dest = Col(c, "v_pc"), frame = Col(c, "v_fp"), b = Col(c, "b");
        int cntC = Col(c, "cnt_c"), cntD = Col(c, "cnt_d"), cntF = Col(c, "cnt_f"), cntBc = Col(c, "cnt_bc");
        Flushes flushes = new();
        // next_pc = b dest + (b + 1) g pc, next_fp = b frame + (b + 1) fp, both derived.
        flushes.StateDerived(pc, fp,
            Form.Product(b, dest, 0) + Form.Product(b, pc, 1) + Form.Column(pc, 1),
            Form.Product(b, frame, 0) + Form.Product(b, fp, 0) + Form.Column(fp, 0));
        flushes.Bytecode(pc, cntBc, OpJump, [Form.Column(oC, 0), Form.Column(oD, 0), Form.Column(oF, 0), Form.Constant(E.Zero), Form.Constant(E.Zero)]);
        flushes.MemoryColumns(Form.Product(fp, oC, 0), cntC, cond);
        flushes.MemoryColumns(Form.Product(fp, oD, 0), cntD, dest);
        flushes.MemoryColumns(Form.Product(fp, oF, 0), cntF, frame);
        return flushes;
    }

    private static readonly int JumpCondition = Col(JumpColumns, "v_cond");
    private static readonly int JumpInverse = Col(JumpColumns, "w");
    private static readonly int JumpFlag = Col(JumpColumns, "b");

    private static E[] JumpConstraints(E[] columns)
    {
        E condition = columns[JumpCondition], inverse = columns[JumpInverse], flag = columns[JumpFlag];
        return [flag + condition * inverse, condition * (flag + E.One)];
    }

    /// <summary>The lanes each of a sponge state's thirteen cells holds, (lo, hi), in the even layout or the odd one,
    /// -1 marking a limb that holds no lane.</summary>
    public static (int Lo, int Hi)[] KeccakCellLanes(bool odd)
    {
        (int, int)[] lanes = new (int, int)[KeccakCells];
        for (int cell = 0; cell < KeccakCells; cell++)
        {
            lanes[cell] = (odd, cell) switch
            {
                (_, >= 9) or (true, >= 1) => (2 * cell - 1, 2 * cell),
                (true, _) => (-1, 0),
                (false, 8) => (16, -1),
                _ => (2 * cell, 2 * cell + 1),
            };
        }
        return lanes;
    }

    /// <summary>A cell limb holding lane <paramref name="even"/> in the even layout and <paramref name="odd"/> in the
    /// odd one, as <paramref name="flag"/> selects: <c>a + flag (a + b)</c>, a missing lane being the column
    /// <paramref name="missing"/>, or zero.</summary>
    private static Form LayoutLimb(int even, int odd, int flag, int missing)
    {
        int a = even >= 0 ? even : missing;
        int b = odd >= 0 ? odd : missing;
        if (a == b) return a >= 0 ? Form.Column(a, 0) : Form.Constant(E.Zero);
        List<Form> terms = [];
        if (a >= 0)
        {
            terms.Add(Form.Column(a, 0));
            terms.Add(Form.Product(flag, a, 0));
        }
        if (b >= 0) terms.Add(Form.Product(flag, b, 0));
        return Form.Sum(terms);
    }

    private static Flushes FlushesKeccak()
    {
        string[] c = KeccakHead;
        int pc = Col(c, "pc"), fp = Col(c, "fp"), fill = Col(c, "fill");
        int fillB = Col(c, "fill_b"), fillA = Col(c, "fill_a");
        int[] oM = [Col(c, "o_m0"), Col(c, "o_m1"), Col(c, "o_m2"), Col(c, "o_m3")];
        int oTail = Col(c, "o_tail"), oB8 = Col(c, "o_b8"), oCap = Col(c, "o_cap"), oOut = Col(c, "o_out");
        int[] x = [Col(c, "o_x0"), Col(c, "o_x1")];
        int inOdd = KeccakInw, outOdd = KeccakInw + 1, val = KeccakInw + 2, state = KeccakInw + 3;
        int Place(int index) => KeccakInw + 5 + index;
        Flushes flushes = new();
        flushes.StateStep(pc, fp);
        int[] operands = [.. oM, oTail, oB8, oCap, oOut, .. x, KeccakFlagCol];
        Form[] operandForms = new Form[operands.Length];
        for (int i = 0; i < operands.Length; i++) operandForms[i] = Form.Column(operands[i], 0);
        flushes.Bytecode(pc, KeccakCntBc, OpKeccak, operandForms);
        // A state write covers every output cell. Placing 20 bytes normally writes two cells,
        // with a third cell needed only at byte offset 14.
        Form Address(int cell) => cell switch
        {
            < 4 => Form.Product(fp, oM[cell], 0),
            < 8 => Form.Product(fp, oTail, (ulong)cell - 4),
            8 => Form.Product(fp, oB8, 0),
            _ => Form.Product(fp, oCap, (ulong)cell - 9),
        };
        (int Lo, int Hi)[] even = KeccakCellLanes(false), odd = KeccakCellLanes(true);
        Form Value(int from, int to, int at)
        {
            if (from >= to) return Form.Constant(E.Zero);
            int column = from % 8 == 0 && to == from + 8 && at == 0
                ? KeccakIn + from / 8
                : KeccakInw + KeccakGkr.ValueWord(from, to, at);
            return Form.Product(val, column, 0);
        }

        static int Lane(int start, int lane) => lane < 0 ? -1 : start + lane;
        Form Input(int e, int o)
        {
            int from = Math.Max(42, 8 * e);
            int to = Math.Min(82, 8 * e + 8);
            return LayoutLimb(Lane(KeccakIn, e), Lane(KeccakIn, o), inOdd, fill) + Value(from, to, from % 8);
        }

        for (int cell = 0; cell < KeccakCells; cell++)
        {
            Form lo = Input(even[cell].Lo, odd[cell].Lo);
            Form hi = Input(even[cell].Hi, odd[cell].Hi);
            flushes.Memory(Address(cell), KeccakCnt + cell, [lo, hi, Form.Constant(E.Zero)]);
        }

        for (int k = 0; k < KeccakSlotCells; k++)
        {
            int start = 42 + (k / 2) * 20;
            int at = start + 16 * (k % 2);
            Form Limb(int from) => Value(from, Math.Min(from + 8, start + 20), 0);
            Form address = Form.Product(fp, x[k / 2], (ulong)(k % 2));
            flushes.Memory(address, KeccakCnt + KeccakCells + k, [Limb(at), Limb(at + 8), Form.Constant(E.Zero)]);
        }

        // A placed 20-byte value starts at an even byte offset and may span three cells.
        static int PlacedCells(int offset) => (offset + 20 + 15) / 16;
        Form Output(int e, int o, int k)
        {
            Form form = LayoutLimb(Lane(KeccakOut, e), Lane(KeccakOut, o), outOdd, -1);
            for (int i = 0; i < 8; i++)
            {
                int offset = 2 * i;
                if (k >= 2 * PlacedCells(offset)) continue;
                Form Term(int column) => Form.Product(Place(i), column, 0);
                form += Term(KeccakOut + k);
                int from = 8 * k, to = from + 8;
                if (to <= offset) form += Term(fillB);
                else if (from >= offset + 20) form += Term(fillA);
                else
                {
                    form += Term(KeccakOut + KeccakGkr.WindowWord(from - offset));
                    int below = offset - from;
                    int past = to - (offset + 20);
                    if (below > 0) form += Term(KeccakInw + KeccakGkr.PartLow + below / 2 - 1);
                    if (past > 0)
                    {
                        form += Term(KeccakPartACol);
                        form += Term(KeccakInw + KeccakGkr.PartLow + 3 + (8 - past) / 2 - 1);
                    }
                }
            }
            return form;
        }

        for (int cell = 0; cell < KeccakCells; cell++)
        {
            Form lo = Output(even[cell].Lo, odd[cell].Lo, 2 * cell);
            Form hi = Output(even[cell].Hi, odd[cell].Hi, 2 * cell + 1);
            Form address = Form.Product(fp, oOut, (ulong)cell);
            int count = KeccakCnt + KeccakReadCells + cell;
            Form[] values = [lo, hi, Form.Constant(E.Zero)];
            if (cell < 2) flushes.Memory(address, count, values);
            else flushes.MemoryIf(cell == 2 ? [state, Place(7)] : [state], address, count, values);
        }
        return flushes;
    }

    /// <summary>The local KECCAK column riding spare slot k: the committed columns before the value lanes, then the
    /// read counts after them.</summary>
    public static int SpareLocal(int k) => k < KeccakIn ? k : KeccakCnt + (k - KeccakIn);

    /// <summary>The slot of q_keccak the global column IS, if it is one: an input lane (slot = lane), or one of the
    /// KECCAK table's own columns riding a slot past the committed states; -1 otherwise.</summary>
    public static int QKeccakSlot(int column)
    {
        int local = column - GlobalColumnBases[OpKeccak];
        if (local < 0) return -1;
        for (int k = 0; k < QKeccakSpare; k++)
            if (SpareLocal(k) == local) return QKeccakSlots + k;
        return local >= KeccakIn && local < KeccakOut ? local - KeccakIn : -1;
    }

    private static string[] KeccakColumns()
    {
        List<string> columns = [.. KeccakHead];
        for (int lane = 0; lane < LeanVmHash.StateLanes; lane++) columns.Add($"in_{lane}");
        for (int lane = 0; lane < KeccakGkr.OutputWords; lane++) columns.Add($"out_{lane}");
        for (int i = 0; i < KeccakGkr.InputWords; i++) columns.Add($"inw_{i}");
        for (int cell = 0; cell < KeccakReadCells + KeccakCells; cell++) columns.Add($"cnt_{cell}");
        columns.Add("cnt_bc");
        return [.. columns];
    }

    private static readonly Func<E[], E[]> NoConstraints = static _ => [];

    /// <summary>The tables every layout shares, read only once built. Declared after every static field the build
    /// reads, so it is initialized after them.</summary>
    private static readonly Table[] _tables = BuildTables();

    private static Table[] BuildTables()
    {
        Table keccak = new(OpKeccak, KeccakColumns(), FlushesKeccak(), NoConstraints);
        // A padding row is zero, but for KECCAK's output lanes: a padding row permutes zeros.
        ulong[] output = new ulong[LeanVmHash.StateLanes];
        LeanVmHash.Permute(output);
        KeccakGkr.WriteOutputWords(output, keccak.Padding.AsSpan(KeccakOut, KeccakGkr.OutputWords));
        return
        [
            new Table(OpXor, ArithColumns, FlushesArith(OpXor, false), NoConstraints),
            new Table(OpMul, ArithColumns, FlushesArith(OpMul, true), NoConstraints),
            new Table(OpSet, SetColumns, FlushesSet(), NoConstraints),
            new Table(OpDeref, DerefColumns, FlushesDeref(), NoConstraints),
            new Table(OpJump, JumpColumns, FlushesJump(), JumpConstraints),
            keccak,
        ];
    }

    /// <summary>A table's height is the least power of two holding its rows, floored at its minimum.</summary>
    private static int[] LogHeights(ReadOnlySpan<ulong> tableRows)
    {
        int[] heights = new int[tableRows.Length];
        for (int i = 0; i < heights.Length; i++) heights[i] = Math.Max(Multilinear.Log2Ceil(tableRows[i]), TableLogFloors[i]);
        return heights;
    }

    private static (BusBlock[] Push, BusBlock[] Pull, BusBlock[] Count) TableBusBlocks(Table[] tables, int[] logHeights, ReadOnlySpan<ulong> tableRows)
    {
        List<BusBlock> push = [], pull = [], count = [];
        for (int t = 0; t < tables.Length; t++)
        {
            Table table = tables[t];
            foreach (Form[] coordinates in table.Flushes.Push) push.Add(new BusBlock(logHeights[t], tableRows[t], coordinates, table.Opcode));
            foreach (Form[] coordinates in table.Flushes.Pull) pull.Add(new BusBlock(logHeights[t], tableRows[t], coordinates, table.Opcode));
            for (int local = 0; local < table.Width; local++)
                if (table.Columns[local].StartsWith("cnt", StringComparison.Ordinal))
                    count.Add(new BusBlock(logHeights[t], tableRows[t], [Form.Column(local, 0)], table.Opcode));
        }
        return ([.. push], [.. pull], [.. count]);
    }

    /// <summary>Every column's log size, in global order: the framework's, q_keccak's, then each table's block.</summary>
    private static int[] ColumnKappas(Table[] tables, int logMemory, int logBytecode, int[] logHeights)
    {
        KeccakShape keccak = new(logHeights[OpKeccak], KeccakDepth);
        List<int> kappas = [logMemory, logMemory, logMemory, logMemory, logBytecode, keccak.LogSteps + keccak.SlotBits];
        foreach (Table table in tables)
            for (int i = 0; i < table.Width; i++) kappas.Add(logHeights[table.Opcode]);
        return [.. kappas];
    }

    /// <summary>The stack of columns of these log sizes: each stacked column's offset, and its log size, floored at
    /// the PCS minimum. A column q_keccak carries, and a KECCAK output lane, gets no block of its own.</summary>
    private static (Dictionary<int, ulong> Offsets, int StackLog, int StackLanes) Stack(int[] kappas)
    {
        int outputsStart = GlobalColumnBases[OpKeccak] + KeccakOut;
        List<int> blocks = [];
        for (int column = 0; column < kappas.Length; column++)
            if (QKeccakSlot(column) < 0 && !(column >= outputsStart && column < GlobalColumnBases[OpKeccak] + KeccakCnt)) blocks.Add(column);
        int[] blockKappas = new int[blocks.Count];
        for (int i = 0; i < blockKappas.Length; i++) blockKappas[i] = kappas[blocks[i]];
        (ulong[] offsets, int totalLog) = Multilinear.StackOffsets(blockKappas);
        Dictionary<int, ulong> byColumn = [];
        for (int i = 0; i < blocks.Count; i++) byColumn[blocks[i]] = offsets[i];
        int stackLog = Math.Max(MinStackedLog, totalLog);
        ulong placed = 0;
        foreach (int kappa in blockKappas) placed += 1UL << kappa;
        ulong laneLength = 1UL << (stackLog - Whir.InitialFoldingFactor);
        return (byColumn, stackLog, (int)((placed + laneLength - 1) / laneLength));
    }

    public static Layout Build(LeanVmBytecode bytecode, ulong logMemory, ReadOnlySpan<ulong> tableRows)
    {
        int logBytecode = Multilinear.Log2Strict((ulong)bytecode.Length);
        bool rowsInRange = true;
        foreach (ulong rows in tableRows) rowsInRange &= rows <= 1UL << MaxTableLog;
        LeanVmRejection.Require(
            logMemory >= MinLogMemory && logMemory <= MaxLogMemory && rowsInRange && logBytecode >= BusBits && logBytecode <= MaxLogBytecode + BusBits,
            LeanVmVerifierError.AnnouncedTableSizes);
        logBytecode -= BusBits;
        int[] logHeights = LogHeights(tableRows);
        Table[] tables = _tables;
        (BusBlock[] push, BusBlock[] pull, BusBlock[] count) = TableBusBlocks(tables, logHeights, tableRows);
        KeccakShape keccak = new(logHeights[OpKeccak], KeccakDepth);
        int[] kappas = ColumnKappas(tables, (int)logMemory, logBytecode, logHeights);
        (Dictionary<int, ulong> offsets, int stackLog, int stackLanes) = Stack(kappas);
        Placement?[] placements = new Placement?[kappas.Length];
        for (int column = 0; column < kappas.Length; column++)
        {
            int slot = QKeccakSlot(column);
            if (slot >= 0) placements[column] = new Placement(kappas[column], offsets[QKeccak] + ((ulong)slot << kappas[column]));
            else if (offsets.TryGetValue(column, out ulong offset)) placements[column] = new Placement(kappas[column], offset);
        }
        return new Layout
        {
            LogMemory = (int)logMemory,
            LogBytecode = logBytecode,
            Bytecode = bytecode,
            Tables = tables,
            Push = push,
            Pull = pull,
            Count = count,
            Placements = placements,
            StackLog = stackLog,
            StackLanes = stackLanes,
            TableLogHeights = logHeights,
            Keccak = keccak,
        };
    }
}
