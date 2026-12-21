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
    public void MemoryIf(int flag, Form address, int count, Form[] values)
    {
        Form counter = Form.Column(count, 0) + Form.Product(flag, count, 1) + Form.Product(flag, count, 0);
        Counted([Form.Constant(Layout.SepMem), address], counter, count, values);
    }

    /// <summary>The cell's limbs are the named columns, a missing high one zero.</summary>
    public void MemoryColumns(Form address, int count, params int[] columns) =>
        Memory(address, count, [columns.Length > 0 ? Form.Column(columns[0], 0) : Form.Constant(E.Zero), columns.Length > 1 ? Form.Column(columns[1], 0) : Form.Constant(E.Zero)]);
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
/// <c>formal/Statement/Verifier/Layout.lean</c>).
/// </summary>
internal sealed class Layout
{
    /// <summary>The bus communicates tuples of 2^BusBits field elements.</summary>
    public const int BusBits = 4;

    /// <summary>The proof system's version, leading the Fiat-Shamir IV's preimage.</summary>
    public static ReadOnlySpan<byte> Tag => "leanvm-v1"u8;

    public const int NumGlobalColumns = 5;
    public const int Memory0 = 0;
    public const int Memory1 = 1;
    public const int MemoryFinalCounters = 2;
    public const int BytecodeFinalCounters = 3;
    public const int QKeccak = 4;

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

    private static readonly string[] ArithColumns = ["pc", "fp", "o_a", "o_b", "o_c", "va_0", "va_1", "vb_0", "vb_1", "cnt_a", "cnt_b", "cnt_c", "cnt_bc"];
    private static readonly string[] SetColumns = ["pc", "fp", "o", "k_0", "k_1", "cnt", "cnt_bc"];
    private static readonly string[] DerefColumns = ["pc", "fp", "o1", "o2", "o3", "f_pc", "f_fp", "ptr", "v3_0", "v3_1", "cnt_ptr", "cnt_target", "cnt_local", "cnt_bc"];
    private static readonly string[] JumpColumns = ["pc", "fp", "o_c", "o_d", "o_f", "v_cond", "v_pc", "v_fp", "cnt_c", "cnt_d", "cnt_f", "cnt_bc", "w", "b"];
    // KECCAK's columns: these, then the input lanes, the output lanes, a read count for each cell read then each
    // written, and cnt_bc. The value lanes are not committed in the table: an input lane is one of q_keccak's slots,
    // and the output lanes' claims are the Keccak reduction's claim on the output.
    private static readonly string[] KeccakHead = ["pc", "fp", "o_m0", "o_m1", "o_m2", "o_m3", "o_tail", "o_b8", "o_cap", "o_out", "odd_in", "odd_out", "out_two", "out_all", "free"];
    private const int KeccakCells = 13;
    public static readonly int KeccakIn = KeccakHead.Length;
    public static readonly int KeccakOut = KeccakIn + LeanVmHash.StateLanes;
    public static readonly int KeccakCnt = KeccakOut + LeanVmHash.StateLanes;
    private static readonly int KeccakCntBc = KeccakCnt + 2 * KeccakCells;

