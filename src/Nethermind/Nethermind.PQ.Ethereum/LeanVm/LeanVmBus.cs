namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>A claim on a committed column: its value at a point of the column's own variables.</summary>
internal sealed record ColumnClaim(int Column, E[] Point, E Value)
{
    /// <summary>The claim on the stack, or null for a column nothing commits.</summary>
    public StackClaim? OnStack(Layout layout)
    {
        if (layout.Placements[Column] is not { } placement) return null;
        E[] point = placement.StackPoint(Point, layout.StackLog);
        return new StackClaim(x => Multilinear.EqEval(point, x), Value);
    }
}

/// <summary>A claim on the committed stack: the weight it puts on the stack, and the value it claims for it.</summary>
internal sealed record StackClaim(Func<E[], E> Weight, E Value);

/// <summary>Bus balance and decomposition, then the table sumcheck (<c>bus.rs</c>; <c>formal/Statement/Verifier/Bus.lean</c>).</summary>
internal static class Bus
{
    /// <summary>The trees the bus GKR batches, in its order: push, pull, then the count tree.</summary>
    public const int Trees = 3;

    /// <summary>The grind before the fingerprint: unequal push and pull multisets pass the product check with
    /// probability at most <c>2^mu / |E|</c>.</summary>
    public static int GrindingBits(int mu) => Transcript.GrindingBits(UInt128.One << mu);

    /// <summary>
    /// The batched GKR over the <see cref="Trees"/> trees: the push and pull trees' one root, then the count root; then
    /// each layer from the root down. Returns the count root, the point zeta and the trees' leaf values there.
    /// </summary>
    private static (E CountRoot, E[] Point, E[] Values) VerifyGkrGrandProducts(int depth, Transcript transcript)
    {
        E shared = transcript.NextScalar();
        E count = transcript.NextScalar();
        E[] values = [shared, shared, count];
        E[] point = [];

        int layer = depth;
        while (layer > 0)
        {
            // Two levels a step. An odd depth starts with one.
            int step = layer % 2 == 1 ? 1 : 2;
            transcript.GrindCheck(Transcript.GrindingBits(Trees - 1));
            E combiner = transcript.Sample();
            E claim = Multilinear.PolyEval(values, combiner);
            E?[] equalities = new E?[point.Length];
            for (int i = 0; i < point.Length; i++) equalities[i] = point[i];
            (E[] x, E sumcheckClaim) = transcript.Sumcheck(claim, (1 << step) + 1, equalities);

            E[][] children = new E[Trees][];
            for (int tree = 0; tree < Trees; tree++) children[tree] = transcript.NextScalars(1 << step);
            E[] products = new E[Trees];
            for (int tree = 0; tree < Trees; tree++)
            {
                E product = E.One;
                foreach (E value in children[tree]) product *= value;
                products[tree] = product;
            }
            LeanVmRejection.Require(sumcheckClaim == Multilinear.PolyEval(products, combiner), LeanVmVerifierError.GkrLayer);

            // Each child's multilinear is degree `step` in y. The last layer's are zeta's first coordinates, which the
            // table sumcheck's zerocheck also reads, `step` more.
            bool last = layer == step;
            transcript.GrindCheck(Transcript.GrindingBits((UInt128)(step << (last ? 1 : 0))));
            E[] y = transcript.Samples(step);
            values = new E[Trees];
            for (int tree = 0; tree < Trees; tree++) values[tree] = Multilinear.Evaluate(children[tree], y);
            point = Multilinear.Concat(y, x);
            layer -= step;
        }
        return (count, point, values);
    }

    /// <summary>Where a side's blocks sit in the stacked leaf cube: the framework blocks no table owns, stacked first,
    /// then one per block a table owns.</summary>
    private sealed record BusLayout(int Depth, Placement[] Framework, Placement[] Tables);

    private static BusLayout MakeBusLayout(int[] frameworkLogRows, BusBlock[] blocks)
    {
        int[] sizes = new int[frameworkLogRows.Length + blocks.Length];
        frameworkLogRows.CopyTo(sizes, 0);
        for (int i = 0; i < blocks.Length; i++) sizes[frameworkLogRows.Length + i] = blocks[i].LogRows;
        (ulong[] offsets, int depth) = Multilinear.StackOffsets(sizes);
        Placement[] framework = new Placement[frameworkLogRows.Length];
        Placement[] tables = new Placement[blocks.Length];
        for (int i = 0; i < sizes.Length; i++)
        {
            Placement placement = new(sizes[i], offsets[i]);
            if (i < framework.Length) framework[i] = placement;
            else tables[i - framework.Length] = placement;
        }
        return new BusLayout(depth, framework, tables);
    }

