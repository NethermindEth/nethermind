using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Nethermind.PQ.Ethereum.LeanXmss;

/// <summary>
/// A leanXMSS private key: the seed, the top tree, and the bottom trees that were built for signing.
/// </summary>
/// <remarks>
/// <para>
/// Key generation builds the top tree (about 13.9 million hashes). The first signature under a bottom tree builds
/// that tree (the same work) and its top-layer signature; <see cref="Prepare"/> does this ahead of time. Every
/// signature then needs a search of about a million hashes for its randomizer and a few hundred more.
/// </para>
/// <para>
/// <b>An index must never sign two different messages.</b> This object refuses to go back: after signing with an
/// index it signs only with higher indices, or the same message again with the same index. It cannot know what a
/// previous run of the program signed; give the constructor the first index that is still unused.
/// </para>
/// </remarks>
public sealed class LeanXmssPrivateKey : IDisposable
{
    private readonly byte[] _seed;
    private readonly ulong[] _secret = new ulong[4];
    private readonly ulong _p0, _p1;
    private readonly ulong[] _top = new ulong[LeanXmssCore.TreeLanes];
    private readonly byte[] _publicKey = new byte[LeanXmss.PublicKeySize];
    private readonly Lock _gate = new();
    private readonly byte[] _lastMessage = new byte[LeanXmss.MessageSize];
    private BottomTree? _current, _other;
    private long _lastIndex;
    private bool _disposed;

    private sealed class BottomTree(uint number)
    {
        internal readonly uint Number = number;
        internal readonly ulong[] Nodes = new ulong[LeanXmssCore.TreeLanes];
        internal readonly ulong[] TopSignature = new ulong[LeanXmssCore.LayerLanes];
    }

