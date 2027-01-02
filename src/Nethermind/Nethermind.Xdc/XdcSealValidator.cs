// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Serialization.Rlp;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Xdc.RLP;

namespace Nethermind.Xdc;

internal class XdcSealValidator(
    IMasternodesCalculator masternodesCalculator,
    IEpochSwitchManager epochSwitchManager,
    ISpecProvider specProvider,
    XdcChainSpecEngineParameters? parameters = null) : ISealValidator
{
    private readonly EthereumEcdsa _ethereumEcdsa = new(0); //Ignore chainId since we don't sign transactions here

    protected virtual RlpDecoder<BlockHeader> HeaderDecoder { get; } = new XdcHeaderDecoder();

    protected IMasternodesCalculator MasternodesCalculator { get; } = masternodesCalculator;
    protected ISpecProvider SpecProvider { get; } = specProvider;

    public bool ValidateParams(BlockHeader parent, BlockHeader header, bool isUncle = false) => ValidateParams(parent, header, out _);

    /// <exception cref="BlockTreeNotReadyException">
    /// The snapshot or epoch switch info the header needs is not available yet. Snapshots are stored only once their gap
    /// block is processed, so this happens while forward sync validates headers ahead of processing; it is retried rather
    /// than treated as an invalid header.
    /// </exception>
    public virtual bool ValidateParams(BlockHeader parent, BlockHeader header, [NotNullWhen(false)] out string? error)
    {
        if (header is not XdcBlockHeader xdcHeader)
            throw new ArgumentException($"Only type of {nameof(XdcBlockHeader)} is allowed, but got type {header.GetType().Name}.", nameof(header));
        if (!HasValidSealEncoding(xdcHeader))
        {
            error = "Invalid block seal encoding.";
            return false;
        }

        if (xdcHeader.ExtraConsensusData is null)
        {
            error = "ExtraData doesn't contain required consensus data.";
            return false;
        }

        ExtraFieldsV2 extraFieldsV2 = xdcHeader.ExtraConsensusData!;

        if (extraFieldsV2.BlockRound <= extraFieldsV2.QuorumCert!.ProposedBlockInfo.Round)
        {
            error = "Round number is not greater than the round in the QC.";
            return false;
        }

        IXdcReleaseSpec xdcSpec = SpecProvider.GetXdcSpec(xdcHeader); // will throw if no spec found

        Address[]? masternodes;

        if (epochSwitchManager.IsEpochSwitchAtBlock(xdcHeader))
        {
            if (xdcHeader.Nonce != XdcConstants.NonceDropVoteValue)
            {
                error = "Vote nonce in checkpoint block non-zero.";
                return false;
            }
            (masternodes, Address[] penalties) = MasternodesCalculator.CalculateNextEpochMasternodes(xdcHeader.Number, xdcHeader.ParentHash!, xdcSpec)
                ?? throw new BlockTreeNotReadyException($"No snapshot yet to calculate the masternodes of epoch switch block #{xdcHeader.Number}.");

            if (!ValidateEpochFields(xdcHeader, masternodes, penalties, out error))
                return false;
        }
        else
        {
            if (!ValidateNonEpochFields(xdcHeader, out error))
                return false;
            masternodes = epochSwitchManager.GetEpochSwitchInfo(xdcHeader)?.Masternodes;
            if (masternodes is null || masternodes.Length == 0)
                throw new BlockTreeNotReadyException($"No epoch switch info with masternodes yet for block #{xdcHeader.Number}.");
        }

        ulong currentLeaderIndex = xdcHeader.ExtraConsensusData.BlockRound % xdcSpec.EpochLength % (ulong)masternodes.Length;
        if (masternodes[(int)currentLeaderIndex] != header.Author)
        {
            error = $"Block proposer {header.Author} is not the current leader.";
            return false;
        }

        error = null;
        return true;
    }

    protected virtual bool ValidateEpochFields(XdcBlockHeader xdcHeader, Address[] masternodes, Address[] penalties, [NotNullWhen(false)] out string? error)
    {
        if (xdcHeader.Validators is null || xdcHeader.Validators.Length == 0)
        {
            error = "Empty validators list on epoch switch block.";
            return false;
        }
        if (xdcHeader.Validators.Length % Address.Size != 0)
        {
            error = "Invalid signer list on checkpoint block.";
            return false;
        }
        if (!ValidatorsMatch(xdcHeader, masternodes))
        {
            error = "Validators does not match what's stored in snapshot minus its penalty.";
            return false;
        }
        if (!xdcHeader.PenaltiesAddress!.ListsAreEqual(penalties))
        {
            error = "Penalties does not match.";
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>Whether the validators of an epoch switch header match <paramref name="masternodes"/>, in order from <c>TIPValidatorOrder</c>.</summary>
    protected bool ValidatorsMatch(XdcBlockHeader xdcHeader, Address[] masternodes) =>
        SpecProvider.GetXdcSpec(xdcHeader).IsTipValidatorOrderEnabled
            ? xdcHeader.ValidatorsAddress!.Value.AsSpan().SequenceEqual(masternodes)
            : xdcHeader.ValidatorsAddress!.ListsAreEqual(masternodes);

    protected virtual bool ValidateNonEpochFields(XdcBlockHeader xdcHeader, [NotNullWhen(false)] out string? error)
    {
        if (xdcHeader.Validators is not null && xdcHeader.Validators.Length != 0)
        {
            error = "Validators are not empty in non-epoch switch header.";
            return false;
        }
        if (xdcHeader.Penalties is not null &&
            xdcHeader.Penalties.Length != 0)
        {
            error = "Penalties are not empty in non-epoch switch header.";
            return false;
        }
        error = null;
        return true;
    }

    public bool ValidateSeal(BlockHeader header, bool force) => ValidateSeal(header);
    public bool ValidateSeal(BlockHeader header)
    {
        if (header is not XdcBlockHeader xdcHeader)
            throw new ArgumentException($"Only type of {nameof(XdcBlockHeader)} is allowed, but got type {header.GetType().Name}.", nameof(header));
        if (xdcHeader.Number == 0)
            return true;
        if (!HasValidSealEncoding(xdcHeader)) return false;
        if (header.Author is null)
        {
            if (xdcHeader.Validator is null || xdcHeader.Validator.Length != 65)
                return false;

            Signature signature = new(xdcHeader.Validator.AsSpan(0, 64), xdcHeader.Validator[64]);
            // XDPoSChain recovers no signer from a recovery byte above 1, and its verifyMsgSignature also requires a low S.
            if (!signature.IsCanonical())
                return false;

            ValueHash256 hash = HeaderDecoder.ComputeValueHash(xdcHeader, RlpBehaviors.ForSealing);
            Address? signer = _ethereumEcdsa.RecoverAddress(signature, in hash);

            header.Author = signer;
        }
        return xdcHeader.Beneficiary == xdcHeader.Author;
    }

    private bool HasValidSealEncoding(XdcBlockHeader header)
        => parameters?.CanonicalSealTransition is not { } transition
            || header.Number < transition
            || header.Validator is { Length: Signature.Size } validator && validator[^1] <= 1;
}