    /// <summary>What the bus leaves: the column claims, where the bytecode sumcheck leaves the stacked bytecode, the
    /// GKR point zeta, each table's forms per tree, and what the tables owe each tree.</summary>
    public sealed record BusResult(List<ColumnClaim> Claims, E[] BytecodePoint, E[] Point, Form[][] Forms, E[] Totals);

    /// <summary>The bus, in stream order: the grind and the fingerprint, a weight per tuple slot; the batched GKR; the
    /// framework blocks' committed columns at zeta; the bytecode's share and its sumcheck.</summary>
    public static BusResult VerifyBalance(Layout layout, Transcript transcript)
    {
        int[] frameworkLogRows = [0, layout.LogMemory, layout.LogBytecode]; // state, memory, bytecode
        BusLayout pushLayout = MakeBusLayout(frameworkLogRows, layout.Push);
        BusLayout pullLayout = MakeBusLayout(frameworkLogRows, layout.Pull);
        BusLayout countLayout = MakeBusLayout([], layout.Count);
        LeanVmRejection.Require(pushLayout.Depth < 64, LeanVmVerifierError.AnnouncedTableSizes);

        transcript.GrindCheck(GrindingBits(pushLayout.Depth));
        E[] weights = transcript.Samples(1 << Layout.BusBits);
        E beta = transcript.Sample();
        (E countRoot, E[] point, E[] treeValues) = VerifyGkrGrandProducts(pushLayout.Depth, transcript);
        LeanVmRejection.Require(!countRoot.IsZero, LeanVmVerifierError.BusCountZero);

        // The framework blocks' committed columns, in the order the trees first name them: the memory image on push,
        // then each array's final count on pull.
        E[] memoryLow = point[..layout.LogMemory];
        E[] bytecodeLow = point[..layout.LogBytecode];
        E[] memory = transcript.NextScalars(2);
        E memoryFinal = transcript.NextScalar();
        E bytecodeFinal = transcript.NextScalar();
        List<ColumnClaim> claims =
        [
            new(Layout.Memory0, memoryLow, memory[Layout.Memory0]),
            new(Layout.Memory1, memoryLow, memory[Layout.Memory1]),
            new(Layout.MemoryFinalCounters, memoryLow, memoryFinal),
            new(Layout.BytecodeFinalCounters, bytecodeLow, bytecodeFinal),
        ];
        E memoryIndex = Multilinear.IndexMle(memoryLow);
        E bytecodeIndex = Multilinear.IndexMle(bytecodeLow);

        // The program's share of a bytecode leaf, then a sumcheck over the slots down to one evaluation of the stacked
        // bytecode, the claim an aggregate defers.
        E bytecodeShare = transcript.NextScalar();
        (E[] slotPoint, E slotClaim) = transcript.Sumcheck(bytecodeShare, 3, Layout.BusBits);
        E bytecodeValue = transcript.NextScalar();
        E[] bytecodePoint = Multilinear.Concat(bytecodeLow, slotPoint);
        LeanVmRejection.Require(slotClaim == Multilinear.Dot(Multilinear.EqKernel(slotPoint), weights) * bytecodeValue, LeanVmVerifierError.BytecodeShare);
        LeanVmRejection.Require(layout.Bytecode.Evaluate(bytecodePoint) == bytecodeValue, LeanVmVerifierError.BytecodeValue);

        // The three framework tuples, each its coordinates weighted by the slots' weights. Push seeds each array at
        // count one, pull finalizes it with the committed final count and ends at the last pc.
        E[] Framework(E pc, E memoryCount, E bytecodeCount) =>
        [
            Multilinear.Dot(weights.AsSpan(0, 3), [Layout.SepState, pc, Layout.GPow(0)]),
            Multilinear.Dot(weights.AsSpan(0, 5), [Layout.SepMem, memoryIndex, memoryCount, memory[0], memory[1]]),
            Multilinear.Dot(weights.AsSpan(0, 3), [Layout.SepBytecode, bytecodeIndex, bytecodeCount]) + bytecodeShare,
        ];

        E finalPc = Layout.GPow((1UL << layout.LogBytecode) - 1);
        (BusBlock[] Blocks, BusLayout SideLayout, E[] Fingerprints, E[] Weights, E Beta)[] sides =
        [
            (layout.Push, pushLayout, Framework(Layout.GPow(0), E.One, E.One), weights, beta),
            (layout.Pull, pullLayout, Framework(finalPc, memoryFinal, bytecodeFinal), weights, beta),
            // The count channel owns no framework block and weighs its count alone, at beta = 0.
            (layout.Count, countLayout, [], [E.One], E.Zero),
        ];

        E[] totals = new E[Trees];
        Form[][] forms = new Form[layout.Tables.Length][];
        for (int t = 0; t < forms.Length; t++)
        {
            forms[t] = new Form[Trees];
            for (int tree = 0; tree < Trees; tree++) forms[t][tree] = new Form();
        }
        for (int side = 0; side < Trees; side++)
        {
            (BusBlock[] blocks, BusLayout sideLayout, E[] fingerprints, E[] sideWeights, E sideBeta) = sides[side];
            E known = E.Zero;
            E selectorSum = E.Zero;
            for (int i = 0; i < sideLayout.Framework.Length; i++)
            {
                E selector = sideLayout.Framework[i].EqAbove(point);
                known += selector * (sideBeta + fingerprints[i]);
                selectorSum += selector;
            }
            // A table's blocks stay symbolic: they accumulate into the form its sumcheck settles over its own columns.
            // That form is summed over the padding rows too, whose leaves hold 1 instead: the difference is public.
            E paddingRows = E.Zero;
            for (int i = 0; i < sideLayout.Tables.Length; i++)
            {
                E selector = sideLayout.Tables[i].EqAbove(point);
                selectorSum += selector;
                BusBlock block = blocks[i];
                Form blockForm = Form.Constant(sideBeta);
                for (int slot = 0; slot < block.Coordinates.Length; slot++) blockForm.AddScaled(block.Coordinates[slot], sideWeights[slot]);
                forms[block.Owner][side].AddScaled(blockForm, selector);
                E[] padding = layout.Tables[block.Owner].Padding;
                E weight = Multilinear.PaddingWeight(point.AsSpan(0, block.LogRows), block.Rows);
                paddingRows += selector * weight * (blockForm.Evaluate(padding) + E.One);
            }
            // The leaves outside every block hold 1.
            totals[side] = treeValues[side] + known + selectorSum + E.One + paddingRows;
        }

        return new BusResult(claims, bytecodePoint, point, forms, totals);
    }

