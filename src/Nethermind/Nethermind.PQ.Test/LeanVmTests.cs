using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nethermind.PQ.Ethereum.LeanVm;
using Nethermind.PQ.Ethereum.LeanXmss;

internal static class LeanVmTests
{
    private const int DeferredBytes = (23 + 1) * 24;
    private const int RateOffset = DeferredBytes + (1 + Layout.TableCount) * 24;

    internal static void Run()
    {
        Field();
        Bytecode();
        MerkleHashes();
        WhirParameters();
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
        // The two pruned leanXMSS keys from benchmarks/native/leanvm_bench.rs.
        string[] seeds =
        [
            "b600f04ef4d01a09c1aefa7184195c929b556824858dcff2325dcc225974a8da",
            "7175e926b7fb30e7fe838a3bffeabbfa46965b321afe47abd45749211790bf68"
        ];
        for (int b = 0; b < seeds.Length; b++)
        {
            using var key = LeanXmssPrivateKey.FromSeed(b, Convert.FromHexString(seeds[b]));
            Check.Equal(key.PublicKey, xmss.AsSpan(b * LeanVmAggregate.ClaimSize, LeanXmss.PublicKeySize),
                $"the standalone key at b = {b} is the aggregate claim prefix");
        }

        Check.True(LeanVmReference.Accepted(0, ""), "LPQ_OK accepts the proof");
        Check.True(!LeanVmReference.Accepted(1, "the aggregate does not prove the given claims"), "rejected claims");
        Check.True(!LeanVmReference.Accepted(1, "malformed aggregate: the bytes are not a leanVM aggregate proof"), "malformed proof");
        Check.Throws<InvalidOperationException>(() => LeanVmReference.Accepted(1, "cannot start a thread: unavailable"), "native resource failure");
        Check.Throws<InvalidOperationException>(() => LeanVmReference.Accepted(2, ""), "LPQ_PANIC fails the comparison");
        Check.Throws<InvalidOperationException>(() => LeanVmReference.Accepted(-1, ""), "unknown native status");

        Check.True(!LeanVmReference.SupportsCpu(Architecture.X64, false, false, true, false), "native x64 requires AVX2");
        Check.True(!LeanVmReference.SupportsCpu(Architecture.X64, true, true, false, false), "native x64 requires PCLMULQDQ");
        Check.True(LeanVmReference.SupportsCpu(Architecture.X64, true, true, true, false), "native x64 with both features");
        Check.True(LeanVmReference.SupportsCpu(Architecture.Arm64, false, false, false, false), "generic Linux Arm64");
        Check.True(!LeanVmReference.SupportsCpu(Architecture.Arm64, true, false, false, false), "Windows Arm64 requires PMULL");
        Check.True(LeanVmReference.SupportsCpu(Architecture.Arm64, true, false, false, true), "Windows Arm64 with PMULL");

        bool native = LeanVmReference.Available(TestOptions.RequireNative);
        if (native) Check.True(LeanVmReference.Verify(proof, xmss, sphincs), "native accepts the root");
        else Console.WriteLine("  skipped native comparisons (lean_pq_native unavailable)");
        LeanVmBytecode changed = ChangedProgram();
        ProgramBinding(changed, proof, xmss, sphincs, isLeaf: false);
        Rejections(proof, xmss, sphincs, native);
        // A leaf at each log inverse rate, each its own query schedule; the bindings prove at rate 2 only.
        for (int rate = 1; rate <= 4; rate++)
        {
            string name = rate == 2 ? "LeanVmLeaf" : $"LeanVmLeafRate{rate}";
            (byte[] leafXmss, byte[] leafSphincs) = LeanVmReference.ReadClaims(File.ReadAllBytes(Check.DataFile(name + ".claims")));
            byte[] leaf = File.ReadAllBytes(Check.DataFile(name + ".proof"));
            Check.Equal((ulong)rate, BinaryPrimitives.ReadUInt64LittleEndian(leaf.AsSpan(RateOffset)), $"{name} log inverse rate");
            Check.Equal(0, leafXmss.Length, $"{name} has no leanXMSS claims");
            Check.Equal(sphincs.AsSpan(), leafSphincs, $"{name} leanSPHINCS claims");
            Check.True(LeanVmAggregate.Verify(leaf, leafXmss, leafSphincs, out error), $"{name} verifies ({error})");
            if (native) Check.True(LeanVmReference.Verify(leaf, leafXmss, leafSphincs), $"native accepts {name}");
            ProgramBinding(changed, leaf, leafXmss, leafSphincs, isLeaf: true);
            Check.True(!LeanVmAggregate.Verify(leaf, leafXmss, leafSphincs[..^LeanVmAggregate.ClaimSize]), $"{name} is no proof of fewer claims");
        }
    }