    /// <summary>Slots of the run the committed states occupy, and the ones they leave over.</summary>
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
        int[] va = [Col(c, "va_0"), Col(c, "va_1")];
        int[] vb = [Col(c, "vb_0"), Col(c, "vb_1")];
        Flushes flushes = new();
        flushes.StateStep(pc, fp);
        flushes.Bytecode(pc, cntBc, opcode, [Form.Column(oA, 0), Form.Column(oB, 0), Form.Column(oC, 0), Form.Constant(E.Zero), Form.Constant(E.Zero)]);
        flushes.MemoryColumns(Form.Product(fp, oA, 0), cntA, va);
        flushes.MemoryColumns(Form.Product(fp, oB, 0), cntB, vb);
        Form[] result = multiply
            // Each product lane's terms g^e va_j vb_k: y^2 = x y + 1, and x = g.
            ? [Form.Product(va[0], vb[0], 0) + Form.Product(va[1], vb[1], 0),
               Form.Sum([Form.Product(va[0], vb[1], 0), Form.Product(va[1], vb[0], 0), Form.Product(va[1], vb[1], 1)])]
            : [Form.Column(va[0], 0) + Form.Column(vb[0], 0), Form.Column(va[1], 0) + Form.Column(vb[1], 0)];
        flushes.Memory(Form.Product(fp, oC, 0), cntC, result);
        return flushes;
    }

    private static Flushes FlushesSet()
    {
        string[] c = SetColumns;
        int pc = Col(c, "pc"), fp = Col(c, "fp"), o = Col(c, "o"), cnt = Col(c, "cnt"), cntBc = Col(c, "cnt_bc");
        int[] k = [Col(c, "k_0"), Col(c, "k_1")];
        Flushes flushes = new();
        flushes.StateStep(pc, fp);
        flushes.Bytecode(pc, cntBc, OpSet, [Form.Column(o, 0), Form.Column(k[0], 0), Form.Column(k[1], 0), Form.Constant(E.Zero), Form.Constant(E.Zero)]);
        flushes.MemoryColumns(Form.Product(fp, o, 0), cnt, k);
        return flushes;
    }

    private static Flushes FlushesDeref()
    {
        string[] c = DerefColumns;
        int pc = Col(c, "pc"), fp = Col(c, "fp"), o1 = Col(c, "o1"), o2 = Col(c, "o2"), o3 = Col(c, "o3");
        int fPc = Col(c, "f_pc"), fFp = Col(c, "f_fp"), ptr = Col(c, "ptr");
        int cntPtr = Col(c, "cnt_ptr"), cntTarget = Col(c, "cnt_target"), cntLocal = Col(c, "cnt_local"), cntBc = Col(c, "cnt_bc");
        int[] v3 = [Col(c, "v3_0"), Col(c, "v3_1")];
        Form[] Gated(int lane) => [Form.Column(lane, 0), Form.Product(fPc, lane, 0), Form.Product(fFp, lane, 0)];
        // v2 = (1 + f_pc + f_fp) v3 + f_pc (g^2 pc) + f_fp fp, lane-wise: only the low lane takes the K-valued sources.
        Form[] store = [Form.Sum([.. Gated(v3[0]), Form.Product(fPc, pc, 2), Form.Product(fFp, fp, 0)]), Form.Sum(Gated(v3[1]))];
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
        int pc = Col(c, "pc"), fp = Col(c, "fp"), free = Col(c, "free");
        int[] oM = [Col(c, "o_m0"), Col(c, "o_m1"), Col(c, "o_m2"), Col(c, "o_m3")];
        int oTail = Col(c, "o_tail"), oB8 = Col(c, "o_b8"), oCap = Col(c, "o_cap"), oOut = Col(c, "o_out");
        int inOdd = Col(c, "odd_in"), outOdd = Col(c, "odd_out"), outTwo = Col(c, "out_two"), outAll = Col(c, "out_all");
        Flushes flushes = new();
        flushes.StateStep(pc, fp);
        int[] operands = [.. oM, oTail, oB8, oCap, oOut, inOdd, outOdd, outTwo, outAll];
        Form[] operandForms = new Form[operands.Length];
        for (int i = 0; i < operands.Length; i++) operandForms[i] = Form.Column(operands[i], 0);
        flushes.Bytecode(pc, KeccakCntBc, OpKeccak, operandForms);
        // The thirteen cells read (four addressed ones, the tail run, b8, the cap run), then the thirteen written, each
        // holding its lanes in the layout its flag names: a read cell's free lane is the column free, a written one's
        // zero. Output cell 0 is always written, cell 1 when out_two is 1, and cells 2..13 when out_all is 1.
        Form Address(int cell) => cell switch
        {
            < 4 => Form.Product(fp, oM[cell], 0),
            < 8 => Form.Product(fp, oTail, (ulong)cell - 4),
            8 => Form.Product(fp, oB8, 0),
            _ => Form.Product(fp, oCap, (ulong)cell - 9),
        };
        (int Lo, int Hi)[] even = KeccakCellLanes(false), odd = KeccakCellLanes(true);
        foreach ((int side, int lanes, int flag, int missing) in new[] { (0, KeccakIn, inOdd, free), (1, KeccakOut, outOdd, -1) })
        {
            int Lane(int lane) => lane >= 0 ? lanes + lane : -1;
            for (int cell = 0; cell < KeccakCells; cell++)
            {
                Form[] values = [LayoutLimb(Lane(even[cell].Lo), Lane(odd[cell].Lo), flag, missing), LayoutLimb(Lane(even[cell].Hi), Lane(odd[cell].Hi), flag, missing)];
                int count = KeccakCnt + KeccakCells * side + cell;
                if (side == 0) flushes.Memory(Address(cell), count, values);
                else if (cell == 0) flushes.Memory(Form.Product(fp, oOut, 0), count, values);
                else flushes.MemoryIf(cell == 1 ? outTwo : outAll, Form.Product(fp, oOut, (ulong)cell), count, values);
            }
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
        for (int lane = 0; lane < LeanVmHash.StateLanes; lane++) columns.Add($"out_{lane}");
        for (int cell = 0; cell < 2 * KeccakCells; cell++) columns.Add($"cnt_{cell}");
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
        for (int lane = 0; lane < output.Length; lane++) keccak.Padding[KeccakOut + lane] = new E(output[lane], 0);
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
        List<int> kappas = [logMemory, logMemory, logMemory, logBytecode, keccak.LogSteps + keccak.SlotBits];
        foreach (Table table in tables)
            for (int i = 0; i < table.Width; i++) kappas.Add(logHeights[table.Opcode]);
        return [.. kappas];
    }

    /// <summary>The stack of columns of these log sizes: each stacked column's offset, and its log size, floored at
    /// the PCS minimum. A column q_keccak carries, and a KECCAK output lane, gets no block of its own.</summary>
    private static (Dictionary<int, ulong> Offsets, int StackLog) Stack(int[] kappas)
    {
        int outputsStart = GlobalColumnBases[OpKeccak] + KeccakOut;
        List<int> blocks = [];
        for (int column = 0; column < kappas.Length; column++)
            if (QKeccakSlot(column) < 0 && !(column >= outputsStart && column < outputsStart + LeanVmHash.StateLanes)) blocks.Add(column);
        int[] blockKappas = new int[blocks.Count];
        for (int i = 0; i < blockKappas.Length; i++) blockKappas[i] = kappas[blocks[i]];
        (ulong[] offsets, int totalLog) = Multilinear.StackOffsets(blockKappas);
        Dictionary<int, ulong> byColumn = [];
        for (int i = 0; i < blocks.Count; i++) byColumn[blocks[i]] = offsets[i];
        return (byColumn, Math.Max(MinStackedLog, totalLog));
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
        (Dictionary<int, ulong> offsets, int stackLog) = Stack(kappas);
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
            TableLogHeights = logHeights,
            Keccak = keccak,
        };
    }
}