    private LeanXmssPrivateKey(ReadOnlySpan<byte> seed, long firstUnusedIndex, int maxDegreeOfParallelism)
    {
        if (seed.Length != LeanXmss.SeedSize) throw new ArgumentException("A seed is 32 bytes.", nameof(seed));
        ArgumentOutOfRangeException.ThrowIfNegative(firstUnusedIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(firstUnusedIndex, 1L << 32);
        _seed = seed.ToArray();
        _lastIndex = firstUnusedIndex - 1;
        LeanXmssCore.ExpandSeed(seed, _secret, out _p0, out _p1);
        LeanXmssCore.BuildTree(_p0, _p1, _secret, 1, 0, _top, Threads(maxDegreeOfParallelism));
        int root = LeanXmssCore.LevelOffset(LeanXmssCore.Height);
        LeanXmssCore.WriteLanes([_top[root], _top[root + 1], _p0, _p1], _publicKey);
    }

    /// <summary>Makes a key from fresh randomness of the operating system.</summary>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static LeanXmssPrivateKey Generate(int maxDegreeOfParallelism = 1)
    {
        Span<byte> seed = stackalloc byte[LeanXmss.SeedSize];
        RandomNumberGenerator.Fill(seed);
        try { return new LeanXmssPrivateKey(seed, 0, maxDegreeOfParallelism); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>Makes the key of a 32-byte seed. The same seed always gives the same key.</summary>
    /// <param name="seed">The 32-byte secret seed.</param>
    /// <param name="firstUnusedIndex">The lowest index that has never signed; the key refuses lower ones.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static LeanXmssPrivateKey FromSeed(ReadOnlySpan<byte> seed, long firstUnusedIndex = 0, int maxDegreeOfParallelism = 1) =>
        new(seed, firstUnusedIndex, maxDegreeOfParallelism);

    /// <summary>The 32-byte public key: the root of the top tree, then the public parameter.</summary>
    public ReadOnlySpan<byte> PublicKey => _publicKey;

    /// <summary>The highest index that has signed, or the one before the first unused index; -1 for a new key.</summary>
    public long LastIndex { get { lock (_gate) return _lastIndex; } }

    /// <summary>Copies the 32-byte seed, which is the whole private key.</summary>
    public void ExportSeed(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _seed.CopyTo(destination);
    }

    /// <summary>
    /// Builds the bottom tree with the given number (index divided by 65,536) and its top-layer signature, so that
    /// signing under it does not have to. The key keeps the two trees that were used or prepared last.
    /// </summary>
    /// <param name="tree">The number of the bottom tree, below 65,536.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public void Prepare(int tree, int maxDegreeOfParallelism = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tree);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(tree, LeanXmssCore.TreeLeaves);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Tree((uint)tree, Threads(maxDegreeOfParallelism));
        }
    }

    /// <summary>Signs a 32-byte message with the one-time key of the given index.</summary>
    /// <param name="index">The index of the one-time key; in Ethereum, the slot.</param>
    /// <param name="message">The 32-byte message.</param>
    /// <param name="signature">Room for the 2,404-byte signature.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    /// <exception cref="InvalidOperationException">
    /// The index is lower than one that has signed, or it has signed a different message.
    /// </exception>
    public void Sign(uint index, ReadOnlySpan<byte> message, Span<byte> signature, int maxDegreeOfParallelism = 1)
    {
        if (message.Length != LeanXmss.MessageSize) throw new ArgumentException("A message is 32 bytes.", nameof(message));
        if (signature.Length < LeanXmss.SignatureSize) throw new ArgumentException("A signature is 2,404 bytes.", nameof(signature));
        int threads = Threads(maxDegreeOfParallelism);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (index < _lastIndex || (index == _lastIndex && !message.SequenceEqual(_lastMessage)))
                throw new InvalidOperationException("This index or a higher one has already signed. An index must never sign two different messages.");
            // Remember the index before any signature exists, so that a failure cannot lead to a second use.
            _lastIndex = index;
            message.CopyTo(_lastMessage);

            BottomTree tree = Tree(index >> LeanXmssCore.Height, threads);
            Span<ulong> signed = stackalloc ulong[4];
            Span<ulong> layer = stackalloc ulong[LeanXmssCore.LayerLanes];
            LeanXmssCore.ReadLanes(message, signed);
            if (!LeanXmssCore.OtsSign(_p0, _p1, _secret, 0, index, signed, threads, layer))
                throw new CryptographicException("No randomizer below 2^32 gives a codeword.");
            LeanXmssCore.Path(tree.Nodes, (int)(index & (LeanXmssCore.TreeLeaves - 1)), layer[(2 + 2 * LeanXmssCore.Chains)..]);
            BinaryPrimitives.WriteUInt32LittleEndian(signature, index);
            LeanXmssCore.WriteLanes(layer, signature[4..]);
            LeanXmssCore.WriteLanes(tree.TopSignature, signature[(4 + LeanXmss.LayerSize)..]);
            layer.Clear();
        }
    }

    /// <summary>Clears the seed and everything derived from it.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CryptographicOperations.ZeroMemory(_seed);
            Array.Clear(_secret);
            Array.Clear(_top);
            _current = _other = null;
        }
    }

    private static int Threads(int maxDegreeOfParallelism) => maxDegreeOfParallelism <= 0 ? Environment.ProcessorCount : maxDegreeOfParallelism;

    /// <summary>The bottom tree with the given number, built now if it is not one of the two that are kept.</summary>
    private BottomTree Tree(uint number, int threads)
    {
        if (_current?.Number == number) return _current;
        if (_other?.Number == number)
        {
            (_current, _other) = (_other, _current);
            return _current!;
        }
        BottomTree tree = new(number);
        LeanXmssCore.BuildTree(_p0, _p1, _secret, 0, (ulong)number << LeanXmssCore.Height, tree.Nodes, threads);
        int root = LeanXmssCore.LevelOffset(LeanXmssCore.Height);
        if (!LeanXmssCore.OtsSign(_p0, _p1, _secret, 1, number, tree.Nodes.AsSpan(root, 2), threads, tree.TopSignature))
            throw new CryptographicException("No randomizer below 2^32 gives a codeword.");
        LeanXmssCore.Path(_top, (int)number, tree.TopSignature.AsSpan(2 + 2 * LeanXmssCore.Chains));
        _other = _current;
        _current = tree;
        return tree;
    }
}
