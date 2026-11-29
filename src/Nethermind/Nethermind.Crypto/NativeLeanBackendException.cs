// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Exceptions;

namespace Nethermind.Crypto;

/// <summary>The native Lean backend failed to reach a verdict: its library is missing, its ABI does not match, or it panicked.</summary>
/// <remarks>A fault of this node, not of the transaction or block being verified.</remarks>
public sealed class NativeLeanBackendException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException), IInternalNethermindException;
