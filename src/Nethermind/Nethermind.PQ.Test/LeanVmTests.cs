using System.Buffers.Binary;
using Nethermind.PQ.Ethereum.LeanVm;

/// <summary>
/// The leanVM aggregate verifier: its field arithmetic against fixed vectors and against itself without vector
/// instructions, its embedded program against the pinned Fiat-Shamir IV, and every verdict against the native
/// verifier of the pinned leanVM (the Ethereum.LeanPq bindings), on valid proofs and on changed ones.
/// </summary>
internal static class LeanVmTests
{
    private const int PointBytes = 8 + 16 * 23;

    internal static void Run()
    {
        Field();
        Bytecode();
        LeanVmAggregate.Prepare();

        byte[] proof = File.ReadAllBytes(Check.DataFile("LeanVmRoot.proof"));
        byte[] encoded = File.ReadAllBytes(Check.DataFile("LeanVmRoot.claims"));
        (byte[] xmss, byte[] sphincs) = LeanVmReference.ReadClaims(encoded);
        foreach (int offset in new[] { 0, sizeof(ulong) + xmss.Length })
        {
            encoded[offset + 4] ^= 1;
            Check.Throws<OverflowException>(() => LeanVmReference.ReadClaims(encoded), "claim counts must fit without truncation");
            encoded[offset + 4] ^= 1;
        }
        Check.True(LeanVmAggregate.Verify(proof, xmss, sphincs, out LeanVmVerifierError error), $"the native root aggregate verifies ({error})");
        Check.True(xmss.Length == 2 * LeanVmAggregate.ClaimSize && sphincs.Length == 3 * LeanVmAggregate.ClaimSize, "the fixture's claims");
        // A leaf at each log inverse rate, each its own query schedule; the bindings prove at rate 2 only.
        (string Name, byte[] Proof, byte[] Xmss, byte[] Sphincs)[] leaves = [.. new[] { "LeanVmLeafRate1", "LeanVmLeaf", "LeanVmLeafRate3", "LeanVmLeafRate4" }.Select(name =>
        {
            (byte[] leafXmss, byte[] leafSphincs) = LeanVmReference.ReadClaims(File.ReadAllBytes(Check.DataFile(name + ".claims")));
            return (name, File.ReadAllBytes(Check.DataFile(name + ".proof")), leafXmss, leafSphincs);
        })];
        const int rateOffset = PointBytes + sizeof(uint) + (1 + Layout.TableCount) * 16;
        for (int i = 0; i < leaves.Length; i++)
        {
            (string name, byte[] leaf, byte[] leafXmss, byte[] leafSphincs) = leaves[i];
            Check.Equal((ulong)(i + 1), BinaryPrimitives.ReadUInt64LittleEndian(leaf.AsSpan(rateOffset)), $"{name} log inverse rate");
            Check.Equal(0, leafXmss.Length, $"{name} has no leanXMSS claims");
            Check.Equal(sphincs.AsSpan(), leafSphincs, $"{name} leanSPHINCS claims");
            Check.True(LeanVmAggregate.Verify(leaf, leafXmss, leafSphincs, out error), $"{name} verifies ({error})");
            Check.True(!LeanVmAggregate.Verify(leaf, leafXmss, leafSphincs[..^64]), $"{name} is no proof of fewer claims");
        }
        // The rate-1 fixture's first phase has 218 distinct 512-byte leaves. Another full image
        // would put a 111,616-byte temporary on the large object heap.
        ReadOnlySpan<byte> rateOne = leaves.Single(leaf => leaf.Name == "LeanVmLeafRate1").Proof.AsSpan(PointBytes);
        foreach (bool batched in new[] { false, true })
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            LeanVmProof decoded = LeanVmProof.FromBytes(rateOne, batched) ?? throw new InvalidOperationException("rate-1 proof");
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check.Equal(218, decoded.Phases[0].Paths.Length);
            Check.True(allocated < 256 * 1024, $"rate-1 decoding allocated {allocated} bytes with batched hashing {batched}");
        }
        LeanVmBytecode changedProgram = WrongProgram(proof, xmss, sphincs);
        Rejections(proof, xmss, sphincs, changedProgram);
        Garbage();

