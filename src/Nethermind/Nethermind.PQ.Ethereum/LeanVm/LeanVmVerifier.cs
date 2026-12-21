namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>
/// The leanVM verifier: checks that a proof shows an execution of a bytecode on a 256-bit public input (<c>lib.rs</c>'s
/// <c>verify_execution</c>; <c>formal/Statement/Verifier/Lib.lean</c>).
/// </summary>
/// <remarks>
/// A port of the pinned leanVM's <c>crates/verifier</c>, kept close enough to read side by side. Its
/// <c>replay_unchecked</c>, which reads a proof without checking it for a prover, has no counterpart here.
/// </remarks>
internal static class LeanVmVerifier
{
    /// <summary>The stacked opening's batching is accounted for up to this many claims, the ring-switched one included.</summary>
    public const int MaxStackedClaims = 512;

    /// <summary>Discharges every claim on the committed stack in one opening: the same powers of one challenge batch
    /// the values into the target, and the weights into the basis WHIR evaluates at its terminal point.</summary>
    private static void VerifyStackedOpening(Transcript transcript, Digest root, int stackLog, int logInvRate, List<StackClaim> claims)
    {
        LeanVmRejection.Require(claims.Count <= MaxStackedClaims, LeanVmVerifierError.StackedClaims);
        E[] scales = E.Powers(transcript.Sample(), claims.Count);
        E target = E.Zero;
        for (int i = 0; i < claims.Count; i++) target += scales[i] * claims[i].Value;
        E EvaluateBasis(E[] point)
        {
            E sum = E.Zero;
            for (int i = 0; i < claims.Count; i++) sum += scales[i] * claims[i].Weight(point);
            return sum;
        }
        Whir.Verify(transcript, stackLog, logInvRate, target, root, EvaluateBasis);
    }

    /// <summary>An OOD sample, read right after its commitment: a grind, a point z of the committed variables, then the
    /// committed multilinear at z.</summary>
    public static StackClaim ReadOod(Transcript transcript, int variables, int bits)
    {
        transcript.GrindCheck(bits);
        E[] z = transcript.Samples(variables);
        E value = transcript.NextScalar();
        return new StackClaim(x => Multilinear.EqEval(z, x), value);
    }

    /// <summary>Verifies that <paramref name="proof"/> shows an execution of <paramref name="bytecode"/> on
    /// <paramref name="publicInput"/>; returns where the bus's bytecode sumcheck leaves the stacked bytecode.</summary>
    /// <exception cref="LeanVmRejection">The proof is rejected.</exception>
    public static E[] VerifyExecution(LeanVmBytecode bytecode, Digest publicInput, LeanVmProof proof) =>
        VerifyExecution(new Transcript(proof, bytecode.FiatShamirIv, publicInput), bytecode, publicInput);