    private static void MerkleHashes()
    {
        Random random = new(0);
        foreach (int width in new[] { 64, 384, 512 })
        foreach (int count in new[] { 7, 8, 9, 16, 17 })
        {
            byte[] inputs = new byte[count * width];
            random.NextBytes(inputs);
            Digest[] outputs = new Digest[count];
            LeanVmHash.HashEach(inputs, width, outputs);
            for (int i = 0; i < count; i++)
                Check.True(outputs[i] == LeanVmHash.Hash(inputs.AsSpan(i * width, width)), $"Merkle row {i} of {count}, width {width}");
        }
    }

    private static LeanVmBytecode ChangedProgram()
    {
        // Keep the transcript bound to the pinned IV. A different IV would reject the proof before
        // the verifier could compare the program's values at the bus point.
        ulong[] words = AggregationGuest.ReadWords();
        words[4 * (words.Length >> Layout.BusBits)] ^= 1; // First instruction's first operand.
        LeanVmBytecode changed = LeanVmBytecode.Create(words.Length, i => words[i]) ?? throw new InvalidOperationException("a program");
        Check.True(changed.FiatShamirIv != AggregationGuest.ExpectedIv, "the other program has a different IV");
        Check.Equal(AggregationGuest.Bytecode.FirstWord, changed.FirstWord, "the programs agree at the zero point");
        return changed;
    }

    private static void ProgramBinding(LeanVmBytecode changed, byte[] proof, byte[] xmss, byte[] sphincs, bool isLeaf)
    {
        E[] deferred = MemoryMarshal.Cast<byte, E>(proof.AsSpan(0, DeferredBytes)).ToArray();
        Check.Equal(isLeaf, !deferred.AsSpan(0, deferred.Length - 1).ContainsAnyExcept(E.Zero), "only leaves defer the zero point");

        // Both comparisons report BytecodeValue. On a leaf the deferred check still passes,
        // so only the bus opening can reject the changed program.
        Check.True(LeanVmAggregate.VerifyDeferred(changed, deferred) == (isLeaf ? LeanVmVerifierError.None : LeanVmVerifierError.BytecodeValue),
            $"changed program at the deferred point, leaf {isLeaf}");
        Check.True(LeanVmAggregate.VerifySorted(changed, proof, LeanVmAggregate.EncodeClaims(xmss, nameof(xmss)),
            LeanVmAggregate.EncodeClaims(sphincs, nameof(sphincs))) == LeanVmVerifierError.BytecodeValue, $"wrong program, leaf {isLeaf}");

        LeanVmBytecode guest = AggregationGuest.Bytecode;
        Check.True(LeanVmAggregate.VerifyDeferred(guest, deferred) == LeanVmVerifierError.None, $"valid deferred value, leaf {isLeaf}");
        deferred[^1] += E.One;
        Check.True(LeanVmAggregate.VerifyDeferred(guest, deferred) == LeanVmVerifierError.BytecodeValue, $"wrong deferred value, leaf {isLeaf}");
    }

    private static void WhirParameters()
    {
        Check.Equal(17, Whir.QueryGrindingBits, "query grinding bits");
        // WHIR_QUERIES in crates/verifier/src/whir.rs at 5693a0f8, one byte per count in declaration order.
        List<byte> counts = [];
        for (int rate = 1; rate <= 4; rate++)
        for (int log = 16; log <= 30; log++)
            foreach (int count in Whir.DeriveConfig(log, rate).QueryCounts)
                counts.Add(checked((byte)count));
        Check.Equal("7c0cd23a9dc6916ff5ecce1f8945862c0359e911a927576689ee92e827495c06",
            Convert.ToHexStringLower(SHA256.HashData(CollectionsMarshal.AsSpan(counts))), "all 60 WHIR query schedules");

        // Folding at one selects the second lane. The final polynomial X evaluates to one there.
        Whir.VerifyFinalQuery([E.Zero, E.One], [E.One], [E.Zero, E.One], [new K(1)]);
        LeanVmRejection error = Check.Throws<LeanVmRejection>(() =>
            Whir.VerifyFinalQuery([E.Zero, E.Zero], [E.One], [E.Zero, E.One], [new K(1)]));
        Check.True(error.Error == LeanVmVerifierError.WhirFinalQuery, "the folded query must match the final polynomial");
    }

