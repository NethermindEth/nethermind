// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Exceptions;

namespace Nethermind.Crypto;

/// <summary>A leanSPHINCS verifier could not reach a verdict, as where none is linked.</summary>
/// <remarks>A fault of this node, not of the transaction or block being verified.</remarks>
public sealed class LeanBackendException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException), IInternalNethermindException;
