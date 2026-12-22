// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using static Nethermind.PQ.Ethereum.LeanSig.PoseidonTables;

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>Random bytes for key generation; the default draws from <see cref="RandomNumberGenerator"/>.</summary>
internal sealed class LeanSigRandom(Action<Span<byte>> fill)
{
    /// <summary>
    /// A uniform field element: four bytes little-endian with the top bit cleared, drawn again while not below p.
    /// </summary>
    public uint Element()
    {
        Span<byte> bytes = stackalloc byte[4];
        while (true)
        {
            fill(bytes);
            uint v = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes) & 0x7FFFFFFF;
            if (v < LeanSigField.P) return v;
        }
    }

    public void Elements(Span<uint> output)
    {
        for (int i = 0; i < output.Length; i++) output[i] = Element();
    }

    public void Bytes(Span<byte> output) => fill(output);
}

/// <summary>Key generation, tree building, signing and verification (interface.py and merkle.py).</summary>
internal static class LeanSigScheme
{
    private const int Lanes = LeanSigHasher.Lanes;

    /// <summary>The library's thread-count rule: a positive value is that many threads, zero or less all processors.</summary>
    public static int Threads(int maxDegreeOfParallelism) => maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Environment.ProcessorCount;

    /// <summary>
    /// _expand_activation_time: the requested interval snapped outward to whole bottom trees, at least two of
    /// them, clamped into the lifetime; returns the bottom-tree range [start, end).
    /// </summary>
    public static (ulong Start, ulong End) ExpandActivationTime(int logLifetime, ulong activation, ulong count)
    {
        ulong w = 1UL << (logLifetime / 2), mask = ~(w - 1);
        ulong start = activation & mask;
        ulong end = (activation + count + w - 1) & mask;
        if (end - start < 2 * w) end = start + 2 * w;
        ulong lifetime = w * w;
        if (end > lifetime)
        {
            ulong duration = end - start;
            if (duration > lifetime) { start = 0; end = lifetime; }
            else { end = lifetime; start = (lifetime - duration) & mask; }
        }
        return (start / w, end / w);
    }

    public static (LeanSigPublicKey, LeanSigSecretKey) GenerateKey(LeanSigParameters c, ulong activation, ulong count, LeanSigRandom random, int threads)
    {
        if (activation > c.Lifetime || count > c.Lifetime - activation) throw new ArgumentOutOfRangeException(nameof(count), "The activation interval exceeds the lifetime.");
        uint[] parameter = new uint[c.ParameterLength];
        random.Elements(parameter);
        byte[] prfKey = new byte[LeanSigPrf.KeyLength];
        random.Bytes(prfKey);

        (ulong startTree, ulong endTree) = ExpandActivationTime(c.LogLifetime, activation, count);
        ulong w = (ulong)c.LeavesPerBottomTree;
        LeanSigHasher hasher = new(c, parameter);

        // The specification pads the one-node top layer of every bottom tree with a random node and then drops it;
        // draw those pads too so that the random stream is consumed in the same order.
        Span<uint> pad = stackalloc uint[8];
        int trees = (int)(endTree - startTree);
        uint[] roots = new uint[8 * trees];
        LeanSigSubTree? left = null, right = null;
        for (int i = 0; i < trees; i++)
        {
            LeanSigSubTree tree = BuildBottomTree(hasher, prfKey, startTree + (ulong)i, threads);
            random.Elements(pad);
            tree.Root.CopyTo(roots.AsSpan(8 * i));
            if (i == 0) left = tree;
            else if (i == 1) right = tree;
        }
        LeanSigSubTree top = BuildTree(hasher, (ulong)c.LogLifetime / 2, (ulong)c.LogLifetime, startTree, roots, random, threads);
        LeanSigSecretKey secretKey = new(c, prfKey, parameter, startTree * w, (endTree - startTree) * w, top, startTree, left!, right!);
        return (secretKey.PublicKey, secretKey);
    }

