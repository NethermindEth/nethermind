// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Numerics;
using Org.BouncyCastle.Crypto.Digests;

namespace Nethermind.PQ.Test;

/// <summary>A configuration of the reference implementation (XmssConfig).</summary>
internal sealed record LeanSigReferenceConfig(int LogLifetime, int Dimension, int Base, int Z, int Q, int TargetSum, int MaxTries,
    int ParameterLength, int TweakLength, int MessageLength, int RandLength, int HashLength, int Capacity)
{
    internal static readonly LeanSigReferenceConfig Prod = new(32, 46, 8, 8, 127, 200, 100_000, 5, 2, 9, 7, 8, 9);
    internal static readonly LeanSigReferenceConfig Test = new(8, 4, 8, 8, 127, 6, 100_000, 5, 2, 9, 7, 8, 9);
    internal ulong Lifetime => 1UL << LogLifetime;
    internal int LeavesPerBottomTree => 1 << (LogLifetime / 2);
    internal int MhHashLength => (Dimension + Z - 1) / Z;
}

/// <summary>A random stream for the reference: SHAKE256 of a label, squeezed incrementally.</summary>
internal sealed class LeanSigReferenceRandom
{
    private readonly ShakeDigest _shake = new(256);

    internal LeanSigReferenceRandom(string label)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(label);
        _shake.BlockUpdate(bytes, 0, bytes.Length);
    }

    internal void Fill(Span<byte> output)
    {
        byte[] buffer = new byte[output.Length];
        _shake.Output(buffer, 0, buffer.Length);
        buffer.CopyTo(output);
    }

    /// <summary>The sampler that the library documents: 4 bytes little-endian, top bit cleared, redrawn until below p.</summary>
    internal ulong Element()
    {
        byte[] b = new byte[4];
        while (true)
        {
            Fill(b);
            ulong v = (b[0] | ((ulong)b[1] << 8) | ((ulong)b[2] << 16) | ((ulong)b[3] << 24)) & 0x7FFFFFFF;
            if (v < LeanSigReference.P) return v;
        }
    }

    internal List<ulong> Elements(int n) => Enumerable.Range(0, n).Select(_ => Element()).ToList();
}

internal static partial class LeanSigReference
{
    // ---- field.py ----

    internal static List<ulong> IntToBaseP(BigInteger value, int limbs)
    {
        List<ulong> result = [];
        for (int i = 0; i < limbs; i++)
        {
            result.Add((ulong)(value % P));
            value /= P;
        }
        if (value != 0) throw new ArgumentException("value does not fit");
        return result;
    }

    // ---- xmss/poseidon.py ----

    internal static List<ulong> Compress(List<ulong> input, int width, int outputLength)
    {
        if (input.Count < outputLength) throw new ArgumentException("Input vector is too short for requested output length.");
        ulong[] padded = new ulong[width];
        for (int i = 0; i < input.Count; i++) padded[i] = input[i];
        ulong[] permuted = Permute(padded);
        return Enumerable.Range(0, outputLength).Select(i => (permuted[i] + padded[i]) % P).ToList();
    }

    internal static List<ulong> SafeDomainSeparator(int[] lengths, int capacityLength)
    {
        BigInteger packed = 0;
        foreach (int length in lengths) packed = (packed << 32) | length;
        return Compress(IntToBaseP(packed, 24), 24, capacityLength);
    }

    internal static List<ulong> Sponge(List<ulong> input, List<ulong> capacity, int outputLength, int width)
    {
        int rate = width - capacity.Count;
        int padding = (rate - input.Count % rate) % rate;
        List<ulong> padded = [.. input, .. Enumerable.Repeat(0UL, padding)];
        ulong[] state = new ulong[width];
        for (int i = 0; i < capacity.Count; i++) state[i] = capacity[i];
        for (int offset = 0; offset < padded.Count; offset += rate)
        {
            for (int i = 0; i < rate; i++) state[capacity.Count + i] = padded[offset + i];
            state = Permute(state);
        }
        List<ulong> output = [];
        while (output.Count < outputLength)
        {
            for (int i = 0; i < rate; i++) output.Add(state[capacity.Count + i]);
            state = Permute(state);
        }
        return output.Take(outputLength).ToList();
    }