    /// <summary><see cref="VerifyExecution(LeanVmBytecode, Digest, LeanVmProof)"/> on a transcript already started from
    /// the IV and the public input.</summary>
    /// <exception cref="LeanVmRejection">The proof is rejected.</exception>
    public static E[] VerifyExecution(Transcript transcript, LeanVmBytecode bytecode, Digest publicInput)
    {
        // 1] Memory log-size, table row counts, and log-inv-rate in WHIR.
        E[] announced = transcript.NextScalars(2 + Layout.TableCount);
        foreach (E value in announced) LeanVmRejection.Require(value.C1 == 0, LeanVmVerifierError.AnnouncedHighLimb);
        ulong logMemory = announced[0].C0;
        ulong[] tableRows = new ulong[Layout.TableCount];
        for (int i = 0; i < tableRows.Length; i++) tableRows[i] = announced[1 + i].C0;
        ulong logInverseRate = announced[1 + Layout.TableCount].C0;
        LeanVmRejection.Require(logInverseRate >= Whir.MinLogInvRate && logInverseRate <= Whir.MaxLogInvRate, LeanVmVerifierError.PcsInverseRate);
        Layout layout = Layout.Build(bytecode, logMemory, tableRows);
        LeanVmRejection.Require(layout.StackLog >= Layout.MinStackedLog && layout.StackLog <= Layout.MaxStackedLog, LeanVmVerifierError.CommittedSize);

        // 2] The WHIR commitment: one Merkle root, its OOD sample following, outside the PCS.
        E[] halves = transcript.NextScalars(2);
        Digest root = Digest.FromHalves(halves[0], halves[1]);
        StackClaim ood = ReadOod(transcript, layout.StackLog, Whir.OodGrindingBits);

        // 3] The bus: one batched GKR over the push, pull and count trees, then the leaf decomposition.
        Bus.BusResult bus = Bus.VerifyBalance(layout, transcript);

        // 4] One batched table sumcheck over all six tables at the bus point. Every table takes a disjoint range of xi
        // powers for its constraints, then one power per bus tree, shared by every table.
        int constraintCount = 0;
        foreach (Table table in layout.Tables) constraintCount += table.ConstraintCount;
        int powerCount = constraintCount + Bus.Trees;
        transcript.GrindCheck(Transcript.GrindingBits((UInt128)(powerCount - 1)));
        E xi = transcript.Sample();
        E[] xiPowers = E.Powers(xi, powerCount);
        ReadOnlySpan<E> constraintPowers = xiPowers.AsSpan(0, constraintCount);
        ReadOnlySpan<E> formPowers = xiPowers.AsSpan(constraintCount);
        E target = Multilinear.Dot(formPowers, bus.Totals);
        (E[] Point, E[] Values)[] evaluations = Bus.TableSumcheck(
            layout.Tables, layout.TableLogHeights, bus.Forms, constraintPowers, formPowers, bus.Point, target, transcript);
        List<ColumnClaim> claims = bus.Claims;
        for (int table = 0; table < Layout.TableCount; table++)
        {
            (E[] point, E[] values) = evaluations[table];
            for (int local = 0; local < values.Length; local++)
                claims.Add(new ColumnClaim(Layout.GlobalColumnBases[table] + local, point, values[local]));
        }

        // 5] Binding the public input: each memory limb's claim is that limb's public line at the challenge, which the
        // verifier evaluates itself.
        E publicChallenge = transcript.Sample();
        E first = publicInput.Low, second = publicInput.High;
        E[] publicPoint = new E[layout.Placements[Layout.Memory0]!.Value.Variables];
        publicPoint[0] = publicChallenge;
        (ulong Low, ulong High)[] publicPairs = [(first.C0, second.C0), (first.C1, second.C1)];
        int[] memoryColumns = [Layout.Memory0, Layout.Memory1];
        for (int i = 0; i < 2; i++)
        {
            E value = Multilinear.Evaluate([new K(publicPairs[i].Low), new K(publicPairs[i].High)], [publicChallenge]);
            claims.Add(new ColumnClaim(memoryColumns[i], (E[])publicPoint.Clone(), value));
        }

        // 6] KECCAK validity, by GKR over the rounds. The table's claims on its output lanes are the reduction's claim
        // on the permutation's output: they leave the batch, their columns having no placement.
        (E[] keccakPoint, E[] keccakValues) = evaluations[Layout.OpKeccak];
        ((E[] Point, E Value)? outputs, (E[] Point, E[] Slices) inputs) = KeccakGkr.Verify(
            transcript, layout.Keccak, keccakPoint, keccakValues.AsSpan(Layout.KeccakOut, LeanVmHash.StateLanes));
        if (outputs is { } output) claims.Add(new ColumnClaim(Layout.QKeccak, output.Point, output.Value));

        // 7] Ring switching. That claim is supported on q_keccak's region of the stack, so its weight carries the
        // placement's selector, and it leads the batch.
        (E ringTarget, Func<E[], E> ringWeight) = RingSwitch.Apply(inputs.Point, inputs.Slices, transcript);
        Placement qkeccak = layout.Placements[Layout.QKeccak]!.Value;
        List<StackClaim> stackClaims = [new StackClaim(x => qkeccak.EqAbove(x) * ringWeight(x[..qkeccak.Variables]), ringTarget)];
        foreach (ColumnClaim claim in claims)
            if (claim.OnStack(layout) is { } stackClaim) stackClaims.Add(stackClaim);
        stackClaims.Add(ood);
        VerifyStackedOpening(transcript, root, layout.StackLog, (int)logInverseRate, stackClaims);
        transcript.Finish();
        return bus.BytecodePoint;
    }
}