    /// <summary>
    /// One batched, back-loaded sumcheck over all six tables at the bus point, proving the target the trees' leaf claims
    /// derive and that the constraints vanish. Returns each table's point and its columns' evaluations there.
    /// </summary>
    public static (E[] Point, E[] Values)[] TableSumcheck(
        Table[] tables, int[] tableLogHeights, Form[][] busForms, ReadOnlySpan<E> constraintPowers, ReadOnlySpan<E> formPowers,
        E[] equalityPoint, E target, Transcript transcript)
    {
        int rounds = 0;
        foreach (int height in tableLogHeights) rounds = Math.Max(rounds, height);
        (E[] challenges, E claim) = transcript.Sumcheck(target, 4, rounds);
        Array.Reverse(challenges);
        E[] point = challenges;
        E[] weights = new E[tables.Length];
        Array.Fill(weights, E.One);
        for (int variable = 0; variable < point.Length; variable++)
        {
            E equality = E.One + equalityPoint[variable] + point[variable];
            for (int index = 0; index < tableLogHeights.Length; index++)
                weights[index] *= tableLogHeights[index] > variable ? equality : point[variable];
        }

        (E[] Point, E[] Values)[] rows = new (E[], E[])[tables.Length];
        for (int t = 0; t < tables.Length; t++) rows[t] = (point[..tableLogHeights[t]], transcript.NextScalars(tables[t].Width));

        E terminal = E.Zero;
        int cursor = 0;
        for (int t = 0; t < tables.Length; t++)
        {
            E[] evaluations = rows[t].Values;
            E[] constraints = tables[t].Constraints(evaluations);
            E summand = Multilinear.Dot(constraintPowers.Slice(cursor, constraints.Length), constraints);
            E[] formValues = new E[busForms[t].Length];
            for (int tree = 0; tree < formValues.Length; tree++) formValues[tree] = busForms[t][tree].Evaluate(evaluations);
            terminal += weights[t] * (summand + Multilinear.Dot(formPowers, formValues));
            cursor += constraints.Length;
        }
        LeanVmRejection.Require(terminal == claim, LeanVmVerifierError.TableSumcheckTerminal);
        return rows;
    }
}
