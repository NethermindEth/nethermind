// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.OverridableEnv;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using System;
using System.Collections.Generic;
using Nethermind.Xdc.RLP;

namespace Nethermind.Xdc;

internal static partial class XdcExtensions
{
    //TODO can we wire up this so we can use Rlp.Encode()?
    private static readonly XdcHeaderDecoder _headerDecoder = new();
    private static readonly VoteDecoder _voteDecoder = new();

    public static Signature Sign(this IEthereumEcdsa ecdsa, PrivateKey privateKey, XdcBlockHeader header)
    {
        ValueHash256 hash = _headerDecoder.ComputeValueHash(header, RlpBehaviors.ForSealing);
        return ecdsa.Sign(privateKey, in hash);
    }

    /// <summary>
    /// Whether the signature has a recovery id of 0 or 1 and a low <c>s</c>, the only form that recovers a signer in XDPoSChain.
    /// </summary>
    /// <remarks>
    /// <see cref="Signature.RecoveryId"/> folds any other recovery byte into 0 or 1, which would recover the real signer
    /// from a signature that XDPoSChain's <c>Ecrecover</c> rejects or recovers to an unrelated key.
    /// </remarks>
    public static bool IsCanonical(this Signature signature) =>
        signature.V is Signature.VOffset or Signature.VOffset + 1 && signature.HasLowS();

    public static Address? RecoverVoteSigner(this IEthereumEcdsa ecdsa, Vote vote)
    {
        ValueHash256 hash = _voteDecoder.ComputeValueHash(vote, RlpBehaviors.ForSealing);
        return ecdsa.RecoverAddress(vote.Signature!, in hash);
    }

    public static IXdcReleaseSpec GetXdcSpec(this ISpecProvider specProvider, XdcBlockHeader xdcBlockHeader, ulong round = 0)
    {
        if (specProvider is XdcChainSpecBasedSpecProvider xdcProvider)
            return xdcProvider.GetXdcSpec(xdcBlockHeader, round);
        if (round == 0)
            round = xdcBlockHeader.ExtraConsensusData?.BlockRound ?? 0;
        return specProvider.GetXdcSpec(xdcBlockHeader.Number, round);
    }

    public static IXdcReleaseSpec GetXdcSpec(this ISpecProvider specProvider, ulong blockNumber, ulong round = 0)
    {
        if (specProvider is XdcChainSpecBasedSpecProvider xdcProvider)
            return xdcProvider.GetXdcSpec(blockNumber, round);
        if (specProvider is OverridableSpecProvider { SpecProvider: { } inner } overridable)
        {
            // RPC scopes wrap the provider: without an override its spec is the shared block-transition instance,
            // so the round lookup goes to the wrapped provider rather than rewriting that instance for every caller.
            IReleaseSpec active = overridable.GetSpec(blockNumber, null);
            if (ReferenceEquals(active, inner.GetSpec(blockNumber, null)))
                return inner.GetXdcSpec(blockNumber, round);
            // An override belongs to one request, so the round is applied to its own copy.
            if (active is not XdcReleaseSpec overrideSpec)
                throw new InvalidOperationException($"Expected {nameof(XdcReleaseSpec)}.");
            XdcReleaseSpec copy = (XdcReleaseSpec)overrideSpec.Clone();
            copy.ApplyV2Config(round);
            return copy;
        }
        // Fallback for testing; note that this mutates the spec instance
        if (specProvider.GetSpec(blockNumber, null) is not IXdcReleaseSpec spec)
            throw new InvalidOperationException($"Expected {nameof(IXdcReleaseSpec)}.");
        spec.ApplyV2Config(round);
        return spec;
    }

    public static Address[] ParseV1Masternodes(this byte[] extraData)
    {
        int length = (extraData.Length - XdcConstants.ExtraVanity - XdcConstants.ExtraSeal) / Address.Size;
        if (length <= 0)
            throw new ArgumentException($"ExtraData too short to contain masternodes: length={extraData.Length}", nameof(extraData));
        Address[] masternodes = new Address[length];
        for (int i = 0; i < length; i++)
            masternodes[i] = new Address(extraData.AsSpan(XdcConstants.ExtraVanity + i * Address.Size, Address.Size));
        return masternodes;
    }

    public static Address[]? ExtractAddresses(this Span<byte> data)
    {
        if (data.Length % Address.Size != 0)
            return null;

        Address[] addresses = new Address[data.Length / Address.Size];
        for (int i = 0; i < addresses.Length; i++)
        {
            addresses[i] = new Address(data.Slice(i * Address.Size, Address.Size));
        }
        return addresses;
    }

    public static bool ValidateBlockInfo(this BlockRoundInfo blockInfo, XdcBlockHeader blockHeader) =>
        (blockInfo.BlockNumber == blockHeader.Number)
        && (blockInfo.Hash == blockHeader.Hash)
        && (blockInfo.Round == blockHeader.ExtraConsensusData!.BlockRound);

    public static Signature DecodeSignature(this ref RlpReader decoderContext)
    {
        //includes the list prefix, which is 2 bytes for a 65 byte signature
        ReadOnlySpan<byte> sigBytes = decoderContext.PeekNextItem();
        if (sigBytes.Length != Signature.Size + 2)
            throw new RlpReaderException($"Invalid signature length in '{nameof(Vote)}'");
        Signature signature = new(sigBytes.Slice(2, 64), sigBytes[66]);
        decoderContext.SkipItem();
        return signature;
    }

    public static bool IsGapPlusOne(this XdcSubnetBlockHeader header, IXdcReleaseSpec spec)
    {
        if (header.Number == 1)
            return true;
        // Guard against underflow: Gap should always be < EpochLength by configuration,
        // but we check explicitly rather than relying on that invariant holding at runtime.
        if (spec.Gap == 0 || spec.EpochLength <= spec.Gap)
            return false;
        return (header.Number % spec.EpochLength) == (spec.EpochLength - spec.Gap + 1);
    }

    /// <summary>
    /// Compares two lists of addresses for equality, ignoring order since the order of masternodes in XDC header validation does not matter.
    /// </summary>
    /// <param name="a"></param>
    /// <param name="b"></param>
    /// <returns>Returns <see cref="true"/> if the lists contain the same addresses, ignoring order; otherwise, <see cref="false"/>.</returns>
    public static bool ListsAreEqual(this IList<Address> a, IList<Address> b) => a.Count == b.Count && new HashSet<Address>(a).SetEquals(b);
}
