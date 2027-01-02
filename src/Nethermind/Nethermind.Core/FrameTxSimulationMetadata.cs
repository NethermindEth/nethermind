// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;

namespace Nethermind.Core;

/// <summary>
/// What the last accepted simulation of an EIP-8141 frame transaction's validation prefix relied on.
/// </summary>
/// <param name="SenderDelegate">
/// The account whose code <see cref="Transaction.SenderAddress"/> ran by delegation when the last simulation accepted
/// the validation prefix, with the code hash it held then; <c>null</c> when no simulation reported one.
/// </param>
/// <param name="PayerIsCodelessSponsor">
/// Whether <see cref="MempoolTransaction.PayerAddress"/> approved as a sponsor without code when the last simulation accepted the validation prefix.
/// </param>
/// <param name="ReadsPrecompileCodeHash">Whether the last accepted prefix read a precompile account's EXTCODEHASH.</param>
/// <param name="MadeKeystoreCall">Whether the prefix relied on Keystore storage.</param>
public sealed record FrameTxSimulationMetadata((Address Account, ValueHash256 CodeHash)? SenderDelegate, bool PayerIsCodelessSponsor, bool ReadsPrecompileCodeHash, bool MadeKeystoreCall = false);