    /// <summary>
    /// HashSubTree.new: pads the lowest layer, hashes pairs level by level up to <paramref name="highest"/>,
    /// padding each layer (first in front, then at the back) with random nodes.
    /// </summary>
    public static LeanSigSubTree BuildTree(LeanSigHasher hasher, ulong lowest, ulong highest, ulong startIndex, uint[] nodes, LeanSigRandom? random, int threads)
    {
        int depth = hasher.Config.LogLifetime;
        List<LeanSigLayer> layers = [];
        LeanSigLayer layer = Padded(startIndex, nodes, random);
        layers.Add(layer);
        for (ulong level = lowest; level < highest; level++)
        {
            int parents = layer.Count / 2;
            uint[] parentNodes = new uint[8 * parents];
            ulong parentStart = layer.StartIndex / 2;
            HashLevel(hasher, (int)level + 1, parentStart, layer.Nodes, parentNodes, threads);
            layer = Padded(parentStart, parentNodes, random);
            layers.Add(layer);
        }
        return new LeanSigSubTree((ulong)depth, lowest, [.. layers]);
    }

    private static LeanSigLayer Padded(ulong startIndex, uint[] nodes, LeanSigRandom? random)
    {
        int count = nodes.Length / 8;
        ulong end = startIndex + (ulong)count - 1;
        bool front = (startIndex & 1) == 1, back = (end & 1) == 0;
        if (!front && !back) return new LeanSigLayer(startIndex, nodes);
        if (random is null) throw new InvalidOperationException("A layer needs padding.");
        uint[] padded = new uint[8 * (count + (front ? 1 : 0) + (back ? 1 : 0))];
        if (front) random.Elements(padded.AsSpan(0, 8));
        nodes.CopyTo(padded, front ? 8 : 0);
        if (back) random.Elements(padded.AsSpan(padded.Length - 8));
        return new LeanSigLayer(startIndex & ~1UL, padded);
    }

    /// <summary>Hashes the pairs of one layer into the next: sixteen nodes at a time, the rest one by one.</summary>
    private static void HashLevel(LeanSigHasher hasher, int level, ulong parentStart, uint[] children, uint[] parents, int threads)
    {
        int count = parents.Length / 8, groups = count / Lanes;
        if (threads > 1 && groups >= 2 * threads)
            Parallel.For(0, groups, new ParallelOptions { MaxDegreeOfParallelism = threads },
                g => hasher.NodesX16(level, parentStart + (ulong)(Lanes * g), children.AsSpan(16 * Lanes * g), parents.AsSpan(8 * Lanes * g)));
        else
            for (int g = 0; g < groups; g++)
                hasher.NodesX16(level, parentStart + (ulong)(Lanes * g), children.AsSpan(16 * Lanes * g), parents.AsSpan(8 * Lanes * g));
        Span<uint> left = stackalloc uint[8], right = stackalloc uint[8], parent = stackalloc uint[8];
        for (int k = groups * Lanes; k < count; k++)
        {
            for (int i = 0; i < 8; i++)
            {
                left[i] = ToInternal(children[16 * k + i]);
                right[i] = ToInternal(children[16 * k + 8 + i]);
            }
            hasher.Node(level, parentStart + (ulong)k, left, right, parent);
            for (int i = 0; i < 8; i++) parents[8 * k + i] = FromInternal(parent[i]);
        }
    }

    /// <summary>
    /// HashSubTree.from_prf_key: the leaves of one bottom tree from the PRF key, the layers up to the bottom-tree
    /// root, and the root layer holding only the root.
    /// </summary>
    public static LeanSigSubTree BuildBottomTree(LeanSigHasher hasher, byte[] prfKey, ulong index, int threads)
    {
        LeanSigParameters c = hasher.Config;
        int w = c.LeavesPerBottomTree, half = c.LogLifetime / 2;
        ulong start = index * (ulong)w;
        uint[] leaves = new uint[8 * w];
        ComputeLeaves(hasher, prfKey, start, w, leaves, threads);
        LeanSigSubTree tree = BuildTree(hasher, 0, (ulong)half - 1, start, leaves, null, threads);
        LeanSigLayer below = tree.Layers[^1];
        uint[] root = new uint[8];
        HashLevel(hasher, half, below.StartIndex / 2, below.Nodes, root, 1);
        return new LeanSigSubTree(tree.Depth, 0, [.. tree.Layers, new LeanSigLayer(index, root)]);
    }