    internal static BigInteger TreeTweak(int level, ulong index) => ((BigInteger)level << 40) | ((BigInteger)index << 8) | 0x01;

    internal static BigInteger ChainTweak(ulong epoch, int chainIndex, int step) =>
        ((BigInteger)epoch << 24) | ((BigInteger)chainIndex << 16) | ((BigInteger)step << 8) | 0x00;

    internal static List<ulong> TweakHash(LeanSigReferenceConfig config, List<ulong> parameter, BigInteger packedTweak, List<List<ulong>> digests)
    {
        List<ulong> tweak = IntToBaseP(packedTweak, config.TweakLength);
        if (digests.Count == 1)
            return Compress([.. digests[0], .. parameter, .. tweak], 16, config.HashLength);
        if (digests.Count == 2)
            return Compress([.. parameter, .. tweak, .. digests[0], .. digests[1]], 24, config.HashLength);
        List<ulong> flattened = digests.SelectMany(d => d).ToList();
        List<ulong> capacity = SafeDomainSeparator([config.ParameterLength, config.TweakLength, config.Dimension, config.HashLength], config.Capacity);
        return Sponge([.. parameter, .. tweak, .. flattened], capacity, config.HashLength, 24);
    }

    internal static List<ulong> HashChain(LeanSigReferenceConfig config, List<ulong> parameter, ulong epoch, int chainIndex, int startStep, int steps, List<ulong> start)
    {
        List<ulong> current = start;
        for (int i = 0; i < steps; i++)
            current = TweakHash(config, parameter, ChainTweak(epoch, chainIndex, startStep + i + 1), [current]);
        return current;
    }

    // ---- prf.py ----

    private static readonly byte[] PrfDomainSeparator = [0xae, 0xae, 0x22, 0xff, 0x00, 0x01, 0xfa, 0xff, 0x21, 0xaf, 0x12, 0x00, 0x01, 0x11, 0xff, 0x00];