        if (!LeanVmReference.IsAvailable(out string reason))
        {
            Console.WriteLine($"  skipped the comparison with the native verifier: {reason}");
            return;
        }
        Differential("root fixture", proof, xmss, sphincs, TestOptions.Quick ? 2 : 6);
        foreach ((string name, byte[] leaf, byte[] leafXmss, byte[] leafSphincs) in leaves)
        {
            Check.True(LeanVmNative.Verify(leaf, leafXmss, leafSphincs), $"native accepts {name}");
            if (!TestOptions.Quick) Differential(name, leaf, leafXmss, leafSphincs, 2);
        }
        if (TestOptions.Quick)
        {
            Console.WriteLine("  skipped the fresh native aggregates (--quick)");
            return;
        }
        foreach ((string name, byte[] fresh, byte[] freshXmss, byte[] freshSphincs) in LeanVmNative.FreshAggregates())
        {
            Check.True(LeanVmAggregate.Verify(fresh, freshXmss, freshSphincs, out error), $"the fresh {name} aggregate verifies ({error})");
            Differential(name, fresh, freshXmss, freshSphincs, 2);
        }
    }

    /// <summary>The fields against the reference vectors of the Rust verifier's tests (<c>field.rs</c>), and the
    /// carry-less product without vector instructions against the default one.</summary>
    private static void Field()
    {
        (ulong A, ulong B, ulong Product)[] kVectors =
        [
            (0x01090913877ed8ed, 0x66ab35ac2768468f, 0x50c4519dc383744a),
            (0xa7715ae18f12a3b5, 0x05743059f43fa4f5, 0xeb64cd9cd9cda6df),
            (0xbd3efb4705e79ddd, 0x3aff618604de4ae0, 0xc3d7a95fa9cb59bb),
        ];
        foreach ((ulong a, ulong b, ulong product) in kVectors) Check.Equal(product, (new K(a) * new K(b)).Value, "a K product");

        // (a, b, a b, a^2, a^-1).
        ulong[][] eVectors =
        [
            [0x8a1d921ca352a3c3, 0xa10d04b240699a83, 0x936d4747ab0e6d1c, 0xe46ab5adb68f9c7d, 0xfbbffa3000b331c0, 0xbf494d14ce4eadf8, 0x3eb21e43df9bbb1c, 0x7836265481e5ee7d, 0x4dbcb8833d2c881c, 0x01d5fd8ef4de46b1],
            [0x4ced30628e0cd071, 0xc694494e11044370, 0x079184601cbc456d, 0xc2b90e2d4a7acb31, 0x1df92a5bbf394f60, 0x4f9871091371b5d2, 0x87f8c19a80de6b2b, 0xe1b7b5434dbf44ba, 0xe5886c008822ac39, 0x5014981d45105c3b],
            [0x1f7678795f345ff4, 0xd584a285e92195e8, 0xa4fab233b7895f8e, 0xe8c4546870efc3e0, 0x39944740fab79b32, 0x677a979829fc8fea, 0x33bf067a3def0161, 0x7dd98b6fdaf72b54, 0x126bd1f8da56668e, 0xf1e4a54eaa0dc2d0],
            [0xf8a7e4e12a61d563, 0x852495966643d5c8, 0x5b2495d1eb090346, 0x786d6f68d7273a2f, 0x6617b862c301fca8, 0x1edae1e051362791, 0xd03dc472c71a8299, 0xab7efb6717791597, 0x36a2e97ec7233d69, 0xb5f24753a7ede4d1],
        ];
        foreach (ulong[] v in eVectors)
        {
            E a = new(v[0], v[1]), b = new(v[2], v[3]);
            Check.Equal(new E(v[4], v[5]), a * b, "an E product");
            Check.Equal(new E(v[6], v[7]), a.Square(), "an E square");
            Check.Equal(new E(v[8], v[9]), a.Inverse(), "an E inverse");
            E sixtyFourSquarings = a;
            for (int i = 0; i < 64; i++) sixtyFourSquarings = sixtyFourSquarings.Square();
            Check.Equal(sixtyFourSquarings, a.Frobenius(), "the Frobenius is 64 squarings");
            Check.Equal(a.Square().Square() * a, a.Pow(5), "a power");
        }
        E y = new(0, 1);
        Check.Equal(new E(1, 2), y * y, "y^2 = x y + 1");
        Check.Equal(E.Zero, E.Zero.Inverse(), "zero inverts to zero");

        Random random = new(8288);
        ulong[] corners = [0, 1, ulong.MaxValue, 1UL << 63, 0xF000_0000_0000_0000, 0x1B];
        for (int i = 0; i < 4000; i++)
        {
            bool corner = i < corners.Length * corners.Length;
            ulong a = corner ? corners[i % corners.Length] : (ulong)random.NextInt64() ^ ((ulong)random.Next() << 63);
            ulong b = corner ? corners[i / corners.Length] : (ulong)random.NextInt64() ^ ((ulong)random.Next() << 62);
            Check.True(Gf2.ClmulPlain(a, b) == Gf2.Clmul(a, b), "the plain carry-less product equals the default one");
            Check.True(Gf2.ClmulPlain(a, b) == SchoolbookClmul(a, b), "the plain carry-less product equals schoolbook");
            if (a != 0) Check.Equal(new K(1), new K(a) * new K(a).Inverse(), "a K inverse");
        }
    }

    private static UInt128 SchoolbookClmul(ulong a, ulong b)
    {
        UInt128 product = 0;
        for (int i = 0; i < 64; i++)
            if (((a >> i) & 1) == 1) product ^= (UInt128)b << i;
        return product;
    }

    /// <summary>The embedded program against its pinned IV, the prepared evaluation against a plain fold, and the
    /// encoding check against bytecodes that encode no program.</summary>
    private static void Bytecode()
    {
        // Only MSBuild on Windows infers a culture from the ".bin" in the name, so only a Windows build can fail this.
        Check.True(Array.IndexOf(typeof(LeanVmAggregate).Assembly.GetManifestResourceNames(), AggregationGuest.ResourceName) >= 0,
            "the program is a resource of the main assembly, not of a satellite");
        LeanVmBytecode guest = AggregationGuest.Bytecode;
        Check.True(guest.FiatShamirIv == AggregationGuest.ExpectedIv && guest.Length == 1 << 23, "the embedded program has the pinned IV");

        // Programs of XORs with random operands: distinct words, a repeated one (the opcode), zero slots, and points on
        // both sides of the block split (bytecode.rs's evaluate_matches_the_fold).
        Random random = new(7);
        foreach (int variables in new[] { Layout.BusBits, Layout.BusBits + 3, 14, 16 })
        {
            int n = 1 << (variables - Layout.BusBits);
            ulong[] stacked = new ulong[1 << variables];
            Array.Fill(stacked, 1UL << Layout.OpXor, 3 * n, n);
            for (int i = 4 * n; i < 7 * n; i++) stacked[i] = (ulong)random.NextInt64();
            LeanVmBytecode bytecode = LeanVmBytecode.Create(stacked.Length, i => stacked[i]) ?? throw new InvalidOperationException("a program");
            E[] point = new E[variables];
            for (int i = 0; i < point.Length; i++) point[i] = new E((ulong)random.NextInt64(), (ulong)random.NextInt64());
            E[] values = new E[stacked.Length];
            for (int i = 0; i < values.Length; i++) values[i] = new K(stacked[i]);
            Check.Equal(Multilinear.Evaluate(values, point), bytecode.Evaluate(point), $"the bytecode of 2^{variables} values at a point");
            Check.Equal(new E(stacked[0], 0), bytecode.Evaluate(new E[variables]), "the bytecode at zero is its first value");

            stacked[2 * n] = 1;
            Check.True(LeanVmBytecode.Create(stacked.Length, i => stacked[i]) is null, "a nonzero slot 2 encodes no program");
            stacked[2 * n] = 0;
            stacked[4 * n - 1] = 1UL << 6;
            Check.True(LeanVmBytecode.Create(stacked.Length, i => stacked[i]) is null, "an unknown opcode encodes no program");
            stacked[4 * n - 1] = 1UL << Layout.OpXor;
            stacked[7 * n] = 1;
            Check.True(LeanVmBytecode.Create(stacked.Length, i => stacked[i]) is null, "an XOR with a fourth operand encodes no program");
        }
    }

    /// <summary>A program that differs from the aggregation program in one instruction has another IV, and the root
    /// aggregate is no proof of it.</summary>
    private static LeanVmBytecode WrongProgram(byte[] proof, byte[] xmss, byte[] sphincs)
    {
        byte[] compact = AggregationGuest.ReadCompact();
        // The first instruction's tag follows the instruction count's varint; its first operand follows the tag.
        int first = 0;
        while ((compact[first] & 0x80) != 0) first++;
        first += 2;
        byte[] changed = (byte[])compact.Clone();
        changed[first] ^= 1;
        LeanVmBytecode bytecode = LeanVmProgram.Decode(changed)?.ToBytecode() ?? throw new InvalidOperationException("a program");
        Check.True(bytecode.FiatShamirIv != AggregationGuest.ExpectedIv, "a changed program has another IV");
        byte[] sortedXmss = LeanVmAggregate.SortedClaims(xmss, nameof(xmss)), sortedSphincs = LeanVmAggregate.SortedClaims(sphincs, nameof(sphincs));
        Check.True(LeanVmAggregate.VerifySorted(bytecode, proof, sortedXmss, sortedSphincs) != LeanVmVerifierError.None, "the root aggregate is no proof of a changed program");
        Check.True(LeanVmProgram.Decode(changed.AsSpan(0, changed.Length - 1)) is null, "a truncated program does not decode");
        Check.True(LeanVmProgram.Decode([.. changed, 0]) is null, "an extended program does not decode");
        return bytecode;
    }

    /// <summary>
    /// The checks no single change of the fixture reaches first, each reached by a change made for it, with the exact
    /// error: removing any of them makes its case fail with another error or none.
    /// </summary>
    /// <remarks>
    /// A changed stream element moves every later challenge, so it fails at the next grind or Merkle opening unless a
    /// check reads it first. The cases change an element a check reads right away, change what a decoded proof holds,
    /// verify against a program with the same IV but other values, or replace the prover with a stub transcript.
    /// </remarks>
    private static void Rejections(byte[] proof, byte[] xmss, byte[] sphincs, LeanVmBytecode changedProgram)
    {
        LeanVmBytecode guest = AggregationGuest.Bytecode;
        E[] point = new E[23];
        for (int i = 0; i < point.Length; i++)
            point[i] = new E(BinaryPrimitives.ReadUInt64LittleEndian(proof.AsSpan(8 + 16 * i)), BinaryPrimitives.ReadUInt64LittleEndian(proof.AsSpan(16 + 16 * i)));
        Digest publicInput = LeanVmAggregate.StatementDigest(guest.FiatShamirIv, LeanVmAggregate.SortedClaims(xmss, nameof(xmss)),
            LeanVmAggregate.SortedClaims(sphincs, nameof(sphincs)), point, guest.Evaluate(point));
        LeanVmProof vm = LeanVmProof.FromBytes(proof.AsSpan(PointBytes)) ?? throw new InvalidOperationException("a proof");
        E[] stream = vm.Stream;
        MerklePhase[] openings = vm.Phases;
        Expect(LeanVmVerifierError.None, () => LeanVmVerifier.VerifyExecution(guest, publicInput, vm), "the fixture");
        // Hashing the trees' nodes eight at a time gives the same phases as one at a time.
        foreach (bool batched in new[] { false, true })
        {
            LeanVmProof decoded = LeanVmProof.FromBytes(proof.AsSpan(PointBytes), batched) ?? throw new InvalidOperationException("a proof");
            for (int phase = 0; phase < openings.Length; phase++)
                Check.True(decoded.Phases[phase].Root == openings[phase].Root && decoded.Phases[phase].Height == openings[phase].Height,
                    $"phase {phase} decodes alike with batched hashing {batched}");
        }

        void Execution(LeanVmVerifierError error, E[] changedStream, MerklePhase[] changedOpenings, string what) =>
            Expect(error, () => LeanVmVerifier.VerifyExecution(guest, publicInput, new LeanVmProof(changedStream, changedOpenings)), what);
        void Encoding(LeanVmVerifierError error, string section, int offset, string what)
        {
            (_, int start, int length) = Sections(proof).Find(s => s.Name == section);
            Check.True(offset < length, $"{section} has byte {offset}");
            byte[] changed = (byte[])proof.Clone();
            changed[start + offset] ^= 1;
            Check.True(LeanVmAggregate.Verify(changed, xmss, sphincs, out LeanVmVerifierError actual) == (error == LeanVmVerifierError.None) && actual == error,
                $"{what}: {actual}, expected {error}");
        }
        E[] Flipped(int index)
        {
            E[] changed = (E[])stream.Clone();
            changed[index] += E.One;
            return changed;
        }

        Execution(LeanVmVerifierError.StreamExhausted, stream[..^1], openings, "the stream's last element left out");
        Execution(LeanVmVerifierError.StreamNotConsumed, [.. stream, E.One], openings, "an element after the stream");
        Execution(LeanVmVerifierError.MerkleNotConsumed, stream, [.. openings, openings[^1]], "a phase after the openings");
        Execution(LeanVmVerifierError.MerkleOpeningMissing, stream, openings[..^1], "the last phase left out");
        MerklePhase first = openings[0];
        MerklePath[] shortLeaf = (MerklePath[])first.Paths.Clone();
        shortLeaf[0] = new MerklePath(shortLeaf[0].LeafIndex, shortLeaf[0].Leaf[..^1]);
        Execution(LeanVmVerifierError.MerkleOpeningShape, stream, [first with { Paths = shortLeaf }, .. openings[1..]], "a leaf a word short");
        Execution(LeanVmVerifierError.MerkleOpeningShape, stream, [first with { Height = first.Height - 1 }, .. openings[1..]], "a tree a level short");
        MerklePath[] swapped = (MerklePath[])first.Paths.Clone();
        int other = Array.FindIndex(swapped, path => path.LeafIndex != swapped[0].LeafIndex);
        (swapped[0], swapped[other]) = (swapped[other], swapped[0]);
        Execution(LeanVmVerifierError.MerkleOpeningPosition, stream, [first with { Paths = swapped }, .. openings[1..]], "two paths swapped");
        Execution(LeanVmVerifierError.MerkleRootMismatch, stream, [first with { Root = Digest.FromHalves(first.Root.Low + E.One, first.Root.High) }, .. openings[1..]],
            "the paths' root changed");
        Encoding(LeanVmVerifierError.MerkleRootMismatch, "phase 0 rows", 8 * 3 + 2, "a leaf word changed");
        Encoding(LeanVmVerifierError.MerkleRootMismatch, "phase 0 siblings", 32 * 2 + 5, "a sibling changed");
        // The first grind is the commitment's OOD sample's, after the announced sizes and the root's two halves.
        Execution(LeanVmVerifierError.GrindingNonce, Flipped(2 + Layout.TableCount + 2), openings, "the first grind's nonce changed");

        // The program's value at the bytecode point is the last element the bus reads: a program with the pinned IV but
        // other values fails right after it, and changing that element fails the slot sumcheck's last check.
        Transcript transcript = new(vm, guest.FiatShamirIv, publicInput);
        Expect(LeanVmVerifierError.BytecodeValue, () => LeanVmVerifier.VerifyExecution(transcript, changedProgram, publicInput), "a program with other values");
        Execution(LeanVmVerifierError.BytecodeShare, Flipped(transcript.StreamOffset - 1), openings, "the bytecode value changed");
        // The last of the three scalars for the first Keccak layer in the root fixture.
        Execution(LeanVmVerifierError.KeccakLayer, Flipped(909), openings, "the first Keccak layer's third value changed");
        // Found by changing each element of the fixture in turn: the KECCAK GKR's committed output word.
        Execution(LeanVmVerifierError.KeccakOutputOpening, Flipped(KeccakOutputWord), openings, "the committed Keccak output word changed");
        Execution(LeanVmVerifierError.WhirTerminal, Flipped(stream.Length - 1), openings, "the final sumcheck's last element changed");

        // A stub prover: every scalar one but for those given, every challenge zero, no grind, and zero leaves. Its bus
        // GKR holds with a zero count root; its WHIR folds disagree with the zero leaves at the first final query.
        Layout layout = Layout.Build(guest, stream[0].C0, [.. stream[1..(1 + Layout.TableCount)].Select(value => value.C0)]);
        Expect(LeanVmVerifierError.BusCountZero, () => Bus.VerifyBalance(layout, new StubTranscript([E.One, E.Zero])), "a zero bus count");
        Expect(LeanVmVerifierError.WhirFinalQuery,
            () => Whir.Verify(new StubTranscript([]), Layout.MinStackedLog, Whir.MinLogInvRate, E.Zero, default, _ => E.Zero), "a final query off the folded lane");
    }

    /// <summary>The fixture's stream element that only the KECCAK GKR's output opening reads before it checks it.</summary>
    private const int KeccakOutputWord = 2066;

    private static void Expect(LeanVmVerifierError expected, Action verify, string what)
    {
        LeanVmVerifierError actual = LeanVmVerifierError.None;
        try
        {
            verify();
        }
        catch (LeanVmRejection rejection)
        {
            actual = rejection.Error;
        }
        Check.True(actual == expected, $"{what}: {actual}, expected {expected}");
    }

    /// <summary>A transcript that answers for the prover: the given scalars and then ones, zero challenges, grinds that
    /// pass, and openings of zero leaves.</summary>
    private sealed class StubTranscript(E[] first) : Transcript(new LeanVmProof([], []), default, default)
    {
        private int _read;

        protected override E Next() => _read < first.Length ? first[_read++] : E.One;

        public override E Sample() => E.Zero;

        public override void GrindCheck(int bits)
        {
        }

        public override K[][] Merkle(Digest root, ulong blockLength, ulong[] queries, int leafWords)
        {
            K[][] leaves = new K[queries.Length][];
            for (int i = 0; i < leaves.Length; i++) leaves[i] = new K[leafWords];
            return leaves;
        }
    }

    /// <summary>Bytes that are no proof give false, never an exception.</summary>
    private static void Garbage()
    {
        Random random = new(42);
        for (int length = 0; length < 1200; length += 1 + length / 8)
        {
            byte[] bytes = new byte[length];
            random.NextBytes(bytes);
            if (length >= 8) BinaryPrimitives.WriteUInt64LittleEndian(bytes, length % 3 == 0 ? 23UL : (ulong)random.Next(64));
            Check.True(!LeanVmAggregate.Verify(bytes, [], []), $"{length} random bytes are no proof");
        }
        Check.Throws<ArgumentException>(() => LeanVmAggregate.Verify([], new byte[63], []), "a claim list of a partial claim");
    }

    /// <summary>
    /// The managed and the native verdict on a proof and on changed copies of it: a bit flipped in every section of the
    /// encoding (the deferred point, the stream's length and elements spread over the stream, and every field of every
    /// Merkle phase), truncations, extensions, and other claims.
    /// </summary>
    private static void Differential(string name, byte[] proof, byte[] xmss, byte[] sphincs, int perSection)
    {
        Check.True(LeanVmNative.Verify(proof, xmss, sphincs), $"native accepts the {name} aggregate");
        Random random = new(name.Length);
        int compared = 0, accepted = 0;

        void Compare(byte[] changedProof, byte[] changedXmss, byte[] changedSphincs, string what)
        {
            bool managed = LeanVmAggregate.Verify(changedProof, changedXmss, changedSphincs, out LeanVmVerifierError error);
            bool native = LeanVmNative.Verify(changedProof, changedXmss, changedSphincs);
            Check.True(managed == native, $"{name}: {what}: managed {managed} ({error}), native {native}");
            compared++;
            if (managed) accepted++;
        }

        foreach ((string section, int start, int length) in Sections(proof))
        {
            int[] picks = length <= perSection
                ? [.. Enumerable.Range(0, length)]
                : [0, length - 1, .. Enumerable.Range(0, perSection - 2).Select(_ => random.Next(length))];
            if (section == "stream elements")
            {
                // Each element takes part in another check: flip one byte of elements spread over the whole stream.
                int elements = length / 16, count = Math.Min(perSection * 16, elements);
                picks = [.. Enumerable.Range(0, count).Select(i => 16 * (int)((long)i * elements / count) + random.Next(16))];
            }
            foreach (int pick in picks)
            {
                byte[] changed = (byte[])proof.Clone();
                changed[start + pick] ^= (byte)(1 << random.Next(8));
                Compare(changed, xmss, sphincs, $"{section}, byte {pick} of {length}");
            }
        }

        foreach (int length in new[] { 0, 1, 7, 8, 9, 375, 376, 379, 380, proof.Length / 2, proof.Length - 32, proof.Length - 1 })
            Compare(proof[..length], xmss, sphincs, $"truncated to {length} bytes");
        Compare([.. proof, 0], xmss, sphincs, "a zero byte appended");
        Compare([.. proof, .. new byte[16]], xmss, sphincs, "sixteen zero bytes appended");
        byte[] noPoint = (byte[])proof.Clone();
        Array.Clear(noPoint, 8, 16 * 23);
        Compare(noPoint, xmss, sphincs, "the deferred point zeroed");
        byte[] otherPoint = (byte[])proof.Clone();
        otherPoint[8] ^= 1;
        Compare(otherPoint, xmss, sphincs, "the deferred point changed");

        static byte[] Without(byte[] claims, int index) => [.. claims.AsSpan(0, 64 * index), .. claims.AsSpan(64 * index + 64)];
        static byte[] Flip(byte[] claims, int index)
        {
            byte[] changed = (byte[])claims.Clone();
            changed[index] ^= 1;
            return changed;
        }
        // A leaf defers the all-zeros point already.
        int expectAccepted = proof.AsSpan(8, 16 * 23).ContainsAnyExcept((byte)0) ? 0 : 1;
        byte[] extra = Check.Bytes($"{name} extra claim", 64);
        if (xmss.Length > 0)
        {
            Compare(proof, Without(xmss, 0), sphincs, "a leanXMSS claim left out");
            Compare(proof, Flip(xmss, 0), sphincs, "a leanXMSS public key changed");
            Compare(proof, Flip(xmss, xmss.Length - 1), sphincs, "a leanXMSS message changed");
            Compare(proof, [.. xmss, .. xmss.AsSpan(0, 64)], sphincs, "a leanXMSS claim repeated");
            Compare(proof, [.. xmss.AsSpan(64), .. xmss.AsSpan(0, 64)], sphincs, "the leanXMSS claims reordered");
            Compare(proof, [], [.. sphincs, .. xmss], "the leanXMSS claims given as leanSPHINCS ones");
            expectAccepted += 2;
        }
        if (sphincs.Length > 0)
        {
            Compare(proof, xmss, Without(sphincs, sphincs.Length / 64 - 1), "a leanSPHINCS claim left out");
            Compare(proof, xmss, Flip(sphincs, 31), "a leanSPHINCS public key changed");
            Compare(proof, xmss, Flip(sphincs, 32), "a leanSPHINCS message changed");
            Compare(proof, xmss, [.. sphincs, .. sphincs.AsSpan(0, 64)], "a leanSPHINCS claim repeated");
            Compare(proof, xmss, [.. sphincs.AsSpan(64), .. sphincs.AsSpan(0, 64)], "the leanSPHINCS claims reordered");
            Compare(proof, sphincs, xmss, "the two lists swapped");
            expectAccepted += 2;
        }
        Compare(proof, xmss, [.. sphincs, .. extra], "a leanSPHINCS claim added");
        Compare(proof, [.. xmss, .. extra], sphincs, "a leanXMSS claim added");
        Compare(proof, [], [], "no claims");

        for (int i = 0; i < perSection * 8; i++)
        {
            byte[] changed = (byte[])proof.Clone();
            changed[random.Next(changed.Length)] ^= (byte)(1 + random.Next(255));
            Compare(changed, xmss, sphincs, $"random change {i}");
        }
        Check.True(accepted == expectAccepted, $"{name}: only repeated and reordered claims, and a leaf's own zero point, are accepted ({accepted} of {compared})");
        Console.WriteLine($"  {name}: {compared} verdicts equal to native");
    }

    /// <summary>The sections of an aggregate's encoding (<c>proof.rs</c> and <c>wire.rs</c>), as (name, start, length).</summary>
    private static List<(string Name, int Start, int Length)> Sections(byte[] proof)
    {
        List<(string, int, int)> sections = [("point count", 0, 8), ("deferred point", 8, 16 * 23)];
        int at = PointBytes;
        int U32()
        {
            int value = (int)BinaryPrimitives.ReadUInt32LittleEndian(proof.AsSpan(at));
            at += 4;
            return value;
        }
        sections.Add(("stream length", at, 4));
        int stream = U32();
        sections.Add(("stream elements", at, 16 * stream));
        at += 16 * stream;
        sections.Add(("phase count", at, 4));
        int phases = U32();
        for (int phase = 0; phase < phases; phase++)
        {
            sections.Add(($"phase {phase} query count", at, 4));
            int queries = U32();
            sections.Add(($"phase {phase} positions", at, 4 * queries));
            List<int> positions = [];
            for (int q = 0; q < queries; q++) positions.Add(U32());
            sections.Add(($"phase {phase} sizes", at, 12));
            int height = U32();
            _ = U32();
            int rowWords = U32();
            int[] distinct = [.. positions.Distinct().Order()];
            sections.Add(($"phase {phase} rows", at, 8 * rowWords * distinct.Length));
            at += 8 * rowWords * distinct.Length;
            int siblings = 0;
            HashSet<int> nodes = [.. distinct];
            for (int level = 0; level < height; level++)
            {
                foreach (int node in nodes)
                    if (!nodes.Contains(node ^ 1)) siblings++;
                nodes = [.. nodes.Select(node => node >> 1)];
            }
            sections.Add(($"phase {phase} siblings", at, 32 * siblings));
            at += 32 * siblings;
        }
        Check.True(at == proof.Length, "the sections cover the encoding");
        return sections;
    }
}