    /// <summary>The leaves of <paramref name="count"/> epochs (a multiple of 16) from the first, canonical.</summary>
    public static void ComputeLeaves(LeanSigHasher hasher, byte[] prfKey, ulong first, int count, uint[] leaves, int threads)
    {
        int batches = count / Lanes;
        if (batches * Lanes != count) throw new ArgumentException("The count must be a multiple of 16.", nameof(count));
        if (threads > 1 && batches > 1)
            Parallel.For(0, batches, new ParallelOptions { MaxDegreeOfParallelism = threads },
                () => new LeafWork(hasher.Config),
                (b, _, work) => { work.Run(hasher, prfKey, first + (ulong)(Lanes * b), leaves.AsSpan(8 * Lanes * b)); return work; },
                work => work.Clear());
        else
        {
            LeafWork work = new(hasher.Config);
            for (int b = 0; b < batches; b++) work.Run(hasher, prfKey, first + (ulong)(Lanes * b), leaves.AsSpan(8 * Lanes * b));
            work.Clear();
        }
    }

    /// <summary>The buffers for sixteen leaves at a time.</summary>
    private sealed class LeafWork(LeanSigParameters c)
    {
        private readonly uint[] _ends = new uint[c.Dimension * 8 * Lanes];
        private readonly uint[] _starts = new uint[8 * Lanes];
        private readonly uint[] _digests = new uint[8 * Lanes];
        private readonly uint[] _leaves = new uint[8 * Lanes];
        private readonly uint[] _tweakLow = new uint[Lanes], _tweakHigh = new uint[Lanes], _tweakCanonical = new uint[Lanes];
        private readonly ulong[] _epochs = new ulong[Lanes];
        private readonly uint[] _epochs32 = new uint[8];
        private readonly int[] _chains = new int[8];

        [SkipLocalsInit]
        public void Run(LeanSigHasher hasher, byte[] prfKey, ulong first, Span<uint> leaves)
        {
            LeanSigParameters c = hasher.Config;
            for (int k = 0; k < Lanes; k++) _epochs[k] = first + (ulong)k;
            for (int chain = 0; chain < c.Dimension; chain++)
            {
                for (int half = 0; half < 2; half++)
                {
                    for (int k = 0; k < 8; k++) { _epochs32[k] = (uint)(first + (ulong)(8 * half + k)); _chains[k] = chain; }
                    LeanSigPrf.ChainStartsX8(prfKey, _epochs32, _chains, _starts.AsSpan(64 * half));
                }
                LeanSigVectors.MulConstant(_starts, ToInternalFactor);
                for (int k = 0; k < Lanes; k++)
                    for (int i = 0; i < 8; i++)
                        _digests[Lanes * i + k] = _starts[8 * k + i];
                for (int k = 0; k < Lanes; k++) LeanSigHasher.ChainStepTweak(_epochs[k], chain, 1, out _tweakCanonical[k], out _tweakLow[k], out _tweakHigh[k]);
                for (int step = 1; step < c.Base; step++)
                {
                    if (step > 1)
                        for (int k = 0; k < Lanes; k++) LeanSigHasher.NextChainStep(ref _tweakCanonical[k], ref _tweakLow[k], ref _tweakHigh[k]);
                    hasher.StepX16(_digests, _tweakLow, _tweakHigh);
                }
                _digests.CopyTo(_ends, 8 * Lanes * chain);
            }
            hasher.LeafX16(_epochs, _ends, _leaves);
            for (int k = 0; k < Lanes; k++)
                for (int i = 0; i < 8; i++)
                    leaves[8 * k + i] = FromInternal(_leaves[Lanes * i + k]);
        }

        public void Clear()
        {
            Array.Clear(_starts);
            Array.Clear(_digests);
            Array.Clear(_ends);
        }
    }

