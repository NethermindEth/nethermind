// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Messages;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using System;

namespace Nethermind.Xdc;

public class XdcHeaderValidator(
    IBlockTree blockTree,
    IQuorumCertificateManager quorumCertificateManager,
    ISealValidator sealValidator,
    ISpecProvider specProvider,
    ITimestamper timestamper,
    ILogManager? logManager = null) : HeaderValidator(blockTree, sealValidator, specProvider, logManager)
{
    private const ulong AllowedFutureBlockTimeSeconds = 15;

    protected override bool Validate<TOrphaned>(BlockHeader header, BlockHeader parent, bool isUncle, out string? error, bool validateHash)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (header is not XdcBlockHeader xdcHeader)
            throw new ArgumentException($"Only type of {nameof(XdcBlockHeader)} is allowed, but got type {header.GetType().Name}.", nameof(header));
        if (parent is not XdcBlockHeader parentXdcHeader)
            throw new ArgumentException($"Only type of {nameof(XdcBlockHeader)} is allowed, but got type {parent.GetType().Name}.", nameof(parent));

        if (xdcHeader.Validator is null || xdcHeader.Validator.Length == 0)
        {
            error = "Validator field is required in XDC header.";
            return false;
        }

        ExtraFieldsV2? extraFields = xdcHeader.ExtraConsensusData;
        if (extraFields is null)
        {
            error = "Header ExtraData doesn't contain required consensus data.";
            return false;
        }

        if (!quorumCertificateManager.VerifyCertificate(extraFields.QuorumCert, parentXdcHeader, out error))
        {
            return false;
        }

        if (xdcHeader.Nonce != XdcConstants.NonceDropVoteValue && xdcHeader.Nonce != XdcConstants.NonceAuthVoteValue)
        {
            error = $"Invalid nonce value ({xdcHeader.Nonce}) in XDC header.";
            return false;
        }

        if (xdcHeader.MixHash != Hash256.Zero)
        {
            error = "Non-zero mix hash.";
            return false;
        }

        if (xdcHeader.UnclesHash != Keccak.OfAnEmptySequenceRlp)
        {
            error = "Cannot contain uncles.";
            return false;
        }

        if (!base.Validate<TOrphaned>(header, parent, isUncle, out error, validateHash))
        {
            return false;
        }

        error = null;
        return true;
    }

    protected override bool ValidateGasLimitRange(BlockHeader header, BlockHeader parent, IReleaseSpec spec, ref string? error)
    {
        //We ignore gas limit validation for genesis block
        if (parent.Number == 0)
            return true;
        return base.ValidateGasLimitRange(header, parent, spec, ref error);
    }

    protected override bool ValidateSeal(BlockHeader header, BlockHeader parent, bool isUncle, ref string? error)
    {
        if (!_sealValidator.ValidateSeal(header, false))
        {
            error = "Invalid validator signature.";
            return false;
        }

        if (_sealValidator is XdcSealValidator xdcSealValidator)
        {
            if (!xdcSealValidator.ValidateParams(parent, header, out error))
                return false;
        }
        else
        {
            if (!_sealValidator.ValidateParams(parent, header, isUncle))
            {
                error = "Invalid consensus data in header.";
                return false;
            }
        }
        return true;
    }

    // Extra consensus data is validated in SealValidator
    protected override bool ValidateExtraData(BlockHeader header, IReleaseSpec spec, bool isUncle, ref string? error) => true;

    protected override bool ValidateTotalDifficulty(BlockHeader header, BlockHeader parent, ref string? error)
    {
        if (header.Difficulty != 1)
        {
            error = "Difficulty must be 1.";
            return false;
        }
        return base.ValidateTotalDifficulty(header, parent, ref error);
    }

    protected override bool ValidateTimestamp(BlockHeader header, BlockHeader parent, ref string? error)
    {
        IXdcReleaseSpec xdcSpec = _specProvider.GetXdcSpec((XdcBlockHeader)header); // will throw if no spec found

        ulong now = timestamper.UnixTime.Seconds;
        if (header.Timestamp > now && header.Timestamp - now > AllowedFutureBlockTimeSeconds)
        {
            error = BlockErrorMessages.FutureSealParameters;
            return false;
        }

        //TODO check if V2 header
        if (header.Timestamp < parent.Timestamp || header.Timestamp - parent.Timestamp < xdcSpec.MinePeriod)
        {
            error = "Timestamp in header cannot be lower than ancestor plus slot time.";
            return false;
        }

        return true;
    }

    protected override bool ValidateBlobGasFields(BlockHeader header, IReleaseSpec spec, ref string? error) => true;

    protected override bool ValidateExcessBlobGas(BlockHeader header, BlockHeader parent, IReleaseSpec spec, ref string? error) => true;

    // XDC headers omit withdrawals and beacon roots even when the spec enables EIP-4895/4788.
    protected override bool ValidateWithdrawalsRoot(BlockHeader header, IReleaseSpec spec, ref string? error) => true;

    protected override bool ValidateParentBeaconBlockRoot(BlockHeader header, IReleaseSpec spec, ref string? error) => true;
}