/// <summary>The native verifier and prover of the pinned leanVM, through its .NET bindings (Ethereum.LeanPq 0.19.2).</summary>
internal static class LeanVmNative
{
    internal static bool Verify(byte[] proof, byte[] xmss, byte[] sphincs)
    {
        try
        {
            using Ethereum.PostQuantum.Aggregate _ = Ethereum.PostQuantum.Aggregate.FromBytes(proof, LeanVmReference.Claims(xmss), LeanVmReference.Claims(sphincs));
            return true;
        }
        catch (Ethereum.PostQuantum.LeanPqException e) when (e.Message is MalformedAggregate or AggregateRejected)
        {
            return false;
        }
    }

    // The two checked errors of Aggregate::from_bytes (bindings/rust/src/error.rs at the pin); any other failure, a
    // panic or a null handle, is no verdict and fails the test.
    private const string MalformedAggregate = "malformed aggregate: the bytes are not a leanVM aggregate proof";
    private const string AggregateRejected = "the aggregate does not prove the given claims";

    private static byte[] Records(IReadOnlyList<Ethereum.PostQuantum.SignatureClaim> claims)
    {
        byte[] records = new byte[64 * claims.Count];
        for (int i = 0; i < claims.Count; i++)
        {
            claims[i].PublicKey.CopyTo(records.AsSpan(64 * i));
            claims[i].Message.CopyTo(records.AsSpan(64 * i + 32));
        }
        return records;
    }