    /// <summary>
    /// Walks chains: job j starts at digests[8 j..] (internal form) at step startSteps[j] and takes steps[j]
    /// steps; the results replace the inputs. Sixteen lanes, refilled as chains finish, longest chains first.
    /// </summary>
    [SkipLocalsInit]
    public static void WalkChains(LeanSigHasher hasher, ulong epoch, ReadOnlySpan<byte> startSteps, ReadOnlySpan<byte> steps, Span<uint> digests)
    {
        int jobs = steps.Length, total = 0;
        for (int j = 0; j < jobs; j++) total += steps[j];
        if (total < 24)
        {
            for (int j = 0; j < jobs; j++) hasher.Chain(epoch, j, startSteps[j], steps[j], digests.Slice(8 * j, 8));
            return;
        }
        Span<int> order = stackalloc int[jobs];
        int pending = 0;
        for (int length = 255; length > 0; length--)
            for (int j = 0; j < jobs; j++)
                if (steps[j] == length) order[pending++] = j;
        Span<uint> lanes = stackalloc uint[8 * Lanes], tweakLow = stackalloc uint[Lanes], tweakHigh = stackalloc uint[Lanes], tweakCanonical = stackalloc uint[Lanes];
        Span<int> job = stackalloc int[Lanes], left = stackalloc int[Lanes];
        lanes.Clear();
        tweakLow.Clear();
        tweakHigh.Clear();
        job.Fill(-1);
        int taken = 0, active = 0;
        while (true)
        {
            for (int k = 0; k < Lanes && taken < pending; k++)
            {
                if (job[k] >= 0) continue;
                int j = order[taken++];
                job[k] = j;
                left[k] = steps[j];
                LeanSigHasher.ChainStepTweak(epoch, j, startSteps[j] + 1, out tweakCanonical[k], out tweakLow[k], out tweakHigh[k]);
                for (int i = 0; i < 8; i++) lanes[Lanes * i + k] = digests[8 * j + i];
                active++;
            }
            if (active == 0) break;
            hasher.StepX16(lanes, tweakLow, tweakHigh);
            for (int k = 0; k < Lanes; k++)
            {
                if (job[k] < 0) continue;
                LeanSigHasher.NextChainStep(ref tweakCanonical[k], ref tweakLow[k], ref tweakHigh[k]);
                if (--left[k] > 0) continue;
                for (int i = 0; i < 8; i++) digests[8 * job[k] + i] = lanes[Lanes * i + k];
                job[k] = -1;
                active--;
            }
        }
        lanes.Clear();
    }