    private static void Rejections(byte[] proof, byte[] xmss, byte[] sphincs, bool native)
    {
        const int size = LeanVmAggregate.ClaimSize;
        void Reject(ReadOnlySpan<byte> data, ReadOnlySpan<byte> x, ReadOnlySpan<byte> s)
        {
            Check.True(!LeanVmAggregate.Verify(data, x, s, out LeanVmVerifierError error) && error != LeanVmVerifierError.None, "reject a changed aggregate");
            if (native) Check.True(!LeanVmReference.Verify(data, x, s), "the Rust verifier also rejects it");
        }

        Check.Throws<ArgumentException>(() => LeanVmAggregate.Verify(proof, xmss[..^1], sphincs));
        Check.Throws<ArgumentException>(() => LeanVmAggregate.Verify(proof, xmss, sphincs[..64]));
        Reject(proof, sphincs, xmss);
        Reject(proof, xmss, []);
        Reject(proof, [], sphincs);
        foreach (byte[] claims in new[] { xmss, sphincs })
        {
            foreach (int i in new[] { 0, 19, 20, 39, 40, 79 })
            {
                claims[i] ^= 1;
                Reject(proof, xmss, sphincs);
                claims[i] ^= 1;
            }
        }

        static byte[] RootFirst(byte[] claims) => [.. claims.AsSpan(20, 20), .. claims.AsSpan(0, 20), .. claims.AsSpan(40)];
        Reject(proof, RootFirst(xmss), sphincs);
        Reject(proof, xmss, RootFirst(sphincs));

        byte[] xs = [.. xmss[size..], .. xmss];
        byte[] ss = [.. sphincs[size..], .. sphincs];
        Check.True(LeanVmAggregate.Verify(proof, xs, ss), "claims may be reordered and repeated");
        if (native) Check.True(LeanVmReference.Verify(proof, xs, ss), "native accepts repeated claims");

        foreach (int length in new[] { 0, 8, DeferredBytes - 1, DeferredBytes, DeferredBytes + 23, proof.Length / 2, proof.Length - 1 })
            Reject(proof.AsSpan(0, length), xmss, sphincs);
        Reject([.. proof, 0], xmss, sphincs);
        // Point, deferred value, each limb of an announcement, commitment, sumchecks, and the back of the Merkle stream.
        foreach (int i in new[] { 0, 23 * 24, DeferredBytes, DeferredBytes + 8, DeferredBytes + 16, DeferredBytes + 8 * 24, 1024, 8192, proof.Length / 2, proof.Length - 1 })
        {
            proof[i] ^= 1;
            Reject(proof, xmss, sphincs);
            proof[i] ^= 1;
        }

        // These offsets refer to the committed root fixture. Scalars start at the front and Merkle paths
        // are consumed from the back, leaving both cursors at the end of the last WHIR sumcheck.
        const int streamEnd = 54808;
        (int Offset, LeanVmVerifierError Error)[] checks =
        [
            (DeferredBytes + 8, LeanVmVerifierError.AnnouncedHighLimb),
            (DeferredBytes + 16, LeanVmVerifierError.AnnouncedHighLimb),
            (824, LeanVmVerifierError.GkrLayer),
            (14936, LeanVmVerifierError.BytecodeShare),
            (21080 - 24, LeanVmVerifierError.TableSumcheckTerminal),
            (21080, LeanVmVerifierError.KeccakProduct),
            (23552, LeanVmVerifierError.KeccakLayer), // First layer's third value.
            (51680, LeanVmVerifierError.KeccakOpening),
            (53560, LeanVmVerifierError.GrindingNonce),
            (streamEnd - 24, LeanVmVerifierError.WhirTerminal),
            (streamEnd, LeanVmVerifierError.MerkleRootMismatch),
            (proof.Length - 1, LeanVmVerifierError.MerkleRootMismatch),
        ];
        foreach ((int offset, LeanVmVerifierError expected) in checks)
        {
            proof[offset] ^= 1;
            Check.True(!LeanVmAggregate.Verify(proof, xmss, sphincs, out LeanVmVerifierError error) && error == expected,
                $"byte {offset} should fail with {expected}, got {error}");
            if (native) Check.True(!LeanVmReference.Verify(proof, xmss, sphincs), $"native rejects the change at byte {offset}");
            proof[offset] ^= 1;
        }
        byte[] extended = [.. proof.AsSpan(0, streamEnd), 0, .. proof.AsSpan(streamEnd)];
        Check.True(!LeanVmAggregate.Verify(extended, xmss, sphincs, out LeanVmVerifierError leftover)
            && leftover == LeanVmVerifierError.StreamNotConsumed, "unused byte where the two cursors meet");

        // A zero bus transcript satisfies every product relation, but its count root is zero.
        byte[] zeroBus = (byte[])proof.Clone();
        zeroBus.AsSpan(824).Clear();
        Check.True(!LeanVmAggregate.Verify(zeroBus, xmss, sphincs, out LeanVmVerifierError busError)
            && busError == LeanVmVerifierError.BusCountZero, $"zero count root, got {busError}");
        if (native) Check.True(!LeanVmReference.Verify(zeroBus, xmss, sphincs), "native rejects the zero count root");

        byte[] malformed = new byte[DeferredBytes + 8 * 24];
        BinaryPrimitives.WriteUInt64LittleEndian(malformed.AsSpan(DeferredBytes), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(malformed.AsSpan(RateOffset), 2);
        void Announcement(int offset, ulong value, LeanVmVerifierError expected)
        {
            Span<byte> word = malformed.AsSpan(offset, 8);
            ulong previous = BinaryPrimitives.ReadUInt64LittleEndian(word);
            BinaryPrimitives.WriteUInt64LittleEndian(word, value);
            Check.True(!LeanVmAggregate.Verify(malformed, xmss, sphincs, out LeanVmVerifierError error) && error == expected,
                $"announcement {value} at {offset} should fail with {expected}, got {error}");
            if (native) Check.True(!LeanVmReference.Verify(malformed, xmss, sphincs), "native rejects this announcement");
            BinaryPrimitives.WriteUInt64LittleEndian(word, previous);
        }
        // In-range announcements reach the stack bound or the end of this truncated proof.
        Announcement(RateOffset, 0, LeanVmVerifierError.PcsInverseRate);
        Announcement(RateOffset, 5, LeanVmVerifierError.PcsInverseRate);
        Announcement(DeferredBytes, 0, LeanVmVerifierError.AnnouncedTableSizes);
        Announcement(DeferredBytes, 1, LeanVmVerifierError.StreamExhausted);
        // A stack of 2^30 fits. The next size must fail before reading the commitment.
        ulong[] emptyTables = new ulong[Layout.TableCount];
        Check.Equal(30, Layout.Build(AggregationGuest.Bytecode, 27, emptyTables).StackLog);
        Announcement(DeferredBytes, 27, LeanVmVerifierError.StreamExhausted);
        Check.Equal(31, Layout.Build(AggregationGuest.Bytecode, 28, emptyTables).StackLog);
        Announcement(DeferredBytes, 28, LeanVmVerifierError.CommittedSize);
        Announcement(DeferredBytes, 30, LeanVmVerifierError.CommittedSize);
        Announcement(DeferredBytes, 31, LeanVmVerifierError.AnnouncedTableSizes);
        Announcement(DeferredBytes, ulong.MaxValue, LeanVmVerifierError.AnnouncedTableSizes);
        for (int offset = DeferredBytes + 24; offset < RateOffset; offset += 24)
        {
            Announcement(offset, 1UL << 30, LeanVmVerifierError.CommittedSize);
            Announcement(offset, (1UL << 30) + 1, LeanVmVerifierError.AnnouncedTableSizes);
            Announcement(offset, ulong.MaxValue, LeanVmVerifierError.AnnouncedTableSizes);
        }
    }

    private static void Field()
    {
        (ulong A, ulong B, ulong Product)[] kVectors =
        [
            (0x01090913877ed8ed, 0x66ab35ac2768468f, 0x50c4519dc383744a),
            (0xa7715ae18f12a3b5, 0x05743059f43fa4f5, 0xeb64cd9cd9cda6df),
            (0xbd3efb4705e79ddd, 0x3aff618604de4ae0, 0xc3d7a95fa9cb59bb),
        ];
        foreach ((ulong a, ulong b, ulong product) in kVectors) Check.Equal(product, (new K(a) * new K(b)).Value, "a K product");

        foreach ((ulong a0, ulong a1, ulong a2) in kVectors)
        {
            E a = new(a0, a1, a2);
            Check.Equal(a * a, a.Square(), "an E square");
            Check.Equal(E.One, a * a.Inverse(), "an E inverse");
            E sixtyFourSquarings = a;
            for (int i = 0; i < 64; i++) sixtyFourSquarings = sixtyFourSquarings.Square();
            Check.Equal(sixtyFourSquarings, a.Frobenius(), "the Frobenius is 64 squarings");
            Check.Equal(a.Square().Square() * a, a.Pow(5), "a power");
        }
        E y = new(0, 1);
        Check.Equal(y + E.One, y * y * y, "y^3 = y + 1");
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

        ulong[] keccak = new ulong[16];
        keccak[3] = 1UL << Layout.OpKeccak;
        foreach (ulong flags in new ulong[] { 8, 10, 12, 16, 32, 4096 })
        {
            keccak[14] = flags;
            Check.True(LeanVmBytecode.Create(16, i => keccak[i]) is not null, $"valid KECCAK flags {flags}");
        }
        foreach (ulong flags in new ulong[] { 0, 13, 18, 24, 8192, ulong.MaxValue })
        {
            keccak[14] = flags;
            Check.True(LeanVmBytecode.Create(16, i => keccak[i]) is null, $"invalid KECCAK flags {flags}");
        }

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
            for (int i = 0; i < point.Length; i++) point[i] = new E((ulong)random.NextInt64(), (ulong)random.NextInt64(), (ulong)random.NextInt64());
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
}