    /// <summary>Aggregates the native prover makes now from fixed seeds: leaves of leanSPHINCS claims alone (the
    /// shape of EIP-8288), a leaf of both schemes, and a node over two leaves.</summary>
    internal static IEnumerable<(string Name, byte[] Proof, byte[] Xmss, byte[] Sphincs)> FreshAggregates()
    {
        Ethereum.PostQuantum.LeanPq.Setup(0);
        Ethereum.PostQuantum.SignedMessage Sphincs(int i)
        {
            using Ethereum.PostQuantum.SphincsSecretKey key = Ethereum.PostQuantum.SphincsSecretKey.FromSeed(Check.Bytes($"leanVM sphincs seed {i}", 32));
            byte[] message = Check.Bytes($"leanVM sphincs message {i}", 32);
            return new(key.GetPublicKey(), message, key.Sign(message));
        }
        Ethereum.PostQuantum.SignedMessage Xmss(int i)
        {
            using Ethereum.PostQuantum.XmssSecretKey key = Ethereum.PostQuantum.XmssSecretKey.FromSeed(Check.Bytes($"leanVM xmss seed {i}", 32));
            byte[] message = Check.Bytes($"leanVM xmss message {i}", 32);
            return new(key.GetPublicKey(), message, key.Sign(message, (uint)i));
        }
        (string, byte[], byte[], byte[]) Result(string name, Ethereum.PostQuantum.Aggregate aggregate) =>
            (name, aggregate.ToBytes(), Records(aggregate.GetXmssClaims()), Records(aggregate.GetSphincsClaims()));

        using Ethereum.PostQuantum.Aggregate one = Ethereum.PostQuantum.LeanPq.Aggregate([], [], [Sphincs(0)]);
        yield return Result("one leanSPHINCS claim", one);
        using Ethereum.PostQuantum.Aggregate sixteen = Ethereum.PostQuantum.LeanPq.Aggregate([], [], [.. Enumerable.Range(1, 16).Select(Sphincs)]);
        yield return Result("sixteen leanSPHINCS claims", sixteen);
        using Ethereum.PostQuantum.Aggregate mixed = Ethereum.PostQuantum.LeanPq.Aggregate([], [Xmss(0), Xmss(1)], [Sphincs(17)]);
        yield return Result("leanXMSS and leanSPHINCS", mixed);
        using Ethereum.PostQuantum.Aggregate node = Ethereum.PostQuantum.LeanPq.Aggregate([one, mixed], [], [Sphincs(18)]);
        yield return Result("node over two leaves", node);
    }
}
