// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.TxPool;

namespace Nethermind.Eez;

/// <remarks>
/// A system transaction is unsigned, so anyone can build one; only derivation may place it in a block.
/// Block import uses the chain-selected <see cref="EezTxType"/> validators instead, which this key never reaches.
/// On a chain that continues another chain at a fork block, blob transactions are refused only under a spec that allows no blobs per
/// transaction, the era spec from the head at the fork block on, so the pool drops the pending ones when the head reaches the fork
/// block and block building never selects one for an era block.
/// </remarks>
public sealed class EezSpecChangeTxValidator : ITxValidator, ILightTxValidator, ISpecChangeTxValidator
{
    internal const string SystemTransactionNotAllowed = "EEZ system transactions cannot be submitted.";
    internal const string BlobTransactionNotAllowed = "EEZ L2 does not support blob transactions.";

    private readonly SpecChangeTxValidator _ethereumValidator;
    private readonly ForkAnchor? _fork;

    public EezSpecChangeTxValidator(ulong chainId, EezChainRules? rules = null)
    {
        _ethereumValidator = new SpecChangeTxValidator(chainId);
        _fork = rules?.Fork;
        string fingerprint = FormattableString.Invariant(
            $"1|{typeof(EezSpecChangeTxValidator).Module.ModuleVersionId:N}|{_ethereumValidator.PersistenceFingerprint}");
        PersistenceFingerprint = _fork is null ? fingerprint : FormattableString.Invariant($"{fingerprint}|fork:{_fork.Number}:{_fork.Hash}");
    }

    public string PersistenceFingerprint { get; }

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec) =>
        GetRejection(transaction, releaseSpec) ?? _ethereumValidator.IsWellFormed(transaction, releaseSpec);

    public ValidationResult IsWellFormedAfterFullValidation(Transaction transaction, IReleaseSpec releaseSpec) =>
        GetRejection(transaction, releaseSpec) ?? _ethereumValidator.IsWellFormedAfterFullValidation(transaction, releaseSpec);

    public ValidationResult IsWellFormedLight(LightTransaction transaction, IReleaseSpec releaseSpec) =>
        transaction.Type.SupportsBlobs() && RefusesBlobs(releaseSpec)
            ? BlobTransactionNotAllowed
            : _ethereumValidator.IsWellFormedLight(transaction, releaseSpec);

    /// <summary>The EEZ refusal of a transaction that carries or supports blobs under <paramref name="releaseSpec"/>; <see langword="null"/> when blobs are allowed.</summary>
    internal static string? GetBlobRejection(ForkAnchor? fork, Transaction transaction, IReleaseSpec releaseSpec) =>
        (transaction.SupportsBlobs || transaction.CarriesBlobs) && RefusesBlobs(fork, releaseSpec) ? BlobTransactionNotAllowed : null;

    private string? GetRejection(Transaction transaction, IReleaseSpec releaseSpec) =>
        transaction.IsEezSystemTransaction() ? SystemTransactionNotAllowed : GetBlobRejection(_fork, transaction, releaseSpec);

    private bool RefusesBlobs(IReleaseSpec releaseSpec) => RefusesBlobs(_fork, releaseSpec);

    private static bool RefusesBlobs(ForkAnchor? fork, IReleaseSpec releaseSpec) => fork is null || releaseSpec.MaxBlobsPerTx == 0;
}