    [SkipLocalsInit]
    public static LeanSigSignature Sign(LeanSigSecretKey sk, ulong epoch, ReadOnlySpan<byte> message)
    {
        sk.ThrowIfDisposed();
        LeanSigParameters c = sk.Parameters;
        if (message.Length != 32) throw new ArgumentException("The message must be 32 bytes.", nameof(message));
        (ulong activeStart, ulong activeEnd) = sk.ActivationInterval;
        if (epoch < activeStart || epoch >= activeEnd) throw new ArgumentOutOfRangeException(nameof(epoch), "The key is not active for this epoch.");
        LeanSigSecretKey.PreparedTrees prepared = sk.Prepared;
        (ulong preparedStart, ulong preparedEnd) = prepared.Interval(c);
        if (epoch < preparedStart || epoch >= preparedEnd)
            throw new InvalidOperationException($"Epoch {epoch} is outside the prepared interval [{preparedStart}, {preparedEnd}); call AdvancePreparation.");

        LeanSigHasher hasher = new(c, sk.Parameter);
        Span<uint> prefix = stackalloc uint[16];
        hasher.MessageHashPrefix(message, epoch, prefix);

        // Find the first attempt counter whose codeword lies on the target-sum layer, sixteen counters at a time.
        int m = c.MessageHashLength, rhoLength = c.RandomnessLength;
        Span<uint> rhos = stackalloc uint[rhoLength * Lanes], hashes = stackalloc uint[m * Lanes];
        Span<byte> digits = stackalloc byte[c.Dimension];
        int found = -1;
        for (int counter = 0; counter < c.MaxTries && found < 0; counter += Lanes)
        {
            LeanSigPrf.RandomnessX8(sk.PrfKey, (uint)epoch, message, (ulong)counter, rhoLength, rhos);
            LeanSigPrf.RandomnessX8(sk.PrfKey, (uint)epoch, message, (ulong)counter + 8, rhoLength, rhos[(8 * rhoLength)..]);
            hasher.MessageHashX16(prefix, rhos, hashes);
            for (int k = 0; k < Lanes && counter + k < c.MaxTries; k++)
                if (hasher.Decode(hashes.Slice(m * k, m), digits)) { found = k; break; }
        }
        if (found < 0) throw new InvalidOperationException($"No valid message encoding after {c.MaxTries} tries.");
        uint[] rho = rhos.Slice(rhoLength * found, rhoLength).ToArray();

        // Release each chain at the position its digit selects.
        int dimension = c.Dimension;
        uint[] chains = new uint[8 * dimension];
        Span<uint> starts = stackalloc uint[64];
        Span<uint> epochs = stackalloc uint[8];
        Span<int> chainIndices = stackalloc int[8];
        epochs.Fill((uint)epoch);
        for (int first = 0; first < dimension; first += 8)
        {
            for (int k = 0; k < 8; k++) chainIndices[k] = Math.Min(first + k, dimension - 1);
            LeanSigPrf.ChainStartsX8(sk.PrfKey, epochs, chainIndices, starts);
            for (int k = 0; k < 8 && first + k < dimension; k++)
                for (int i = 0; i < 8; i++)
                    chains[8 * (first + k) + i] = ToInternal(starts[8 * k + i]);
        }
        starts.Clear();
        Span<byte> zeros = stackalloc byte[dimension];
        zeros.Clear();
        WalkChains(hasher, epoch, zeros, digits, chains);
        for (int j = 0; j < chains.Length; j++) chains[j] = FromInternal(chains[j]);

        // The authentication path: the bottom tree that holds the epoch, then the top tree.
        int half = c.LogLifetime / 2;
        uint[] path = new uint[8 * c.LogLifetime];
        LeanSigSubTree bottom = epoch < preparedStart + (ulong)c.LeavesPerBottomTree ? prepared.Left : prepared.Right;
        if (!bottom.Path(epoch, path.AsSpan(0, 8 * half)) || !sk.TopTree.Path(epoch >> half, path.AsSpan(8 * half)))
            throw new InvalidOperationException("The secret key does not hold the path of this epoch.");
        return new LeanSigSignature(c, path, rho, chains);
    }

    [SkipLocalsInit]
    public static bool Verify(LeanSigPublicKey pk, ulong epoch, ReadOnlySpan<byte> message, LeanSigSignature signature)
    {
        LeanSigParameters c = pk.Parameters;
        if (!ReferenceEquals(signature.Parameters, c) || message.Length != 32) return false;
        if (epoch >= c.Lifetime) return false;
        if (signature.Hashes.Length != 8 * c.Dimension || signature.Path.Length != 8 * c.LogLifetime) return false;
        LeanSigHasher hasher = new(c, pk.Parameter);
        Span<uint> prefix = stackalloc uint[16];
        hasher.MessageHashPrefix(message, epoch, prefix);
        Span<byte> digits = stackalloc byte[c.Dimension];
        if (!hasher.Codeword(prefix, signature.Rho, digits)) return false;

        // Finish every chain from the released value to its end.
        int dimension = c.Dimension;
        Span<uint> ends = stackalloc uint[8 * dimension];
        for (int j = 0; j < ends.Length; j++) ends[j] = ToInternal(signature.Hashes[j]);
        Span<byte> remaining = stackalloc byte[dimension];
        for (int j = 0; j < dimension; j++) remaining[j] = (byte)(c.Base - 1 - digits[j]);
        WalkChains(hasher, epoch, digits, remaining, ends);

        // Rebuild the root from the leaf and the path.
        Span<uint> node = stackalloc uint[8], sibling = stackalloc uint[8];
        hasher.Leaf(epoch, ends, node);
        ulong position = epoch;
        for (int level = 0; level < c.LogLifetime; level++)
        {
            for (int i = 0; i < 8; i++) sibling[i] = ToInternal(signature.Path[8 * level + i]);
            bool isLeft = (position & 1) == 0;
            position >>= 1;
            if (isLeft) hasher.Node(level + 1, position, node, sibling, node);
            else hasher.Node(level + 1, position, sibling, node, node);
        }
        uint difference = 0;
        for (int i = 0; i < 8; i++) difference |= FromInternal(node[i]) ^ pk.Root[i];
        return difference == 0;
    }
}