    private static byte[] BigEndian(ulong value, int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++) bytes[length - 1 - i] = (byte)(value >> (8 * i));
        return bytes;
    }

    private static List<ulong> Shake128Elements(byte[] input, int count)
    {
        ShakeDigest shake = new(128);
        shake.BlockUpdate(input, 0, input.Length);
        byte[] output = new byte[16 * count];
        shake.OutputFinal(output, 0, output.Length);
        List<ulong> result = [];
        for (int i = 0; i < count; i++)
        {
            byte[] chunk = output.Skip(16 * i).Take(16).Reverse().Concat(new byte[] { 0 }).ToArray(); // big-endian, unsigned
            result.Add((ulong)(new BigInteger(chunk) % P));
        }
        return result;
    }

    internal static List<ulong> DeriveChainStart(LeanSigReferenceConfig config, byte[] key, ulong epoch, ulong chainIndex) =>
        Shake128Elements([.. PrfDomainSeparator, 0x00, .. key, .. BigEndian(epoch, 4), .. BigEndian(chainIndex, 8)], config.HashLength);

    internal static List<ulong> DeriveRandomness(LeanSigReferenceConfig config, byte[] key, ulong epoch, byte[] message, ulong counter) =>
        Shake128Elements([.. PrfDomainSeparator, 0x01, .. key, .. BigEndian(epoch, 4), .. message, .. BigEndian(counter, 8)], config.RandLength);

    // ---- encoding.py ----

    internal static List<ulong> EncodeMessage(LeanSigReferenceConfig config, byte[] message) =>
        IntToBaseP(new BigInteger(message.Concat(new byte[] { 0 }).ToArray()), config.MessageLength);

    internal static List<ulong> EncodeEpoch(LeanSigReferenceConfig config, ulong epoch) =>
        IntToBaseP(((BigInteger)epoch << 8) | 0x02, config.TweakLength);

    internal static List<int>? AbortingDecode(LeanSigReferenceConfig config, List<ulong> elements)
    {
        ulong threshold = (ulong)config.Q * (ulong)BigInteger.Pow(config.Base, config.Z);
        List<int> digits = [];
        foreach (ulong element in elements)
        {
            if (element >= threshold) return null;
            ulong quotient = element / (ulong)config.Q;
            for (int z = 0; z < config.Z; z++)
            {
                digits.Add((int)(quotient % (ulong)config.Base));
                quotient /= (ulong)config.Base;
            }
        }
        return digits.Take(config.Dimension).ToList();
    }

    internal static List<int>? TargetSumEncode(LeanSigReferenceConfig config, List<ulong> parameter, ulong epoch, List<ulong> rho, byte[] message)
    {
        List<ulong> input = [.. EncodeMessage(config, message), .. parameter, .. EncodeEpoch(config, epoch), .. rho];
        List<int>? codeword = AbortingDecode(config, Compress(input, 24, config.MhHashLength));
        return codeword is not null && codeword.Sum() == config.TargetSum ? codeword : null;
    }

    // ---- merkle.py ----

    internal sealed class Layer(ulong startIndex, List<List<ulong>> nodes)
    {
        internal ulong StartIndex = startIndex;
        internal List<List<ulong>> Nodes = nodes;
    }

    internal sealed class SubTree(ulong depth, ulong lowestLayer, List<Layer> layers)
    {
        internal ulong Depth = depth;
        internal ulong LowestLayer = lowestLayer;
        internal List<Layer> Layers = layers;
        internal List<ulong> Root() => Layers[^1].Nodes[0];
    }

    internal static Layer Padded(LeanSigReferenceConfig config, List<List<ulong>> nodes, ulong startIndex, LeanSigReferenceRandom random)
    {
        List<List<ulong>> withPadding = [];
        ulong endIndex = startIndex + (ulong)nodes.Count - 1;
        if (startIndex % 2 == 1) withPadding.Add(random.Elements(config.HashLength));
        ulong actualStart = startIndex - startIndex % 2;
        withPadding.AddRange(nodes);
        if (endIndex % 2 == 0) withPadding.Add(random.Elements(config.HashLength));
        return new Layer(actualStart, withPadding);
    }

    internal static SubTree NewTree(LeanSigReferenceConfig config, ulong lowestLayer, ulong depth, ulong startIndex, List<ulong> parameter,
        List<List<ulong>> lowestLayerNodes, LeanSigReferenceRandom random, ulong? highestLayer = null)
    {
        ulong highest = highestLayer ?? depth;
        List<Layer> layers = [];
        Layer current = Padded(config, lowestLayerNodes, startIndex, random);
        layers.Add(current);
        for (ulong level = lowestLayer; level < highest; level++)
        {
            ulong parentStart = current.StartIndex / 2;
            List<List<ulong>> parents = [];
            for (int pair = 0; pair < current.Nodes.Count / 2; pair++)
                parents.Add(TweakHash(config, parameter, TreeTweak((int)level + 1, parentStart + (ulong)pair), [current.Nodes[2 * pair], current.Nodes[2 * pair + 1]]));
            current = Padded(config, parents, parentStart, random);
            layers.Add(current);
        }
        return new SubTree(depth, lowestLayer, layers);
    }

    internal static SubTree NewBottomTree(LeanSigReferenceConfig config, int depth, ulong bottomTreeIndex, List<ulong> parameter, List<List<ulong>> leaves, LeanSigReferenceRandom random)
    {
        int leavesPerTree = 1 << (depth / 2);
        if (leaves.Count != leavesPerTree) throw new ArgumentException("leaf count");
        SubTree subtree = NewTree(config, 0, (ulong)depth, bottomTreeIndex * (ulong)leavesPerTree, parameter, leaves, random, (ulong)(depth / 2));
        Layer top = subtree.Layers[^1];
        Layer rootLayer = new(bottomTreeIndex, [top.Nodes[(int)(bottomTreeIndex - top.StartIndex)]]);
        return new SubTree((ulong)depth, 0, [.. subtree.Layers.Take(subtree.Layers.Count - 1), rootLayer]);
    }

    internal static List<ulong> Leaf(LeanSigReferenceConfig config, byte[] prfKey, List<ulong> parameter, ulong epoch)
    {
        List<List<ulong>> chainEnds = [];
        for (int chain = 0; chain < config.Dimension; chain++)
            chainEnds.Add(HashChain(config, parameter, epoch, chain, 0, config.Base - 1, DeriveChainStart(config, prfKey, epoch, (ulong)chain)));
        return TweakHash(config, parameter, TreeTweak(0, epoch), chainEnds);
    }

    internal static SubTree FromPrfKey(LeanSigReferenceConfig config, byte[] prfKey, ulong bottomTreeIndex, List<ulong> parameter, LeanSigReferenceRandom random, int threads)
    {
        int w = config.LeavesPerBottomTree;
        ulong startEpoch = bottomTreeIndex * (ulong)w;
        List<ulong>[] leaves = new List<ulong>[w];
        Parallel.For(0, w, new ParallelOptions { MaxDegreeOfParallelism = threads }, i => leaves[i] = Leaf(config, prfKey, parameter, startEpoch + (ulong)i));
        return NewBottomTree(config, config.LogLifetime, bottomTreeIndex, parameter, [.. leaves], random);
    }

    internal static List<List<ulong>> Path(SubTree tree, ulong position)
    {
        Layer leafLayer = tree.Layers[0];
        if (!(leafLayer.StartIndex <= position && position < leafLayer.StartIndex + (ulong)leafLayer.Nodes.Count)) throw new ArgumentException("Position out of bounds.");
        List<List<ulong>> siblings = [];
        ulong current = position;
        foreach (Layer layer in tree.Layers.Take(tree.Layers.Count - 1))
        {
            long siblingIndex = (long)(current ^ 1) - (long)layer.StartIndex;
            if (siblingIndex < 0 || siblingIndex >= layer.Nodes.Count) throw new ArgumentException("Sibling out of bounds.");
            siblings.Add(layer.Nodes[(int)siblingIndex]);
            current /= 2;
        }
        return siblings;
    }

    internal static List<List<ulong>> CombinedPath(SubTree top, SubTree bottom, ulong position)
    {
        int depth = (int)top.Depth;
        ulong leavesPerTree = 1UL << (depth / 2);
        if (bottom.Layers[0].StartIndex != position / leavesPerTree * leavesPerTree) throw new ArgumentException("Wrong bottom tree.");
        return [.. Path(bottom, position), .. Path(top, position / leavesPerTree)];
    }

    internal static bool VerifyPath(LeanSigReferenceConfig config, List<ulong> parameter, List<ulong> root, ulong position, List<List<ulong>> leafParts, List<List<ulong>> siblings)
    {
        if (siblings.Count != config.LogLifetime) return false;
        if (position >= config.Lifetime) return false;
        List<ulong> current = TweakHash(config, parameter, TreeTweak(0, position), leafParts);
        ulong currentPosition = position;
        for (int level = 0; level < siblings.Count; level++)
        {
            (List<ulong> left, List<ulong> right) = currentPosition % 2 == 0 ? (current, siblings[level]) : (siblings[level], current);
            currentPosition /= 2;
            current = TweakHash(config, parameter, TreeTweak(level + 1, currentPosition), [left, right]);
        }
        return current.SequenceEqual(root);
    }

    // ---- interface.py ----

    internal sealed class SecretKey
    {
        internal required byte[] PrfKey;
        internal required List<ulong> Parameter;
        internal required ulong ActivationSlot;
        internal required ulong NumActiveSlots;
        internal required SubTree TopTree;
        internal required ulong LeftBottomTreeIndex;
        internal required SubTree LeftBottomTree;
        internal required SubTree RightBottomTree;
    }

    internal sealed record PublicKey(List<ulong> Root, List<ulong> Parameter);

    internal sealed record Signature(List<List<ulong>> Path, List<ulong> Rho, List<List<ulong>> Hashes);

    internal static (ulong, ulong) ExpandActivationTime(int logLifetime, ulong desiredActivation, ulong desiredCount)
    {
        ulong leaves = 1UL << (logLifetime / 2), mask = ~(leaves - 1);
        ulong desiredEnd = desiredActivation + desiredCount;
        ulong start = desiredActivation & mask, end = (desiredEnd + leaves - 1) & mask;
        if (end - start < 2 * leaves) end = start + 2 * leaves;
        ulong lifetime = leaves * leaves;
        if (end > lifetime)
        {
            ulong duration = end - start;
            if (duration > lifetime) { start = 0; end = lifetime; }
            else { end = lifetime; start = (lifetime - duration) & mask; }
        }
        return (start / leaves, end / leaves);
    }

    internal static (PublicKey, SecretKey) KeyGen(LeanSigReferenceConfig config, ulong activationSlot, ulong numActiveSlots, LeanSigReferenceRandom random, int threads = 1)
    {
        if (activationSlot + numActiveSlots > config.Lifetime) throw new ArgumentException("Activation range exceeds the key's lifetime.");
        List<ulong> parameter = random.Elements(config.ParameterLength);
        byte[] prfKey = new byte[32];
        random.Fill(prfKey);
        (ulong start, ulong end) = ExpandActivationTime(config.LogLifetime, activationSlot, numActiveSlots);
        SubTree left = FromPrfKey(config, prfKey, start, parameter, random, threads);
        SubTree right = FromPrfKey(config, prfKey, start + 1, parameter, random, threads);
        List<List<ulong>> roots = [left.Root(), right.Root()];
        for (ulong index = start + 2; index < end; index++) roots.Add(FromPrfKey(config, prfKey, index, parameter, random, threads).Root());
        SubTree top = NewTree(config, (ulong)config.LogLifetime / 2, (ulong)config.LogLifetime, start, parameter, roots, random);
        ulong w = (ulong)config.LeavesPerBottomTree;
        return (new PublicKey(top.Root(), parameter), new SecretKey
        {
            PrfKey = prfKey,
            Parameter = parameter,
            ActivationSlot = start * w,
            NumActiveSlots = (end - start) * w,
            TopTree = top,
            LeftBottomTreeIndex = start,
            LeftBottomTree = left,
            RightBottomTree = right,
        });
    }

    internal static Signature Sign(LeanSigReferenceConfig config, SecretKey sk, ulong slot, byte[] message)
    {
        if (!(sk.ActivationSlot <= slot && slot < sk.ActivationSlot + sk.NumActiveSlots)) throw new ArgumentException("Key is not active for the specified slot.");
        ulong preparedStart = sk.LeftBottomTreeIndex * (ulong)config.LeavesPerBottomTree;
        if (slot < preparedStart || slot >= preparedStart + 2 * (ulong)config.LeavesPerBottomTree) throw new ArgumentException("outside the prepared interval");
        List<ulong>? rho = null;
        List<int>? codeword = null;
        for (int attempts = 0; attempts < config.MaxTries; attempts++)
        {
            rho = DeriveRandomness(config, sk.PrfKey, slot, message, (ulong)attempts);
            codeword = TargetSumEncode(config, sk.Parameter, slot, rho, message);
            if (codeword is not null) break;
        }
        if (codeword is null) throw new InvalidOperationException("Failed to find a valid message encoding.");
        List<List<ulong>> released = [];
        for (int chain = 0; chain < codeword.Count; chain++)
            released.Add(HashChain(config, sk.Parameter, slot, chain, 0, codeword[chain], DeriveChainStart(config, sk.PrfKey, slot, (ulong)chain)));
        ulong boundary = preparedStart + (ulong)config.LeavesPerBottomTree;
        SubTree bottom = slot < boundary ? sk.LeftBottomTree : sk.RightBottomTree;
        return new Signature(CombinedPath(sk.TopTree, bottom, slot), rho!, released);
    }

    internal static bool Verify(LeanSigReferenceConfig config, PublicKey pk, ulong slot, byte[] message, Signature signature)
    {
        if (slot >= config.Lifetime) return false;
        List<int>? codeword = TargetSumEncode(config, pk.Parameter, slot, signature.Rho, message);
        if (codeword is null) return false;
        if (signature.Hashes.Count != config.Dimension) return false;
        if (signature.Path.Count != config.LogLifetime) return false;
        List<List<ulong>> chainEnds = [];
        for (int chain = 0; chain < codeword.Count; chain++)
            chainEnds.Add(HashChain(config, pk.Parameter, slot, chain, codeword[chain], config.Base - 1 - codeword[chain], signature.Hashes[chain]));
        return VerifyPath(config, pk.Parameter, pk.Root, slot, chainEnds, signature.Path);
    }

    internal static void AdvancePreparation(LeanSigReferenceConfig config, SecretKey sk, LeanSigReferenceRandom random, int threads = 1)
    {
        ulong leftIndex = sk.LeftBottomTreeIndex;
        if ((leftIndex + 3) * (ulong)config.LeavesPerBottomTree > sk.ActivationSlot + sk.NumActiveSlots) return;
        SubTree next = FromPrfKey(config, sk.PrfKey, leftIndex + 2, sk.Parameter, random, threads);
        sk.LeftBottomTree = sk.RightBottomTree;
        sk.RightBottomTree = next;
        sk.LeftBottomTreeIndex = leftIndex + 1;
    }

    // ---- SSZ (containers.py, types.py, merkle.py), written out field by field ----

    private static void Uint32(List<byte> output, ulong value) { for (int i = 0; i < 4; i++) output.Add((byte)(value >> (8 * i))); }

    private static void Uint64(List<byte> output, ulong value) { for (int i = 0; i < 8; i++) output.Add((byte)(value >> (8 * i))); }

    private static void Digests(List<byte> output, IEnumerable<List<ulong>> digests) { foreach (List<ulong> d in digests) foreach (ulong e in d) Uint32(output, e); }

    internal static byte[] EncodePublicKey(PublicKey pk)
    {
        List<byte> output = [];
        foreach (ulong e in pk.Root) Uint32(output, e);
        foreach (ulong e in pk.Parameter) Uint32(output, e);
        return [.. output];
    }

    internal static byte[] EncodeSignature(Signature signature)
    {
        // Fixed part: offset(path), rho, offset(hashes); then HashTreeOpening = offset(siblings) || siblings; then hashes.
        int fixedPart = 4 + 4 * signature.Rho.Count + 4;
        int pathPart = 4 + 32 * signature.Path.Count;
        List<byte> output = [];
        Uint32(output, (ulong)fixedPart);
        foreach (ulong e in signature.Rho) Uint32(output, e);
        Uint32(output, (ulong)(fixedPart + pathPart));
        Uint32(output, 4);
        Digests(output, signature.Path);
        Digests(output, signature.Hashes);
        return [.. output];
    }

    private static byte[] EncodeSubTree(SubTree tree)
    {
        List<byte> layers = [];
        List<byte[]> items = tree.Layers.Select(layer =>
        {
            List<byte> item = [];
            Uint64(item, layer.StartIndex);
            Uint32(item, 12);
            Digests(item, layer.Nodes);
            return item.ToArray();
        }).ToList();
        int offset = 4 * items.Count;
        foreach (byte[] item in items) { Uint32(layers, (ulong)offset); offset += item.Length; }
        foreach (byte[] item in items) layers.AddRange(item);
        List<byte> output = [];
        Uint64(output, tree.Depth);
        Uint64(output, tree.LowestLayer);
        Uint32(output, 20);
        output.AddRange(layers);
        return [.. output];
    }

    internal static byte[] EncodeSecretKey(SecretKey sk)
    {
        byte[] top = EncodeSubTree(sk.TopTree), left = EncodeSubTree(sk.LeftBottomTree), right = EncodeSubTree(sk.RightBottomTree);
        const int fixedPart = 32 + 20 + 8 + 8 + 4 + 8 + 4 + 4;
        List<byte> output = [.. sk.PrfKey];
        foreach (ulong e in sk.Parameter) Uint32(output, e);
        Uint64(output, sk.ActivationSlot);
        Uint64(output, sk.NumActiveSlots);
        Uint32(output, fixedPart);
        Uint64(output, sk.LeftBottomTreeIndex);
        Uint32(output, (ulong)(fixedPart + top.Length));
        Uint32(output, (ulong)(fixedPart + top.Length + left.Length));
        output.AddRange(top);
        output.AddRange(left);
        output.AddRange(right);
        return [.. output];
    }
}
