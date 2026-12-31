// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>
/// A configuration of leanSig, the generalised XMSS of the lean consensus (XmssConfig of the specification's
/// constants.py): <see cref="Prod"/> is PROD_CONFIG, <see cref="Test"/> is TEST_CONFIG.
/// </summary>
public sealed class LeanSigParameters
{
    /// <summary>PROD_CONFIG: lifetime 2^32, 46 chains of base 8, target sum 200.</summary>
    public static LeanSigParameters Prod { get; } = new("PROD", 32, 46, 8, 8, 127, 200, 100_000, 5, 2, 9, 7, 8, 9);

    /// <summary>TEST_CONFIG: lifetime 2^8, 4 chains of base 8, target sum 6.</summary>
    /// <remarks>For tests only: it has so few codewords that one signature lets anybody sign other messages of that epoch.</remarks>
    public static LeanSigParameters Test { get; } = new("TEST", 8, 4, 8, 8, 127, 6, 100_000, 5, 2, 9, 7, 8, 9);

    /// <summary>The name of the configuration.</summary>
    public string Name { get; }

    /// <summary>Base-2 logarithm of the lifetime: the height of the Merkle tree (even).</summary>
    public int LogLifetime { get; }

    /// <summary>The number of hash chains per one-time signature.</summary>
    public int Dimension { get; }

    /// <summary>The Winternitz base: chains have Base - 1 steps.</summary>
    public int Base { get; }

    /// <summary>The number of base-Base digits taken from one field element (Z).</summary>
    public int DigitsPerElement { get; }

    /// <summary>The quotient Q with Q Base^Z = p - 1.</summary>
    public int Quotient { get; }

    /// <summary>The required sum of the digits of a codeword.</summary>
    public int TargetSum { get; }

    /// <summary>The number of signing attempts before giving up.</summary>
    public int MaxTries { get; }

    /// <summary>Field elements of the public parameter.</summary>
    public int ParameterLength { get; }

    /// <summary>Field elements of a tweak.</summary>
    public int TweakLength { get; }

    /// <summary>Field elements of an encoded message.</summary>
    public int MessageLength { get; }

    /// <summary>Field elements of the signing randomness rho.</summary>
    public int RandomnessLength { get; }

    /// <summary>Field elements of a hash digest.</summary>
    public int HashLength { get; }

    /// <summary>Field elements of the capacity of the leaf sponge.</summary>
    public int Capacity { get; }

    /// <summary>The number of epochs of the full tree, 2^LogLifetime.</summary>
    public ulong Lifetime => 1UL << LogLifetime;

    /// <summary>Epochs covered by one bottom tree, 2^(LogLifetime / 2).</summary>
    public int LeavesPerBottomTree => 1 << (LogLifetime / 2);

    /// <summary>Field elements of the message hash that the codeword is decoded from.</summary>
    public int MessageHashLength => (Dimension + DigitsPerElement - 1) / DigitsPerElement;

    /// <summary>The length of a serialised public key: root and parameter.</summary>
    public int PublicKeyLength => 4 * (HashLength + ParameterLength);

    /// <summary>The length of a serialised signature (SSZ, three four-byte offsets included).</summary>
    public int SignatureLength => 4 * (LogLifetime * HashLength + RandomnessLength + Dimension * HashLength) + 12;

    /// <summary>The largest number of digests in one SSZ list (NODE_LIST_LIMIT).</summary>
    internal int NodeListLimit => 2 * LeavesPerBottomTree;

    /// <summary>The capacity part of the leaf sponge (the safe domain separator), internal form.</summary>
    internal uint[] LeafCapacity { get; }

    private LeanSigParameters(string name, int logLifetime, int dimension, int @base, int digitsPerElement, int quotient,
        int targetSum, int maxTries, int parameterLength, int tweakLength, int messageLength, int randomnessLength,
        int hashLength, int capacity)
    {
        Name = name;
        LogLifetime = logLifetime;
        Dimension = dimension;
        Base = @base;
        DigitsPerElement = digitsPerElement;
        Quotient = quotient;
        TargetSum = targetSum;
        MaxTries = maxTries;
        ParameterLength = parameterLength;
        TweakLength = tweakLength;
        MessageLength = messageLength;
        RandomnessLength = randomnessLength;
        HashLength = hashLength;
        Capacity = capacity;
        if ((ulong)quotient * (ulong)Math.Pow(@base, digitsPerElement) != LeanSigField.P - 1 || logLifetime % 2 != 0 || logLifetime > 32)
            throw new ArgumentException("Inconsistent configuration.");
        // The fast paths are written for these shapes: chain input 8 + 5 + 2 <= 16, node input 5 + 2 + 16 <= 24,
        // message-hash input 9 + 5 + 2 + 7 <= 24, sponge rate 24 - 9 = 15, chains of at most 255 steps.
        if (hashLength != 8 || parameterLength != 5 || tweakLength != 2 || messageLength != 9 || randomnessLength != 7 || capacity != 9 || @base > 256 || dimension > 255)
            throw new ArgumentException("Unsupported shape.");
        LeafCapacity = LeanSigHasher.DomainSeparator([(uint)parameterLength, (uint)tweakLength, (uint)dimension, (uint)hashLength], capacity);
    }

    /// <inheritdoc/>
    public override string ToString() => Name;
}
